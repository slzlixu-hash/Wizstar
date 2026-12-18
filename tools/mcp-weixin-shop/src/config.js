/**
 * 配置加载：默认值 → 环境变量覆盖。
 * 只做一层扁平映射，避免引入 dotenv 之类的依赖；容器里直接给环境变量即可。
 */

import { fileURLToPath } from 'node:url';
import os from 'node:os';
import path from 'node:path';
import { existsSync } from 'node:fs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

const DEFAULTS = {
  serviceName: 'mcp-weixin-shop',
  title: '微信小店 MCP 服务（商家自研模式）',
  version: '1.0.0',
  schemaVersion: '1.0',
  dataDir: 'data',
  idempotencyRetentionDays: 30,
  maxConcurrentCalls: 6,
  qps: 10,
  maxPayloadBytes: 4 * 1024 * 1024,
  catalogPath: 'Catalog/operations.json',
  supportedProtocolVersions: ['2025-06-18', '2025-03-26'],
  mediaHosts: ['mmecimage.cn', 'wxapp.tc.qq.com', 'res.wx.qq.com', 'store.weixin.qq.com', 'channels.weixin.qq.com'],
  baseUrl: 'https://api.weixin.qq.com',
  timeoutMs: 20000,
  tokenSkewSeconds: 300,
  maxRetries: 2,
  maxUploadBytes: 20 * 1024 * 1024,
  maxImageBytes: 10 * 1024 * 1024,
  maxVideoBytes: 500 * 1024 * 1024,
  videoPollIntervalMs: 1500,
  videoPollMaxAttempts: 20,
  includeGeneric: false,
  clockSkewSeconds: 300,
  nonceTtlSeconds: 600,
};

function num(value, fallback) {
  if (value === undefined || value === null || value === '') return fallback;
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
}

function bool(value, fallback) {
  if (value === undefined || value === null || value === '') return fallback;
  return /^(1|true|yes|on)$/i.test(String(value));
}

function list(value) {
  if (!value) return [];
  return String(value)
    .split(',')
    .map((item) => item.trim())
    .filter(Boolean);
}

/** "keyId:secret,keyId2:secret2" → [{keyId, secret}] */
export function parseKeys(raw) {
  return list(raw)
    .map((pair) => {
      const idx = pair.indexOf(':');
      if (idx <= 0) return null;
      return { keyId: pair.slice(0, idx).trim(), secret: pair.slice(idx + 1).trim() };
    })
    .filter((item) => item && item.keyId && item.secret);
}

export function loadConfig(env = process.env) {
  const dataDir =
    env.MCP_SHOP_DATA_DIR || env.McpShop__DataDir || env.WXSHOP_DATA_DIR || DEFAULTS.dataDir;

  const catalogPath = path.isAbsolute(env.WXSHOP_CATALOG || '')
    ? env.WXSHOP_CATALOG
    : path.join(ROOT, env.WXSHOP_CATALOG || DEFAULTS.catalogPath);

  const keys = parseKeys(env.WXSHOP_HMAC_KEYS);
  const authDisabled = bool(env.WXSHOP_AUTH_DISABLED, false);

  const host = env.WXSHOP_HOST || '0.0.0.0';
  const port = num(env.WXSHOP_PORT || env.PORT, 5204);
  const resolvedDataDir = path.isAbsolute(dataDir) ? dataDir : path.join(ROOT, dataDir);
  const configuredUploadDirs = list(env.WXSHOP_UPLOAD_DIRS);
  const defaultUploadDirs = [
    path.join(resolvedDataDir, 'uploads'),
  ];

  return {
    root: ROOT,
    listen: { host, port },
    shop: {
      serviceName: env.WXSHOP_SERVICE_NAME || DEFAULTS.serviceName,
      title: DEFAULTS.title,
      version: env.WXSHOP_VERSION || DEFAULTS.version,
      schemaVersion: DEFAULTS.schemaVersion,
      dataDir: resolvedDataDir,
      idempotencyRetentionDays: Math.max(30, num(env.WXSHOP_IDEMPOTENCY_DAYS, DEFAULTS.idempotencyRetentionDays)),
      maxConcurrentCalls: Math.max(1, num(env.WXSHOP_MAX_CONCURRENT, DEFAULTS.maxConcurrentCalls)),
      qps: num(env.WXSHOP_QPS, DEFAULTS.qps),
      maxPayloadBytes: num(env.WXSHOP_MAX_PAYLOAD, DEFAULTS.maxPayloadBytes),
      catalogPath,
      supportedProtocolVersions: DEFAULTS.supportedProtocolVersions,
      mediaHosts: DEFAULTS.mediaHosts,
      includeGeneric: bool(env.WXSHOP_INCLUDE_GENERIC, DEFAULTS.includeGeneric),
      buildSha: env.WXSHOP_BUILD_SHA || 'dev',
      /** 租户 AppSecret 落盘加密口令；留空则明文（启动会告警） */
      tenantKey: env.WXSHOP_TENANT_KEY || '',
    },
    wechat: {
      appId: env.WXSHOP_APP_ID || '',
      appSecret: env.WXSHOP_APP_SECRET || '',
      baseUrl: (env.WXSHOP_API_BASE || DEFAULTS.baseUrl).replace(/\/+$/, ''),
      timeoutMs: num(env.WXSHOP_TIMEOUT_MS, DEFAULTS.timeoutMs),
      tokenSkewSeconds: num(env.WXSHOP_TOKEN_SKEW, DEFAULTS.tokenSkewSeconds),
      maxRetries: Math.max(0, num(env.WXSHOP_MAX_RETRIES, DEFAULTS.maxRetries)),
      maxUploadBytes: num(env.WXSHOP_MAX_UPLOAD, DEFAULTS.maxUploadBytes),
      maxImageBytes: num(env.WXSHOP_MAX_IMAGE_BYTES, DEFAULTS.maxImageBytes),
      maxVideoBytes: num(env.WXSHOP_MAX_VIDEO_BYTES, DEFAULTS.maxVideoBytes),
      uploadSourceHosts: list(env.WXSHOP_UPLOAD_HOSTS),
      uploadDirs: configuredUploadDirs.length > 0 ? configuredUploadDirs : defaultUploadDirs,
      videoPollIntervalMs: Math.max(0, num(env.WXSHOP_VIDEO_POLL_INTERVAL_MS, DEFAULTS.videoPollIntervalMs)),
      videoPollMaxAttempts: Math.max(1, num(env.WXSHOP_VIDEO_POLL_MAX_ATTEMPTS, DEFAULTS.videoPollMaxAttempts)),
    },
    auth: {
      enabled: authDisabled ? false : true,
      clockSkewSeconds: num(env.WXSHOP_CLOCK_SKEW, DEFAULTS.clockSkewSeconds),
      nonceTtlSeconds: num(env.WXSHOP_NONCE_TTL, DEFAULTS.nonceTtlSeconds),
      allowedIps: list(env.WXSHOP_ALLOWED_IPS),
      keys,
    },
  };
}

export function assertCatalogExists(config) {
  if (!existsSync(config.shop.catalogPath)) {
    throw new Error(
      `操作目录不存在：${config.shop.catalogPath}\n` +
        '请先运行 python Tools/mcp-weixin-shop/docgen/collect_docs.py 与 docgen/build_operations.py',
    );
  }
}
