'use strict';

import { TRANSPORT, normalizeTransport } from '../config.js';
import { createExtensionTransport } from './extension-transport.js';

export function createTransport({
  mode = TRANSPORT.mode,
  bridge = null,
  pageCooldownMs = TRANSPORT.pageCooldownMs,
  extensionTransport = null,
  playwrightTransport = null,
} = {}) {
  const normalizedMode = normalizeTransport(mode);
  const ext = extensionTransport || createExtensionTransport({ bridge, pageCooldownMs });
  let pw = playwrightTransport;

  async function getPlaywright() {
    if (!pw) {
      const mod = await import('./playwright-transport.js');
      pw = mod.createPlaywrightTransport();
    }
    return pw;
  }

  function isBridgeConnected() {
    return Boolean(bridge?.state?.().connected);
  }

  function effectiveMode() {
    if (normalizedMode === 'extension') return 'extension';
    if (normalizedMode === 'playwright') return 'playwright';
    return isBridgeConnected() ? 'extension' : 'playwright';
  }

  async function selectDriver() {
    if (normalizedMode === 'extension') return ext;
    if (normalizedMode === 'playwright') return getPlaywright();
    // auto: 仅在分发前检查一次 extension 是否在线；一旦选中 extension，绝不在 41001/50001 时静默降级 Playwright
    return isBridgeConnected() ? ext : getPlaywright();
  }

  return {
    mode: normalizedMode,
    effectiveMode,
    status: () => ({
      mode: normalizedMode,
      effectiveMode: effectiveMode(),
      extension: bridge ? bridge.state() : null,
    }),
    async searchProducts(args) {
      return (await selectDriver()).searchProducts(args);
    },
    async searchByImage(args) {
      return (await selectDriver()).searchByImage(args);
    },
    async getOffer(args) {
      return (await selectDriver()).getOffer(args);
    },
    async checkLogin(args) {
      return (await selectDriver()).checkLogin(args);
    },
    async login(args) {
      return (await selectDriver()).login(args);
    },
    async close() {
      await ext.close?.();
      await pw?.close?.();
    },
  };
}
