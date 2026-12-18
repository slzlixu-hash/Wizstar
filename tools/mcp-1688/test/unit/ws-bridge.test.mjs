'use strict';

import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import http from 'node:http';
import net from 'node:net';
import { test } from 'node:test';

import { createBridge, encodeFrame, FrameDecoder } from '../../src/bridge/ws-bridge.js';
import { ERROR_CODES } from '../../src/core/errors.js';

function createMaskedClientFrame(opcode, payloadBuf, { fin = true } = {}) {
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
  header[0] = (fin ? 0x80 : 0x00) | (opcode & 0x0f);
  const masked = Buffer.from(body);
  for (let i = 0; i < masked.length; i += 1) masked[i] ^= maskKey[i % 4];
  return Buffer.concat([header, maskKey, masked]);
}

function connectRawWs(port, { path = '/ws', headers = {} } = {}) {
  return new Promise((resolve, reject) => {
    const key = crypto.randomBytes(16).toString('base64');
    const socket = net.createConnection({ host: '127.0.0.1', port });
    const decoder = new FrameDecoder(16 * 1024 * 1024);
    let handshakeDone = false;
    let rawHead = '';
    const messages = [];
    const waiters = [];

    const flush = () => {
      while (messages.length && waiters.length) {
        const w = waiters.shift();
        w.resolve(messages.shift());
      }
    };

    socket.on('connect', () => {
      const hdrLines = [
        `GET ${path} HTTP/1.1`,
        `Host: 127.0.0.1:${port}`,
        'Upgrade: websocket',
        'Connection: Upgrade',
        `Sec-WebSocket-Key: ${key}`,
        'Sec-WebSocket-Version: 13',
        ...Object.entries(headers).map(([k, v]) => `${k}: ${v}`),
        '',
        '',
      ];
      socket.write(hdrLines.join('\r\n'));
    });

    socket.on('data', (chunk) => {
      if (!handshakeDone) {
        rawHead += chunk.toString('latin1');
        const idx = rawHead.indexOf('\r\n\r\n');
        if (idx < 0) return;
        const headText = rawHead.slice(0, idx);
        const statusLine = headText.split('\r\n')[0] || '';
        const statusCode = Number(statusLine.split(' ')[1]);
        const rest = Buffer.from(rawHead.slice(idx + 4), 'latin1');
        handshakeDone = true;
        if (statusCode !== 101) {
          resolve({ statusCode, headText, socket, sendJson: null, nextMsg: null });
          return;
        }
        const client = {
          statusCode,
          headText,
          socket,
          sendJson(obj) {
            socket.write(createMaskedClientFrame(0x1, JSON.stringify(obj)));
          },
          sendFragmentedText(parts) {
            parts.forEach((p, idxPart) => {
              const isFirst = idxPart === 0;
              const isLast = idxPart === parts.length - 1;
              socket.write(createMaskedClientFrame(isFirst ? 0x1 : 0x0, p, { fin: isLast }));
            });
          },
          nextMsg(timeoutMs = 3000) {
            if (messages.length) return Promise.resolve(messages.shift());
            return new Promise((res, rej) => {
              const t = setTimeout(() => rej(new Error('WS nextMsg timeout')), timeoutMs);
              waiters.push({
                resolve: (v) => {
                  clearTimeout(t);
                  res(v);
                },
              });
            });
          },
          close() {
            try {
              socket.write(createMaskedClientFrame(0x8, Buffer.alloc(0)));
            } catch {
              /* ignore */
            }
            socket.end();
          },
        };
        if (rest.length) {
          for (const m of decoder.push(rest)) messages.push(m);
        }
        resolve(client);
        flush();
        return;
      }

      for (const m of decoder.push(chunk)) messages.push(m);
      flush();
    });

    socket.on('error', reject);
  });
}

async function startBridgeServer(bridgeOpts = {}) {
  const bridge = createBridge({
    helloTimeoutMs: 500,
    heartbeatMs: 15_000,
    idleTimeoutMs: 45_000,
    pageCooldownMs: 0,
    logger: { info() {}, warn() {} },
    ...bridgeOpts,
  });
  const server = http.createServer((_req, res) => {
    res.writeHead(404);
    res.end();
  });
  server.on('upgrade', (req, sock, head) => bridge.handleUpgrade(req, sock, head));
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  return {
    bridge,
    server,
    port,
    async close() {
      bridge.close();
      await new Promise((resolve) => server.close(resolve));
    },
  };
}

test('ws-bridge：校验 /ws 路径、Origin 白名单、loopback 与 WS 头', async (t) => {
  const env = await startBridgeServer();
  t.after(() => env.close());

  // 1) 非 /ws 路径 -> 404
  const badPath = await connectRawWs(env.port, { path: '/other' });
  assert.equal(badPath.statusCode, 404);
  badPath.socket.destroy();

  // 2) https://detail.1688.com Origin -> 403
  const badOrigin1688 = await connectRawWs(env.port, { headers: { Origin: 'https://detail.1688.com' } });
  assert.equal(badOrigin1688.statusCode, 403);
  badOrigin1688.socket.destroy();

  // 3) 任意外域 Origin -> 403
  const badOriginEvil = await connectRawWs(env.port, { headers: { Origin: 'https://evil.example' } });
  assert.equal(badOriginEvil.statusCode, 403);
  badOriginEvil.socket.destroy();

  // 4) 非 loopback remoteAddress -> 403
  let fakeOut = '';
  const fakeSock = {
    write: (s) => {
      fakeOut += s;
    },
    destroy: () => {},
  };
  env.bridge.handleUpgrade(
    { url: '/ws', headers: { origin: 'chrome-extension://abc', 'sec-websocket-key': 'dGhlIHNhbXBsZSBub25jZQ==', upgrade: 'websocket', 'sec-websocket-version': '13' }, socket: { remoteAddress: '203.0.113.9' } },
    fakeSock,
    Buffer.alloc(0),
  );
  assert.match(fakeOut, /^HTTP\/1\.1 403 Forbidden/);

  // 5) 缺少 WS 头 -> 400
  let badHdrOut = '';
  env.bridge.handleUpgrade(
    { url: '/ws', headers: { origin: 'chrome-extension://abc' }, socket: { remoteAddress: '127.0.0.1' } },
    {
      write: (s) => {
        badHdrOut += s;
      },
      destroy: () => {},
    },
    Buffer.alloc(0),
  );
  assert.match(badHdrOut, /^HTTP\/1\.1 400 Bad Request/);
});

test('ws-bridge：CHALLENGE -> HELLO 握手、stateChange 回调、串行队列、分片帧与断连 generation 递增', async (t) => {
  const transitions = [];
  const env = await startBridgeServer({
    onStateChange: (s) => transitions.push({ connected: s.connected, generation: s.generation }),
  });
  t.after(() => env.close());

  // 1) 未连接时调用直接返回 50001
  await assert.rejects(
    () => env.bridge.call('check_login', {}),
    (err) => err.code === ERROR_CODES.UPSTREAM_NETWORK && err.retryable === true,
  );

  // 2) 错误 channelToken 会导致服务端关闭连接
  const badTokenClient = await connectRawWs(env.port, {
    headers: { Origin: 'chrome-extension://test-ext-id' },
  });
  assert.equal(badTokenClient.statusCode, 101);
  const challenge1 = (await badTokenClient.nextMsg()).json;
  assert.equal(challenge1.type, 'CHALLENGE');
  assert.ok(challenge1.channelToken);
  badTokenClient.sendJson({ type: 'HELLO', channelToken: 'wrong-token' });
  await new Promise((r) => setTimeout(r, 80));
  assert.equal(env.bridge.state().connected, false);
  badTokenClient.socket.destroy();

  // 3) 合法 HELLO 完成握手，接受 chrome-extension:// Origin
  const client = await connectRawWs(env.port, {
    headers: { Origin: 'chrome-extension://test-ext-id' },
  });
  assert.equal(client.statusCode, 101);
  const challenge = (await client.nextMsg()).json;
  assert.equal(challenge.type, 'CHALLENGE');
  client.sendJson({
    type: 'HELLO',
    channelToken: challenge.channelToken,
    generation: challenge.generation,
    clientId: 'Z1688-TEST1',
    extensionVersion: '1.0.0',
    tabs: [{ id: 1, url: 'https://www.1688.com/', active: true }],
  });
  const ack = (await client.nextMsg()).json;
  assert.equal(ack.type, 'HELLO_ACK');
  assert.equal(ack.generation, challenge.generation);

  const st = env.bridge.state();
  assert.equal(st.connected, true);
  assert.equal(st.clientCount, 1);
  assert.equal(st.clientId, 'Z1688-TEST1');
  assert.equal(st.extensionVersion, '1.0.0');
  assert.equal(st.tabs.length, 1);
  assert.ok(st.lastSeenAt);
  assert.ok(st.connectedAt);
  assert.ok(transitions.some((x) => x.connected === true));

  // 4) 并发调用严格串行（queued/running），支持分片续传帧 (opcode 0x0)
  const order = [];
  const p1 = env.bridge.call('search_products', { query: 'A', searchUrl: 'https://s.1688.com/a' });
  const p2 = env.bridge.call('get_offer', { offerId: '123', url: 'https://detail.1688.com/offer/123.html' });

  const cmd1 = (await client.nextMsg()).json;
  assert.equal(cmd1.type, 'CMD');
  assert.equal(cmd1.action, 'search_products');
  assert.equal(env.bridge.state().queued, 1);
  assert.equal(env.bridge.state().running, 'search_products');

  // 发一个过期代际的 RESULT，必须被丢弃
  client.sendJson({ type: 'RESULT', commandId: cmd1.commandId, generation: cmd1.generation - 1, payload: { stale: true } });
  await new Promise((r) => setTimeout(r, 30));

  // 用分片帧回传真实 RESULT
  const res1Json = JSON.stringify({ type: 'RESULT', commandId: cmd1.commandId, generation: cmd1.generation, payload: { ok: 1 } });
  client.sendFragmentedText([res1Json.slice(0, 20), res1Json.slice(20)]);
  const r1 = await p1;
  order.push(r1);
  assert.deepEqual(r1, { ok: 1 });

  const cmd2 = (await client.nextMsg()).json;
  assert.equal(cmd2.action, 'get_offer');
  // 断连：排队/在途任务立即按 50001 失败且 generation 递增
  const genBeforeDrop = env.bridge.generation;
  client.close();
  await assert.rejects(
    () => p2,
    (err) => err.code === ERROR_CODES.UPSTREAM_NETWORK && err.retryable === true,
  );
  assert.ok(env.bridge.generation > genBeforeDrop);
  assert.equal(env.bridge.state().connected, false);
});

test('ws-bridge：RELOAD_EXTENSION 绕过 pageCooldownMs 且域名白名单拦截非 1688/alicdn/taobao 地址', async (t) => {
  const env = await startBridgeServer({ pageCooldownMs: 2000 });
  t.after(() => env.close());

  const client = await connectRawWs(env.port, { headers: { Origin: 'http://127.0.0.1' } });
  const challenge = (await client.nextMsg()).json;
  client.sendJson({ type: 'HELLO', channelToken: challenge.channelToken, clientId: 'Z1688-COOLDOWN', version: '1.0.0' });
  await client.nextMsg(); // HELLO_ACK

  // 白名单拦截
  await assert.rejects(
    () => env.bridge.call('get_offer', { url: 'https://evil.example.com/steal' }),
    (err) => err.code === ERROR_CODES.PERMISSION_DENIED,
  );

  // 先跑一次普通页面命令，触发 lastCmdFinishedAt 记录
  const pPage = env.bridge.call('check_login', { probeUrl: 'https://www.1688.com/' });
  const cmdPage = (await client.nextMsg()).json;
  client.sendJson({ type: 'RESULT', commandId: cmdPage.commandId, generation: cmdPage.generation, payload: { loggedIn: true } });
  await pPage;

  // 紧接着调用 reload_extension：必须绕过 2000ms 冷却，<500ms 内完成
  const t0 = Date.now();
  const pReload = env.bridge.call('reload_extension', {}, { timeoutMs: 2000 });
  const cmdReload = (await client.nextMsg()).json;
  assert.equal(cmdReload.action, 'reload_extension');
  client.sendJson({ type: 'RESULT', commandId: cmdReload.commandId, generation: cmdReload.generation, payload: { reloading: true } });
  const reloadRes = await pReload;
  assert.deepEqual(reloadRes, { reloading: true });
  assert.ok(Date.now() - t0 < 1000, 'reload_extension 必须绕过 pageCooldownMs');
  client.socket.destroy();
});

test('ws-bridge：PING/PONG 与 idleTimeoutMs 心跳超时断连', async (t) => {
  const env = await startBridgeServer({ heartbeatMs: 40, idleTimeoutMs: 150 });
  t.after(() => env.close());

  const client = await connectRawWs(env.port, { headers: { Origin: 'http://localhost' } });
  const challenge = (await client.nextMsg()).json;
  client.sendJson({ type: 'HELLO', channelToken: challenge.channelToken, clientId: 'Z1688-WD' });
  await client.nextMsg(); // HELLO_ACK

  const ping = (await client.nextMsg()).json;
  assert.equal(ping.type, 'PING');
  // 不回 PONG，等待 idleTimeoutMs 看门狗断开
  await new Promise((r) => setTimeout(r, 350));
  assert.equal(env.bridge.state().connected, false);
  client.socket.destroy();
});

test('ws-bridge：FrameDecoder 累计分片大小超过 maxFrameBytes 时拒绝并重置缓存', async (t) => {
  // 1) 直接校验 FrameDecoder 累计分片校验
  const decoder = new FrameDecoder(100);
  const f1 = createMaskedClientFrame(0x1, Buffer.alloc(60, 0x61), { fin: false });
  const f2 = createMaskedClientFrame(0x0, Buffer.alloc(60, 0x62), { fin: true });
  assert.deepEqual(decoder.push(f1), []);
  assert.throws(() => decoder.push(f2), /WS 消息超过大小上限/);
  assert.equal(decoder.fragments.length, 0);
  assert.equal(decoder.fragmentBytes, 0);

  // 重置后仍可正常解析合法单帧
  const valid = createMaskedClientFrame(0x1, JSON.stringify({ ok: true }), { fin: true });
  assert.deepEqual(decoder.push(valid), [{ json: { ok: true } }]);

  // 2) 通过真实 bridge 连接发送累计超限分片消息，服务端应立即断开连接
  const env = await startBridgeServer({ maxFrameBytes: 256 });
  t.after(() => env.close());
  const client = await connectRawWs(env.port, { headers: { Origin: 'chrome-extension://frag-cap-test' } });
  const challenge = (await client.nextMsg()).json;
  client.sendJson({ type: 'HELLO', channelToken: challenge.channelToken, clientId: 'Z1688-FRAG' });
  await client.nextMsg(); // HELLO_ACK
  assert.equal(env.bridge.state().connected, true);

  client.sendFragmentedText(['a'.repeat(160), 'b'.repeat(160)]);
  await new Promise((r) => setTimeout(r, 80));
  assert.equal(env.bridge.state().connected, false);
  client.socket.destroy();
});
