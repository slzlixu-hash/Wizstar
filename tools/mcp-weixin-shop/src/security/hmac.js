/**
 * 服务间鉴权（契约 D.1）：MCP-HMAC。
 *
 *   Authorization: MCP-HMAC keyId=<id>,ts=<unix>,nonce=<uuid>,sig=<base64url>
 *
 * 签名串：`{method}\n{path}\n{ts}\n{nonce}\n{sha256hex(body)}\n{keyId}`
 * sig = Base64Url(HMAC-SHA256(secret, 签名串))，无 padding。
 *
 * 注意：body 必须是**原始字节**，不能反序列化后再序列化，否则空格/键序一变签名就对不上。
 */

import { createHash, createHmac, timingSafeEqual } from 'node:crypto';
import { CODES, McpError } from '../errors.js';

const SCHEME = 'MCP-HMAC';

export function sign({ secret, method, path, ts, nonce, body, keyId }) {
  const bodyHash = createHash('sha256').update(body).digest('hex');
  const payload = `${method}\n${path}\n${ts}\n${nonce}\n${bodyHash}\n${keyId}`;
  return createHmac('sha256', secret).update(payload).digest('base64url');
}

function parseHeader(header) {
  if (typeof header !== 'string') return null;
  const trimmed = header.trim();
  if (!trimmed.toUpperCase().startsWith(SCHEME)) return null;

  const rest = trimmed.slice(SCHEME.length).replace(/^[\s,]+/, '');
  const map = new Map();
  for (const segment of rest.split(',')) {
    const item = segment.trim();
    if (!item) continue;
    const idx = item.indexOf('=');
    if (idx <= 0) continue;
    map.set(item.slice(0, idx).trim().toLowerCase(), item.slice(idx + 1).trim());
  }

  const keyId = map.get('keyid');
  const ts = map.get('ts');
  const nonce = map.get('nonce');
  const sig = map.get('sig');
  if (!keyId || !ts || !nonce || !sig) return null;
  return { keyId, ts, nonce, sig };
}

export class HmacAuthenticator {
  constructor(authConfig, logger = console) {
    this.config = authConfig;
    this.logger = logger;
    /** @type {Map<string, number>} nonce → 过期时间戳(ms) */
    this.nonces = new Map();
    this.lastSweep = Date.now();
  }

  /**
   * @returns {McpError|null} null 表示通过
   */
  verify({ method, path, authorization, body, remoteIp }) {
    const cfg = this.config;
    if (!cfg.enabled) return null;

    if (cfg.allowedIps.length > 0 && remoteIp) {
      if (!cfg.allowedIps.some((ip) => ip.toLowerCase() === remoteIp.toLowerCase())) {
        return new McpError(CODES.IP_NOT_ALLOWED, false, `来源 IP 不在白名单：${remoteIp}`, {
          hint: '平台出口 EIP 变更后需同步 WXSHOP_ALLOWED_IPS',
        });
      }
    }

    if (!authorization) {
      return new McpError(CODES.BAD_SIGNATURE, false, '缺少 Authorization 头', {
        hint: '期望 MCP-HMAC keyId=...,ts=...,nonce=...,sig=...',
      });
    }

    const parts = parseHeader(authorization);
    if (!parts) {
      return new McpError(CODES.BAD_SIGNATURE, false, 'Authorization 头格式非法', {
        hint: '期望 MCP-HMAC keyId=...,ts=...,nonce=...,sig=...',
      });
    }

    const key = cfg.keys.find((item) => item.keyId === parts.keyId);
    if (!key) {
      return new McpError(CODES.UNKNOWN_KEY_ID, false, `keyId 不存在或已吊销：${parts.keyId}`, {
        hint: '检查 mcp_server.key_id 与本服务 WXSHOP_HMAC_KEYS 是否一致',
      });
    }

    const unixTs = Number(parts.ts);
    if (!Number.isFinite(unixTs)) {
      return new McpError(CODES.BAD_SIGNATURE, false, 'ts 不是合法 unix 时间戳');
    }

    const now = Math.floor(Date.now() / 1000);
    if (Math.abs(now - unixTs) > cfg.clockSkewSeconds) {
      return new McpError(CODES.TIMESTAMP_OUT_OF_WINDOW, false, `时间戳超出 ±${cfg.clockSkewSeconds}s 窗口`, {
        hint: '检查双方时钟同步（NTP）',
      });
    }

    const expected = sign({
      secret: key.secret,
      method,
      path,
      ts: parts.ts,
      nonce: parts.nonce,
      body,
      keyId: parts.keyId,
    });

    if (!safeEqual(expected, parts.sig)) {
      return new McpError(CODES.BAD_SIGNATURE, false, '签名不匹配', {
        hint: '校验签名串顺序与 body 原始字节（不要先反序列化再重新序列化）',
      });
    }

    if (!this.useNonce(parts.keyId, parts.nonce)) {
      return new McpError(CODES.NONCE_REPLAY, false, 'nonce 重放', {
        hint: 'nonce 必须每次请求唯一',
      });
    }

    return null;
  }

  useNonce(keyId, nonce) {
    this.sweepIfDue();
    const key = `${keyId}|${nonce}`;
    if (this.nonces.has(key)) return false;
    this.nonces.set(key, Date.now() + this.config.nonceTtlSeconds * 1000);
    return true;
  }

  sweepIfDue() {
    const now = Date.now();
    const ttlMs = Math.max(30, this.config.nonceTtlSeconds) * 1000;
    if (now - this.lastSweep < ttlMs) return;
    this.lastSweep = now;
    for (const [key, expiresAt] of this.nonces) {
      if (expiresAt < now) this.nonces.delete(key);
    }
  }
}

function safeEqual(left, right) {
  const a = Buffer.from(left, 'utf8');
  const b = Buffer.from(right, 'utf8');
  if (a.length !== b.length) return false;
  return timingSafeEqual(a, b);
}
