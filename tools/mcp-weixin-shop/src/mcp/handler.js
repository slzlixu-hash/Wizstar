/**
 * MCP Streamable HTTP 的 JSON-RPC 分发（协议版本 2025-06-18 / 2025-03-26）。
 *
 * 只实现平台真正用到的子集：initialize / tools.list / tools.call / ping。
 * 会话不持久化：任何工具都能在无会话的情况下完成（契约 B.1）。
 */

import { randomUUID } from 'node:crypto';
import { failure } from '../envelope.js';
import { McpError } from '../errors.js';

const JSONRPC = {
  PARSE_ERROR: -32700,
  INVALID_REQUEST: -32600,
  METHOD_NOT_FOUND: -32601,
  INVALID_PARAMS: -32602,
  INTERNAL_ERROR: -32603,
  UNSUPPORTED_PROTOCOL_VERSION: 40002,
};

export const SESSION_HEADER = 'Mcp-Session-Id';
export const PROTOCOL_HEADER = 'MCP-Protocol-Version';

export class McpHandler {
  constructor({ registry, executor, config, logger = console }) {
    this.registry = registry;
    this.executor = executor;
    this.config = config;
    this.logger = logger;
  }

  /**
   * @returns {Promise<object|null>} null 表示通知，不回包
   */
  async handle(request, ctx, reply) {
    const hasId = Object.prototype.hasOwnProperty.call(request ?? {}, 'id');
    const id = hasId ? request.id : null;

    if (request?.jsonrpc !== '2.0') {
      return error(id, JSONRPC.INVALID_REQUEST, 'jsonrpc 必须为 2.0');
    }

    const method = request.method;
    if (typeof method !== 'string' || !method) {
      return error(id, JSONRPC.INVALID_REQUEST, '缺少 method');
    }

    const params = request.params && typeof request.params === 'object' ? request.params : {};

    if (
      hasId &&
      method !== 'initialize' &&
      reply.declaredProtocolVersion &&
      !this.config.supportedProtocolVersions.includes(reply.declaredProtocolVersion)
    ) {
      return error(
        id,
        JSONRPC.UNSUPPORTED_PROTOCOL_VERSION,
        `服务端不支持协议版本 ${reply.declaredProtocolVersion}`,
        { supported: this.config.supportedProtocolVersions },
      );
    }

    switch (method) {
      case 'initialize':
        return this.initialize(id, params, reply);

      case 'notifications/initialized':
      case 'notifications/cancelled':
      case 'notifications/roots/list_changed':
        return null;

      case 'ping':
        return hasId ? ok(id, {}) : null;

      case 'tools/list':
        return hasId ? ok(id, this.buildToolList(ctx)) : null;

      case 'tools/call':
        return hasId ? await this.callTool(id, params, ctx) : null;

      case 'resources/list':
        return hasId ? ok(id, { resources: [] }) : null;

      case 'prompts/list':
        return hasId ? ok(id, { prompts: [] }) : null;

      case 'logging/setLevel':
        return hasId ? ok(id, {}) : null;

      default:
        return error(id, JSONRPC.METHOD_NOT_FOUND, `未知方法：${method}`);
    }
  }

  initialize(id, params, reply) {
    const supported = this.config.supportedProtocolVersions;
    const requested = typeof params?.protocolVersion === 'string' ? params.protocolVersion : null;

    let negotiated;
    if (!requested) {
      negotiated = supported[0];
    } else if (supported.includes(requested)) {
      negotiated = requested;
    } else {
      this.logger.warn?.(`客户端协议版本不受支持：${requested}`);
      return error(id, JSONRPC.UNSUPPORTED_PROTOCOL_VERSION, `不支持的 MCP 协议版本：${requested}`, {
        supported,
      });
    }

    reply.setHeader(PROTOCOL_HEADER, negotiated);
    reply.setHeader(SESSION_HEADER, randomUUID().replace(/-/g, ''));

    return ok(id, {
      protocolVersion: negotiated,
      capabilities: {
        tools: { listChanged: false },
        logging: {},
      },
      serverInfo: {
        name: this.config.serviceName,
        title: this.config.title,
        version: this.config.version,
      },
      instructions:
        '微信小店（商家自研模式）MCP 服务。写操作必须携带 operationId 幂等键；' +
        '所有工具返回统一信封 {success,data,usage,error,server,traceId}。' +
        '工具命名：shop.{module}.{接口英文名}，元工具为 meta.health / meta.describe / meta.list_operations。',
    });
  }

  buildToolList(ctx) {
    const includeGeneric = ctx?.includeGeneric === true;
    return {
      tools: this.registry.all
        .filter((tool) => tool.tier !== 'generic' || includeGeneric)
        .map((tool) => {
          const risk = tool.xRisk ?? (tool.mutating ? 'write' : 'read');
          const tier = tool.tier ?? (tool.category === 'meta' ? 'meta' : tool.category === 'semantic' ? 'semantic' : 'generic');
          const node = {
            name: tool.name,
            title: tool.title,
            description: tool.description,
            inputSchema: { ...tool.inputSchema, 'x-risk': risk },
            'x-risk': risk,
            version: tool.version,
            annotations: {
              readOnlyHint: risk === 'read',
              destructiveHint: risk === 'irreversible',
              idempotentHint: true,
            },
            _meta: {
              ...(tool.docUrl ? { docUrl: tool.docUrl } : {}),
              ...(tool.category ? { category: tool.category } : {}),
              ...(tool.moduleCn ? { moduleCn: tool.moduleCn } : {}),
              'x-risk': risk,
              tier,
            },
          };
          if (tool.outputSchema) node.outputSchema = tool.outputSchema;
          return node;
        }),
    };
  }

  async callTool(id, params, ctx) {
    const name = params?.name;
    const tool = this.registry.find(name);
    if (!tool) {
      return error(id, JSONRPC.INVALID_PARAMS, `未知工具：${name}`);
    }

    const args = params?.arguments && typeof params.arguments === 'object' ? params.arguments : {};

    let envelope;
    try {
      envelope = await this.executor.execute(tool, args, ctx);
    } catch (err) {
      if (err instanceof McpError) {
        envelope = failure({
          error: err,
          traceId: ctx.traceId,
          service: { name: this.config.serviceName, version: this.config.version },
          toolVersion: tool.version,
          elapsedMs: 0,
        });
      } else {
        this.logger.error?.(`工具调用未捕获异常 tool=${name}`, err);
        envelope = failure({
          error: new McpError('50001', false, `${name} 执行异常：${err?.message ?? err}`, { cause: err }),
          traceId: ctx.traceId,
          service: { name: this.config.serviceName, version: this.config.version },
          toolVersion: tool.version,
          elapsedMs: 0,
        });
      }
    }

    return ok(id, {
      content: [{ type: 'text', text: JSON.stringify(envelope) }],
      structuredContent: envelope,
      isError: envelope.success !== true,
    });
  }
}

function ok(id, result) {
  return { jsonrpc: '2.0', id, result };
}

export function error(id, code, message, data) {
  const payload = { code, message };
  if (data !== undefined) payload.data = data;
  return { jsonrpc: '2.0', id, error: payload };
}
