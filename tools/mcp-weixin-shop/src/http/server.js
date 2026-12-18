/**
 * HTTP 层：MCP Streamable HTTP + /healthz。
 *
 *   POST   /mcp      收 JSON-RPC（支持批量）
 *   GET    /mcp      SSE 保活（本服务不主动下发消息）
 *   DELETE /mcp      结束会话（无状态，直接 200）
 *   GET    /healthz  健康检查
 *
 * 用 node:http 手写路由，不引 express/fastify —— 端点就 4 个，依赖越少越好。
 */

import { createServer } from 'node:http';
import { randomBytes } from 'node:crypto';
import { error as rpcError, SESSION_HEADER, PROTOCOL_HEADER } from '../mcp/handler.js';

export const INCLUDE_GENERIC_HEADER = 'x-mcp-include-generic';

export function createHttpServer({ config, authenticator, handler, health, logger = console }) {
  return createServer((req, res) => {
    handleRequest({ req, res, config, authenticator, handler, health, logger }).catch((err) => {
      logger.error?.('请求处理异常', err);
      if (!res.headersSent) {
        res.statusCode = 500;
        res.setHeader('Content-Type', 'application/json; charset=utf-8');
      }
      res.end(JSON.stringify(rpcError(null, -32603, `内部错误：${err?.message ?? err}`)));
    });
  });
}

async function handleRequest({ req, res, config, authenticator, handler, health, logger }) {
  const url = new URL(req.url, `http://${req.headers.host || 'localhost'}`);
  const pathname = url.pathname;

  if (pathname === '/healthz') {
    if (req.method !== 'GET') return methodNotAllowed(res, ['GET']);
    return health(req, res);
  }

  if (pathname === '/mcp') {
    if (req.method === 'POST') return handleMcpPost({ req, res, url, config, authenticator, handler, logger });
    if (req.method === 'GET') return handleSse(req, res);
    if (req.method === 'DELETE') return handleDelete(req, res);
    return methodNotAllowed(res, ['POST', 'GET', 'DELETE']);
  }

  res.statusCode = 404;
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  res.end(JSON.stringify({ error: 'not found', path: pathname }));
}

async function handleMcpPost({ req, res, url, config, authenticator, handler, logger }) {
  const shop = config.shop;
  const traceId = randomTraceId();
  res.setHeader('X-Trace-Id', traceId);

  const declaredLength = Number(req.headers['content-length'] || 0);
  if (declaredLength > shop.maxPayloadBytes) {
    return writeJson(res, 413, rpcError(null, -32000, `载荷超过上限 ${shop.maxPayloadBytes} 字节`), traceId);
  }

  const body = await readBody(req, shop.maxPayloadBytes);
  if (!body) {
    return writeJson(res, 413, rpcError(null, -32000, `载荷超过上限 ${shop.maxPayloadBytes} 字节`), traceId);
  }

  const authError = authenticator.verify({
    method: req.method,
    path: req.url.split('?')[0],
    authorization: req.headers.authorization,
    body,
    remoteIp: req.socket?.remoteAddress,
  });
  if (authError) {
    const payload = {
      jsonrpc: '2.0',
      id: null,
      error: {
        code: -32001,
        message: `[${authError.code}] ${authError.message}`,
        data: {
          contractCode: authError.code,
          retryable: authError.retryable,
          hint: authError.hint,
        },
      },
    };
    return writeJson(res, 401, payload, randomTraceId());
  }

  let parsed;
  try {
    parsed = body.length === 0 ? null : JSON.parse(body.toString('utf8'));
  } catch {
    return writeJson(res, 400, rpcError(null, -32700, '请求体不是合法 JSON'), traceId);
  }

  const requests = Array.isArray(parsed) ? parsed : parsed ? [parsed] : [];
  if (requests.length === 0) {
    return writeJson(res, 400, rpcError(null, -32600, '空请求'), traceId);
  }

  const resolvedTrace = resolveTraceId(req.headers.traceparent, requests[0], traceId);

  // 店铺凭证：优先取 HTTP 头（不进 JSON-RPC 参数，避免 secret 出现在入参/账本/日志）
  let credential;
  try {
    credential = parseShopCredential(req.headers['x-shop-credential']);
  } catch (err) {
    return writeJson(res, 400, rpcError(null, -32602, err.message), resolvedTrace);
  }

  // 请求中断 → 取消下游
  const controller = new AbortController();
  req.on('close', () => controller.abort(new Error('client closed request')));

  const includeGenericHeader = parseOptionalBool(req.headers[INCLUDE_GENERIC_HEADER]);
  const includeGenericQuery = parseOptionalBool(
    url?.searchParams?.get('includeGeneric') ?? url?.searchParams?.get('include_generic'),
  );
  const includeGeneric =
    includeGenericHeader !== undefined
      ? includeGenericHeader
      : includeGenericQuery !== undefined
        ? includeGenericQuery
        : Boolean(shop.includeGeneric);

  const ctx = {
    traceId: resolvedTrace,
    traceParent: req.headers.traceparent,
    remoteIp: req.socket?.remoteAddress,
    protocolVersion: req.headers[PROTOCOL_HEADER] ?? '',
    sessionId: req.headers[SESSION_HEADER.toLowerCase()] ?? '',
    credential,
    includeGeneric,
    signal: controller.signal,
  };

  const headers = new Map();
  const reply = {
    setHeader: (name, value) => headers.set(name, value),
    declaredProtocolVersion: req.headers[PROTOCOL_HEADER],
  };

  const responses = [];
  for (const request of requests) {
    if (!request || typeof request !== 'object' || Array.isArray(request)) {
      responses.push(rpcError(null, -32600, '请求元素必须是 JSON 对象'));
      continue;
    }
    const result = await handler.handle(request, ctx, reply);
    if (result !== null) responses.push(result);
  }

  for (const [name, value] of headers) res.setHeader(name, value);

  if (responses.length === 0) {
    res.statusCode = 202;
    res.setHeader('X-Trace-Id', resolvedTrace);
    res.end();
    return;
  }

  writeJson(res, 200, responses.length === 1 ? responses[0] : responses, resolvedTrace);
}

function handleSse(req, res) {
  const accept = String(req.headers.accept || '');
  if (!accept.includes('text/event-stream')) {
    res.statusCode = 405;
    res.setHeader('Allow', 'POST');
    res.setHeader('Content-Type', 'text/plain; charset=utf-8');
    res.end('GET /mcp 需要 Accept: text/event-stream（本服务不主动下发消息，仅保活）');
    return;
  }

  res.writeHead(200, {
    'Content-Type': 'text/event-stream',
    'Cache-Control': 'no-cache',
    Connection: 'keep-alive',
    'X-Accel-Buffering': 'no',
  });
  res.write(': connected\n\n');

  const timer = setInterval(() => {
    if (!res.writableEnded) res.write(': ping\n\n');
  }, 20000);
  timer.unref?.();

  const stop = () => {
    clearInterval(timer);
    if (!res.writableEnded) res.end();
  };
  req.on('close', stop);
  res.on('close', stop);
}

function handleDelete(req, res) {
  res.statusCode = 200;
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  res.end(JSON.stringify({ ok: true }));
}

function methodNotAllowed(res, allowed) {
  res.statusCode = 405;
  res.setHeader('Allow', allowed.join(', '));
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  res.end(JSON.stringify({ error: 'method not allowed' }));
}

export async function readBody(req, maxBytes) {
  const chunks = [];
  let total = 0;
  for await (const chunk of req) {
    total += chunk.length;
    if (total > maxBytes) {
      req.destroy();
      return null;
    }
    chunks.push(chunk);
  }
  return Buffer.concat(chunks);
}

export function writeJson(res, statusCode, payload, traceId) {
  const text = JSON.stringify(payload);
  res.statusCode = statusCode;
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  if (traceId) res.setHeader('X-Trace-Id', traceId);
  res.end(text);
}

function resolveTraceId(traceparent, request, fallback) {  if (typeof traceparent === 'string') {
    const parts = traceparent.split('-');
    if (parts.length >= 4 && /^[0-9a-f]{32}$/i.test(parts[1])) return parts[1].toLowerCase();
  }
  const declared = request?.params?.arguments?.traceId;
  if (typeof declared === 'string' && declared.length <= 64) return declared;
  return fallback;
}

function randomTraceId() {
  return randomBytes(16).toString('hex');
}

function parseOptionalBool(raw) {
  if (raw === undefined || raw === null) return undefined;
  const text = String(raw).trim();
  if (!text) return undefined;
  if (/^(1|true|yes|on)$/i.test(text)) return true;
  if (/^(0|false|no|off)$/i.test(text)) return false;
  return undefined;
}

/**
 * 解析 `X-Shop-Credential`。
 *
 * 推荐写法：base64url(JSON.stringify({appId, appSecret, shopId?}))
 * 兼容写法：直接传 JSON（curl 手敲方便）
 *
 * appSecret 可省略 —— 省略时用本地已登记的记录（"首次登记，后续只传 appId"）。
 */
export function parseShopCredential(raw) {
  if (raw === undefined || raw === null) return null;
  const text = String(raw).trim();
  if (!text) return null;

  const candidates = [text];
  try {
    const decoded = Buffer.from(text, 'base64url').toString('utf8');
    if (decoded && decoded !== text) candidates.push(decoded);
  } catch {
    /* 不是 base64url，忽略 */
  }

  for (const candidate of candidates) {
    let parsed;
    try {
      parsed = JSON.parse(candidate);
    } catch {
      continue;
    }
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) continue;

    const appId = typeof parsed.appId === 'string' ? parsed.appId.trim() : '';
    const appSecret = typeof parsed.appSecret === 'string' ? parsed.appSecret.trim() : '';
    const shopId = typeof parsed.shopId === 'string' ? parsed.shopId.trim() : '';

    if (!appId) {
      throw new Error('X-Shop-Credential 缺少 appId');
    }

    return {
      appId,
      ...(appSecret ? { appSecret } : {}),
      ...(shopId ? { shopId } : {}),
    };
  }

  throw new Error('X-Shop-Credential 不是合法的 base64url(JSON) 或 JSON');
}
