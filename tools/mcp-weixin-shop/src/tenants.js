/**
 * 租户（店铺）凭证库 + 多租户解析。
 *
 * 设计要点：
 *  1. AppID/AppSecret **由调用方（平台）随请求传入**，可用 HTTP 头 `X-Shop-Credential`
 *     （base64url 的 JSON），不放进 JSON-RPC 参数，避免 secret 出现在工具入参/日志/账本。
 *  2. 首次见到某个 AppID 就**本地登记**（落 SQLite），之后可以只传 AppID 复用本地 secret。
 *  3. secret 与本地不一致 → 视为轮换：更新本地、回调通知 TokenProvider 作废旧 token。
 *  4. 落盘加密：配了 WXSHOP_TENANT_KEY 就用 AES-256-GCM（scrypt 派生），否则明文并在启动时告警。
 *
 * 注意：本服务仍然不做业务状态，tenant 表只存"怎么调微信"，不存店铺经营数据。
 */

import { DatabaseSync } from 'node:sqlite';
import { createCipheriv, createDecipheriv, randomBytes, scryptSync } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { CODES, McpError } from './errors.js';

const SCHEMA = `
CREATE TABLE IF NOT EXISTS tenant_shop (
  app_id       TEXT PRIMARY KEY,
  shop_id      TEXT,
  app_secret   TEXT NOT NULL,
  secret_enc   INTEGER NOT NULL DEFAULT 0,
  source       TEXT NOT NULL DEFAULT 'external',
  created_at   TEXT NOT NULL,
  updated_at   TEXT NOT NULL,
  last_seen_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_tenant_shop ON tenant_shop(shop_id);
`;

export class TenantStore {
  constructor({ dataDir, passphrase = '', logger = console, onSecretRotated }) {
    mkdirSync(dataDir, { recursive: true });
    this.path = path.join(dataDir, 'ledger.db');
    this.logger = logger;
    this.onSecretRotated = onSecretRotated;
    this.key = passphrase ? deriveKey(passphrase) : null;
    if (!this.key) {
      logger.warn?.(
        '未配置 WXSHOP_TENANT_KEY：租户 AppSecret 将以明文落盘（仅建议本地开发这样用）',
      );
    }

    this.db = new DatabaseSync(this.path);
    this.db.exec('PRAGMA journal_mode = WAL;');
    this.db.exec('PRAGMA busy_timeout = 5000;');
    this.db.exec(SCHEMA);

    this.stmtGet = this.db.prepare('SELECT * FROM tenant_shop WHERE app_id = ?');
    this.stmtAll = this.db.prepare('SELECT app_id, shop_id, source, created_at, updated_at FROM tenant_shop');
    this.stmtCount = this.db.prepare('SELECT COUNT(1) AS n FROM tenant_shop');
    this.stmtUpsert = this.db.prepare(
      `INSERT INTO tenant_shop (app_id, shop_id, app_secret, secret_enc, source, created_at, updated_at, last_seen_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(app_id) DO UPDATE SET
         shop_id      = COALESCE(excluded.shop_id, tenant_shop.shop_id),
         app_secret   = excluded.app_secret,
         secret_enc   = excluded.secret_enc,
         updated_at   = excluded.updated_at,
         last_seen_at = excluded.last_seen_at`,
    );
    this.stmtTouch = this.db.prepare('UPDATE tenant_shop SET last_seen_at = ? WHERE app_id = ?');
    this.stmtDelete = this.db.prepare('DELETE FROM tenant_shop WHERE app_id = ?');
  }

  /**
   * 解析本次调用要用的租户。
   *
   * @param {{credential?: {appId?: string, appSecret?: string, shopId?: string}, fallbackShopId?: string, defaultTenant?: {appId: string, appSecret: string}}} input
   * @returns {{appId: string, appSecret: string, shopKey: string, registered: boolean, source: string}}
   */
  resolve({ credential, fallbackShopId, defaultTenant }) {
    const incoming = credential ?? {};
    const appId = typeof incoming.appId === 'string' ? incoming.appId.trim() : '';
    const incomingSecret =
      typeof incoming.appSecret === 'string' ? incoming.appSecret.trim() : '';
    const shopId = incoming.shopId || fallbackShopId || null;

    // 1) 完全没带凭证 → 回落到环境变量里的默认租户（兼容单店部署与现有冒烟）
    if (!appId && defaultTenant?.appId) {
      const existing = this.get(defaultTenant.appId);
      if (existing) {
        const secret = this.secretOf(existing);
        this.touch(existing.app_id);
        return { appId: existing.app_id, appSecret: secret, shopKey: existing.app_id, registered: false, source: existing.source };
      }

      this.upsert({
        appId: defaultTenant.appId,
        appSecret: defaultTenant.appSecret,
        shopId,
        source: 'env',
      });
      return {
        appId: defaultTenant.appId,
        appSecret: defaultTenant.appSecret,
        shopKey: defaultTenant.appId,
        registered: true,
        source: 'env',
      };
    }

    if (!appId) {
      throw new McpError(CODES.UPSTREAM_CREDENTIAL, false, '请求未携带店铺 AppID', {
        hint:
          '通过 HTTP 头 X-Shop-Credential 传 base64url({"appId":"wx..","appSecret":".."})，' +
          '或配置默认租户 WXSHOP_APP_ID / WXSHOP_APP_SECRET',
      });
    }

    const existing = this.get(appId);

    // 2) 只传 appId 且本地已登记 → 用本地 secret
    if (!incomingSecret && existing) {
      this.touch(appId);
      return {
        appId,
        appSecret: this.secretOf(existing),
        shopKey: appId,
        registered: false,
        source: existing.source,
      };
    }

    // 3) 只传 appId 但本地没有 → 必须补 secret
    if (!incomingSecret) {
      throw new McpError(CODES.UPSTREAM_CREDENTIAL, false, `本地没有 AppID=${mask(appId)} 的凭证记录`, {
        hint: '首次调用必须同时传 appSecret，登记成功后后续可只传 appId',
        details: { appId: mask(appId) },
      });
    }

    // 4) 传了 appId + secret → 首次登记 / 或无变化直接复用 / 或轮换
    if (!existing) {
      this.upsert({ appId, appSecret: incomingSecret, shopId, source: 'external' });
      this.logger.info?.(`已登记新租户 appId=${mask(appId)} shopId=${shopId ?? '-'}`);
      return { appId, appSecret: incomingSecret, shopKey: appId, registered: true, source: 'external' };
    }

    const stored = this.secretOf(existing);
    if (stored !== incomingSecret) {
      this.upsert({ appId, appSecret: incomingSecret, shopId, source: existing.source || 'external' });
      this.logger.warn?.(`租户 AppSecret 已变更（轮换），作废旧 token：appId=${mask(appId)}`);
      this.onSecretRotated?.(appId);
      return { appId, appSecret: incomingSecret, shopKey: appId, registered: false, source: existing.source || 'external' };
    }

    this.touch(appId);
    return { appId, appSecret: stored, shopKey: appId, registered: false, source: existing.source };
  }

  get(appId) {
    return this.stmtGet.get(appId) ?? null;
  }

  /** 明文 secret（必要时解密）。绝不外泄，只给 TokenProvider 用。 */
  secretOf(row) {
    if (!row) return null;
    if (Number(row.secret_enc) !== 1) return row.app_secret;
    if (!this.key) {
      throw new McpError(CODES.INTERNAL, false, '租户 secret 是加密存储，但未配置 WXSHOP_TENANT_KEY', {
        hint: '启动时提供同一个 WXSHOP_TENANT_KEY，否则无法解密历史凭证',
      });
    }
    return decrypt(row.app_secret, this.key);
  }

  upsert({ appId, appSecret, shopId = null, source = 'external' }) {
    const now = new Date().toISOString();
    const enc = this.key ? 1 : 0;
    const stored = this.key ? encrypt(appSecret, this.key) : appSecret;
    this.stmtUpsert.run(appId, shopId, stored, enc, source, now, now, now);
  }

  touch(appId) {
    this.stmtTouch.run(new Date().toISOString(), appId);
  }

  remove(appId) {
    this.stmtDelete.run(appId);
  }

  /** 不含 secret 的租户清单，供 meta.health 展示。 */
  list() {
    return this.stmtAll.all().map((row) => ({
      appId: mask(row.app_id),
      shopId: row.shop_id ?? null,
      source: row.source,
      createdAt: row.created_at,
      updatedAt: row.updated_at,
    }));
  }

  count() {
    return Number(this.stmtCount.get()?.n ?? 0);
  }

  close() {
    try {
      this.db.close();
    } catch {
      /* 已关闭 */
    }
  }
}

/** appId 脱敏：wx1234…abcd */
export function mask(value) {
  const text = String(value ?? '');
  if (text.length <= 8) return text;
  return `${text.slice(0, 4)}…${text.slice(-4)}`;
}

function deriveKey(passphrase) {
  return scryptSync(String(passphrase), 'mcp-weixin-shop/tenant', 32);
}

function encrypt(plain, key) {
  const iv = randomBytes(12);
  const cipher = createCipheriv('aes-256-gcm', key, iv);
  const ciphertext = Buffer.concat([cipher.update(String(plain), 'utf8'), cipher.final()]);
  const tag = cipher.getAuthTag();
  return ['v1', iv.toString('base64url'), tag.toString('base64url'), ciphertext.toString('base64url')].join('.');
}

function decrypt(payload, key) {
  const [version, iv, tag, ciphertext] = String(payload).split('.');
  if (version !== 'v1' || !iv || !tag || !ciphertext) {
    throw new McpError(CODES.INTERNAL, false, '租户 secret 密文格式非法');
  }
  const decipher = createDecipheriv('aes-256-gcm', key, Buffer.from(iv, 'base64url'));
  decipher.setAuthTag(Buffer.from(tag, 'base64url'));
  return Buffer.concat([decipher.update(Buffer.from(ciphertext, 'base64url')), decipher.final()]).toString('utf8');
}
