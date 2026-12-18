/**
 * 契约错误码（v3 技术方案 B.2.3）。
 *
 * 40x 参数/协议 · 41x 鉴权 · 42x 配额/限流 · 43x 业务拒绝 · 5xx 服务端。
 *
 * 43010 / 43011 是对契约 43x 段的扩展：微信业务错误码有数百个（1002xxxx），
 * 逐个映射既无意义也必然滞后于官方改动，所以只把"平台能据此决策"的几类单独提出，
 * 其余统一 43010，原始 errcode/errmsg 放 details。
 */

export const CODES = Object.freeze({
  // 40x 参数 / 协议
  VALIDATION: '40001',
  SCHEMA_UNSUPPORTED: '40002',
  MEDIA_TYPE_UNSUPPORTED: '40003',
  PAYLOAD_TOO_LARGE: '40004',
  MISSING_OPERATION_ID: '40005',
  URL_NOT_ALLOWED: '40009',

  // 41x 鉴权 / 身份
  BAD_SIGNATURE: '41001',
  TIMESTAMP_OUT_OF_WINDOW: '41002',
  UNKNOWN_KEY_ID: '41003',
  IP_NOT_ALLOWED: '41004',
  NONCE_REPLAY: '41009',

  // 42x 配额 / 限流
  RATE_LIMITED: '42001',
  DAILY_QUOTA_EXHAUSTED: '42002',
  CONCURRENCY_EXCEEDED: '42003',
  BUDGET_EXCEEDED: '42004',

  // 43x 业务拒绝
  REJECTED: '43001',
  UNSUPPORTED_OPERATION: '43002',
  SOURCE_UNREACHABLE: '43003',
  ARTIFACT_INVALID: '43004',
  IDEMPOTENCY_CONFLICT: '43009',
  UPSTREAM_BUSINESS: '43010',
  UPSTREAM_CREDENTIAL: '43011',

  // 5xx 服务端
  INTERNAL: '50001',
  UPSTREAM_TIMEOUT: '50002',
  UPSTREAM_UNAVAILABLE: '50003',
  NOT_IMPLEMENTED: '50009',
});

export class McpError extends Error {
  /**
   * @param {string} code 契约错误码
   * @param {boolean} retryable 平台据此决定是否退避重试
   * @param {string} message 面向人的错误描述
   * @param {{hint?: string, details?: Record<string, unknown>, cause?: unknown}} [extra]
   */
  constructor(code, retryable, message, extra = {}) {
    super(message, extra.cause === undefined ? undefined : { cause: extra.cause });
    this.name = 'McpError';
    this.code = code;
    this.retryable = retryable;
    this.hint = extra.hint;
    this.details = extra.details;
  }

  toJSON() {
    const error = { code: this.code, retryable: this.retryable, message: this.message };
    if (this.hint) error.hint = this.hint;
    if (this.details) error.details = this.details;
    return error;
  }
}

export const validation = (message, extra) => new McpError(CODES.VALIDATION, false, message, extra);
export const unsupported = (message, extra) =>
  new McpError(CODES.UNSUPPORTED_OPERATION, false, message, extra);
export const notImplemented = (message, extra) => new McpError(CODES.NOT_IMPLEMENTED, false, message, extra);
export const internal = (message, cause) => new McpError(CODES.INTERNAL, false, message, { cause });
export const upstreamTimeout = (message, extra) => new McpError(CODES.UPSTREAM_TIMEOUT, true, message, extra);
export const upstreamUnavailable = (message, extra) =>
  new McpError(CODES.UPSTREAM_UNAVAILABLE, true, message, extra);
export const idempotencyConflict = (message, extra) =>
  new McpError(CODES.IDEMPOTENCY_CONFLICT, false, message, {
    hint: '同一 operationId 只允许承载一份请求体；内容变更必须换 operationId',
    ...extra,
  });
