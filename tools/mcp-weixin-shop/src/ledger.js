/**
 * 幂等账本 + 对账底账（契约 B.2.1 / B.3 / C.3），多租户版。
 *
 * 存储用 Node 内置的 node:sqlite（Node ≥22.5），零外部依赖、零运维。
 *
 * 租户隔离：主键是 (shop_key, operation_id)。shop_key 取 AppID。
 * 这样即使平台在两个店铺用了同一个 operationId，也不会串回放。
 *
 * 语义（按 shop_key + operation_id 组合判重）：
 *   同 ID + 同请求体  → 回放上次信封（不重复打上游）
 *   同 ID + 不同请求体 → 43009
 *   同 ID 仍在执行中   → 42001（可重试）
 * 保留期默认 30 天。
 */

import { DatabaseSync } from 'node:sqlite';
import { mkdirSync } from 'node:fs';
import path from 'node:path';

export const BEGIN = Object.freeze({
  NEW: 'new',
  REPLAY: 'replay',
  CONFLICT: 'conflict',
  IN_PROGRESS: 'in-progress',
});

const LEGACY_SHOP_KEY = 'legacy';
const SCHEMA_VERSION = 2;

const CREATE_TABLE = `
CREATE TABLE IF NOT EXISTS operation_ledger (
  shop_key     TEXT NOT NULL,
  operation_id TEXT NOT NULL,
  request_hash TEXT NOT NULL,
  tool         TEXT NOT NULL,
  mutating     INTEGER NOT NULL,
  status       TEXT NOT NULL,
  response     TEXT,
  created_at   TEXT NOT NULL,
  updated_at   TEXT NOT NULL,
  expires_at   TEXT NOT NULL,
  PRIMARY KEY (shop_key, operation_id)
);
CREATE INDEX IF NOT EXISTS ix_ledger_updated ON operation_ledger(updated_at);
CREATE INDEX IF NOT EXISTS ix_ledger_expires ON operation_ledger(expires_at);
CREATE INDEX IF NOT EXISTS ix_ledger_shop_tool_updated ON operation_ledger(shop_key, tool, updated_at);
`;

const nowIso = () => new Date().toISOString();

export class Ledger {
  constructor(dataDir) {
    mkdirSync(dataDir, { recursive: true });
    this.path = path.join(dataDir, 'ledger.db');
    this.db = new DatabaseSync(this.path);
    this.db.exec('PRAGMA journal_mode = WAL;');
    this.db.exec('PRAGMA synchronous = NORMAL;');
    this.db.exec('PRAGMA busy_timeout = 5000;');

    this.migrate();
    this.db.exec(CREATE_TABLE);

    this.stmtInsert = this.db.prepare(
      `INSERT INTO operation_ledger
         (shop_key, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at, expires_at)
       VALUES (?, ?, ?, ?, ?, 'running', NULL, ?, ?, ?)
       ON CONFLICT(shop_key, operation_id) DO NOTHING`,
    );
    this.stmtGet = this.db.prepare(
      `SELECT shop_key, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at
         FROM operation_ledger WHERE shop_key = ? AND operation_id = ?`,
    );
    this.stmtRecord = this.db.prepare(
      `INSERT INTO operation_ledger
         (shop_key, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at, expires_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(shop_key, operation_id) DO UPDATE SET
         status = excluded.status,
         response = excluded.response,
         updated_at = excluded.updated_at,
         expires_at = excluded.expires_at`,
    );
    this.stmtCount = this.db.prepare('SELECT COUNT(1) AS n FROM operation_ledger');
    this.stmtCountShop = this.db.prepare('SELECT COUNT(1) AS n FROM operation_ledger WHERE shop_key = ?');
    this.stmtPurge = this.db.prepare('DELETE FROM operation_ledger WHERE expires_at < ?');
  }

  /** v1（单租户）→ v2（按 shop_key 分区）的原地迁移。 */
  migrate() {
    const columns = this.db.prepare('PRAGMA table_info(operation_ledger)').all();
    if (columns.length === 0) return; // 新库，直接建 v2
    if (columns.some((col) => col.name === 'shop_key')) return; // 已是 v2

    this.db.exec('BEGIN');
    try {
      this.db.exec('ALTER TABLE operation_ledger RENAME TO operation_ledger_v1');
      this.db.exec(CREATE_TABLE);
      this.db.prepare(
        `INSERT INTO operation_ledger
           (shop_key, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at, expires_at)
         SELECT ?, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at, expires_at
           FROM operation_ledger_v1`,
      ).run(LEGACY_SHOP_KEY);
      this.db.exec('DROP TABLE operation_ledger_v1');
      this.db.exec(`PRAGMA user_version = ${SCHEMA_VERSION}`);
      this.db.exec('COMMIT');
    } catch (error) {
      this.db.exec('ROLLBACK');
      throw error;
    }
  }

  /**
   * 占位。只有 kind=NEW 才应该继续打上游。
   * @returns {{kind: string, entry?: object}}
   */
  begin(shopKey, operationId, requestHash, tool, mutating, expiresAt) {
    const now = nowIso();
    const result = this.stmtInsert.run(
      shopKey,
      operationId,
      requestHash,
      tool,
      mutating ? 1 : 0,
      now,
      now,
      expiresAt,
    );
    if (Number(result.changes) === 1) return { kind: BEGIN.NEW };

    const row = this.stmtGet.get(shopKey, operationId);
    if (!row) return { kind: BEGIN.IN_PROGRESS };

    const entry = mapRow(row);
    if (entry.requestHash !== requestHash) return { kind: BEGIN.CONFLICT, entry };
    if (entry.status === 'running') return { kind: BEGIN.IN_PROGRESS, entry };
    return { kind: BEGIN.REPLAY, entry };
  }

  /** 写入 / 覆盖一条记录（读操作也落账，用于 R4 对账抽样）。 */
  record({ shopKey, operationId, requestHash, tool, mutating, status, response, expiresAt }) {
    const now = nowIso();
    this.stmtRecord.run(
      shopKey,
      operationId,
      requestHash,
      tool,
      mutating ? 1 : 0,
      status,
      response === null || response === undefined ? null : response,
      now,
      now,
      expiresAt,
    );
  }

  /** @returns {Array<object>} */
  list({ operationIds, shopKeys, tools, mutating, since, limit = 100 } = {}) {
    const capped = Math.min(Math.max(Number(limit) || 100, 1), 500);
    const where = [];
    const params = [];

    if (Array.isArray(shopKeys) && shopKeys.length > 0) {
      const keys = shopKeys.slice(0, 50);
      where.push(`shop_key IN (${keys.map(() => '?').join(',')})`);
      params.push(...keys);
    }
    if (Array.isArray(operationIds) && operationIds.length > 0) {
      const ids = operationIds.slice(0, 200);
      where.push(`operation_id IN (${ids.map(() => '?').join(',')})`);
      params.push(...ids);
    }
    if (Array.isArray(tools) && tools.length > 0) {
      const toolNames = tools.slice(0, 50);
      where.push(`tool IN (${toolNames.map(() => '?').join(',')})`);
      params.push(...toolNames);
    }
    if (typeof mutating === 'boolean') {
      where.push('mutating = ?');
      params.push(mutating ? 1 : 0);
    }
    if (since) {
      where.push('updated_at >= ?');
      params.push(since);
    }

    const sql =
      `SELECT shop_key, operation_id, request_hash, tool, mutating, status, response, created_at, updated_at
         FROM operation_ledger` +
      (where.length ? ` WHERE ${where.join(' AND ')}` : '') +
      ' ORDER BY updated_at DESC LIMIT ?';
    params.push(capped);

    return this.db.prepare(sql).all(...params).map(mapRow);
  }

  purge() {
    const result = this.stmtPurge.run(nowIso());
    return Number(result.changes) || 0;
  }

  count(shopKey) {
    return shopKey
      ? Number(this.stmtCountShop.get(shopKey)?.n ?? 0)
      : Number(this.stmtCount.get()?.n ?? 0);
  }

  close() {
    try {
      this.db.close();
    } catch {
      /* 已经关了 */
    }
  }
}

function mapRow(row) {
  return {
    shopKey: row.shop_key,
    operationId: row.operation_id,
    requestHash: row.request_hash,
    tool: row.tool,
    mutating: Number(row.mutating) === 1,
    status: row.status,
    response: row.response ?? null,
    createdAt: row.created_at,
    updatedAt: row.updated_at,
  };
}
