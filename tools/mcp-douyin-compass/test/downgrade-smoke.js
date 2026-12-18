#!/usr/bin/env node
/**
 * 类目降级专项测试（方案 A：叶子选不中 → 自动降级到最近可选上级，并明确标注）
 *
 * 为什么单独测：真机复现「宠物服装」这种「API 是叶子、页面级联点不选中」的成本很高
 * （要登录罗盘 + 停在对应榜），但降级逻辑本身是纯决策，用 stub bridge 就能完整覆盖：
 *   - 可选中叶子：不降级，categoryFallback=null
 *   - 叶子选不中：自动降一级 → 成功，categoryFallback 标注 requestedId/usedId/droppedLevels
 *   - 降级缓存：同叶子第二次直接走降级路径，不再先试探叶子
 *   - 降到底仍失败：43010 且文案说明「无法选中」，不静默返回上级数据
 *   - 与类目无关的失败：不降级，原样报错（降级救不了，别浪费轮次）
 *
 * 运行：node test/downgrade-smoke.js
 */
'use strict';

const assert = require('assert');
const path = require('path');

const ROOT = path.join(__dirname, '..');
const compass = require(path.join(ROOT, 'server', 'compass.js'));
const RANK_FIXTURE = require(path.join(ROOT, 'test', 'fixtures', 'rank-total.json'));

let passed = 0;
const failures = [];
async function checkAsync(name, fn) {
  try { await fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}

// ------------------------------------------------------------- stub bridge
/**
 * 可编程桥接：记录每条指令，按「当前生效路径」决定切榜是否命中类目。
 * unselectable：页面级联里点得到、但页面只按上级发请求的层级 id 集合。
 */
let unselectable = new Set();
let failMode = null; // null | 'no-response' | 'hard-error'
let sent = [];

function reset() {
  unselectable = new Set();
  failMode = null;
  sent = [];
}

const bridge = {
  async send(action, params = {}) {
    sent.push({ action, params });
    switch (action) {
      case 'SET_RULES':
        return { ok: true };
      case 'SELECT_CATEGORY':
        // 模拟页面级联：path 里每一级都点得到（真实场景里 mismatch 发生在发请求阶段）
        return { ok: true, walked: (params.path || []).slice(), leafId: params.expectedCategoryId };
      case 'SWITCH_TAB_CAPTURE': {
        const leaf = String(params.expectedCategoryId || '');
        if (failMode === 'no-response') {
          return { ok: false, error: '切榜后未捕获到榜单响应（模拟无响应）' };
        }
        if (failMode === 'hard-error') {
          return { ok: false, error: '页面已跳转到登录页' };
        }
        if (leaf && unselectable.has(leaf)) {
          return {
            ok: false,
            categoryMismatch: true,
            switched: { ok: true },
            error: `切榜响应携带的是上级类目数据，不含目标类目 ${leaf}；已拒绝采信残留数据`
          };
        }
        return {
          ok: true,
          switched: { ok: true },
          categoryMatched: true,
          captured: {
            data: RANK_FIXTURE,
            meta: { url: `https://compass.jinritemai.com/x?category_id=${leaf}&page_no=1` }
          }
        };
      }
      case 'NEXT_PAGE_CAPTURE':
        return { ok: false, error: '测试不翻页' };
      case 'READ_PRICES':
        return {};
      case 'PAGE_FETCH':
        throw new Error('stub: PAGE_FETCH 不可用（测试走降级日期窗口）');
      case 'SWITCH_TAB':
        return { ok: true };
      default:
        return { ok: true };
    }
  }
};

compass.bind({ bridge });

/** 4 级路径：一级/二级/三级/叶子 */
const P = ['6', '6001', '600101', '1000003391'];
const PATH_STR = P.join('/');

(async () => {
  console.log('\n[类目降级专项]\n');

  await checkAsync('可选中叶子：不降级，categoryFallback=null', async () => {
    reset();
    const r = await compass.fetchProductRank({ rankType: 'rank_total', categoryId: PATH_STR, pages: 1 });
    assert.strictEqual(r.categoryFallback, null, '不该有降级信息');
    assert.deepStrictEqual(r.drive.path, P, '应使用原始完整路径');
    assert.strictEqual(r.drive.categoryMatched, true);
  });

  await checkAsync('叶子选不中：自动降一级并成功，标注 requestedId/usedId/droppedLevels', async () => {
    reset();
    unselectable = new Set([P[3]]); // 只有叶子选不中
    const r = await compass.fetchProductRank({ rankType: 'rank_total', categoryId: PATH_STR, pages: 1 });
    assert(r.categoryFallback, '必须返回 categoryFallback');
    assert.strictEqual(r.categoryFallback.requestedId, P[3], 'requestedId 应为所选叶子');
    assert.strictEqual(r.categoryFallback.usedId, P[2], 'usedId 应为上一级');
    assert.strictEqual(r.categoryFallback.droppedLevels, 1, '应降 1 级');
    assert.deepStrictEqual(r.drive.path, P.slice(0, 3), 'drive.path 应为降级后路径');
    assert(/降级/.test(r.drive.note), 'drive.note 应说明降级：' + r.drive.note);
    assert.strictEqual(r.categoryEffectiveId, P[2], 'categoryEffectiveId 应为实际使用类目');
  });

  await checkAsync('降级缓存生效：同叶子第二次不再试探原路径（省掉一次超时白等）', async () => {
    reset(); // 清空 sent，但保留进程内降级缓存
    const r = await compass.fetchProductRank({ rankType: 'rank_total', categoryId: PATH_STR, pages: 1 });
    assert(r.categoryFallback, '缓存命中仍应标注降级');
    const selectCalls = sent.filter((c) => c.action === 'SELECT_CATEGORY');
    assert.strictEqual(selectCalls.length, 1, '应只点一次类目（直接点降级路径）');
    assert.deepStrictEqual(selectCalls[0].params.path, P.slice(0, 3), '直接使用降级后路径');
    const switches = sent.filter((c) => c.action === 'SWITCH_TAB_CAPTURE');
    assert.strictEqual(switches.length, 1, '只需一次切榜（不再先试叶子）');
  });

  await checkAsync('连续多级不可选：逐级降级，最终成功并记录 drop 级数', async () => {
    reset();
    unselectable = new Set([P[3], P[2]]); // 叶子 + 上一级都选不中
    const r = await compass.fetchProductRank({ rate: 1, rankType: 'rank_total', categoryId: PATH_STR, pages: 1 });
    assert(r.categoryFallback, '应降级成功');
    assert.strictEqual(r.categoryFallback.usedId, P[1], '应降到二级');
    assert.strictEqual(r.categoryFallback.droppedLevels, 2, '应降 2 级');
    assert(Array.isArray(r.categoryFallback.trail) && r.categoryFallback.trail.length >= 2, '应记录降级轨迹');
  });

  await checkAsync('降到 minCategoryDepth 仍失败：43010 且文案说明「无法选中」', async () => {
    reset();
    const deep = ['7', '7001', '700101', '7001011'];
    // 三级全不可选：降到 minDepth=2（即 '7001'）仍然 mismatch → 必须明确报错，不能返回上级数据
    unselectable = new Set([deep[3], deep[2], deep[1]]);
    let err = null;
    try {
      await compass.fetchProductRank({ rankType: 'rank_total', categoryId: deep.join('/'), pages: 1 });
    } catch (e) { err = e; }
    assert(err, '应抛错');
    assert.strictEqual(err.code, 43010, '应归一化为业务拒绝 43010，实际 ' + err.code);
    assert(/无法选中/.test(err.message), '文案应说明无法选中：' + err.message);
  });

  await checkAsync('非类目原因失败（无响应）：不降级，原样报错', async () => {
    reset();
    failMode = 'no-response';
    let err = null;
    try {
      await compass.fetchProductRank({ rankType: 'rank_total', categoryId: ['8', '8001', '800101', '8001011'].join('/'), pages: 1 });
    } catch (e) { err = e; }
    assert(err, '应抛错');
    assert(!/无法选中/.test(err.message), '不该被误判成类目问题：' + err.message);
    const switches = sent.filter((c) => c.action === 'SWITCH_TAB_CAPTURE');
    assert.strictEqual(switches.length, 1, '不该重试降级（只切一次榜）');
  });

  await checkAsync('非类目原因失败（登录页）：不降级', async () => {
    reset();
    failMode = 'hard-error';
    let err = null;
    try {
      await compass.fetchProductRank({ rankType: 'rank_total', categoryId: ['9', '9001', '900101', '9001011'].join('/'), pages: 1 });
    } catch (e) { err = e; }
    assert(err, '应抛错');
    assert(!/无法选中/.test(err.message), '不该被误判成类目问题：' + err.message);
  });

  const total = passed + failures.length;
  console.log(`\n[downgrade-smoke] ${passed}/${total} 通过`);
  if (failures.length) {
    failures.forEach((f) => console.log(`  FAIL  ${f.name} :: ${f.error}`));
    process.exit(1);
  }
})();
