'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import { test } from 'node:test';
import vm from 'node:vm';

import { createBridge } from '../../src/bridge/ws-bridge.js';

const BACKGROUND_PATH = path.resolve(import.meta.dirname, '../../extension/background.js');

function makeListenerHub() {
  const listeners = new Set();
  return {
    addListener(fn) {
      listeners.add(fn);
    },
    removeListener(fn) {
      listeners.delete(fn);
    },
    hasListener(fn) {
      return listeners.has(fn);
    },
    count() {
      return listeners.size;
    },
    emit(...args) {
      for (const fn of [...listeners]) {
        fn(...args);
      }
    },
  };
}

async function loadBackgroundHarness(overrides = {}) {
  const code = await fs.readFile(BACKGROUND_PATH, 'utf8');
  const alarmsCreated = [];
  const wsInstances = [];
  const callOrder = [];

  const onAlarm = makeListenerHub();
  const onInstalled = makeListenerHub();
  const onStartup = makeListenerHub();
  const onUpdated = makeListenerHub();
  const onRemoved = makeListenerHub();

  const tabsMap = new Map(
    (overrides.initialTabs || [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }]).map(
      (t) => [t.id, { ...t }],
    ),
  );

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
      this.onclose?.();
    }
  }

  const chromeMock = {
    storage: {
      local: {
        get: overrides.storageGet || (async () => ({})),
        set: async () => {},
      },
    },
    cookies: {
      getAll: async () => [{ name: 'cookie2' }, { name: 'unb' }],
    },
    alarms: {
      create: (name, opts) => alarmsCreated.push({ name, opts }),
      onAlarm,
    },
    runtime: {
      lastError: null,
      getManifest: () => ({ version: '1.0.0' }),
      reload: () => {},
      onInstalled,
      onStartup,
    },
    scripting: {
      executeScript: overrides.executeScript || (async () => []),
    },
    tabs: {
      query: async () => [...tabsMap.values()],
      get: async (tabId) => {
        const t = tabsMap.get(tabId);
        if (!t) throw new Error(`No tab with id: ${tabId}`);
        return { ...t };
      },
      create: async ({ url, active = false }) => {
        callOrder.push(`tabs.create:${url}`);
        if (overrides.onTabsCreate) {
          return await overrides.onTabsCreate({ url, active }, tabsMap);
        }
        const id = 100 + tabsMap.size + 1;
        const tab = { id, url, active, status: 'complete', title: '' };
        tabsMap.set(id, tab);
        return { ...tab };
      },
      update: async (tabId, props) => {
        callOrder.push(`tabs.update:${tabId}:${props.url}`);
        if (overrides.onTabsUpdate) {
          return await overrides.onTabsUpdate(tabId, props, tabsMap);
        }
        const t = tabsMap.get(tabId);
        if (!t) throw new Error(`No tab with id: ${tabId}`);
        Object.assign(t, props);
        return { ...t };
      },
      sendMessage: (tabId, msg, cb) => {
        callOrder.push(`tabs.sendMessage:${tabId}:${msg?.action}`);
        if (overrides.onSendMessage) {
          Promise.resolve(overrides.onSendMessage(tabId, msg, tabsMap, onUpdated)).then(
            (res) => cb(res),
            (err) => {
              chromeMock.runtime.lastError = { message: err?.message || String(err) };
              cb(undefined);
              chromeMock.runtime.lastError = null;
            },
          );
          return;
        }
        cb({ ok: true, payload: {} });
      },
      onUpdated: {
        addListener(fn) {
          callOrder.push('onUpdated.addListener');
          onUpdated.addListener(fn);
        },
        removeListener(fn) {
          onUpdated.removeListener(fn);
        },
      },
      onRemoved: {
        addListener(fn) {
          callOrder.push('onRemoved.addListener');
          onRemoved.addListener(fn);
        },
        removeListener(fn) {
          onRemoved.removeListener(fn);
        },
      },
    },
  };

  let virtualNow = 1_700_000_000_000;
  const FakeDate = overrides.virtualClock
    ? class extends Date {
        static now() {
          return virtualNow;
        }
      }
    : Date;

  const sandbox = {
    console: { log() {}, warn() {}, error() {} },
    Date: FakeDate,
    setTimeout: overrides.setTimeout || setTimeout,
    clearTimeout: overrides.clearTimeout || clearTimeout,
    URL,
    Promise,
    Uint8Array,
    AbortController,
    crypto: globalThis.crypto,
    btoa: globalThis.btoa,
    fetch: globalThis.fetch,
    WebSocket: overrides.WebSocket || MockWebSocket,
    chrome: chromeMock,
  };
  vm.createContext(sandbox);
  vm.runInContext(code, sandbox, { filename: BACKGROUND_PATH });
  if (overrides.fastSleep) {
    sandbox.sleep = (ms, signal) => {
      callOrder.push(`sleep:${ms}`);
      if (signal?.aborted) return Promise.reject(sandbox.makeAbortError(signal.reason));
      return new Promise((resolve, reject) => {
        const onAbort = () => {
          clearTimeout(t);
          reject(sandbox.makeAbortError(signal?.reason));
        };
        const t = setTimeout(() => {
          signal?.removeEventListener?.('abort', onAbort);
          if (overrides.virtualClock) virtualNow += Number(ms || 0);
          resolve();
        }, Math.min(ms, 5));
        signal?.addEventListener?.('abort', onAbort, { once: true });
      });
    };
  }

  return {
    sandbox,
    alarmsCreated,
    wsInstances,
    callOrder,
    tabsMap,
    hubs: { onAlarm, onInstalled, onStartup, onUpdated, onRemoved },
    MockWebSocket,
  };
}

test('background.js：模块顶层立即注册保活闹钟与发起连接，且并发 connect() 不重入开双连接', async () => {
  let resolveWsUrl;
  const wsUrlPromise = new Promise((res) => {
    resolveWsUrl = res;
  });

  const h = await loadBackgroundHarness({
    storageGet: async (key) => {
      if (key === 'wsUrl') return await wsUrlPromise;
      return {};
    },
  });

  // 1) 顶层 evaluate 时立即创建 keepalive alarm（无需等待 onInstalled/onStartup）
  assert.equal(h.alarmsCreated.length, 1);
  assert.equal(h.alarmsCreated[0].name, 'mcp1688_keepalive');

  // 2) 在 getWsUrl() 挂起期间，并发触发 onInstalled / onStartup / onAlarm / connect()
  h.hubs.onInstalled.emit();
  h.hubs.onStartup.emit();
  h.hubs.onAlarm.emit({ name: 'mcp1688_keepalive' });
  const extraConnect = h.sandbox.connect();

  assert.equal(h.wsInstances.length, 0);
  resolveWsUrl({ wsUrl: 'ws://127.0.0.1:5207/ws' });
  await extraConnect;
  await new Promise((r) => setTimeout(r, 20));

  // 3) 仅建立 1 条 WebSocket 连接
  assert.equal(h.wsInstances.length, 1);
  assert.equal(h.wsInstances[0].url, 'ws://127.0.0.1:5207/ws');

  // 4) 连接关闭后允许重新建立下一条连接
  h.wsInstances[0].close();
  await h.sandbox.connect();
  assert.equal(h.wsInstances.length, 2);
});

test('background.js：navigateTab 复用已就绪 lockedTabId 时绝不因旧页面 status=complete 提前返回', async () => {
  const h = await loadBackgroundHarness({
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688首页', status: 'complete', active: true }],
  });

  // 先选定复用标签页 lockedTabId = 42（此时 tabs.get(42).status === 'complete'）
  const chosen = await h.sandbox.pickOrCreateTab({ createUrl: 'https://www.1688.com/', active: false });
  assert.equal(chosen.id, 42);

  // 开始导航到新商品页，故意延迟触发 onUpdated complete
  let resolved = false;
  const targetUrl = 'https://detail.1688.com/offer/999001.html';
  const navPromise = h.sandbox.navigateTab(42, targetUrl, { timeoutMs: 3000 }).then((tab) => {
    resolved = true;
    return tab;
  });

  // 让出多个事件循环，确认即使 tabs.get(42) 返回 status='complete'，navigateTab 也不会提前完成
  await new Promise((r) => setTimeout(r, 30));
  assert.equal(resolved, false);

  // 校验监听器注册先于 tabs.update 调用
  const addIdx = h.callOrder.indexOf('onUpdated.addListener');
  const updIdx = h.callOrder.indexOf(`tabs.update:42:${targetUrl}`);
  assert.ok(addIdx >= 0 && updIdx > addIdx, 'onUpdated 监听必须在 tabs.update 前注册');

  // 触发 loading 与无关 tabId 的 complete，依然不能提前 resolve
  h.hubs.onUpdated.emit(42, { status: 'loading', url: targetUrl });
  h.hubs.onUpdated.emit(999, { status: 'complete' });
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(resolved, false);

  // 目标 tabId 触发 complete 后才 resolve，并清理监听
  h.tabsMap.get(42).url = targetUrl;
  h.tabsMap.get(42).status = 'complete';
  h.hubs.onUpdated.emit(42, { status: 'complete' });

  const finalTab = await navPromise;
  assert.equal(resolved, true);
  assert.equal(finalTab.url, targetUrl);
  assert.equal(h.hubs.onUpdated.count(), 0);
  assert.equal(h.hubs.onRemoved.count(), 0);
});

test('background.js：navigateTab 在 tabs.update 异常或标签关闭时立即拒绝并清理监听器', async () => {
  // 1) tabs.update 抛出异常 -> 立即 reject 且清理 listener
  const hErr = await loadBackgroundHarness({
    onTabsUpdate: async () => {
      throw new Error('No tab with id: 42');
    },
  });
  await assert.rejects(
    () => hErr.sandbox.navigateTab(42, 'https://detail.1688.com/offer/111.html', { timeoutMs: 3000 }),
    /No tab with id: 42/,
  );
  assert.equal(hErr.hubs.onUpdated.count(), 0);
  assert.equal(hErr.hubs.onRemoved.count(), 0);

  // 2) 导航途中标签被关闭 -> 立即 reject 且清理 listener
  const hRemoved = await loadBackgroundHarness();
  const p = hRemoved.sandbox.navigateTab(42, 'https://detail.1688.com/offer/222.html', { timeoutMs: 3000 });
  await new Promise((r) => setTimeout(r, 15));
  hRemoved.hubs.onRemoved.emit(42);
  await assert.rejects(() => p, /标签页已关闭/);
  assert.equal(hRemoved.hubs.onUpdated.count(), 0);
  assert.equal(hRemoved.hubs.onRemoved.count(), 0);

  // 3) waitTabComplete 对新建/提交后标签页仍可按 tabs.get status=complete 正常返回
  await assert.doesNotReject(() => hRemoved.sandbox.waitTabComplete(42, 1000));
  assert.equal(hRemoved.hubs.onUpdated.count(), 0);
  assert.equal(hRemoved.hubs.onRemoved.count(), 0);
});

test('background.js：classifyUrlState 检测 //selloffer/.../_____tmd_____/punish；pickOrCreateTab 排除 blocked 与 login 标签且不复用 poisoned lockedTabId', async () => {
  const punishUrl =
    'https://s.1688.com//selloffer/offer_search.htm/_____tmd_____/punish?x5secdata=abc__bx__s.1688.com%2fselloffer%2foffer_search.htm&x5step=1';
  const loginUrl = 'https://login.1688.com/member/signin.htm';
  const okUrl = 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch';

  const h = await loadBackgroundHarness({
    initialTabs: [
      { id: 417110515, url: 'https://www.1688.com/', title: '1688首页', status: 'complete', active: false },
      { id: 10, url: loginUrl, title: '登录', status: 'complete', active: false },
      { id: 417110523, url: okUrl, title: '图搜', status: 'complete', active: false },
    ],
  });

  assert.equal(h.sandbox.classifyUrlState(punishUrl), 'blocked');
  assert.equal(h.sandbox.classifyUrlState(loginUrl), 'login');
  assert.equal(h.sandbox.classifyUrlState(okUrl), 'ok');

  // 先锁定 417110515，随后该标签跳转到 /punish
  const first = await h.sandbox.pickOrCreateTab({ createUrl: 'https://www.1688.com/', active: false });
  assert.equal(first.id, 417110515);
  h.tabsMap.get(417110515).url = punishUrl;

  // 再次 pickOrCreateTab：绝不能返回 blocked(417110515) 或 login(10)，必须选健康的 417110523
  const second = await h.sandbox.pickOrCreateTab({ createUrl: 'https://www.1688.com/', active: false });
  assert.equal(second.id, 417110523);

  // 若只剩 blocked 与 login 标签，则新建标签而绝不复用 blocked/login
  h.tabsMap.delete(417110523);
  const created = await h.sandbox.pickOrCreateTab({ createUrl: 'https://www.1688.com/', active: false });
  assert.notEqual(created.id, 417110515);
  assert.notEqual(created.id, 10);
  assert.equal(created.url, 'https://www.1688.com/');
});

test('background.js：存在 /punish 标签时 handleSearchProducts/handleSearchByImage/handleGetOffer 立即 fail-fast 41001 且绝不覆盖/关闭该标签', async () => {
  const punishUrl =
    'https://s.1688.com//selloffer/offer_search.htm/_____tmd_____/punish?x5secdata=xyz';
  const h = await loadBackgroundHarness({
    initialTabs: [
      { id: 417110515, url: punishUrl, title: '验证码拦截', status: 'complete', active: false },
      { id: 417110523, url: 'https://www.1688.com/', title: '1688首页', status: 'complete', active: true },
    ],
  });

  const ops = [
    () =>
      h.sandbox.handleSearchProducts({
        query: '宠物衣服',
        searchUrl: 'https://s.1688.com/selloffer/offer_search.htm?keywords=%B3%E8%CE%EF%D2%C2%B7%FE',
      }),
    () =>
      h.sandbox.handleSearchByImage({
        imageName: 'test.png',
        mimeType: 'image/png',
        imageBase64: 'AAAA',
      }),
    () => h.sandbox.handleGetOffer({ offerId: '888001' }),
  ];

  for (const op of ops) {
    await assert.rejects(op, (err) => {
      assert.equal(err.code, 41001);
      assert.equal(err.retryable, false);
      assert.match(err.message, /RISK_CONTROL/);
      assert.match(err.message, /417110515/);
      assert.equal(err.details?.state, 'blocked');
      assert.equal(err.details?.url, punishUrl);
      assert.equal(err.details?.tabId, 417110515);
      return true;
    });
  }

  // 绝不允许对任何标签执行 tabs.update 或 tabs.create 或篡改 417110515 的 URL
  assert.equal(h.callOrder.filter((c) => c.startsWith('tabs.update:')).length, 0);
  assert.equal(h.callOrder.filter((c) => c.startsWith('tabs.create:')).length, 0);
  assert.equal(h.tabsMap.get(417110515).url, punishUrl);
});

test('background.js：收到 ABORT 时立即中止进行中的命令等待与轮询，且不回传 RESULT/ERROR 或改写 lastPageActionAt', async () => {
  const h = await loadBackgroundHarness({
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }],
    onSendMessage: (tabId, msg) => {
      if (msg.action === 'DISMISS_POPUPS') return { ok: true, payload: { ok: true } };
      if (msg.action === 'SUBMIT_HOMEPAGE_SEARCH') {
        // 永不响应，模拟阻塞等待直到 ABORT 到达
        return new Promise(() => {});
      }
      return { ok: true, payload: {} };
    },
  });

  await h.sandbox.connect();
  await new Promise((r) => setTimeout(r, 15));
  const sock = h.wsInstances[0];
  sock.readyState = h.MockWebSocket.OPEN;

  await sock.onmessage({
    data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-abort', generation: 1 }),
  });
  await new Promise((r) => setTimeout(r, 15));
  await sock.onmessage({
    data: JSON.stringify({ type: 'HELLO_ACK', generation: 1, config: { cooldownMs: 0 } }),
  });

  sock.sent.length = 0;
  const cmdPromise = sock.onmessage({
    data: JSON.stringify({
      type: 'CMD',
      commandId: 'cmd-abort-1',
      generation: 1,
      action: 'search_products',
      params: {
        query: '宠物衣服',
        searchUrl: 'https://s.1688.com/selloffer/offer_search.htm?keywords=%B3%E8%CE%EF',
      },
    }),
  });

  // 等待命令进入 SUBMIT_HOMEPAGE_SEARCH 阻塞态
  await new Promise((r) => setTimeout(r, 450));
  assert.ok(h.callOrder.includes('tabs.sendMessage:42:SUBMIT_HOMEPAGE_SEARCH'));

  // 派发 ABORT
  await sock.onmessage({
    data: JSON.stringify({ type: 'ABORT', commandId: 'cmd-abort-1', generation: 1, reason: 'timeout' }),
  });
  await cmdPromise;
  await new Promise((r) => setTimeout(r, 30));

  // 中止后不得触发 fallback 导航，不得发送 RESULT/ERROR
  assert.equal(h.callOrder.filter((c) => c.includes('NAVIGATE_IN_PAGE')).length, 0);
  assert.equal(h.callOrder.filter((c) => c.startsWith('tabs.update:')).length, 0);
  const replies = sock.sent.map((s) => JSON.parse(s)).filter((m) => m.commandId === 'cmd-abort-1');
  assert.equal(replies.length, 0);
});

test('background.js：search_products 已在 www.1688.com 时跳过冗余 reload，且回退使用页面内 NAVIGATE_IN_PAGE 保留 Referer', async () => {
  const targetSearchUrl = 'https://s.1688.com/selloffer/offer_search.htm?keywords=%B3%E8%CE%EF%D2%C2%B7%FE';
  const h = await loadBackgroundHarness({
    fastSleep: true,
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688首页', status: 'complete', active: true }],
    onSendMessage: (tabId, msg, tabsMap, onUpdatedHub) => {
      if (msg.action === 'DISMISS_POPUPS') return { ok: true, payload: { ok: true } };
      if (msg.action === 'SUBMIT_HOMEPAGE_SEARCH') {
        return { ok: true, payload: { submitted: false, beforeUrl: 'https://www.1688.com/' } };
      }
      if (msg.action === 'NAVIGATE_IN_PAGE') {
        setTimeout(() => {
          tabsMap.get(tabId).url = msg.params.url;
          tabsMap.get(tabId).status = 'complete';
          onUpdatedHub.emit(tabId, { status: 'complete' });
        }, 5);
        return { ok: true, payload: { navigating: true, url: msg.params.url } };
      }
      if (msg.action === 'WAIT_CAPTURE') {
        return { ok: true, payload: { url: targetSearchUrl, mtopTexts: ['mtopjsonp1({})'] } };
      }
      return { ok: true, payload: {} };
    },
  });

  const res = await h.sandbox.handleSearchProducts({
    query: '宠物衣服',
    searchUrl: targetSearchUrl,
    sort: 'relevance',
  });

  assert.equal(res.url, targetSearchUrl);
  // 已在 www.1688.com -> 0 次 tabs.update（既没有冗余重载首页，也没有冷跳 s.1688.com）
  assert.equal(h.callOrder.filter((c) => c.startsWith('tabs.update:')).length, 0);
  // 必须通过页面内 NAVIGATE_IN_PAGE 完成跳转以保留 Referer
  assert.ok(h.callOrder.includes('tabs.sendMessage:42:NAVIGATE_IN_PAGE'));
});

test('background.js：search_by_image 无健康标签时先预热 www.1688.com 再页面内跳转 air.1688.com、轮询 CLICK_IMAGE_SEARCH_SUBMIT（uploading -> clicked）与 imageId 回退', async () => {
  const uploadPageUrl = 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch';
  const resultPageUrl = `${uploadPageUrl}&imageId=998877`;
  let submitCalls = 0;
  let captureCalls = 0;

  const h = await loadBackgroundHarness({
    fastSleep: true,
    initialTabs: [],
    onSendMessage: (tabId, msg, tabsMap, onUpdatedHub) => {
      if (msg.action === 'NAVIGATE_IN_PAGE') {
        setTimeout(() => {
          tabsMap.get(tabId).url = msg.params.url;
          tabsMap.get(tabId).status = 'complete';
          onUpdatedHub.emit(tabId, { status: 'complete' });
        }, 5);
        return { ok: true, payload: { navigating: true, url: msg.params.url } };
      }
      if (msg.action === 'UPLOAD_IMAGE_SEARCH') {
        assert.equal(tabsMap.get(tabId).url, uploadPageUrl);
        return { ok: true, payload: { uploaded: true, method: 'input_file', hasPreview: true, url: uploadPageUrl } };
      }
      if (msg.action === 'CLICK_IMAGE_SEARCH_SUBMIT') {
        submitCalls += 1;
        if (submitCalls === 1) {
          return { ok: true, payload: { clicked: false, uploading: true } };
        }
        tabsMap.get(tabId).url = resultPageUrl;
        return { ok: true, payload: { clicked: true, selector: 'copy-image-search-btn' } };
      }
      if (msg.action === 'WAIT_CAPTURE') {
        captureCalls += 1;
        const curUrl = tabsMap.get(tabId).url;
        if (captureCalls === 2) {
          return { ok: true, payload: { url: curUrl, mtopTexts: ['reqTppId_32517_getOfferList1({"ok":1})'] } };
        }
        return { ok: true, payload: { url: curUrl, mtopTexts: [] } };
      }
      return { ok: true, payload: {} };
    },
  });

  const res = await h.sandbox.handleSearchByImage({
    imageName: 'pet.png',
    mimeType: 'image/png',
    imageBase64: 'AAAA',
  });

  assert.equal(submitCalls, 2);
  assert.equal(res.imageId, '998877');
  assert.equal(res.resultUrl, resultPageUrl);
  // 新建标签页必须是 https://www.1688.com/ 预热页，而非冷跳 s.1688.com
  const createCalls = h.callOrder.filter((c) => c.startsWith('tabs.create:'));
  assert.deepEqual(createCalls, ['tabs.create:https://www.1688.com/']);
  // 绝不使用冷 tabs.update
  assert.equal(h.callOrder.filter((c) => c.startsWith('tabs.update:')).length, 0);
  // 两次跳转（pc-image-search 上传页与 pc-image-search&imageId=998877）均走页面内 NAVIGATE_IN_PAGE
  const inPageCalls = h.callOrder.filter((c) => c.includes('NAVIGATE_IN_PAGE'));
  assert.equal(inPageCalls.length, 2);
});

test('background.js：search_by_image 上传失败或未生成 imageId 时 fail-fast 50001', async () => {
  // 1) UPLOAD_IMAGE_SEARCH 返回 uploaded: false -> 立即 50001，不调用 CLICK_IMAGE_SEARCH_SUBMIT 或 WAIT_CAPTURE
  const hUploadFail = await loadBackgroundHarness({
    fastSleep: true,
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }],
    onSendMessage: (tabId, msg, tabsMap, onUpdatedHub) => {
      if (msg.action === 'NAVIGATE_IN_PAGE') {
        setTimeout(() => {
          tabsMap.get(tabId).url = msg.params.url;
          tabsMap.get(tabId).status = 'complete';
          onUpdatedHub.emit(tabId, { status: 'complete' });
        }, 5);
        return { ok: true, payload: { navigating: true, url: msg.params.url } };
      }
      if (msg.action === 'UPLOAD_IMAGE_SEARCH') {
        return { ok: true, payload: { uploaded: false, method: 'none', hasPreview: false, url: tabsMap.get(tabId).url } };
      }
      return { ok: true, payload: {} };
    },
  });

  await assert.rejects(
    () =>
      hUploadFail.sandbox.handleSearchByImage({
        imageName: 'pet.png',
        mimeType: 'image/png',
        imageBase64: 'AAAA',
      }),
    (err) => err.code === 50001 && /未找到图片上传控件/.test(err.message),
  );
  assert.equal(hUploadFail.callOrder.filter((c) => c.includes('CLICK_IMAGE_SEARCH_SUBMIT')).length, 0);
  assert.equal(hUploadFail.callOrder.filter((c) => c.includes('WAIT_CAPTURE')).length, 0);

  // 2) 未生成 imageId 时在 urlDeadline 后 fail-fast 50001，不再浪费 25s WAIT_CAPTURE
  const hNoImageId = await loadBackgroundHarness({
    fastSleep: true,
    virtualClock: true,
    initialTabs: [
      {
        id: 42,
        url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch&imageId=111222',
        title: '旧图搜页',
        status: 'complete',
        active: true,
      },
    ],
    onSendMessage: (tabId, msg, tabsMap, onUpdatedHub) => {
      if (msg.action === 'NAVIGATE_IN_PAGE') {
        setTimeout(() => {
          tabsMap.get(tabId).url = msg.params.url;
          tabsMap.get(tabId).status = 'complete';
          onUpdatedHub.emit(tabId, { status: 'complete' });
        }, 5);
        return { ok: true, payload: { navigating: true, url: msg.params.url } };
      }
      if (msg.action === 'UPLOAD_IMAGE_SEARCH') {
        assert.ok(!tabsMap.get(tabId).url.includes('imageId=111222'), '必须先清除旧 imageId 再上传');
        return { ok: true, payload: { uploaded: true, method: 'input_file', hasPreview: true } };
      }
      if (msg.action === 'CLICK_IMAGE_SEARCH_SUBMIT') {
        return { ok: true, payload: { clicked: false } };
      }
      return { ok: true, payload: {} };
    },
  });

  await assert.rejects(
    () =>
      hNoImageId.sandbox.handleSearchByImage({
        imageName: 'pet.png',
        mimeType: 'image/png',
        imageBase64: 'AAAA',
      }),
    (err) => err.code === 50001 && /未生成 imageId/.test(err.message),
  );
  assert.equal(hNoImageId.callOrder.filter((c) => c.includes('WAIT_CAPTURE')).length, 0);
});

test('background.js：check_login(probeOnline=false) 跳过 enforceLocalCooldown 且不修改 lastPageActionAt', async () => {
  const h = await loadBackgroundHarness({
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }],
  });

  await h.sandbox.connect();
  await new Promise((r) => setTimeout(r, 15));
  const sock = h.wsInstances[0];
  sock.readyState = h.MockWebSocket.OPEN;

  await sock.onmessage({
    data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-cool', generation: 1 }),
  });
  await new Promise((r) => setTimeout(r, 15));
  await sock.onmessage({
    data: JSON.stringify({ type: 'HELLO_ACK', generation: 1, config: { cooldownMs: 10_000 } }),
  });

  // 模拟刚完成一次页面操作（cooldown 10s 仍在生效窗口内）
  const fixedTs = Date.now();
  vm.runInContext(`lastPageActionAt = ${fixedTs};`, h.sandbox);

  sock.sent.length = 0;
  const started = Date.now();
  await sock.onmessage({
    data: JSON.stringify({
      type: 'CMD',
      commandId: 'cmd-chk-offline',
      generation: 1,
      action: 'check_login',
      params: { probeOnline: false },
    }),
  });
  const elapsed = Date.now() - started;

  assert.ok(elapsed < 500, `probeOnline=false 不应等待 10s 冷却，实际耗时 ${elapsed}ms`);
  assert.equal(vm.runInContext('lastPageActionAt', h.sandbox), fixedTs);
  const reply = JSON.parse(sock.sent[0]);
  assert.equal(reply.type, 'RESULT');
  assert.equal(reply.payload.loggedIn, true);
  assert.equal(reply.payload.probeOnline, false);
});

test('background.js：ws1 被 ws2 接管后，过时 ws1 的 onopen/CHALLENGE/onerror/onclose 不篡改 ws2 状态、不中止 ws2 命令且不调度额外重连', async () => {
  const scheduled = [];
  let timerSeq = 1;
  const h = await loadBackgroundHarness({
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }],
    onSendMessage: (tabId, msg) => {
      if (msg.action === 'DISMISS_POPUPS') return { ok: true, payload: { ok: true } };
      if (msg.action === 'SUBMIT_HOMEPAGE_SEARCH') return new Promise(() => {});
      return { ok: true, payload: {} };
    },
    setTimeout: (fn, ms, ...args) => {
      if (ms >= 1000) {
        const entry = { id: timerSeq++, ms, cleared: false };
        scheduled.push(entry);
        return entry;
      }
      return setTimeout(fn, ms, ...args);
    },
    clearTimeout: (handle) => {
      if (handle && typeof handle === 'object' && 'cleared' in handle) {
        handle.cleared = true;
        return;
      }
      clearTimeout(handle);
    },
  });

  await h.sandbox.connect();
  await new Promise((r) => setTimeout(r, 15));
  assert.equal(h.wsInstances.length, 1);
  const ws1 = h.wsInstances[0];
  ws1.readyState = h.MockWebSocket.OPEN;
  await ws1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok1', generation: 1 }) });
  await ws1.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK', generation: 1, config: { cooldownMs: 0 } }) });

  // ws1 进入 CLOSING 后连接 ws2 接管
  ws1.readyState = h.MockWebSocket.CLOSING;
  await h.sandbox.connect();
  assert.equal(h.wsInstances.length, 2);
  const ws2 = h.wsInstances[1];
  ws2.readyState = h.MockWebSocket.OPEN;
  ws2.onopen();
  await ws2.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok2', generation: 2 }) });
  await ws2.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK', generation: 2, config: { cooldownMs: 0 } }) });

  // 在 ws2 上启动一个进行中的 CMD（等待 SUBMIT_HOMEPAGE_SEARCH）
  const activeCmdPromise = ws2.onmessage({
    data: JSON.stringify({
      type: 'CMD',
      commandId: 'cmd-ws2-active',
      generation: 2,
      action: 'search_products',
      params: {
        query: '宠物衣服',
        searchUrl: 'https://s.1688.com/selloffer/offer_search.htm?keywords=%B3%E8%CE%EF',
      },
    }),
  });
  await new Promise((r) => setTimeout(r, 30));
  const activeSizeBefore = vm.runInContext('activeCommands.size', h.sandbox);
  assert.equal(activeSizeBefore, 1, 'ws2 上应有 1 个活动命令');
  const activeEntry = vm.runInContext("activeCommands.get('cmd-ws2-active')", h.sandbox);
  assert.equal(activeEntry.controller.signal.aborted, false);

  const timersBefore = scheduled.length;
  ws1.sent.length = 0;
  ws2.sent.length = 0;

  // 滞后的 ws1 回调全部到达（包含 onopen、恶意 CHALLENGE、onerror、onclose）
  vm.runInContext('reconnectDelay = 4000;', h.sandbox);
  ws1.onopen();
  assert.equal(vm.runInContext('reconnectDelay', h.sandbox), 4000, '过时 ws1.onopen 不得重置 reconnectDelay');

  await ws1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'STALE_TOK1', generation: 1 }) });
  ws1.onerror();
  ws1.readyState = h.MockWebSocket.CLOSED;
  ws1.onclose();

  assert.equal(vm.runInContext('ws', h.sandbox), ws2, 'ws1.onclose 不得覆盖 ws2');
  assert.equal(vm.runInContext('channelToken', h.sandbox), 'tok2', 'ws1 CHALLENGE 不得篡改 channelToken');
  assert.equal(vm.runInContext('generation', h.sandbox), 2, 'ws1 CHALLENGE 不得篡改 generation');
  assert.equal(vm.runInContext('helloed', h.sandbox), true, 'ws1.onclose 不得重置 helloed');
  assert.equal(activeEntry.controller.signal.aborted, false, 'ws1 CHALLENGE/onclose 不得中止 ws2 的活动命令');
  assert.equal(vm.runInContext('activeCommands.size', h.sandbox), 1);
  assert.equal(scheduled.length, timersBefore, '过时 ws1.onclose 不得调度额外 reconnectTimer');
  assert.equal(ws1.sent.length, 0);
  assert.equal(ws2.sent.length, 0);

  // 清理 ws2 挂起命令，并验证活动 ws2 关闭时会正常调度 1 次重连
  ws2.close();
  await activeCmdPromise;
  assert.equal(activeEntry.controller.signal.aborted, true);
  assert.equal(vm.runInContext('ws', h.sandbox), null);
  assert.equal(scheduled.length, timersBefore + 1, '活动 ws2 关闭时应调度 1 次重连');
});

test('GAP-11：ws1 在途 CMD 于 ws1 CLOSING -> connect() 打开 ws2 后且 ws2 尚未收到 CHALLENGE 前 reject/resolve，绝不向 ws2 发送 ERROR/RESULT，且真实 ws-bridge 不断开 ws2', async () => {
  // Part 1a: 确定性 MockWebSocket 验证（在途 CMD 抛出非 abort 错误路径）
  let rejectTabsCreate;
  let tabsCreateEntered;
  const tabsCreateEnteredPromise = new Promise((res) => {
    tabsCreateEntered = res;
  });
  const hMockErr = await loadBackgroundHarness({
    fastSleep: true,
    initialTabs: [],
    onTabsCreate: () => {
      tabsCreateEntered();
      return new Promise((_, rej) => {
        rejectTabsCreate = rej;
      });
    },
  });

  await hMockErr.sandbox.connect();
  await new Promise((r) => setTimeout(r, 15));
  const mWs1 = hMockErr.wsInstances[0];
  mWs1.readyState = hMockErr.MockWebSocket.OPEN;
  await mWs1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-m1', generation: 1 }) });
  await mWs1.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK', generation: 1, config: { cooldownMs: 0 } }) });

  const pErrCmd = mWs1.onmessage({
    data: JSON.stringify({
      type: 'CMD',
      commandId: 'cmd-gen1-err',
      generation: 1,
      action: 'get_offer',
      params: { offerId: '10001' },
    }),
  });
  await tabsCreateEnteredPromise;
  assert.equal(typeof rejectTabsCreate, 'function');

  mWs1.readyState = hMockErr.MockWebSocket.CLOSING;
  await hMockErr.sandbox.connect();
  assert.equal(hMockErr.wsInstances.length, 2);
  const mWs2 = hMockErr.wsInstances[1];
  mWs2.readyState = hMockErr.MockWebSocket.OPEN;
  mWs2.onopen();

  mWs1.sent.length = 0;
  mWs2.sent.length = 0;

  rejectTabsCreate(new Error('chrome.tabs.create is not a function'));
  await pErrCmd;
  await new Promise((r) => setTimeout(r, 20));
  assert.deepEqual(mWs2.sent, [], 'ws2 在收到 CHALLENGE / 完成 HELLO 前绝不能发送任何陈旧 ERROR 帧');

  await mWs2.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-m2', generation: 2 }) });
  assert.equal(mWs2.sent.length, 1);
  assert.equal(JSON.parse(mWs2.sent[0]).type, 'HELLO');
  await mWs2.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK', generation: 2, config: { cooldownMs: 0 } }) });
  assert.equal(vm.runInContext('helloed', hMockErr.sandbox), true);

  // Part 1b: 确定性 MockWebSocket 验证（在途 CMD 正常 resolve 返回 RESULT 路径）
  let resolveSendMsg;
  let sendMsgEntered;
  const sendMsgEnteredPromise = new Promise((res) => {
    sendMsgEntered = res;
  });
  const hMockRes = await loadBackgroundHarness({
    fastSleep: true,
    initialTabs: [{ id: 42, url: 'https://www.1688.com/', title: '1688', status: 'complete', active: true }],
    onSendMessage: (_tabId, msg) => {
      if (msg.action === 'DISMISS_POPUPS') return { ok: true, payload: { ok: true } };
      if (msg.action === 'SUBMIT_HOMEPAGE_SEARCH') {
        sendMsgEntered();
        return new Promise((res) => {
          resolveSendMsg = res;
        });
      }
      if (msg.action === 'WAIT_CAPTURE') {
        return { ok: true, payload: { url: 'https://s.1688.com/', mtopTexts: ['mtopjsonp1({})'] } };
      }
      return { ok: true, payload: {} };
    },
  });

  await hMockRes.sandbox.connect();
  await new Promise((r) => setTimeout(r, 15));
  const r1 = hMockRes.wsInstances[0];
  r1.readyState = hMockRes.MockWebSocket.OPEN;
  await r1.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-r1', generation: 1 }) });
  await r1.onmessage({ data: JSON.stringify({ type: 'HELLO_ACK', generation: 1, config: { cooldownMs: 0 } }) });

  const pResCmd = r1.onmessage({
    data: JSON.stringify({
      type: 'CMD',
      commandId: 'cmd-gen1-res',
      generation: 1,
      action: 'search_products',
      params: { query: '宠物衣服', searchUrl: 'https://s.1688.com/selloffer/offer_search.htm?keywords=test' },
    }),
  });
  await sendMsgEnteredPromise;
  assert.equal(typeof resolveSendMsg, 'function');

  r1.readyState = hMockRes.MockWebSocket.CLOSING;
  await hMockRes.sandbox.connect();
  assert.equal(hMockRes.wsInstances.length, 2);
  const r2 = hMockRes.wsInstances[1];
  r2.readyState = hMockRes.MockWebSocket.OPEN;
  r2.onopen();
  r2.sent.length = 0;

  resolveSendMsg({ ok: true, payload: { submitted: false, beforeUrl: 'https://www.1688.com/' } });
  await pResCmd;
  await new Promise((r) => setTimeout(r, 20));
  assert.deepEqual(r2.sent, [], 'ws2 在收到 CHALLENGE / 完成 HELLO 前绝不能发送任何陈旧 RESULT 帧');

  await r2.onmessage({ data: JSON.stringify({ type: 'CHALLENGE', channelToken: 'tok-r2', generation: 2 }) });
  assert.equal(r2.sent.length, 1);
  assert.equal(JSON.parse(r2.sent[0]).type, 'HELLO');

  // Part 2: 真实 ws-bridge.js 闭环验证（确认 ws2 不会被 channelToken 握手失败踢断）
  const bridge = createBridge({
    pageCooldownMs: 0,
    logger: { info() {}, warn() {}, error() {} },
  });
  const server = http.createServer((_req, res) => {
    res.writeHead(404);
    res.end();
  });
  server.on('upgrade', bridge.handleUpgrade);
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;

  let ws2ChallengeHold = null;
  let releaseWs2Challenge = null;
  const ws2ChallengePromise = new Promise((res) => {
    releaseWs2Challenge = res;
  });

  const realSpyInstances = [];
  class SpyRealWebSocket extends globalThis.WebSocket {
    constructor(url) {
      super(url);
      this.sent = [];
      this._forcedReadyState = null;
      this._onmessageHandler = null;
      realSpyInstances.push(this);
    }
    get readyState() {
      return this._forcedReadyState !== null ? this._forcedReadyState : super.readyState;
    }
    set readyState(v) {
      this._forcedReadyState = v;
    }
    set onmessage(fn) {
      this._onmessageHandler = fn;
      super.onmessage = async (event) => {
        if (realSpyInstances[1] === this && ws2ChallengeHold) {
          ws2ChallengeHold(event);
          await ws2ChallengePromise;
        }
        return this._onmessageHandler?.(event);
      };
    }
    get onmessage() {
      return this._onmessageHandler;
    }
    send(data) {
      this.sent.push(data);
      return super.send(data);
    }
  }

  let rejectRealTabsCreate;
  let realTabsCreateEntered;
  const realTabsCreateEnteredPromise = new Promise((res) => {
    realTabsCreateEntered = res;
  });

  const hReal = await loadBackgroundHarness({
    WebSocket: SpyRealWebSocket,
    storageGet: async (key) => (key === 'wsUrl' ? { wsUrl: `ws://127.0.0.1:${port}/ws` } : {}),
    initialTabs: [],
    onTabsCreate: () => {
      realTabsCreateEntered();
      return new Promise((_, rej) => {
        rejectRealTabsCreate = rej;
      });
    },
  });

  try {
    // 等待 ws1 与真实 ws-bridge 完成 HELLO/HELLO_ACK
    const deadline = Date.now() + 3000;
    while (!bridge.state().connected && Date.now() < deadline) {
      await new Promise((r) => setTimeout(r, 15));
    }
    assert.equal(bridge.state().connected, true, 'ws1 应已与真实 ws-bridge 完成握手');
    assert.equal(realSpyInstances.length, 1);
    const rWs1 = realSpyInstances[0];

    // 通过真实 ws-bridge 下发 get_offer 命令，卡在 onTabsCreate
    const cmdPromise = bridge.call('get_offer', { offerId: '1688001' }, { timeoutMs: 5000 }).catch((e) => e);
    await realTabsCreateEnteredPromise;

    // 准备拦截 ws2 的 CHALLENGE 以保证窗口必现，同时将 ws1 置为 CLOSING 并触发 connect() 打开 ws2
    let ws2ChallengeEventSeen = false;
    const ws2ChallengeSeenPromise = new Promise((res) => {
      ws2ChallengeHold = () => {
        ws2ChallengeEventSeen = true;
        res();
      };
    });

    rWs1.readyState = 2; // CLOSING
    await hReal.sandbox.connect();
    assert.equal(realSpyInstances.length, 2, '应建立新连接 ws2');
    const rWs2 = realSpyInstances[1];

    // 等待 ws2 OPEN 且真实 ws-bridge 已发来 CHALLENGE（此时 ws2 仍处于未发 HELLO 前）
    await ws2ChallengeSeenPromise;
    assert.equal(ws2ChallengeEventSeen, true);
    rWs2.sent.length = 0;

    // 在 ws2 发送 HELLO 前触发 ws1 在途 CMD 报错
    rejectRealTabsCreate(new Error('chrome.tabs.create is not a function'));
    await new Promise((r) => setTimeout(r, 30));

    assert.deepEqual(rWs2.sent, [], '真实 ws-bridge 场景下 ws2 在 HELLO 前绝不能收到泄漏帧');

    // 放行 ws2 处理 CHALLENGE -> 发送 HELLO -> 完成 HELLO_ACK
    ws2ChallengeHold = null;
    releaseWs2Challenge();
    const waitWs2Deadline = Date.now() + 3000;
    while ((!bridge.state().connected || rWs2.sent.length === 0) && Date.now() < waitWs2Deadline) {
      await new Promise((r) => setTimeout(r, 15));
    }
    await new Promise((r) => setTimeout(r, 30));

    assert.equal(rWs2.sent.length, 1, 'ws2 应只发送 1 条 HELLO 帧');
    assert.equal(JSON.parse(rWs2.sent[0]).type, 'HELLO');
    assert.equal(bridge.state().connected, true, '真实 ws-bridge 绝不能因泄漏帧断开 ws2');
    assert.equal(bridge.state().reason, null);
    await cmdPromise;
  } finally {
    try {
      hReal.sandbox.abortAllActiveCommands('test_cleanup');
    } catch {
      /* ignore */
    }
    for (const s of realSpyInstances) {
      try {
        s.close();
      } catch {
        /* ignore */
      }
    }
    try {
      vm.runInContext('if (reconnectTimer) { clearTimeout(reconnectTimer); reconnectTimer = null; }', hReal.sandbox);
    } catch {
      /* ignore */
    }
    bridge.close();
    await new Promise((res) => server.close(res));
  }
});

test('background handleGetOffer：代发下单打开 sku-panel iframe 时通过 chrome.scripting.executeScript 提取货价+运费并关闭弹窗', async () => {
  const sentActions = [];
  const executeCalls = [];
  const h = await loadBackgroundHarness({
    initialTabs: [{ id: 88, url: 'https://detail.1688.com/offer/1094876770391.html', title: 'offer', status: 'complete', active: true }],
    onSendMessage: (tabId, msg) => {
      sentActions.push(msg?.action);
      if (msg?.action === 'WAIT_OFFER_CAPTURE') {
        return {
          ok: true,
          payload: {
            url: 'https://detail.1688.com/offer/1094876770391.html',
            mtopRaws: [],
            descPayloads: [],
            descNeedsBinaryUrls: [],
            dom: { title: '测试宠物衣' },
          },
        };
      }
      if (msg?.action === 'OPEN_DROPSHIP_MODAL') {
        return {
          ok: true,
          payload: {
            opened: true,
            mode: 'iframe',
            iframeSrc: 'https://air.1688.com/app/upkg-solution/od-panel/sku-panel.html?offerId=1094876770391&actionType=dxOrder',
          },
        };
      }
      if (msg?.action === 'CLOSE_DROPSHIP_MODAL') {
        return { ok: true, payload: { closed: true } };
      }
      return { ok: true, payload: {} };
    },
    executeScript: async (opts) => {
      executeCalls.push({ allFrames: opts?.target?.allFrames, world: opts?.world, tabId: opts?.target?.tabId });
      return [
        { frameId: 0, result: null },
        {
          frameId: 123,
          result: {
            source: 'dropship_iframe',
            unitPriceYuan: 9.9,
            unitPriceCents: 990,
            shippingFeeYuan: 3,
            shippingFeeCents: 300,
            totalPurchaseYuan: 12.9,
            totalPurchaseCents: 1290,
            freeShipping: false,
            summaryText: '已选1款1个 ¥9.90 另需运费（预估）¥3',
          },
        },
      ];
    },
  });

  const out = await h.sandbox.handleGetOffer({ offerId: '1094876770391' });
  assert.deepEqual(sentActions, ['WAIT_OFFER_CAPTURE', 'OPEN_DROPSHIP_MODAL', 'CLOSE_DROPSHIP_MODAL']);
  assert.equal(executeCalls.length, 1);
  assert.equal(executeCalls[0].allFrames, true);
  assert.equal(out.dom.dropshipPricing.source, 'dropship_iframe');
  assert.equal(out.dom.dropshipPricing.unitPriceCents, 990);
  assert.equal(out.dom.dropshipPricing.shippingFeeCents, 300);
  assert.equal(out.dom.dropshipPricing.totalPurchaseCents, 1290);
});
