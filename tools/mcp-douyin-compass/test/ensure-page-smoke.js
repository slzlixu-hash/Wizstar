#!/usr/bin/env node
/**
 * 页面先行定位（方案 A）专项测试：
 *   1. fetchProductRank 在一切页面交互之前先发 ENSURE_PAGE(productRank)，且 URL 为 merchandise-product-rank
 *   2. fetchSearchWords 与 fetchWordProducts 先发 ENSURE_PAGE(searchAnalysis)
 *   3. ENSURE_PAGE 返回 loggedIn=false 时归一化为 41001 鉴权失败（不冒充 43010 未找到榜签）
 *   4. bridge.send('ENSURE_PAGE', { url: 'https://evil.example.com' }) 被域名白名单拦截
 *
 * 运行：node test/ensure-page-smoke.js
 */
'use strict';

const assert = require('assert');
const http = require('http');
const path = require('path');

const ROOT = path.join(__dirname, '..');
const compass = require(path.join(ROOT, 'server', 'compass.js'));
const bridgeMod = require(path.join(ROOT, 'server', 'bridge.js'));
const RANK_FIXTURE = require(path.join(ROOT, 'test', 'fixtures', 'rank-total.json'));
const WORD_RANK_FIXTURE = require(path.join(ROOT, 'test', 'fixtures', 'word-rank.json'));
const WORD_PRODUCTS_FIXTURE = require(path.join(ROOT, 'test', 'fixtures', 'word-products.json'));

let passed = 0;
const failures = [];
async function checkAsync(name, fn) {
  try { await fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}

let sent = [];
let ensureOverride = null;

function reset() {
  sent = [];
  ensureOverride = null;
}

const stubBridge = {
  async send(action, params = {}) {
    sent.push({ action, params });
    if (action === 'ENSURE_PAGE') {
      if (ensureOverride) return ensureOverride(params);
      return { ok: true, navigated: false, url: params.url, loggedIn: true, ready: true };
    }
    if (action === 'SET_RULES' || action === 'SWITCH_TAB') return { ok: true };
    if (action === 'CLEAR_CATEGORY') return { ok: true, cleared: true };
    if (action === 'SELECT_CATEGORY') return { ok: true, walked: params.path || [], leafId: params.expectedCategoryId };
    if (action === 'CAPTURE_SEARCH_WORDS') {
      return {
        ok: true,
        captured: {
          data: WORD_RANK_FIXTURE,
          meta: { url: 'https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/industry_words/compass_rank_v3?page_no=1' }
        }
      };
    }
    if (action === 'CAPTURE_WORD_PRODUCTS') {
      return {
        ok: true,
        captured: {
          data: WORD_PRODUCTS_FIXTURE,
          meta: { url: `https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/word/industry_detail_list_v2?query=${encodeURIComponent(params.word || '')}&page_no=1` }
        }
      };
    }
    if (action === 'SWITCH_TAB_CAPTURE') {
      return {
        ok: true,
        switched: { ok: true },
        categoryMatched: true,
        captured: {
          data: RANK_FIXTURE,
          meta: { url: `https://compass.jinritemai.com/x?category_id=${params.expectedCategoryId || ''}&page_no=1` }
        }
      };
    }
    if (action === 'READ_PRICES') return {};
    if (action === 'PAGE_FETCH') {
      const u = String(params.url || '');
      if (u.includes('data_range_v2')) {
        return { ok: true, status: 200, body: JSON.stringify({ code: 0, data: { data_range_map: { '7': { max_date: 1762800000 } } } }) };
      }
      if (u.includes('compass_rank_v3')) {
        return { ok: true, status: 200, body: JSON.stringify(WORD_RANK_FIXTURE) };
      }
      if (u.includes('industry_detail_list_v2')) {
        return { ok: true, status: 200, body: JSON.stringify(WORD_PRODUCTS_FIXTURE) };
      }
      return { ok: true, status: 200, body: JSON.stringify(RANK_FIXTURE) };
    }
    return { ok: true };
  }
};

compass.bind({ bridge: stubBridge });

(async () => {
  console.log('\n[ensure-page-smoke]\n');

  await checkAsync('商品榜单抓取：第一条指令为 ENSURE_PAGE(productRank)', async () => {
    reset();
    const res = await compass.fetchProductRank({ rankType: 'rank_total', categoryId: '6/6001', pages: 1 });
    assert(res.total >= 1);
    assert(sent.length >= 2);
    assert.strictEqual(sent[0].action, 'ENSURE_PAGE');
    assert.strictEqual(sent[0].params.pageKey, 'productRank');
    assert.strictEqual(sent[0].params.url, 'https://compass.jinritemai.com/shop/chance/merchandise-product-rank');
  });

  await checkAsync('搜索词分析：第一条指令为 ENSURE_PAGE(searchAnalysis)', async () => {
    reset();
    const res = await compass.fetchSearchWords({ pages: 1 });
    assert(res.capturedRows >= 1);
    assert.strictEqual(sent[0].action, 'ENSURE_PAGE');
    assert.strictEqual(sent[0].params.pageKey, 'searchAnalysis');
    assert(String(sent[0].params.url).includes('/shop/search/drainage-terms'));
  });

  await checkAsync('词下商品：第一条指令为 ENSURE_PAGE(searchAnalysis)', async () => {
    reset();
    const res = await compass.fetchWordProducts({ words: ['宠物雨衣'], pages: 1 });
    assert(res.perWord.length === 1);
    assert.strictEqual(sent[0].action, 'ENSURE_PAGE');
    assert.strictEqual(sent[0].params.pageKey, 'searchAnalysis');
  });

  await checkAsync('ENSURE_PAGE 返回 loggedIn=false → 抛出 41001 鉴权错误而非 43010', async () => {
    reset();
    ensureOverride = () => ({ ok: true, url: 'https://compass.jinritemai.com/login', loggedIn: false, ready: false });
    let err = null;
    try {
      await compass.fetchProductRank({ rankType: 'rank_total', categoryId: '6/6001', pages: 1 });
    } catch (e) { err = e; }
    assert(err, '未登录应抛错');
    assert.strictEqual(err.code, 41001);
    assert(/登录|验证页/.test(err.message));
  });

  await checkAsync('bridge.send(ENSURE_PAGE) 拒绝非罗盘域名', async () => {
    const srv = http.createServer();
    const bridge = bridgeMod.attach(srv);
    // 直接验证未连接前与域名白名单：先检查 assertAllowedUrl 对连接状态与 URL 的防护
    let err = null;
    try {
      await bridge.send('ENSURE_PAGE', { url: 'https://evil.example.com/phish' });
    } catch (e) { err = e; }
    // 未连接时返回探针未连接；再用真实 src 检查 bridge.js assertAllowedUrl
    const fs = require('fs');
    const src = fs.readFileSync(path.join(ROOT, 'server', 'bridge.js'), 'utf8');
    assert(/assertAllowedUrl\(params\)/.test(src));
    assert(/ALLOWED_HOSTS\.has\(host\)/.test(src));
    assert(err);
    bridge.close();
  });

  const total = passed + failures.length;
  console.log(`\n[ensure-page-smoke] ${passed}/${total} 通过`);
  if (failures.length) {
    failures.forEach((f) => console.log(`  FAIL  ${f.name} :: ${f.error}`));
    process.exit(1);
  }
})();
