/**
 * 元工具：meta.health / meta.describe / meta.list_operations。
 *
 * describe 让平台建 mcp_tool_catalog；list_operations 供对账 Job 按 operationId 反查（保留 ≥30 天）。
 */

import { usageOf } from '../envelope.js';

const EMPTY_SCHEMA = { type: 'object', properties: {}, additionalProperties: false };

export function createMetaTools({
  config,
  wechat,
  catalog,
  ledger,
  tenants,
  tokens,
  startedAt,
  getTools,
  logger = console,
}) {
  const uptime = () => Math.round((Date.now() - startedAt) / 1000);

  return [
    {
      name: 'meta.health',
      version: '1.0',
      title: '健康检查',
      description:
        '返回服务版本、运行时长与依赖状态（已登记租户数/已缓存 token 数、幂等账本、操作目录）。',
      category: 'meta',
      tier: 'meta',
      xRisk: 'read',
      mutating: false,
      timeoutMs: 5000,
      inputSchema: EMPTY_SCHEMA,
      async invoke() {
        const tokenStats = tokens.snapshot();
        const registered = tenants.count();
        const defaultConfigured = Boolean(wechat.appId && wechat.appSecret);
        const ready = registered > 0 || defaultConfigured;
        return {
          data: {
            status: ready ? 'ok' : 'degraded',
            version: config.version,
            buildSha: config.buildSha,
            uptimeSec: uptime(),
            deps: {
              tenants: {
                registered,
                withToken: tokenStats.withToken,
                defaultTenant: defaultConfigured,
                credentialTransport: 'header:X-Shop-Credential',
              },
              wechat: {
                baseUrl: wechat.baseUrl,
              },
              ledger: {
                records: ledger.count(),
                retentionDays: config.idempotencyRetentionDays,
                path: ledger.path,
              },
              catalog: {
                operations: catalog.operations.length,
                generatedAt: catalog.generatedAt,
              },
            },
          },
          usage: usageOf(0),
        };
      },
    },

    {
      name: 'meta.describe',
      version: '1.0',
      title: '服务自述',
      description:
        '返回服务版本、协议版本、schemaVersion、工具清单（name/version/async/timeoutMs/maxPayload）与 limits/mediaHosts。',
      category: 'meta',
      tier: 'meta',
      xRisk: 'read',
      mutating: false,
      timeoutMs: 5000,
      inputSchema: EMPTY_SCHEMA,
      async invoke() {
        const tools = getTools();
        return {
          data: {
            serviceVersion: config.version,
            supportedProtocolVersions: config.supportedProtocolVersions,
            schemaVersion: config.schemaVersion,
            multiTenant: true,
            credentialTransport: 'header:X-Shop-Credential',
            tools: tools.map((tool) => ({
              name: tool.name,
              version: tool.version,
              tier: tool.tier ?? (tool.category === 'meta' ? 'meta' : tool.category === 'semantic' ? 'semantic' : 'generic'),
              'x-risk': tool.xRisk ?? (tool.mutating ? 'write' : 'read'),
              async: Boolean(tool.isAsync),
              timeoutMs: tool.timeoutMs,
              maxPayload: config.maxPayloadBytes,
              mutating: Boolean(tool.mutating),
              docUrl: tool.docUrl ?? null,
            })),
            toolCount: tools.length,
            limits: {
              maxConcurrent: config.maxConcurrentCalls,
              qps: config.qps,
              maxFileBytes: config.maxPayloadBytes,
            },
            mediaHosts: config.mediaHosts,
          },
          usage: usageOf(0),
        };
      },
    },

    {
      name: 'meta.list_operations',
      version: '1.0',
      title: '操作账本查询（对账）',
      description:
        '按 operationId 列表或时间窗反查历史调用结果，供平台对账 / 孤儿产物认领。账本保留 ≥30 天。',
      category: 'meta',
      tier: 'meta',
      xRisk: 'read',
      mutating: false,
      timeoutMs: 10000,
      inputSchema: {
        type: 'object',
        properties: {
          operationIds: {
            type: 'array',
            items: { type: 'string' },
            description: '要反查的 operationId 列表（最多 200 个）',
          },
          shopId: {
            type: 'string',
            description: '只看某个店铺（AppID）的记录；不传表示全部租户',
          },
          since: {
            type: 'string',
            description: 'ISO8601 时间，只返回该时刻之后更新的记录，如 2026-10-27T00:00:00Z',
          },
          limit: { type: 'integer', minimum: 1, maximum: 500, description: '返回条数上限，默认 100' },
        },
        additionalProperties: false,
      },
      async invoke(args) {
        const operationIds = Array.isArray(args?.operationIds)
          ? [...new Set(args.operationIds.filter((id) => typeof id === 'string' && id.trim()))]
          : undefined;

        const shopKeys =
          typeof args?.shopId === 'string' && args.shopId.trim() ? [args.shopId.trim()] : undefined;

        let since;
        if (typeof args?.since === 'string' && args.since.trim()) {
          const parsed = new Date(args.since);
          if (!Number.isNaN(parsed.getTime())) since = parsed.toISOString();
        }

        const limit = Number.isFinite(Number(args?.limit)) ? Number(args.limit) : 100;
        const entries = ledger.list({ operationIds, shopKeys, since, limit });

        return {
          data: {
            items: entries.map((entry) => ({
              operationId: entry.operationId,
              shopKey: entry.shopKey,
              status: entry.status,
              tool: entry.tool,
              mutating: entry.mutating,
              result: safeParse(entry.response),
              updatedAt: entry.updatedAt,
            })),
            count: entries.length,
          },
          usage: usageOf(0),
        };
      },
    },
  ];
}

function safeParse(text) {
  if (!text) return null;
  try {
    return JSON.parse(text);
  } catch (error) {
    console.warn(`账本记录 JSON 解析失败：${error.message}`);
    return null;
  }
}
