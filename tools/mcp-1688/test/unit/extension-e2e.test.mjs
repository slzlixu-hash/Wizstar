'use strict';

import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import iconv from 'iconv-lite';

import { createAdapters } from '../../src/adapters/index.js';
import { createBridge, FrameDecoder } from '../../src/bridge/ws-bridge.js';
import { ERROR_CODES } from '../../src/core/errors.js';
import { createHttpServer } from '../../src/http/server.js';
import { openLedger } from '../../src/ledger/db.js';
import { createCredentialRegistry } from '../../src/security/credentials.js';
import { collectOfferDomData } from '../../src/shared/offer-dom-collector.js';
import { createTransport } from '../../src/transport/index.js';

function createMaskedFrame(opcode, payloadBuf) {
  const maskKey = crypto.randomBytes(4);
  const body = Buffer.isBuffer(payloadBuf) ? payloadBuf : Buffer.from(String(payloadBuf ?? ''), 'utf8');
  const len = body.length;
  let header;
  if (len < 126) {
    header = Buffer.alloc(2);
    header[1] = 0x80 | len;
  } else if (len < 65536) {
    header = Buffer.alloc(4);
    header[1] = 0x80 | 126;
    header.writeUInt16BE(len, 2);
  } else {
    header = Buffer.alloc(10);
    header[1] = 0x80 | 127;
    header.writeBigUInt64BE(BigInt(len), 2);
  }
  header[0] = 0x80 | (opcode & 0x0f);
  const masked = Buffer.from(body);
  for (let i = 0; i < masked.length; i += 1) masked[i] ^= maskKey[i % 4];
  return Buffer.concat([header, maskKey, masked]);
}

function startMockExtensionWsClient(port, handler) {
  return new Promise((resolve, reject) => {
    const key = crypto.randomBytes(16).toString('base64');
    const socket = net.createConnection({ host: '127.0.0.1', port });
    const decoder = new FrameDecoder(16 * 1024 * 1024);
    let handshakeDone = false;
    let rawHead = '';
    let generation = 0;

    const sendJson = (obj) => {
      if (!socket.destroyed) socket.write(createMaskedFrame(0x1, JSON.stringify(obj)));
    };

    const handleFrame = async (msg) => {
      if (msg.control === 'ping') {
        socket.write(createMaskedFrame(0xa, msg.payload));
        return;
      }
      if (!msg.json) return;
      const m = msg.json;
      if (m.type === 'CHALLENGE') {
        generation = m.generation;
        sendJson({
          type: 'HELLO',
          channelToken: m.channelToken,
          generation,
          clientId: 'Z1688-E2E-MOCK',
          extensionVersion: '1.0.0',
          tabs: [{ id: 101, url: 'https://www.1688.com/', title: '1688', active: true }],
          loggedIn: true,
        });
      } else if (m.type === 'HELLO_ACK') {
        resolve({
          close() {
            try {
              socket.write(createMaskedFrame(0x8, Buffer.alloc(0)));
            } catch {
              /* ignore */
            }
            socket.destroy();
          },
        });
      } else if (m.type === 'PING') {
        sendJson({ type: 'PONG', generation, ts: m.ts });
      } else if (m.type === 'CMD') {
        try {
          const payload = await handler(m.action, m.params);
          sendJson({ type: 'RESULT', commandId: m.commandId, generation, payload });
        } catch (err) {
          sendJson({
            type: 'ERROR',
            commandId: m.commandId,
            generation,
            error: {
              code: err.code || null,
              message: err.message,
              retryable: Boolean(err.retryable),
              details: err.details || null,
            },
          });
        }
      }
    };

    socket.on('connect', () => {
      socket.write(
        [
          'GET /ws HTTP/1.1',
          `Host: 127.0.0.1:${port}`,
          'Upgrade: websocket',
          'Connection: Upgrade',
          `Sec-WebSocket-Key: ${key}`,
          'Sec-WebSocket-Version: 13',
          'Origin: chrome-extension://mock-ego-extension-id',
          '',
          '',
        ].join('\r\n'),
      );
    });

    socket.on('data', async (chunk) => {
      if (!handshakeDone) {
        rawHead += chunk.toString('latin1');
        const idx = rawHead.indexOf('\r\n\r\n');
        if (idx < 0) return;
        const rest = Buffer.from(rawHead.slice(idx + 4), 'latin1');
        handshakeDone = true;
        if (rest.length) {
          for (const m of decoder.push(rest)) await handleFrame(m);
        }
        return;
      }
      for (const m of decoder.push(chunk)) await handleFrame(m);
    });

    socket.on('error', reject);
  });
}

test('extension/manifest.json 仅引用存在的文件且结构合规', async () => {
  const extDir = path.resolve(import.meta.dirname, '../../extension');
  const manifest = JSON.parse(await fs.readFile(path.join(extDir, 'manifest.json'), 'utf8'));
  assert.equal(manifest.manifest_version, 3);
  assert.ok(manifest.permissions.includes('alarms'));
  assert.ok(manifest.permissions.includes('cookies'));
  assert.ok(manifest.permissions.includes('scripting'));
  assert.ok(manifest.background?.service_worker);
  await fs.access(path.join(extDir, manifest.background.service_worker));
  for (const cs of manifest.content_scripts || []) {
    for (const file of cs.js || []) {
      await fs.access(path.join(extDir, file));
    }
  }
});

test('shared/offer-dom-collector.js：支持 Shadow DOM、同源 iframe 与 window.context.result.data 提取', () => {
  const shadowImg = { getAttribute: (k) => (k === 'data-src' ? '//cbu01.alicdn.com/shadow-detail.jpg' : null) };
  const iframeImg = { getAttribute: (k) => (k === 'src' ? 'https://cbu01.alicdn.com/iframe-detail.jpg' : null) };
  const shadowHost = {
    tagName: 'DIV',
    id: 'detail-shadow-host',
    className: 'detail-desc-wrapper',
    shadowRoot: {
      querySelectorAll: (sel) => (sel === 'img' ? [shadowImg] : []),
      innerText: '来自 ShadowDOM 的详情文本',
    },
  };
  const iframeEl = {
    tagName: 'IFRAME',
    contentDocument: {
      body: {
        querySelectorAll: (sel) => (sel === 'img' ? [iframeImg] : []),
        innerText: '来自同源 iframe 的详情文本',
      },
    },
  };
  const detailContainer = {
    querySelectorAll: (sel) => (sel === '*' ? [shadowHost, iframeEl] : []),
    innerText: '',
  };

  const prevWindow = globalThis.window;
  const prevDocument = globalThis.document;
  globalThis.window = {
    context: {
      result: {
        data: {
          productTitle: { fields: { title: '共享提取器宠物卫衣', shopInfo: { companyName: '金华测试工厂' } } },
          description: { fields: { detailUrl: '//descnew.taobao.com/i8/123.desc' } },
          gallery: { fields: { mainImage: ['https://cbu01.alicdn.com/ctx-main.jpg'] } },
        },
      },
    },
    FE_GLOBALS: { offerLoginId: 'login123', memberId: 'mem456' },
  };
  globalThis.document = {
    title: '共享提取器宠物卫衣 - 阿里巴巴',
    querySelector: () => null,
    querySelectorAll: (sel) => {
      if (sel === '#detail') return [detailContainer];
      if (sel === '*') return [shadowHost];
      return [];
    },
  };

  try {
    const dom = collectOfferDomData();
    assert.equal(dom.contextData.productTitle.fields.title, '共享提取器宠物卫衣');
    assert.equal(dom.contextData.description.fields.detailUrl, '//descnew.taobao.com/i8/123.desc');
    assert.ok(dom.detailImages.includes('//cbu01.alicdn.com/shadow-detail.jpg'));
    assert.ok(dom.detailImages.includes('https://cbu01.alicdn.com/iframe-detail.jpg'));
    assert.ok(dom.descriptionText.includes('ShadowDOM'));
    assert.ok(dom.descriptionText.includes('同源 iframe'));
  } finally {
    globalThis.window = prevWindow;
    globalThis.document = prevDocument;
  }
});

test('端到端回路：HTTP+WS 桥接 + 模拟扩展探针完成 search/image_search/get_offer(GBK)/check_login/punish/reload-extension', async (t) => {
  const bridge = createBridge({
    helloTimeoutMs: 2000,
    heartbeatMs: 15_000,
    idleTimeoutMs: 45_000,
    pageCooldownMs: 0,
    logger: { info() {}, warn() {} },
  });
  const transport = createTransport({ mode: 'extension', bridge, pageCooldownMs: 0 });
  const adapters = await createAdapters({ mock: false, transport, bridge });
  const ledger = openLedger({ path: ':memory:' });
  const credentials = createCredentialRegistry({ ttlSec: 300 });
  const server = createHttpServer({ adapters, ledger, credentials, bridge, transport });
  const addr = await server.listen({ host: '127.0.0.1', port: 0 });
  const baseUrl = `http://127.0.0.1:${addr.port}`;

  const imgDir = path.join(os.tmpdir(), 'mcp-1688-images');
  await fs.mkdir(imgDir, { recursive: true });
  const tmpPng = path.join(imgDir, `mcp1688-e2e-${Date.now()}.png`);
  await fs.writeFile(tmpPng, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));

  t.after(async () => {
    await fs.unlink(tmpPng).catch(() => {});
    bridge.close();
    await server.close();
    ledger.close();
  });

  // 1) 未连扩展时：GET /healthz 仍返回 200 OK 且 extension.connected === false
  const h0 = await (await fetch(`${baseUrl}/healthz`)).json();
  assert.equal(h0.status, 'ok');
  assert.equal(h0.mode, 'real');
  assert.equal(h0.transport, 'extension');
  assert.equal(h0.effectiveTransport, 'extension');
  assert.equal(h0.extension.connected, false);

  let nextRiskPunish = false;
  const gbkPayload = 'var offer_details={"content":"<p>加绒宠物卫衣GBK详情</p><img src=\\"//cbu01.alicdn.com/gbk_d1.jpg\\"/><img src=\\"https://img.alicdn.com/imgextra/i2/O1CN01_!!600-2-gg_dtc.png\\"/>"};';
  const gbkBase64 = iconv.encode(gbkPayload, 'gbk').toString('base64');

  const extClient = await startMockExtensionWsClient(addr.port, async (action, params) => {
    if (nextRiskPunish) {
      nextRiskPunish = false;
      const err = new Error('RISK_CONTROL：命中 1688 滑块验证（punish 页），请在 ego 浏览器中手动完成验证后重试');
      err.code = 41001;
      err.retryable = false;
      err.details = { state: 'blocked', url: 'https://detail.1688.com/punish?x5secdata=1' };
      throw err;
    }
    if (action === 'reload_extension') return { reloading: true };
    if (action === 'check_login') {
      return {
        ok: true,
        loggedIn: true,
        state: 'ok',
        probeOnline: params.probeOnline,
        probeUrl: params.probeUrl,
        finalUrl: 'https://www.1688.com/',
        status: 200,
        cookieCount: 4,
        cookiePresent: { cookie2: true, unb: true, _tb_token_: true, __cn_logon__: false },
      };
    }
    if (action === 'search_products') {
      return {
        url: params.searchUrl,
        mtopTexts: [
          `mtopjsonp1(${JSON.stringify({
            data: {
              data: {
                OFFER: {
                  items: [
                    { data: { offerId: '888001', title: '加绒宠物衣服', priceInfo: { price: '15.80' }, shop: { text: '萌宠工厂' } } },
                  ],
                },
              },
            },
          })})`,
        ],
      };
    }
    if (action === 'search_by_image') {
      assert.equal(params.mimeType, 'image/png');
      assert.ok(Buffer.from(params.imageBase64, 'base64').length === 8);
      return {
        imageId: '555666',
        resultUrl: 'https://s.1688.com/selloffer/offer_search.htm?imageId=555666',
        mtopTexts: [
          `mtopjsonp2(${JSON.stringify({
            data: {
              data: {
                OFFER: {
                  items: [{ data: { offerId: '888002', title: '图搜同款卫衣', priceInfo: { price: '14.50' } } }],
                },
              },
            },
          })})`,
        ],
      };
    }
    if (action === 'get_offer') {
      return {
        url: params.url,
        mtopRaws: [
          `mtopjsonp3(${JSON.stringify({
            data: {
              skuSelectorBizModel: {
                sellerLoginId: '义乌萌宠工厂',
                skuPriceScale: '¥16.80',
                skuMultiPriceScale: '¥14.80',
                skuProps: [{ prop: '尺码', value: [{ name: 'M', imageUrl: '//cbu01.alicdn.com/m.jpg' }] }],
                skuInfoMap: { M: { skuId: 3301, price: '16.80', multiPrice: '14.80', canBookCount: 300 } },
                skuSelectorModel: {
                  mainImageList: [
                    { fullPathImageURI: 'https://cbu01.alicdn.com/main1.jpg' },
                    { fullPathImageURI: 'https://cbu01.alicdn.com/main1.jpg_.webp?v=2' },
                  ],
                  tradeModel: {
                    beginAmount: 2,
                    offerPriceModel: {
                      currentPrices: [
                        { beginAmount: 2, price: '16.80' },
                        { beginAmount: 100, price: '14.80' },
                      ],
                    },
                  },
                },
              },
            },
          })})`,
        ],
        descBuffers: [{ base64: gbkBase64, contentType: 'application/javascript' }],
        dom: {
          documentTitle: '加绒宠物卫衣 - 阿里巴巴',
          contextData: { productTitle: { fields: { title: '加绒宠物卫衣秋冬款' } } },
          detailImages: ['https://cbu01.alicdn.com/shadow_d2.jpg'],
          locationText: '浙江 义乌',
        },
      };
    }
    throw new Error(`unexpected action ${action}`);
  });
  t.after(() => extClient.close());

  // 2) onStateChange 立即失效 healthCache -> /healthz 立即反映 connected: true
  const h1 = await (await fetch(`${baseUrl}/healthz`)).json();
  assert.equal(h1.extension.connected, true);
  assert.equal(h1.extension.clientId, 'Z1688-E2E-MOCK');

  let rpcId = 0;
  async function callMcpTool(name, args) {
    const res = await fetch(`${baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        accept: 'application/json, text/event-stream',
        'mcp-protocol-version': '2025-06-18',
      },
      body: JSON.stringify({ jsonrpc: '2.0', id: ++rpcId, method: 'tools/call', params: { name, arguments: args } }),
    });
    const json = await res.json();
    return JSON.parse(json.result.content[0].text);
  }

  // 3) search_products
  const sEnv = await callMcpTool('search_products', { query: '宠物衣服', max: 5 });
  assert.equal(sEnv.success, true);
  assert.equal(sEnv.data.offers[0].offerId, '888001');

  // 4) search_by_image
  const imgEnv = await callMcpTool('search_by_image', { image: tmpPng, max: 5 });
  assert.equal(imgEnv.success, true);
  assert.equal(imgEnv.data.imageId, '555666');
  assert.equal(imgEnv.data.offers[0].offerId, '888002');

  // 5) get_offer（GBK 无乱码 + Shadow DOM + 非商品图过滤 + _.webp 去重 + skus + priceTiers）
  const oEnv = await callMcpTool('get_offer', { offerId: '888001' });
  assert.equal(oEnv.success, true);
  assert.equal(oEnv.data.title, '加绒宠物卫衣秋冬款');
  assert.ok(oEnv.data.description.includes('加绒宠物卫衣GBK详情'));
  assert.ok(!oEnv.data.description.includes('\uFFFD'));
  assert.deepEqual(oEnv.data.mainImages, ['https://cbu01.alicdn.com/main1.jpg']);
  assert.deepEqual(oEnv.data.detailImages, [
    'https://cbu01.alicdn.com/gbk_d1.jpg',
    'https://cbu01.alicdn.com/shadow_d2.jpg',
  ]);
  assert.equal(oEnv.data.skus[0].skuId, '3301');
  assert.deepEqual(oEnv.data.priceTiers, [
    { beginAmount: 2, price: 16.8 },
    { beginAmount: 100, price: 14.8 },
  ]);

  // 6) 1688.session.check_login
  const chkEnv = await callMcpTool('1688.session.check_login', { probeOnline: true });
  assert.equal(chkEnv.success, true);
  assert.equal(chkEnv.data.loggedIn, true);
  assert.equal(chkEnv.data.cookiePresent.cookie2, true);

  // 7) RISK_CONTROL /punish -> 41001, retryable=false, 含 滑块/RISK_CONTROL
  nextRiskPunish = true;
  const riskEnv = await callMcpTool('get_offer', { offerId: '888001' });
  assert.equal(riskEnv.success, false);
  assert.equal(riskEnv.error.code, ERROR_CODES.AUTH_FAILED);
  assert.equal(riskEnv.error.retryable, false);
  assert.match(riskEnv.error.message, /滑块/);
  assert.match(riskEnv.error.message, /RISK_CONTROL/);

  // 8) POST /reload-extension -> 200 { ok: true, result: { reloading: true } }
  const relRes = await fetch(`${baseUrl}/reload-extension`, { method: 'POST' });
  assert.equal(relRes.status, 200);
  const relJson = await relRes.json();
  assert.deepEqual(relJson, { ok: true, result: { reloading: true } });
});
