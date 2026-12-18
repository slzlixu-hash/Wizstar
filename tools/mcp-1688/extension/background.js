/**
 * background.js —— MV3 Service Worker（1688 ego 探针 WebSocket 客户端）
 *
 * 职责：
 *   - 主动连 ws://127.0.0.1:5207/ws，响应 CHALLENGE -> HELLO（携带 rotating channelToken）与 PING -> PONG。
 *   - chrome.alarms 30s 保活 + 指数退避重连（1s -> 15s）。
 *   - 标签页复用（lockedTabId）、页面冷却（cooldownMs）、Receiving end does not exist 脚本重注入恢复。
 *   - 只回传 Cookie 存在性布尔值（绝不泄露 Cookie.value）。
 *   - 遇到 punish / 滑块立即上报 41001 RISK_CONTROL，绝不自动点击或拖动滑块。
 *   - 支持 reload_extension：先回传 { reloading: true }，150ms 后 chrome.runtime.reload()。
 */
const DEFAULT_WS_URL = 'ws://127.0.0.1:5207/ws';
const KEEPALIVE_ALARM = 'mcp1688_keepalive';
const RECONNECT_MIN_MS = 1000;
const RECONNECT_MAX_MS = 15000;
const SITE_MATCH = 'https://*.1688.com/*';
const ALLOWED_PAGE_HOST_RE = /^(?:[a-z0-9-]+\.)*1688\.com$/i;
const ALLOWED_ASSET_HOST_RE = /^(?:[a-z0-9-]+\.)*(?:1688\.com|alicdn\.com|taobao\.com)$/i;
const KEY_SESSION_COOKIES = ['cookie2', 'unb', '_tb_token_', '__cn_logon__'];

let ws = null;
let connecting = false;
let helloed = false;
let channelToken = null;
let generation = 0;
let serverConfig = { cooldownMs: 5000 };
let reconnectDelay = RECONNECT_MIN_MS;
let reconnectTimer = null;
let lockedTabId = null;
let lastPageActionAt = 0;
const activeCommands = new Map();

function makeAbortError(reason = '指令已中止') {
  const err = new Error(typeof reason === 'string' ? reason : reason?.message || '指令已中止');
  err.name = 'AbortError';
  err.code = 'ABORTED';
  return err;
}

function isAbortError(err) {
  return Boolean(err && (err.name === 'AbortError' || err.code === 'ABORTED'));
}

function throwIfAborted(signal) {
  if (signal?.aborted) {
    throw makeAbortError(signal.reason);
  }
}

function sleep(ms, signal) {
  if (signal?.aborted) return Promise.reject(makeAbortError(signal.reason));
  return new Promise((resolve, reject) => {
    const onAbort = () => {
      clearTimeout(timer);
      reject(makeAbortError(signal.reason));
    };
    const timer = setTimeout(() => {
      signal?.removeEventListener?.('abort', onAbort);
      resolve();
    }, ms);
    signal?.addEventListener?.('abort', onAbort, { once: true });
  });
}

function log(...args) {
  console.log('[Wizstar1688Probe]', ...args);
}

function isAllowedPageUrl(rawUrl) {
  try {
    const u = new URL(String(rawUrl || ''));
    return u.protocol === 'https:' && ALLOWED_PAGE_HOST_RE.test(u.hostname);
  } catch {
    return false;
  }
}

function isAllowedAssetUrl(rawUrl) {
  try {
    const u = new URL(String(rawUrl || ''));
    return u.protocol === 'https:' && ALLOWED_ASSET_HOST_RE.test(u.hostname);
  } catch {
    return false;
  }
}

function randomCode(length) {
  const alphabet = '23456789ABCDEFGHJKMNPQRSTUVWXYZ';
  const bytes = new Uint8Array(length);
  crypto.getRandomValues(bytes);
  return [...bytes].map((b) => alphabet[b % alphabet.length]).join('');
}

async function getClientId() {
  try {
    const stored = await chrome.storage.local.get('clientId');
    if (stored && stored.clientId) return stored.clientId;
  } catch {
    /* ignore */
  }
  const clientId = `Z1688-${randomCode(6)}`;
  try {
    await chrome.storage.local.set({ clientId });
  } catch {
    /* ignore */
  }
  return clientId;
}

async function getWsUrl() {
  try {
    const stored = await chrome.storage.local.get('wsUrl');
    if (stored && stored.wsUrl) return String(stored.wsUrl);
  } catch {
    /* ignore */
  }
  return DEFAULT_WS_URL;
}

async function checkCookies1688() {
  const cookiePresent = {
    cookie2: false,
    unb: false,
    _tb_token_: false,
    __cn_logon__: false,
  };
  try {
    const cookies = await chrome.cookies.getAll({ domain: '1688.com' });
    const names = new Set((cookies || []).map((c) => c?.name).filter(Boolean));
    for (const key of KEY_SESSION_COOKIES) {
      cookiePresent[key] = names.has(key);
    }
    return {
      cookieCount: Array.isArray(cookies) ? cookies.length : 0,
      cookiePresent,
    };
  } catch {
    return { cookieCount: null, cookiePresent };
  }
}

function hasCoreSessionCookies(cookiePresent) {
  return Boolean(cookiePresent?.cookie2 && (cookiePresent?.unb || cookiePresent?.__cn_logon__));
}

async function list1688Tabs() {
  try {
    return await chrome.tabs.query({ url: SITE_MATCH });
  } catch {
    return [];
  }
}

function summarizeTabs(tabs) {
  return (tabs || []).slice(0, 20).map((t) => ({
    id: t.id,
    title: t.title || '',
    url: t.url || '',
    active: Boolean(t.active),
  }));
}

function classifyUrlState(url) {
  const u = String(url || '');
  if (/login\.(1688|taobao)\.com/i.test(u)) return 'login';
  if (/\/punish|x5secdata=/i.test(u)) return 'blocked';
  if (/wrongpage\.html/i.test(u)) return 'wrongpage';
  return 'ok';
}

function isHomepageUrl(rawUrl) {
  try {
    const u = new URL(String(rawUrl || ''));
    return u.protocol === 'https:' && u.hostname === 'www.1688.com' && (u.pathname === '/' || u.pathname === '');
  } catch {
    return false;
  }
}

function makeUpstreamError(message, retryable = true, details = null) {
  const err = new Error(message);
  err.code = 50001;
  err.retryable = retryable;
  err.details = details;
  return err;
}

function makeRiskOrLoginError(state, url, tabId) {
  if (state === 'blocked') {
    const tabHint = tabId !== undefined && tabId !== null ? `（tabId=${tabId}）` : '';
    const err = new Error(
      `RISK_CONTROL：命中 1688 滑块验证（punish 页${tabHint}），已保留该验证标签页，请在 ego 浏览器中手动完成验证后重试`,
    );
    err.code = 41001;
    err.retryable = false;
    err.details = { state: 'blocked', url, tabId };
    return err;
  }
  const err = new Error('NOT_LOGGED_IN：1688 登录态无效，请在 ego 浏览器中完成登录后重试');
  err.code = 41001;
  err.retryable = false;
  err.details = { state: 'login', url, tabId };
  return err;
}

async function assertNoBlocked1688Tab(signal) {
  throwIfAborted(signal);
  const tabs = await list1688Tabs();
  throwIfAborted(signal);
  const blockedTab = (tabs || []).find((t) => classifyUrlState(t.url) === 'blocked');
  if (blockedTab) {
    if (lockedTabId === blockedTab.id) lockedTabId = null;
    throw makeRiskOrLoginError('blocked', blockedTab.url || '', blockedTab.id);
  }
}

function waitTabComplete(tabId, timeoutMs = 20_000, signal, expectedUrlSubstring = '') {
  if (signal?.aborted) return Promise.reject(makeAbortError(signal.reason));
  return new Promise((resolve, reject) => {
    let settled = false;
    const urlMatches = (url) => !expectedUrlSubstring || String(url || '').includes(expectedUrlSubstring);
    const cleanup = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
      chrome.tabs.onRemoved?.removeListener(onRemoved);
      signal?.removeEventListener?.('abort', onAbort);
    };
    const onAbort = () => {
      cleanup();
      reject(makeAbortError(signal?.reason));
    };
    const onUpdated = (updatedTabId, changeInfo, tabInfo) => {
      if (updatedTabId === tabId && changeInfo?.status === 'complete') {
        if (!expectedUrlSubstring || urlMatches(changeInfo?.url || tabInfo?.url)) {
          cleanup();
          resolve(true);
          return;
        }
        chrome.tabs
          .get(tabId)
          .then((t) => {
            if (!settled && t && t.status === 'complete' && urlMatches(t.url)) {
              cleanup();
              resolve(true);
            }
          })
          .catch(() => {});
      }
    };
    const onRemoved = (removedTabId) => {
      if (removedTabId === tabId) {
        cleanup();
        reject(new Error(`1688 标签页已关闭（tabId=${tabId}）`));
      }
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error(`等待 1688 页面加载超时（${timeoutMs}ms）`));
    }, timeoutMs);
    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved?.addListener(onRemoved);
    signal?.addEventListener?.('abort', onAbort, { once: true });
    chrome.tabs
      .get(tabId)
      .then((t) => {
        if (t && t.status === 'complete' && urlMatches(t.url)) {
          cleanup();
          resolve(true);
        }
      })
      .catch(() => {});
  });
}

async function pickOrCreateTab({ preferredUrlPrefix = '', createUrl = 'https://www.1688.com/', active = false, signal } = {}) {
  throwIfAborted(signal);
  const tabs = await list1688Tabs();
  throwIfAborted(signal);
  const okTabs = tabs.filter((t) => t.id && classifyUrlState(t.url) === 'ok');

  let chosen = null;
  if (lockedTabId !== null) {
    chosen = okTabs.find((t) => t.id === lockedTabId) || null;
    if (!chosen) lockedTabId = null;
  }
  if (!chosen && preferredUrlPrefix) {
    const matched = okTabs.filter((t) => String(t.url || '').startsWith(preferredUrlPrefix));
    chosen = matched.find((t) => t.active) || matched[0] || null;
  }
  if (!chosen) {
    chosen = okTabs.find((t) => t.active) || okTabs[0] || null;
  }
  if (!chosen) {
    if (!isAllowedPageUrl(createUrl)) {
      throw new Error(`域名白名单拒绝打开：${createUrl}`);
    }
    chosen = await chrome.tabs.create({ url: createUrl, active });
    await waitTabComplete(chosen.id, 20_000, signal);
  }
  if (classifyUrlState(chosen.url || createUrl) === 'ok') {
    lockedTabId = chosen.id;
  }
  return chosen;
}

async function navigateTab(tabId, targetUrl, { active = false, timeoutMs = 20_000, signal } = {}) {
  throwIfAborted(signal);
  if (!isAllowedPageUrl(targetUrl)) {
    throw new Error(`域名白名单拒绝跳转到：${targetUrl}`);
  }
  await new Promise((resolve, reject) => {
    let settled = false;
    let updateStarted = false;
    const cleanup = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
      chrome.tabs.onRemoved?.removeListener(onRemoved);
      signal?.removeEventListener?.('abort', onAbort);
    };
    const onAbort = () => {
      cleanup();
      reject(makeAbortError(signal?.reason));
    };
    const onUpdated = (updatedTabId, changeInfo) => {
      if (!updateStarted) return;
      if (updatedTabId === tabId && changeInfo?.status === 'complete') {
        cleanup();
        resolve(true);
      }
    };
    const onRemoved = (removedTabId) => {
      if (removedTabId === tabId) {
        cleanup();
        reject(new Error(`1688 标签页已关闭（tabId=${tabId}）`));
      }
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error(`等待 1688 页面加载超时（${timeoutMs}ms）`));
    }, timeoutMs);

    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved?.addListener(onRemoved);
    signal?.addEventListener?.('abort', onAbort, { once: true });
    try {
      updateStarted = true;
      Promise.resolve(
        chrome.tabs.update(tabId, { url: targetUrl, ...(active ? { active: true } : {}) }),
      ).catch((err) => {
        cleanup();
        reject(err);
      });
    } catch (err) {
      cleanup();
      reject(err);
    }
  });
  throwIfAborted(signal);
  return await chrome.tabs.get(tabId);
}

async function navigateTabInPage(tabId, targetUrl, { timeoutMs = 20_000, signal } = {}) {
  throwIfAborted(signal);
  if (!isAllowedPageUrl(targetUrl)) {
    throw new Error(`域名白名单拒绝跳转到：${targetUrl}`);
  }
  await new Promise((resolve, reject) => {
    let settled = false;
    let updateStarted = false;
    const cleanup = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
      chrome.tabs.onRemoved?.removeListener(onRemoved);
      signal?.removeEventListener?.('abort', onAbort);
    };
    const onAbort = () => {
      cleanup();
      reject(makeAbortError(signal?.reason));
    };
    const onUpdated = (updatedTabId, changeInfo) => {
      if (!updateStarted) return;
      if (updatedTabId === tabId && changeInfo?.status === 'complete') {
        cleanup();
        resolve(true);
      }
    };
    const onRemoved = (removedTabId) => {
      if (removedTabId === tabId) {
        cleanup();
        reject(new Error(`1688 标签页已关闭（tabId=${tabId}）`));
      }
    };
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error(`等待 1688 页面加载超时（${timeoutMs}ms）`));
    }, timeoutMs);

    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved?.addListener(onRemoved);
    signal?.addEventListener?.('abort', onAbort, { once: true });
    updateStarted = true;
    sendToTab(tabId, 'NAVIGATE_IN_PAGE', { url: targetUrl }, Math.min(8_000, timeoutMs), signal).catch((err) => {
      if (settled) return;
      if (isAbortError(err)) {
        cleanup();
        reject(err);
        return;
      }
      // 如果因立即导航导致消息通道提前关闭，继续由 onUpdated 等待加载完成
      if (/message port closed|Receiving end does not exist/i.test(String(err?.message || err))) {
        return;
      }
      cleanup();
      reject(err);
    });
  });
  throwIfAborted(signal);
  return await chrome.tabs.get(tabId);
}

async function reinjectContentScripts(tabId) {
  await chrome.scripting.executeScript({
    target: { tabId },
    files: ['inject-main.js'],
    world: 'MAIN',
  });
  await chrome.scripting.executeScript({
    target: { tabId },
    files: ['content-isolated.js'],
    world: 'ISOLATED',
  });
  await sleep(150);
}

async function sendToTab(tabId, action, params = {}, timeoutMs = 30_000, signal) {
  throwIfAborted(signal);
  const attempt = () =>
    new Promise((resolve, reject) => {
      if (signal?.aborted) {
        reject(makeAbortError(signal.reason));
        return;
      }
      let settled = false;
      const onAbort = () => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        reject(makeAbortError(signal?.reason));
      };
      const timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        signal?.removeEventListener?.('abort', onAbort);
        reject(new Error(`页面指令超时（${timeoutMs}ms）：${action}`));
      }, timeoutMs);
      signal?.addEventListener?.('abort', onAbort, { once: true });
      chrome.tabs.sendMessage(
        tabId,
        { type: 'PROBE_EXEC', action, params, channelToken },
        (response) => {
          if (settled) return;
          settled = true;
          clearTimeout(timer);
          signal?.removeEventListener?.('abort', onAbort);
          const lastErr = chrome.runtime.lastError;
          if (lastErr) {
            reject(new Error(lastErr.message || 'tabs.sendMessage 失败'));
            return;
          }
          resolve(response);
        },
      );
    });

  let response;
  try {
    response = await attempt();
  } catch (e) {
    if (isAbortError(e)) throw e;
    const msg = String((e && e.message) || e);
    if (/Receiving end does not exist|Could not establish connection/i.test(msg)) {
      throwIfAborted(signal);
      await reinjectContentScripts(tabId);
      throwIfAborted(signal);
      response = await attempt();
    } else {
      throw e;
    }
  }

  if (!response) throw new Error(`页面脚本未返回结果（${action}）`);
  if (!response.ok) {
    const errInfo = response.error;
    const err = new Error(typeof errInfo === 'string' ? errInfo : errInfo?.message || `页面指令失败：${action}`);
    if (errInfo && typeof errInfo === 'object') {
      err.code = errInfo.code || null;
      err.retryable = Boolean(errInfo.retryable);
      err.details = errInfo.details || null;
    }
    throw err;
  }
  return response.payload;
}

function arrayBufferToBase64(buffer) {
  const bytes = new Uint8Array(buffer);
  const chunkSize = 0x8000;
  const parts = [];
  for (let i = 0; i < bytes.length; i += chunkSize) {
    parts.push(String.fromCharCode(...bytes.subarray(i, i + chunkSize)));
  }
  return btoa(parts.join(''));
}

async function fetchBinary(url, referer) {
  const fullUrl = url.startsWith('//') ? `https:${url}` : url;
  if (!isAllowedAssetUrl(fullUrl)) {
    throw new Error(`FETCH_BINARY 域名白名单拒绝：${fullUrl}`);
  }
  const resp = await fetch(fullUrl, {
    credentials: 'include',
    headers: referer ? { referer } : undefined,
  });
  const buf = await resp.arrayBuffer();
  return {
    ok: resp.ok,
    status: resp.status,
    contentType: resp.headers.get('content-type') || '',
    base64: arrayBufferToBase64(buf),
  };
}

async function enforceLocalCooldown(signal) {
  throwIfAborted(signal);
  const cooldownMs = Number(serverConfig?.cooldownMs) >= 0 ? Number(serverConfig.cooldownMs) : 5000;
  if (cooldownMs > 0 && lastPageActionAt > 0) {
    const waitMs = cooldownMs - (Date.now() - lastPageActionAt);
    if (waitMs > 0) await sleep(waitMs, signal);
  }
}

async function assertTabOk(tabId) {
  const tab = await chrome.tabs.get(tabId);
  const urlState = classifyUrlState(tab?.url || '');
  if (urlState === 'blocked' || urlState === 'login') {
    throw makeRiskOrLoginError(urlState, tab?.url || '', tabId);
  }
  return tab;
}

async function handleCheckLogin(params = {}) {
  const probeOnline = params.probeOnline !== false;
  const probeUrl = params.probeUrl || 'https://www.1688.com/';
  const cookieInfo = await checkCookies1688();

  if (!probeOnline) {
    const hasCookies = hasCoreSessionCookies(cookieInfo.cookiePresent);
    return {
      ok: true,
      loggedIn: hasCookies,
      state: hasCookies ? 'ok' : 'not_logged_in',
      probeOnline: false,
      probeUrl,
      finalUrl: null,
      status: null,
      cookieCount: cookieInfo.cookieCount,
      cookiePresent: cookieInfo.cookiePresent,
    };
  }

  let tab = await pickOrCreateTab({ createUrl: probeUrl, active: false });
  tab = await navigateTab(tab.id, probeUrl, { active: false, timeoutMs: 20_000 });
  const postCookies = await checkCookies1688();
  const urlState = classifyUrlState(tab.url);

  let domState = urlState;
  try {
    const pageInfo = await sendToTab(tab.id, 'CHECK_PAGE_STATE', {}, 8_000);
    if (pageInfo?.state && pageInfo.state !== 'ok') domState = pageInfo.state;
  } catch {
    /* ignore */
  }

  const hasCore = hasCoreSessionCookies(postCookies.cookiePresent);
  const loggedIn = domState === 'ok' && hasCore;
  return {
    ok: true,
    loggedIn,
    state: domState === 'ok' && !hasCore ? 'not_logged_in' : domState,
    probeOnline: true,
    probeUrl,
    finalUrl: String(tab.url || '').slice(0, 200),
    status: 200,
    cookieCount: postCookies.cookieCount,
    cookiePresent: postCookies.cookiePresent,
  };
}

async function handleEnsureLogin(params = {}) {
  const checkUrl = params.checkUrl || 'https://www.1688.com/';
  const signinUrl = params.signinUrl || 'https://login.1688.com/member/signin.htm';
  const check = await handleCheckLogin({ probeOnline: true, probeUrl: checkUrl });
  if (check.loggedIn) {
    return {
      ok: true,
      loggedIn: true,
      state: 'ok',
      url: check.finalUrl,
      hint: '已复用 ego 浏览器登录态',
    };
  }
  if (check.state === 'blocked') {
    return {
      ok: false,
      loggedIn: false,
      state: 'blocked',
      url: check.finalUrl,
      hint: 'ego 浏览器当前处于 1688 滑块验证页，请手动过滑块后重试',
    };
  }
  const tab = await pickOrCreateTab({ createUrl: signinUrl, active: true });
  await navigateTab(tab.id, signinUrl, { active: true, timeoutMs: 20_000 });
  return {
    ok: false,
    loggedIn: false,
    state: 'login',
    url: signinUrl,
    hint: '已在 ego 浏览器打开 1688 登录页，请手动扫码登录后重试',
  };
}

async function handleSearchProducts(params = {}, signal) {
  await assertNoBlocked1688Tab(signal);
  const {
    query,
    sort = 'relevance',
    searchUrl,
    warmupUrl = 'https://www.1688.com/',
    sortType = '',
  } = params;

  let tab = await pickOrCreateTab({ createUrl: warmupUrl, active: false, signal });
  if (!isHomepageUrl(tab.url) || classifyUrlState(tab.url) !== 'ok') {
    tab = await navigateTab(tab.id, warmupUrl, { active: false, timeoutMs: 20_000, signal });
    await sleep(1500, signal);
  } else {
    if (tab.status !== 'complete') {
      await waitTabComplete(tab.id, 15_000, signal);
    }
    await sleep(400, signal);
  }
  await assertTabOk(tab.id);

  await sendToTab(tab.id, 'DISMISS_POPUPS', {}, 8_000, signal).catch((e) => {
    if (isAbortError(e)) throw e;
  });

  const beforeSubmitUrl = tab.url;
  let submitRes;
  try {
    submitRes = await sendToTab(tab.id, 'SUBMIT_HOMEPAGE_SEARCH', { query }, 12_000, signal);
  } catch (e) {
    if (isAbortError(e)) throw e;
    const cur = await chrome.tabs.get(tab.id).catch(() => null);
    if (cur && (cur.url !== beforeSubmitUrl || cur.status === 'loading')) {
      submitRes = { submitted: true, beforeUrl: beforeSubmitUrl };
    } else {
      submitRes = { submitted: false, beforeUrl: beforeSubmitUrl };
    }
  }

  let navigatedViaHomepage = false;
  if (submitRes?.submitted) {
    const deadline = Date.now() + 3000;
    while (Date.now() < deadline) {
      throwIfAborted(signal);
      const cur = await chrome.tabs.get(tab.id);
      const st = classifyUrlState(cur.url);
      if (st === 'blocked' || st === 'login') {
        throw makeRiskOrLoginError(st, cur.url || '', tab.id);
      }
      if (cur.url && cur.url !== submitRes.beforeUrl && /s\.1688\.com|offer_search|keywords=/.test(cur.url)) {
        navigatedViaHomepage = true;
        await waitTabComplete(tab.id, 20_000, signal);
        break;
      }
      await sleep(200, signal);
    }
  }

  if (navigatedViaHomepage) {
    await assertTabOk(tab.id);
    if (sortType) {
      await sleep(1200, signal);
      await assertTabOk(tab.id);
      const sortRes = await sendToTab(tab.id, 'CLICK_SORT', { sort }, 8_000, signal).catch((e) => {
        if (isAbortError(e)) throw e;
        return { clicked: false };
      });
      if (!sortRes?.clicked) {
        await sleep(1800, signal);
        await assertTabOk(tab.id);
        tab = await navigateTabInPage(tab.id, searchUrl, { timeoutMs: 20_000, signal });
      }
    }
  } else {
    await sleep(1800, signal);
    await assertTabOk(tab.id);
    tab = await navigateTabInPage(tab.id, searchUrl, { timeoutMs: 20_000, signal });
  }

  await assertTabOk(tab.id);
  const waitOpts = sortType
    ? { kind: 'search', requireAppId: '32517', requireMethod: 'getOfferList', requireSortType: sortType, timeoutMs: 25_000 }
    : { kind: 'search', requireAppId: '32517', requireMethod: 'getOfferList', timeoutMs: 25_000 };

  let cap = await sendToTab(tab.id, 'WAIT_CAPTURE', waitOpts, 30_000, signal);
  if (!cap?.mtopTexts?.length) {
    await sleep(2500, signal);
    await assertTabOk(tab.id);
    cap = await sendToTab(tab.id, 'WAIT_CAPTURE', { ...waitOpts, timeoutMs: 5000 }, 10_000, signal);
  }

  const finalTab = await chrome.tabs.get(tab.id).catch(() => tab);
  return {
    url: finalTab?.url || cap?.url || searchUrl,
    mtopTexts: cap?.mtopTexts || [],
  };
}

async function handleSearchByImage(params = {}, signal) {
  await assertNoBlocked1688Tab(signal);
  const { imageName, mimeType, imageBase64 } = params;
  const warmupUrl = 'https://www.1688.com/';
  const uploadUrl = 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch';

  const preTabs = await list1688Tabs();
  let tab = await pickOrCreateTab({ createUrl: warmupUrl, active: false, signal });
  const wasExistingHealthy =
    preTabs.some((t) => t.id === tab.id) && isAllowedPageUrl(tab.url) && classifyUrlState(tab.url) === 'ok';

  if (!wasExistingHealthy) {
    if (!isHomepageUrl(tab.url) || classifyUrlState(tab.url) !== 'ok') {
      tab = await navigateTab(tab.id, warmupUrl, { active: false, timeoutMs: 20_000, signal });
    }
    await sleep(1500, signal);
    await assertTabOk(tab.id);
  } else {
    if (tab.status !== 'complete') {
      await waitTabComplete(tab.id, 15_000, signal);
    }
    await assertTabOk(tab.id);
  }

  tab = await navigateTabInPage(tab.id, uploadUrl, { timeoutMs: 20_000, signal });
  tab = await assertTabOk(tab.id);
  if (/imageId=\d+/.test(String(tab.url || ''))) {
    const clearDeadline = Date.now() + 5_000;
    while (Date.now() < clearDeadline && /imageId=\d+/.test(String(tab.url || ''))) {
      await sleep(150, signal);
      tab = await assertTabOk(tab.id);
    }
  }

  const uploadRes = await sendToTab(
    tab.id,
    'UPLOAD_IMAGE_SEARCH',
    { imageName, mimeType, imageBase64 },
    20_000,
    signal,
  );
  if (!uploadRes?.uploaded) {
    throw makeUpstreamError(
      '1688 以图搜款未找到图片上传控件（#img-search-upload），无法完成图片上传',
      true,
      { url: uploadRes?.url || tab.url || uploadUrl },
    );
  }

  let imageId = null;
  const urlDeadline = Date.now() + 20_000;
  let clickedSubmit = false;
  while (Date.now() < urlDeadline) {
    throwIfAborted(signal);
    const cur = await assertTabOk(tab.id);
    const m = String(cur.url || '').match(/imageId=(\d+)/);
    if (m) {
      imageId = m[1];
      break;
    }
    if (!clickedSubmit) {
      const sub = await sendToTab(tab.id, 'CLICK_IMAGE_SEARCH_SUBMIT', {}, 5_000, signal).catch((e) => {
        if (isAbortError(e)) throw e;
        return { clicked: false };
      });
      if (sub?.clicked) clickedSubmit = true;
    }
    await sleep(350, signal);
  }

  if (!imageId) {
    const curTab = await chrome.tabs.get(tab.id).catch(() => tab);
    throw makeUpstreamError(
      '1688 以图搜款上传后未生成 imageId，搜索提交未触发跳转',
      true,
      { url: curTab?.url || uploadUrl, clickedSubmit },
    );
  }

  await sleep(300, signal);
  await waitTabComplete(tab.id, 15_000, signal, `imageId=${imageId}`).catch((e) => {
    if (isAbortError(e)) throw e;
  });
  const afterNavTab = await assertTabOk(tab.id);
  if (!String(afterNavTab.url || '').includes(`imageId=${imageId}`)) {
    throw makeUpstreamError(
      `1688 以图搜款结果页未保留 imageId=${imageId}`,
      true,
      { url: afterNavTab.url || '' },
    );
  }

  let cap = await sendToTab(tab.id, 'WAIT_CAPTURE', { kind: 'image_search', timeoutMs: 25_000 }, 30_000, signal);
  if (!cap?.mtopTexts?.length) {
    await sleep(1500, signal);
    await assertTabOk(tab.id);
    const fallbackUrl = `https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch&imageId=${imageId}`;
    tab = await navigateTabInPage(tab.id, fallbackUrl, { timeoutMs: 20_000, signal });
    await assertTabOk(tab.id);
    cap = await sendToTab(tab.id, 'WAIT_CAPTURE', { kind: 'image_search', timeoutMs: 25_000 }, 30_000, signal);
  }

  const finalTab = await chrome.tabs.get(tab.id).catch(() => tab);
  return {
    imageId,
    resultUrl: finalTab?.url || cap?.url || uploadUrl,
    mtopTexts: cap?.mtopTexts || [],
  };
}

function resolveDetailUrlFromDom(dom = {}) {
  const candidates = [
    dom?.contextData?.description?.fields?.detailUrl,
    dom?.initData?.detailUrl,
    dom?.initData?.globalData?.detailUrl,
    dom?.storeData?.detailUrl,
    dom?.iDetailData?.detailUrl,
  ];
  for (const c of candidates) {
    if (typeof c === 'string' && c.trim()) {
      const s = c.trim();
      return s.startsWith('//') ? `https:${s}` : s;
    }
  }
  return null;
}

async function extractDropshipInSkuPanelFrame(opts = {}) {
  const host = String(location.hostname || '').toLowerCase();
  const href = String(location.href || '');
  if (!(host === '1688.com' || host.endsWith('.1688.com'))) return null;
  if (!/(?:sku-panel|od-panel|dxOrder|consign)/i.test(href)) return null;

  const sleepMs = (ms) => new Promise((r) => setTimeout(r, ms));
  const isVisibleEl = (el) => {
    if (!el || !el.isConnected) return false;
    const st = window.getComputedStyle(el);
    if (!st || st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0') return false;
    const rect = el.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0;
  };
  const isDisabledEl = (el) => {
    if (!el) return true;
    if (
      el.disabled ||
      el.getAttribute?.('disabled') !== null ||
      String(el.getAttribute?.('aria-disabled') || '').trim().toLowerCase() === 'true'
    ) {
      return true;
    }
    if (el.closest?.('fieldset[disabled], [disabled], [aria-disabled="true"]')) return true;
    return false;
  };

  if (/\/punish|x5secdata=/i.test(href) || /验证码|滑块|安全验证/.test(String(document.title || ''))) {
    return { blocked: true, url: href };
  }
  const riskEls = document.querySelectorAll('#baxia-dialog-content, .baxia-dialog, iframe[src*="punish"], #nc_1_n1z, .nc-container');
  for (const el of riskEls) {
    if (isVisibleEl(el)) return { blocked: true, url: href };
  }

  const getRoots = () => {
    const roots = [];
    const seen = new Set();
    const visit = (root, depth = 0) => {
      if (!root || depth > 5 || seen.has(root)) return;
      seen.add(root);
      roots.push(root);
      const all = typeof root.querySelectorAll === 'function' ? root.querySelectorAll('*') : [];
      for (const el of all) {
        if (el.shadowRoot) visit(el.shadowRoot, depth + 1);
      }
    };
    visit(document);
    return roots;
  };

  const queryAll = (sel) => {
    const out = [];
    const seen = new Set();
    for (const r of getRoots()) {
      let list = [];
      try {
        list = r.querySelectorAll(sel);
      } catch {
        list = [];
      }
      for (const el of list) {
        if (!seen.has(el)) {
          seen.add(el);
          out.push(el);
        }
      }
    }
    return out;
  };

  const parseSummary = (rawText) => {
    const text = String(rawText || '').replace(/\s+/g, ' ').trim();
    if (!text) return null;
    const unitMatch =
      text.match(/已选\s*\d+\s*款\s*\d+\s*(?:个|件|双|套|条|包|盒|只)?[\s\S]{0,60}?[¥￥]\s*(\d+(?:\.\d+)?)/) ||
      text.match(/(?:已选|合计|商品金额|总价)[\s\S]{0,40}?[¥￥]\s*(\d+(?:\.\d+)?)/);
    if (!unitMatch) return null;
    const unitPriceYuan = Number(unitMatch[1]);
    if (!Number.isFinite(unitPriceYuan) || unitPriceYuan <= 0) return null;
    const unitPriceCents = Math.round(unitPriceYuan * 100);

    let shippingFeeCents = null;
    let shippingFeeYuan = null;
    let freeShipping = null;
    const freightClause = text.match(/(?:另需)?运费[\s\S]{0,40}/)?.[0] || '';
    const paidMatch =
      text.match(/(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:约|预估)?\s*[¥￥]\s*(\d+(?:\.\d+)?)/) ||
      text.match(/(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:约|预估)?\s*(\d+(?:\.\d+)?)\s*元/);
    if (paidMatch) {
      shippingFeeYuan = Number(paidMatch[1]);
      if (Number.isFinite(shippingFeeYuan) && shippingFeeYuan >= 0) {
        shippingFeeCents = Math.round(shippingFeeYuan * 100);
        freeShipping = shippingFeeCents === 0;
      }
    } else if (
      /(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:包邮|免运费|免邮|0(?:\.0+)?\s*元|[¥￥]\s*0(?:\.0+)?\b)/.test(text) ||
      /(?<!不)包邮|免运费|免邮/.test(freightClause || text)
    ) {
      shippingFeeYuan = 0;
      shippingFeeCents = 0;
      freeShipping = true;
    }

    const effectiveShipCents = shippingFeeCents != null ? shippingFeeCents : 0;
    const totalPurchaseCents = unitPriceCents + effectiveShipCents;
    return {
      unitPriceYuan,
      unitPriceCents,
      shippingFeeYuan,
      shippingFeeCents,
      totalPurchaseYuan: Math.round(totalPurchaseCents) / 100,
      totalPurchaseCents,
      freeShipping,
      summaryText: text.slice(0, 240),
    };
  };

  const FORBIDDEN_TEXT_RE = /下单|提交|购买|铺货|采购车|确认|支付|付款/;
  const clickSafe = (el) => {
    if (!el) return;
    const t = String(el.innerText || el.textContent || '').trim();
    if (FORBIDDEN_TEXT_RE.test(t)) return;
    try {
      el.scrollIntoView?.({ block: 'center', inline: 'nearest' });
    } catch {
      /* ignore */
    }
    try {
      el.dispatchEvent(new Event('pointerdown', { bubbles: true, cancelable: true }));
      el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
      el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true }));
    } catch {
      /* ignore */
    }
    el.click();
  };

  const findPlusBtn = () => {
    const matches = [];
    for (const el of queryAll('button, span, div, a, i')) {
      if (!isVisibleEl(el) || isDisabledEl(el)) continue;
      const text = (el.innerText || el.textContent || '').replace(/\s+/g, '').trim();
      if (FORBIDDEN_TEXT_RE.test(text)) continue;
      const cls = String(el.className || '');
      const aria = String(el.getAttribute?.('aria-label') || '');
      const title = String(el.getAttribute?.('title') || '');
      const isPlusText = text === '+' || text === '＋';
      const isPlusClass =
        /(?:plus|increase|stepper-add|count-add|number-handler-up|handler-up|add-btn|btn-add|icon-add|icon-plus)/i.test(cls) ||
        /加|增加|add|plus/i.test(aria) ||
        /加|增加/.test(title);
      if (!isPlusText && !isPlusClass) continue;
      if (/加入|加购|加铺|收藏/.test(text)) continue;
      const row =
        el.closest?.('tr, li, [class*="sku"], [class*="Sku"], [class*="row"], [class*="Row"], [class*="item"], [class*="Item"]') ||
        el.parentElement?.parentElement;
      const rowText = String(row?.innerText || row?.textContent || '');
      if (/库存\s*0(?:[^\d]|$)|缺货|已售罄/.test(rowText)) continue;
      matches.push({ el, rank: isPlusText ? 0 : 1 });
    }
    if (matches.length) {
      matches.sort((a, b) => a.rank - b.rank);
      return matches[0].el;
    }

    for (const inp of queryAll('input')) {
      if (!isVisibleEl(inp) || inp.disabled) continue;
      const row =
        inp.closest?.('tr, li, [class*="sku"], [class*="Sku"], [class*="row"], [class*="Row"], [class*="item"], [class*="Item"]') ||
        inp.parentElement?.parentElement;
      const rowText = String(row?.innerText || row?.textContent || '');
      if (/库存\s*0(?:[^\d]|$)|缺货|已售罄/.test(rowText)) continue;
      const sibling = inp.nextElementSibling || inp.parentElement?.nextElementSibling;
      if (sibling && isVisibleEl(sibling) && !isDisabledEl(sibling)) {
        return sibling;
      }
    }
    return null;
  };

  const timeoutMs = Number(opts?.timeoutMs) || 6500;
  const hydrateDeadline = Date.now() + Math.min(4500, timeoutMs);
  let plusBtn = null;
  while (Date.now() < hydrateDeadline) {
    const bodyText = String(document.body?.innerText || document.body?.textContent || '');
    plusBtn = findPlusBtn();
    if (plusBtn || /库存|尺码|颜色|已选/.test(bodyText) || queryAll('input').length > 0) {
      if (plusBtn) break;
    }
    await sleepMs(160);
  }

  if (!plusBtn) {
    const direct = parseSummary(document.body?.innerText || document.body?.textContent || '');
    if (direct && direct.unitPriceCents > 0) {
      return { source: 'dropship_iframe', ...direct };
    }
    return null;
  }

  clickSafe(plusBtn);

  const summaryDeadline = Date.now() + Math.min(3200, timeoutMs);
  let parsed = null;
  while (Date.now() < summaryDeadline) {
    const footerEls = queryAll(
      '[class*="footer"], [class*="Footer"], [class*="bottom"], [class*="Bottom"], [class*="summary"], [class*="Summary"], [class*="total"], [class*="Total"], [class*="bar"]',
    );
    const footerTexts = footerEls
      .filter((el) => isVisibleEl(el))
      .map((el) => (el.innerText || el.textContent || '').trim())
      .filter((t) => /已选|另需运费|运费|[¥￥]\s*\d/.test(t));
    const rawText = footerTexts.join(' ') || String(document.body?.innerText || document.body?.textContent || '');
    const candidate = parseSummary(rawText);
    if (candidate) {
      parsed = candidate;
      if (candidate.shippingFeeCents != null) break;
    }
    await sleepMs(160);
  }

  return parsed ? { source: 'dropship_iframe', ...parsed } : null;
}

async function extractDropshipPricingForTab(tabId, signal) {
  const openRes = await sendToTab(tabId, 'OPEN_DROPSHIP_MODAL', { timeoutMs: 3500 }, 8000, signal).catch(() => null);
  if (!openRes?.opened) return null;
  if (openRes.mode === 'inline') {
    return openRes.pricing || null;
  }
  if (openRes.mode !== 'iframe') return null;

  try {
    if (typeof chrome?.scripting?.executeScript !== 'function') return null;
    for (let attempt = 0; attempt < 6; attempt += 1) {
      throwIfAborted(signal);
      if (attempt > 0) await sleep(450, signal);
      let results = [];
      try {
        results = await chrome.scripting.executeScript({
          target: { tabId, allFrames: true },
          world: 'ISOLATED',
          func: extractDropshipInSkuPanelFrame,
          args: [{ timeoutMs: 6500 }],
        });
      } catch (err) {
        if (isAbortError(err)) throw err;
        results = [];
      }
      for (const item of results || []) {
        const res = item?.result;
        if (!res) continue;
        if (res.blocked) {
          throw makeRiskOrLoginError('blocked', res.url || '', tabId);
        }
        if (res.unitPriceCents > 0) {
          return res;
        }
      }
    }
    return null;
  } finally {
    await sendToTab(tabId, 'CLOSE_DROPSHIP_MODAL', {}, 3000, signal).catch(() => {});
  }
}

async function handleGetOffer(params = {}, signal) {
  await assertNoBlocked1688Tab(signal);
  const { offerId, url } = params;
  const targetUrl = url || `https://detail.1688.com/offer/${offerId}.html`;

  let tab = await pickOrCreateTab({ createUrl: targetUrl, active: false, signal });
  try {
    tab = await navigateTab(tab.id, targetUrl, { active: false, timeoutMs: 12_000, signal });
  } catch (err) {
    if (isAbortError(err)) throw err;
    const cur = await chrome.tabs.get(tab.id).catch(() => null);
    if (!cur?.url || !String(cur.url).includes(String(offerId))) throw err;
    tab = cur;
  }
  await assertTabOk(tab.id);

  const captured = await sendToTab(
    tab.id,
    'WAIT_OFFER_CAPTURE',
    { waitTimeoutMs: 8_000, settleMs: 300, scrollDelayMs: 500, includeDropship: false },
    25_000,
    signal,
  );

  const dom = captured?.dom && typeof captured.dom === 'object' ? { ...captured.dom } : {};
  if (!dom.dropshipPricing) {
    const dropshipPricing = await extractDropshipPricingForTab(tab.id, signal);
    if (dropshipPricing) {
      dom.dropshipPricing = dropshipPricing;
    }
  }

  const descPayloads = [...(captured?.descPayloads || [])];
  const descBuffers = [];
  const binaryUrls = [...(captured?.descNeedsBinaryUrls || [])];
  if (!descPayloads.length && !binaryUrls.length) {
    const fallbackDescUrl = resolveDetailUrlFromDom(dom);
    if (fallbackDescUrl) binaryUrls.push(fallbackDescUrl);
  }

  for (const rawDescUrl of binaryUrls) {
    try {
      const bin = await fetchBinary(rawDescUrl, targetUrl);
      if (bin?.ok && bin.base64) {
        descBuffers.push({ base64: bin.base64, contentType: bin.contentType });
      }
    } catch {
      /* ignore optional desc fallback fetch errors */
    }
  }

  return {
    url: captured?.url || targetUrl,
    mtopRaws: captured?.mtopRaws || [],
    descPayloads,
    descBuffers,
    dom,
  };
}

function sendWs(obj, targetSocket = ws) {
  if (!targetSocket || ws !== targetSocket || targetSocket.readyState !== WebSocket.OPEN) return false;
  try {
    targetSocket.send(JSON.stringify(obj));
    return true;
  } catch (e) {
    log('WS send error:', e?.message || e);
    return false;
  }
}

function replyResult(cmd, payload, targetSocket = ws, cmdGeneration = generation) {
  if (!targetSocket || ws !== targetSocket || !helloed) return false;
  if (cmdGeneration !== generation) return false;
  return sendWs(
    {
      type: 'RESULT',
      commandId: cmd.commandId,
      generation: cmdGeneration,
      payload,
    },
    targetSocket,
  );
}

function replyError(cmd, err, targetSocket = ws, cmdGeneration = generation) {
  if (!targetSocket || ws !== targetSocket || !helloed) return false;
  if (cmdGeneration !== generation) return false;
  const code = Number(err?.code) || null;
  const message = String((err && err.message) || err || '扩展执行失败');
  return sendWs(
    {
      type: 'ERROR',
      commandId: cmd.commandId,
      generation: cmdGeneration,
      error: {
        code,
        message,
        retryable: Boolean(err?.retryable),
        details: err?.details || null,
      },
    },
    targetSocket,
  );
}

function abortAllActiveCommands(reason = 'ws_reset') {
  for (const [commandId, entry] of activeCommands.entries()) {
    try {
      entry.controller.abort(makeAbortError(reason));
    } catch {
      /* ignore */
    }
    activeCommands.delete(commandId);
  }
}

async function handleCommand(cmd, signal, targetSocket = ws, cmdGeneration = generation) {
  const action = String(cmd.action || '');
  const params = cmd.params || {};

  if (action === 'reload_extension' || action === 'RELOAD_EXTENSION') {
    replyResult(cmd, { reloading: true }, targetSocket, cmdGeneration);
    setTimeout(() => {
      try {
        chrome.runtime.reload();
      } catch {
        /* ignore */
      }
    }, 150);
    return;
  }

  if (action === 'FETCH_BINARY') {
    throwIfAborted(signal);
    const res = await fetchBinary(params.url, params.referer);
    if (!signal?.aborted && ws === targetSocket && cmdGeneration === generation) {
      replyResult(cmd, res, targetSocket, cmdGeneration);
    }
    return;
  }

  const skipCooldown = action === 'check_login' && params?.probeOnline === false;
  if (!skipCooldown) {
    await enforceLocalCooldown(signal);
  }
  try {
    throwIfAborted(signal);
    let payload;
    switch (action) {
      case 'check_login':
        payload = await handleCheckLogin(params);
        break;
      case 'ensure_login':
        payload = await handleEnsureLogin(params);
        break;
      case 'search_products':
        payload = await handleSearchProducts(params, signal);
        break;
      case 'search_by_image':
        payload = await handleSearchByImage(params, signal);
        break;
      case 'get_offer':
        payload = await handleGetOffer(params, signal);
        break;
      default:
        throw new Error(`未知 1688 探针指令：${action}`);
    }
    if (!signal?.aborted && ws === targetSocket && cmdGeneration === generation) {
      replyResult(cmd, payload, targetSocket, cmdGeneration);
    }
  } finally {
    if (!skipCooldown && !signal?.aborted && ws === targetSocket && cmdGeneration === generation) {
      lastPageActionAt = Date.now();
    }
  }
}

function scheduleReconnect() {
  if (reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, reconnectDelay);
  reconnectDelay = Math.min(RECONNECT_MAX_MS, reconnectDelay * 2);
}

async function connect() {
  if (connecting) return;
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  connecting = true;
  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }
  let socket;
  let wsUrl;
  try {
    wsUrl = await getWsUrl();
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
    abortAllActiveCommands('ws_replaced');
    try {
      socket = new WebSocket(wsUrl);
    } catch {
      scheduleReconnect();
      return;
    }

    ws = socket;
    helloed = false;
    channelToken = null;

    socket.onopen = () => {
      if (ws !== socket) return;
      reconnectDelay = RECONNECT_MIN_MS;
      log('已连接至本机 MCP WS 桥接：', wsUrl);
    };

    socket.onmessage = async (event) => {
      if (ws !== socket) return;
      let msg;
      try {
        msg = JSON.parse(String(event.data || ''));
      } catch {
        return;
      }
      if (!msg || typeof msg !== 'object') return;
      const type = String(msg.type || '');

      if (type === 'CHALLENGE') {
        abortAllActiveCommands('ws_challenge_reset');
        helloed = false;
        channelToken = msg.channelToken;
        generation = Number(msg.generation) || 0;
        const [clientId, tabs, cookieInfo] = await Promise.all([
          getClientId(),
          list1688Tabs(),
          checkCookies1688(),
        ]);
        if (ws !== socket) return;
        const activeTab = tabs.find((t) => t.active) || tabs[0] || null;
        sendWs(
          {
            type: 'HELLO',
            channelToken,
            generation,
            clientId,
            extensionVersion: chrome.runtime.getManifest().version,
            version: chrome.runtime.getManifest().version,
            tabs: summarizeTabs(tabs),
            url: activeTab ? activeTab.url : null,
            loggedIn: hasCoreSessionCookies(cookieInfo.cookiePresent),
          },
          socket,
        );
        return;
      }

      if (type === 'HELLO_ACK') {
        if (msg.generation !== undefined && Number(msg.generation) !== generation) return;
        helloed = true;
        if (msg.config && typeof msg.config === 'object') {
          serverConfig = { ...serverConfig, ...msg.config };
        }
        log('HELLO_ACK 握手完成 generation=' + generation);
        return;
      }

      if (type === 'PING') {
        sendWs({ type: 'PONG', generation, ts: msg.ts ?? Date.now() }, socket);
        return;
      }

      if (type === 'ABORT') {
        if (msg.generation !== undefined && Number(msg.generation) !== generation) return;
        const commandId = String(msg.commandId || '');
        const entry = activeCommands.get(commandId);
        if (entry) {
          activeCommands.delete(commandId);
          entry.controller.abort(makeAbortError(msg.reason || 'aborted'));
        }
        return;
      }

      if (type === 'CMD') {
        if (!helloed) return;
        if (msg.generation !== undefined && Number(msg.generation) !== generation) return;
        const activeSocket = socket;
        const cmdGeneration = generation;
        const commandId = String(msg.commandId || '');
        const controller = new AbortController();
        activeCommands.set(commandId, { controller, generation: cmdGeneration, socket: activeSocket, action: msg.action });
        try {
          await handleCommand(msg, controller.signal, activeSocket, cmdGeneration);
        } catch (e) {
          if (ws !== activeSocket || cmdGeneration !== generation) return;
          if (!controller.signal.aborted && !isAbortError(e)) {
            replyError(msg, e, activeSocket, cmdGeneration);
          }
        } finally {
          const cur = activeCommands.get(commandId);
          if (cur && cur.controller === controller) {
            activeCommands.delete(commandId);
          }
        }
      }
    };

    socket.onerror = () => {
      if (ws !== socket) return;
      try {
        socket.close();
      } catch {
        /* ignore */
      }
    };

    socket.onclose = () => {
      if (ws === socket) {
        ws = null;
        helloed = false;
        channelToken = null;
        abortAllActiveCommands('ws_closed');
        scheduleReconnect();
      }
    };
  } finally {
    connecting = false;
  }
}

function ensureKeepaliveAlarm() {
  try {
    chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  } catch {
    /* ignore */
  }
}

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm?.name !== KEEPALIVE_ALARM) return;
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    connect();
  } else if (helloed) {
    sendWs({ type: 'PING', generation, ts: Date.now() });
  }
});

chrome.runtime.onInstalled.addListener(() => {
  ensureKeepaliveAlarm();
  connect();
});

chrome.runtime.onStartup.addListener(() => {
  ensureKeepaliveAlarm();
  connect();
});

ensureKeepaliveAlarm();
connect();
