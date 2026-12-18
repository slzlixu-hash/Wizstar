/**
 * 集成契约测试：node --test test/integration.test.js
 *
 * 使用独立临时端口（127.0.0.1:0）启动 Mock 微信小店 HTTP 服务与 mcp-weixin-shop 实例，
 * 覆盖 M2.4 (F11) 全部能力：
 *  - tools/list 精简默认与 x-mcp-include-generic / query / env 过滤、x-risk 元数据、meta.describe
 *  - 读工具免 operationId、写工具缺 operationId 报 40005、幂等重放与 43009 冲突
 *  - publish_product 默认 autoList=false (listing=0) 与 save_product_draft (x-risk: write)
 *  - 本地图片 multipart (upload_type=0, width/height) 与 >1MB 视频 4 步分片上传 + GET getplayinfo 10020347 轮询
 *  - SSRF 与本地目录/扩展名/魔数校验
 *  - head_videos ({ video_url }), extra_service, brand_id 默认值与 autoMatch 全链路 + 回退 + categoryprecheck 失败
 *  - 从未上架草稿回查：get_product_detail (10020065 -> data_type=2), list_drafts, search_products(includeDrafts)
 *  - HMAC 鉴权 + X-Shop-Credential 多租户隔离
 */

import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import https from 'node:https';
import crypto from 'node:crypto';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';

import { startServer } from '../src/index.js';
import { sign } from '../src/security/hmac.js';
import { CODES } from '../src/errors.js';

const silent = { info() {}, warn() {}, error() {} };

/** 构造合法的 3x2 最小 PNG 二进制 */
function createTinyPng(width = 3, height = 2) {
  const sig = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  const ihdrData = Buffer.alloc(13);
  ihdrData.writeUInt32BE(width, 0);
  ihdrData.writeUInt32BE(height, 4);
  ihdrData[8] = 8; // bit depth
  ihdrData[9] = 2; // RGB
  const ihdrLen = Buffer.alloc(4);
  ihdrLen.writeUInt32BE(13, 0);
  const ihdrType = Buffer.from('IHDR', 'ascii');
  const ihdrCrc = Buffer.alloc(4);
  const iend = Buffer.from([0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82]);
  return Buffer.concat([sig, ihdrLen, ihdrType, ihdrData, ihdrCrc, iend]);
}

/** 构造带 ftyp 头的 MP4 测试缓冲（支持超过 1MB 的多片上传测试） */
function createMockMp4(totalBytes = 1024 * 1024 + 128 * 1024) {
  const buf = Buffer.alloc(totalBytes, 0x11);
  buf.writeUInt32BE(24, 0);
  buf.write('ftypisom', 4, 'ascii');
  buf.writeUInt32BE(0x00000200, 12);
  buf.write('isomiso2', 16, 'ascii');
  return buf;
}

/** 从 multipart/form-data 请求体中提取第一个字段的值与元数据 */
function parseMultipart(bodyBuffer, contentType) {
  const match = String(contentType || '').match(/boundary=([^\s;]+)/i);
  assert.ok(match, `缺少 multipart boundary: ${contentType}`);
  const boundary = match[1].replace(/^"|"$/g, '');
  const marker = Buffer.from(`--${boundary}`);
  const firstIdx = bodyBuffer.indexOf(marker);
  assert.ok(firstIdx >= 0, '未找到起始 boundary');
  const headerStart = firstIdx + marker.length + 2; // skip \r\n
  const headerEnd = bodyBuffer.indexOf(Buffer.from('\r\n\r\n'), headerStart);
  assert.ok(headerEnd > headerStart, '未找到 part header 结束');
  const headerText = bodyBuffer.subarray(headerStart, headerEnd).toString('utf8');
  const dataStart = headerEnd + 4;
  const nextBoundary = bodyBuffer.indexOf(Buffer.from(`\r\n--${boundary}`), dataStart);
  assert.ok(nextBoundary >= dataStart, '未找到 part 结束 boundary');
  const content = bodyBuffer.subarray(dataStart, nextBoundary);
  const nameMatch = headerText.match(/name="([^"]+)"/);
  const fileMatch = headerText.match(/filename="([^"]+)"/);
  return {
    fieldName: nameMatch?.[1] || '',
    fileName: fileMatch?.[1] || '',
    content,
  };
}

function startMockWeChatServer() {
  const state = {
    calls: [],
    products: new Map(), // product_id -> { shopAppId, online, product, edit_product }
    videos: new Map(), // video_upload_key -> { init, parts: Map, finished, playPolls }
    failClassifyPermission: false,
    failPrecheckCatId: null,
    forceTranscodingForever: false,
    nextIdSeq: 3000,
    imgSeq: 0,
    videoSeq: 0,
  };

  const server = http.createServer(async (req, res) => {
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    const rawBody = Buffer.concat(chunks);
    const url = new URL(req.url, 'http://127.0.0.1');
    const pathname = url.pathname;
    const token = url.searchParams.get('access_token') || '';
    const appId = token.startsWith('tok-') ? token.slice(4) : 'default';

    let jsonBody = null;
    if (req.headers['content-type']?.includes('application/json') && rawBody.length > 0) {
      jsonBody = JSON.parse(rawBody.toString('utf8'));
    }

    state.calls.push({
      method: req.method,
      path: pathname,
      query: Object.fromEntries(url.searchParams.entries()),
      headers: { ...req.headers },
      body: jsonBody,
      rawLength: rawBody.length,
    });

    const reply = (payload, status = 200) => {
      res.statusCode = status;
      res.setHeader('Content-Type', 'application/json; charset=utf-8');
      res.end(JSON.stringify(payload));
    };

    if (pathname === '/cgi-bin/stable_token') {
      return reply({ access_token: `tok-${jsonBody.appid}`, expires_in: 7200 });
    }

    if (pathname === '/shop/ec/basics/img/upload') {
      const uploadType = Number(url.searchParams.get('upload_type'));
      const respType = Number(url.searchParams.get('resp_type'));
      assert.equal(respType, 1, '商品图片上传必须传 resp_type=1');
      if (uploadType === 0) {
        const w = Number(url.searchParams.get('width'));
        const h = Number(url.searchParams.get('height'));
        assert.ok(w > 0 && h > 0, `upload_type=0 必须传 width/height，收到 width=${w} height=${h}`);
        const part = parseMultipart(rawBody, req.headers['content-type']);
        assert.equal(part.fieldName, 'media');
        assert.ok(part.content.length > 0);
        state.imgSeq += 1;
        return reply({
          errcode: 0,
          pic_file: { img_url: `https://mmecimage.cn/p/${appId}/local_${state.imgSeq}.png` },
        });
      }
      if (uploadType === 1) {
        const imgUrl = String(jsonBody?.img_url || '');
        if (imgUrl.startsWith('https://mmecimage.cn/p/')) {
          return reply({ errcode: 10020061, errmsg: 'invalid img_url' });
        }
        if (imgUrl.includes('redirect-fallback')) {
          return reply({ errcode: 10020193, errmsg: 'redirect not allowed' });
        }
        state.imgSeq += 1;
        return reply({
          errcode: 0,
          pic_file: { img_url: `https://mmecimage.cn/p/${appId}/remote_${state.imgSeq}.jpg` },
        });
      }
      return reply({ errcode: 40003, errmsg: 'bad upload_type' });
    }

    if (pathname === '/shop/ec/basics/video/initupload') {
      assert.equal(jsonBody.scene_type, 162);
      assert.equal(jsonBody.file_type, 'mp4');
      assert.ok(jsonBody.file_size > 0);
      state.videoSeq += 1;
      const key = `vkey-${state.videoSeq}`;
      state.videos.set(key, { init: jsonBody, parts: new Map(), finished: false, playPolls: 0 });
      return reply({ errcode: 0, data: { video_upload_key: key } });
    }

    if (pathname === '/shop/ec/basics/video/uploadpart') {
      const key = url.searchParams.get('video_upload_key');
      const partnum = Number(url.searchParams.get('partnum'));
      const session = state.videos.get(key);
      assert.ok(session, `未知 video_upload_key=${key}`);
      assert.ok(partnum >= 1);
      const part = parseMultipart(rawBody, req.headers['content-type']);
      assert.equal(part.fieldName, 'media');
      const sha1 = crypto.createHash('sha1').update(part.content).digest('hex');
      session.parts.set(partnum, { partnum, size: part.content.length, sha1 });
      return reply({ errcode: 0, data: { part_sha: sha1 } });
    }

    if (pathname === '/shop/ec/basics/video/finishupload') {
      const session = state.videos.get(jsonBody.video_upload_key);
      assert.ok(session);
      const finishParts = jsonBody.finish_parts || [];
      assert.equal(finishParts.length, session.parts.size);
      for (let i = 0; i < finishParts.length; i += 1) {
        const fp = finishParts[i];
        const recorded = session.parts.get(fp.partnum);
        assert.ok(recorded);
        assert.equal(fp.part_sha, recorded.sha1);
        if (i < finishParts.length - 1 && recorded.size < 1024 * 1024) {
          return reply({ errcode: 10020342, errmsg: 'EntityTooSmall' });
        }
      }
      session.finished = true;
      return reply({ errcode: 0 });
    }

    if (pathname === '/shop/ec/basics/video/getplayinfo') {
      assert.equal(req.method, 'GET', 'video_getplayinfo 必须使用 HTTP GET');
      assert.equal(req.headers['content-type'], undefined, 'GET 请求不应携带 Content-Type: application/json');
      assert.equal(rawBody.length, 0, 'GET 请求不应携带请求体');
      const key = url.searchParams.get('video_upload_key');
      const session = state.videos.get(key);
      assert.ok(session && session.finished);
      session.playPolls += 1;
      if (state.forceTranscodingForever || session.playPolls === 1) {
        return reply({ errcode: 10020347, errmsg: '视频还在转码中，请稍后再试' });
      }
      return reply({
        errcode: 0,
        data: { url: `https://173.wxapp.tc.qq.com/mock/${key}.mp4` },
      });
    }

    if (pathname === '/channels/ec/product/category/classify') {
      if (state.failClassifyPermission || String(jsonBody?.title || '').includes('无权限分类')) {
        return reply({
          errcode: 0,
          categories: [
            {
              cats: [
                { cat_info: { cat_id: 100 }, has_permission: true },
                { cat_info: { cat_id: 109 }, has_permission: false },
              ],
            },
          ],
        });
      }
      return reply({
        errcode: 0,
        categories: [
          {
            cats: [
              { cat_info: { cat_id: 100 }, has_permission: true },
              { cat_info: { cat_id: 101 }, has_permission: true },
              { cat_info: { cat_id: 102 }, has_permission: true },
            ],
          },
        ],
      });
    }

    if (pathname === '/shop/ec/category/get_category_relation_list') {
      return reply({ errcode: 0, list: [{ id: 202, status: 1, qua_id: 0 }] });
    }

    if (pathname === '/shop/ec/category/all') {
      return reply({
        errcode: 0,
        cats_v2: [
          {
            cat_and_qua: [
              { cat: { cat_id: 200, f_cat_id: 0, level: 1 } },
              { cat: { cat_id: 202, f_cat_id: 200, level: 2 } },
            ],
          },
        ],
      });
    }

    if (pathname === '/channels/ec/product/categoryprecheck') {
      if (state.failPrecheckCatId !== null && Number(jsonBody?.cat_id) === Number(state.failPrecheckCatId)) {
        return reply({ errcode: 0, all_pass: false, fail_reasons: ['店铺未缴足对应类目保证金'] });
      }
      return reply({ errcode: 0, all_pass: true, fail_reasons: [] });
    }

    if (pathname === '/shop/ec/category/detail') {
      return reply({
        errcode: 0,
        info: { cat_id: jsonBody.cat_id, name: '宠物服饰' },
        attr: {
          seven_day_return: true,
          is_limit_brand: false,
          brand_list: [],
          product_attr_list: [
            { name: '材质', type: 'select_one', type_v2: 'select_one', value: '纯棉;涤纶', is_required: true },
          ],
          sale_attr_list: [
            { name: '尺码', type: 'select_one', type_v2: 'select_one', value: 'S;M;L', is_required: true },
          ],
        },
        product_qua_list: [
          { qua_id: 77, mandatory: true, name: '宠物用品质检报告' },
        ],
      });
    }

    if (pathname === '/channels/ec/merchant/getfreighttemplatelist') {
      return reply({ errcode: 0, template_id_list: ['9001'] });
    }

    if (pathname === '/channels/ec/merchant/getfreighttemplatedetail') {
      return reply({
        errcode: 0,
        freight_template: { template_id: jsonBody.template_id, valuation_type: 'WEIGHT', is_default: true },
      });
    }

    if (pathname === '/channels/ec/merchant/address/list') {
      return reply({ errcode: 0, address_id_list: ['8001'] });
    }

    if (pathname === '/channels/ec/product/add') {
      state.nextIdSeq += 1;
      const productId = String(state.nextIdSeq);
      const listing = Number(jsonBody.listing ?? 0);
      const stored = structuredClone(jsonBody);
      stored.product_id = productId;
      stored.edit_status = listing === 1 ? 2 : 1;
      stored.status = listing === 1 ? 5 : 0;
      stored.edit_time = String(Math.floor(Date.now() / 1000));
      state.products.set(productId, {
        shopAppId: appId,
        online: listing === 1,
        product: listing === 1 ? structuredClone(stored) : null,
        edit_product: structuredClone(stored),
      });
      return reply({ errcode: 0, data: { product_id: productId } });
    }

    if (pathname === '/channels/ec/product/update') {
      const productId = String(jsonBody.product_id);
      const record = state.products.get(productId);
      if (!record) return reply({ errcode: 10020001, errmsg: '商品不存在' });
      const merged = { ...record.edit_product, ...structuredClone(jsonBody), product_id: productId };
      record.edit_product = merged;
      return reply({ errcode: 0, data: { product_id: productId } });
    }

    if (pathname === '/channels/ec/product/listing') {
      const productId = String(jsonBody.product_id);
      const record = state.products.get(productId);
      if (!record) return reply({ errcode: 10020001, errmsg: '商品不存在' });
      record.online = true;
      record.product = structuredClone(record.edit_product);
      record.product.status = 5;
      return reply({ errcode: 0 });
    }

    if (pathname === '/channels/ec/product/list/get') {
      const statusFilter = Number(jsonBody?.status ?? 0);
      const ids = [];
      for (const [id, item] of state.products.entries()) {
        if (item.shopAppId !== appId) continue;
        // 真实微信接口行为：getproductlist 绝不返回从未上架的草稿
        if (!item.online) continue;
        if (statusFilter > 0 && Number(item.product?.status) !== statusFilter) continue;
        ids.push(id);
      }
      return reply({ errcode: 0, product_ids: ids, next_key: '' });
    }

    if (pathname === '/channels/ec/product/get') {
      const productId = String(jsonBody.product_id);
      const dataType = Number(jsonBody.data_type ?? 3);
      const record = state.products.get(productId);
      if (!record || record.shopAppId !== appId) {
        return reply({ errcode: 10020001, errmsg: '商品不存在' });
      }
      if ((dataType === 1 || dataType === 3) && !record.online) {
        // 真实微信接口行为：从未上架草稿传 data_type=1 或 3 时返回 10020065
        return reply({ errcode: 10020065, errmsg: '商品未上架' });
      }
      const payload = { errcode: 0, audit_info: {} };
      if ((dataType === 1 || dataType === 3) && record.online) {
        payload.product = structuredClone(record.product);
      }
      if (dataType === 2 || dataType === 3) {
        payload.edit_product = structuredClone(record.edit_product);
      }
      return reply(payload);
    }

    return reply({ errcode: 0 });
  });

  return new Promise((resolve) => {
    server.listen(0, '127.0.0.1', () => {
      const addr = server.address();
      resolve({
        baseUrl: `http://127.0.0.1:${addr.port}`,
        state,
        close: () => new Promise((done) => server.close(() => done())),
      });
    });
  });
}

async function postMcp(baseUrl, body, headers = {}, query = '') {
  const res = await fetch(`${baseUrl}/mcp${query}`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'MCP-Protocol-Version': '2025-06-18',
      ...headers,
    },
    body: JSON.stringify(body),
  });
  return {
    status: res.status,
    json: await res.json(),
  };
}

async function callTool(baseUrl, name, args, headers = {}) {
  const { status, json } = await postMcp(
    baseUrl,
    { jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name, arguments: args } },
    headers,
  );
  assert.equal(status, 200);
  if (json.error) return { rpcError: json.error };
  return json.result.structuredContent;
}

test('M2.4 集成契约测试：草稿箱 / x-risk / 媒体上传 / 自动匹配 / 草稿回查 / 精简列表 / 多租户 HMAC', async (t) => {
  const tempRoot = mkdtempSync(path.join(tmpdir(), 'mcp-weixin-shop-int-'));
  const dataDir = path.join(tempRoot, 'data');
  const dataDirAuth = path.join(tempRoot, 'data-auth');
  const allowedDir = path.join(tempRoot, 'allowed-media');
  const outsideDir = path.join(tempRoot, 'outside-media');
  mkdirSync(allowedDir, { recursive: true });
  mkdirSync(outsideDir, { recursive: true });

  const pngPath = path.join(allowedDir, 'sample.png');
  const mp4Path = path.join(allowedDir, 'sample.mp4');
  const txtPath = path.join(allowedDir, 'bad.txt');
  const spoofPngPath = path.join(allowedDir, 'spoof.png');
  const outsidePngPath = path.join(outsideDir, 'outside.png');

  writeFileSync(pngPath, createTinyPng(120, 90));
  writeFileSync(mp4Path, createMockMp4(1024 * 1024 + 64 * 1024)); // >1MB -> 2 分片
  writeFileSync(txtPath, 'not an image');
  writeFileSync(spoofPngPath, 'plain text pretending to be png');
  writeFileSync(outsidePngPath, createTinyPng(50, 50));

  const mockWeChat = await startMockWeChatServer();
  const app = await startServer(
    {
      WXSHOP_HOST: '127.0.0.1',
      WXSHOP_PORT: '0',
      WXSHOP_API_BASE: mockWeChat.baseUrl,
      WXSHOP_AUTH_DISABLED: 'true',
      WXSHOP_APP_ID: 'wx-test-default',
      WXSHOP_APP_SECRET: 'sec-test-default',
      MCP_SHOP_DATA_DIR: dataDir,
      WXSHOP_UPLOAD_DIRS: allowedDir,
      WXSHOP_VIDEO_POLL_INTERVAL_MS: '5',
      WXSHOP_VIDEO_POLL_MAX_ATTEMPTS: '5',
    },
    { logger: silent },
  );

  const hmacSecret = 'integration-hmac-secret';
  const authApp = await startServer(
    {
      WXSHOP_HOST: '127.0.0.1',
      WXSHOP_PORT: '0',
      WXSHOP_API_BASE: mockWeChat.baseUrl,
      WXSHOP_AUTH_DISABLED: 'false',
      WXSHOP_HMAC_KEYS: `k1:${hmacSecret}`,
      MCP_SHOP_DATA_DIR: dataDirAuth,
      WXSHOP_INCLUDE_GENERIC: 'true',
    },
    { logger: silent },
  );

  t.after(async () => {
    await app.close();
    await authApp.close();
    await mockWeChat.close();
    rmSync(tempRoot, { recursive: true, force: true });
  });

  const mcpBase = `http://127.0.0.1:${app.address.port}`;
  const authBase = `http://127.0.0.1:${authApp.address.port}`;

  // 1) tools/list 精简过滤、x-risk 元数据、meta.describe、隐藏通用工具仍可直接调用
  {
    const compact = await postMcp(mcpBase, { jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} });
    assert.equal(compact.status, 200);
    const compactTools = compact.json.result.tools;
    assert.equal(compactTools.length, 12, '默认只暴露 3 个元工具 + 9 个语义工具');
    assert.ok(!compactTools.some((tool) => tool.name.startsWith('shop.')));

    const saveDraftTool = compactTools.find((tool) => tool.name === 'save_product_draft');
    assert.equal(saveDraftTool['x-risk'], 'write');
    assert.equal(saveDraftTool.inputSchema['x-risk'], 'write');
    assert.equal(saveDraftTool._meta['x-risk'], 'write');
    assert.equal(saveDraftTool._meta.tier, 'semantic');
    assert.equal(saveDraftTool.annotations.readOnlyHint, false);
    assert.equal(saveDraftTool.annotations.destructiveHint, false);

    const publishTool = compactTools.find((tool) => tool.name === 'publish_product');
    assert.equal(publishTool['x-risk'], 'irreversible');
    assert.equal(publishTool.inputSchema['x-risk'], 'irreversible');
    assert.equal(publishTool.annotations.destructiveHint, true);

    const detailTool = compactTools.find((tool) => tool.name === 'get_product_detail');
    assert.equal(detailTool['x-risk'], 'read');
    assert.equal(detailTool.annotations.readOnlyHint, true);
    assert.ok(!detailTool.inputSchema.required.includes('operationId'));

    // X-Mcp-Include-Generic: true 暴露全量工具
    const full = await postMcp(
      mcpBase,
      { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} },
      { 'X-Mcp-Include-Generic': 'true' },
    );
    const fullTools = full.json.result.tools;
    assert.ok(fullTools.length >= 295);
    const addrListTool = fullTools.find((tool) => tool.name === 'shop.delivery.address.getaddresslist');
    assert.ok(addrListTool);
    assert.equal(addrListTool['x-risk'], 'read', 'getaddresslist 经 docgen 修复后应为 read');
    assert.ok(!addrListTool.inputSchema.required.includes('operationId'));

    const submitCfgTool = fullTools.find((tool) => tool.name === 'shop.qic.getinspectsubmitconfig');
    assert.equal(submitCfgTool['x-risk'], 'read');

    const delTool = fullTools.find((tool) => tool.name === 'shop.product.deleteproduct');
    assert.equal(delTool['x-risk'], 'irreversible');

    // query 参数 includeGeneric=true 同样生效，但 header false 优先级更高
    const byQuery = await postMcp(
      mcpBase,
      { jsonrpc: '2.0', id: 3, method: 'tools/list', params: {} },
      {},
      '?includeGeneric=true',
    );
    assert.ok(byQuery.json.result.tools.length >= 295);

    const headerOverridesQuery = await postMcp(
      mcpBase,
      { jsonrpc: '2.0', id: 4, method: 'tools/list', params: {} },
      { 'X-Mcp-Include-Generic': 'false' },
      '?includeGeneric=true',
    );
    assert.equal(headerOverridesQuery.json.result.tools.length, 12);

    // 隐藏状态下仍可直接调用 generic 工具，且读操作免 operationId
    const hiddenCall = await callTool(mcpBase, 'shop.delivery.address.getaddresslist', {
      body: { offset: 0, limit: 10 },
    });
    assert.equal(hiddenCall.success, true);
    assert.deepEqual(hiddenCall.data.result.address_id_list, ['8001']);

    // meta.describe 返回 tier 与 x-risk
    const desc = await callTool(mcpBase, 'meta.describe', {});
    assert.equal(desc.success, true);
    const descDraft = desc.data.tools.find((tool) => tool.name === 'save_product_draft');
    assert.equal(descDraft.tier, 'semantic');
    assert.equal(descDraft['x-risk'], 'write');
  }

  // 2) upload_media（本地 PNG、>1MB MP4 分片上传 + GET getplayinfo 轮询、CDN 透传、SSRF/目录/魔数校验）
  {
    const upImg = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-up-img-1',
      source: pngPath,
    });
    assert.equal(upImg.success, true);
    assert.equal(upImg.data.mediaType, 'image');
    assert.equal(upImg.data.width, 120);
    assert.equal(upImg.data.height, 90);
    assert.equal(upImg.data.uploaded, true);
    assert.match(upImg.data.url, /^https:\/\/mmecimage\.cn\/p\/wx-test-default\//);

    // 通用工具 shop.apimgnt.resource.img_upload 直接传 filePath 走 upload_type=0
    const genImg = await callTool(mcpBase, 'shop.apimgnt.resource.img_upload', {
      operationId: 'op-gen-img-1',
      filePath: pngPath,
    });
    assert.equal(genImg.success, true);
    assert.match(genImg.data.result.pic_file.img_url, /^https:\/\/mmecimage\.cn\/p\//);

    // 本地视频 >1MB 多分片上传 + getplayinfo 10020347 轮询
    const upVid = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-up-vid-1',
      source: mp4Path,
    });
    assert.equal(upVid.success, true);
    assert.equal(upVid.data.mediaType, 'video');
    assert.equal(upVid.data.parts, 2);
    assert.equal(upVid.data.uploaded, true);
    assert.match(upVid.data.url, /^https:\/\/173\.wxapp\.tc\.qq\.com\/mock\/vkey-\d+\.mp4$/);

    // CDN 透传不触发上游调用
    const cdnPass = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-cdn-pass-1',
      source: 'https://mmecimage.cn/p/wx-test-default/already.jpg',
    });
    assert.equal(cdnPass.success, true);
    assert.equal(cdnPass.data.uploaded, false);
    assert.equal(cdnPass.usage.quantity, 0);

    // SSRF 拒绝 http:// 与私网 IP；本地安全校验拒绝白名单外目录、坏扩展名、假魔数
    const badHttp = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-bad-http',
      source: 'http://example.com/a.png',
    });
    assert.equal(badHttp.success, false);
    assert.equal(badHttp.error.code, CODES.URL_NOT_ALLOWED);

    const badSsrf = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-bad-ssrf',
      source: 'https://127.0.0.1/a.png',
    });
    assert.equal(badSsrf.success, false);
    assert.equal(badSsrf.error.code, CODES.URL_NOT_ALLOWED);

    const badDir = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-bad-dir',
      source: outsidePngPath,
    });
    assert.equal(badDir.success, false);
    assert.equal(badDir.error.code, CODES.URL_NOT_ALLOWED);

    const badExt = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-bad-ext',
      source: txtPath,
    });
    assert.equal(badExt.success, false);
    assert.equal(badExt.error.code, CODES.MEDIA_TYPE_UNSUPPORTED);

    const badMagic = await callTool(mcpBase, 'upload_media', {
      operationId: 'op-bad-magic',
      source: spoofPngPath,
    });
    assert.equal(badMagic.success, false);
    assert.equal(badMagic.error.code, CODES.MEDIA_TYPE_UNSUPPORTED);
  }

  // 3) 写操作缺 operationId 仍报 40005；幂等重放与冲突 43009
  {
    const missingOp = await callTool(mcpBase, 'save_product_draft', { title: '无幂等键' });
    assert.equal(missingOp.success, false);
    assert.equal(missingOp.error.code, CODES.MISSING_OPERATION_ID);
  }

  // 4) save_product_draft：本地主图/详情图/SKU图/视频自动上传 + head_videos 对象 + extra_service/brand_id 默认值 + autoMatch 全链路
  let draftId1;
  {
    const draftRes = await callTool(mcpBase, 'save_product_draft', {
      operationId: 'op-save-draft-auto-1',
      title: '宠物纯棉透气小衣服',
      headImgs: [pngPath, pngPath, pngPath],
      detailImgs: [pngPath],
      headVideos: mp4Path,
      skus: [{ outSkuId: 'sku-1', salePrice: 3990, stock: 50, thumbImg: pngPath }],
      autoMatch: true,
    });
    assert.equal(draftRes.success, true, JSON.stringify(draftRes));
    assert.equal(draftRes.data.action, 'created');
    assert.equal(draftRes.data.listed, false);
    assert.equal(draftRes.data.draft, true);
    assert.equal(draftRes.data.uploadedMedia.images, 5);
    assert.equal(draftRes.data.uploadedMedia.videos, 1);
    assert.ok(draftRes.data.warnings.some((w) => w.includes('宠物用品质检报告')));
    draftId1 = draftRes.data.productId;

    // 校验发往微信 addproduct 的精确请求体
    const addCall = [...mockWeChat.state.calls].reverse().find((c) => c.path === '/channels/ec/product/add');
    assert.ok(addCall);
    assert.equal(addCall.body.listing, 0);
    assert.equal(addCall.body.brand_id, '2100000000');
    assert.deepEqual(addCall.body.extra_service, { seven_day_return: 1, freight_insurance: 0 });
    assert.equal(typeof addCall.body.head_videos, 'object');
    assert.ok(!Array.isArray(addCall.body.head_videos));
    assert.match(addCall.body.head_videos.video_url, /^https:\/\/173\.wxapp\.tc\.qq\.com\/mock\//);
    assert.deepEqual(addCall.body.cats_v2, [{ cat_id: 100 }, { cat_id: 101 }, { cat_id: 102 }]);
    assert.deepEqual(addCall.body.express_info, { template_id: '9001', weight: 500 });
    assert.deepEqual(addCall.body.after_sale_info, { after_sale_address_id: 8001 });
    assert.deepEqual(addCall.body.attrs, [{ attr_key: '材质', attr_value: '纯棉' }]);
    assert.deepEqual(addCall.body.skus[0].sku_attrs, [{ attr_key: '尺码', attr_value: 'S' }]);
    assert.ok(!mockWeChat.state.calls.some((c) => c.path === '/channels/ec/product/listing'));

    // 幂等重放与冲突测试
    const replay = await callTool(mcpBase, 'save_product_draft', {
      operationId: 'op-save-draft-auto-1',
      title: '宠物纯棉透气小衣服',
      headImgs: [pngPath, pngPath, pngPath],
      detailImgs: [pngPath],
      headVideos: mp4Path,
      skus: [{ outSkuId: 'sku-1', salePrice: 3990, stock: 50, thumbImg: pngPath }],
      autoMatch: true,
    });
    assert.equal(replay.replayed, true);
    assert.equal(replay.data.productId, draftId1);

    const conflict = await callTool(mcpBase, 'save_product_draft', {
      operationId: 'op-save-draft-auto-1',
      title: '改了标题触发冲突',
      headImgs: [pngPath, pngPath, pngPath],
      skus: [{ outSkuId: 'sku-1', salePrice: 3990, stock: 50 }],
      autoMatch: true,
    });
    assert.equal(conflict.success, false);
    assert.equal(conflict.error.code, CODES.IDEMPOTENCY_CONFLICT);
  }

  // 5) autoMatch 回退到 getcategoryrelationlist + getallcategory，以及 categoryprecheck 失败报错
  {
    const fallbackDraft = await callTool(mcpBase, 'save_product_draft', {
      operationId: 'op-save-draft-fallback-1',
      title: '无权限分类测试商品',
      headImgs: ['https://mmecimage.cn/p/wx-test-default/f1.jpg', 'https://mmecimage.cn/p/wx-test-default/f2.jpg', 'https://mmecimage.cn/p/wx-test-default/f3.jpg'],
      skus: [{ outSkuId: 's1', salePrice: 2500, stock: 10 }],
      autoMatch: true,
    });
    assert.equal(fallbackDraft.success, true);
    assert.equal(fallbackDraft.data.autoMatched.catsSource, 'getcategoryrelationlist');
    assert.deepEqual(fallbackDraft.data.autoMatched.catsV2, [{ cat_id: 200 }, { cat_id: 202 }]);

    // categoryprecheck 返回 all_pass=false 时透出原因
    mockWeChat.state.failPrecheckCatId = 102;
    mockWeChat.state.failClassifyPermission = false;
    const precheckFail = await callTool(mcpBase, 'save_product_draft', {
      operationId: 'op-precheck-fail-1',
      title: '类目预检拦截测试',
      headImgs: ['https://mmecimage.cn/p/wx-test-default/p1.jpg', 'https://mmecimage.cn/p/wx-test-default/p2.jpg', 'https://mmecimage.cn/p/wx-test-default/p3.jpg'],
      skus: [{ outSkuId: 's1', salePrice: 1900, stock: 5 }],
      autoMatch: true,
    });
    mockWeChat.state.failPrecheckCatId = null;
    assert.equal(precheckFail.success, false);
    assert.equal(precheckFail.error.code, CODES.VALIDATION);
    assert.match(precheckFail.error.message, /类目预检未通过/);
  }

  // 6) publish_product 默认 autoList=false (listing=0)，显式 autoList=true 才上架
  {
    const pubDefault = await callTool(mcpBase, 'publish_product', {
      operationId: 'op-pub-default-1',
      title: '默认不自动上架商品',
      headImgs: ['https://mmecimage.cn/p/wx-test-default/a1.jpg', 'https://mmecimage.cn/p/wx-test-default/a2.jpg', 'https://mmecimage.cn/p/wx-test-default/a3.jpg'],
      cats: ['100', '101', '102'],
      skus: [{ outSkuId: 's1', salePrice: 1990, stock: 10 }],
    });
    assert.equal(pubDefault.success, true);
    assert.equal(pubDefault.data.autoList, false);
    assert.equal(pubDefault.data.listed, false);
    assert.equal(pubDefault.data.draft, true);
    assert.ok(!mockWeChat.state.calls.some((c) => c.path === '/channels/ec/product/listing'));

    // 更新已有草稿且未传 autoList 时，也不得调用 listingproduct 且传 listing=0
    const pubUpdateDefault = await callTool(mcpBase, 'publish_product', {
      operationId: 'op-pub-update-default-1',
      productId: pubDefault.data.productId,
      title: '更新草稿仍不上架',
      headImgs: ['https://mmecimage.cn/p/wx-test-default/a1.jpg', 'https://mmecimage.cn/p/wx-test-default/a2.jpg', 'https://mmecimage.cn/p/wx-test-default/a3.jpg'],
      cats: ['100', '101', '102'],
      skus: [{ outSkuId: 's1', salePrice: 1990, stock: 10 }],
    });
    assert.equal(pubUpdateDefault.success, true);
    assert.equal(pubUpdateDefault.data.listed, false);
    const updCall = [...mockWeChat.state.calls].reverse().find((c) => c.path === '/channels/ec/product/update');
    assert.equal(updCall.body.listing, 0);
    assert.ok(!mockWeChat.state.calls.some((c) => c.path === '/channels/ec/product/listing'));

    // 显式 autoList=true 时调用 listingproduct 上架
    const pubLive = await callTool(mcpBase, 'publish_product', {
      operationId: 'op-pub-live-1',
      title: '显式上架商品',
      headImgs: ['https://mmecimage.cn/p/wx-test-default/b1.jpg', 'https://mmecimage.cn/p/wx-test-default/b2.jpg', 'https://mmecimage.cn/p/wx-test-default/b3.jpg'],
      cats: ['100', '101', '102'],
      skus: [{ outSkuId: 's1', salePrice: 4990, stock: 20 }],
      autoList: true,
    });
    assert.equal(pubLive.success, true);
    assert.equal(pubLive.data.listed, true);
  }

  // 7) 从未上架草稿回查（免 operationId）：get_product_detail(dataType=3->2 回退)、list_drafts、search_products(includeDrafts)
  {
    const detail = await callTool(mcpBase, 'get_product_detail', { productId: draftId1 });
    assert.equal(detail.success, true, JSON.stringify(detail));
    assert.equal(detail.data.productId, draftId1);
    assert.equal(detail.data.online, false);
    assert.equal(detail.data.hasDraft, true);
    assert.equal(detail.data.minPriceCents, 3990);
    assert.equal(detail.data.deliverMethod, 0);
    assert.deepEqual(detail.data.extraService, { seven_day_return: 1, freight_insurance: 0 });
    assert.match(detail.data.headVideos.video_url, /^https:\/\/173\.wxapp\.tc\.qq\.com\/mock\//);

    const drafts = await callTool(mcpBase, 'list_drafts', { keyword: '纯棉透气', onlyUnlisted: true });
    assert.equal(drafts.success, true);
    assert.equal(drafts.data.total, 1, JSON.stringify(drafts.data));
    assert.equal(drafts.data.items[0].productId, draftId1);
    assert.equal(drafts.data.items[0].online, false);

    const searchWithDrafts = await callTool(mcpBase, 'search_products', {
      includeDrafts: true,
      keyword: '纯棉透气',
    });
    assert.equal(searchWithDrafts.success, true);
    assert.equal(searchWithDrafts.data.total, 1);
    assert.equal(searchWithDrafts.data.items[0].productId, draftId1);
    assert.equal(searchWithDrafts.data.items[0].priceYuan, 39.9);
  }

  // 8) HMAC 鉴权 + X-Shop-Credential 多租户隔离
  {
    const credA = Buffer.from(JSON.stringify({ appId: 'wx-tenant-a', appSecret: 'sec-a' })).toString('base64url');
    const credB = Buffer.from(JSON.stringify({ appId: 'wx-tenant-b', appSecret: 'sec-b' })).toString('base64url');

    const signedPost = async (bodyObj, credHeader) => {
      const raw = Buffer.from(JSON.stringify(bodyObj));
      const ts = String(Math.floor(Date.now() / 1000));
      const nonce = crypto.randomUUID();
      const sig = sign({ secret: hmacSecret, method: 'POST', path: '/mcp', ts, nonce, body: raw, keyId: 'k1' });
      const res = await fetch(`${authBase}/mcp`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          Authorization: `MCP-HMAC keyId=k1,ts=${ts},nonce=${nonce},sig=${sig}`,
          'MCP-Protocol-Version': '2025-06-18',
          'X-Shop-Credential': credHeader,
        },
        body: raw,
      });
      return { status: res.status, json: await res.json() };
    };

    // WXSHOP_INCLUDE_GENERIC=true 环境变量默认放开通用工具
    const listEnv = await signedPost({ jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }, credA);
    assert.equal(listEnv.status, 200);
    assert.ok(listEnv.json.result.tools.length >= 295);

    const createA = await signedPost(
      {
        jsonrpc: '2.0',
        id: 2,
        method: 'tools/call',
        params: {
          name: 'save_product_draft',
          arguments: {
            operationId: 'op-hmac-a-1',
            title: '租户A专属草稿',
            headImgs: ['https://mmecimage.cn/p/wx-tenant-a/1.jpg', 'https://mmecimage.cn/p/wx-tenant-a/2.jpg', 'https://mmecimage.cn/p/wx-tenant-a/3.jpg'],
            cats: ['100', '101', '102'],
            skus: [{ outSkuId: 'sa', salePrice: 1200, stock: 5 }],
          },
        },
      },
      credA,
    );
    assert.equal(createA.json.result.structuredContent.success, true);

    const draftsB = await signedPost(
      {
        jsonrpc: '2.0',
        id: 3,
        method: 'tools/call',
        params: { name: 'list_drafts', arguments: {} },
      },
      credB,
    );
    assert.equal(draftsB.json.result.structuredContent.success, true);
    assert.equal(draftsB.json.result.structuredContent.data.total, 0, '租户 B 不得看到租户 A 的草稿');
  }

  // 9) 回归测试：>200 次只读调用不挤出草稿；10020347 耗尽返回 50002 可重试；HTTPS 302 重定向 SSRF 与流式超大被拒
  {
    for (let i = 0; i < 205; i += 1) {
      const ro = await callTool(mcpBase, 'get_publish_status', { productId: draftId1 });
      assert.equal(ro.success, true);
    }

    const draftsAfterReads = await callTool(mcpBase, 'list_drafts', { keyword: '纯棉透气', onlyUnlisted: true });
    assert.equal(draftsAfterReads.success, true);
    assert.equal(draftsAfterReads.data.total, 1, '205 次只读调用后 list_drafts 仍应找到草稿');
    assert.equal(draftsAfterReads.data.items[0].productId, draftId1);

    const searchAfterReads = await callTool(mcpBase, 'search_products', {
      includeDrafts: true,
      keyword: '纯棉透气',
    });
    assert.equal(searchAfterReads.success, true);
    assert.equal(searchAfterReads.data.total, 1, '205 次只读调用后 search_products(includeDrafts) 仍应找到草稿');
    assert.equal(searchAfterReads.data.items[0].productId, draftId1);

    // 10020347 转码轮询耗尽 -> retryable 50002
    mockWeChat.state.forceTranscodingForever = true;
    try {
      const pollTimeout = await callTool(mcpBase, 'upload_media', {
        operationId: 'op-vid-poll-timeout',
        source: mp4Path,
      });
      assert.equal(pollTimeout.success, false);
      assert.equal(pollTimeout.error.code, CODES.UPSTREAM_TIMEOUT);
      assert.equal(pollTimeout.error.retryable, true);
    } finally {
      mockWeChat.state.forceTranscodingForever = false;
    }

    // HTTPS 302 重定向到内网 HTTP + 流式超限响应
    let internalHits = 0;
    const internalTarget = http.createServer((req, res) => {
      internalHits += 1;
      res.end('internal-secret');
    });
    await new Promise((resolve) => internalTarget.listen(0, '127.0.0.1', resolve));
    const internalPort = internalTarget.address().port;

    const derLen = (len) => {
      if (len < 0x80) return Buffer.from([len]);
      const bytes = [];
      let n = len;
      while (n > 0) {
        bytes.unshift(n & 0xff);
        n >>= 8;
      }
      return Buffer.from([0x80 | bytes.length, ...bytes]);
    };
    const derTag = (tag, content) => {
      const buf = Buffer.isBuffer(content) ? content : Buffer.concat(content);
      return Buffer.concat([Buffer.from([tag]), derLen(buf.length), buf]);
    };
    const seq = (...items) => derTag(0x30, items);
    const set = (...items) => derTag(0x31, items);
    const int = (buf) => {
      const b = Buffer.isBuffer(buf) ? buf : Buffer.from(buf);
      return derTag(0x02, (b[0] & 0x80) !== 0 ? Buffer.concat([Buffer.from([0]), b]) : b);
    };
    const oid = (bytes) => derTag(0x06, Buffer.from(bytes));
    const utf8 = (s) => derTag(0x0c, Buffer.from(s, 'utf8'));
    const utcTime = (s) => derTag(0x17, Buffer.from(s, 'ascii'));
    const bitStr = (buf) => derTag(0x03, Buffer.concat([Buffer.from([0]), buf]));
    const ctx = (n, inner) => derTag(0xa0 | n, [inner]);

    const { publicKey, privateKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
    const spki = publicKey.export({ type: 'spki', format: 'der' });
    const algId = seq(oid([0x2a, 0x86, 0x48, 0xce, 0x3d, 0x04, 0x03, 0x02]));
    const name = seq(set(seq(oid([0x55, 0x04, 0x03]), utf8('127.0.0.1'))));
    const validity = seq(utcTime('250101000000Z'), utcTime('350101000000Z'));
    const tbs = seq(ctx(0, int([2])), int([1]), algId, name, validity, name, spki);
    const sig = crypto.sign('sha256', tbs, privateKey);
    const certDer = seq(tbs, algId, bitStr(sig));
    const b64 = certDer.toString('base64').match(/.{1,64}/g).join('\n');
    const cert = `-----BEGIN CERTIFICATE-----\n${b64}\n-----END CERTIFICATE-----\n`;
    const key = privateKey.export({ type: 'pkcs8', format: 'pem' });

    const redirectServer = https.createServer({ cert, key }, (req, res) => {
      if (req.url === '/redirect-internal.mp4') {
        res.writeHead(302, { Location: `http://127.0.0.1:${internalPort}/secret.mp4` });
        res.end();
        return;
      }
      if (req.url === '/redirect-imds.mp4') {
        res.writeHead(302, { Location: 'https://169.254.169.254/latest/meta-data/' });
        res.end();
        return;
      }
      if (req.url === '/redirect-fallback-big.png') {
        res.writeHead(200, { 'Content-Type': 'image/png' });
        res.write(Buffer.alloc(700, 0x89));
        res.write(Buffer.alloc(700, 0x50));
        res.end();
        return;
      }
      res.writeHead(404);
      res.end();
    });
    await new Promise((resolve) => redirectServer.listen(0, '127.0.0.1', resolve));
    const httpsPort = redirectServer.address().port;

    const ssrfDataDir = path.join(tempRoot, 'data-ssrf');
    const ssrfApp = await startServer(
      {
        WXSHOP_HOST: '127.0.0.1',
        WXSHOP_PORT: '0',
        WXSHOP_API_BASE: mockWeChat.baseUrl,
        WXSHOP_AUTH_DISABLED: 'true',
        WXSHOP_APP_ID: 'wx-test-ssrf',
        WXSHOP_APP_SECRET: 'sec-test-ssrf',
        MCP_SHOP_DATA_DIR: ssrfDataDir,
        WXSHOP_UPLOAD_HOSTS: '127.0.0.1',
        WXSHOP_MAX_IMAGE_BYTES: '1024',
      },
      { logger: silent },
    );

    const prevTls = process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';
    try {
      const ssrfBase = `http://127.0.0.1:${ssrfApp.address.port}`;

      const redirHttp = await callTool(ssrfBase, 'upload_media', {
        operationId: 'op-ssrf-redir-http',
        source: `https://127.0.0.1:${httpsPort}/redirect-internal.mp4`,
      });
      assert.equal(redirHttp.success, false);
      assert.equal(redirHttp.error.code, CODES.URL_NOT_ALLOWED);
      assert.equal(internalHits, 0, '302 重定向到内网 HTTP 时绝不能触达内网目标');

      const redirImds = await callTool(ssrfBase, 'upload_media', {
        operationId: 'op-ssrf-redir-imds',
        source: `https://127.0.0.1:${httpsPort}/redirect-imds.mp4`,
      });
      assert.equal(redirImds.success, false);
      assert.equal(redirImds.error.code, CODES.URL_NOT_ALLOWED);

      const bigStream = await callTool(ssrfBase, 'upload_media', {
        operationId: 'op-ssrf-stream-big',
        source: `https://127.0.0.1:${httpsPort}/redirect-fallback-big.png`,
      });
      assert.equal(bigStream.success, false);
      assert.equal(bigStream.error.code, CODES.PAYLOAD_TOO_LARGE);
    } finally {
      if (prevTls === undefined) delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
      else process.env.NODE_TLS_REJECT_UNAUTHORIZED = prevTls;
      await ssrfApp.close();
      await new Promise((resolve) => redirectServer.close(resolve));
      await new Promise((resolve) => internalTarget.close(resolve));
    }
  }
});
