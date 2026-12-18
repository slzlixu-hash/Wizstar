/**
 * 稳定版 access_token 管理（多租户版）。
 *
 * 每个 appId 一个独立 token 桶：缓存 + 单飞刷新 + 提前 5 分钟过期。
 * 每个 appId 的 token 互不影响；某个租户的 secret 轮换只作废它自己。
 *
 * 官方约束（不变）：
 *  ① 必须用 POST /cgi-bin/stable_token，与老的 /cgi-bin/token 池子互相隔离；
 *  ② force_refresh=true 每天仅 20 次且间隔 ≥30s，会作废上一个 token，生产禁用；
 *  ③ 普通模式重复调用不会刷新，平台会提前 5 分钟换新。
 *
 * token 只在内存里，不落盘、不进日志、不回传平台。
 */

import { CODES, McpError } from '../errors.js';
import { mapWeChatError } from './errors.js';

export class TokenProvider {
  constructor(config, logger = console) {
    this.config = config;
    this.logger = logger;
    /** @type {Map<string, {token: string, expiresAt: number, refreshedAt: number, inflight: Promise<string>|null}>} */
    this.buckets = new Map();
  }

  bucket(appId) {
    let entry = this.buckets.get(appId);
    if (!entry) {
      entry = { token: null, expiresAt: 0, refreshedAt: 0, inflight: null };
      this.buckets.set(appId, entry);
    }
    return entry;
  }

  /** 健康检查用：不含 secret、不含 token 本身。 */
  snapshot() {
    const now = Date.now();
    const tenants = [];
    for (const [appId, entry] of this.buckets) {
      const alive = entry.token && entry.expiresAt > now;
      tenants.push({
        appId: appId.length > 8 ? `${appId.slice(0, 4)}…${appId.slice(-4)}` : appId,
        hasToken: Boolean(alive),
        expiresIn: alive ? Math.max(0, Math.round((entry.expiresAt - now) / 1000)) : 0,
      });
    }
    return {
      cachedTenants: tenants.length,
      withToken: tenants.filter((item) => item.hasToken).length,
      tenants,
    };
  }

  invalidate(appId, token) {
    const entry = this.buckets.get(appId);
    if (!entry) return;
    if (!token || entry.token === token) {
      entry.token = null;
      entry.expiresAt = 0;
    }
  }

  invalidateAll(appId) {
    const entry = this.buckets.get(appId);
    if (!entry) return;
    entry.token = null;
    entry.expiresAt = 0;
    entry.inflight = null;
  }

  /**
   * @param {{appId: string, appSecret: string}} credential
   * @returns {Promise<string>}
   */
  async get(credential, signal) {
    const appId = credential?.appId;
    if (!appId || !credential?.appSecret) {
      throw new McpError(CODES.UPSTREAM_CREDENTIAL, false, '缺少店铺 AppID/AppSecret', {
        hint: 'AppID/AppSecret 由调用方随请求传入（X-Shop-Credential）',
      });
    }

    const bucket = this.bucket(appId);
    if (bucket.token && bucket.expiresAt - Date.now() > 5000) return bucket.token;
    if (bucket.inflight) return bucket.inflight;

    bucket.inflight = this.fetchToken(appId, credential.appSecret, signal).finally(() => {
      bucket.inflight = null;
    });
    return bucket.inflight;
  }

  async fetchToken(appId, appSecret, signal) {
    const url = `${this.config.baseUrl}/cgi-bin/stable_token`;
    const body = JSON.stringify({
      grant_type: 'client_credential',
      appid: appId,
      secret: appSecret,
    });

    const started = Date.now();
    let response;
    try {
      response = await fetch(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body,
        signal: combineSignals(signal, AbortSignal.timeout(this.config.timeoutMs)),
      });
    } catch (error) {
      if (isAbort(error)) {
        throw new McpError(CODES.UPSTREAM_TIMEOUT, true, '获取 access_token 超时', {
          hint: '检查出网策略与 api.weixin.qq.com 连通性',
        });
      }
      throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `获取 access_token 失败：${error.message}`, {
        cause: error,
      });
    }

    const text = await response.text();
    let payload = null;
    try {
      payload = JSON.parse(text);
    } catch {
      payload = null;
    }

    const errcode = Number(payload?.errcode ?? 0);
    if (!response.ok || errcode !== 0) {
      if (payload) throw mapWeChatError(errcode || response.status, payload.errmsg);
      throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `获取 access_token 失败：HTTP ${response.status}`, {
        details: { status: response.status },
      });
    }

    const token = payload?.access_token;
    const expiresIn = Number(payload?.expires_in ?? 7200);
    if (!token) {
      throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, 'stable_token 未返回 access_token');
    }

    const skew = Math.min(Math.max(this.config.tokenSkewSeconds, 0), Math.max(30, expiresIn / 2));
    const bucket = this.bucket(appId);
    bucket.token = token;
    bucket.expiresAt = Date.now() + (expiresIn - skew) * 1000;
    bucket.refreshedAt = Math.floor(Date.now() / 1000);
    this.logger.info?.(
      `access_token 已获取 appId=${maskAppId(appId)} expires_in=${expiresIn}s skew=${skew}s 耗时=${Date.now() - started}ms`,
    );
    return token;
  }
}

export function combineSignals(...signals) {
  const valid = signals.filter(Boolean);
  if (valid.length === 0) return undefined;
  if (valid.length === 1) return valid[0];
  return AbortSignal.any(valid);
}

export function isAbort(error) {
  return error && (error.name === 'AbortError' || error.name === 'TimeoutError');
}

function maskAppId(appId) {
  const text = String(appId ?? '');
  return text.length <= 8 ? text : `${text.slice(0, 4)}…${text.slice(-4)}`;
}
