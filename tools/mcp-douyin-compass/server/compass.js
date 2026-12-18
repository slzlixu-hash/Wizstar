#!/usr/bin/env node
/**
 * 4 个 compass 语义工具的真实实现（步骤 5）
 *
 * 链路：bridge.send(CMD) → MV3 SW → content → inject（页面会话 fetch）
 *      → 响应体回传 → parser 归一化 → filter-dsl 二级筛选 → 结构化清单
 *
 * 设计口径：
 *   - 主动采集用 PAGE_FETCH（在页面上下文带会话发站内 GET，可控、可分页、可传参）；
 *     有类目时改用「SET_RULES 注入页面请求 query + SWITCH_TAB_CAPTURE 捕获」：
 *     让页面带自己的一次性签名发请求，只覆盖 industry_id/category_id 等筛选键，不自拼 URL。
 *   - 只回传响应体，绝不接触 Cookie / 凭证；不实现 a_bogus 签名、不绕风控。
 *   - 不写平台业务库（规范 §1.1）；只返回结构化清单，落库由 Wizstar.Api / Agent 决定。
 *   - 所有上游错误归一化成契约码：网络/超时 50001、上游业务拒绝 43010、入参 40001。
 *
 * index.js 通过 optionalRequire 自动接线：构造 ctx 后调用 bind(ctx)。
 */
'use strict';

const parser = require('./parser');
const dsl = require('./filter-dsl');
const { ToolError } = require('./tools');
const { ErrorCodes } = require('./envelope');

const S = parser.SELECTORS;
// 选品榜 UI 驱动超时（三层必须严格递增，否则外层先超时、内层白等）：
//   ① 页面内捕获等待 CAPTURE_WAIT_MS < ② 标签页 SW 超时（sw.js CAPTURE_RACE_MS）< ③ 服务端桥接 BRIDGE_WAIT_MS
// 【2026-11-26 实测调参】正常榜 3-8s，但连续抓取时页面偶发慢加载会到 25s+：
//   60s 太松（必失败场景白等，九榜串行拖到 9 分钟）、25s 太紧（慢榜被误判超时）。
//   取 35s，配合 content 侧「空响应/类目不符提前收网」，正常快、异常不拖。
const CAPTURE_WAIT_MS = 35000;
const BRIDGE_WAIT_MS = 42000;
// 单榜总预算：一次 fetchProductRank 最多花这么久（含降级重试）。
// 超预算立即返回明确错误，不再让单榜把整次九榜拖死。
const RANK_BUDGET_MS = 60000;
// 切榜等待：guardMs 防操作过密被限流；reclickMs 是「目标榜已 active 时先点别榜再切回」的中途等待
// （观星树 2.3.0 用 3-5 秒）；loadMs 给页面加载并发出自动请求的时间。
const TAB_GUARD_MS = 1000;
const TAB_RECLICK_MS = 3000;
const TAB_LOAD_MS = 2000;
const DEFAULT_TOP_LIMIT = 200;
const MAX_TOP_LIMIT = 1000;
const MAX_RANK_PAGES = 20;
const MAX_WORD_RANK_PAGES = 20;
const MAX_WORD_PRODUCTS_PAGES = 5;
let CTX = null;
let categoryCache = null;
/**
 * 类目降级缓存：leafId -> 页面级联真正能选中的有效路径。
 *
 * 背景：罗盘「页面级联」的可选末级与它 API 返回的类目树不完全一致。
 * 例如「母婴宠物/宠物生活/宠物服饰及配件/宠物服装」在 API 里是叶子，
 * 但在页面级联里只能展开、点不选中 → 页面始终按上级发请求 → 43010。
 * 首次遇到这种叶子时自动降级到最近可选上级并成功采集，之后同一次运行里
 * 其余 8 个榜直接复用降级后的路径，不必每个榜都先白等 25 秒。
 *
 * 【必须带 TTL】「点得到但页面按上级发请求」这种失败有一定偶发性（页面还在加载 /
 * 类目树未展开完）。永久缓存会把一个本来可选的叶子误判成不可选，导致后续所有抓取
 * 都静默用上级类目（范围变大且不会自我纠正）。10 分钟后过期重探即可自愈。
 */
const DOWNGRADE_TTL_MS = 10 * 60 * 1000;
const downgradeCache = new Map(); // leafId -> { path, at }

/** 读取未过期的降级路径；过期即丢弃（下次重新探测）。 */
function readDowngrade(leafId) {
  const entry = downgradeCache.get(leafId);
  if (!entry) return null;
  if (Date.now() - entry.at > DOWNGRADE_TTL_MS) {
    downgradeCache.delete(leafId);
    return null;
  }
  return entry.path;
}

function bind(ctx) {
  CTX = ctx;
}

function bridge() {
  if (!CTX || !CTX.bridge) {
    throw new ToolError(ErrorCodes.NetworkError, 'WS 桥接未就绪（步骤 2 未接线）');
  }
  return CTX.bridge;
}

/** 探针主动上报的捕获事件：只做首屏兜底缓存，不触发任何业务写入。 */
const captureCache = new Map(); // ruleId -> { data, meta, at }
function onFrames(message) {
  if (!message || message.type !== 'EVENT' && message.type !== 'CAPTURE') return;
  if (message.event === 'login') return;
  const ruleId = message.ruleId || (message.meta && message.meta.ruleId);
  const data = message.data !== undefined ? message.data : (message.payload && message.payload.data);
  if (!ruleId || data === undefined) return;
  captureCache.set(ruleId, { data, meta: message.meta || null, at: Date.now() });
}

// ------------------------------------------------------------- 基础工具

/** selectors.json 里既有绝对 URL（榜单 match.url），也有以 / 开头的相对路径；统一归一化。 */
function absoluteUrl(raw) {
  const value = String(raw || '');
  if (/^https?:\/\//i.test(value)) return value;
  return S.site + (value.startsWith('/') ? value : '/' + value);
}

function buildUrl(base, query) {
  const u = new URL(absoluteUrl(base));
  for (const [key, value] of Object.entries(query || {})) {
    if (value === null || value === undefined || value === '') continue;
    if (Array.isArray(value)) {
      u.searchParams.delete(key);
      for (const v of value) u.searchParams.append(key, String(v));
    } else {
      u.searchParams.set(key, String(value));
    }
  }
  return u.toString();
}

/** 发起一次站内 GET 并解析 JSON；把上游错误归一化成契约码。 */
async function fetchJson(url, label, opts = {}) {
  const init = opts && opts.viaXhr ? { method: 'GET', viaXhr: true } : { method: 'GET' };
  let result;
  for (let attempt = 0; attempt < 2; attempt += 1) {
    try {
      result = await bridge().send('PAGE_FETCH', { url, init });
      break;
    } catch (e) {
      const msg = String((e && e.message) || e);
      if (attempt === 0 && /探针重连|旧代际作废|HELLO/.test(msg)) {
        await new Promise((r) => setTimeout(r, 1500));
        continue;
      }
      if (/超时|未连接|MV3|断开|代际/.test(msg)) {
        throw new ToolError(ErrorCodes.NetworkError, `${label}：${msg}`);
      }
      throw new ToolError(ErrorCodes.NetworkError, `${label} 请求失败：${msg}`);
    }
  }
  if (!result || !result.ok) {
    const status = result && result.status ? result.status : 0;
    if (status === 429) throw new ToolError(ErrorCodes.RateLimited, `${label} 触发罗盘限频，请稍后重试`);
    if (status === 401 || status === 403) {
      throw new ToolError(ErrorCodes.PermissionDenied, `${label}：罗盘登录态失效或无权限（HTTP ${status}）`);
    }
    throw new ToolError(ErrorCodes.NetworkError, `${label} 返回 HTTP ${status}：${(result && result.error) || '无响应体'}`);
  }
  let json;
  try { json = JSON.parse(result.body); } catch (_) {
    throw new ToolError(ErrorCodes.BusinessRejected, `${label} 响应不是合法 JSON`);
  }
  // 罗盘各接口的错误码字段不统一：code / status_code / err_no / st。
  // st 较特殊：成功响应可能带 st=1 等标记，只有 >= 10000 才视为业务错误码（如 100008 日期校验失败）。
  const code = Number(parser.firstDefined(json.code, json.status_code, json.err_no));
  const st = Number(json.st);
  const isError = (Number.isFinite(code) && code !== 0 && code !== 200)
    || (Number.isFinite(st) && st >= 10000);
  if (isError) {
    const bad = (Number.isFinite(code) && code !== 0 && code !== 200) ? code : st;
    throw new ToolError(ErrorCodes.BusinessRejected, `${label}：${json.message || json.msg || '上游业务返回 ' + bad}（st=${st || 0}）`);
  }
  return json;
}

/**
 * 方案 A：执行页面操作前先用 URL 定位到目标罗盘页面（已在目标页则零刷新复用，不在则导航并等就绪）。
 */
async function ensurePage(pageKey) {
  const cfg = S.pages && S.pages[pageKey];
  if (!cfg || !cfg.url) return null;
  const timeoutMs = Math.max(30000, (Number(cfg.readyTimeoutMs) || 15000) + 12000);
  let res;
  for (let attempt = 0; attempt < 3; attempt += 1) {
    try {
      res = await bridge().send('ENSURE_PAGE', {
        pageKey,
        name: cfg.name || pageKey,
        url: cfg.url,
        urlMatch: cfg.urlMatch || '',
        readySelectors: cfg.readySelectors || [],
        readyTimeoutMs: Number(cfg.readyTimeoutMs) || 15000
      }, timeoutMs);
      break;
    } catch (e) {
      if (e instanceof ToolError) throw e;
      const msg = String((e && e.message) || e);
      if (attempt < 2 && /探针重连|旧代际作废|HELLO/.test(msg)) {
        await new Promise((r) => setTimeout(r, 1500));
        continue;
      }
      throw new ToolError(ErrorCodes.NetworkError, `定位罗盘页面「${cfg.name || pageKey}」失败：${msg}`);
    }
  }
  if (res && res.loggedIn === false) {
    throw new ToolError(
      ErrorCodes.AuthFailed,
      `罗盘页面未登录或被重定向至验证页（当前页：${res.url || cfg.url}），请先在浏览器完成登录后重试`
    );
  }
  if (res && res.ok === false) {
    throw new ToolError(ErrorCodes.NetworkError, res.error || `定位罗盘页面「${cfg.name || pageKey}」失败`);
  }
  return res || { ok: true, url: cfg.url, loggedIn: true };
}

function normalizeRankType(input) {
  if (!input || typeof input !== 'string') {
    throw new ToolError(ErrorCodes.ValidationError, 'rankType 必须是 9 个榜单名或规则 id 之一');
  }
  if (parser.RULE_BY_RANK.has(input)) return input;
  if (parser.RULE_BY_ID.has(input)) return parser.RULE_BY_ID.get(input).rankType;
  throw new ToolError(
    ErrorCodes.ValidationError,
    `不支持的榜单类型：${input}；可用：${parser.SUPPORTED_RANKS.join(' / ')}`
  );
}

function validateFilters(filters, rankType) {
  if (filters === undefined || filters === null) return {};
  if (typeof filters !== 'object' || Array.isArray(filters)) {
    throw new ToolError(ErrorCodes.ValidationError, 'filters 必须是对象，形如 { 指标字段: 桶下标 }');
  }
  const dict = dsl.fieldsFor(rankType);
  for (const key of Object.keys(filters)) {
    if (!dict[key]) {
      throw new ToolError(
        ErrorCodes.ValidationError,
        `榜单「${rankType}」不支持筛选字段 ${key}；可用：${Object.keys(dict).join(', ') || '（该榜单无二级筛选）'}`
      );
    }
  }
  return filters;
}

/** 解析 top 返回条数上限：limit 优先于 topLimit，默认 200，范围 1~1000。 */
function resolveTopLimit(opts = {}) {
  const raw = (opts && opts.limit !== undefined && opts.limit !== null)
    ? opts.limit
    : (opts && opts.topLimit !== undefined && opts.topLimit !== null ? opts.topLimit : DEFAULT_TOP_LIMIT);
  const n = Number(raw);
  if (!Number.isFinite(n)) return DEFAULT_TOP_LIMIT;
  return Math.max(1, Math.min(Math.floor(n), MAX_TOP_LIMIT));
}

/** 汇总立项摘要：给 Agent 一个可直接决策的精简视图。 */
function summarize(items, extra = {}, opts = {}) {
  const withPrice = items.filter((x) => Number.isFinite(x.priceMinCents));
  const prices = withPrice.map((x) => x.priceMinCents).sort((a, b) => a - b);
  const topLimit = resolveTopLimit(opts);
  const top = items.slice(0, topLimit);
  return {
    total: items.length,
    priceBandCents: prices.length
      ? { min: prices[0], median: prices[Math.floor(prices.length / 2)], max: prices[prices.length - 1] }
      : null,
    top,
    topLimit,
    truncated: items.length > top.length,
    ...extra
  };
}

/** 榜单分页累加：防重复页（仅对比非空首条 productId）+ 跨页 productId 去重。 */
function appendRankPage(all, seenProductIds, pageItems, pageNotes, page, prevFirstProductId) {
  if (!pageItems.length) {
    if (page > 1) pageNotes.push(`第 ${page} 页为空，提前结束`);
    return { stop: true, prevFirstProductId };
  }
  const firstProductId = pageItems[0] && pageItems[0].productId ? String(pageItems[0].productId) : '';
  if (page > 1 && prevFirstProductId && firstProductId && firstProductId === prevFirstProductId) {
    pageNotes.push(`第 ${page} 页疑似重复（与上页首条相同），提前结束`);
    return { stop: true, prevFirstProductId };
  }
  if (page > 1 && pageItems.every((x) => x.productId && seenProductIds.has(x.productId))) {
    pageNotes.push(`第 ${page} 页全部商品已在前页出现，提前结束`);
    return { stop: true, prevFirstProductId };
  }
  for (const item of pageItems) {
    if (item.productId) {
      if (seenProductIds.has(item.productId)) continue;
      seenProductIds.add(item.productId);
    }
    all.push(item);
  }
  return { stop: false, prevFirstProductId: firstProductId };
}

// ------------------------------------------------------------- 1. 类目同步

const CATEGORY_URL = buildUrl(S.category.urlContains, S.category.query || {});

async function syncCategories(args = {}) {
  const force = Boolean(args.forceRefresh);
  if (!force && categoryCache && Date.now() - categoryCache.at < 10 * 60 * 1000) {
    return { ...categoryCache.data, cached: true, cachedAt: new Date(categoryCache.at).toISOString() };
  }

  // 类目树应取「全量、不受当前榜单影响」：罗盘页面停在「同行低退榜」等业务数据缺失的榜时，
  // 类目接口可能返回空。故拉取前先把榜单切回「总榜」（rank_total，类目最全）。
  // switchToTotalRank=false 供内部预热调用跳过切榜，避免打断正在进行的榜单切换。
  if (args.switchToTotalRank !== false) {
    const totalRule = parser.RULE_BY_ID.get('rank_total');
    const totalLabel = (totalRule && totalRule.rankType) || '总榜';
    try {
      await ensurePage('productRank');
      await bridge().send('SWITCH_TAB', { label: totalLabel });
    } catch (e) { /* 切榜失败不阻断类目拉取，仍走后续兜底路径 */ }
  }

  // 首选：向探针要它已拦截缓存的 CATEGORY_DATA（window.__cate_list__）。
  // 罗盘 cate_list 接口必须带业务参数，无参直调返回 100003 并会拖到超时，
  // 而页面自身的类目请求已被扩展拦截并缓存，GET_CATEGORY 直接取这份真实数据。
  let raw = null;
  let source = 'api';
  let firstError = null;
  // 主路径：带最小参数集的站内 GET（实测 level/scene/default_cate_to_level 即可成功，
  // 无参会返回 100003）。实时请求，不依赖页面加载时序与 lastCategory 缓存——扩展重载后仍可用。
  try {
    raw = await fetchJson(CATEGORY_URL, '类目树');
  } catch (e) {
    if (/探针重连|旧代际作废|HELLO/.test(String((e && e.message) || e))) {
      await new Promise((r) => setTimeout(r, 1200));
      try {
        raw = await fetchJson(CATEGORY_URL, '类目树');
      } catch (e2) {
        firstError = e2;
      }
    } else {
      firstError = e;
    }
  }
  if (!raw) {
    // 兜底 1：探针已拦截缓存的类目（GET_CATEGORY 读 content.lastCategory）
    try {
      const captured = await bridge().send('GET_CATEGORY', { timeoutMs: 5000 });
      if (captured && captured.data) { raw = captured.data; source = 'probe'; }
    } catch (e) { /* 落到下一兜底 */ }
  }
  if (!raw) {
    // 兜底 2：服务端 captureCache（扩展主动上报的 CATEGORY_DATA）
    const cached = captureCache.get('category');
    if (cached) { raw = cached.data; source = 'capture'; }
  }
  if (!raw) throw firstError || new ToolError(ErrorCodes.NetworkError, '类目树：所有获取路径均失败');

  const parsed = parser.parseCategories(raw);
  if (!parsed.total) {
    throw new ToolError(ErrorCodes.BusinessRejected, '类目树为空：请确认罗盘页面已登录且有类目权限');
  }
  const data = {
    items: parsed.items,
    total: parsed.total,
    source,
    note: '仅服务内部缓存，不写平台业务库；修原版 storage.category 被覆盖的 Bug'
  };
  categoryCache = { data, at: Date.now() };

  // 顺带缓存原始类目树（按 id 索引），供 UI 驱动选类目反查完整层级路径
  categoryTree = buildCategoryIndex(raw);
  return { ...data, cached: false };
}

// 原始类目树索引：id -> { id, name, parentId, depth, path }，path 为从一级到本级的 id 数组
let categoryTree = new Map();
function buildCategoryIndex(raw) {
  const root = parser.asObject(raw);
  const list = parser.firstArray(parser.getPath(root, S.category.responsePath), root.cate_list, root.data);
  const index = new Map();
  function walk(nodes, parentPath) {
    for (const node of nodes || []) {
      const id = String(parser.firstDefined(node.cate_id, node.id, node.value) || '');
      const name = String(parser.firstDefined(node.cate_name, node.name, node.label) || '');
      if (!id && !name) continue;
      const path = parentPath.concat(id ? [id] : []);
      index.set(id, { id, name, parentId: parentPath.length ? parentPath[parentPath.length - 1] : null, depth: parentPath.length, path });
      const children = node.children || node.sub_cate_list || node.cate_list;
      if (Array.isArray(children) && children.length) walk(children, path);
    }
  }
  walk(list, []);
  return index;
}

/**
 * 把一个 categoryId 解析为级联选择器的逐级 id 路径（一级→叶子）。
 * 支持传任意层级 id：叶子给全路径，中间级给到该级为止（页面会按该级聚合）。
 * 优先用类目树索引精确反查；索引缺失时接受调用方直接传 "a/b/c" 或 "a,b,c" 形式。
 */
function resolveCategoryPath(categoryId) {
  const raw = String(categoryId || '').trim();
  if (!raw) return null;
  if (/[/,]/.test(raw)) return raw.split(/[/,]/).map((x) => x.trim()).filter(Boolean);
  if (categoryTree.has(raw)) return categoryTree.get(raw).path.slice();
  // 兜底：从扁平 items（syncCategories 一定填充）沿 parentId 上溯反查
  const items = (categoryCache && categoryCache.data && categoryCache.data.items) || [];
  const byId = new Map(items.map((x) => [String(x.id), x]));
  const path = [];
  let cur = byId.get(raw);
  let guard = 0;
  while (cur && guard++ < 12) {
    path.unshift(String(cur.id));
    cur = cur.parentId ? byId.get(String(cur.parentId)) : null;
  }
  if (path.length) return path;
  return [raw]; // 索引未加载（如未同步类目）时退化为单级，content 用后缀匹配
}

// ------------------------------------------------------------- 2. 商品榜单

/**
 * 统一解析罗盘可用数据日期窗口。
 * @param {object} cfg selectors 里的 dateRange 配置（url/query/responsePath）
 * @param {string} dateType 日期类型；缺省用 cfg.defaultDateType
 * @param {object} opts 传给 parseDateRange 的额外选项（如 slash）
 */
async function resolveDateRange(cfg, dateType, opts = {}) {
  const type = String(dateType || cfg.defaultDateType || '7');
  const raw = await fetchJson(buildUrl(cfg.url, cfg.query), `${opts.label || '罗盘'}可用数据日期`);
  return parser.parseDateRange(raw, type, {
    responsePath: cfg.responsePath,
    slash: Boolean(opts.slash)
  });
}

/** 日期端点不可用时的降级窗口：按 UTC+8 当天倒推 7 天（或 23→30 天）。 */
function fallbackDateRange(dateType, slash = false) {
  const type = String(dateType || '21');
  const days = type === '23' ? 30 : 7;
  const today = Math.floor(Date.now() / 1000);
  const fmt = (sec) => {
    const s = new Date((sec + 8 * 3600) * 1000).toISOString().slice(0, 19).replace('T', ' ');
    return slash ? s.replace(/-/g, '/') : s;
  };
  return {
    maxDate: fmt(today),
    beginDate: fmt(today - (days - 1) * 86400),
    endDate: fmt(today),
    days,
    dateType: type,
    fallback: true
  };
}

async function fetchProductRank(args = {}) {
  const rankType = normalizeRankType(args.rankType);
  const rule = parser.RULE_BY_RANK.get(rankType);
  const filters = validateFilters(args.filters, rankType);
  const pages = Math.max(1, Math.min(Number(args.pages) || 1, MAX_RANK_PAGES));
  const hasCategory = Boolean(args.categoryId);
  // 0) 方案 A：启动商品榜单抓取前，先通过 URL 定位到「商品卡 -> 商品榜单」页面，再做后续操作
  await ensurePage('productRank');
  // 【根因修复】categoryTree / categoryCache 是内存态，服务重启后为空。
  // 若 MCP 客户端跳过 get_compass_categories 直接选品，resolveCategoryPath 会静默退化为
  // 单级叶子 id → 注入 industry_id=叶子id → 罗盘 total=0（实测 3 榜"OK 却 0 条"）。
  // 因此在解析类目前，若索引为空则按需预热一次类目树（内部实时 GET，不点页面、不写库）。
  if (hasCategory && !categoryTree.size) {
    try { await syncCategories({ switchToTotalRank: false }); } catch (_) { /* 预热失败仍走后缀匹配，不阻断 */ }
  }
  // 类目层级路径：一级为行业（industry_id），其余以逗号拼接为 category_id。
  // 口径与观星树 2.3.0 S() 一致：category[0]→industry_id，category[1..]→category_id。
  const categoryPath = hasCategory ? resolveCategoryPath(args.categoryId) : null;

  // 1) 先解析真实可用日期窗口：商品榜要求 begin_date/end_date（YYYY/MM/DD HH:mm:ss），
  //    缺失时上游返回 100008「日期校验失败」。这是采集成功的前提。
  const rangeCfg = S.productRankDateRange;
  let range = null;
  if (rangeCfg) {
    try {
      range = await resolveDateRange(rangeCfg, args.dateRange, { slash: true, label: '商品榜单' });
    } catch (_) {
      range = fallbackDateRange(args.dateRange || rangeCfg.defaultDateType || '21', true);
    }
    if (!range) range = fallbackDateRange('21', true);
  }

  // 2) 下发拦截规则：由 inject 在 XHR/fetch.open 时把筛选参数注入「页面自身请求」的 query，
  //    保留页面自带的 verifyFp / msToken / a_bogus 等签名参数（观星树 2.3.0 验证过的口径）。
  //    不再靠点击 4 级级联设参——级联点击只改 UI 状态，搜索榜/商品卡榜的自动请求未必跟随。
  const query = {};
  if (hasCategory) {
    const path = categoryPath && categoryPath.length ? categoryPath : [String(args.categoryId)];
    query.industry_id = path[0];
    query.category_id = path.length > 1 ? path.slice(1).join(',') : path[0];
  }
  if (range) {
    query.date_type = range.dateType;
    query.begin_date = range.beginDate;
    query.end_date = range.endDate;
  } else if (args.dateRange) {
    query.date_type = args.dateRange;
  }
  if (!query.rank_data_type) query.rank_data_type = '1';
  if (!query.brand_type) query.brand_type = '-1';

  // 实际注入页面的候选键：观星树 2.3.0 只覆盖 industry_id/category_id/begin_date/end_date。
  // date_type / rank_data_type 仅供无类目的 PAGE_FETCH 自拼参数使用，不注入页面请求。
  const candidateInject = {};
  if (hasCategory) {
    candidateInject.industry_id = query.industry_id;
    candidateInject.category_id = query.category_id;
  }
  if (range) {
    candidateInject.begin_date = range.beginDate;
    candidateInject.end_date = range.endDate;
  }

  // 观星树按榜裁剪矩阵：每个榜只吃自己支持的筛选项（见 selectors.json 的 injectParams）。
  // 例：退款榜不吃行业类目、短视频榜不吃品牌/价格带、实时榜不吃类目/时间。
  // 未被该榜声明的键一律不注入，避免罗盘返回空数据或页面不再发请求。
  const allowedParams = Array.isArray(rule.injectParams)
    ? rule.injectParams
    : ['industry_id', 'category_id', 'begin_date', 'end_date'];
  const injectQuery = {};
  for (const [key, value] of Object.entries(candidateInject)) {
    if (allowedParams.includes(key)) injectQuery[key] = value;
  }
  // 未注入类目的榜：页面请求里不会有目标叶子 id，必须关闭类目一致性校验，
  // 否则 capture 判定会因 urlHasCategory=false 一直拒绝，表现成「超时」。
  const categoryInjected = Boolean(injectQuery.category_id || injectQuery.industry_id);

  // 【根因修复 2026-11-23】inject 已改为原型级 hook，只在 open 记录 URL、loadend 读响应，
  // 绝不改写 URL/body（改写会让罗盘 SDK 基于原始 URL 算的 a_bogus 失配 → st=11001）。
  // 因此规则只承担「响应捕获」：request.query 必须留空，否则 findRule 的 queryMatches 会因
  // 页面 URL 未含注入值而判定不匹配，导致响应永远不被采信（假性超时）。
  // 类目/筛选改由页面 UI 驱动（SELECT_CATEGORY 点级联 + 榜单自带 query），保留完整签名。
  try {
    await bridge().send('SET_RULES', {
      rules: [{ id: rule.id, match: rule.match, request: { query: {}, body: {} }, captureResponse: true }]
    });
  } catch (_) { /* 规则下发失败不阻断 */ }

  // 统一 UI 驱动模式（无论是否指定 categoryId）：
  // 有类目时先 SELECT_CATEGORY，再 SWITCH_TAB_CAPTURE + NEXT_PAGE_CAPTURE；
  // 无类目时先 CLEAR_CATEGORY（清空残留级联），再 SWITCH_TAB_CAPTURE + NEXT_PAGE_CAPTURE（expectedCategoryId: null）。
  let tab = null;

  const all = [];
  const pageNotes = [];
  let dataSource = 'ui-driven-capture';
  let driveInfo = null;
  // 类目降级事实（hasCategory 分支内赋值，结果信封里回传）：null = 精确按所选类目采集。
  let categoryFallback = null;
  const responsePaths = rule.responsePaths || (rule.responsePath ? [rule.responsePath] : ['data.data_result']);
  const pageNoOf = (meta) => {
    try { return Number(new URL(meta && meta.url || '').searchParams.get('page_no')) || 0; }
    catch (_) { return 0; }
  };

  function throwSwitchCaptureError(switched, driveErr, fallbackMsg) {
    const status = Number(switched && switched.status);
    const diag = Array.isArray(switched && switched.diagnostics) ? switched.diagnostics : [];
    const hit429 = status === 429 || diag.some((d) => Number(d && d.status) === 429);
    if (hit429) {
      throw new ToolError(ErrorCodes.RateLimited, `${rankType} 触发罗盘限频，请稍后重试`);
    }
    const hitAuth = status === 401 || status === 403 || diag.some((d) => Number(d && d.status) === 401 || Number(d && d.status) === 403);
    if (hitAuth) {
      throw new ToolError(ErrorCodes.PermissionDenied, `${rankType}：罗盘登录态失效或无权限`);
    }
    const detail = diag.length ? '；响应诊断=' + JSON.stringify(diag) : '';
    throw new ToolError(
      ErrorCodes.BusinessRejected,
      ((switched && switched.error) || driveErr || fallbackMsg || '切榜后未捕获到榜单响应') + detail
    );
  }

  if (hasCategory) {
    // ── UI 驱动模式：罗盘榜单强依赖一次性反爬签名（a_bogus），任何对 URL 的服务端/注入式改写
    //    都会导致验签失败 st=11001。正解是驱动页面 UI 点级联选类目，让页面自己带完整签名发请求，
    //    inject 原型 hook 只在 loadend 读真实响应。类目只点一次（扩展端 skipIfPrimed 幂等）。
    let path = categoryPath && categoryPath.length ? categoryPath : [String(args.categoryId)];
    let leafId = path[path.length - 1];

    // ── 自动降级（防「点了但选不中」）─────────────────────────────────────────
    // 罗盘「页面级联」的可选末级与它 API 返回的类目树不完全一致：典型如
    // 「母婴宠物/宠物生活/宠物服饰及配件/宠物服装」——API 里是叶子，页面里只能展开、
    // 点不选中，页面就始终按上级类目发请求 → 捕获到上级数据 → 43010。
    // 处理原则：宁可取到「上级类目」的真实数据并明确标注，也绝不静默返回错类目的商品。
    const requestedPath = path.slice();
    const requestedLeafId = String(requestedPath[requestedPath.length - 1]);
    // categoryFallback 在外层声明（结果信封要用），这里只初始化降级轨迹。
    const fallbackTrail = [];
    const budgetMs = Math.min(
      Math.max(Number(args.budgetMs) || RANK_BUDGET_MS, 8000),
      RANK_BUDGET_MS * 2
    );
    const deadline = Date.now() + budgetMs;
    const minDepth = Math.max(1, Math.min(Number(args.minCategoryDepth) || 2, path.length));
    const maxDowngrade = Number.isFinite(Number(args.maxCategoryDowngrade))
      ? Math.max(0, Number(args.maxCategoryDowngrade))
      : 3;

    const cachedDowngrade = readDowngrade(requestedLeafId);
    if (cachedDowngrade && cachedDowngrade.length && cachedDowngrade.length < path.length) {
      // 本次运行已探明这个叶子选不中：直接用降级路径，省掉每榜一次的超时白等。
      fallbackTrail.push({ from: requestedLeafId, reason: '复用本次运行已探明的降级路径' });
      path = cachedDowngrade.slice();
      leafId = path[path.length - 1];
    }

    let drive = null;
    let switched = null;
    for (let attempt = 0; ; attempt++) {
      // 单榜总预算：降级重试不能无限叠加，否则九榜串行又会回到分钟级。
      if (Date.now() > deadline) {
        throw new ToolError(
          ErrorCodes.NetworkError,
          `「${rankType}」采集超出单榜预算 ${budgetMs}ms（类目=${leafId}）；已停止以免拖垮整次抓取`
        );
      }

      // ① 点级联选类目（ensureOnly：只确保选中，不在此捕获；数据由切榜时捕获）。
      drive = null;
      if (categoryInjected) {
        try {
          drive = await bridge().send('SELECT_CATEGORY', {
            path, ruleId: rule.id, timeoutMs: CAPTURE_WAIT_MS,
            responsePaths, expectedCategoryId: leafId,
            ensureOnly: true, skipIfPrimed: true
          }, BRIDGE_WAIT_MS);
        } catch (e) {
          throw new ToolError(
            ErrorCodes.NetworkError,
            `UI 驱动选类目失败：${e && e.message || e}（请确认罗盘页面已登录并停在商品榜单页）`
          );
        }
      }

      // ② 切榜 + 捕获切榜时页面自动发出的目标榜请求（页面自带完整签名与类目）。
      //    组合指令内部「先注册等待器 → 切榜前等待 → 切榜 → 加载等待」。
      //    【注意】不吃类目的榜（如退后购买榜/同行低退榜）categoryInjected=false → drive=null，
      //    这类榜同样必须切榜，否则一条请求都发不出去。只有「点类目明确失败」时才跳过切榜。
      switched = null;
      if (!drive || drive.ok) {
        try {
          switched = await bridge().send('SWITCH_TAB_CAPTURE', {
            label: rankType, ruleId: rule.id, timeoutMs: CAPTURE_WAIT_MS,
            responsePaths,
            expectedCategoryId: categoryInjected ? leafId : null,
            guardMs: TAB_GUARD_MS, reclickMs: TAB_RECLICK_MS, loadMs: TAB_LOAD_MS
          }, BRIDGE_WAIT_MS);
        } catch (e) {
          throw new ToolError(
            ErrorCodes.NetworkError,
            `切换「${rankType}」失败：${e && e.message || e}`
          );
        }
      }

      if (switched && switched.ok && switched.captured && switched.captured.data) break;

      // ③ 只有「类目在页面级联里选不中」这种失败才值得降级；其它失败降级也救不了。
      const driveErr = String((drive && drive.error) || '');
      const switchErr = String((switched && switched.error) || '');
      const selectMissing = /级联中未找到 id=|缺少类目路径/.test(driveErr);
      const categoryMismatch = Boolean(switched && switched.categoryMismatch)
        || /上级类目数据/.test(switchErr)
        || selectMissing;
      if (!categoryMismatch) {
        // 类目残留是数据正确性问题：明确业务拒绝，绝不静默采信上级类目数据。
        // diagnostics 是扩展端捕获判定摘要（仅 URL 路径/参数键名/数据形态，无凭证）。
        throwSwitchCaptureError(switched, driveErr, '切榜后未捕获到榜单响应');
      }

      if (!(attempt < maxDowngrade && path.length > minDepth)) {
        const why = selectMissing ? driveErr : (switchErr || '页面始终按上级类目返回数据');
        throw new ToolError(
          ErrorCodes.BusinessRejected,
          `类目 ${requestedLeafId} 在罗盘页面级联中无法选中（已尝试降级 ${fallbackTrail.length} 级仍未成功）：${why}；` +
          '请改用该榜支持的上级类目，或在罗盘页面上手动确认该类目是否可选'
        );
      }

      // 降级一级：去掉末级，改用上级类目采集（上级在页面级联里一定可选）。
      fallbackTrail.push({
        from: String(leafId),
        to: String(path[path.length - 2]),
        reason: selectMissing ? '页面级联无此级' : '页面只筛到上级类目'
      });
      path = path.slice(0, -1);
      leafId = path[path.length - 1];
    }

    if (fallbackTrail.length) {
      categoryFallback = {
        requestedId: requestedLeafId,
        requestedPath: requestedPath.slice(),
        usedId: String(leafId),
        usedPath: path.slice(),
        droppedLevels: requestedPath.length - path.length,
        trail: fallbackTrail,
        reason: '该类目在罗盘页面级联中无法选中，已自动降级到最近可选的上级类目采集；'
          + '数据范围比所选类目大（会混入同级其它商品），请以 categoryFallback 为准'
      };
      downgradeCache.set(requestedLeafId, { path: path.slice(), at: Date.now() });
    }
    driveInfo = {
      strategy: 'ui-driven-capture',
      path,
      effectivePath: path,
      allowedParams,
      categoryInjected,
      walked: drive && drive.walked || [],
      primed: Boolean(drive && drive.primed),
      switched: switched.switched || null,
      categoryMatched: switched.categoryMatched !== false,
      // 降级事实必须随结果回传：调用方（Agent / 界面）要明确告诉用户
      // 「你要的叶子选不中，这批数据是上级类目范围」，绝不能让用户误以为是精确类目。
      categoryFallback,
      note: categoryInjected
        ? (categoryFallback
          ? '该类目在页面级联中不可选，已降级到上级类目采集（结果含 categoryFallback 标注）'
          : 'UI 点级联选类目（一次、幂等），页面自带完整 a_bogus 签名；原型 hook 只读响应，零 URL 改写')
        : '该榜按观星树矩阵不吃类目；已关闭类目一致性校验，按榜单原生口径取数'
    };
    dataSource = 'ui-driven-capture';

    // 首屏捕获数据即目标类目真实响应；解析归一化
    let raw = switched.captured.data;
    let parsed = parser.$$(rankType, raw, { rankOffset: all.length });
    let items = parsed.items;
    try {
      const dom = await bridge().send('READ_PRICES', {
        expectedTitles: items.slice(0, 5).map((x) => x.title).filter(Boolean)
      });
      items = parser.pricesFromDom(items, dom);
    } catch (_) { /* DOM 不可用时保留 API 价格 */ }
    const seenProductIds = new Set();
    let prevFirstProductId = '';
    {
      const step1 = appendRankPage(all, seenProductIds, items, pageNotes, 1, prevFirstProductId);
      prevFirstProductId = step1.prevFirstProductId;
    }

    // 逐页翻页：桥接是串行队列，不能把 WAIT_CAPTURE 与 NEXT_PAGE 分开下发（会死锁）。
    // NEXT_PAGE_CAPTURE 组合指令在页面内先注册捕获再点下一页，一次返回新页响应。
    let before = pageNoOf(switched.captured.meta) || 1;
    for (let page = 2; page <= pages; page++) {
      let next;
      try {
        next = await bridge().send('NEXT_PAGE_CAPTURE', {
          ruleId: rule.id, before, timeoutMs: CAPTURE_WAIT_MS,
          responsePaths, expectedCategoryId: categoryInjected ? leafId : null
        }, BRIDGE_WAIT_MS);
      } catch (e) {
        pageNotes.push(`第 ${page} 页翻页失败：${e && e.message || e}`);
        break;
      }
      if (!next || !next.ok) {
        pageNotes.push((next && next.error) || `第 ${page} 页无法继续`);
        break;
      }
      const p = parser.$$(rankType, next.captured.data, { rankOffset: all.length });
      let pageItems = p.items;
      try {
        const dom = await bridge().send('READ_PRICES', {
          expectedTitles: pageItems.slice(0, 5).map((x) => x.title).filter(Boolean)
        });
        pageItems = parser.pricesFromDom(pageItems, dom);
      } catch (_) { /* 保留 API 价格 */ }
      const step = appendRankPage(all, seenProductIds, pageItems, pageNotes, page, prevFirstProductId);
      prevFirstProductId = step.prevFirstProductId;
      if (step.stop) break;
      before = Number(next.pageNo) || (before + 1);
    }
  } else {
    // ── 无类目：同样走 UI 驱动捕获（CLEAR_CATEGORY + SWITCH_TAB_CAPTURE + NEXT_PAGE_CAPTURE, expectedCategoryId: null），
    //    避免无签名 PAGE_FETCH 触发 st=11001 / st=621000704。
    try {
      await bridge().send('CLEAR_CATEGORY', {}, 5000);
    } catch (_) { /* 兼容未重载扩展或无级联清零按钮 */ }

    let switched = null;
    try {
      switched = await bridge().send('SWITCH_TAB_CAPTURE', {
        label: rankType,
        ruleId: rule.id,
        timeoutMs: CAPTURE_WAIT_MS,
        responsePaths,
        expectedCategoryId: null,
        guardMs: TAB_GUARD_MS,
        reclickMs: TAB_RECLICK_MS,
        loadMs: TAB_LOAD_MS
      }, BRIDGE_WAIT_MS);
    } catch (e) {
      throw new ToolError(ErrorCodes.NetworkError, `切换「${rankType}」失败：${e && e.message || e}`);
    }

    if (!switched || !switched.ok || !switched.captured || !switched.captured.data) {
      throwSwitchCaptureError(switched, null, `${rankType} 切榜后未捕获到榜单响应`);
    }

    tab = switched.switched || { ok: true, label: rankType };
    driveInfo = {
      strategy: 'ui-driven-capture',
      path: [],
      effectivePath: [],
      allowedParams,
      categoryInjected: false,
      walked: [],
      primed: false,
      switched: tab,
      categoryMatched: true,
      categoryFallback: null,
      note: '未指定类目；UI 驱动切榜/翻页捕获页面自身签名响应（零 URL 改写）'
    };
    dataSource = 'ui-driven-capture';

    const parsed1 = parser.$$(rankType, switched.captured.data, { rankOffset: all.length });
    let items1 = parsed1.items;
    try {
      const dom = await bridge().send('READ_PRICES', {
        expectedTitles: items1.slice(0, 5).map((x) => x.title).filter(Boolean)
      });
      items1 = parser.pricesFromDom(items1, dom);
    } catch (_) { /* DOM 不可用保留 API 价格 */ }

    const seenProductIds = new Set();
    let prevFirstProductId = '';
    const step1 = appendRankPage(all, seenProductIds, items1, pageNotes, 1, prevFirstProductId);
    prevFirstProductId = step1.prevFirstProductId;

    let before = pageNoOf(switched.captured.meta) || 1;
    for (let page = 2; page <= pages; page++) {
      let next;
      try {
        next = await bridge().send('NEXT_PAGE_CAPTURE', {
          ruleId: rule.id,
          before,
          timeoutMs: CAPTURE_WAIT_MS,
          responsePaths,
          expectedCategoryId: null
        }, BRIDGE_WAIT_MS);
      } catch (e) {
        pageNotes.push(`第 ${page} 页翻页失败：${e && e.message || e}`);
        break;
      }
      if (!next || !next.ok || !next.captured || !next.captured.data) {
        pageNotes.push((next && next.error) || `第 ${page} 页无法继续`);
        break;
      }
      const p = parser.$$(rankType, next.captured.data, { rankOffset: all.length });
      let pageItems = p.items;
      try {
        const dom = await bridge().send('READ_PRICES', {
          expectedTitles: pageItems.slice(0, 5).map((x) => x.title).filter(Boolean)
        });
        pageItems = parser.pricesFromDom(pageItems, dom);
      } catch (_) { /* 保留 API 价格 */ }
      const step = appendRankPage(all, seenProductIds, pageItems, pageNotes, page, prevFirstProductId);
      prevFirstProductId = step.prevFirstProductId;
      if (step.stop) break;
      before = Number(next.pageNo) || (before + 1);
    }
  }

  all.forEach((item, idx) => { item.rank = idx + 1; });
  const filtered = dsl.applySecondFilter(all, filters, { rankType });
  return summarize(filtered.items, {
    rankType,
    ruleId: rule.id,
    pagesRequested: pages,
    capturedRows: all.length,
    droppedByFilter: filtered.dropped,
    appliedFilters: filtered.applied,
    tab,
    dateRange: range,
    appliedQuery: query,
    drive: driveInfo,
    categoryFallback,
    categoryEffectiveId: categoryFallback ? categoryFallback.usedId : (args.categoryId || null),
    notes: pageNotes,
    dataSource,
    note: hasCategory
      ? '页面请求 query 注入类目 + 捕获页面自身签名响应；仅返回结构化清单，未写业务库（规范 §1.1）'
      : '仅返回结构化清单；未写入任何业务库（规范 §1.1）'
  }, { limit: args.limit, topLimit: args.topLimit });
}

// ------------------------------------------------------------- 3. 搜索词分析

const DATE_RANGE_URL = absoluteUrl(S.searchAnalysis.dateRange.url);
const WORD_RANK_URL = absoluteUrl(S.searchAnalysis.wordRank.url);

async function fetchSearchWords(args = {}) {
  const filters = validateFilters(args.filters, '搜索词分析');
  const pages = Math.max(1, Math.min(Number(args.pages) || 1, MAX_WORD_RANK_PAGES));
  const dateType = String(args.dateRange || '7');

  // 先定位到「搜索 -> 搜索词分析」页面，再取日期与搜词榜
  await ensurePage('searchAnalysis');

  let range;
  try {
    const rawRange = await fetchJson(
      buildUrl(DATE_RANGE_URL, S.searchAnalysis.dateRange.query),
      '罗盘可用数据日期'
    );
    range = parser.parseDateRange(rawRange, dateType);
  } catch (e) {
    throw new ToolError(ErrorCodes.NetworkError, `搜索词分析依赖最新数据日期：${e.message}`);
  }
  if (!range) {
    throw new ToolError(ErrorCodes.BusinessRejected, '罗盘未返回可用数据日期（data_range_map 为空）');
  }

  const wordRankCfg = S.searchAnalysis.wordRank;
  const wordRankRuleId = wordRankCfg.id || 'search_word_rank';
  const wordRankResponsePaths = [wordRankCfg.responsePath];
  try {
    await bridge().send('SET_RULES', {
      rules: [{
        id: wordRankRuleId,
        match: wordRankCfg.match || { url: wordRankCfg.url },
        request: { query: {}, body: {} },
        captureResponse: true
      }]
    });
  } catch (_) { /* 规则下发失败不阻断 */ }

  const all = [];
  const pageNotes = [];
  const seenWords = new Set();
  let prevFirstWord = '';
  let dataSource = 'ui-driven-capture';

  function appendWordPage(parsed, page) {
    const pageItems = (parsed && parsed.items) || [];
    if (!pageItems.length) { pageNotes.push(`第 ${page} 页为空，提前结束`); return false; }
    const firstWord = pageItems[0] && pageItems[0].word ? String(pageItems[0].word) : '';
    if (page > 1 && prevFirstWord && firstWord && firstWord === prevFirstWord) {
      pageNotes.push(`第 ${page} 页疑似重复（与上页首词相同），提前结束`);
      return false;
    }
    if (page > 1 && pageItems.every((x) => x.word && seenWords.has(x.word))) {
      pageNotes.push(`第 ${page} 页全部搜索词已在前页出现，提前结束`);
      return false;
    }
    for (const item of pageItems) {
      if (item.word) {
        if (seenWords.has(item.word)) continue;
        seenWords.add(item.word);
      }
      all.push(item);
    }
    prevFirstWord = firstWord;
    return true;
  }

  let uiCapture = null;
  let uiFallbackNeeded = false;
  try {
    uiCapture = await bridge().send('CAPTURE_SEARCH_WORDS', {
      ruleId: wordRankRuleId,
      timeoutMs: CAPTURE_WAIT_MS,
      responsePaths: wordRankResponsePaths,
      freshMs: 12000
    }, BRIDGE_WAIT_MS);
  } catch (e) {
    uiFallbackNeeded = true;
    pageNotes.push(`UI 捕获搜词榜降级 XHR：${e && e.message || e}`);
  }

  if (uiCapture && uiCapture.ok && uiCapture.captured && uiCapture.captured.data) {
    const parsed1 = parser.parseWordRank(uiCapture.captured.data, { rankOffset: all.length });
    const keepGoing = appendWordPage(parsed1, 1);
    if (keepGoing) {
      let before = 1;
      try {
        before = Number(new URL((uiCapture.captured.meta && uiCapture.captured.meta.url) || '').searchParams.get('page_no')) || 1;
      } catch (_) { before = 1; }
      for (let page = 2; page <= pages; page++) {
        let next;
        try {
          next = await bridge().send('NEXT_PAGE_CAPTURE', {
            ruleId: wordRankRuleId,
            before,
            timeoutMs: CAPTURE_WAIT_MS,
            responsePaths: wordRankResponsePaths,
            expectedCategoryId: null
          }, BRIDGE_WAIT_MS);
        } catch (e) {
          pageNotes.push(`第 ${page} 页翻页失败：${e && e.message || e}`);
          break;
        }
        if (!next || !next.ok || !next.captured || !next.captured.data) {
          pageNotes.push((next && next.error) || `第 ${page} 页无法继续`);
          break;
        }
        const parsedN = parser.parseWordRank(next.captured.data, { rankOffset: all.length });
        if (!appendWordPage(parsedN, page)) break;
        before = Number(next.pageNo) || (before + 1);
      }
    }
  } else {
    if (!uiFallbackNeeded && uiCapture && uiCapture.error) {
      pageNotes.push(`UI 捕获未命中，改走页面 XHR：${uiCapture.error}`);
    }
    dataSource = 'xhr-page-session';
    for (let page = 1; page <= pages; page++) {
      const q = {
        ...wordRankCfg.queryTemplate,
        date_type: range.dateType,
        begin_date: range.beginDate,
        end_date: range.endDate,
        page_no: page,
        page_size: wordRankCfg.pageSize
      };
      if (args.categoryId) {
        q.industry_id = args.categoryId;
        q.cate_id = args.categoryId;
        q.category_id = args.categoryId;
        q.total_cate_id = args.categoryId;
      }
      let parsed;
      try {
        parsed = parser.parseWordRank(
          await fetchJson(buildUrl(WORD_RANK_URL, q), `搜索词榜第 ${page} 页`, { viaXhr: true }),
          { rankOffset: all.length }
        );
      } catch (e) {
        if (page === 1) throw e;
        pageNotes.push(`第 ${page} 页跳过：${e.message}`);
        break;
      }
      if (!appendWordPage(parsed, page)) break;
    }
  }

  all.forEach((item, idx) => { item.rank = idx + 1; });
  const filtered = dsl.applySecondFilter(all, filters, { rankType: '搜索词分析' });
  return {
    ...summarize(filtered.items, { kind: 'search_words' }, { limit: args.limit, topLimit: args.topLimit }),
    dateRange: range,
    capturedRows: all.length,
    droppedByFilter: filtered.dropped,
    appliedFilters: filtered.applied,
    dataSource,
    notes: pageNotes,
    note: '词列表可直接作为 get_compass_word_products 的 words 入参'
  };
}

// ------------------------------------------------------------- 4. 词下商品

const WORD_PRODUCTS_URL = absoluteUrl(S.searchAnalysis.wordProducts.url);

async function fetchWordProducts(args = {}) {
  const words = Array.isArray(args.words) ? args.words.filter((w) => typeof w === 'string' && w.trim()) : [];
  if (!words.length) throw new ToolError(ErrorCodes.ValidationError, 'words 不能为空');
  const filters = validateFilters(args.filters, '搜索词分析');
  const pages = Math.max(1, Math.min(Number(args.pages) || 1, MAX_WORD_PRODUCTS_PAGES));

  // 先定位到「搜索 -> 搜索词分析」页面，再拉取词下商品
  await ensurePage('searchAnalysis');

  const wordProductsCfg = S.searchAnalysis.wordProducts;
  const wordProductsRuleId = wordProductsCfg.id || 'search_word_products';
  const wordProductsResponsePaths = [wordProductsCfg.responsePath];
  try {
    await bridge().send('SET_RULES', {
      rules: [{
        id: wordProductsRuleId,
        match: wordProductsCfg.match || { url: wordProductsCfg.url },
        request: { query: {}, body: {} },
        captureResponse: true
      }]
    });
  } catch (_) { /* 规则下发失败不阻断 */ }

  const all = [];
  const perWord = [];
  let dataSource = 'ui-driven-capture';
  for (const word of words) {
    let wordTotal = 0;
    let wordError = null;
    let uiCapture = null;
    try {
      uiCapture = await bridge().send('CAPTURE_WORD_PRODUCTS', {
        word,
        ruleId: wordProductsRuleId,
        timeoutMs: CAPTURE_WAIT_MS,
        responsePaths: wordProductsResponsePaths
      }, BRIDGE_WAIT_MS);
    } catch (_) {
      uiCapture = null;
    }

    if (uiCapture && uiCapture.ok && uiCapture.captured && uiCapture.captured.data) {
      const parsed1 = parser.parseWordProducts(uiCapture.captured.data, word, { rankOffset: all.length });
      all.push(...parsed1.items);
      wordTotal += parsed1.items.length;
      if (parsed1.items.length > 0 && pages > 1) {
        let before = 1;
        try {
          before = Number(new URL((uiCapture.captured.meta && uiCapture.captured.meta.url) || '').searchParams.get('page_no')) || 1;
        } catch (_) { before = 1; }
        for (let page = 2; page <= pages; page++) {
          let next;
          try {
            next = await bridge().send('NEXT_PAGE_CAPTURE', {
              ruleId: wordProductsRuleId,
              before,
              timeoutMs: CAPTURE_WAIT_MS,
              responsePaths: wordProductsResponsePaths,
              expectedCategoryId: null
            }, BRIDGE_WAIT_MS);
          } catch (_) {
            break;
          }
          if (!next || !next.ok || !next.captured || !next.captured.data) break;
          const parsedN = parser.parseWordProducts(next.captured.data, word, { rankOffset: all.length });
          all.push(...parsedN.items);
          wordTotal += parsedN.items.length;
          if (!parsedN.items.length) break;
          before = Number(next.pageNo) || (before + 1);
        }
      }
    } else {
      dataSource = 'xhr-page-session';
      for (let page = 1; page <= pages; page++) {
        const q = {
          ...wordProductsCfg.queryTemplate,
          query: word,
          page_no: page,
          page_size: wordProductsCfg.pageSize
        };
        if (args.categoryId) q.cate_id_list = [args.categoryId];
        let parsed;
        try {
          parsed = parser.parseWordProducts(
            await fetchJson(buildUrl(WORD_PRODUCTS_URL, q), `「${word}」词下商品第 ${page} 页`, { viaXhr: true }),
            word,
            { rankOffset: all.length }
          );
        } catch (e) {
          if (page === 1) wordError = e.message;
          break;
        }
        all.push(...parsed.items);
        wordTotal += parsed.items.length;
        if (!parsed.items.length) break;
      }
    }
    perWord.push(wordError ? { word, error: wordError, total: 0 } : { word, total: wordTotal });
  }

  all.forEach((item, idx) => { item.rank = idx + 1; });
  const filtered = dsl.applySecondFilter(all, filters, { rankType: '搜索词分析' });
  return {
    ...summarize(filtered.items, { kind: 'word_products' }, { limit: args.limit, topLimit: args.topLimit }),
    perWord,
    capturedRows: all.length,
    droppedByFilter: filtered.dropped,
    appliedFilters: filtered.applied,
    dataSource,
    note: 'priceMinCents/priceMaxCents 单位为分；priceYuan 为展示用元值'
  };
}

module.exports = {
  DEFAULT_TOP_LIMIT,
  MAX_TOP_LIMIT,
  MAX_RANK_PAGES,
  MAX_WORD_RANK_PAGES,
  MAX_WORD_PRODUCTS_PAGES,
  resolveTopLimit,
  summarize,
  bind,
  onFrames,
  syncCategories,
  fetchProductRank,
  fetchSearchWords,
  fetchWordProducts,
  captureCache
};
