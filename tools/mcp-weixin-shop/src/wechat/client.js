/**
 * 微信小店 OpenAPI 客户端。
 *
 * 职责：
 *  - 注入 access_token（query string），透传 traceparent / X-Trace-Id
 *  - 仅对 5xx / 超时做 ≤2 次内部重试（业务级重试归平台）
 *  - token 失效（40001/42001/41001）时刷新一次再重试
 *  - 把微信 errcode 归一化成契约错误码
 */

import { CODES, McpError } from '../errors.js';
import { mapWeChatError } from './errors.js';
import { combineSignals, isAbort } from './token.js';
import { validateSourceUrl } from './ssrf.js';
import { readValidatedLocalFile } from './media.js';

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function backoffMs(attempt) {
  const base = attempt <= 1 ? 200 : attempt === 2 ? 600 : 1500;
  return base + Math.floor(Math.random() * (base / 5 + 1));
}

function buildUrl(baseUrl, path, token, extraQuery) {
  const url = new URL(baseUrl + path);
  url.searchParams.set('access_token', token);
  if (extraQuery) {
    for (const [key, value] of Object.entries(extraQuery)) {
      if (value === undefined || value === null) continue;
      url.searchParams.set(key, typeof value === 'string' ? value : JSON.stringify(value));
    }
  }
  return url.toString();
}

function buildHeaders(ctx) {
  const headers = { 'Content-Type': 'application/json' };
  if (ctx.traceParent) headers.traceparent = ctx.traceParent;
  if (ctx.traceId) headers['X-Trace-Id'] = ctx.traceId;
  return headers;
}

export class ShopClient {
  constructor({ config, tokens, logger = console }) {
    this.config = config;
    this.tokens = tokens;
    this.logger = logger;
  }

  /**
   * @returns {Promise<{payload: object, requests: number}>}
   */
  async call(operation, body, extraQuery, ctx) {
    const method = String(operation.method || 'POST').toUpperCase();
    const isBodyless = method === 'GET' || method === 'HEAD';
    const effectiveQuery = isBodyless
      ? {
          ...(body && typeof body === 'object' && !Array.isArray(body) ? body : {}),
          ...(extraQuery && typeof extraQuery === 'object' ? extraQuery : {}),
        }
      : extraQuery;

    const maxAttempts = 1 + Math.max(0, this.config.maxRetries);
    let requests = 0;
    let tokenRetried = false;

    for (let attempt = 1; ; attempt += 1) {
      const token = await this.tokens.get(ctx.tenant, ctx.signal);
      const url = buildUrl(this.config.baseUrl, operation.path, token, effectiveQuery);
      requests += 1;

      let response;
      try {
        const headers = buildHeaders(ctx);
        const init = {
          method,
          headers: isBodyless ? stripJsonContentType(headers) : headers,
          signal: combineSignals(ctx.signal, AbortSignal.timeout(this.config.timeoutMs)),
        };
        if (!isBodyless) {
          init.body = JSON.stringify(body ?? {});
        }
        response = await fetch(url, init);
      } catch (error) {
        if (isAbort(error)) {
          if (attempt < maxAttempts) {
            await sleep(backoffMs(attempt));
            continue;
          }
          throw new McpError(CODES.UPSTREAM_TIMEOUT, true, `调用微信接口超时（${operation.englishName}）`, {
            details: { operation: operation.englishName, path: operation.path },
          });
        }
        if (attempt < maxAttempts) {
          this.logger.warn?.(`上游不可达 ${operation.englishName} attempt=${attempt}: ${error.message}`);
          await sleep(backoffMs(attempt));
          continue;
        }
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `微信接口不可达：${error.message}`, {
          hint: '检查出网策略 / DNS / 代理',
          details: { operation: operation.englishName },
          cause: error,
        });
      }

      const text = await response.text();

      if (response.status >= 500) {
        if (attempt < maxAttempts) {
          await sleep(backoffMs(attempt));
          continue;
        }
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `微信接口返回 HTTP ${response.status}`, {
          details: { status: response.status, body: snippet(text) },
        });
      }

      let payload;
      try {
        payload = JSON.parse(text);
      } catch {
        payload = null;
      }
      if (!payload || typeof payload !== 'object') {
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `微信接口返回非 JSON（HTTP ${response.status}）`, {
          hint: '多为网关/WAF 拦截，检查白名单与出网',
          details: { status: response.status, body: snippet(text) },
        });
      }

      const errcode = Number(payload.errcode ?? 0);
      if (errcode === 0) return { payload, requests };

      if ([40001, 42001, 41001].includes(errcode) && !tokenRetried) {
        this.logger.warn?.(`access_token 失效（${errcode}），刷新后重试一次`);
        this.tokens.invalidate(ctx.tenant.appId, token);
        tokenRetried = true;
        continue;
      }

      if ([-1, 45011].includes(errcode) && attempt < maxAttempts) {
        await sleep(backoffMs(attempt));
        continue;
      }

      throw mapWeChatError(errcode, payload.errmsg, operation);
    }
  }

  /**
   * 从远程 https URL 拉取文件（严格经 SSRF 校验，手动处理重定向与流式大小上限）。
   */
  async downloadRemote(fileUrl, { maxBytes, maxRedirects = 5 } = {}, ctx) {
    let currentUrl = await validateSourceUrl(fileUrl, { allowedHosts: this.config.uploadSourceHosts });
    const limit = maxBytes ?? this.config.maxUploadBytes;
    const deadlineSignal = combineSignals(ctx?.signal, AbortSignal.timeout(this.config.timeoutMs));

    let downloaded;
    let redirects = 0;
    while (true) {
      try {
        downloaded = await fetch(currentUrl, {
          redirect: 'manual',
          signal: deadlineSignal,
        });
      } catch (error) {
        if (isAbort(error)) {
          throw new McpError(CODES.UPSTREAM_TIMEOUT, true, '拉取待上传文件超时');
        }
        throw new McpError(CODES.SOURCE_UNREACHABLE, true, `拉取待上传文件失败：${error.message}`, { cause: error });
      }

      if ([301, 302, 303, 307, 308].includes(downloaded.status)) {
        await downloaded.body?.cancel().catch(() => {});
        const location = downloaded.headers.get('location');
        if (!location) {
          throw new McpError(
            CODES.URL_NOT_ALLOWED,
            false,
            `远程文件重定向（HTTP ${downloaded.status}）缺少 Location 头`,
          );
        }
        if (redirects >= maxRedirects) {
          throw new McpError(
            CODES.URL_NOT_ALLOWED,
            false,
            `远程文件重定向次数超过上限（${maxRedirects}）`,
          );
        }
        let nextUrl;
        try {
          nextUrl = new URL(location, currentUrl).toString();
        } catch {
          throw new McpError(CODES.URL_NOT_ALLOWED, false, '远程文件重定向 Location 非法');
        }
        currentUrl = await validateSourceUrl(nextUrl, { allowedHosts: this.config.uploadSourceHosts });
        redirects += 1;
        continue;
      }

      break;
    }

    if (!downloaded.ok) {
      await downloaded.body?.cancel().catch(() => {});
      throw new McpError(CODES.SOURCE_UNREACHABLE, true, `拉取待上传文件失败：HTTP ${downloaded.status}`, {
        hint: '确认预签名 URL 未过期（TTL 15min）',
      });
    }

    const rawContentLength = downloaded.headers.get('content-length');
    if (limit && rawContentLength !== null) {
      const declaredLength = Number(rawContentLength);
      if (Number.isFinite(declaredLength) && declaredLength > limit) {
        await downloaded.body?.cancel().catch(() => {});
        throw new McpError(CODES.PAYLOAD_TOO_LARGE, false, `文件超过上限 ${limit} 字节`);
      }
    }

    let buffer;
    if (downloaded.body) {
      const reader = downloaded.body.getReader();
      const chunks = [];
      let totalBytes = 0;
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (!value || value.byteLength === 0) continue;
          totalBytes += value.byteLength;
          if (limit && totalBytes > limit) {
            await reader.cancel('payload_too_large').catch(() => {});
            throw new McpError(CODES.PAYLOAD_TOO_LARGE, false, `文件超过上限 ${limit} 字节`);
          }
          chunks.push(value);
        }
      } catch (error) {
        if (error instanceof McpError) throw error;
        if (isAbort(error)) {
          throw new McpError(CODES.UPSTREAM_TIMEOUT, true, '拉取待上传文件超时');
        }
        throw new McpError(CODES.SOURCE_UNREACHABLE, true, `拉取待上传文件失败：${error.message}`, { cause: error });
      }
      buffer = Buffer.concat(chunks, totalBytes);
    } else {
      buffer = Buffer.alloc(0);
    }

    const contentType = downloaded.headers.get('content-type') || 'application/octet-stream';
    const rawSegment = currentUrl.pathname.split('/').pop() || 'upload.bin';
    let fileName = rawSegment;
    try {
      fileName = decodeURIComponent(rawSegment);
    } catch {
      /* keep raw segment */
    }
    return { buffer, contentType, fileName, url: currentUrl };
  }

  /**
   * 直接以 multipart/form-data 上传内存缓冲区（含重试与 token 刷新）。
   */
  async uploadBuffer(
    operation,
    { buffer, contentType = 'application/octet-stream', fileName = 'upload.bin', fileField = 'media', extraQuery },
    ctx,
  ) {
    const maxAttempts = 1 + Math.max(0, this.config.maxRetries);
    let requests = 0;
    let tokenRetried = false;

    for (let attempt = 1; ; attempt += 1) {
      const token = await this.tokens.get(ctx.tenant, ctx.signal);
      const target = buildUrl(this.config.baseUrl, operation.path, token, extraQuery);
      requests += 1;

      const form = new FormData();
      form.append(fileField || 'media', new Blob([buffer], { type: contentType }), fileName);

      let response;
      try {
        response = await fetch(target, {
          method: 'POST',
          headers: stripJsonContentType(buildHeaders(ctx)),
          body: form,
          signal: combineSignals(ctx.signal, AbortSignal.timeout(this.config.timeoutMs)),
        });
      } catch (error) {
        if (isAbort(error)) {
          if (attempt < maxAttempts) {
            await sleep(backoffMs(attempt));
            continue;
          }
          throw new McpError(CODES.UPSTREAM_TIMEOUT, true, `上传超时（${operation.englishName}）`);
        }
        if (attempt < maxAttempts) {
          await sleep(backoffMs(attempt));
          continue;
        }
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `上传不可达：${error.message}`, { cause: error });
      }

      const text = await response.text();
      if (response.status >= 500) {
        if (attempt < maxAttempts) {
          await sleep(backoffMs(attempt));
          continue;
        }
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `上传接口返回 HTTP ${response.status}`, {
          details: { status: response.status, body: snippet(text) },
        });
      }

      let payload;
      try {
        payload = JSON.parse(text);
      } catch {
        payload = null;
      }
      if (!payload || typeof payload !== 'object') {
        throw new McpError(CODES.UPSTREAM_UNAVAILABLE, true, `上传接口返回非 JSON（HTTP ${response.status}）`, {
          details: { status: response.status, body: snippet(text) },
        });
      }

      const errcode = Number(payload.errcode ?? 0);
      if (errcode === 0) return { payload, requests };

      if ([40001, 42001, 41001].includes(errcode) && !tokenRetried) {
        this.tokens.invalidate(ctx.tenant.appId, token);
        tokenRetried = true;
        continue;
      }

      if ([-1, 45011].includes(errcode) && attempt < maxAttempts) {
        await sleep(backoffMs(attempt));
        continue;
      }

      throw mapWeChatError(errcode, payload.errmsg, operation);
    }
  }

  /**
   * multipart 上传：先从 fileUrl 拉取（经 SSRF 校验），再转发给微信。
   * 契约禁止 base64 走 JSON-RPC，所以只接受 https 预签名地址。
   */
  async upload(operation, fileUrl, fileField, extraQuery, ctx) {
    const { buffer, contentType, fileName } = await this.downloadRemote(
      fileUrl,
      { maxBytes: this.config.maxUploadBytes },
      ctx,
    );
    return this.uploadBuffer(operation, { buffer, contentType, fileName, fileField, extraQuery }, ctx);
  }

  /**
   * 本地文件 multipart 上传：经路径/大小/白名单/魔数校验后通过 uploadBuffer 发送。
   */
  async uploadLocal(operation, filePath, options = {}, ctx) {
    const local = readValidatedLocalFile(filePath, {
      maxBytes: options.maxBytes ?? this.config.maxUploadBytes,
      allowedDirs: options.allowedDirs ?? this.config.uploadDirs ?? [],
      allowedKinds: options.allowedKinds ?? ['image', 'video'],
    });
    return this.uploadBuffer(
      operation,
      {
        buffer: local.buffer,
        contentType: local.contentType,
        fileName: local.fileName,
        fileField: options.fileField || 'media',
        extraQuery: options.extraQuery,
      },
      ctx,
    );
  }
}

function stripJsonContentType(headers) {
  const clone = { ...headers };
  delete clone['Content-Type'];
  return clone;
}

function snippet(text) {
  const value = String(text ?? '');
  return value.length <= 400 ? value : `${value.slice(0, 400)}…`;
}
