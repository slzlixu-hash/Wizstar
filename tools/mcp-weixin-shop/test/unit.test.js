/**
 * 单元测试：node --test test/unit.test.js
 * 覆盖纯逻辑：签名、规范化哈希、账本状态机与租户隔离、租户凭证库、目录加载、SSRF。
 */

import test from 'node:test';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import http from 'node:http';
import https from 'node:https';
import { mkdtempSync, realpathSync, rmSync, statSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import { sign, HmacAuthenticator } from '../src/security/hmac.js';
import { canonicalize, computeRequestHash } from '../src/tools/executor.js';
import { toNumberOrString } from '../src/tools/semantic.js';
import { Ledger, BEGIN } from '../src/ledger.js';
import { TenantStore } from '../src/tenants.js';
import { loadCatalog } from '../src/catalog.js';
import { isBlockedAddress, validateSourceUrl } from '../src/wechat/ssrf.js';
import { loadConfig } from '../src/config.js';
import { ShopClient } from '../src/wechat/client.js';
import { parseImageDimensions, readValidatedLocalFile, resolveImageMedia, resolveVideoMedia } from '../src/wechat/media.js';
import { parseShopCredential } from '../src/http/server.js';
import { CODES, McpError } from '../src/errors.js';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const silent = { info() {}, warn() {}, error() {} };

function withTempDir(fn) {
  const dir = mkdtempSync(path.join(tmpdir(), 'mcp-shop-test-'));
  try {
    return fn(dir);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

async function withTempDirAsync(fn) {
  const dir = mkdtempSync(path.join(tmpdir(), 'mcp-shop-test-'));
  try {
    return await fn(dir);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test('HMAC：签名与校验串一致，篡改 body 后失败', () => {
  const secret = 's3cret';
  const body = Buffer.from(JSON.stringify({ a: 1 }));
  const ts = String(Math.floor(Date.now() / 1000));
  const sig = sign({ secret, method: 'POST', path: '/mcp', ts, nonce: 'n1', body, keyId: 'k1' });

  const auth = new HmacAuthenticator({
    enabled: true,
    clockSkewSeconds: 300,
    nonceTtlSeconds: 600,
    allowedIps: [],
    keys: [{ keyId: 'k1', secret }],
  });

  const header = `MCP-HMAC keyId=k1,ts=${ts},nonce=n1,sig=${sig}`;
  assert.equal(auth.verify({ method: 'POST', path: '/mcp', authorization: header, body }), null);

  const tampered = Buffer.from(JSON.stringify({ a: 2 }));
  const failed = auth.verify({ method: 'POST', path: '/mcp', authorization: header, body: tampered });
  assert.equal(failed.code, CODES.BAD_SIGNATURE);
});

test('HMAC：nonce 重放被判 41009', () => {
  const secret = 's3cret';
  const body = Buffer.from('{}');
  const ts = String(Math.floor(Date.now() / 1000));
  const sig = sign({ secret, method: 'POST', path: '/mcp', ts, nonce: 'dup', body, keyId: 'k1' });
  const auth = new HmacAuthenticator({
    enabled: true,
    clockSkewSeconds: 300,
    nonceTtlSeconds: 600,
    allowedIps: [],
    keys: [{ keyId: 'k1', secret }],
  });
  const header = `MCP-HMAC keyId=k1,ts=${ts},nonce=dup,sig=${sig}`;

  assert.equal(auth.verify({ method: 'POST', path: '/mcp', authorization: header, body }), null);
  assert.equal(auth.verify({ method: 'POST', path: '/mcp', authorization: header, body }).code, CODES.NONCE_REPLAY);
});

test('规范化哈希：键序无关、内容敏感、租户敏感、忽略幂等字段', () => {
  const a = computeRequestHash('wx-a', 't', { body: { b: 1, a: 2 }, operationId: 'op-1', traceId: 'x' });
  const b = computeRequestHash('wx-a', 't', { body: { a: 2, b: 1 }, operationId: 'op-2', traceId: 'y' });
  const c = computeRequestHash('wx-a', 't', { body: { a: 3, b: 1 }, operationId: 'op-1' });
  const d = computeRequestHash('wx-b', 't', { body: { a: 2, b: 1 }, operationId: 'op-1' });

  assert.equal(a, b, '键序/幂等字段不应影响哈希');
  assert.notEqual(a, c, '内容变化必须改变哈希');
  assert.notEqual(a, d, '不同租户必须得到不同哈希');
  assert.equal(canonicalize({ b: 1, a: [2, { d: 4, c: 3 }] }), '{"a":[2,{"c":3,"d":4}],"b":1}');
});

test('账本：同租户 new→replay→conflict，跨租户互不干扰', () =>
  withTempDir((dir) => {
    const ledger = new Ledger(dir);
    try {
      const exp = new Date(Date.now() + 86400000).toISOString();

      assert.equal(ledger.begin('wx-a', 'op-1', 'h1', 'tool', true, exp).kind, BEGIN.NEW);
      ledger.record({
        shopKey: 'wx-a',
        operationId: 'op-1',
        requestHash: 'h1',
        tool: 'tool',
        mutating: true,
        status: 'succeeded',
        response: JSON.stringify({ success: true }),
        expiresAt: exp,
      });

      const replay = ledger.begin('wx-a', 'op-1', 'h1', 'tool', true, exp);
      assert.equal(replay.kind, BEGIN.REPLAY);
      assert.equal(replay.entry.status, 'succeeded');
      assert.equal(ledger.begin('wx-a', 'op-1', 'h2', 'tool', true, exp).kind, BEGIN.CONFLICT);

      // 另一个租户用同一个 operationId 不该被判重
      assert.equal(ledger.begin('wx-b', 'op-1', 'h1', 'tool', true, exp).kind, BEGIN.NEW);

      assert.equal(ledger.list({ operationIds: ['op-1'], limit: 10 }).length, 2);
      assert.equal(ledger.list({ shopKeys: ['wx-b'], limit: 10 }).length, 1);
      assert.equal(ledger.count('wx-a'), 1);
      assert.equal(ledger.count(), 2);
    } finally {
      ledger.close();
    }
  }));

test('租户库：首次登记 → 只传 appId 复用 → 轮换 → 未知 appId 报 43011', () =>
  withTempDir((dir) => {
    const store = new TenantStore({ dataDir: dir, logger: silent });
    try {
      const first = store.resolve({
        credential: { appId: 'wx-1', appSecret: 's1', shopId: 'shop-1' },
      });
      assert.equal(first.registered, true);
      assert.equal(first.appSecret, 's1');
      assert.equal(store.count(), 1);

      const reuse = store.resolve({ credential: { appId: 'wx-1' } });
      assert.equal(reuse.appSecret, 's1');
      assert.equal(reuse.shopKey, 'wx-1');

      const rotated = store.resolve({ credential: { appId: 'wx-1', appSecret: 's2' } });
      assert.equal(rotated.appSecret, 's2');
      assert.equal(store.secretOf(store.get('wx-1')), 's2');

      assert.throws(
        () => store.resolve({ credential: { appId: 'wx-unknown' } }),
        (err) => err.code === CODES.UPSTREAM_CREDENTIAL,
      );

      // 默认租户兜底
      const fallback = store.resolve({
        credential: null,
        defaultTenant: { appId: 'wx-default', appSecret: 'sd' },
      });
      assert.equal(fallback.appId, 'wx-default');
      assert.equal(fallback.source, 'env');
    } finally {
      store.close();
    }
  }));

test('租户库：配置口令后 secret 落盘加密，仍能读回', () =>
  withTempDir((dir) => {
    const store = new TenantStore({ dataDir: dir, passphrase: 'passphrase-demo', logger: silent });
    try {
      store.resolve({ credential: { appId: 'wx-enc', appSecret: 'plain-secret' } });
      const row = store.get('wx-enc');
      assert.equal(Number(row.secret_enc), 1);
      assert.ok(!String(row.app_secret).includes('plain-secret'), '落盘内容不应含明文');
      assert.equal(store.secretOf(row), 'plain-secret');
    } finally {
      store.close();
    }

    // 换一个口令就解不开，必须报错而不是静默返回垃圾
    const wrong = new TenantStore({ dataDir: dir, passphrase: 'another-pass', logger: silent });
    try {
      assert.throws(() => wrong.secretOf(wrong.get('wx-enc')));
    } finally {
      wrong.close();
    }
  }));

test('X-Shop-Credential：支持 base64url 与明文 JSON', () => {
  const payload = { appId: 'wx-1', appSecret: 's1', shopId: 'shop-1' };
  const encoded = Buffer.from(JSON.stringify(payload)).toString('base64url');

  assert.deepEqual(parseShopCredential(encoded), payload);
  assert.deepEqual(parseShopCredential(JSON.stringify(payload)), payload);
  assert.deepEqual(parseShopCredential(Buffer.from('{"appId":"wx-2"}').toString('base64url')), {
    appId: 'wx-2',
  });
  assert.equal(parseShopCredential(undefined), null);
  assert.throws(() => parseShopCredential('not-a-credential'));
});

test('操作目录：288 个接口，关键接口都在', () => {
  const catalog = loadCatalog(path.join(ROOT, 'Catalog/operations.json'));
  assert.equal(catalog.operations.length, 288);
  for (const name of ['getproductlist', 'addproduct', 'updatestock', 'listingproduct', 'getorder']) {
    assert.ok(catalog.get(name), `缺少接口 ${name}`);
  }
  const stockOp = catalog.get('updatestock');
  assert.equal(stockOp.path, '/channels/ec/product/stock/update');
  assert.equal(stockOp.mutating, true);
  assert.ok(catalog.get('getproductlist').body.some((p) => p.name === 'next_key'));
});

test('SSRF：非 https / 私网地址被拒绝，白名单域名放行', async () => {
  await assert.rejects(() => validateSourceUrl('http://example.com/a.png'), (err) => err.code === CODES.URL_NOT_ALLOWED);
  await assert.rejects(() => validateSourceUrl('https://127.0.0.1/a.png'), (err) => err.code === CODES.URL_NOT_ALLOWED);
  await assert.rejects(() => validateSourceUrl('https://169.254.169.254/latest/meta-data'), (err) => err.code === CODES.URL_NOT_ALLOWED);

  const ok = await validateSourceUrl('https://media.platform.com/a.png', { allowedHosts: ['media.platform.com'] });
  assert.equal(ok.hostname, 'media.platform.com');
});

test('操作目录：修复地址与质检配置读接口 mutating=false', () => {
  const catalog = loadCatalog(path.join(ROOT, 'Catalog/operations.json'));
  for (const name of ['getaddress', 'getaddresslist', 'getaddresscode', 'getaddressprioritysort', 'getinspectsubmitconfig']) {
    const op = catalog.get(name);
    assert.ok(op, `缺少接口 ${name}`);
    assert.equal(op.mutating, false, `${name} 应为只读 mutating=false`);
  }
});

test('媒体头解析：PNG / BMP / WEBP / JPEG 与 800x800 兜底', () => {
  // PNG 640x480
  const png = Buffer.alloc(24, 0);
  Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(png, 0);
  png.write('IHDR', 12, 'ascii');
  png.writeUInt32BE(640, 16);
  png.writeUInt32BE(480, 20);
  assert.deepEqual(parseImageDimensions(png), { width: 640, height: 480 });

  // BMP 320x240
  const bmp = Buffer.alloc(26, 0);
  bmp[0] = 0x42;
  bmp[1] = 0x4d;
  bmp.writeUInt32LE(40, 14);
  bmp.writeInt32LE(320, 18);
  bmp.writeInt32LE(-240, 22);
  assert.deepEqual(parseImageDimensions(bmp), { width: 320, height: 240 });

  // WEBP VP8X 1024x768
  const webp = Buffer.alloc(30, 0);
  webp.write('RIFF', 0, 'ascii');
  webp.write('WEBP', 8, 'ascii');
  webp.write('VP8X', 12, 'ascii');
  webp.writeUIntLE(1023, 24, 3);
  webp.writeUIntLE(767, 27, 3);
  assert.deepEqual(parseImageDimensions(webp), { width: 1024, height: 768 });

  // JPEG SOF0 500x400
  const jpg = Buffer.from([
    0xff, 0xd8,
    0xff, 0xe0, 0x00, 0x04, 0x00, 0x00,
    0xff, 0xc0, 0x00, 0x0b, 0x08, 0x01, 0x90, 0x01, 0xf4, 0x03, 0x01, 0x11, 0x00,
    0xff, 0xd9,
  ]);
  assert.deepEqual(parseImageDimensions(jpg), { width: 500, height: 400 });

  // 兜底 800x800
  assert.deepEqual(parseImageDimensions(Buffer.from('unknown')), { width: 800, height: 800 });
});

test('媒体上传回退：远程 URL 遇 10020193 时经 SSRF 下载并走 upload_type=0 multipart', async () => {
  const catalog = loadCatalog(path.join(ROOT, 'Catalog/operations.json'));
  const png = Buffer.alloc(24, 0);
  Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(png, 0);
  png.write('IHDR', 12, 'ascii');
  png.writeUInt32BE(200, 16);
  png.writeUInt32BE(150, 20);

  let uploadBufferArgs = null;
  const fakeClient = {
    async call(op, body, query) {
      assert.equal(op.englishName, 'img_upload');
      assert.equal(query.upload_type, 1);
      throw new McpError(CODES.UPSTREAM_BUSINESS, false, 'redirect', { details: { errcode: 10020193 } });
    },
    async downloadRemote(url) {
      assert.equal(url, 'https://img.allowed.example/photo.png');
      return { buffer: png, contentType: 'image/png', fileName: 'photo.png' };
    },
    async uploadBuffer(op, opts) {
      uploadBufferArgs = opts;
      return { payload: { errcode: 0, pic_file: { img_url: 'https://mmecimage.cn/p/wx1/fb.png' } }, requests: 1 };
    },
  };

  const res = await resolveImageMedia(
    'https://img.allowed.example/photo.png',
    { client: fakeClient, catalog, config: { uploadSourceHosts: ['img.allowed.example'] } },
    {},
  );
  assert.equal(res.url, 'https://mmecimage.cn/p/wx1/fb.png');
  assert.equal(res.mode, 'remote_multipart_fallback');
  assert.equal(res.width, 200);
  assert.equal(res.height, 150);
  assert.equal(uploadBufferArgs.extraQuery.upload_type, 0);
  assert.equal(uploadBufferArgs.extraQuery.width, 200);
  assert.equal(uploadBufferArgs.extraQuery.height, 150);
});

function createSelfSignedCert() {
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
  return {
    cert: `-----BEGIN CERTIFICATE-----\n${b64}\n-----END CERTIFICATE-----\n`,
    key: privateKey.export({ type: 'pkcs8', format: 'pem' }),
  };
}

test('SSRF IPv6 解析：拦截 hex IPv4-mapped / IPv4-compatible / NAT64 / ULA / 链路本地，放行公网 IPv6', async () => {
  for (const blocked of [
    '::',
    '::1',
    '::ffff:127.0.0.1',
    '::ffff:7f00:1',
    '::ffff:a9fe:a9fe',
    '0:0:0:0:0:ffff:7f00:1',
    '::127.0.0.1',
    '::7f00:1',
    '64:ff9b::7f00:1',
    '64:ff9b::169.254.169.254',
    'fe80::1',
    'fe90::1',
    'fc00::1',
    'fd12:3456::1',
    'ff02::1',
  ]) {
    assert.equal(isBlockedAddress(blocked), true, `应拦截受限 IPv6 地址 ${blocked}`);
  }

  for (const allowed of ['2001:4860:4860::8888', '::ffff:8.8.8.8', '::ffff:0808:0808', '64:ff9b::0808:0808']) {
    assert.equal(isBlockedAddress(allowed), false, `不应误拦截公网 IPv6 地址 ${allowed}`);
  }

  await assert.rejects(
    () => validateSourceUrl('https://[::ffff:7f00:1]/a.png'),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );
  await assert.rejects(
    () => validateSourceUrl('https://[64:ff9b::a9fe:a9fe]/latest'),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );
});

test('downloadRemote：拦截 302 内网/元数据重定向、缺 Location、超跳数与流式超大响应', async (t) => {
  let internalHits = 0;
  const internalServer = http.createServer((req, res) => {
    internalHits += 1;
    res.end('secret-internal-data');
  });
  await new Promise((resolve) => internalServer.listen(0, '127.0.0.1', resolve));
  const internalPort = internalServer.address().port;

  const { cert, key } = createSelfSignedCert();
  const httpsServer = https.createServer({ cert, key }, (req, res) => {
    if (req.url === '/to-loopback-http') {
      res.writeHead(302, { Location: `http://127.0.0.1:${internalPort}/secret.mp4` });
      res.end();
      return;
    }
    if (req.url === '/to-metadata') {
      res.writeHead(302, { Location: 'https://169.254.169.254/latest/meta-data/' });
      res.end();
      return;
    }
    if (req.url === '/no-location') {
      res.writeHead(302);
      res.end();
      return;
    }
    if (req.url?.startsWith('/hop/')) {
      const n = Number(req.url.split('/').pop());
      res.writeHead(302, { Location: `/hop/${n + 1}` });
      res.end();
      return;
    }
    if (req.url === '/declared-too-big') {
      res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': '2048' });
      res.end(Buffer.alloc(2048, 0x41));
      return;
    }
    if (req.url === '/stream-too-big') {
      res.writeHead(200, { 'Content-Type': 'application/octet-stream' });
      res.write(Buffer.alloc(600, 0x41));
      res.write(Buffer.alloc(600, 0x42));
      res.end();
      return;
    }
    res.writeHead(200, { 'Content-Type': 'image/png' });
    res.end(Buffer.from([0x89, 0x50, 0x4e, 0x47]));
  });
  await new Promise((resolve) => httpsServer.listen(0, '127.0.0.1', resolve));
  const httpsPort = httpsServer.address().port;

  const prevTls = process.env.NODE_TLS_REJECT_UNAUTHORIZED;
  process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';

  t.after(async () => {
    if (prevTls === undefined) delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    else process.env.NODE_TLS_REJECT_UNAUTHORIZED = prevTls;
    await new Promise((resolve) => httpsServer.close(resolve));
    await new Promise((resolve) => internalServer.close(resolve));
  });

  const client = new ShopClient({
    config: {
      baseUrl: 'http://127.0.0.1:1',
      timeoutMs: 5000,
      maxRetries: 0,
      maxUploadBytes: 1024,
      uploadSourceHosts: ['127.0.0.1'],
    },
    tokens: { get: async () => 't', invalidate() {} },
    logger: silent,
  });

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/to-loopback-http`),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );
  assert.equal(internalHits, 0, '绝不能请求重定向后的内网目标');

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/to-metadata`),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/no-location`),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/hop/1`, { maxRedirects: 2 }),
    (err) => err.code === CODES.URL_NOT_ALLOWED,
  );

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/declared-too-big`, { maxBytes: 1024 }),
    (err) => err.code === CODES.PAYLOAD_TOO_LARGE,
  );

  await assert.rejects(
    () => client.downloadRemote(`https://127.0.0.1:${httpsPort}/stream-too-big`, { maxBytes: 1024 }),
    (err) => err.code === CODES.PAYLOAD_TOO_LARGE,
  );
});

test('账本 list(tools)：220 条只读记录不挤出 save_product_draft 记录', () =>
  withTempDir((dir) => {
    const ledger = new Ledger(dir);
    try {
      const exp = new Date(Date.now() + 86400000).toISOString();
      ledger.record({
        shopKey: 'wx-a',
        operationId: 'op-draft-1',
        requestHash: 'hd1',
        tool: 'save_product_draft',
        mutating: true,
        status: 'succeeded',
        response: JSON.stringify({ success: true, data: { productId: '9999' } }),
        expiresAt: exp,
      });

      for (let i = 0; i < 220; i += 1) {
        ledger.record({
          shopKey: 'wx-a',
          operationId: `op-ro-${i}`,
          requestHash: `hr-${i}`,
          tool: 'get_product_detail',
          mutating: false,
          status: 'succeeded',
          response: JSON.stringify({ success: true }),
          expiresAt: exp,
        });
      }

      const unfiltered = ledger.list({ shopKeys: ['wx-a'], limit: 200 });
      assert.equal(unfiltered.some((e) => e.operationId === 'op-draft-1'), false);

      const filtered = ledger.list({
        shopKeys: ['wx-a'],
        tools: ['save_product_draft', 'publish_product'],
        limit: 200,
      });
      assert.equal(filtered.length, 1);
      assert.equal(filtered[0].operationId, 'op-draft-1');
    } finally {
      ledger.close();
    }
  }));

test('resolveVideoMedia：10020347 转码轮询耗尽返回可重试 50002 (UPSTREAM_TIMEOUT)', async () => {
  const catalog = loadCatalog(path.join(ROOT, 'Catalog/operations.json'));
  const mp4 = Buffer.alloc(64, 0);
  mp4.writeUInt32BE(24, 0);
  mp4.write('ftypisom', 4, 'ascii');

  await withTempDirAsync(async (dir) => {
    const mp4Path = path.join(dir, 'clip.mp4');
    writeFileSync(mp4Path, mp4);

    let playCalls = 0;
    const fakeClient = {
      async call(op) {
        if (op.englishName === 'video_initupload') {
          return { payload: { errcode: 0, data: { video_upload_key: 'vk-timeout' } }, requests: 1 };
        }
        if (op.englishName === 'video_finishupload') {
          return { payload: { errcode: 0 }, requests: 1 };
        }
        if (op.englishName === 'video_getplayinfo') {
          playCalls += 1;
          throw new McpError(CODES.UPSTREAM_BUSINESS, false, 'transcoding', {
            details: { errcode: 10020347 },
          });
        }
        throw new Error(`unexpected op ${op.englishName}`);
      },
      async uploadBuffer(op) {
        assert.equal(op.englishName, 'video_uploadpart');
        return { payload: { errcode: 0, data: { part_sha: 'abc' } }, requests: 1 };
      },
    };

    await assert.rejects(
      () =>
        resolveVideoMedia(
          mp4Path,
          {
            client: fakeClient,
            catalog,
            config: { uploadDirs: [dir], videoPollMaxAttempts: 3, videoPollIntervalMs: 1 },
          },
          {},
        ),
      (err) => err instanceof McpError && err.code === CODES.UPSTREAM_TIMEOUT && err.retryable === true,
    );
    assert.equal(playCalls, 3);
  });
});

test('toNumberOrString：安全整数转 number，超 53 位精度整数保持 string', () => {
  assert.strictEqual(toNumberOrString('8001'), 8001);
  assert.strictEqual(toNumberOrString('-42'), -42);
  assert.strictEqual(toNumberOrString('9007199254740991'), 9007199254740991);
  assert.strictEqual(toNumberOrString('9007199254740993123'), '9007199254740993123');
  assert.strictEqual(toNumberOrString('-9007199254740993123'), '-9007199254740993123');
  assert.strictEqual(toNumberOrString('tpl-abc'), 'tpl-abc');
});

test('T5-03: 未配置 WXSHOP_UPLOAD_DIRS 或 allowedDirs 为空时，readValidatedLocalFile 绝不跳过白名单检查并拒绝越权本地路径', () =>
  withTempDir((dir) => {
    const imgPath = path.join(dir, 'arbitrary.jpg');
    writeFileSync(imgPath, Buffer.from([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0x00, 0x01]));

    // 1) 显式空 allowedDirs / 省略 allowedDirs 必须抛出 URL_NOT_ALLOWED (40009)
    assert.throws(
      () => readValidatedLocalFile(imgPath, { allowedDirs: [] }),
      (err) => err instanceof McpError && err.code === CODES.URL_NOT_ALLOWED,
    );
    assert.throws(
      () => readValidatedLocalFile(imgPath),
      (err) => err instanceof McpError && err.code === CODES.URL_NOT_ALLOWED,
    );

    // 2) 未设 WXSHOP_UPLOAD_DIRS 的默认配置必须包含受控默认目录且拒绝任意临时路径
    const defaultCfg = loadConfig({});
    assert.ok(Array.isArray(defaultCfg.wechat.uploadDirs) && defaultCfg.wechat.uploadDirs.length > 0);
    assert.throws(
      () => readValidatedLocalFile(imgPath, { allowedDirs: defaultCfg.wechat.uploadDirs }),
      (err) => err instanceof McpError && err.code === CODES.URL_NOT_ALLOWED,
    );
  }));

test('GAP-03: readValidatedLocalFile 在任何 fs 调用前拦截 UNC/越权路径，消除存在性/大小探测侧信道并兼容 8.3 短路径与长路径', () =>
  withTempDir((dir) => {
    const allowedShort = dir;
    const allowedLong = (realpathSync.native || realpathSync)(dir);
    const outsideDir = mkdtempSync(path.join(tmpdir(), 'mcp-shop-gap03-out-'));
    try {
      const pngBytes = Buffer.from([
        0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
        0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
      ]);
      const validShort = path.join(allowedShort, 'ok.png');
      const validLong = path.join(allowedLong, 'ok.png');
      writeFileSync(validShort, pngBytes);

      const outsideExisting = path.join(outsideDir, 'exists.png');
      const outsideMissing = path.join(outsideDir, 'missing.png');
      const outsideEmpty = path.join(outsideDir, 'empty.png');
      writeFileSync(outsideExisting, pngBytes);
      writeFileSync(outsideEmpty, Buffer.alloc(0));

      const fsCalls = [];
      const spyFs = {
        realpathSync(p) {
          fsCalls.push({ op: 'realpathSync', p });
          return (realpathSync.native || realpathSync)(p);
        },
        statSync(p) {
          fsCalls.push({ op: 'statSync', p });
          return statSync(p);
        },
        readFileSync(p) {
          fsCalls.push({ op: 'readFileSync', p });
          return readFileSync(p);
        },
      };

      for (const unc of ['\\\\127.0.0.1\\share\\evil.png', '//127.0.0.1/share/evil.png']) {
        assert.throws(
          () => readValidatedLocalFile(unc, { allowedDirs: [allowedShort], fsOps: spyFs }),
          (err) => err instanceof McpError && err.code === CODES.URL_NOT_ALLOWED,
        );
      }

      const outsideErrors = [];
      for (const target of [outsideExisting, outsideMissing, outsideEmpty]) {
        try {
          readValidatedLocalFile(target, { allowedDirs: [allowedShort], fsOps: spyFs });
          assert.fail(`expected rejection for ${target}`);
        } catch (err) {
          assert.ok(err instanceof McpError);
          outsideErrors.push({ code: err.code, message: err.message });
        }
      }
      assert.equal(fsCalls.length, 0, `UNC 与越权路径不得触发任何 fs 调用，实际=${JSON.stringify(fsCalls)}`);
      assert.deepEqual(outsideErrors[0], outsideErrors[1]);
      assert.deepEqual(outsideErrors[1], outsideErrors[2]);
      assert.equal(outsideErrors[0].code, CODES.URL_NOT_ALLOWED);

      // 8.3 短路径与长路径双向兼容
      const r1 = readValidatedLocalFile(validLong, { allowedDirs: [allowedShort] });
      assert.equal(r1.kind, 'image');
      const r2 = readValidatedLocalFile(validShort, { allowedDirs: [allowedLong] });
      assert.equal(r2.kind, 'image');

      // symlink / junction 逃逸在 realpath 后、statSync 前被拦截
      const postCalls = [];
      const escapeFs = {
        realpathSync(p) {
          postCalls.push('realpathSync');
          return outsideEmpty;
        },
        statSync(p) {
          postCalls.push('statSync');
          return statSync(p);
        },
        readFileSync(p) {
          postCalls.push('readFileSync');
          return readFileSync(p);
        },
      };
      assert.throws(
        () => readValidatedLocalFile(path.join(allowedShort, 'junc.png'), { allowedDirs: [allowedShort], fsOps: escapeFs }),
        (err) => err instanceof McpError && err.code === CODES.URL_NOT_ALLOWED,
      );
      assert.deepEqual(postCalls, ['realpathSync']);
    } finally {
      rmSync(outsideDir, { recursive: true, force: true });
    }
  }));
