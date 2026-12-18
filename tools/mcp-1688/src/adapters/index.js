'use strict';

/**
 * 适配器工厂：真实上游（extension / playwright / auto）与离线 mock 二选一。
 *
 * mock 模式下用动态 import 避开 playwright/browser 模块，保证测试与 CI
 * 不需要 Chrome、不会加载浏览器依赖。
 */
import { MOCK_MODE } from '../config.js';
import { createTransport } from '../transport/index.js';

/**
 * @param {{mock?: boolean, transport?: object, bridge?: object}} [opts]
 * @returns {Promise<object>} 适配器实例（见 adapters/mock.js 与 adapters/real.js 的方法集）
 */
export async function createAdapters({ mock = MOCK_MODE, transport = null, bridge = null } = {}) {
  if (mock) {
    const { createMockAdapter } = await import('./mock.js');
    return createMockAdapter();
  }
  const activeTransport = transport || createTransport({ bridge });
  const { createRealAdapter } = await import('./real.js');
  return createRealAdapter({ transport: activeTransport });
}
