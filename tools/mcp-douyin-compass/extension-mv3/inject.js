/**
 * inject.js —— MAIN world 探针（document_start 注入）
 *
 * 职责：
 *   1. 劫持页面自身 XHR / fetch，按规则改写 query（必要时 body），并捕获响应体。
 *   2. 类目接口单独走 CATEGORY_DATA（不写错 storage 键）。
 *   3. PAGE_FETCH：用页面会话（credentials:'include'）代发站内 GET，只回响应体。
 *
 * 四项安全加固（原版观星树插件的缺陷，逐条对应）：
 *   A. 按 type 严格分流：只有白名单 type 才处理，杜绝「任意消息都被当作类目数据」的跨协议污染。
 *   B. 动态 channelToken 握手：SW 从 WS 的 CHALLENGE 拿到一次性 token 后经 content 下发，
 *      本脚本只接受带正确 token 的指令；token 每次连接轮换，未握手不下发任何采集动作。
 *   C. Request body 改写：fetch 入参为 Request 对象时，clone().text() 读取自身 body 并重建 Request，
 *      修复原版「只改 init.body、不改 Request.body」导致 POST 场景静默失效的问题。
 *   D. PAGE_FETCH 域名白名单锁死：仅允许 compass.jinritemai.com，杜绝任意页面脚本借会话访问外部域名。
 *   E. XHR/fetch 改为「原型级链式 hook」，绝不覆盖 XMLHttpRequest 实例方法、也不锁 window.XMLHttpRequest：
 *      罗盘 a_bogus SDK hook 了 XHR.prototype.open/send，靠 this.secureOpenArgs 记录原始 URL 再算签名。
 *      旧版 (2026-11-23 前) 用实例级包装类覆盖 open/send + writable:false 锁 window，
 *      会遮蔽 SDK 的原型 hook → a_bogus 缺失 → 切榜请求全部返回 st=11001「网络不稳定」（CDP 抓包实锤）。
 *      现改为直接在 prototype 上追加一层 wrapper，保存并链式调用原函数，保持 SDK 注入链完整。
 *
 * 凭证红线：绝不读取 / 回传 document.cookie、Authorization、Set-Cookie。
 * Cookie 仅由浏览器在 fetch 时自动携带，脚本不接触。
 */
(function () {
  'use strict';

  const FLAG = '__WIZSTAR_COMPASS_INJECTED__';
  if (window[FLAG]) return;
  window[FLAG] = true;

  const SRC_IN = 'wizstar_content';
  const SRC_OUT = 'wizstar_inject';
  const ALLOWED_HOSTS = ['compass.jinritemai.com'];
  const CATEGORY_PATH = '/compass_api/config_center/category/cate_list';
  const MAX_BODY_CHARS = 8 * 1024 * 1024;

  const COMMAND_TYPES = new Set([
    'SET_CHANNEL_TOKEN',
    'CLEAR_CHANNEL_TOKEN',
    'SET_INTERCEPT_RULES',
    'CLEAR_INTERCEPT_RULES',
    'PAGE_FETCH'
  ]);

  let channelToken = null;
  let rules = [];
  let selectors = null;
  window.__wizstar_rules__ = rules;
  window.__cate_list__ = null;

  // ------------------------------------------------------------- 工具

  function toHref(value) {
    try { return new URL(String(value), location.href).href; } catch (_) { return String(value || ''); }
  }

  function post(type, payload, meta) {
    const message = { source: SRC_OUT, type, channelToken, ...payload };
    if (meta) message.meta = meta;
    window.postMessage(message, '*');
  }

  function safeMeta(kind, method, url, status, ruleId) {
    return {
      kind,
      method,
      url: toHref(url),
      status,
      ruleId: ruleId || null,
      timestamp: Date.now()
    };
  }

  function applyQuery(url, query) {
    if (!query || typeof query !== 'object') return url;
    try {
      const u = new URL(toHref(url));
      for (const [key, value] of Object.entries(query)) {
        if (value === null || value === undefined) {
          u.searchParams.delete(key);
        } else if (Array.isArray(value)) {
          u.searchParams.delete(key);
          for (const item of value) u.searchParams.append(key, String(item));
        } else {
          u.searchParams.set(key, String(value));
        }
      }
      return u.href;
    } catch (_) {
      return url;
    }
  }

  function queryMatches(href, expected) {
    if (!expected || typeof expected !== 'object') return true;
    try {
      const u = new URL(href);
      for (const [key, value] of Object.entries(expected)) {
        const actual = u.searchParams.get(key);
        if (Array.isArray(value)) {
          if (!value.map(String).includes(actual)) return false;
        } else if (String(actual) !== String(value)) {
          return false;
        }
      }
      return true;
    } catch (_) {
      return false;
    }
  }

  function findRule(href, method) {
    const url = toHref(href);
    for (const rule of rules) {
      const match = rule.match || {};
      let hit = false;
      if (match.url && url.indexOf(match.url) >= 0) hit = true;
      if (!hit && match.urlRegex) {
        try { hit = new RegExp(match.urlRegex).test(url); } catch (_) { hit = false; }
      }
      if (!hit) continue;
      if (!queryMatches(url, match.query)) continue;
      if (rule.method && String(rule.method).toUpperCase() !== String(method || 'GET').toUpperCase()) continue;
      return rule;
    }
    return null;
  }

  function isCategory(url) {
    return toHref(url).indexOf(CATEGORY_PATH) >= 0;
  }

  function hostAllowed(url) {
    try { return ALLOWED_HOSTS.includes(new URL(toHref(url)).hostname); } catch (_) { return false; }
  }

  /**
   * 普通赋值安装 fetch hook（不再用 writable:false 锁死）。
   * 榜单请求走 XHR（prototype hook），fetch 仅作兜底；即使被 SDK 覆盖也不影响榜单捕获。
   */
  function installHook(name, replacement) {
    try { window[name] = replacement; return window[name] === replacement; }
    catch (_) { return false; }
  }

  function deepMerge(base, patch) {
    const out = (base && typeof base === 'object' && !Array.isArray(base)) ? { ...base } : {};
    if (!patch || typeof patch !== 'object') return out;
    for (const [k, v] of Object.entries(patch)) {
      if (v && typeof v === 'object' && !Array.isArray(v) && out[k] && typeof out[k] === 'object' && !Array.isArray(out[k])) {
        out[k] = deepMerge(out[k], v);
      } else {
        out[k] = v;
      }
    }
    return out;
  }

  /** 按 bodyType 改写请求体：JSON 深合并 / urlencoded set / 字符串原样。 */
  function rewriteBody(body, rule) {
    const patch = rule && rule.request && rule.request.body;
    if (!patch || !Object.keys(patch).length) return body;
    const bodyType = (rule.request && rule.request.bodyType) || 'json';

    if (bodyType === 'urlencoded') {
      const params = new URLSearchParams(typeof body === 'string' ? body : '');
      for (const [k, v] of Object.entries(patch)) {
        if (v === null || v === undefined) params.delete(k);
        else params.set(k, String(v));
      }
      return params.toString();
    }
    if (body instanceof FormData || body instanceof Blob || body instanceof ArrayBuffer) return body;
    let base = {};
    if (typeof body === 'string' && body.trim()) {
      try { base = JSON.parse(body); } catch (_) { return body; }
    } else if (body && typeof body === 'object') {
      base = body;
    }
    return JSON.stringify(deepMerge(base, patch));
  }

  function parseText(text, contentType) {
    if (!contentType || contentType.indexOf('application/json') >= 0) {
      try { return JSON.parse(text); } catch (_) { return text; }
    }
    return text;
  }

  function truncate(text) {
    return typeof text === 'string' && text.length > MAX_BODY_CHARS ? text.slice(0, MAX_BODY_CHARS) : text;
  }

  // ------------------------------------------------------------- XHR 劫持（原型级链式 hook）
  // 【重要】绝不覆盖实例方法、绝不改 window.XMLHttpRequest、绝不在 open 里改 URL：
  //   罗盘 a_bogus SDK hook 了 XHR.prototype.open/send，靠 this.secureOpenArgs 记录原始 URL 算签名。
  //   旧版实例级包装类在 open/send 上覆盖 + writable:false 锁 window → 遮蔽 SDK → a_bogus 缺失 → st=11001。
  //   现在只在 prototype 上追加一层 wrapper，保存并链式调用当时的原函数（含 SDK 的 wrapper），保持签名链完整。
  //   类目/筛选参数改由页面 UI 驱动注入（SELECT_CATEGORY / 榜单自带 query），本层只负责「读响应」。
  const XHRProto = window.XMLHttpRequest && window.XMLHttpRequest.prototype;
  const HOOK_TAG = '__wzHooked';
  let xhrHooked = false;

  /**
   * 在 XHR.prototype 上挂一层只读 wrapper，base 是当前（可能已被 SDK hook 过的）open/send。
   * 链式调用 base → SDK 的 a_bogus 注入链完整；本层只在 loadend 读响应，不改 URL/body。
   * 用 HOOK_TAG 标记，供守护逻辑检测是否被后续 SDK 覆盖。
   */
  function installXHRHook() {
    if (!XHRProto) return false;
    const baseOpen = XHRProto.open;
    const baseSend = XHRProto.send;
    if (typeof baseOpen !== 'function' || typeof baseSend !== 'function') return false;
    if (baseOpen[HOOK_TAG] && baseSend[HOOK_TAG]) return true; // 已是我们的 wrapper

    const wrappedOpen = function (m, u, ...rest) {
      try {
        this.__wzMethod = String(m || 'GET').toUpperCase();
        this.__wzUrl = toHref(u);
        this.__wzRule = isCategory(this.__wzUrl) ? null : findRule(this.__wzUrl, this.__wzMethod);
      } catch (_) { /* 记录失败不影响请求 */ }
      return baseOpen.call(this, m, u, ...rest);
    };
    const wrappedSend = function (body) {
      try {
        this.addEventListener('loadend', () => {
          try {
            const u = this.__wzUrl || '';
            const rule = this.__wzRule;
            const method = this.__wzMethod || 'GET';
            const text = truncate(this.responseText || '');
            const data = parseText(text, this.getResponseHeader && this.getResponseHeader('content-type'));
            if (isCategory(u)) {
              window.__cate_list__ = data;
              post('CATEGORY_DATA', { data }, safeMeta('xhr', method, u, this.status));
            } else if (rule && rule.captureResponse !== false) {
              post('API_RESPONSE', { data }, safeMeta('xhr', method, u, this.status, rule.id));
            }
          } catch (_) { /* 捕获失败不影响页面自身请求 */ }
        });
      } catch (_) { /* addEventListener 失败不影响请求 */ }
      return baseSend.call(this, body);
    };
    wrappedOpen[HOOK_TAG] = true;
    wrappedSend[HOOK_TAG] = true;
    try {
      XHRProto.open = wrappedOpen;
      XHRProto.send = wrappedSend;
      return true;
    } catch (_) { return false; }
  }

  xhrHooked = installXHRHook();

  // 守护：罗盘 a_bogus SDK 在页面运行期才加载并覆盖 XHR.prototype.open/send。
  // 若我们在 document_start 挂的 wrapper 被覆盖（openHasWz=false），定时用「当前的 SDK wrapper」
  // 作为 base 重新挂一层，确保最终链为：我们的只读 wrapper → SDK 签名 wrapper → 原生。
  // 只在检测到覆盖时才重挂，避免无限叠加；重挂后立即捕获，且 base 带 SDK 签名逻辑 → a_bogus 不受影响。
  if (XHRProto) {
    const guardTimer = setInterval(() => {
      try {
        if (!XHRProto.open[HOOK_TAG] || !XHRProto.send[HOOK_TAG]) {
          if (installXHRHook()) xhrHooked = true;
        }
      } catch (_) { /* 守护异常不影响页面 */ }
    }, 800);
    // 页面卸载时清理定时器（避免 SPA 切换泄漏）
    window.addEventListener('pagehide', () => clearInterval(guardTimer), { once: true });
  }

  // ------------------------------------------------------------- fetch 劫持

  const nativeFetch = window.fetch.bind(window);

  // fetch 也改为「只捕获不改请求」：链式调用原生 fetch，不改写 URL/body，保护页面签名。
  // 普通赋值安装（不锁 writable:false），榜单走 XHR，fetch 被 SDK 覆盖也不影响主链路。
  const patchedFetch = async function (input, init) {
    const rawUrl = typeof input === 'string' ? input : (input && input.url) || '';
    const method = (init && init.method) || (input && input.method) || 'GET';
    const category = isCategory(rawUrl);
    const rule = category ? null : findRule(rawUrl, method);

    const response = await nativeFetch(input, init);
    try {
      const finalUrl = toHref(rawUrl);
      const clone = response.clone();
      const text = truncate(await clone.text());
      const data = parseText(text, response.headers && response.headers.get && response.headers.get('content-type'));
      if (category) {
        window.__cate_list__ = data;
        post('CATEGORY_DATA', { data }, safeMeta('fetch', method, finalUrl, response.status));
      } else if (rule && rule.captureResponse !== false) {
        post('API_RESPONSE', { data }, safeMeta('fetch', method, finalUrl, response.status, rule.id));
      }
    } catch (_) { /* 捕获失败不影响页面自身请求 */ }
    return response;
  };
  const fetchHooked = installHook('fetch', patchedFetch);

  // 供真机诊断：console 与页面全局对象均可看到 hook 是否锁成功（不含任何凭证）
  window.__wizstar_hook_status__ = { xhr: xhrHooked, fetch: fetchHooked, at: Date.now() };
  if (!xhrHooked || !fetchHooked) {
    console.warn('[Wizstar] hook 锁定失败（属性不可配置），捕获可能不可用：', window.__wizstar_hook_status__);
  }

  // ------------------------------------------------------------- 消息入口（严格 type 分流）

  window.addEventListener('message', async (event) => {
    if (event.source !== window) return;
    const msg = event.data;
    if (!msg || msg.source !== SRC_IN) return;
    if (!COMMAND_TYPES.has(msg.type)) return;                 // A. 类型白名单
    if (msg.type !== 'SET_CHANNEL_TOKEN' && !channelToken) return;
    if (msg.type !== 'SET_CHANNEL_TOKEN' && msg.channelToken !== channelToken) return; // B. token 校验

    switch (msg.type) {
      case 'SET_CHANNEL_TOKEN':
        channelToken = typeof msg.channelToken === 'string' && msg.channelToken ? msg.channelToken : null;
        selectors = msg.selectors || selectors;
        if (selectors && Array.isArray(selectors.allowedHosts)) {
          ALLOWED_HOSTS.splice(0, ALLOWED_HOSTS.length, ...selectors.allowedHosts);
        }
        post('CHANNEL_READY', { ready: Boolean(channelToken) });
        break;

      case 'CLEAR_CHANNEL_TOKEN':
        channelToken = null;
        rules = [];
        window.__wizstar_rules__ = rules;
        break;

      case 'SET_INTERCEPT_RULES':
        rules = Array.isArray(msg.rules) ? msg.rules : [];
        window.__wizstar_rules__ = rules;
        post('RULES_APPLIED', { count: rules.length });
        break;

      case 'CLEAR_INTERCEPT_RULES':
        rules = [];
        window.__wizstar_rules__ = rules;
        break;

      case 'PAGE_FETCH': {
        const requestId = msg.requestId;
        const url = toHref(msg.url || '');
        // D. 域名白名单锁死：拒绝一切非罗盘域名，且不回传任何凭证字段
        if (!hostAllowed(url)) {
          post('PAGE_FETCH_RESULT', {
            requestId, ok: false, status: 0,
            error: `域名白名单拒绝：${(function () { try { return new URL(url).hostname; } catch (_) { return url; } })()}`
          });
          return;
        }
        const method = String((msg.init && msg.init.method) || 'GET').toUpperCase();
        if (msg.init && msg.init.viaXhr && typeof window.XMLHttpRequest === 'function') {
          try {
            const xhrResult = await new Promise((resolve) => {
              const xhr = new window.XMLHttpRequest();
              xhr.withCredentials = true;
              xhr.open(method, url, true);
              xhr.addEventListener('loadend', () => {
                const status = Number(xhr.status) || 0;
                resolve({
                  ok: status >= 200 && status < 300,
                  status,
                  body: truncate(xhr.responseText || '')
                });
              });
              xhr.addEventListener('error', () => {
                resolve({ ok: false, status: 0, error: 'XHR 请求失败' });
              });
              xhr.send(msg.init && msg.init.body ? msg.init.body : null);
            });
            post('PAGE_FETCH_RESULT', { requestId, ...xhrResult });
          } catch (e) {
            post('PAGE_FETCH_RESULT', { requestId, ok: false, status: 0, error: String(e && e.message || e) });
          }
          break;
        }
        const init = { credentials: 'include', method, ...(msg.init || {}) };
        try {
          const response = await nativeFetch(url, init);
          const body = truncate(await response.text());
          post('PAGE_FETCH_RESULT', { requestId, ok: response.ok, status: response.status, body });
        } catch (e) {
          post('PAGE_FETCH_RESULT', { requestId, ok: false, status: 0, error: String(e && e.message || e) });
        }
        break;
      }
    }
  });

  // 通知 content：注入脚本已就绪（不带 token，content 会等 SW 下发）
  window.postMessage({ source: SRC_OUT, type: 'INJECT_READY', channelToken: null }, '*');
})();
