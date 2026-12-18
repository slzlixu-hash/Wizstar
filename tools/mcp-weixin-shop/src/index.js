#!/usr/bin/env node
/**
 * mcp-weixin-shop 入口。
 *
 * 零依赖：node:http + node:sqlite + node:crypto，Node ≥22.5 直接 `node src/index.js` 就能跑。
 * 同时导出 createApp(env) 与 startServer(env) 供集成测试进程内启动。
 */

import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { assertCatalogExists, loadConfig } from './config.js';
import { loadCatalog } from './catalog.js';
import { Ledger } from './ledger.js';
import { TenantStore } from './tenants.js';
import { HmacAuthenticator } from './security/hmac.js';
import { TokenProvider } from './wechat/token.js';
import { ShopClient } from './wechat/client.js';
import { ToolExecutor } from './tools/executor.js';
import { createRegistry } from './tools/registry.js';
import { McpHandler } from './mcp/handler.js';
import { createHttpServer, writeJson } from './http/server.js';

const defaultLogger = {
  info: (msg) => console.log(`${new Date().toISOString()} INFO  ${msg}`),
  warn: (msg, err) => console.warn(`${new Date().toISOString()} WARN  ${msg}`, err ?? ''),
  error: (msg, err) => console.error(`${new Date().toISOString()} ERROR ${msg}`, err ?? ''),
};

export function createApp(env = process.env, { logger = defaultLogger } = {}) {
  const startedAt = Date.now();
  const config = loadConfig(env);
  assertCatalogExists(config);

  const catalog = loadCatalog(config.shop.catalogPath);
  const ledger = new Ledger(config.shop.dataDir);
  const tokens = new TokenProvider(config.wechat, logger);
  const tenants = new TenantStore({
    dataDir: config.shop.dataDir,
    passphrase: config.shop.tenantKey,
    logger,
    onSecretRotated: (appId) => tokens.invalidateAll(appId),
  });
  const client = new ShopClient({ config: config.wechat, tokens, logger });

  // 环境变量里的单店配置作为"默认租户"，不传凭证时兜底（兼容单店部署与现有冒烟）
  const defaultTenant =
    config.wechat.appId && config.wechat.appSecret
      ? { appId: config.wechat.appId, appSecret: config.wechat.appSecret }
      : null;

  const registry = createRegistry({
    config: config.shop,
    wechat: config.wechat,
    catalog,
    ledger,
    tenants,
    tokens,
    client,
    startedAt,
    logger,
  });

  const executor = new ToolExecutor({
    ledger,
    tenants,
    config: config.shop,
    defaultTenant,
    logger,
  });
  const handler = new McpHandler({ registry, executor, config: config.shop, logger });
  const authenticator = new HmacAuthenticator(config.auth, logger);

  const health = (req, res) => {
    const registered = tenants.count();
    const tokenStats = tokens.snapshot();

    let records;
    let status;
    try {
      records = ledger.count();
      status = registered > 0 || defaultTenant ? 'ok' : 'degraded';
    } catch (err) {
      records = -1;
      status = 'down';
      logger.error('健康检查读取账本失败', err);
    }

    writeJson(
      res,
      status === 'down' ? 503 : 200,
      {
        status,
        version: config.shop.version,
        buildSha: config.shop.buildSha,
        uptimeSec: Math.round((Date.now() - startedAt) / 1000),
        deps: {
          tenants: {
            registered,
            withToken: tokenStats.withToken,
            defaultTenant: Boolean(defaultTenant),
          },
          ledger: {
            records,
            retentionDays: config.shop.idempotencyRetentionDays,
          },
          catalog: {
            operations: catalog.operations.length,
            generatedAt: catalog.generatedAt,
          },
        },
      },
      undefined,
    );
  };

  const server = createHttpServer({ config, authenticator, handler, health, logger });

  let closed = false;
  const close = () => {
    if (closed) return Promise.resolve();
    closed = true;
    return new Promise((resolve) => {
      if (!server.listening) {
        ledger.close();
        tenants.close();
        resolve();
        return;
      }
      server.close(() => {
        ledger.close();
        tenants.close();
        resolve();
      });
    });
  };

  return {
    config,
    catalog,
    ledger,
    tokens,
    tenants,
    client,
    defaultTenant,
    registry,
    executor,
    handler,
    authenticator,
    health,
    server,
    logger,
    close,
  };
}

export async function startServer(env = process.env, options = {}) {
  const app = createApp(env, options);
  const { server, config, ledger, logger, defaultTenant, tenants, registry, catalog } = app;

  await new Promise((resolve, reject) => {
    const onError = (err) => {
      server.off('listening', onListening);
      reject(err);
    };
    const onListening = () => {
      server.off('error', onError);
      resolve();
    };
    server.once('error', onError);
    server.once('listening', onListening);
    server.listen(config.listen.port, config.listen.host);
  });

  const address = server.address();
  const actualPort = typeof address === 'object' && address ? address.port : config.listen.port;

  logger.info?.(
    `${config.shop.serviceName} v${config.shop.version} 已就绪：${registry.count} 个工具` +
      `（微信接口 ${catalog.operations.length}，元/语义 ${registry.count - catalog.operations.length}），` +
      `监听 http://${config.listen.host}:${actualPort}`,
  );
  logger.info?.(
    `多租户：已登记 ${tenants.count()} 个店铺` +
      (defaultTenant ? `，默认租户 ${config.wechat.appId.slice(0, 4)}…` : '，未配置默认租户'),
  );
  if (!config.auth.enabled) {
    logger.warn?.('HMAC 鉴权已关闭（WXSHOP_AUTH_DISABLED=true），仅限本地联调');
  }

  // 幂等账本过期清理：每 6 小时
  const purgeTimer = setInterval(
    () => {
      try {
        const removed = ledger.purge();
        if (removed > 0) {
          logger.info?.(`幂等账本清理完成：${removed} 条过期记录（保留 ${config.shop.idempotencyRetentionDays} 天）`);
        }
      } catch (err) {
        logger.error?.('幂等账本清理失败', err);
      }
    },
    6 * 3600 * 1000,
  );
  purgeTimer.unref();

  const close = async () => {
    clearInterval(purgeTimer);
    await app.close();
  };

  return {
    ...app,
    address,
    close,
  };
}

const isMain =
  Boolean(process.argv[1]) &&
  path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);

if (isMain) {
  startServer(process.env)
    .then((running) => {
      const shutdown = (signal) => {
        running.logger.info?.(`收到 ${signal}，关闭中…`);
        running.close().then(() => process.exit(0));
        setTimeout(() => process.exit(0), 5000).unref();
      };
      process.on('SIGINT', () => shutdown('SIGINT'));
      process.on('SIGTERM', () => shutdown('SIGTERM'));
    })
    .catch((err) => {
      defaultLogger.error('服务启动失败', err);
      process.exit(1);
    });
}
