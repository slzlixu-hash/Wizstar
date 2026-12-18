#!/usr/bin/env node
/**
 * MV3 Service Worker (extension-mv3/sw.js) WebSocket 生命周期与重连守卫 VM 单测
 *
 * 覆盖 GAP-08：
 *   1. getConfig() 挂起期间并发触发 onInstalled / onStartup / connect()，仅建立 1 条 WS；
 *   2. ws1 处于 CONNECTING / OPEN 时再次调用 connect() 不重入建双连接；
 *   3. ws1 被 ws2 接管后，延迟到达的 ws1 onopen / onmessage(CHALLENGE/PING/CMD) / onerror / onclose
 *      绝不覆写 ws、helloed、channelToken、generation，且不触发额外 scheduleReconnect；
 *   4. ws1 在 CHALLENGE await helloOnPage() 途中被 ws2 接管，不向 ws1/ws2 发送过时 HELLO；
 *   5. 当前活动 ws2 正常 onclose 时正确清空状态并调度 1 次重连。
 */
'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const SW_PATH = path.join(__dirname, '..', 'extension-mv3', 'sw.js');
const swSource = fs.readFileSync(SW_PATH, 'utf8');

function createHarness(options = {}) {
  const wsInstances = [];
  const scheduledTimers = [];
  let timerSeq = 1;

  class MockWebSocket {
    static CONNECTING = 0;
    static OPEN = 1;
    static CLOSING = 2;
    static CLOSED = 3;

    constructor(url) {
      this.url = url;
      this.readyState = MockWebSocket.CONNECTING;
      this.sent = [];
      wsInstances.push(this);
    }

    send(data) {
      this.sent.push(data);
    }

    close() {
      this.readyState = MockWebSocket.CLOSED;
      if (this.onclose) this.onclose();
    }
  }

  const onMessageListeners = [];
  const onInstalledListeners = [];
  const onStartupListeners = [];

  const chromeMock = {
    storage: {
      local: {
        get: options.storageGet || (async () => ({})),
        set: async () => {}
      }
    },
    tabs: {
      query: async () => [{ id: 1, url: 'https://compass.jinritemai.com/shop/chance/merchandise-product-rank', active: true }],
      sendMessage: options.sendMessage || (async () => ({ ok: true, payload: { ok: true, loggedIn: true, url: 'https://compass.jinritemai.com/' } })),
      onUpdated: { addListener() {}, removeListener() {} },
      get: async (id) => ({ id, status: 'complete', url: 'https://compass.jinritemai.com/' }),
      update: async () => ({})
    },
    runtime: {
      getManifest: () => ({ version: '1.0.0' }),
      onMessage: { addListener(fn) { onMessageListeners.push(fn); } },
      onInstalled: { addListener(fn) { onInstalledListeners.push(fn); } },
      onStartup: { addListener(fn) { onStartupListeners.push(fn); } }
    }
  };

  function trackedSetTimeout(fn, ms, ...args) {
    // 识别 scheduleReconnect 调度（RECONNECT_BASE_MS..RECONNECT_MAX_MS >= 1000）
    const id = timerSeq++;
    const entry = { id, ms, fn, cleared: false };
    scheduledTimers.push(entry);
    return entry;
  }

  function trackedClearTimeout(entry) {
    if (entry && typeof entry === 'object') {
      entry.cleared = true;
    }
  }

  const sandbox = {
    console: { log() {}, warn() {}, error() {} },
    URL,
    Promise,
    Set,
    Map,
    Date,
    Math,
    Number,
    String,
    Boolean,
    Array,
    JSON,
    fetch: options.fetch || (async () => ({ ok: true, json: async () => ({ rankRules: [] }) })),
    WebSocket: MockWebSocket,
    chrome: chromeMock,
    setTimeout: options.trackTimers ? trackedSetTimeout : setTimeout,
    clearTimeout: options.trackTimers ? trackedClearTimeout : clearTimeout
  };

  vm.createContext(sandbox);
  vm.runInContext(swSource, sandbox, { filename: SW_PATH });

  return {
    sandbox,
    wsInstances,
    scheduledTimers,
    MockWebSocket,
    listeners: { onMessageListeners, onInstalledListeners, onStartupListeners }
  };
}

const tests = [];
function test(name, fn) {
  tests.push({ name, fn });
}

test('getConfig() 挂起期间并发触发 onInstalled / onStartup / connect() 只创建 1 条 WS，且 OPEN 时不重入', async () => {
  let resolveStorage;
  const storageReady = new Promise((r) => { resolveStorage = r; });

  const h = createHarness({
    storageGet: async () => await storageReady
  });

  // 顶层 if (!ws) connect() 已在加载时调用，此时挂在 await getConfig()
  assert.strictEqual(h.wsInstances.length, 0);

  for (const fn of h.listeners.onInstalledListeners) fn();
  for (const fn of h.listeners.onStartupListeners) fn();
  const extra = h.sandbox.connect();

  resolveStorage({ wsUrl: 'ws://127.0.0.1:5206/ws', selectorsUrl: 'http://127.0.0.1:5206/selectors.json' });
  await extra;
  await new Promise((r) => setTimeout(r, 15));

  assert.strictEqual(h.wsInstances.length, 1, '并发 connect() 只能建 1 条 WebSocket');

  // CONNECTING 与 OPEN 期间再次 connect() 均不得新建连接
  await h.sandbox.connect();
  assert.strictEqual(h.wsInstances.length, 1, 'CONNECTING 状态不得重入新建连接');

  h.wsInstances[0].readyState = h.MockWebSocket.OPEN;
  await h.sandbox.connect();
  assert.strictEqual(h.wsInstances.length, 1, 'OPEN 状态不得重入新建连接');
});

test('ws1 被 ws2 接管后，延迟到达的 ws1 onopen/onmessage/onerror/onclose 绝不破坏 ws2 或触发额外重连', async () => {
  const h = createHarness({ trackTimers: true });
  await new Promise((r) => setTimeout(r, 10));

  assert.strictEqual(h.wsInstances.length, 1);
  const ws1 = h.wsInstances[0];
  ws1.readyState = h.MockWebSocket.OPEN;
  await ws1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok1', generation: 1 }) });
  await ws1.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK' }) });

  // 模拟 ws1 进入 CLOSING 后，触发重连建立 ws2
  ws1.readyState = h.MockWebSocket.CLOSING;
  await h.sandbox.connect();

  assert.strictEqual(h.wsInstances.length, 2, 'ws1 CLOSING 时允许建立 ws2');
  const ws2 = h.wsInstances[1];
  ws2.readyState = h.MockWebSocket.OPEN;
  await ws2.onopen();
  await ws2.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok2', generation: 2 }) });
  await ws2.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK' }) });

  const timersBeforeStale = h.scheduledTimers.length;
  ws1.sent.length = 0;
  ws2.sent.length = 0;

  // 在 ws2 已稳定在线后，滞后的 ws1 各类回调集中到达
  await ws1.onopen();
  await ws1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'STALE_TOK1', generation: 1 }) });
  await ws1.onmessage({ data: JSON.stringify({ type: 'PING', ts: 12345 }) });
  await ws1.onmessage({ data: JSON.stringify({ type: 'CMD', commandId: 'stale-cmd', generation: 2, action: 'PING', params: {} }) });
  ws1.onerror(new Error('stale ws1 error'));
  ws1.readyState = h.MockWebSocket.CLOSED;
  ws1.onclose();

  assert.strictEqual(vm.runInContext('ws', h.sandbox), ws2, 'ws1.onclose 不得把 ws 置空');
  assert.strictEqual(vm.runInContext('helloed', h.sandbox), true, 'ws1.onclose 不得把 helloed 置为 false');
  assert.strictEqual(vm.runInContext('channelToken', h.sandbox), 'tok2', 'ws1 CHALLENGE 不得篡改 channelToken');
  assert.strictEqual(vm.runInContext('generation', h.sandbox), 2, 'ws1 CHALLENGE 不得篡改 generation');
  assert.strictEqual(ws1.sent.length, 0, '过时 ws1 不得发送任何帧');
  assert.strictEqual(ws2.sent.length, 0, 'ws1 的 stale 事件不得向 ws2 发送响应');
  assert.strictEqual(h.scheduledTimers.length, timersBeforeStale, 'ws1.onclose 不得调度额外 reconnectTimer');

  // 校验活动 ws2 关闭时会正常重置并调度 1 次重连
  ws2.readyState = h.MockWebSocket.CLOSED;
  ws2.onclose();
  assert.strictEqual(vm.runInContext('ws', h.sandbox), null);
  assert.strictEqual(vm.runInContext('helloed', h.sandbox), false);
  assert.strictEqual(vm.runInContext('channelToken', h.sandbox), null);
  assert.strictEqual(h.scheduledTimers.length, timersBeforeStale + 1, '活动 ws2 关闭应调度 1 次重连');
});

test('ws1 在 CHALLENGE await helloOnPage 途中被 ws2 接管后，不向 ws1/ws2 发送过时 HELLO', async () => {
  let resolveHello1;
  let callIdx = 0;
  const h = createHarness({
    sendMessage: () => {
      callIdx++;
      if (callIdx === 1) {
        return new Promise((r) => { resolveHello1 = r; });
      }
      return Promise.resolve({ ok: true, payload: { ok: true, loggedIn: true, url: 'https://compass.jinritemai.com/' } });
    }
  });

  await new Promise((r) => setTimeout(r, 10));
  const ws1 = h.wsInstances[0];
  ws1.readyState = h.MockWebSocket.OPEN;

  // ws1 开始处理 CHALLENGE，卡在 await helloOnPage
  const p1 = ws1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok1', generation: 1 }) });
  await new Promise((r) => setTimeout(r, 10));

  // 此时 ws1 转为 CLOSING 并被 ws2 接管
  ws1.readyState = h.MockWebSocket.CLOSING;
  await h.sandbox.connect();
  const ws2 = h.wsInstances[1];
  ws2.readyState = h.MockWebSocket.OPEN;
  await ws2.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok2', generation: 2 }) });

  // 解除 ws1 的 helloOnPage 阻塞
  resolveHello1({ ok: true, payload: { ok: true, loggedIn: true, url: 'https://compass.jinritemai.com/' } });
  await p1;

  assert.strictEqual(ws1.sent.length, 0, '被取代的 ws1 不得在 await 后发送 HELLO');
  assert.strictEqual(ws2.sent.length, 1, 'ws2 只应发送自己的那一条 HELLO');
  assert.strictEqual(JSON.parse(ws2.sent[0]).channelToken, 'tok2');
});

(async () => {
  console.log('\n[mcp-douyin-compass sw-ws-lifecycle]\n');
  let failed = 0;
  for (const t of tests) {
    try {
      await t.fn();
      console.log(`  PASS  ${t.name}`);
    } catch (e) {
      failed++;
      console.error(`  FAIL  ${t.name} :: ${e && e.stack ? e.stack : e}`);
    }
  }
  console.log(`\n[sw-ws-lifecycle] ${tests.length - failed} passed, ${failed} failed`);
  if (failed > 0) process.exitCode = 1;
})();
