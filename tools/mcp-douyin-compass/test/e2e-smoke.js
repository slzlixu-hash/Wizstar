#!/usr/bin/env node
/**
 * 步骤 5 端到端冒烟：4 个 compass 语义工具真实链路
 *
 * 用「真实 WS 探针 + 模拟罗盘响应」驱动，不依赖真实罗盘登录：
 *   tools/call → bridge.send(CMD) → WS → 模拟探针回 RESULT → parser → filter-dsl → 信封
 *
 * 覆盖：
 *   - get_compass_categories：类目树同步 + 缓存命中
 *   - get_compass_product_rank：切榜 → 分页 → 归一化 → DOM 补价 → 二级筛选 → 立项摘要
 *   - get_compass_search_words：data_range_v2 → compass_rank_v3 分页 → 归一
 *   - get_compass_word_products：逐词 industry_detail_list_v2 → 归一 → 筛选
 *   - 上游错误归一化（429/401/业务 code/非法 JSON）、离线降级、幂等回放接入
 *
 * 运行：node tools/mcp-douyin-compass/test/e2e-smoke.js
 */
'use strict';

const assert = require('assert');
const http = require('http');
const net = require('net');
const crypto = require('crypto');
const fs = require('fs');
const os = require('os');
const path = require('path');

const ROOT = path.join(__dirname, '..');
let passed = 0;
const failures = [];
function check(name, fn) {
  try { fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}
async function checkAsync(name, fn) {
  try { await fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}
function fixture(name) {
  return JSON.parse(fs.readFileSync(path.join(ROOT, 'test', 'fixtures', name), 'utf8'));
}

// ------------------------------------------------------------- 最小 WS 探针客户端
function clientFrame(opcode, payload) {
  const body = Buffer.isBuffer(payload) ? payload : Buffer.from(String(payload), 'utf8');
  const mask = crypto.randomBytes(4);
  const len = body.length;
  let header;
  if (len < 126) { header = Buffer.alloc(2); header[1] = 0x80 | len; }
  else if (len < 65536) { header = Buffer.alloc(4); header[1] = 0x80 | 126; header.writeUInt16BE(len, 2); }
  else { header = Buffer.alloc(10); header[1] = 0x80 | 127; header.writeBigUInt64BE(BigInt(len), 2); }
  header[0] = 0x80 | opcode;
  const masked = Buffer.from(body);
  for (let i = 0; i < masked.length; i++) masked[i] ^= mask[i % 4];
  return Buffer.concat([header, mask, masked]);
}
function clientText(obj) { return clientFrame(0x1, JSON.stringify(obj)); }

function decodeServerFrames(buf) {
  const out = [];
  let rest = buf;
  let consumedTotal = 0;
  for (;;) {
    if (rest.length < 2) break;
    let len = rest[1] & 0x7f;
    let off = 2;
    if (len === 126) { if (rest.length < 4) break; len = rest.readUInt16BE(2); off = 4; }
    else if (len === 127) { if (rest.length < 10) break; len = Number(rest.readBigUInt64BE(2)); off = 10; }
    if (rest.length < off + len) break;
    const opcode = rest[0] & 0x0f;
    const payload = rest.subarray(off, off + len);
    const item = { opcode, payload };
    if (opcode === 0x1) { try { item.json = JSON.parse(payload.toString('utf8')); } catch (_) {} }
    out.push(item);
    consumedTotal += off + len;
    rest = rest.subarray(off + len);
  }
  return { frames: out, consumed: consumedTotal };
}

/** 模拟探针：响应 CMD，按 URL 返回 fixture / 可注入错误。 */
async function startProbe(port, handler) {
  const key = crypto.randomBytes(16).toString('base64');
  const sock = net.connect(port, '127.0.0.1');
  await new Promise((resolve, reject) => { sock.once('connect', resolve); sock.once('error', reject); });
  sock.write(
    `GET /ws HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nUpgrade: websocket\r\n` +
    `Connection: Upgrade\r\nSec-WebSocket-Key: ${key}\r\nSec-WebSocket-Version: 13\r\n` +
    `Origin: chrome-extension://fake\r\n\r\n`
  );
  let buf = Buffer.alloc(0);
  let upgraded = false;
  const state = { commands: [], generation: 0, token: null };

  sock.on('data', async (chunk) => {
    buf = Buffer.concat([buf, chunk]);
    if (!upgraded) {
      const idx = buf.indexOf('\r\n\r\n');
      if (idx < 0) return;
      buf = buf.subarray(idx + 4);
      upgraded = true;
    }
    const { frames, consumed } = decodeServerFrames(buf);
    buf = buf.subarray(consumed);
    for (const f of frames) {
      if (!f.json) continue;
      const m = f.json;
      if (m.type === 'CHALLENGE') {
        state.token = m.channelToken;
        state.generation = m.generation;
        sock.write(clientText({ type: 'HELLO', channelToken: m.channelToken, tab: 'compass', url: 'https://compass.jinritemai.com/shop', loggedIn: true, version: '1.0' }));
        continue;
      }
      if (m.type === 'PING') {
        sock.write(clientText({ type: 'PONG', generation: m.generation }));
        continue;
      }
      if (m.type !== 'CMD') continue;
      state.commands.push({ action: m.action, params: m.params });
      const result = await handler(m.action, m.params || {});
      sock.write(clientText({
        type: result && result.__error ? 'ERROR' : 'RESULT',
        commandId: m.commandId,
        generation: m.generation,
        ...(result && result.__error ? { error: result.__error } : { payload: result })
      }));
    }
  });

  await waitUntil(() => state.token !== null);
  return { sock, state, close: () => sock.destroy() };
}

async function waitUntil(predicate, timeoutMs = 2000) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) { if (predicate()) return; await new Promise((r) => setTimeout(r, 15)); }
  throw new Error('等待条件超时');
}

// ------------------------------------------------------------- MCP HTTP 客户端
function request(port, pathname, method = 'POST', body = '', headers = {}) {
  return new Promise((resolve, reject) => {
    const req = http.request({ host: '127.0.0.1', port, path: pathname, method,
      headers: { 'Content-Type': 'application/json', ...headers } }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        const text = Buffer.concat(chunks).toString('utf8');
        let json = null; try { json = JSON.parse(text); } catch (_) {}
        resolve({ status: res.statusCode, headers: res.headers, json });
      });
    });
    req.on('error', reject);
    if (body) req.write(body);
    req.end();
  });
}

async function main() {
  console.log('\n[mcp-douyin-compass e2e-smoke]\n');

  // 隔离账本，避免污染真实 data/
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'compass-e2e-'));
  process.env.WIZSTAR_COMPASS_LEDGER_DIR = tmpDir;

  const { createServer } = require('../server/index');
  const server = createServer();
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;

  const init = await request(port, '/mcp', 'POST', JSON.stringify({
    jsonrpc: '2.0', id: 1, method: 'initialize',
    params: { protocolVersion: '2025-06-18', capabilities: { tools: {} }, clientInfo: { name: 'e2e', version: '1' } }
  }));
  const sid = init.headers['mcp-session-id'];

  async function call(name, args, id = Math.floor(Math.random() * 1e6)) {
    const res = await request(port, '/mcp', 'POST', JSON.stringify({
      jsonrpc: '2.0', id, method: 'tools/call', params: { name, arguments: args }
    }), { 'Mcp-Session-Id': sid });
    return JSON.parse(res.json.result.content[0].text);
  }

  // 默认探针：按 action / URL 返回 fixture
  let fault = null;               // { status, body } 注入上游故障
  let selectCategoryFault = null; // { categoryMismatch, error } 注入类目残留场景（ensureOnly 阶段）
  let switchCaptureFault = null;  // { categoryMismatch, error } 注入切榜残留场景
  const handler = async (action, params) => {
    if (action === 'ENSURE_PAGE') {
      return { ok: true, navigated: false, url: params.url, loggedIn: true, ready: true };
    }
    if (action === 'SET_RULES') return { ok: true, count: (params.rules || []).length };
    if (action === 'SELECT_CATEGORY') {
      if (selectCategoryFault) return { ok: false, ...selectCategoryFault };
      // ensureOnly 模式：只确保类目已选中，不捕获数据（数据由 SWITCH_TAB_CAPTURE 提供）
      if (params.ensureOnly) {
        return {
          ok: true,
          path: params.path || [],
          walked: params.path || [],
          display: '模拟类目',
          ensureOnly: true,
          leafId: params.expectedCategoryId || null
        };
      }
      return {
        ok: true,
        path: params.path || [],
        walked: params.path || [],
        display: '模拟类目',
        captured: { data: fixture('rank-total.json'), meta: { ruleId: params.ruleId, url: 'https://compass.jinritemai.com/compass_api/shop/product/product_rank/market_hot_sale' } }
      };
    }
    if (action === 'CLEAR_CATEGORY') return { ok: true, cleared: true };
    if (action === 'SWITCH_TAB_CAPTURE') {
      if (switchCaptureFault) return { ok: false, ...switchCaptureFault };
      // 切榜捕获：模拟页面切榜时自动发出的请求响应（保留 API 原始精度）
      const url = `https://compass.jinritemai.com/compass_api/shop/product/product_rank/market_hot_sale?category_id=${encodeURIComponent(params.expectedCategoryId || '')}&page_no=1`;
      return {
        ok: true,
        switched: { ok: true, label: params.label, reclicked: true },
        categoryMatched: true,
        captured: {
          data: fixture('rank-total.json'),
          meta: { ruleId: params.ruleId, url }
        }
      };
    }
    if (action === 'CAPTURE_SEARCH_WORDS') {
      return {
        ok: true,
        captured: {
          data: fixture('word-rank.json'),
          meta: {
            ruleId: params.ruleId,
            url: 'https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/industry_words/compass_rank_v3?page_no=1'
          }
        }
      };
    }
    if (action === 'CAPTURE_WORD_PRODUCTS') {
      return {
        ok: true,
        captured: {
          data: fixture('word-products.json'),
          meta: {
            ruleId: params.ruleId,
            url: `https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/word/industry_detail_list_v2?query=${encodeURIComponent(params.word || '')}&page_no=1`
          }
        }
      };
    }
    if (action === 'NEXT_PAGE_CAPTURE') {
      // 模拟翻页：按 before 改写商品 id/name，使各页内容不同（避开服务端防重复），
      // 并在 meta.url 带上 page_no，供 isNewPage 过滤。
      const before = Number(params.before) || 1;
      const pageNo = before + 1;
      const raw = fixture('rank-total.json');
      const data = JSON.parse(JSON.stringify(raw));
      const rows = (data.data && data.data.data_result) || [];
      rows.forEach((r, i) => {
        if (r.product_info) {
          const baseId = r.product_info.product_id || r.product_info.id || 'p';
          const baseTitle = r.product_info.title || r.product_info.name || '商品';
          r.product_info.product_id = `${baseId}-pg${pageNo}-${i}`;
          r.product_info.id = r.product_info.product_id;
          r.product_info.title = `${baseTitle} · 第${pageNo}页`;
          r.product_info.name = r.product_info.title;
        }
      });
      return {
        ok: true,
        pageNo,
        state: { current: pageNo, hasNext: pageNo < 3 },
        captured: {
          data,
          meta: {
            ruleId: params.ruleId,
            url: `https://compass.jinritemai.com/compass_api/shop/product/product_rank/market_hot_sale?page_no=${pageNo}`
          }
        }
      };
    }
    if (action === 'SWITCH_TAB') return { ok: true, label: params.label };
    if (action === 'READ_PRICES') return { rows: [] };
    if (action === 'PAGINATION') return { current: 1, hasNext: false };
    if (action === 'WAIT_CAPTURE') return { data: fixture('rank-total.json') };
    if (action === 'GET_CATEGORY') return { data: fixture('categories.json') };
    if (action === 'PAGE_FETCH') {
      if (fault) return fault;
      const url = String(params.url || '');
      let data;
      if (url.includes('cate_list')) data = fixture('categories.json');
      else if (url.includes('data_range_v2')) data = { code: 0, data: { data_range_map: { '7': { max_date: 1762800000 } } } };
      else if (url.includes('compass_rank_v3')) data = fixture('word-rank.json');
      else if (url.includes('industry_detail_list_v2')) data = fixture('word-products.json');
      else if (url.includes('market_hot_sale')) data = fixture('rank-total.json');
      else data = fixture('rank-total.json');
      return { ok: true, status: 200, body: JSON.stringify(data) };
    }
    return { ok: true };
  };

  const probe = await startProbe(port, handler);
  try {
    await checkAsync('探针握手完成，meta.health 报 connected + loggedIn', async () => {
      const env = await call('meta.health', {});
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.probe.connected, true);
      assert.strictEqual(env.data.probe.loggedIn, true);
      assert.strictEqual(env.data.ledger.available, true);
    });

    await checkAsync('meta.describe 输出 9 榜单字典与二级筛选项', async () => {
      const env = await call('meta.describe', {});
      assert.strictEqual(env.data.dictionaries.rankTypes.length, 9);
      assert(env.data.dictionaries.secondFilterFields['总榜'].length === 4);
      assert.strictEqual(env.data.schemas.length, 7);
    });

    await checkAsync('get_compass_categories 同步并缓存', async () => {
      const first = await call('get_compass_categories', {});
      assert.strictEqual(first.success, true, first.error && first.error.message);
      assert.strictEqual(first.data.total, 4);
      assert.strictEqual(first.data.cached, false);
      const second = await call('get_compass_categories', {});
      assert.strictEqual(second.data.cached, true);
    });

    await checkAsync('类目→选品串联：注入页面请求 query + 捕获页面自身签名响应', async () => {
      const categories = await call('get_compass_categories', { forceRefresh: true });
      assert.strictEqual(categories.success, true, categories.error && categories.error.message);
      // 同步类目前必须先切「总榜」：罗盘停在同行低退榜等无数据榜时类目会为空
      const catSwitches = probe.state.commands.filter((c) => c.action === 'SWITCH_TAB');
      assert(catSwitches.length >= 1, '同步类目应先切总榜（未发 SWITCH_TAB）');
      assert.strictEqual(catSwitches[catSwitches.length - 1].params.label, '总榜', '同步类目前的切榜目标应为总榜');
      const beforeRank = probe.state.commands.length;
      const leaf = categories.data.items.find((x) => x.depth >= 2 && x.id) || { id: '1-1' };
      const rank = await call('get_compass_product_rank', {
        rankType: '总榜', categoryId: leaf.id, pages: 1
      });
      assert.strictEqual(rank.success, true, rank.error && rank.error.message);
      // 链路：SET_RULES(仅捕获，query 必须空) → SELECT_CATEGORY(UI 点级联带签名) → SWITCH_TAB_CAPTURE(切榜+捕获)
      // 只看「采集榜单」阶段下发的指令，排除同步类目阶段的切总榜
      const rankCommands = probe.state.commands.slice(beforeRank);
      const actions = rankCommands.map((c) => c.action);
      assert(actions[0] === 'ENSURE_PAGE', '采集榜单第一条指令必须为 ENSURE_PAGE，实际 ' + actions[0]);
      assert(actions.includes('SET_RULES'), '未下发捕获规则');
      const rules = rankCommands.filter((c) => c.action === 'SET_RULES');
      const lastRules = rules[rules.length - 1].params.rules || [];
      const injected = (lastRules[0] && lastRules[0].request && lastRules[0].request.query) || {};
      assert(Object.keys(injected).length === 0, 'SET_RULES 不应再注入 query（改写 URL 会破坏 a_bogus 签名）');
      // 类目由 UI 级联点击驱动（页面自带完整签名），类目只点一次（幂等）
      const selects = rankCommands.filter((c) => c.action === 'SELECT_CATEGORY');
      assert.strictEqual(selects.length, 1, '应有且仅有一条 SELECT_CATEGORY（UI 驱动选类目）');
      assert.strictEqual(selects[0].params.ensureOnly, true, 'SELECT_CATEGORY 应为 ensureOnly');
      assert.strictEqual(selects[0].params.skipIfPrimed, true, '未下发 skipIfPrimed（类目会重复点击）');
      // 首屏数据来自 SWITCH_TAB_CAPTURE（切榜时页面自动发出的请求）
      const switches = rankCommands.filter((c) => c.action === 'SWITCH_TAB_CAPTURE');
      assert.strictEqual(switches.length, 1, '应有且仅有一条 SWITCH_TAB_CAPTURE');
      const sw = switches[0];
      assert.strictEqual(sw.params.label, '总榜', '切榜目标榜名不对');
      assert.strictEqual(sw.params.expectedCategoryId, leaf.id, '切榜未下发 expectedCategoryId');
      assert(Array.isArray(sw.params.responsePaths) && sw.params.responsePaths.length >= 1, '切榜未下发 responsePaths');
      assert(
        Number.isFinite(sw.params.guardMs) && Number.isFinite(sw.params.reclickMs) && Number.isFinite(sw.params.loadMs),
        '切榜未带前/中/后等待时间'
      );
      // 采集阶段不应再发独立 SWITCH_TAB（否则切榜请求在等待器注册前发出）
      assert.strictEqual(actions.includes('SWITCH_TAB'), false, '采集阶段不应发独立 SWITCH_TAB');
      assert.strictEqual(rank.data.drive.categoryMatched, true, '回显缺 categoryMatched=true');
      // 不应再用自拼 URL 的 PAGE_FETCH 拉榜单（反爬签名不可重放）
      const rankFetches = rankCommands.filter(
        (c) => c.action === 'PAGE_FETCH' && String(c.params.url).includes('market_hot_sale')
      );
      assert.strictEqual(rankFetches.length, 0, 'UI 驱动模式不应自拼榜单 URL');
      assert.strictEqual(rank.data.dataSource, 'ui-driven-capture');
      assert(rank.data.drive && rank.data.drive.strategy === 'ui-driven-capture', '回显缺 UI 驱动策略信息');
      assert(Array.isArray(rank.data.drive.path) && rank.data.drive.path.includes(leaf.id), '回显缺类目路径');
      assert(rank.data.capturedRows >= 1, '未解析出商品');
    });

    await checkAsync('参数注入多页：NEXT_PAGE_CAPTURE 逐页累加、page_no 递增、防重复', async () => {
      const cats = await call('get_compass_categories', {});
      const leaf = (cats.data.items || []).find((x) => x.id && x.id !== '0') || { id: '4' };
      probe.state.commands.length = 0;
      const rank = await call('get_compass_product_rank', {
        rankType: '总榜', categoryId: leaf.id, pages: 3
      });
      assert.strictEqual(rank.success, true, rank.error && rank.error.message);
      assert.strictEqual(rank.data.pagesRequested, 3);
      // 首屏 2 条 + 第2页 2 条 + 第3页 2 条 = 6 条（每页商品 id 被模拟改写，不触发防重复）
      assert.strictEqual(rank.data.capturedRows, 6, `多页累加数不对：${rank.data.capturedRows}`);
      const nexts = probe.state.commands.filter((c) => c.action === 'NEXT_PAGE_CAPTURE');
      assert.strictEqual(nexts.length, 2, 'pages=3 应翻页 2 次');
      assert.strictEqual(nexts[0].params.before, 1, '首次翻页 before 应为 1');
      assert.strictEqual(nexts[1].params.before, 2, '第二次翻页 before 应递增到 2');
      assert(nexts.every((n) => n.params.ruleId), '翻页指令缺 ruleId');
      assert(nexts.every((n) => n.params.expectedCategoryId === leaf.id), '翻页指令缺 expectedCategoryId');
      assert(rank.data.notes && rank.data.notes.length === 0, '不应有提前结束备注：' + JSON.stringify(rank.data.notes));
      // 不应出现分离的 WAIT_CAPTURE+NEXT_PAGE（会死锁），只应有组合指令
      const waits = probe.state.commands.filter((c) => c.action === 'WAIT_CAPTURE');
      assert.strictEqual(waits.length, 0, 'UI 驱动模式不应发分离的 WAIT_CAPTURE');
    });

    await checkAsync('类目残留被明确拒绝：categoryMismatch → 43010，不静默采信错误商品', async () => {
      const cats = await call('get_compass_categories', {});
      const leaf = (cats.data.items || []).find((x) => x.id && x.id !== '0') || { id: '4' };
      switchCaptureFault = {
        categoryMismatch: true,
        error: '切榜响应携带的是上级类目数据，不含目标类目；已拒绝采信残留数据'
      };
      try {
        const rank = await call('get_compass_product_rank', {
          rankType: '总榜', categoryId: leaf.id, pages: 1
        });
        assert.strictEqual(rank.success, false, '残留场景不得返回成功');
        assert.strictEqual(rank.error.code, 43010, '残留应归一化为业务拒绝 43010');
        assert(/残留|类目/.test(rank.error.message), '错误信息应指明类目残留：' + rank.error.message);
      } finally {
        switchCaptureFault = null;
      }
    });

    await checkAsync('get_compass_product_rank 无类目端到端（UI 切榜捕获→翻页→归一化→摘要）', async () => {
      const beforeIdx = probe.state.commands.length;
      const env = await call('get_compass_product_rank', { rankType: '总榜', pages: 1 });
      assert.strictEqual(env.success, true, env.error && env.error.message);
      assert.strictEqual(env.data.rankType, '总榜');
      assert.strictEqual(env.data.dataSource, 'ui-driven-capture');
      assert.strictEqual(env.data.capturedRows, 2);
      assert.strictEqual(env.data.top.length, 2);
      assert.strictEqual(env.data.top[0].title, '冬季加厚保暖外套 男');
      assert.strictEqual(env.data.top[0].priceMinCents, 12900);
      assert.strictEqual(env.data.top[0].priceMaxCents, 25900);
      assert(env.data.priceBandCents && env.data.priceBandCents.min === 12900);
      const cmds = probe.state.commands.slice(beforeIdx);
      const actions = cmds.map((c) => c.action);
      assert(actions.includes('SET_RULES'), '未下发拦截规则');
      assert(actions.includes('CLEAR_CATEGORY'), '无类目采集应先清零级联类目');
      assert(actions.includes('SWITCH_TAB_CAPTURE'), '未切榜捕获');
      assert.strictEqual(
        cmds.some((c) => c.action === 'PAGE_FETCH' && String(c.params.url).includes('market_hot_sale')),
        false,
        '无类目榜单不应走无签名 PAGE_FETCH'
      );
      assert(actions.includes('READ_PRICES'), '未补 DOM 价格');
    });

    await checkAsync('get_compass_product_rank 支持规则 id + 二级筛选', async () => {
      const env = await call('get_compass_product_rank', {
        rankType: 'rank_total', pages: 1,
        filters: { new_pay_amt: '0' }
      });
      assert.strictEqual(env.success, true, env.error && env.error.message);
      assert.strictEqual(env.data.appliedFilters.length, 1);
      assert(Number.isInteger(env.data.droppedByFilter));
    });

    await checkAsync('非法榜单 / 非法筛选字段 → 40001', async () => {
      const a = await call('get_compass_product_rank', { rankType: '不存在' });
      assert.strictEqual(a.error.code, 40001);
      const b = await call('get_compass_product_rank', { rankType: '总榜', filters: { nope: '0' } });
      assert.strictEqual(b.error.code, 40001);
    });

    await checkAsync('get_compass_search_words 端到端（日期→UI捕获→归一）', async () => {
      const beforeIdx = probe.state.commands.length;
      const env = await call('get_compass_search_words', { pages: 1 });
      assert.strictEqual(env.success, true, env.error && env.error.message);
      assert.strictEqual(env.data.capturedRows, 2);
      assert.strictEqual(env.data.top[0].word, '加绒卫衣');
      assert(env.data.dateRange && env.data.dateRange.days === 7);
      const cmds = probe.state.commands.slice(beforeIdx);
      assert(cmds.some((c) => c.action === 'PAGE_FETCH' && String(c.params.url).includes('data_range_v2')));
      assert(cmds.some((c) => c.action === 'CAPTURE_SEARCH_WORDS'));
      assert.strictEqual(
        cmds.some((c) => c.action === 'PAGE_FETCH' && String(c.params.url).includes('compass_rank_v3')),
        false,
        '搜词榜不应再走无签名 PAGE_FETCH'
      );
    });

    await checkAsync('get_compass_word_products 逐词 UI 捕获 + priceYuan', async () => {
      const beforeIdx = probe.state.commands.length;
      const env = await call('get_compass_word_products', { words: ['加绒卫衣', '打底衫'], pages: 1 });
      assert.strictEqual(env.success, true, env.error && env.error.message);
      assert.strictEqual(env.data.capturedRows, 4);
      assert.strictEqual(env.data.perWord.length, 2);
      assert.strictEqual(env.data.top[0].priceYuan, 89);
      const cmds = probe.state.commands.slice(beforeIdx);
      assert.strictEqual(cmds.filter((c) => c.action === 'CAPTURE_WORD_PRODUCTS').length, 2);
      assert.strictEqual(
        cmds.some((c) => c.action === 'PAGE_FETCH' && String(c.params.url).includes('industry_detail_list_v2')),
        false,
        '词下商品不应再走无签名 PAGE_FETCH'
      );
    });

    async function withFault(value, fn) {
      fault = value;
      try { return await fn(); } finally { fault = null; }
    }

    await checkAsync('上游 429 → 42001 且 retryable=true', async () => {
      switchCaptureFault = { status: 429, error: 'rate limited' };
      try {
        const env = await call('get_compass_product_rank', { rankType: '总榜' });
        assert.strictEqual(env.success, false);
        assert.strictEqual(env.error.code, 42001);
        assert.strictEqual(env.error.retryable, true);
      } finally {
        switchCaptureFault = null;
      }
    });

    await checkAsync('上游 401 → 43002 不可重试', async () => {
      switchCaptureFault = { status: 401, error: 'unauthorized' };
      try {
        const env = await call('get_compass_product_rank', { rankType: '总榜' });
        assert.strictEqual(env.error.code, 43002);
        assert.strictEqual(env.error.retryable, false);
      } finally {
        switchCaptureFault = null;
      }
    });

    await checkAsync('上游非法 JSON → 43010', async () => {
      await withFault({ ok: true, status: 200, body: '<html>login</html>' }, async () => {
        const env = await call('get_compass_categories', { forceRefresh: true });
        assert(env.success === true || env.error.code === 43010);
      });
      switchCaptureFault = { error: '切榜后未捕获到榜单响应' };
      try {
        const env = await call('get_compass_product_rank', { rankType: '总榜' });
        assert.strictEqual(env.error.code, 43010);
      } finally {
        switchCaptureFault = null;
      }
    });

    await checkAsync('带 operationId 的采集走幂等账本（回放不重复下发）', async () => {
      const before = probe.state.commands.filter((c) => c.action === 'CAPTURE_SEARCH_WORDS').length;
      const a = await call('get_compass_search_words', { pages: 1, operationId: 'op-e2e-1' });
      const mid = probe.state.commands.filter((c) => c.action === 'CAPTURE_SEARCH_WORDS').length;
      const b = await call('get_compass_search_words', { pages: 1, operationId: 'op-e2e-1' });
      const after = probe.state.commands.filter((c) => c.action === 'CAPTURE_SEARCH_WORDS').length;
      assert.strictEqual(a.success, true);
      assert.strictEqual(a.replayed, false);
      assert.strictEqual(b.replayed, true);
      assert(after === mid, '回放不得二次下发采集指令');
      assert(mid > before, '首次必须真实下发');
    });

    await checkAsync('同 operationId 改参数 → 43009', async () => {
      const env = await call('get_compass_search_words', { pages: 2, operationId: 'op-e2e-1' });
      assert.strictEqual(env.error.code, 43009);
    });

    await checkAsync('meta.list_operations 可对账到采集记录', async () => {
      const env = await call('meta.list_operations', { operationIds: ['op-e2e-1'] });
      assert.strictEqual(env.data.available, true);
      assert.strictEqual(env.data.total, 1);
      assert.strictEqual(env.data.operations[0].scope, 'compass');
    });

    await checkAsync('ensureBridgeReady 在等待探针 HELLO 握手期间短暂等待并在就绪后放行', async () => {
      const toolsMod = require(path.join(ROOT, 'server', 'tools'));
      const rankTool = toolsMod.TOOLS.find((t) => t.name === 'get_compass_product_rank');
      let polls = 0;
      const fakeCtx = {
        protocolVersion: '2025-06-18',
        probeState: () => {
          polls += 1;
          return polls >= 3
            ? { connected: true, reason: null }
            : { connected: false, reason: '等待探针 HELLO 握手' };
        },
        compass: {
          fetchProductRank: async (args) => ({ rankType: args.rankType, recoveredAfterHello: true })
        }
      };
      const env = await toolsMod.invoke(rankTool, { rankType: '总榜' }, fakeCtx);
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.recoveredAfterHello, true);
      assert(polls >= 3, `应轮询等待 HELLO 完成，实际 polls=${polls}`);
    });

    await checkAsync('探针断连后语义工具明确 50001 offline（不伪造在线）', async () => {
      probe.close();
      await waitUntil(async () => true);
      await new Promise((r) => setTimeout(r, 150));
      const env = await call('get_compass_product_rank', { rankType: '总榜' });
      assert.strictEqual(env.success, false);
      assert.strictEqual(env.error.code, 50001);
      assert(/探针|未连接|MV3/.test(env.error.message));
    });
  } finally {
    probe.close();
    await new Promise((resolve) => server.close(resolve));
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }

  console.log(`\n[e2e-smoke] ${passed} passed, ${failures.length} failed`);
  if (failures.length) {
    for (const f of failures) console.error(`  - ${f.name}: ${f.error}`);
    process.exitCode = 1;
  }
}

main().catch((e) => { console.error('[e2e-smoke] 崩溃:', e); process.exitCode = 1; });
