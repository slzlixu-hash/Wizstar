'use strict';

/**
 * Wizstar.Api 本地代理（主进程侧）。
 *
 * 渲染进程 sandbox:true，业务数据统一经 IPC 转发；令牌只保存在主进程内存，
 * 由代理自动注入 Authorization: Bearer <token>。
 *
 * 口径：
 *  - 只放行 /api/ 下的相对路径与 GET/POST/PUT/DELETE；
 *  - 本地回环强制绕过 HTTP_PROXY（与 Wizstar.Api 的 LoopbackBypassProxy 同一个坑）；
 *  - 失败返回 { ok:false, error }，永不把异常抛到渲染进程；
 *  - 401 时通知宿主清令牌并回登录页（登录接口本身 401 不算会话过期）。
 */

const API_BASE = process.env.WIZSTAR_API_BASE || 'http://127.0.0.1:5301';

let authToken = '';

function setAuthToken(token) {
  authToken = typeof token === 'string' ? token : '';
}

function clearAuthToken() {
  authToken = '';
}

function getAuthToken() {
  return authToken;
}

(function ensureLocalBypassProxy() {
  try {
    const host = new URL(API_BASE).hostname;
    const isLocal = host === '127.0.0.1' || host === 'localhost' || host === '::1' || host === '[::1]';
    if (!isLocal) return;
    ['HTTP_PROXY', 'http_proxy', 'HTTPS_PROXY', 'https_proxy'].forEach((key) => {
      delete process.env[key];
    });
    const existing = process.env.NO_PROXY || process.env.no_proxy || '';
    const set = new Set(existing.split(',').map((entry) => entry.trim()).filter(Boolean));
    ['127.0.0.1', 'localhost', '[::1]'].forEach((value) => set.add(value));
    process.env.NO_PROXY = Array.from(set).join(',');
    process.env.no_proxy = process.env.NO_PROXY;
  } catch (_) {
    /* API_BASE 非法不阻塞启动 */
  }
})();

const API_TIMEOUT_MS = 15000;
const API_WRITE_TIMEOUT_MS = 30000;
const API_LONG_TIMEOUT_MS = 300000;
const API_EXTENDED_LONG_TIMEOUT_MS = 750000;
const ALLOWED_METHODS = new Set(['GET', 'POST', 'PUT', 'DELETE']);

const LONG_RUNNING_POST_PATTERNS = [
  /^\/api\/agents\/architect\/chat(\?|$)/,
  /^\/api\/agents\/[^/]+\/chat(\?|$)/,
  /^\/api\/agents\/groups\/[^/]+\/turn(\?|$)/,
  /^\/api\/agents\/scout\/selection-candidates\/fetch(\?|$)/,
  /^\/api\/business\/products\/[^/]+\/pipeline\/(advance|approve|complete|resume)(\?|$)/,
  /^\/api\/business\/compass\/categories\/sync(\?|$)/,
  /^\/api\/agents\/[^/]+\/memory\/learn(\?|$)/,
  /^\/api\/mcp\/servers\/[^/]+\/(reconnect|probe)(\?|$)/,
  /^\/api\/business\/shops\/[^/]+\/verify(\?|$)/,
  /^\/api\/business\/studio\/projects\/[^/]+\/collect-1688(\?|$)/,
  /^\/api\/business\/studio\/projects\/[^/]+\/generate(\?|$)/,
  /^\/api\/business\/listings\/draft(\?|$)/,
  /^\/api\/business\/listings\/[^/]+\/sync(\?|$)/,
  /^\/api\/business\/sourcing\/search-suppliers(\?|$)/,
  /^\/api\/business\/sourcing\/compass\/(search-words|word-products)(\?|$)/,
  /^\/api\/business\/sourcing\/batch-source(\?|$)/,
  /^\/api\/business\/selection-candidates\/batch-ai-review(\?|$)/,
  /^\/api\/business\/selection-candidates\/[^/]+\/promote(\?|$)/,
];

const EXTENDED_LONG_RUNNING_POST_PATTERNS = [
  /^\/api\/agents\/scout\/selection-candidates\/fetch(\?|$)/,
];

function isLongRunningApiPath(apiPath) {
  return typeof apiPath === 'string' && LONG_RUNNING_POST_PATTERNS.some((re) => re.test(apiPath));
}

function getTimeoutMs(method, apiPath) {
  const verb = String(method || 'GET').toUpperCase();
  if (verb === 'GET') return API_TIMEOUT_MS;
  if (verb === 'POST' && typeof apiPath === 'string') {
    if (EXTENDED_LONG_RUNNING_POST_PATTERNS.some((re) => re.test(apiPath))) {
      return API_EXTENDED_LONG_TIMEOUT_MS;
    }
    if (isLongRunningApiPath(apiPath)) {
      return API_LONG_TIMEOUT_MS;
    }
  }
  return API_WRITE_TIMEOUT_MS;
}

function isAllowedApiPath(apiPath) {
  return (
    typeof apiPath === 'string' &&
    apiPath.startsWith('/api/') &&
    !apiPath.includes('..') &&
    !apiPath.includes('\\') &&
    !apiPath.includes('://')
  );
}

async function callApi(method, apiPath, body) {
  const verb = String(method || 'GET').toUpperCase();
  if (!ALLOWED_METHODS.has(verb)) {
    return { ok: false, status: 0, error: '非法请求方法' };
  }
  if (!isAllowedApiPath(apiPath)) {
    return { ok: false, status: 0, error: '非法 API 路径' };
  }

  const headers = { Accept: 'application/json' };
  if (authToken) headers.Authorization = 'Bearer ' + authToken;
  const init = { method: verb, headers };
  if (verb !== 'GET' && body !== undefined && body !== null) {
    headers['Content-Type'] = 'application/json';
    init.body = typeof body === 'string' ? body : JSON.stringify(body);
  }

  const timeout = getTimeoutMs(verb, apiPath);
  try {
    const response = await fetch(API_BASE + apiPath, {
      ...init,
      signal: AbortSignal.timeout(timeout),
    });
    const text = await response.text();
    let parsed = text;
    try {
      parsed = JSON.parse(text);
    } catch (_) {
      /* 非 JSON 原样回传 */
    }
    return { ok: response.ok, status: response.status, body: parsed };
  } catch (error) {
    const message = /abort|timeout/i.test(String(error?.message || ''))
      ? `请求超时（${Math.round(timeout / 1000)}s）`
      : `无法连接 Wizstar.Api（${API_BASE}）：${error?.message || '网络错误'}`;
    return { ok: false, status: 0, error: message };
  }
}

async function callMediaApi(apiPath) {
  if (!isAllowedApiPath(apiPath)) {
    return { ok: false, status: 0, error: '非法 API 路径' };
  }

  const headers = { Accept: 'image/*,video/*,application/octet-stream,*/*' };
  if (authToken) headers.Authorization = 'Bearer ' + authToken;
  const timeout = API_WRITE_TIMEOUT_MS;

  try {
    const response = await fetch(API_BASE + apiPath, {
      method: 'GET',
      headers,
      signal: AbortSignal.timeout(timeout),
    });
    const contentType = response.headers.get('content-type') || 'application/octet-stream';
    if (!response.ok) {
      const text = await response.text();
      let parsed = text;
      try {
        parsed = JSON.parse(text);
      } catch (_) {
        /* 非 JSON 原样回传 */
      }
      const message =
        (parsed && typeof parsed === 'object' ? parsed?.error?.message : '') ||
        (typeof parsed === 'string' && parsed ? parsed : '') ||
        `请求失败（HTTP ${response.status}）`;
      return { ok: false, status: response.status, contentType, body: parsed, error: message };
    }
    const buf = Buffer.from(await response.arrayBuffer());
    const mime = contentType.split(';')[0].trim() || 'application/octet-stream';
    const dataUrl = `data:${mime};base64,${buf.toString('base64')}`;
    return { ok: true, status: response.status, contentType: mime, dataUrl };
  } catch (error) {
    const message = /abort|timeout/i.test(String(error?.message || ''))
      ? `请求超时（${Math.round(timeout / 1000)}s）`
      : `无法连接 Wizstar.Api（${API_BASE}）：${error?.message || '网络错误'}`;
    return { ok: false, status: 0, error: message };
  }
}

function registerApiProxy(ipcMain, options = {}) {
  const onUnauthorized = typeof options.onUnauthorized === 'function' ? options.onUnauthorized : null;

  function notifyIfUnauthorized(result) {
    if (result?.status === 401 && authToken && onUnauthorized) {
      try {
        onUnauthorized(result);
      } catch (_) {
        /* 宿主处理失败不影响本次结果回传 */
      }
    }
  }

  async function forward(method, apiPath, body) {
    const result = await callApi(method, apiPath, body);
    notifyIfUnauthorized(result);
    return result;
  }

  ipcMain.handle('api:get', (_event, apiPath) => forward('GET', apiPath, null));
  ipcMain.handle('api:request', (_event, payload) => {
    const p = payload || {};
    return forward(p.method, p.path, p.body);
  });
  ipcMain.handle('api:media', async (_event, apiPath) => {
    const result = await callMediaApi(apiPath);
    notifyIfUnauthorized(result);
    return result;
  });
}

module.exports = {
  API_BASE,
  API_TIMEOUT_MS,
  API_WRITE_TIMEOUT_MS,
  API_LONG_TIMEOUT_MS,
  API_EXTENDED_LONG_TIMEOUT_MS,
  isLongRunningApiPath,
  getTimeoutMs,
  callApi,
  callMediaApi,
  registerApiProxy,
  setAuthToken,
  clearAuthToken,
  getAuthToken,
};
