/**
 * 工具注册表：元工具 3 个 + 语义工具 6 个 + 微信小店全量操作工具（Catalog 驱动）。
 * 工具名规则：shop.{module}.{englishName}，与 operation 的 id 一一对应。
 */

import { createOperationTool } from './generic.js';
import { createMetaTools } from './meta.js';
import { createSemanticTools } from './semantic.js';

export function createRegistry({
  config,
  wechat,
  catalog,
  ledger,
  tenants,
  tokens,
  client,
  startedAt,
  logger = console,
}) {
  const tools = [];

  // describe 需要完整清单，而清单最后一个才齐 → 用惰性 getter
  const meta = createMetaTools({
    config,
    wechat,
    catalog,
    ledger,
    tenants,
    tokens,
    startedAt,
    logger,
    getTools: () => tools,
  });
  tools.push(...meta);
  tools.push(...createSemanticTools({ catalog, client, ledger, config: wechat, logger }));

  const seen = new Set(tools.map((tool) => tool.name));
  let skipped = 0;
  for (const operation of catalog.operations) {
    const tool = createOperationTool(operation, client);
    if (seen.has(tool.name)) {
      skipped += 1;
      continue;
    }
    seen.add(tool.name);
    tools.push(tool);
  }

  if (skipped > 0) logger.warn?.(`有 ${skipped} 个操作因工具名重复被跳过`);

  const byName = new Map(tools.map((tool) => [tool.name, tool]));

  return {
    all: tools,
    count: tools.length,
    find(name) {
      return byName.get(name);
    },
  };
}
