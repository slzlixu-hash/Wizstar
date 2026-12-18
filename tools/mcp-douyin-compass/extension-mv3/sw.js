/**
 * sw.js —— MV3 Service Worker（WS 客户端 / 指令路由）
 *
 * 与 server/bridge.js 的消息协议对齐：
 *   服务 → 探针：CHALLENGE / HELLO_ACK / CMD / PING / ABORT
 *   探针 → 服务：HELLO / RESULT / ERROR / PONG / EVENT
 *
 * 生命周期要点：
 *   - MV3 SW 空闲约 30s 会被挂起。WS 断线后按指数退避重连；服务端 generation 会递增，
 *     旧任务自动作废，重连后由平台侧决定是否重跑（服务绝不伪造在线）。
 *   - 每次连接使用服务端下发的一次性 channelToken，经 content 下发给 MAIN world 探针。
 *   - 指令只转发给「罗盘域名」的标签页，且只回传响应体，绝不回传 Cookie / 凭证。
 *
 * 权限最小化：manifest 仅申请 storage + 罗盘域名 + 127.0.0.1:5206。
 */
'use strict';

const DEFAULT_WS = 'ws://127.0.0.1:5206/ws';
const DEFAULT_SELECTORS_URL = 'http://127.0.0.1:5206/selectors.json';
const COMPASS_MATCH = 'https://compass.jinritemai.com/*';
const ALLOWED_HOSTS = new Set(['compass.jinritemai.com']);
const RECONNECT_BASE_MS = 1000;
const RECONNECT_MAX_MS = 15000;
// 捕获类指令在 SW 侧的 race 上限：必须 > content 捕获等待(35s)、< 服务端桥接(42s)。
// params.timeoutMs 仍随 params 透传给 content 控制其等待时长，这里只约束 SW 自己别提前放弃。
const CAPTURE_RACE_MS = 40000;

let ws = null;
let connecting = false;
let channelToken = null;
let generation = 0;
let selectors = null;
let reconnectDelay = RECONNECT_BASE_MS;
let reconnectTimer = null;
let helloed = false;
let stopped = false;
let lockedTabId = null;

function isAllowedCompassUrl(rawUrl) {
  if (!rawUrl || typeof rawUrl !== 'string') return false;
  try {
    const u = new URL(rawUrl, 'https://compass.jinritemai.com');
    return u.protocol === 'https:' && ALLOWED_HOSTS.has(u.hostname);
  } catch (_) {
    return false;
  }
}

// ------------------------------------------------------------- 配置

async function getConfig() {
  const stored = await chrome.storage.local.get(['wsUrl', 'selectorsUrl']);
  return {
    wsUrl: stored.wsUrl || DEFAULT_WS,
    selectorsUrl: stored.selectorsUrl || DEFAULT_SELECTORS_URL
  };
}

async function loadSelectors(url) {
  try {
    const res = await fetch(url, { cache: 'no-store' });
    if (!res.ok) throw new Error('HTTP ' + res.status);
    const json = await res.json();
    selectors = json;
    await chrome.storage.local.set({ selectors, selectorsUpdatedAt: Date.now() });
    return selectors;
  } catch (e) {
    // 服务未启动时退回上次缓存，保证扩展可装可用
    const cached = await chrome.storage.local.get(['selectors']);
    selectors = cached.selectors || null;
    return selectors;
  }
}

// ------------------------------------------------------------- 标签页定位

async function findCompassTab(preferredUrlMatch) {
  const allTabs = await chrome.tabs.query({ url: COMPASS_MATCH });
  if (!allTabs.length) return null;
  if (preferredUrlMatch) {
    const matched = allTabs.filter((t) => String(t.url || '').includes(preferredUrlMatch));
    if (matched.length) return matched.find((t) => t.active) || matched[0];
  }
  if (lockedTabId !== null) {
    const locked = allTabs.find((t) => t.id === lockedTabId);
    if (locked) return locked;
  }
  return allTabs.find((t) => t.active) || allTabs[0];
}

async function execOnTab(tabId, action, params = {}, timeoutMs = 25000) {
  const commandId = `cmd-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
  const response = await Promise.race([
    chrome.tabs.sendMessage(tabId, {
      type: 'PROBE_EXEC', commandId, action, params, channelToken
    }),
    new Promise((_, reject) => setTimeout(() => reject(new Error('标签页响应超时')), timeoutMs))
  ]);
  if (!response) throw new Error('标签页无响应（content script 可能未注入）');
  if (!response.ok) throw new Error(response.error || '探针指令失败');
  return response.payload;
}

async function execOnPage(action, params = {}, timeoutMs = 25000) {
  const tab = await findCompassTab();
  if (!tab) throw new Error('未找到已打开的抖店罗盘标签页');
  return await execOnTab(tab.id, action, params, timeoutMs);
}

/** HELLO 专用：把 token 与 selectors 首次下发给 content（同时放顶层与 params 兼容）。 */
async function helloOnPage(payload, targetTab = null) {
  const tab = targetTab || await findCompassTab();
  if (!tab) return { ok: false, loggedIn: false, note: '未找到罗盘标签页' };
  try {
    const res = await chrome.tabs.sendMessage(tab.id, {
      type: 'PROBE_EXEC', commandId: 'hello', action: 'HELLO',
      params: payload, selectors: payload && payload.selectors ? payload.selectors : selectors, channelToken
    });
    return res && res.ok ? res.payload : { ok: false, loggedIn: false };
  } catch (_) {
    return { ok: false, loggedIn: false, note: 'content script 尚未就绪' };
  }
}

function waitTabComplete(tabId, timeoutMs = 20000) {
  return new Promise((resolve, reject) => {
    let settled = false;
    const cleanup = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
    };
    const onUpdated = (updatedTabId, changeInfo) => {
      if (updatedTabId === tabId && changeInfo.status === 'complete') {
        cleanup();
        resolve(true);
      }
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error(`等待罗盘页面加载超时（${timeoutMs}ms）`));
    }, timeoutMs);
    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.get(tabId).then((t) => {
      if (t && t.status === 'complete') {
        cleanup();
        resolve(true);
      }
    }).catch(() => {});
  });
}

async function waitHelloOnTab(tab, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const res = await helloOnPage({ token: channelToken, selectors }, tab);
    if (res && res.ok) return res;
    await new Promise((r) => setTimeout(r, 250));
  }
  return { ok: false, loggedIn: false, note: '页面跳转后探针脚本握手超时' };
}

/**
 * 方案 A 页面先行定位：优先复用已停在目标 URL 的罗盘标签页（零刷新）；
 * 若没有，则在当前罗盘标签页内直接导航到目标 URL，并等待注入就绪。
 */
async function ensurePage(params = {}) {
  const targetUrl = String(params.url || '').trim();
  const urlMatch = String(params.urlMatch || '').trim();
  const readySelectors = Array.isArray(params.readySelectors) ? params.readySelectors : [];
  const readyTimeoutMs = Math.max(3000, Number(params.readyTimeoutMs) || 15000);
  if (!isAllowedCompassUrl(targetUrl)) {
    let badHost = targetUrl;
    try { badHost = new URL(targetUrl).hostname; } catch (_) {}
    throw new Error(`页面跳转域名白名单拒绝：${badHost}`);
  }

  const allTabs = await chrome.tabs.query({ url: COMPASS_MATCH });
  if (!allTabs.length) {
    throw new Error('未找到已打开的抖店罗盘标签页（请先在浏览器打开并登录抖店罗盘）');
  }

  let tab = urlMatch
    ? (allTabs.filter((t) => String(t.url || '').includes(urlMatch)).find((t) => t.active)
      || allTabs.find((t) => String(t.url || '').includes(urlMatch)))
    : null;
  let navigated = false;

  if (!tab) {
    tab = (lockedTabId !== null && allTabs.find((t) => t.id === lockedTabId))
      || allTabs.find((t) => t.active)
      || allTabs[0];
    navigated = true;
    await chrome.tabs.update(tab.id, { url: targetUrl, active: true });
    await waitTabComplete(tab.id, 20000);
    await waitHelloOnTab(tab, 8000);
  } else {
    await helloOnPage({ token: channelToken, selectors }, tab);
  }

  lockedTabId = tab.id;
  const readyPayload = await execOnTab(
    tab.id,
    'WAIT_READY',
    { selectors: readySelectors, timeoutMs: readyTimeoutMs },
    readyTimeoutMs + 5000
  );
  return {
    ok: true,
    navigated,
    tabId: tab.id,
    url: (readyPayload && readyPayload.url) || tab.url || targetUrl,
    loggedIn: readyPayload ? readyPayload.loggedIn !== false : true,
    ready: Boolean(readyPayload && readyPayload.ready),
    matchedSelector: (readyPayload && readyPayload.matchedSelector) || null
  };
}

// ------------------------------------------------------------- 指令分发

async function handleCommand(cmd) {
  const action = String(cmd.action || '');
  const params = cmd.params || {};
  switch (action) {
    case 'ENSURE_PAGE':
      return await ensurePage(params);
    case 'WAIT_READY':
      return await execOnPage('WAIT_READY', params, (Number(params.timeoutMs) || 15000) + 5000);
    case 'PAGE_FETCH':
      return await execOnPage('PAGE_FETCH', params, params.timeoutMs || 30000);
    case 'SET_RULES':
      return await execOnPage('SET_RULES', params);
    case 'SELECT_CATEGORY':
      // UI 驱动选类目 + 等待捕获，含逐级点击；SW race 固定 70s（content 内部等 60s）
      return await execOnPage('SELECT_CATEGORY', params, CAPTURE_RACE_MS);
    case 'CLEAR_CATEGORY':
      return await execOnPage('CLEAR_CATEGORY', params);
    case 'CAPTURE_SEARCH_WORDS':
      return await execOnPage('CAPTURE_SEARCH_WORDS', params, CAPTURE_RACE_MS);
    case 'CAPTURE_WORD_PRODUCTS':
      return await execOnPage('CAPTURE_WORD_PRODUCTS', params, CAPTURE_RACE_MS);
    case 'SWITCH_TAB':
      return await execOnPage('SWITCH_TAB', params);
    case 'SWITCH_TAB_CAPTURE':
      // 切榜 + 捕获切榜自动发出的请求（含前后等待）；SW race 固定 70s
      return await execOnPage('SWITCH_TAB_CAPTURE', params, CAPTURE_RACE_MS);
    case 'NEXT_PAGE':
      return await execOnPage('NEXT_PAGE', params);
    case 'NEXT_PAGE_CAPTURE':
      // 翻页 + 等待新页捕获（含点击与网络等待）；SW race 固定 70s
      return await execOnPage('NEXT_PAGE_CAPTURE', params, CAPTURE_RACE_MS);
    case 'PAGINATION':
      return await execOnPage('PAGINATION', params);
    case 'WAIT_CAPTURE':
      return await execOnPage('WAIT_CAPTURE', params, CAPTURE_RACE_MS);
    case 'GET_CATEGORY':
      return await execOnPage('GET_CATEGORY', params, params.timeoutMs || 15000);
    case 'READ_PRICES':
      return await execOnPage('READ_PRICES', params);
    case 'PING':
      return await execOnPage('PING', params);
    default:
      throw new Error(`未知探针指令：${action}`);
  }
}

function reply(cmd, payload, error) {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;
  ws.send(JSON.stringify({
    type: error ? 'ERROR' : 'RESULT',
    commandId: cmd.commandId,
    generation,
    ...(error ? { error } : { payload })
  }));
}

// ------------------------------------------------------------- WS 连接

async function connect() {
  if (stopped || connecting) return;
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  connecting = true;
  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }
  try {
    const cfg = await getConfig();
    if (stopped) return;
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
    let socket;
    try {
      socket = new WebSocket(cfg.wsUrl);
    } catch (e) {
      scheduleReconnect();
      return;
    }
    ws = socket;
    helloed = false;
    channelToken = null;

    socket.onopen = async () => {
      if (ws !== socket) return;
      reconnectDelay = RECONNECT_BASE_MS; // 连上即重置退避
      await loadSelectors(cfg.selectorsUrl);
    };

    socket.onmessage = async (event) => {
      if (ws !== socket) return;
      let msg;
      try { msg = JSON.parse(event.data); } catch (_) { return; }
      const type = String(msg.type || '');

      if (type === 'CHALLENGE') {
        channelToken = msg.channelToken;
        generation = msg.generation;
        const page = await helloOnPage({ token: channelToken, selectors });
        if (ws !== socket || socket.readyState !== WebSocket.OPEN) return;
        socket.send(JSON.stringify({
          type: 'HELLO',
          channelToken,
          tab: 'compass',
          url: page && page.url ? page.url : COMPASS_MATCH,
          loggedIn: Boolean(page && page.loggedIn),
          version: chrome.runtime.getManifest().version
        }));
        return;
      }

      if (type === 'HELLO_ACK') {
        helloed = true;
        return;
      }

      if (type === 'PING') {
        if (ws !== socket || socket.readyState !== WebSocket.OPEN) return;
        socket.send(JSON.stringify({ type: 'PONG', generation, ts: msg.ts }));
        return;
      }

      if (type === 'CMD') {
        // 代际号校验：重连前的指令直接丢弃
        if (Number(msg.generation) !== generation) return;
        try {
          const payload = await handleCommand(msg);
          if (ws !== socket) return;
          reply(msg, payload);
        } catch (e) {
          if (ws !== socket) return;
          reply(msg, null, String(e && e.message || e));
        }
        return;
      }

      if (type === 'ABORT') {
        // 服务端主动中断：无需回包，等待器已在服务端作废
        return;
      }
    };

    socket.onerror = () => {
      if (ws !== socket) return;
      /* 等 onclose 统一处理重连 */
    };

    socket.onclose = () => {
      if (ws !== socket) return;
      ws = null;
      helloed = false;
      channelToken = null;
      scheduleReconnect();
    };
  } finally {
    connecting = false;
  }
}

function scheduleReconnect() {
  if (stopped || reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, reconnectDelay);
  reconnectDelay = Math.min(reconnectDelay * 2, RECONNECT_MAX_MS);
}

// ------------------------------------------------------------- 事件与启动

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || message.type !== 'PROBE_EVENT') return;
  // 事件只上报状态，不携带任何凭证
  if (message.event === 'login' && ws && ws.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify({ type: 'EVENT', event: 'login', generation, loggedIn: Boolean(message.loggedIn) }));
  }
  if (message.event === 'ready' || message.event === 'channel') {
    sendResponse({ ok: true, connected: Boolean(ws && helloed), generation });
  }
});

chrome.runtime.onInstalled.addListener(() => { connect(); });
chrome.runtime.onStartup.addListener(() => { connect(); });

// SW 每次被唤醒都确保连接存在（MV3 挂起后由服务端 PING/消息唤醒）
if (!ws) connect();
