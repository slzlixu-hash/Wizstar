'use strict';

import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import fs from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { test } from 'node:test';
import iconv from 'iconv-lite';

import { LIMITS, normalizeTransport } from '../../src/config.js';
import { ContractError, ERROR_CODES } from '../../src/core/errors.js';
import { parseMtop, offersFromMtopText } from '../../src/mtop.js';
import { decodeDescPayloadEntry } from '../../src/parsers/offer-parser.js';
import { buildSearchUrl } from '../../src/tools/search.js';
import { createExtensionTransport, EXTENSION_CMD_TIMEOUTS } from '../../src/transport/extension-transport.js';
import { createTransport } from '../../src/transport/index.js';

const execFileAsync = promisify(execFile);

test('config：Z1688_TRANSPORT 默认 extension，支持 ego/ext/pw/playwright/auto，Z1688_MODE=mock 优先级最高', async () => {
  assert.equal(normalizeTransport(undefined), 'extension');
  assert.equal(normalizeTransport(''), 'extension');
  assert.equal(normalizeTransport('ego'), 'extension');
  assert.equal(normalizeTransport('ext'), 'extension');
  assert.equal(normalizeTransport('extension'), 'extension');
  assert.equal(normalizeTransport('pw'), 'playwright');
  assert.equal(normalizeTransport('playwright'), 'playwright');
  assert.equal(normalizeTransport('auto'), 'auto');
  assert.throws(() => normalizeTransport('invalid-mode'), /不支持的 Z1688_TRANSPORT/);

  const { stdout } = await execFileAsync(
    process.execPath,
    [
      '--input-type=module',
      '-e',
      "import { MOCK_MODE, TRANSPORT } from './src/config.js'; console.log(JSON.stringify({ MOCK_MODE, mode: TRANSPORT.mode, wsPath: TRANSPORT.wsPath, heartbeatMs: TRANSPORT.heartbeatMs, idleTimeoutMs: TRANSPORT.idleTimeoutMs, pageCooldownMs: TRANSPORT.pageCooldownMs }));",
    ],
    {
      cwd: path.resolve(import.meta.dirname, '../..'),
      env: { ...process.env, Z1688_MODE: 'mock', Z1688_TRANSPORT: 'ego', Z1688_PAGE_COOLDOWN_MS: '1500' },
    },
  );
  const parsed = JSON.parse(stdout.trim());
  assert.equal(parsed.MOCK_MODE, true);
  assert.equal(parsed.mode, 'extension');
  assert.equal(parsed.wsPath, '/ws');
  assert.equal(parsed.heartbeatMs, 15000);
  assert.equal(parsed.idleTimeoutMs, 45000);
  assert.equal(parsed.pageCooldownMs, 1500);
});

test('extension-transport：断连时 checkLogin 返回结构化离线状态，实时采集抛 50001 且提示 extension 目录', async () => {
  const disconnectedBridge = { state: () => ({ connected: false }) };
  const ext = createExtensionTransport({ bridge: disconnectedBridge, pageCooldownMs: 0 });

  const chk = await ext.checkLogin({ probeOnline: true });
  assert.equal(chk.ok, true);
  assert.equal(chk.loggedIn, false);
  assert.equal(chk.state, 'extension_disconnected');
  assert.equal(chk.extensionConnected, false);

  for (const fn of [
    () => ext.searchProducts({ query: '宠物衣服' }),
    () => ext.searchByImage({ image: 'https://example.com/a.jpg' }),
    () => ext.getOffer({ offerId: '674199987929' }),
    () => ext.login({ timeoutSec: 30 }),
  ]) {
    await assert.rejects(
      fn,
      (err) =>
        err instanceof ContractError &&
        err.code === ERROR_CODES.UPSTREAM_NETWORK &&
        err.retryable === true &&
        err.message.includes('tools\\mcp-1688\\extension'),
    );
  }
});

test('extension-transport：getOffer 无损解码 GBK base64、提取 priceTiers、过滤非商品图并透传 41001 RISK_CONTROL', async (t) => {
  const gbkHtml = 'var offer_details={"content":"<p>纯棉透气宠物卫衣</p><img src=\\"//cbu01.alicdn.com/img/ibank/detail_gbk.jpg\\"/><img src=\\"https://img.alicdn.com/imgextra/i2/O1CN01_!!600-2-gg_dtc.png\\"/>"};';
  const gbkBase64 = iconv.encode(gbkHtml, 'gbk').toString('base64');
  assert.equal(decodeDescPayloadEntry({ base64: gbkBase64, contentType: 'application/javascript' }), gbkHtml);

  const mediaDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-media-'));
  const tmpPng = path.join(mediaDir, `mcp1688-img-${Date.now()}.png`);
  await fs.writeFile(tmpPng, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  t.after(() => fs.rm(mediaDir, { recursive: true, force: true }).catch(() => {}));

  const calls = [];
  const sleepCalls = [];
  const fakeBridge = {
    state: () => ({ connected: true }),
    async call(action, params) {
      calls.push({ action, params });
      if (action === 'get_offer') {
        return {
          url: 'https://detail.1688.com/offer/777001.html',
          mtopRaws: [
            `mtopjsonp1(${JSON.stringify({
              data: {
                skuSelectorBizModel: {
                  sellerLoginId: '测试萌宠工厂',
                  skuPriceScale: '¥12.50',
                  skuMultiPriceScale: '¥10.80',
                  skuProps: [{ prop: '颜色', value: [{ name: '米白', imageUrl: '//cbu01.alicdn.com/white.jpg' }] }],
                  skuInfoMap: {
                    米白: { skuId: 9001, price: '12.50', multiPrice: '10.80', canBookCount: 88 },
                  },
                  skuSelectorModel: {
                    mainImageList: [
                      { fullPathImageURI: 'https://cbu01.alicdn.com/m1.jpg' },
                      { fullPathImageURI: 'https://cbu01.alicdn.com/m1.jpg_.webp?x=1' },
                      { fullPathImageURI: 'https://img.alicdn.com/O1CN01_!!600-2-tps-20-20.png' },
                    ],
                    tradeModel: {
                      beginAmount: 2,
                      offerPriceModel: {
                        currentPrices: [
                          { beginAmount: 2, price: '12.50' },
                          { beginAmount: 50, price: '10.80' },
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
            documentTitle: '宠物卫衣 - 阿里巴巴',
            contextData: { productTitle: { fields: { title: '秋冬纯棉宠物卫衣' } } },
            locationText: '浙江省金华市',
          },
        };
      }
      if (action === 'search_products') {
        return {
          url: params.searchUrl,
          mtopTexts: [
            `mtopjsonp1(${JSON.stringify({
              data: { data: { OFFER: { items: [{ data: { offerId: '777001', title: '宠物卫衣', priceInfo: { price: '10.80' } } }] } } },
            })})`,
          ],
        };
      }
      if (action === 'search_by_image') {
        return {
          imageId: '880011',
          resultUrl: 'https://s.1688.com/selloffer/offer_search.htm?imageId=880011',
          mtopTexts: [
            `mtopjsonp2(${JSON.stringify({
              data: { data: { OFFER: { items: [{ data: { offerId: '777002', title: '相似款卫衣', priceInfo: { price: '11.20' } } }] } } },
            })})`,
          ],
        };
      }
      if (action === 'check_login') {
        return {
          ok: true,
          loggedIn: true,
          state: 'ok',
          cookieCount: 5,
          cookiePresent: { cookie2: true, unb: true, _tb_token_: true, __cn_logon__: false },
          secretLeakAttempt: 'MUST_BE_STRIPPED',
        };
      }
      if (action === 'ensure_login') {
        return { ok: true, loggedIn: true, url: 'https://www.1688.com/' };
      }
      return {};
    },
  };

  const ext = createExtensionTransport({
    bridge: fakeBridge,
    pageCooldownMs: 25,
    allowedImageDirs: [mediaDir],
    sleepFn: async (ms) => {
      sleepCalls.push(ms);
    },
  });

  const offer = await ext.getOffer({ offerId: '777001' });
  assert.equal(offer.title, '秋冬纯棉宠物卫衣');
  assert.ok(!offer.description.includes('\uFFFD'));
  assert.ok(offer.description.includes('纯棉透气宠物卫衣'));
  assert.deepEqual(offer.mainImages, ['https://cbu01.alicdn.com/m1.jpg']);
  assert.deepEqual(offer.detailImages, ['https://cbu01.alicdn.com/img/ibank/detail_gbk.jpg']);
  assert.deepEqual(offer.priceTiers, [
    { beginAmount: 2, price: 12.5 },
    { beginAmount: 50, price: 10.8 },
  ]);
  assert.equal(offer.skus[0].skuId, '9001');

  const search = await ext.searchProducts({ query: '宠物衣服', max: 10, sort: 'price-asc' });
  assert.equal(search.offers[0].offerId, '777001');
  assert.ok(sleepCalls.length >= 1, '连续操作应触发 pageCooldownMs 冷却');

  const imgRes = await ext.searchByImage({ image: tmpPng, max: 5 });
  assert.equal(imgRes.imageId, '880011');
  assert.equal(imgRes.offers[0].offerId, '777002');
  const imgCall = calls.find((c) => c.action === 'search_by_image');
  assert.equal(imgCall.params.mimeType, 'image/png');
  assert.ok(imgCall.params.imageBase64.length > 5);

  const loginState = await ext.checkLogin({ probeOnline: true });
  assert.equal(loginState.loggedIn, true);
  assert.equal(loginState.secretLeakAttempt, undefined);

  const ensureRes = await ext.login({ timeoutSec: 30 });
  assert.equal(ensureRes.loggedIn, true);
});

test('transport auto 模式：仅在分发前选择，extension 抛出 41001/50001 后绝不降级 Playwright', async () => {
  let connected = true;
  let pwCalled = 0;
  let extError = new ContractError(
    ERROR_CODES.AUTH_FAILED,
    'RISK_CONTROL：命中 1688 滑块验证（punish 页）',
    { retryable: false },
  );

  const transport = createTransport({
    mode: 'auto',
    bridge: { state: () => ({ connected }) },
    extensionTransport: {
      async searchProducts() {
        throw extError;
      },
      async searchByImage() {
        return { offers: [] };
      },
      async getOffer() {
        return {};
      },
      async checkLogin() {
        return { ok: true, loggedIn: true };
      },
      async login() {
        return { ok: true, loggedIn: true };
      },
    },
    playwrightTransport: {
      async searchProducts({ query }) {
        pwCalled += 1;
        return { query, sort: 'relevance', url: 'https://s.1688.com', total: 0, offers: [] };
      },
    },
  });

  // 1) connected=true -> 选中 extension；即使抛 41001 RISK_CONTROL 也绝不降级到 playwright
  assert.equal(transport.effectiveMode(), 'extension');
  await assert.rejects(
    () => transport.searchProducts({ query: '宠物' }),
    (e) => e.code === ERROR_CODES.AUTH_FAILED && e.retryable === false && e.message.includes('滑块'),
  );
  assert.equal(pwCalled, 0);

  // 2) extension 抛 50001 同样绝不静默降级到 playwright
  extError = new ContractError(ERROR_CODES.UPSTREAM_NETWORK, '网络超时', { retryable: true });
  await assert.rejects(
    () => transport.searchProducts({ query: '宠物' }),
    (e) => e.code === ERROR_CODES.UPSTREAM_NETWORK && e.retryable === true,
  );
  assert.equal(pwCalled, 0);

  // 3) 分发前即处于断连态 -> 路由到 playwright
  connected = false;
  assert.equal(transport.effectiveMode(), 'playwright');
  const pwRes = await transport.searchProducts({ query: '宠物' });
  assert.equal(pwCalled, 1);
  assert.equal(pwRes.query, '宠物');
});

test('extension-transport 超时与 config LIMITS.toolTimeoutMs 对齐（90s~110s <= 120s），buildSearchUrl 严格单斜杠', async (t) => {
  for (const val of [
    EXTENSION_CMD_TIMEOUTS.searchProducts,
    EXTENSION_CMD_TIMEOUTS.searchByImage,
    EXTENSION_CMD_TIMEOUTS.getOffer,
  ]) {
    assert.ok(val >= 90_000 && val <= 110_000 && val <= LIMITS.toolTimeoutMs, `timeoutMs=${val} 超出 [90000, 110000]`);
  }

  const searchUrl = buildSearchUrl('宠物衣服', 'price-asc');
  assert.ok(searchUrl.startsWith('https://s.1688.com/selloffer/offer_search.htm?'));
  assert.ok(!searchUrl.includes('//selloffer'));

  const mediaDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-timeout-dir-'));
  const tmpPng = path.join(mediaDir, `mcp1688-timeout-${Date.now()}.png`);
  await fs.writeFile(tmpPng, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  t.after(() => fs.rm(mediaDir, { recursive: true, force: true }).catch(() => {}));

  const seenOpts = [];
  const bridge = {
    state: () => ({ connected: true }),
    async call(action, _params, opts) {
      seenOpts.push({ action, timeoutMs: opts?.timeoutMs });
      if (action === 'search_products') return { url: searchUrl, mtopTexts: [] };
      if (action === 'search_by_image') return { imageId: '1', resultUrl: '', mtopTexts: [] };
      if (action === 'get_offer') return { url: 'https://detail.1688.com/offer/1.html', mtopRaws: [], dom: {} };
      return {};
    },
  };

  const ext = createExtensionTransport({ bridge, pageCooldownMs: 0, allowedImageDirs: [mediaDir] });
  await ext.searchProducts({ query: '宠物衣服' });
  await ext.searchByImage({ image: tmpPng });
  await ext.getOffer({ offerId: '123456' });

  for (const item of seenOpts) {
    assert.ok(
      item.timeoutMs >= 90_000 && item.timeoutMs <= LIMITS.toolTimeoutMs,
      `${item.action} timeoutMs=${item.timeoutMs} 未对齐`,
    );
  }
});

test('mtop.js：parseMtop 与 offersFromMtopText 支持 reqTppId_32517_getOfferList1(...) 与 data.OFFER.items', () => {
  const sampleItem = {
    data: {
      offerId: '912345678',
      title: '冬季加绒<font color="red">宠物</font>卫衣',
      priceInfo: { price: '14.50' },
      shop: { text: '金华萌宠制衣厂', tpYear: '6' },
      province: '浙江',
      city: '金华',
    },
  };

  const jsonpNested = `reqTppId_32517_getOfferList1(${JSON.stringify({
    data: { data: { OFFER: { items: [sampleItem] } } },
  })});`;
  assert.equal(parseMtop(jsonpNested).data.data.OFFER.items.length, 1);
  const offers1 = offersFromMtopText(jsonpNested);
  assert.equal(offers1.length, 1);
  assert.equal(offers1[0].offerId, '912345678');
  assert.equal(offers1[0].title, '冬季加绒宠物卫衣');
  assert.equal(offers1[0].price.min, 14.5);

  const jsonpShallow = `/**/ reqTppId_32517_getOfferList2(${JSON.stringify({
    data: { OFFER: { items: [sampleItem] } },
  })})`;
  const offers2 = offersFromMtopText(jsonpShallow);
  assert.equal(offers2.length, 1);
  assert.equal(offers2[0].offerId, '912345678');
});

test('T5-02: extension-transport searchByImage 拦截 SSRF URL、重定向、非安全协议与越权/伪造本地文件', async (t) => {
  let ssrfHits = 0;
  let bridgeCalls = 0;
  const secretServer = http.createServer((_req, res) => {
    ssrfHits += 1;
    res.writeHead(200, { 'content-type': 'image/png' });
    res.end(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  });
  await new Promise((resolve) => secretServer.listen(0, '127.0.0.1', resolve));
  const secretPort = secretServer.address().port;

  const allowedDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-t502-allow-'));
  const outsideDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-t502-out-'));
  const outsideTxt = path.join(outsideDir, 'secret.txt');
  const outsidePng = path.join(outsideDir, 'outside.png');
  const spoofedPng = path.join(allowedDir, 'spoof.png');
  await fs.writeFile(outsideTxt, 'PRIVATE_FILE_CONTENT');
  await fs.writeFile(outsidePng, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  await fs.writeFile(spoofedPng, 'not-really-a-png');

  t.after(async () => {
    await new Promise((resolve) => secretServer.close(resolve));
    await fs.rm(allowedDir, { recursive: true, force: true }).catch(() => {});
    await fs.rm(outsideDir, { recursive: true, force: true }).catch(() => {});
  });

  let fetchCount = 0;
  const fakeBridge = {
    state: () => ({ connected: true }),
    async call() {
      bridgeCalls += 1;
      return {};
    },
  };

  const ext = createExtensionTransport({
    bridge: fakeBridge,
    pageCooldownMs: 0,
    allowedImageDirs: [allowedDir],
    fetchFn: async (url, opts) => {
      fetchCount += 1;
      if (String(url).includes('/redirect-loopback')) {
        assert.equal(opts.redirect, 'manual');
        return new Response(null, {
          status: 302,
          headers: { location: `http://127.0.0.1:${secretPort}/secret.png` },
        });
      }
      return await fetch(url, opts);
    },
    dnsLookup: async (host) => {
      if (host === 'public.example.test') return [{ address: '93.184.216.34', family: 4 }];
      if (host === 'rebinding.example.test') return [{ address: '127.0.0.1', family: 4 }];
      return [{ address: '93.184.216.34', family: 4 }];
    },
  });

  // 1) 回环 / 元数据 / 内网 / 重绑定 / 非 http(s) 协议必须在调用 fetch 与 bridge 前拒绝
  for (const badUrl of [
    `http://127.0.0.1:${secretPort}/secret.png`,
    'http://169.254.169.254/latest/meta-data',
    'http://10.0.0.1/internal.png',
    'http://[::ffff:127.0.0.1]/a.png',
    'http://rebinding.example.test/a.png',
    'file:///C:/Windows/win.ini',
  ]) {
    await assert.rejects(
      () => ext.searchByImage({ image: badUrl }),
      (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
    );
  }
  assert.equal(fetchCount, 0);

  // 2) 公网 URL 302 重定向到 127.0.0.1 必须拦截且不打到 secretServer
  await assert.rejects(
    () => ext.searchByImage({ image: 'https://public.example.test/redirect-loopback' }),
    (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
  );
  assert.equal(ssrfHits, 0);

  // 3) 允许目录外的 .txt、允许目录外的真实 .png、以及允许目录内伪装魔数的 .png 均须拒绝
  for (const badLocal of [outsideTxt, outsidePng, spoofedPng, 'relative.png']) {
    await assert.rejects(
      () => ext.searchByImage({ image: badLocal }),
      (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
    );
  }
  assert.equal(bridgeCalls, 0);
});
