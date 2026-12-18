#!/usr/bin/env node
/**
 * M2.1 Top 200+ 提取 / 20 页翻页 / limit & topLimit / 分页防重复专项 E2E 测试
 *
 * 严格隔离：
 *   - 临时 HTTP + WS 服务绑定 127.0.0.1:0（ephemeral port），绝不触碰 :5206。
 *   - 临时账本目录放在 os.tmpdir()，测试结束自动清理。
 *
 * 运行：node tools/mcp-douyin-compass/test/top200-smoke.js
 */
'use strict';

const assert = require('assert');
const http = require('http');
const net = require('net');
const crypto = require('crypto');
const fs = require('fs');
const os = require('os');
const path = require('path');

let passed = 0;
const failures = [];
async function checkAsync(name, fn) {
  try { await fn(); passed++; console.log(`  PASS  ${name}`); }
  catch (e) { failures.push({ name, error: e.message }); console.log(`  FAIL  ${name} :: ${e.message}`); }
}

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

async function waitUntil(predicate, timeoutMs = 2000) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) { if (predicate()) return; await new Promise((r) => setTimeout(r, 15)); }
  throw new Error('等待条件超时');
}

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

function request(port, pathname, method = 'POST', body = '', headers = {}) {
  return new Promise((resolve, reject) => {
    const req = http.request({
      host: '127.0.0.1',
      port,
      path: pathname,
      method,
      headers: { 'Content-Type': 'application/json', ...headers }
    }, (res) => {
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

function makeRankItem(id, title, priceCents = 2990) {
  return {
    product_info: {
      product_id: id,
      title,
      image_url: `https://p3-aio.ecombdimg.com/obj/${id || 'empty'}.jpg`,
      price: priceCents
    },
    new_pay_amt: { index_values: { extra_value: { lower: { value: 100000 }, upper: { value: 300000 } } } }
  };
}

function makeWordItem(word, idx) {
  return {
    cell_info: {
      query: { value: { value_str: word } },
      search_show_ucnt: { index_values: { extra_value: { lower: { value: 10000 + idx }, upper: { value: 50000 + idx } } } }
    }
  };
}

function makeWordProductItem(id, title, avgPrice = 5900) {
  return {
    cell_info: {
      product: {
        product: {
          product_id: id,
          product_name: title,
          product_image: `https://p3-aio.ecombdimg.com/obj/${id}.jpg`
        }
      },
      avg_price: { index_values: { extra_value: { lower: { value: avgPrice }, upper: { value: avgPrice + 1000 } } } }
    }
  };
}

async function main() {
  console.log('\n[mcp-douyin-compass top200-smoke]\n');

  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'compass-top200-'));
  process.env.WIZSTAR_COMPASS_LEDGER_DIR = tmpDir;
  for (const key of Object.keys(require.cache)) {
    if (key.includes('mcp-douyin-compass')) delete require.cache[key];
  }

  const { createServer } = require('../server/index');
  const server = createServer();
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;

  const init = await request(port, '/mcp', 'POST', JSON.stringify({
    jsonrpc: '2.0', id: 1, method: 'initialize',
    params: { protocolVersion: '2025-06-18', capabilities: { tools: {} }, clientInfo: { name: 'top200', version: '1' } }
  }));
  const sid = init.headers['mcp-session-id'];

  async function call(name, args, id = Math.floor(Math.random() * 1e6)) {
    const res = await request(port, '/mcp', 'POST', JSON.stringify({
      jsonrpc: '2.0', id, method: 'tools/call', params: { name, arguments: args }
    }), { 'Mcp-Session-Id': sid });
    return JSON.parse(res.json.result.content[0].text);
  }

  let uiMode = 'card20'; // 'card20' | 'atEnd12' | 'emptyIds' | 'dupPage3' | 'overlap'
  let pageFetchSize = 20;

  let currentWord = 'w';
  const handler = async (action, params) => {
    if (action === 'ENSURE_PAGE') return { ok: true, navigated: false, url: params.url, loggedIn: true, ready: true };
    if (action === 'SET_RULES') return { ok: true, count: (params.rules || []).length };
    if (action === 'SWITCH_TAB') return { ok: true, label: params.label };
    if (action === 'CLEAR_CATEGORY') return { ok: true, cleared: true };
    if (action === 'READ_PRICES') return { rows: [] };
    if (action === 'SELECT_CATEGORY') {
      return { ok: true, path: params.path || [], walked: params.path || [], ensureOnly: true, leafId: params.expectedCategoryId || null };
    }
    if (action === 'CAPTURE_SEARCH_WORDS') {
      const rows = Array.from({ length: 10 }, (_, i) => makeWordItem(`宠物热词-p1-${i + 1}`, 10 + i));
      return {
        ok: true,
        captured: {
          data: { code: 0, data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } }, page_result: { total: 200, page_no: 1 } },
          meta: { ruleId: params.ruleId, url: 'https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/industry_words/compass_rank_v3?page_no=1' }
        }
      };
    }
    if (action === 'CAPTURE_WORD_PRODUCTS') {
      currentWord = params.word || 'w';
      const rows = Array.from({ length: 15 }, (_, i) => makeWordProductItem(`wp-${currentWord}-p1-${i + 1}`, `${currentWord}商品-p1-${i + 1}`));
      return {
        ok: true,
        captured: {
          data: { code: 0, data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } }, page_result: { total: 30, page_no: 1 } },
          meta: { ruleId: params.ruleId, url: `https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/word/industry_detail_list_v2?query=${encodeURIComponent(currentWord)}&page_no=1` }
        }
      };
    }
    if (action === 'SWITCH_TAB_CAPTURE') {
      const cat = encodeURIComponent(params.expectedCategoryId || '');
      const count = params.ruleId === 'rank_card' ? 10 : pageFetchSize;
      let rows;
      if (uiMode === 'emptyIds') {
        rows = Array.from({ length: count }, (_, i) => makeRankItem('', `空ID宠物衣-p1-${i + 1}`));
      } else {
        rows = Array.from({ length: count }, (_, i) => makeRankItem(`${params.ruleId}-p1-${i + 1}`, `宠物衣服-p1-${i + 1}`));
      }
      const payload = params.ruleId === 'rank_card'
        ? { code: 0, data: { card_list: rows } }
        : { code: 0, data: { data_result: rows } };
      return {
        ok: true,
        switched: { ok: true, label: params.label },
        categoryMatched: true,
        captured: {
          data: payload,
          meta: { ruleId: params.ruleId, url: `https://compass.jinritemai.com/compass_api/shop/product/product_rank/product_card_hot_v2?category_id=${cat}&page_no=1` }
        }
      };
    }
    if (action === 'NEXT_PAGE_CAPTURE') {
      const before = Number(params.before) || 1;
      const pageNo = before + 1;
      if (params.ruleId === 'search_word_rank') {
        const rows = Array.from({ length: 10 }, (_, i) => makeWordItem(`宠物热词-p${pageNo}-${i + 1}`, pageNo * 10 + i));
        return {
          ok: true,
          pageNo,
          state: { current: pageNo, hasNext: true },
          captured: {
            data: { code: 0, data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } }, page_result: { total: 200, page_no: pageNo } },
            meta: { ruleId: params.ruleId, url: `https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/industry_words/compass_rank_v3?page_no=${pageNo}` }
          }
        };
      }
      if (params.ruleId === 'search_word_products') {
        const rows = Array.from({ length: 15 }, (_, i) => makeWordProductItem(`wp-${currentWord}-p${pageNo}-${i + 1}`, `${currentWord}商品-p${pageNo}-${i + 1}`));
        return {
          ok: true,
          pageNo,
          state: { current: pageNo, hasNext: true },
          captured: {
            data: { code: 0, data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } }, page_result: { total: 30, page_no: pageNo } },
            meta: { ruleId: params.ruleId, url: `https://compass.jinritemai.com/compass_api/shop/mall/search_analysis/word/industry_detail_list_v2?query=${encodeURIComponent(currentWord)}&page_no=${pageNo}` }
          }
        };
      }
      if (uiMode === 'atEnd12' && before >= 12) {
        return { ok: false, atEnd: true, error: '没有下一页按钮（已到末页）' };
      }
      const count = params.ruleId === 'rank_card' ? 10 : pageFetchSize;
      let rows;
      if (uiMode === 'emptyIds') {
        rows = Array.from({ length: count }, (_, i) => makeRankItem('', `空ID宠物衣-p${pageNo}-${i + 1}`));
      } else if (uiMode === 'dupPage3' && pageNo === 3) {
        rows = Array.from({ length: count }, (_, i) => makeRankItem(`${params.ruleId}-p2-${i + 1}`, `宠物衣服-p2-${i + 1}`));
      } else if (uiMode === 'overlap' && pageNo === 2) {
        rows = [
          makeRankItem(`${params.ruleId}-p1-9`, '宠物衣服-p1-9'),
          makeRankItem(`${params.ruleId}-p1-10`, '宠物衣服-p1-10'),
          ...Array.from({ length: 8 }, (_, i) => makeRankItem(`${params.ruleId}-p2-${i + 1}`, `宠物衣服-p2-${i + 1}`))
        ];
      } else {
        rows = Array.from({ length: count }, (_, i) => makeRankItem(`${params.ruleId}-p${pageNo}-${i + 1}`, `宠物衣服-p${pageNo}-${i + 1}`));
      }
      const payload = params.ruleId === 'rank_card'
        ? { code: 0, data: { card_list: rows } }
        : { code: 0, data: { data_result: rows } };
      return {
        ok: true,
        pageNo,
        state: { current: pageNo, hasNext: true },
        captured: {
          data: payload,
          meta: { ruleId: params.ruleId, url: `https://compass.jinritemai.com/compass_api/shop/product/product_rank/product_card_hot_v2?page_no=${pageNo}` }
        }
      };
    }
    if (action === 'PAGE_FETCH') {
      const u = new URL(params.url);
      if (u.pathname.includes('cate_list')) {
        return { ok: true, status: 200, body: JSON.stringify({ code: 0, data: { cate_list: [{ cate_id: '4', cate_name: '宠物服饰', children: [] }] } }) };
      }
      if (u.pathname.includes('data_range_v2')) {
        return { ok: true, status: 200, body: JSON.stringify({ code: 0, data: { data_range_map: { '7': { max_date: 1762800000 } } } }) };
      }
      if (u.pathname.includes('compass_rank_v3')) {
        const pageNo = Number(u.searchParams.get('page_no')) || 1;
        const rows = Array.from({ length: 10 }, (_, i) => makeWordItem(`宠物热词-p${pageNo}-${i + 1}`, pageNo * 10 + i));
        return {
          ok: true, status: 200,
          body: JSON.stringify({
            code: 0,
            data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } },
            page_result: { total: 200, page_no: pageNo }
          })
        };
      }
      if (u.pathname.includes('industry_detail_list_v2')) {
        const pageNo = Number(u.searchParams.get('page_no')) || 1;
        const word = u.searchParams.get('query') || 'w';
        const rows = Array.from({ length: 15 }, (_, i) =>
          makeWordProductItem(`wp-${word}-p${pageNo}-${i + 1}`, `${word}商品-p${pageNo}-${i + 1}`)
        );
        return {
          ok: true, status: 200,
          body: JSON.stringify({
            code: 0,
            data: { module_data: { info_list: { compass_general_table_value: { data: rows } } } },
            page_result: { total: 30, page_no: pageNo }
          })
        };
      }
      const pageNo = Number(u.searchParams.get('page_no')) || 1;
      const rows = Array.from({ length: pageFetchSize }, (_, i) =>
        makeRankItem(`pf-p${pageNo}-${i + 1}`, `总榜商品-p${pageNo}-${i + 1}`)
      );
      return { ok: true, status: 200, body: JSON.stringify({ code: 0, data: { data_result: rows }, page_result: { total: 400, page_no: pageNo } }) };
    }
    return { ok: true };
  };

  const probe = await startProbe(port, handler);
  try {
    await checkAsync('E1: 商品卡榜 20 页 x 10 条 = 200 条完整返回（默认 limit=200）', async () => {
      uiMode = 'card20';
      probe.state.commands.length = 0;
      const env = await call('get_compass_product_rank', { rankType: '商品卡榜', categoryId: '4', pages: 20 });
      assert.strictEqual(env.success, true, env.error && env.error.message);
      assert.strictEqual(env.data.pagesRequested, 20);
      assert.strictEqual(env.data.capturedRows, 200);
      assert.strictEqual(env.data.total, 200);
      assert.strictEqual(env.data.top.length, 200);
      assert.strictEqual(env.data.topLimit, 200);
      assert.strictEqual(env.data.truncated, false);
      assert.strictEqual(env.data.top[0].rank, 1);
      assert.strictEqual(env.data.top[0].productId, 'rank_card-p1-1');
      assert.strictEqual(env.data.top[199].rank, 200);
      assert.strictEqual(env.data.top[199].productId, 'rank_card-p20-10');
      const nexts = probe.state.commands.filter((c) => c.action === 'NEXT_PAGE_CAPTURE');
      assert.strictEqual(nexts.length, 19);
      assert.deepStrictEqual(nexts.map((c) => c.params.before), Array.from({ length: 19 }, (_, i) => i + 1));
    });

    await checkAsync('E2a: PAGE_FETCH 10 页 x 20 条 = 200 条（默认 limit=200）', async () => {
      pageFetchSize = 20;
      const env = await call('get_compass_product_rank', { rankType: '总榜', pages: 10 });
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.capturedRows, 200);
      assert.strictEqual(env.data.total, 200);
      assert.strictEqual(env.data.top.length, 200);
      assert.strictEqual(env.data.truncated, false);
      assert.strictEqual(env.data.top[199].rank, 200);
    });

    await checkAsync('E2b: PAGE_FETCH 15 页 x 20 条 = 300 条（默认/legacy limit=20/topLimit/优先级/全量）', async () => {
      const def = await call('get_compass_product_rank', { rankType: '总榜', pages: 15 });
      assert.strictEqual(def.data.capturedRows, 300);
      assert.strictEqual(def.data.total, 300);
      assert.strictEqual(def.data.top.length, 200);
      assert.strictEqual(def.data.topLimit, 200);
      assert.strictEqual(def.data.truncated, true);

      const legacy = await call('get_compass_product_rank', { rankType: '总榜', pages: 15, limit: 20 });
      assert.strictEqual(legacy.data.total, 300);
      assert.strictEqual(legacy.data.top.length, 20);
      assert.strictEqual(legacy.data.topLimit, 20);
      assert.strictEqual(legacy.data.truncated, true);

      const byAlias = await call('get_compass_product_rank', { rankType: '总榜', pages: 15, topLimit: 50 });
      assert.strictEqual(byAlias.data.top.length, 50);
      assert.strictEqual(byAlias.data.topLimit, 50);
      assert.strictEqual(byAlias.data.truncated, true);

      const pref = await call('get_compass_product_rank', { rankType: '总榜', pages: 15, limit: 25, topLimit: 50 });
      assert.strictEqual(pref.data.top.length, 25);
      assert.strictEqual(pref.data.topLimit, 25);

      const full = await call('get_compass_product_rank', { rankType: '总榜', pages: 15, limit: 300 });
      assert.strictEqual(full.data.top.length, 300);
      assert.strictEqual(full.data.truncated, false);
    });

    await checkAsync('E2c: PAGE_FETCH 20 页 x 20 条 = 400 条（limit=400 完整返回）', async () => {
      const def = await call('get_compass_product_rank', { rankType: '总榜', pages: 20 });
      assert.strictEqual(def.data.capturedRows, 400);
      assert.strictEqual(def.data.top.length, 200);
      assert.strictEqual(def.data.truncated, true);

      const full = await call('get_compass_product_rank', { rankType: '总榜', pages: 20, limit: 400 });
      assert.strictEqual(full.data.capturedRows, 400);
      assert.strictEqual(full.data.top.length, 400);
      assert.strictEqual(full.data.truncated, false);
      assert.strictEqual(full.data.top[399].rank, 400);
    });

    await checkAsync('E3: get_compass_search_words (20 页=200 词) 与 get_compass_word_products (300 条)', async () => {
      const wordsEnv = await call('get_compass_search_words', { pages: 20 });
      assert.strictEqual(wordsEnv.success, true, wordsEnv.error && wordsEnv.error.message);
      assert.strictEqual(wordsEnv.data.capturedRows, 200);
      assert.strictEqual(wordsEnv.data.total, 200);
      assert.strictEqual(wordsEnv.data.top.length, 200);
      assert.strictEqual(wordsEnv.data.truncated, false);
      assert.strictEqual(wordsEnv.data.top[199].rank, 200);

      const words = Array.from({ length: 10 }, (_, i) => `w${i + 1}`);
      const wpDef = await call('get_compass_word_products', { words, pages: 2 });
      assert.strictEqual(wpDef.success, true, wpDef.error && wpDef.error.message);
      assert.strictEqual(wpDef.data.capturedRows, 300);
      assert.strictEqual(wpDef.data.total, 300);
      assert.strictEqual(wpDef.data.top.length, 200);
      assert.strictEqual(wpDef.data.truncated, true);

      const wpFull = await call('get_compass_word_products', { words, pages: 2, limit: 300 });
      assert.strictEqual(wpFull.data.top.length, 300);
      assert.strictEqual(wpFull.data.truncated, false);
      assert.strictEqual(wpFull.data.top[299].rank, 300);
    });

    await checkAsync('E4a: 末页 atEnd=true 在第 12 页提前终止并保留已抓 120 条', async () => {
      uiMode = 'atEnd12';
      const env = await call('get_compass_product_rank', { rankType: '商品卡榜', categoryId: '4', pages: 20 });
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.capturedRows, 120);
      assert.strictEqual(env.data.top.length, 120);
      assert(env.data.notes.some((n) => /末页/.test(n)), 'notes 应记录末页停止');
    });

    await checkAsync('E4b: 空 productId 不误判为重复页（第 2 页仍完整保留）', async () => {
      uiMode = 'emptyIds';
      const env = await call('get_compass_product_rank', { rankType: '商品卡榜', categoryId: '4', pages: 2 });
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.capturedRows, 20);
      assert.strictEqual(env.data.top.length, 20);
      assert.strictEqual(env.data.notes.length, 0);
    });

    await checkAsync('E4c: 第 3 页首条 productId 与第 2 页相同时触发防重复停止', async () => {
      uiMode = 'dupPage3';
      const env = await call('get_compass_product_rank', { rankType: '商品卡榜', categoryId: '4', pages: 5 });
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.capturedRows, 20);
      assert(env.data.notes.some((n) => /疑似重复/.test(n)), 'notes 应记录疑似重复');
    });

    await checkAsync('E4d: 跨页重叠 productId 自动去重且 rank 连续 1..N', async () => {
      uiMode = 'overlap';
      const env = await call('get_compass_product_rank', { rankType: '商品卡榜', categoryId: '4', pages: 2 });
      assert.strictEqual(env.success, true);
      assert.strictEqual(env.data.capturedRows, 18);
      assert.strictEqual(env.data.top.length, 18);
      assert.deepStrictEqual(env.data.top.map((x) => x.rank), Array.from({ length: 18 }, (_, i) => i + 1));
    });
  } finally {
    probe.close();
    await new Promise((resolve) => server.close(resolve));
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }

  console.log(`\n[top200-smoke] ${passed} passed, ${failures.length} failed`);
  if (failures.length) {
    for (const f of failures) console.error(`  - ${f.name}: ${f.error}`);
    process.exitCode = 1;
  }
}

main().catch((e) => { console.error('[top200-smoke] 崩溃:', e); process.exitCode = 1; });
