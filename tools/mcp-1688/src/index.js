#!/usr/bin/env node
'use strict';

/**
 * 1688 MCP 服务入口（MAF 规范版）：Streamable HTTP + 幂等账本 + 凭证隔离 + ego 扩展探针 WS 桥。
 *
 * 启动：
 *   MCP_HMAC_KEYS='{"keyId":"secret"}' node src/index.js
 *   Z1688_MODE=mock node src/index.js      # 离线 mock 模式（不加载 Playwright / 不启 WS 桥）
 *   Z1688_TRANSPORT=extension              # 默认：ego MV3 扩展探针（extension | playwright | auto）
 *
 * 端点：
 *   POST http://127.0.0.1:5207/mcp              JSON-RPC 2.0（需 MCP-HMAC 签名）
 *   GET  http://127.0.0.1:5207/healthz          轻量探活（免鉴权）
 *   POST http://127.0.0.1:5207/reload-extension 本机回环触发扩展重载
 *   WS   ws://127.0.0.1:5207/ws                 MV3 扩展长连接桥接
 */
import fs from 'node:fs';

import { createAdapters } from './adapters/index.js';
import { createBridge } from './bridge/ws-bridge.js';
import { AUTH, CREDENTIALS, DATA_DIR, HTTP, LEDGER, LIMITS, MOCK_MODE, TRANSPORT } from './config.js';
import { startHttpServer } from './http/server.js';
import { openLedger } from './ledger/db.js';
import { createCredentialRegistry } from './security/credentials.js';
import { createTransport } from './transport/index.js';
import { closeBrowser } from './browser.js';

const log = (...a) => console.error('[mcp-1688]', ...a);

let ledger = null;
let credentials = null;
let bridge = null;
let transport = null;
let httpServer = null;
let cleanupTimer = null;
let shuttingDown = false;

async function main() {
  fs.mkdirSync(DATA_DIR, { recursive: true });

  ledger = openLedger({ path: LEDGER.path, retentionDays: LEDGER.retentionDays });
  const removed = ledger.cleanup();
  if (removed > 0) log(`账本清理：删除 ${removed} 条超过 ${LEDGER.retentionDays} 天的历史操作`);

  credentials = createCredentialRegistry({
    encryptionKey: CREDENTIALS.encryptionKey,
    cacheFile: CREDENTIALS.cacheFile,
    ttlSec: CREDENTIALS.ttlSec,
  });
  const loadedCreds = credentials.load();
  if (loadedCreds > 0) log(`凭证缓存：从加密文件恢复 ${loadedCreds} 个店铺凭证`);

  if (!MOCK_MODE && TRANSPORT.mode !== 'playwright') {
    bridge = createBridge({
      wsPath: TRANSPORT.wsPath,
      helloTimeoutMs: TRANSPORT.helloTimeoutMs,
      heartbeatMs: TRANSPORT.heartbeatMs,
      idleTimeoutMs: TRANSPORT.idleTimeoutMs,
      maxFrameBytes: TRANSPORT.maxFrameBytes,
      defaultTimeoutMs: TRANSPORT.defaultTimeoutMs,
      pageCooldownMs: TRANSPORT.pageCooldownMs,
      logger: console,
    });
  }

  if (!MOCK_MODE) {
    transport = createTransport({
      mode: TRANSPORT.mode,
      bridge,
      pageCooldownMs: TRANSPORT.pageCooldownMs,
    });
  }

  const adapters = await createAdapters({ mock: MOCK_MODE, transport, bridge });
  httpServer = await startHttpServer({ adapters, ledger, credentials, bridge, transport });

  // 每 6 小时清理一次过期记录（unref，不阻止进程退出）
  cleanupTimer = setInterval(
    () => {
      try {
        const n = ledger.cleanup();
        if (n > 0) log(`账本例行清理：删除 ${n} 条过期记录`);
      } catch (e) {
        log('账本清理失败：', e?.message || e);
      }
    },
    6 * 60 * 60 * 1000,
  );
  cleanupTimer.unref?.();

  log(`ready · mode=${adapters.mode} · transport=${MOCK_MODE ? 'mock' : TRANSPORT.mode} · listen=${httpServer.url}`);
  log(`probe · GET http://${HTTP.host}:${HTTP.port}/healthz`);
  if (bridge) {
    log(`bridge · ws://${HTTP.host}:${HTTP.port}${TRANSPORT.wsPath} (extensionDir=${TRANSPORT.extensionDir})`);
  }
  log(`auth · ${Object.keys(AUTH.keys).length ? 'mcp-hmac/bearer（keyIds=' + Object.keys(AUTH.keys).join(',') + '）' : '本机开发模式·免鉴权'} · loopbackBypass=${AUTH.loopbackBypass ? 'on' : 'off'}`);
  log(`ledger · ${LEDGER.path}`);
  log(`limits · concurrency=${LIMITS.maxConcurrency} timeout=${LIMITS.toolTimeoutMs}ms retention=${LEDGER.retentionDays}d`);
  if (MOCK_MODE) log('mock 模式：全部上游调用走本地夹具，不会访问 1688');
  if (AUTH.devMode) log(`警告：${AUTH.warning}`);

  for (const sig of ['SIGINT', 'SIGTERM']) {
    process.on(sig, () => {
      shutdown(sig).catch((e) => {
        log('关闭失败：', e?.message || e);
        process.exit(1);
      });
    });
  }
}

async function shutdown(reason = 'manual') {
  if (shuttingDown) return;
  shuttingDown = true;
  log(`shutdown (${reason}) ...`);
  try {
    if (cleanupTimer) clearInterval(cleanupTimer);
    if (bridge) bridge.close();
    if (httpServer) await httpServer.close();
    if (transport) await transport.close?.();
    if (credentials) credentials.close();
    if (ledger) ledger.close();
    await closeBrowser();
  } catch (e) {
    log('清理阶段异常：', e?.message || e);
  }
  log('bye');
  process.exit(0);
}

main().catch((e) => {
  log('fatal:', e?.stack || e?.message || e);
  process.exit(1);
});
