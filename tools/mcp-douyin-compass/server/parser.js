#!/usr/bin/env node
/**
 * 响应归一化（平移观星树 main.full.pretty.js:35422-35482、36489-36556）
 *
 * 核心：
 *   $$  榜单 API 响应 → 统一商品结构（9 榜各自响应数组路径 + 指标 _min/_max）
 *   V0  词下商品指标区间（index_values.extra_value.lower/upper）
 *   V1  搜索词榜单归一化（cell_info.query.value.value_str）
 *   V2  类目树（data.cate_list）
 *
 * 价格修正（原版 Bug）：
 *   - 原版 Q$ 无论区间文本还是候选取值都取 min，把「¥100-200」记成 100、
 *     且实时榜兜底硬编码 0.01（元/分语义未闭合）。
 *   - 本实现统一输出「分」单位的三个字段：priceMinCents / priceSuggestedCents / priceMaxCents；
 *     区间价保留 min 与 max，建议价取 DOM 或 seller 建议价，绝不硬编码。
 *   - pricesFromDom() 用 content.js 的 DOM 读数覆盖/校正（区间价拆 min/suggested）。
 */
'use strict';

const fs = require('fs');
const path = require('path');

const SELECTORS = JSON.parse(fs.readFileSync(path.join(__dirname, 'selectors.json'), 'utf8'));
const RULE_BY_RANK = new Map(SELECTORS.rankRules.map((r) => [r.rankType, r]));
const RULE_BY_ID = new Map(SELECTORS.rankRules.map((r) => [r.id, r]));

const SUPPORTED_RANKS = SELECTORS.rankRules.map((r) => r.rankType);

// ------------------------------------------------------------- 通用取值工具

function getPath(obj, dotted) {
  if (!obj || !dotted) return undefined;
  return String(dotted).split('.').reduce((acc, key) => {
    if (acc === null || acc === undefined) return undefined;
    if (Array.isArray(acc) && /^\d+$/.test(key)) return acc[Number(key)];
    return acc[key];
  }, obj);
}

function firstDefined(...values) {
  for (const v of values) if (v !== undefined && v !== null && v !== '') return v;
  return undefined;
}

function firstArray(...values) {
  for (const v of values) if (Array.isArray(v)) return v;
  return [];
}

function asObject(value) {
  if (!value) return {};
  if (typeof value === 'string') {
    try { return JSON.parse(value); } catch (_) { return {}; }
  }
  return typeof value === 'object' ? value : {};
}

function toNumber(value) {
  const n = Number(value);
  return Number.isFinite(n) ? n : null;
}

/** 从 index_values.extra_value 或 value_range 抽区间（原版 r 工具）。 */
function extractRange(node) {
  if (!node || typeof node !== 'object') return { min: null, max: null };
  const indexValues = node.index_values || node.indexValues || {};
  const extra = indexValues.extra_value || indexValues.extraValue || {};
  if (extra.unauthorized === true || extra.unauthorized === 'true') return { min: null, max: null };

  const lower = extra.lower !== undefined ? extra.lower : (extra.min !== undefined ? extra.min : null);
  const upper = extra.upper !== undefined ? extra.upper : (extra.max !== undefined ? extra.max : null);
  // 注意：toNumber(null) === 0（Number(null)=0），必须先判空，否则会把空值误当 0，
  // 进而跳过下面的 value_range 分支，导致真实指标全被解析成 0。
  let min = (lower === null || lower === undefined)
    ? null
    : toNumber(lower && typeof lower === 'object' ? firstDefined(lower.value, lower.val) : lower);
  let max = (upper === null || upper === undefined)
    ? null
    : toNumber(upper && typeof upper === 'object' ? firstDefined(upper.value, upper.val) : upper);

  if (min === null && max === null && Array.isArray(node.value_range)) {
    // 真实榜单结构：value_range: [{unit:"price", value:100000000}, {unit:"price", value:250000000}]
    const rv = (v) => {
      if (v && typeof v === 'object') return toNumber(firstDefined(v.value, v.val, v.lower, v.upper));
      return toNumber(v);
    };
    min = rv(node.value_range[0]);
    max = rv(node.value_range[1]);
  }
  // upper=-1 表示无上界
  if (max !== null && max < 0) max = null;
  return { min, max };
}

/** V0：词下商品 / 搜索词列表的指标区间。 */
function V0(cellInfo, metric) {
  const node = getPath(cellInfo, metric) || getPath(cellInfo, `cell_info.${metric}`);
  return extractRange(node);
}

// ------------------------------------------------------------- 价格候选路径
// 原版 s（35451）约 30 条候选；这里保留覆盖面最广的路径组。
const PRICE_PATHS = [
  'price', 'price_min', 'avg_price_min', 'product_price', 'sell_price',
  'min_price', 'sale_price', 'price_text', 'price_str',
  'product.price', 'product.price_min', 'product.price_bin',
  'product_info.price', 'product_info.price_min', 'product_info.price_bin', 'product_info.price_range',
  'cell_info.product.product.price', 'cell_info.product.product.price_min',
  'cell_info.product.product.price_bin', 'cell_info.product.price', 'cell_info.product.price_bin',
  'price_info.price', 'price_info.min_price', 'sku_info.min_price'
];

// 区间价候选：罗盘把价格嵌在 product_info / cell_info.product.product 等位置，
// 只看顶层会把「¥129-259」压成单值 129（原版 Q$ 取最小值的同类缺陷）。
const PRICE_MIN_PATHS = [
  'price_min', 'avg_price_min', 'min_price',
  'product_info.price_min', 'product.price_min', 'product_info.min_price',
  'cell_info.product.product.price_min', 'price_info.min_price', 'sku_info.min_price'
];
const PRICE_MAX_PATHS = [
  'price_max', 'avg_price_max', 'max_price',
  'product_info.price_max', 'product.price_max', 'product_info.max_price',
  'cell_info.product.product.price_max', 'price_info.max_price', 'sku_info.max_price'
];

function firstAtPaths(item, paths) {
  for (const p of paths) {
    const value = getPath(item, p);
    if (value !== undefined && value !== null && value !== '') return value;
  }
  return undefined;
}

/** 罗盘价格单位统一为「分」；若候选值明显是「元」（<1000 且带小数）则换算。 */
function normalizePriceCents(raw) {
  // 价格带文本：罗盘 product_info.price_bin 形如 "¥29" / "¥9-¥29" / "29"；取首个数字并按元换算
  if (typeof raw === 'string' && /[¥￥]/.test(raw)) {
    const m = raw.replace(/,/g, '').match(/\d+(?:\.\d+)?/);
    if (m) return Math.round(Number(m[0]) * 100);
  }
  const n = toNumber(raw);
  if (n === null || n < 0) return null;
  // 罗盘榜单 price 一般为分；avg_price_min 亦为分。0 < n < 100 且含小数时按元处理。
  const looksYuan = n > 0 && n < 100 && !Number.isInteger(n);
  return looksYuan ? Math.round(n * 100) : Math.round(n);
}

/**
 * 从商品对象抽价格三元组（分）。区间价保留 min/max，suggested 优先取 DOM 建议价或中间价。
 * 绝不硬编码 0.01，也不再无脑把区间记成 min。
 */
function extractPrice(item) {
  const candidates = [];
  for (const p of PRICE_PATHS) {
    const value = getPath(item, p);
    if (value !== undefined && value !== null && value !== '') candidates.push({ path: p, value });
  }

  const minRaw = firstAtPaths(item, PRICE_MIN_PATHS);
  const maxRaw = firstAtPaths(item, PRICE_MAX_PATHS);
  const singleRaw = firstDefined(...candidates.map((c) => c.value));

  let min = normalizePriceCents(minRaw);
  let max = normalizePriceCents(maxRaw);
  let single = normalizePriceCents(singleRaw);

  // price_bin 区间文本（如 "¥9-¥29" / "9-29"）拆成 min/max，避免被压成单值。
  if (typeof singleRaw === 'string') {
    const nums = singleRaw.replace(/[¥￥,]/g, '').match(/\d+(?:\.\d+)?/g);
    if (nums && nums.length >= 2 && /[-~—至]/.test(singleRaw)) {
      const lo = Math.round(Number(nums[0]) * 100);
      const hi = Math.round(Number(nums[1]) * 100);
      if (Number.isFinite(lo) && Number.isFinite(hi) && hi >= lo) {
        if (min === null) min = lo;
        if (max === null) max = hi;
        single = null; // 区间拆值后不再把 single 当单点，避免 suggested 被压成 min
      }
    }
  }

  if (min === null) min = single;
  if (max === null) max = single;
  if (min === null && max === null) {
    return { priceMinCents: null, priceSuggestedCents: null, priceMaxCents: null, currency: 'CNY', unit: 'cent', isRange: false, priceSource: null };
  }
  if (min === null) min = max;
  if (max === null) max = min;
  if (min > max) [min, max] = [max, min];

  const isRange = max > min;
  return {
    priceMinCents: min,
    priceSuggestedCents: isRange ? Math.round((min + max) / 2) : min,
    priceMaxCents: max,
    currency: 'CNY',
    unit: 'cent',
    isRange,
    priceSource: candidates.length ? candidates[0].path : 'min/max'
  };
}

function normalizeDomMatchTitle(text) {
  return String(text || '')
    .toLowerCase()
    .replace(/[\s\p{P}\p{S}]/gu, '');
}

/** DOM 兜底补全：优先按标题互为子串匹配，其次按下标兜底；补齐 title/imageUrl 及真实价格。 */
function pricesFromDom(items, domResult) {
  if (!domResult || !Array.isArray(domResult.rows)) return items;
  const domRows = domResult.rows.filter((r) => r && (r.price || r.title || r.imageUrl));
  const byIndex = new Map();
  for (const row of domRows) {
    if (Number.isInteger(row.index)) byIndex.set(row.index, row);
  }
  const usedIndices = new Set();
  return items.map((item, index) => {
    const itemNorm = normalizeDomMatchTitle(item.title);
    let dom = null;
    if (itemNorm.length >= 4) {
      dom = domRows.find((r) => {
        if (usedIndices.has(r.index)) return false;
        const rn = normalizeDomMatchTitle(r.title);
        return rn.length >= 4 && (rn.includes(itemNorm) || itemNorm.includes(rn));
      }) || null;
    }
    if (!dom) {
      const candidate = byIndex.get(index);
      if (candidate && !usedIndices.has(candidate.index)) dom = candidate;
    }
    if (!dom) return item;
    usedIndices.add(dom.index);
    const merged = { ...item };
    // 观星树同款 DOM 兜底：响应缺 title/image 时补齐，不覆盖 API 已有的真实值
    if (!merged.title && dom.title) { merged.title = dom.title; merged.titleSource = 'dom'; }
    const domImg = normalizeImageUrl(dom.imageUrl);
    if (!merged.imageUrl && domImg) { merged.imageUrl = domImg; merged.imageSource = 'dom'; }
    const price = dom.price;
    if (price && price.min !== null && price.min !== undefined) {
      merged.priceMinCents = price.min;
      merged.priceMaxCents = price.isRange ? (price.suggested ?? price.min) : Math.max(price.min, item.priceMaxCents ?? price.min);
      merged.priceSuggestedCents = price.suggested ?? price.min;
      merged.isRange = Boolean(price.isRange);
      merged.priceSource = 'dom';
    }
    return merged;
  });
}

// ------------------------------------------------------------- title / image_url

function normalizeImageUrl(raw) {
  if (typeof raw !== 'string') return null;
  const s = raw.trim();
  if (!s) return null;
  if (s.startsWith('//')) return 'https:' + s;
  if (/^https?:\/\//i.test(s)) return s;
  return null;
}

function findImageUrlDeep(node, depth = 0) {
  if (depth > 4 || node === null || node === undefined) return null;
  if (typeof node === 'string') {
    const u = normalizeImageUrl(node);
    if (!u) return null;
    if (/ecombdimg|bytedance|douyinpic|pstatp|tos-cn|\.(?:jpg|jpeg|png|webp|avif)(?:$|\?)/i.test(u)) {
      return u;
    }
    return null;
  }
  if (Array.isArray(node)) {
    for (let i = 0; i < Math.min(node.length, 6); i++) {
      const hit = findImageUrlDeep(node[i], depth + 1);
      if (hit) return hit;
    }
    return null;
  }
  if (typeof node === 'object') {
    for (const key of Object.keys(node)) {
      if (/avatar|icon|logo|shop_logo|badge|tag/i.test(key)) continue;
      const hit = findImageUrlDeep(node[key], depth + 1);
      if (hit) return hit;
    }
  }
  return null;
}

function extractTitle(row) {
  const product = firstDefined(
    getPath(row, 'product_info'), getPath(row, 'product'),
    getPath(row, 'cell_info.product.product'), getPath(row, 'cell_info.product')
  );
  const candidates = [
    getPath(row, 'title'), getPath(row, 'product_name'), getPath(row, 'name'),
    product && product.title, product && product.product_name, product && product.name,
    getPath(row, 'cell_info.query.value.value_str')
  ];
  return String(firstDefined(...candidates) || '').trim();
}

function extractImage(row) {
  const product = firstDefined(
    getPath(row, 'product_info'), getPath(row, 'product'),
    getPath(row, 'cell_info.product.product'), getPath(row, 'cell_info.product')
  );
  const candidates = [
    getPath(row, 'image_url'), getPath(row, 'image'), getPath(row, 'main_image'),
    getPath(row, 'img_url'), getPath(row, 'img'), getPath(row, 'cover_url'),
    getPath(row, 'cover'), getPath(row, 'pic_url'), getPath(row, 'pic'),
    getPath(row, 'product_img'), getPath(row, 'product_pic'), getPath(row, 'main_img'),
    getPath(row, 'thumb'), getPath(row, 'thumbnail'),
    product && product.image_url, product && product.image, product && product.product_image,
    product && product.main_image, product && product.img_url, product && product.img,
    product && product.cover_url, product && product.cover, product && product.pic_url,
    product && product.pic, product && product.product_img,
    getPath(row, 'img_list'), getPath(row, 'url_list'), getPath(row, 'images'),
    product && product.img_list, product && product.url_list, product && product.images
  ];
  const raw = firstDefined(...candidates);
  if (Array.isArray(raw)) {
    const first = raw.find((x) => x && (typeof x === 'string' || x.url || x.src));
    const url = typeof first === 'string' ? first : (first && (first.url || first.src)) || null;
    const norm = normalizeImageUrl(url);
    if (norm) return norm;
  }
  if (raw && typeof raw === 'object') {
    const norm = normalizeImageUrl(raw.url || raw.src);
    if (norm) return norm;
  }
  const direct = normalizeImageUrl(raw);
  if (direct) return direct;
  return findImageUrlDeep(product || row);
}

function extractProductId(row) {
  const product = firstDefined(getPath(row, 'product'), getPath(row, 'product_info'), getPath(row, 'cell_info.product.product'));
  return String(firstDefined(
    getPath(row, 'product_id'), getPath(row, 'id'), getPath(row, 'promotion_id'),
    product && product.product_id, product && product.id
  ) || '');
}

// ------------------------------------------------------------- $$ 九榜归一化

function rowsForRule(rule, response) {
  const root = asObject(response);
  const paths = rule.responsePaths || (rule.responsePath ? [rule.responsePath] : []);
  for (const p of paths) {
    const value = getPath(root, p);
    if (Array.isArray(value)) return value;
  }
  // 兜底：常见列表字段
  return firstArray(root.data_result, root.list, root.card_list, root.data);
}

/**
 * $$：榜单响应 → 统一商品结构。
 * @param {string} rankType 9 个中文榜单名之一
 * @param {object|string} response 原始响应
 * @param {object} [opts] { rankOffset?: number }
 * @returns {{ rankType, ruleId, items, total, unsupported, note }}
 */
function $$(rankType, response, opts = {}) {
  if (!SUPPORTED_RANKS.includes(rankType)) {
    throw new Error(`不支持的榜单类型：${rankType}`);
  }
  const rule = RULE_BY_RANK.get(rankType);
  const rows = rowsForRule(rule, response);
  const metrics = rule.metrics || [];
  const rawOffset = Number(opts && opts.rankOffset);
  const offset = Number.isFinite(rawOffset) && rawOffset >= 0 ? Math.floor(rawOffset) : 0;

  const items = rows.map((row, index) => {
    const item = {
      rank: offset + index + 1,
      rankType,
      ruleId: rule.id,
      productId: extractProductId(row),
      title: extractTitle(row),
      imageUrl: extractImage(row),
      ...extractPrice(row)
    };
    // 指标区间：兼容三种真实结构
    //   a) 总榜/直播榜等：row[metric] = { value_range: [{unit,value}, {unit,value}] }
    //   b) <metric>_min/_max 直给
    //   c) 搜索榜：cell_info.<metric>.value.index_values.extra_value
    for (const metric of metrics) {
      let range = extractRange(getPath(row, metric));
      if (range.min === null && range.max === null) {
        const directMin = toNumber(firstDefined(getPath(row, `${metric}_min`), getPath(row, `cell_info.${metric}.value.index_values.extra_value.lower.value`)));
        const directMax = toNumber(firstDefined(getPath(row, `${metric}_max`), getPath(row, `cell_info.${metric}.value.index_values.extra_value.upper.value`)));
        range = (directMin === null && directMax === null)
          ? V0(getPath(row, 'cell_info') || row, metric)
          : { min: directMin, max: directMax };
      }
      item[`${metric}_min`] = range.min;
      item[`${metric}_max`] = range.max;
    }
    return item;
  });

  return {
    rankType,
    ruleId: rule.id,
    items,
    total: items.length,
    note: metrics.length ? null : '该榜单无二级筛选字段，仅解析 price/title/imageUrl'
  };
}

// ------------------------------------------------------------- 搜索词 / 词下商品

/** V1：搜索词榜单 → 词 + 指标区间。 */
function parseWordRank(response, opts = {}) {
  const cfg = SELECTORS.searchAnalysis.wordRank;
  const root = asObject(response);
  const rows = firstArray(getPath(root, cfg.responsePath));
  const rawOffset = Number(opts && opts.rankOffset);
  const offset = Number.isFinite(rawOffset) && rawOffset >= 0 ? Math.floor(rawOffset) : 0;
  const metrics = [
    'search_show_ucnt', 'search_ucnt', 'pay_amt', 'product_show_ucnt',
    'prod_show_click_ratio', 'prod_click_pay_ratio', 'related_product_cnt', 'compete_index'
  ];
  const items = rows.map((row, index) => {
    const word = String(getPath(row, cfg.wordPath) || getPath(row, 'word') || '').trim();
    const item = { rank: offset + index + 1, word, ...extractPrice(row) };
    for (const m of metrics) {
      const range = V0(getPath(row, 'cell_info') || row, m);
      item[`${m}_min`] = range.min;
      item[`${m}_max`] = range.max;
    }
    return item;
  }).filter((x) => x.word);
  return {
    items,
    total: toNumber(getPath(root, cfg.totalPath)) ?? items.length,
    pageSize: cfg.pageSize
  };
}

/** V0 链路：词下商品 → 统一商品结构（含 avg_price_min/100 的价格口径）。 */
function parseWordProducts(response, word, opts = {}) {
  const cfg = SELECTORS.searchAnalysis.wordProducts;
  const root = asObject(response);
  const rows = firstArray(getPath(root, cfg.responsePath));
  const rawOffset = Number(opts && opts.rankOffset);
  const offset = Number.isFinite(rawOffset) && rawOffset >= 0 ? Math.floor(rawOffset) : 0;
  const metrics = [
    'avg_price', 'pay_amt', 'pay_cnt', 'pay_ucnt', 'pay_per_usr_price', 'product_show_ucnt'
  ];
  const items = rows.map((row, index) => {
    const cell = getPath(row, 'cell_info') || row;
    const product = getPath(cell, 'product.product') || getPath(row, cfg.productPath) || {};
    const item = {
      rank: offset + index + 1,
      word,
      productId: String(firstDefined(product.product_id, product.id, row.product_id) || ''),
      title: String(firstDefined(product.product_name, product.title, extractTitle(row)) || '').trim(),
      imageUrl: extractImage(product) || extractImage(row),
      detailUrl: firstDefined(product.detail_h5_url, product.detail_url, row.detail_url) || null,
      ...extractPrice(product)
    };
    for (const m of metrics) {
      const range = V0(cell, m);
      item[`${m}_min`] = range.min;
      item[`${m}_max`] = range.max;
    }
    // 原版 q0：price = avg_price_min / 100（罗盘返回分为单位，展示为元）
    // 本实现统一「分」：若 avg_price_min 有值，直接作为 priceMinCents，另给 yuan 换算字段便于展示
    if (item.avg_price_min !== null && item.avg_price_min !== undefined) {
      item.priceMinCents = Number(item.avg_price_min);
      item.priceMaxCents = item.avg_price_max === null || item.avg_price_max === undefined
        ? item.priceMinCents : Number(item.avg_price_max);
      item.priceSuggestedCents = item.priceMinCents;
      item.priceYuan = Number((item.priceMinCents / 100).toFixed(2));
      item.isRange = item.priceMaxCents > item.priceMinCents;
    }
    return item;
  }).filter((x) => x.title);
  return { items, total: toNumber(getPath(root, cfg.totalPath)) ?? items.length, pageSize: cfg.pageSize };
}

/** 类目树归一化（修原版 storage.category 被覆盖的 Bug：只认 CATEGORY_DATA 的数据）。 */
function parseCategories(response) {
  const root = asObject(response);
  const list = firstArray(getPath(root, SELECTORS.category.responsePath), root.cate_list, root.data);
  const flat = [];
  function walk(nodes, parentId, depth) {
    for (const node of nodes || []) {
      const id = String(firstDefined(node.cate_id, node.id, node.value) || '');
      const name = String(firstDefined(node.cate_name, node.name, node.label) || '');
      if (id || name) flat.push({ id, name, parentId, depth });
      const children = node.children || node.sub_cate_list || node.cate_list;
      if (Array.isArray(children) && children.length) walk(children, id || null, depth + 1);
    }
  }
  walk(list, null, 0);
  return { items: flat, total: flat.length, responsePath: SELECTORS.category.responsePath };
}

/** 数据日期：取 data_range_map[dateType].max_date（Unix 秒），按 UTC+8 折算窗口。 */
function parseDateRange(response, dateType, options = {}) {
  const root = asObject(response);
  const responsePath = options.responsePath || SELECTORS.searchAnalysis.dateRange.responsePath;
  const map = getPath(root, responsePath) || {};
  const entry = map[String(dateType)] || map[dateType] || Object.values(map)[0] || {};
  const maxDateRaw = toNumber(firstDefined(entry.max_date, entry.maxDate));
  if (maxDateRaw === null) return null;
  const maxSeconds = maxDateRaw > 1e11 ? Math.floor(maxDateRaw / 1000) : maxDateRaw;
  // 优先用服务端给出的 min_date 推算窗口；没有再按 dateType 兜底（23→30 天，其它→7 天）
  const minRaw = toNumber(firstDefined(entry.min_date, entry.minDate));
  const beginSeconds = minRaw !== null
    ? (minRaw > 1e11 ? Math.floor(minRaw / 1000) : minRaw)
    : maxSeconds - ((String(dateType) === '23' ? 30 : 7) - 1) * 86400;
  const days = Math.round((maxSeconds - beginSeconds) / 86400) + 1;
  const slash = Boolean(options.slash);
  const fmt = (sec) => {
    // UTC+8
    const d = new Date((sec + 8 * 3600) * 1000);
    const s = d.toISOString().slice(0, 19).replace('T', ' ');
    return slash ? s.replace(/-/g, '/') : s;
  };
  return {
    maxDate: fmt(maxSeconds),
    beginDate: fmt(beginSeconds),
    endDate: fmt(maxSeconds),
    days,
    dateType: String(dateType),
    maxDateUnixSeconds: maxSeconds
  };
}

module.exports = {
  SUPPORTED_RANKS,
  SELECTORS,
  RULE_BY_RANK,
  RULE_BY_ID,
  getPath,
  firstDefined,
  firstArray,
  asObject,
  extractRange,
  V0,
  extractPrice,
  pricesFromDom,
  extractTitle,
  extractImage,
  $$,
  parseWordRank,
  parseWordProducts,
  parseCategories,
  parseDateRange
};
