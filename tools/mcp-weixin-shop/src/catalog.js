/**
 * 操作目录：由 docgen/build_operations.py 从官方文档生成，运行时一次性加载。
 *
 * 288 个接口全部来自 Catalog/operations.json，不手写。文档变更后重跑生成脚本即可。
 */

import { readFileSync } from 'node:fs';

/** 工具名规则：shop.{module}.{接口英文名} */
export const toolNameOf = (operation) => `shop.${operation.module}.${operation.englishName}`;

export function loadCatalog(filePath) {
  const parsed = JSON.parse(readFileSync(filePath, 'utf8'));
  const operations = (parsed.operations || []).filter(
    (op) => op && op.englishName && op.path,
  );

  const byEnglishName = new Map();
  const byId = new Map();
  for (const op of operations) {
    if (!byEnglishName.has(op.englishName)) byEnglishName.set(op.englishName, op);
    if (!byId.has(op.id)) byId.set(op.id, op);
  }

  return {
    generatedAt: parsed.generatedAt || 'unknown',
    source: parsed.source || '',
    operations,
    get(englishName) {
      return byEnglishName.get(englishName);
    },
    require(englishName) {
      const op = byEnglishName.get(englishName);
      if (!op) throw new Error(`操作目录中缺少接口定义：${englishName}`);
      return op;
    },
    byId(id) {
      return byId.get(id);
    },
    /** 统计：模块 → 接口数 */
    moduleStats() {
      const stats = new Map();
      for (const op of operations) {
        const top = op.module.split('.')[0];
        stats.set(top, (stats.get(top) || 0) + 1);
      }
      return stats;
    },
  };
}
