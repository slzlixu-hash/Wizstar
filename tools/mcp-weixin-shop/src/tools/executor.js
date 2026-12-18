/**
 * 统一执行器：幂等账本 + 超时 + 并发闸门 + 信封组装。
 * 所有工具（元工具 / 语义工具 / 通用操作工具）都从这里进出，保证出参形状一致。
 */

import { createHash, randomUUID } from 'node:crypto';
import { CODES, McpError, idempotencyConflict } from '../errors.js';
import { failure, isSuccess, success, usageOf } from '../envelope.js';

const HASH_EXCLUDED = new Set(['operationId', 'traceId', 'schemaVersion', 'taskRef']);

export class ToolExecutor {
  constructor({ ledger, tenants, config, defaultTenant = null, logger = console }) {
    this.ledger = ledger;
    this.tenants = tenants;
    this.config = config;
    this.defaultTenant = defaultTenant;
    this.logger = logger;
    this.active = 0;
    /** @type {Array<() => void>} */
    this.waiters = [];
    this.maxConcurrent = config.maxConcurrentCalls;
  }

  async acquire() {
    if (this.active < this.maxConcurrent) {
      this.active += 1;
      return;
    }
    await new Promise((resolve) => this.waiters.push(resolve));
    this.active += 1;
  }

  release() {
    this.active -= 1;
    const next = this.waiters.shift();
    if (next) next();
  }

  service() {
    return { name: this.config.serviceName, version: this.config.version };
  }

  /**
   * @returns {Promise<object>} 统一信封
   */
  async execute(tool, args, ctx) {
    const started = Date.now();
    const service = this.service();

    if (tool.category === 'meta' && !tool.mutating) {
      return this.invoke(tool, args, ctx, started);
    }

    // 1) 先解析租户：凭证缺失/未知直接 43011，不浪费上游调用
    let tenant;
    try {
      tenant = this.tenants.resolve({
        credential: ctx.credential,
        fallbackShopId: args?.shopId ?? args?.taskRef?.shopId,
        defaultTenant: this.defaultTenant,
      });
    } catch (error) {
      const mcpError =
        error instanceof McpError
          ? error
          : new McpError(CODES.UPSTREAM_CREDENTIAL, false, `解析店铺凭证失败：${error?.message ?? error}`);
      return failure({
        error: mcpError,
        traceId: ctx.traceId,
        service,
        toolVersion: tool.version,
        elapsedMs: Date.now() - started,
      });
    }

    ctx = { ...ctx, tenant };
    const shopKey = tenant.shopKey;

    const rawOperationId = typeof args?.operationId === 'string' ? args.operationId.trim() : '';
    if (tool.mutating && !rawOperationId) {
      return failure({
        error: new McpError(CODES.MISSING_OPERATION_ID, false, '缺少 operationId', {
          hint: 'operationId 由平台生成：op-{taskId}-{stepCode}-{contentHash16}，服务端只接收不生成',
        }),
        traceId: ctx.traceId,
        service,
        toolVersion: tool.version,
        elapsedMs: Date.now() - started,
      });
    }
    const operationId = rawOperationId || `op-ro-${randomUUID().replace(/-/g, '').slice(0, 16)}`;

    const requestHash = computeRequestHash(shopKey, tool.name, args);
    const expiresAt = new Date(
      Date.now() + this.config.idempotencyRetentionDays * 24 * 3600 * 1000,
    ).toISOString();

    if (tool.mutating) {
      const begun = this.ledger.begin(shopKey, operationId, requestHash, tool.name, true, expiresAt);
      if (begun.kind === 'replay' && begun.entry?.response) {
        this.logger.info?.(`幂等回放 tool=${tool.name} op=${operationId} shop=${tenant.appId}`);
        try {
          return { ...JSON.parse(begun.entry.response), replayed: true };
        } catch {
          /* 存量记录坏了就走正常流程 */
        }
      }
      if (begun.kind === 'conflict') {
        const error = idempotencyConflict('同一 operationId 的历史请求体与本次不一致', {
          details: { operationId, tool: tool.name, shopId: tenant.appId },
        });
        const envelope = failure({
          error,
          traceId: ctx.traceId,
          service,
          toolVersion: tool.version,
          elapsedMs: Date.now() - started,
        });
        return envelope;
      }
      if (begun.kind === 'in-progress') {
        return failure({
          error: new McpError(CODES.RATE_LIMITED, true, '同一 operationId 正在执行中', {
            hint: '等待上一次调用结束后重试；不要并发提交同一个 operationId',
            details: { operationId },
          }),
          traceId: ctx.traceId,
          service,
          toolVersion: tool.version,
          elapsedMs: Date.now() - started,
        });
      }
    }

    const envelope = await this.invoke(tool, args, ctx, started);
    this.recordQuietly(
      shopKey,
      operationId,
      requestHash,
      tool,
      isSuccess(envelope) ? 'succeeded' : 'failed',
      envelope,
      expiresAt,
    );
    return envelope;
  }

  async invoke(tool, args, ctx, started) {
    const service = this.service();
    const timeoutMs = tool.timeoutMs || 15000;
    const controller = new AbortController();
    const timer = setTimeout(
      () => controller.abort(new McpError(CODES.UPSTREAM_TIMEOUT, true, `工具执行超过 ${timeoutMs}ms`)),
      timeoutMs,
    );

    const signal = ctx.signal ? AbortSignal.any([ctx.signal, controller.signal]) : controller.signal;
    const callCtx = { ...ctx, signal };

    let acquired = false;
    try {
      await this.acquire();
      acquired = true;
      const result = await tool.invoke(args, callCtx);
      return success({
        data: result?.data ?? {},
        usage: result?.usage ?? usageOf(1),
        traceId: ctx.traceId,
        service,
        toolVersion: tool.version,
        elapsedMs: Date.now() - started,
      });
    } catch (error) {
      if (error instanceof McpError) {
        this.logger.warn?.(
          `工具失败 tool=${tool.name} code=${error.code} retryable=${error.retryable} msg=${error.message}`,
        );
        return failure({
          error,
          traceId: ctx.traceId,
          service,
          toolVersion: tool.version,
          elapsedMs: Date.now() - started,
        });
      }
      if (error?.name === 'AbortError' || error?.name === 'TimeoutError') {
        const reason = controller.signal.reason;
        const timedOut =
          reason instanceof McpError
            ? reason
            : new McpError(CODES.UPSTREAM_TIMEOUT, true, `工具执行超过 ${timeoutMs}ms`, {
                details: { tool: tool.name, timeoutMs },
              });
        return failure({
          error: timedOut,
          traceId: ctx.traceId,
          service,
          toolVersion: tool.version,
          elapsedMs: Date.now() - started,
        });
      }
      this.logger.error?.(`工具执行异常 tool=${tool.name}`, error);
      return failure({
        error: new McpError(CODES.INTERNAL, false, `${tool.name} 执行异常：${error?.message ?? error}`, {
          cause: error,
        }),
        traceId: ctx.traceId,
        service,
        toolVersion: tool.version,
        elapsedMs: Date.now() - started,
      });
    } finally {
      clearTimeout(timer);
      if (acquired) this.release();
    }
  }

  recordQuietly(shopKey, operationId, requestHash, tool, status, envelope, expiresAt) {
    try {
      this.ledger.record({
        shopKey,
        operationId,
        requestHash,
        tool: tool.name,
        mutating: tool.mutating,
        status,
        response: JSON.stringify(envelope),
        expiresAt,
      });
    } catch (error) {
      this.logger.error?.(`幂等账本写入失败 op=${operationId}`, error);
    }
  }
}

/** 内容指纹：剔除幂等/追踪字段后对规范化 JSON 求 SHA256；按租户隔离。 */
export function computeRequestHash(shopKey, toolName, args) {
  const clone = {};
  for (const [key, value] of Object.entries(args ?? {})) {
    if (HASH_EXCLUDED.has(key)) continue;
    clone[key] = value;
  }
  const canonical = canonicalize(clone);
  return createHash('sha256').update(`${shopKey}\n${toolName}\n${canonical}`).digest('hex');
}

export function canonicalize(value) {
  if (value === null || value === undefined) return 'null';
  if (Array.isArray(value)) return `[${value.map(canonicalize).join(',')}]`;
  if (typeof value === 'object') {
    const keys = Object.keys(value).sort();
    const parts = keys.map((key) => `${JSON.stringify(key)}:${canonicalize(value[key])}`);
    return `{${parts.join(',')}}`;
  }
  return JSON.stringify(value);
}
