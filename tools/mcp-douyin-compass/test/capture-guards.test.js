#!/usr/bin/env node
/**
 * content.js 捕获判定纯函数单测（不启动服务、不依赖浏览器）
 *
 * 关键：直接从扩展实际运行的 content.js 源码里提取 getPath / rowsAt / urlHasCategory
 * 三个函数，用 vm 加载后测试——测的是真实源码本身，而非复制品，避免两处逻辑漂移。
 * 覆盖上轮 9 榜测试遗留的两个根因：
 *   1. 通用取数：总榜 data_result / 商品卡榜 card_list / 搜索榜 module_data 都能取到数组；
 *   2. 类目一致性：响应 url 含目标叶子 id 才通过，只带上级 id 的残留被拒。
 *
 * 运行：node tools/mcp-douyin-compass/test/capture-guards.test.js
 */
'use strict';

const assert = require('assert');
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const CONTENT = path.join(__dirname, '..', 'extension-mv3', 'content.js');
const INJECT = path.join(__dirname, '..', 'extension-mv3', 'inject.js');
const source = fs.readFileSync(CONTENT, 'utf8');
const injectSource = fs.readFileSync(INJECT, 'utf8');

/**
 * 从源码里按函数名提取一个完整函数声明（靠大括号配平，简单可靠）。
 */
function extractFunction(name, src = source) {
  const start = src.indexOf(`function ${name}(`);
  assert(start >= 0, `源码未找到函数 ${name}`);
  const bodyStart = src.indexOf('{', start);
  let depth = 0;
  for (let i = bodyStart; i < src.length; i++) {
    const ch = src[i];
    if (ch === '{') depth++;
    else if (ch === '}') {
      depth--;
      if (depth === 0) {
        return src.slice(start, i + 1);
      }
    }
  }
  throw new Error(`函数 ${name} 大括号未配平`);
}

const snippets = ['getPath', 'rowsAt', 'urlHasCategory', 'isPaginationButtonDisabled', 'findPaginationNextButton']
  .map((n) => extractFunction(n))
  .join('\n');
let mockDocument = null;
const sandbox = {
  URL,
  console,
  get document() { return mockDocument; }
};
vm.createContext(sandbox);
vm.runInContext(
  snippets + '\nthis.__api = { getPath, rowsAt, urlHasCategory, isPaginationButtonDisabled, findPaginationNextButton };',
  sandbox
);
const {
  getPath,
  rowsAt,
  urlHasCategory,
  isPaginationButtonDisabled,
  findPaginationNextButton
} = sandbox.__api;

// inject.js 的 toHref / applyQuery 也取真实源码，验证只改筛选键、不动签名参数
const injectSnippets = ['toHref', 'applyQuery'].map((n) => extractFunction(n, injectSource)).join('\n');
const injectSandbox = {
  URL, console,
  location: { href: 'https://compass.jinritemai.com/shop/chance/product-rank' }
};
vm.createContext(injectSandbox);
vm.runInContext(injectSnippets + '\nthis.__api = { toHref, applyQuery };', injectSandbox);
const { applyQuery } = injectSandbox.__api;

let passed = 0;
const failures = [];
function check(name, fn) {
  try { fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}

console.log('\n[capture-guards.test]\n');

check('getPath 按点分路径取值，缺路径返回 undefined', () => {
  const o = { data: { module: { list: [1, 2] } } };
  assert.deepStrictEqual(getPath(o, 'data.module.list'), [1, 2]);
  assert.strictEqual(getPath(o, 'data.missing.x'), undefined);
  assert.strictEqual(getPath(o, ''), undefined);
});

check('rowsAt 通用取数：总榜 data.data_result', () => {
  const data = { st: 0, data: { data_result: [{ id: 'a' }] } };
  assert.deepStrictEqual(rowsAt(data, ['data.data_result']), [{ id: 'a' }]);
});

check('rowsAt 通用取数：商品卡榜 data.card_list', () => {
  const data = { st: 0, data: { card_list: [{ id: 'c' }] } };
  assert.deepStrictEqual(rowsAt(data, ['data.card_list']), [{ id: 'c' }]);
});

check('rowsAt 通用取数：搜索榜/退款榜深层 module_data 路径', () => {
  const data = {
    st: 0,
    data: {
      module_data: {
        search_product_rank: { compass_general_table_value: { data: [{ word: '油污' }] } }
      }
    }
  };
  const paths = ['data.module_data.search_product_rank.compass_general_table_value.data'];
  assert.deepStrictEqual(rowsAt(data, paths), [{ word: '油污' }]);
});

check('rowsAt 多候选路径按序命中第一个非空数组', () => {
  const data = { data: { list: [], product_list: [{ id: 'p' }] } };
  const paths = ['data.data_result', 'data.list', 'data.product_list'];
  assert.deepStrictEqual(rowsAt(data, paths), [{ id: 'p' }]);
});

check('rowsAt 全空返回空数组（保留 total=0 语义），无数组字段才返回 null', () => {
  assert.deepStrictEqual(rowsAt({ data: { data_result: [] } }, ['data.data_result']), []);
  assert.strictEqual(rowsAt({}, ['data.data_result']), null);
});

check('urlHasCategory：级联路径含目标叶子 id 通过', () => {
  const url = 'https://compass.jinritemai.com/compass_api/shop/product/product_rank/market_hot_sale'
    + '?category_id=5__RC_CASCADER_SPLIT__1000004647__1000004673&page_no=2';
  assert.strictEqual(urlHasCategory(url, '1000004673'), true);
});

check('urlHasCategory：只带上级类目 id 的残留被拒绝', () => {
  const url = 'https://compass.jinritemai.com/compass_api/shop/product/product_rank/video_bring_good'
    + '?category_id=5__RC_CASCADER_SPLIT__1000004649';
  assert.strictEqual(urlHasCategory(url, '1000004673'), false);
});

check('urlHasCategory：目标 id 出现在非首个类目参数也通过', () => {
  const url = 'https://compass.jinritemai.com/api?industry_id=5&cate_id=1000004673';
  assert.strictEqual(urlHasCategory(url, '1000004673'), true);
});

check('urlHasCategory：叶子 id 为空时跳过校验（向后兼容）', () => {
  assert.strictEqual(urlHasCategory('https://x.test/api?category_id=123', ''), true);
  assert.strictEqual(urlHasCategory('https://x.test/api?category_id=123', null), true);
});

check('urlHasCategory：逗号拼接的 category_id 含叶子 id 同样通过（参数注入口径）', () => {
  const url = 'https://compass.jinritemai.com/compass_api/shop/mall/product_rank/search'
    + '?industry_id=5&category_id=1000004647%2C1000004649%2C1000004673';
  assert.strictEqual(urlHasCategory(url, '1000004673'), true);
  assert.strictEqual(urlHasCategory(url, '9999999999'), false);
});

check('applyQuery：覆盖筛选参数但完整保留页面签名参数', () => {
  const original = 'https://compass.jinritemai.com/compass_api/shop/mall/product_rank/search'
    + '?category_id=old&verifyFp=verify_abc&msToken=token_xyz&a_bogus=bogus_123';
  const rewritten = new URL(applyQuery(original, {
    industry_id: '5',
    category_id: '1000004647,1000004649,1000004673',
    begin_date: '2026/11/01 00:00:00'
  }));
  assert.strictEqual(rewritten.searchParams.get('industry_id'), '5');
  assert.strictEqual(rewritten.searchParams.get('category_id'), '1000004647,1000004649,1000004673');
  assert.strictEqual(rewritten.searchParams.get('verifyFp'), 'verify_abc');
  assert.strictEqual(rewritten.searchParams.get('msToken'), 'token_xyz');
  assert.strictEqual(rewritten.searchParams.get('a_bogus'), 'bogus_123');
});

check('inject hook 必须是原型级链式 hook，不破坏罗盘 a_bogus 签名', () => {
  // 根因：实例覆盖 open/send + writable:false 锁 window 会遮蔽罗盘 SDK 的 a_bogus 注入链 → st=11001。
  assert(/XHRProto\.open\s*=/.test(injectSource), 'XHR open 未挂到 prototype');
  assert(/XHRProto\.send\s*=/.test(injectSource), 'XHR send 未挂到 prototype');
  assert(/baseOpen\.call\(this/.test(injectSource), 'open 未链式调用 base 函数');
  assert(/baseSend\.call\(this/.test(injectSource), 'send 未链式调用 base 函数');
  assert(/setInterval/.test(injectSource), '缺 SDK 覆盖守护定时器（SDK 后期加载会覆盖 hook）');
  assert.strictEqual(/PatchedXHR/.test(injectSource), false, '仍存在实例级 PatchedXHR 包装');
  // 只查代码（剥离注释行），避免注释里提到 writable:false 造成误报
  const codeOnly = injectSource.split('\n').filter(l => !/^\s*(\/\/|\*|\/\*)/.test(l)).join('\n');
  assert.strictEqual(/writable:\s*false/.test(codeOnly), false, '仍有 writable:false 锁死（会破坏 SDK hook）');
  assert.strictEqual(/Object\.defineProperty\(\s*window/.test(codeOnly), false, '仍用 defineProperty 锁 window');
  // open 内不得改 URL：改写会让 SDK 基于原始 URL 算的 a_bogus 失配
  const openBlock = injectSource.slice(injectSource.indexOf('XHRProto.open ='), injectSource.indexOf('XHRProto.send ='));
  assert.strictEqual(/applyQuery/.test(openBlock), false, 'open 内不得调用 applyQuery 改写 URL');
});

check('观星树按榜裁剪矩阵：每个榜的 injectParams 只含其允许的筛选项', () => {
  const selectors = JSON.parse(fs.readFileSync(
    path.join(__dirname, '..', 'server', 'selectors.json'), 'utf8'
  ));
  const ALL = ['industry_id', 'category_id', 'begin_date', 'end_date'];
  const byRank = new Map(selectors.rankRules.map((r) => [r.rankType, r]));
  assert.strictEqual(byRank.size, 9, '应有 9 个榜单规则');
  for (const rule of selectors.rankRules) {
    assert(Array.isArray(rule.injectParams), `${rule.rankType} 缺 injectParams 声明`);
    for (const key of rule.injectParams) {
      assert(ALL.includes(key), `${rule.rankType} 注入了未知键 ${key}`);
    }
  }
  // 观星树矩阵：退款榜与实时榜不吃行业类目
  assert.strictEqual(byRank.get('退后购买榜').injectParams.includes('category_id'), false);
  assert.strictEqual(byRank.get('同行低退榜').injectParams.includes('category_id'), false);
  // 主榜（历史真机成功榜）保留类目注入
  for (const name of ['总榜', '搜索榜', '直播榜', '商品卡榜', '达人带货榜', '短视频榜']) {
    assert(byRank.get(name).injectParams.includes('category_id'), `${name} 应保留类目注入`);
  }
});

check('诊断回显只记录 URL 路径与参数键名，不含签名值', () => {
  assert(/function noteCapture\(/.test(source), 'content.js 缺 noteCapture');
  assert(/captureDiagnostics\(/.test(source), 'content.js 缺 captureDiagnostics');
  assert(/urlPath\s*=\s*u\.pathname/.test(source), '诊断未做 URL 路径脱敏');
  assert(/queryKeys:\s*keys/.test(source), '诊断未记录参数键名');
  assert.strictEqual(/post\([^)]*diagnostics/.test(source), false, '诊断不得直接 post 回传');
});

function makePagerDoc({ prevDisabled = false, nextDisabled = false, nextLiDisabled = false, explicitClasses = true }) {
  const prevLi = { className: prevDisabled ? 'aurora-pagination-prev aurora-pagination-disabled' : 'aurora-pagination-prev' };
  const nextLi = {
    className: nextLiDisabled
      ? 'aurora-pagination-next aurora-pagination-disabled'
      : 'aurora-pagination-next'
  };
  const makeBtn = (id, disabled, li, extraCls = '') => ({
    id,
    disabled,
    className: `aurora-pagination-item-link ${extraCls}`.trim(),
    getAttribute(attr) {
      if (attr === 'aria-disabled' && li && li.className.includes('disabled')) return 'true';
      return null;
    },
    closest(sel) {
      if (!li) return null;
      const tokens = sel.split(',').map((s) => s.trim());
      for (const t of tokens) {
        if (t === '.aurora-pagination-prev' && li.className.includes('aurora-pagination-prev')) return li;
        if (t === '.aurora-pagination-next' && li.className.includes('aurora-pagination-next')) return li;
        if (t === '.aurora-pagination-disabled' && li.className.includes('aurora-pagination-disabled')) return li;
        if (t === '[class*="pagination-disabled"]' && li.className.includes('pagination-disabled')) return li;
        if (t === '[class*="pagination-prev"]' && li.className.includes('pagination-prev')) return li;
        if (t === '[class*="pagination-next"]' && li.className.includes('pagination-next')) return li;
      }
      return null;
    }
  });
  const prevBtn = makeBtn('prev', prevDisabled, explicitClasses ? prevLi : null);
  const nextBtn = makeBtn('next', nextDisabled, explicitClasses ? nextLi : null);
  return {
    prevBtn,
    nextBtn,
    doc: {
      querySelector(sel) {
        if (explicitClasses && sel === '.aurora-pagination-next button') return nextBtn;
        return null;
      },
      querySelectorAll(sel) {
        if (sel.includes('aurora-pagination-item-link')) return [prevBtn, nextBtn];
        return [];
      }
    }
  };
}

check('翻页守卫：第 1 页 Prev 禁用、Next 可用 → 选中 Next 且可用', () => {
  const { doc, nextBtn } = makePagerDoc({ prevDisabled: true, nextDisabled: false });
  mockDocument = doc;
  const picked = findPaginationNextButton({});
  assert.strictEqual(picked, nextBtn);
  assert.strictEqual(isPaginationButtonDisabled(picked), false);
});

check('翻页守卫：末页 Prev 可用、Next button.disabled=true → 不得退回点击 Prev', () => {
  const { doc, nextBtn } = makePagerDoc({ prevDisabled: false, nextDisabled: true });
  mockDocument = doc;
  const picked = findPaginationNextButton({});
  assert.strictEqual(picked, nextBtn);
  assert.strictEqual(isPaginationButtonDisabled(picked), true);
});

check('翻页守卫：末页 Next 父 li 带 aurora-pagination-disabled → 识别为已禁用', () => {
  const { doc, nextBtn } = makePagerDoc({ prevDisabled: false, nextDisabled: false, nextLiDisabled: true });
  mockDocument = doc;
  const picked = findPaginationNextButton({});
  assert.strictEqual(picked, nextBtn);
  assert.strictEqual(isPaginationButtonDisabled(picked), true);
});

check('翻页守卫：无 -prev/-next 包装类名时仍按末位取 Next，末页禁用不误点 Prev', () => {
  const { doc, nextBtn } = makePagerDoc({ prevDisabled: false, nextDisabled: true, explicitClasses: false });
  mockDocument = doc;
  const picked = findPaginationNextButton({});
  assert.strictEqual(picked, nextBtn);
  assert.strictEqual(isPaginationButtonDisabled(picked), true);
});

check('nextPageCapture 内含 EMPTY_GRACE_MS 提前收网（避免空页干等 35s）', () => {
  const block = source.slice(source.indexOf('async function nextPageCapture('), source.indexOf('// ----') > 0 ? undefined : source.length);
  assert(/EMPTY_GRACE_MS\s*=/.test(block), 'nextPageCapture 缺 EMPTY_GRACE_MS');
  assert(/Promise\.race\(\[captureP,\s*emptyP\]\)/.test(block), 'nextPageCapture 缺 Promise.race');
});

console.log(`\n[capture-guards.test] ${passed} passed, ${failures.length} failed`);
if (failures.length) {
  for (const f of failures) console.error(`  - ${f.name}: ${f.error}`);
  process.exitCode = 1;
}
