/**
 * content.js —— ISOLATED world 桥接层（document_idle 注入）
 *
 * 职责：SW（WS 客户端）↔ inject（MAIN world 探针）之间的唯一中转。
 *   - 从 SW 拿 channelToken 与 selectors.json，下发给 inject（B. 动态握手 + 热更新）。
 *   - 按 type 严格分流 inject 消息（A. 修原版「所有 inject 消息都写 storage.category」的 Bug）。
 *   - DOM 补全真实价格：区间价拆 min/suggested，不再无脑取最小值、不再硬编码 0.01。
 *   - 页签切换 / 翻页读数，供服务端采集任务编排。
 *
 * 凭证红线：本层不读取 document.cookie，不接收也不转发任何 Cookie / Authorization 字段。
 */
(function () {
  'use strict';

  const SRC_TO_INJECT = 'wizstar_content';
  const SRC_FROM_INJECT = 'wizstar_inject';
  // 捕获等待兜底时长：服务端会显式下发 params.timeoutMs(=60s)，这里仅是未下发时的默认值。
  const DEFAULT_CAPTURE_MS = 60000;

  // inject → content 的合法 type（其余一律丢弃，杜绝跨协议污染）
  const INJECT_TYPES = new Set([
    'INJECT_READY',
    'CHANNEL_READY',
    'RULES_APPLIED',
    'CATEGORY_DATA',
    'API_RESPONSE',
    'PAGE_FETCH_RESULT'
  ]);

  let channelToken = null;
  let selectors = null;
  let ready = false;
  const pendingFetches = new Map();   // requestId -> { resolve, timer }
  const captureWaiters = new Map();   // ruleId -> [{ resolve, timer, predicate, responsePaths, leafId }]
  const categoryWaiters = [];
  // 最近响应诊断环形缓冲：只在捕获判定处记录摘要（URL 路径 + 参数键名 + 数据形态），
  // 绝不记录 verifyFp/msToken/a_bogus 等签名值、Cookie 或 Authorization。
  const recentCaptures = [];
  const MAX_RECENT_CAPTURES = 40;
  let fetchSeq = 0;
  let lastCategory = null;
  const lastCapturedByRule = new Map(); // ruleId -> { data, meta, at }
  // 已选类目叶子 id（内存态）：一次任务只在首次点类目，后续切榜复用页面保留的类目。
  // 页面刷新/扩展重载后会清空 → 下次任务自然重新点一次，符合「类目只触发一次」语义。
  let lastSelectedCategoryId = null;

  function dom() { return selectors && selectors.dom ? selectors.dom : {}; }

  function toInject(type, payload) {
    window.postMessage({ source: SRC_TO_INJECT, type, channelToken, ...payload }, '*');
  }

  // ------------------------------------------------------------- 捕获判定工具
  /** 按点分路径取值（与 parser.getPath 同口径）。 */
  function getPath(obj, dotted) {
    if (!dotted || obj === undefined || obj === null) return undefined;
    let cur = obj;
    for (const part of String(dotted).split('.')) {
      if (cur === null || cur === undefined) return undefined;
      cur = cur[part];
    }
    return cur;
  }

  /**
   * 从响应体里按候选路径取出商品数组：兼容 data.data_result（总榜/直播/达人/短视频），
   * data.card_list（商品卡榜）、data.module_data...（搜索榜/退款榜）等结构。
   * @param {object} data 响应体
   * @param {string[]} paths 候选点分路径（来自 selectors 的 responsePath/responsePaths）
   * @returns {any[]|null} 第一个非空数组；全空返回 null
   */
  function rowsAt(data, paths) {
    const list = (Array.isArray(paths) && paths.length) ? paths : ['data.data_result'];
    let firstArray = null;
    for (const p of list) {
      const v = getPath(data, p);
      if (!Array.isArray(v)) continue;
      if (v.length > 0) return v;          // 第一个非空数组优先（多候选路径不漏采）
      if (!firstArray) firstArray = v;     // 记住第一个空数组：目标类目无商品时据此如实上报
    }
    return firstArray;                     // 全空→空数组（保留 total=0 语义）；无数组→null
  }

  /**
   * 判定响应 URL 是否带目标叶子类目 id。罗盘 category_id 参数为级联路径
   * （如 5__...__1000004673），叶子 id 出现在任意类目参数值即视为目标类目响应。
   * @param {string} url 响应 meta.url
   * @param {string} leafId 目标叶子 cate_id；空则跳过校验
   * @returns {boolean} true=含目标类目或无需校验
   */
  function urlHasCategory(url, leafId) {
    if (!leafId) return true;
    try {
      const u = new URL(url);
      for (const [, value] of u.searchParams) {
        if (String(value).indexOf(leafId) >= 0) return true;
      }
      return false;
    } catch (_) {
      return String(url || '').indexOf(leafId) >= 0;
    }
  }

  /**
   * 记录一条响应的诊断摘要（不含凭证/签名值）。
   * @param {object} msg inject 的 API_RESPONSE 消息
   * @param {string[]} responsePaths 本次判定用的候选取数路径
   * @param {string} leafId 期望叶子 id；空表示本榜不校验类目
   * @param {boolean} matched predicate 是否接受
   */
  function noteCapture(msg, responsePaths, leafId, matched) {
    const meta = msg && msg.meta || {};
    let urlPath = null;
    let keys = [];
    try {
      const u = new URL(meta.url);
      urlPath = u.pathname;
      keys = [...u.searchParams.keys()];
    } catch (_) { urlPath = meta.url ? String(meta.url).slice(0, 120) : null; }
    const shapes = (responsePaths || []).map((p) => {
      const arr = rowsAt(msg && msg.data, [p]);
      return { path: p, isArray: Array.isArray(arr), len: Array.isArray(arr) ? arr.length : null };
    });
    // 业务状态码：罗盘风控/限流会回 st=11001「当前网络不稳定」且 data=null，
    // 这类响应此前被当成"结构不匹配"丢弃，诊断里只看到 isArray:false，误导排查。
    const d = msg && msg.data;
    const biz = d && typeof d === 'object'
      ? { st: d.st ?? null, code: d.code ?? null, msg: d.msg != null ? String(d.msg).slice(0, 80) : null }
      : { st: null, code: null, msg: null };
    const item = {
      at: Date.now(),
      ruleId: meta.ruleId || null,
      kind: meta.kind || null,
      status: meta.status || null,
      biz,
      urlPath,
      queryKeys: keys,
      categoryHit: leafId ? urlHasCategory(meta.url, leafId) : null,
      shapes,
      matched: Boolean(matched)
    };
    recentCaptures.push(item);
    if (recentCaptures.length > MAX_RECENT_CAPTURES) recentCaptures.shift();
    return item;
  }

  /** 取某 ruleId 最近 N 条诊断摘要（供超时错误回显）。 */
  function captureDiagnostics(ruleId, limit = 6) {
    return recentCaptures.filter((x) => x.ruleId === ruleId).slice(-limit);
  }

  // ------------------------------------------------------------- 登录态（启发式，不伪造）
  function detectLogin() {
    const href = location.href;
    if (/\/(login|passport|welcome)(\/|\?|$)/i.test(href)) return false;
    const title = document.title || '';
    if (/登录/.test(title)) return false;
    // 罗盘工作台页通常存在主体容器；找不到时不武断判定为已登录
    const shell = document.querySelector('#root, #app, [class*="layout"], [class*="container"]');
    return Boolean(shell);
  }

  // ------------------------------------------------------------- DOM：真实价格补全
  /**
   * 从 DOM 读商品价格文本并拆分：
   *   "¥100-200" / "100~200" → { min:10000, suggested:20000, unit:'cent', isRange:true }
   *   "¥99.9"                → { min:9990, suggested:9990, unit:'cent', isRange:false }
   * 返回分为单位（避免原版「元/分混淆」与「硬编码 0.01」）。
   */
  function parsePriceText(text) {
    if (!text) return null;
    const cleaned = String(text).replace(/[¥￥,\s]/g, '');
    const numbers = cleaned.match(/\d+(?:\.\d+)?/g);
    if (!numbers || !numbers.length) return null;
    const yuan = numbers.map(Number).filter((n) => Number.isFinite(n));
    if (!yuan.length) return null;
    const isRange = yuan.length >= 2 && /[-~—－至]/.test(cleaned);
    return {
      min: Math.round(yuan[0] * 100),
      suggested: Math.round((isRange ? yuan[1] : yuan[0]) * 100),
      currency: 'CNY',
      unit: 'cent',
      isRange,
      rawText: String(text).trim()
    };
  }

  function pickDomImageUrl(row) {
    const cfg = dom();
    const imgs = Array.from(row.querySelectorAll(cfg.productImage || 'img'));
    const validUrls = [];
    for (const img of imgs) {
      const cls = String(img.className || '').toLowerCase();
      if (/avatar|shop-logo|badge|icon/.test(cls)) continue;
      const raw = img.currentSrc || img.getAttribute('src') || img.getAttribute('data-src') || img.getAttribute('data-original') || '';
      const trimmed = String(raw).trim();
      if (!trimmed || /^data:image\/gif/i.test(trimmed)) continue;
      const normalized = trimmed.startsWith('//') ? 'https:' + trimmed : trimmed;
      if (!/^https?:\/\//i.test(normalized)) continue;
      const w = typeof img.getBoundingClientRect === 'function' ? img.getBoundingClientRect().width : 0;
      if (w > 0 && w <= 24) continue; // 跳过小徽章/店铺小图标
      validUrls.push({ url: normalized, area: w * w });
    }
    if (validUrls.length) {
      validUrls.sort((a, b) => b.area - a.area);
      return validUrls[0].url;
    }
    // 兜底：部分实时榜卡片使用 CSS background-image
    const bgNodes = row.querySelectorAll('[style*="background-image"]');
    for (const node of bgNodes) {
      const m = /background-image:\s*url\((["']?)([^"')]+)\1\)/i.exec(node.getAttribute('style') || '');
      if (m && m[2]) {
        const bgUrl = m[2].trim().startsWith('//') ? 'https:' + m[2].trim() : m[2].trim();
        if (/^https?:\/\//i.test(bgUrl)) return bgUrl;
      }
    }
    return null;
  }

  function snapshotDomRows() {
    const cfg = dom();
    const exclude = (cfg.excludeContainers || []).join(',');
    const selectorPool = [
      cfg.tableRow || 'tbody tr',
      cfg.realtimeRow || '.aurora-infinite-scroller > .aurora-spin-nested-loading > .aurora-spin-container > div',
      '[class*="product-card"]',
      '[class*="rank-item"]'
    ].filter(Boolean);

    let candidates = [];
    for (const sel of selectorPool) {
      try {
        const list = Array.from(document.querySelectorAll(sel))
          .filter((el) => !(exclude && el.closest(exclude)));
        if (list.length) {
          candidates = list;
          break;
        }
      } catch (_) {}
    }

    const rows = [];
    candidates.forEach((row, index) => {
      const priceEl = row.querySelector(cfg.priceText || '[class*="price"]');
      const nameEl = row.querySelector(cfg.productName || '[class*="product-name"]');
      const price = parsePriceText(priceEl && priceEl.textContent);
      const title = nameEl ? (nameEl.getAttribute('title') || nameEl.textContent || '').trim() : null;
      const imageUrl = pickDomImageUrl(row);
      if (!price && !title && !imageUrl) return;
      rows.push({ index, title: title || null, imageUrl, price });
    });
    return rows;
  }

  async function readPrices(opts = {}) {
    const retries = Math.max(1, Math.min(Number(opts.retries) || 5, 8));
    const intervalMs = Math.max(100, Math.min(Number(opts.intervalMs) || 400, 1000));
    const expected = Array.isArray(opts.expectedTitles)
      ? opts.expectedTitles.map((t) => String(t || '').replace(/\s+/g, '').toLowerCase()).filter((t) => t.length >= 4)
      : [];

    let bestRows = [];
    for (let attempt = 0; attempt < retries; attempt++) {
      const rows = snapshotDomRows();
      if (rows.length > bestRows.length || (!bestRows.some((r) => r.imageUrl) && rows.some((r) => r.imageUrl))) {
        bestRows = rows;
      }
      const hasMediaOrPrice = rows.some((r) => r.imageUrl || (r.price && r.price.min !== null));
      const matchedExpected = !expected.length || rows.some((r) => {
        const rt = String(r.title || '').replace(/\s+/g, '').toLowerCase();
        return rt.length >= 4 && expected.some((et) => rt.includes(et) || et.includes(rt));
      });
      if (rows.length > 0 && hasMediaOrPrice && matchedExpected) break;
      if (attempt < retries - 1) await new Promise((r) => setTimeout(r, intervalMs));
    }

    return {
      rows: bestRows,
      total: bestRows.length,
      url: location.href,
      source: 'dom',
      note: '仅用于补全/校正 title、imageUrl、价格（支持实时榜与表格轮询等待）；主体指标一律来自 API 响应体'
    };
  }

  // ------------------------------------------------------------- 页面就绪与诊断
  function isVisibleElement(el) {
    if (!el || typeof el.getBoundingClientRect !== 'function') return false;
    const rect = el.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0;
  }

  async function waitReady(selectorList, timeoutMs = 15000) {
    const list = Array.isArray(selectorList) && selectorList.length
      ? selectorList
      : [(dom().tabButtons || '[role=tab], .aurora-tabs-tab-btn')];
    const deadline = Date.now() + Math.max(1000, Number(timeoutMs) || 15000);
    while (Date.now() < deadline) {
      if (!detectLogin()) {
        return { ok: true, ready: false, loggedIn: false, url: location.href, matchedSelector: null };
      }
      for (const sel of list) {
        try {
          const nodes = document.querySelectorAll(sel);
          for (const node of nodes) {
            if (isVisibleElement(node)) {
              return { ok: true, ready: true, loggedIn: true, url: location.href, matchedSelector: sel };
            }
          }
        } catch (_) {}
      }
      await new Promise((r) => setTimeout(r, 250));
    }
    return { ok: true, ready: false, loggedIn: detectLogin(), url: location.href, matchedSelector: null };
  }

  // ------------------------------------------------------------- DOM：页签 / 翻页
  async function switchTab(label, opts = {}) {
    const cfg = dom();
    const buttons = Array.from(document.querySelectorAll(cfg.tabButtons || '[role=tab], .aurora-tabs-tab-btn'));
    const target = buttons.find((b) => (b.innerText || b.textContent || '').indexOf(label) >= 0);
    if (!target) {
      const seen = buttons.map((b) => (b.innerText || b.textContent || '').trim()).filter(Boolean).slice(0, 8);
      return {
        ok: false,
        error: `未找到榜单击签：${label}（当前页：${location.href}；可见页签：${seen.join('/') || '无'}）`
      };
    }
    const activeSel = cfg.tabActive || '[aria-selected="true"]';
    const isActive = target.matches(activeSel) || target.getAttribute('aria-selected') === 'true';
    // force=true：即使已 active 也点另一个再切回，强制触发请求；
    // force=false（默认）：已 active 则跳过，避免不必要的中间态请求。
    const force = Boolean(opts.force);
    if (isActive && !force) return { ok: true, label, alreadyActive: true, reclicked: false };
    if (isActive) {
      // 观星树 2.3.0 同款口径：重复点击同一页签不触发请求；先点另一个页签，
      // 随机等待 3-5 秒（这里取服务端下发值，默认 3000ms）后再点回来。
      const other = buttons.find((b) => b !== target && !(b.className || '').includes('disabled'));
      if (other) other.click();
      const reclickMs = Number.isFinite(opts.reclickMs)
        ? Math.max(0, Number(opts.reclickMs)) : 3000;
      if (other && reclickMs > 0) await new Promise((r) => setTimeout(r, reclickMs));
    }
    target.click();
    return { ok: true, label, reclicked: isActive };
  }

  /**
   * 切榜并捕获「切榜时页面自动发出的榜单请求」（组合指令）。
   *
   * 根因（2026-11-22 真机 network 确认）：搜索榜/商品卡榜在切到页签的瞬间，页面就会带着
   * 已保留的类目自动发请求，形如：
   *   /shop/mall/product_rank/search?category_id=<id,id,id>&...&<一次性签名>
   *   /shop/mall/product_rank/product_card_hot_v2?...
   * 旧编排把 SWITCH_TAB 放在 SELECT_CATEGORY 之前，切榜请求在捕获等待器注册前就发出、
   * 被当成「无等待器的自发响应」丢弃 → 之后重复点同值类目不再发请求 → 空等超时。
   *
   * 正解：本指令内先注册捕获等待器，再做「切榜前节流等待 → 切榜 → 等待加载」，
   * 捕获切榜自动发出的、带目标叶子类目的真实响应。桥接是串行队列，等待器与切榜不能
   * 拆成两条独立指令下发（会死锁），故合为一体。
   *
   * @param {string} label 榜单名（如「搜索榜」）
   * @param {string} ruleId 捕获规则 id
   * @param {number} timeoutMs 捕获等待时长
   * @param {object} opts { responsePaths, expectedCategoryId, guardMs, loadMs, reclickMs }
   */
  async function switchTabCapture(label, ruleId, timeoutMs = DEFAULT_CAPTURE_MS, opts = {}) {
    const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
    const responsePaths = opts.responsePaths || ['data.data_result'];
    const leafId = opts.expectedCategoryId || null;
    // 切榜前节流（默认 400ms）与切榜后加载等待（默认 600ms），由服务端下发可调。
    const guardMs = Number.isFinite(opts.guardMs) ? Math.max(0, Number(opts.guardMs)) : 400;
    const loadMs = Number.isFinite(opts.loadMs) ? Math.max(0, Number(opts.loadMs)) : 600;

    let staleFallback = null;
    let emptyFallback = null;
    // 类目不符的「提前收网」：一旦确认页面是按上级类目发的请求（有商品但 URL 不含目标叶子），
    // 再等满 timeoutMs 也只会等到同样的错类目数据。给 2s 宽限让正确请求有机会先到，
    // 过了宽限立即判 mismatch 返回 → 服务端可马上降级重试，而不是白等 25 秒。
    // （一次任务 9 个榜串行，每个榜白等 25s 会让整次抓取拖到分钟级。）
    let staleTimer = null;
    let staleResolve = null;
    const staleP = new Promise((resolve) => { staleResolve = resolve; });
    // 空响应的「提前收网」：页面确实发了请求、但该榜这个类目下就没商品（total=0），
    // 这也是有效结果，不该等满超时。给 2.5s 宽限（比 mismatch 长一点，等页面把数据吐完）。
    let emptyTimer = null;
    let emptyResolve = null;
    const emptyP = new Promise((resolve) => { emptyResolve = resolve; });
    const STALE_GRACE_MS = 2000;
    const EMPTY_GRACE_MS = 2500;
    const isRankResponse = (msg) => {
      const d = msg && msg.data;
      let ok = false;
      try {
        if (!d || (d.st !== undefined && d.st !== 0)) return false;
        const arr = rowsAt(d, responsePaths);
        if (!Array.isArray(arr)) return false;
        const meta = msg.meta || {};
        // 类目一致性：切榜响应 url 必须含目标叶子 id，避免采信上级残留数据
        if (leafId && !urlHasCategory(meta.url, leafId)) {
          if (arr.length > 0 && !staleFallback) {
            staleFallback = { data: d, meta: msg.meta || null };
            staleTimer = setTimeout(() => { if (staleResolve) staleResolve('stale'); }, STALE_GRACE_MS);
          }
          return false;
        }
        if (arr.length > 0) { ok = true; return true; }
        // 空数据：只认第一次，给一小段宽限等非空数据；过点即按「该榜无数据」返回。
        if (!emptyFallback) {
          emptyFallback = { data: d, meta: msg.meta || null };
          emptyTimer = setTimeout(() => { if (emptyResolve) emptyResolve('empty'); }, EMPTY_GRACE_MS);
        }
        return false;
      } finally {
        noteCapture(msg, responsePaths, leafId, ok);
      }
    };

    // 顺序关键：先注册等待器，再切榜。
    const captureP = waitCapture(ruleId, isRankResponse, timeoutMs);

    // 切榜前节流等待：避免与上一次操作（点类目）过近被限流。
    if (guardMs > 0) await sleep(guardMs);
    const switched = await switchTab(String(label || ''), {
      force: true,
      reclickMs: opts.reclickMs
    });
    if (!switched.ok) return { ok: false, error: switched.error, switched };
    // 切榜后给页面时间加载并发出自动请求。
    if (loadMs > 0) await sleep(loadMs);

    const raced = await Promise.race([captureP, staleP, emptyP]);
    if (staleTimer) clearTimeout(staleTimer);
    if (emptyTimer) clearTimeout(emptyTimer);
    let captured = (raced === 'stale' || raced === 'empty') ? null : raced;
    if (!captured && emptyFallback) captured = emptyFallback;
    if (!captured || !captured.data) {
      if (staleFallback) {
        return {
          ok: false, categoryMismatch: true, switched,
          error: `切榜响应携带的是上级类目数据，不含目标类目 ${leafId}；已拒绝采信残留数据`
        };
      }
      return {
        ok: false, switched,
        error: '切榜后未捕获到榜单响应（可能请求超时或登录态失效）',
        diagnostics: captureDiagnostics(ruleId)
      };
    }
    return { ok: true, switched, captured, categoryMatched: true };
  }

  function isPaginationButtonDisabled(btn) {
    if (!btn) return true;
    if (btn.disabled) return true;
    if (typeof btn.getAttribute === 'function' && btn.getAttribute('aria-disabled') === 'true') return true;
    if (String(btn.className || '').includes('disabled')) return true;
    if (typeof btn.closest === 'function') {
      const disabledAncestor = btn.closest(
        '.aurora-pagination-disabled, .ecom-pagination-disabled, [class*="pagination-disabled"], [aria-disabled="true"]'
      );
      if (disabledAncestor) return true;
    }
    return false;
  }

  function findPaginationNextButton(cfg) {
    const c = cfg || (typeof dom === 'function' ? dom() : {});
    const explicitSelectors = [
      '.aurora-pagination-next button',
      '.ecom-pagination-next button',
      'li[class*="pagination-next"] button',
      'button[aria-label*="下一页"]',
      'button[aria-label*="next" i]'
    ];
    for (const sel of explicitSelectors) {
      try {
        const hit = document.querySelector(sel);
        if (hit) return hit;
      } catch (_) { /* ignore invalid selector in minimal DOM stubs */ }
    }
    const links = Array.from(document.querySelectorAll(c.paginationNext || 'button.aurora-pagination-item-link'));
    const nonPrev = links.filter((btn) => {
      if (typeof btn.closest === 'function') {
        if (btn.closest('.aurora-pagination-prev, .ecom-pagination-prev, [class*="pagination-prev"]')) return false;
      }
      if (/prev/i.test(String(btn.className || ''))) return false;
      return true;
    });
    if (!nonPrev.length) return null;
    if (nonPrev.length >= 2) return nonPrev[nonPrev.length - 1];
    const only = nonPrev[0];
    if (links.length >= 2) return only;
    const isMarkedNext = /next/i.test(String(only.className || ''))
      || (typeof only.getAttribute === 'function' && /next|下一页/i.test(String(only.getAttribute('aria-label') || '')))
      || (typeof only.closest === 'function' && Boolean(only.closest('.aurora-pagination-next, .ecom-pagination-next, [class*="pagination-next"]')));
    return isMarkedNext ? only : null;
  }

  function paginationState() {
    const cfg = dom();
    const totalEl = document.querySelector(cfg.paginationTotal || '.aurora-pagination-total-text');
    const activeEl = document.querySelector(cfg.paginationActive || '.aurora-pagination-item-active');
    const nextBtn = findPaginationNextButton(cfg);
    return {
      totalText: totalEl ? totalEl.textContent.trim() : null,
      current: activeEl ? Number(activeEl.textContent.trim()) || null : null,
      hasNext: Boolean(nextBtn) && !isPaginationButtonDisabled(nextBtn),
      url: location.href
    };
  }

  function nextPage() {
    const cfg = dom();
    const nextBtn = findPaginationNextButton(cfg);
    if (!nextBtn || isPaginationButtonDisabled(nextBtn)) {
      return { ok: false, error: '没有可用的翻页按钮', atEnd: true };
    }
    nextBtn.click();
    return { ok: true, ...paginationState() };
  }

  /**
   * 翻到下一页并捕获页面自身带签名的新页响应（组合指令，避免桥接串行队列下
   * WAIT_CAPTURE + NEXT_PAGE 分离下发造成死锁）。
   *
   * 实测（2026-11-22）：罗盘点下一页会发
   *   market_hot_sale?page_no=N&page_size=10&category_id=<级联路径>&<一次性签名>
   * 只有页面自身这一次请求能拿到真实数据；故先注册捕获等待器，再用完整鼠标
   * 事件序列点击下一页，predicate 用 page_no > before 过滤掉旧页残留响应。
   *
   * @param {string} ruleId 捕获规则 id
   * @param {number} before 翻页前的页码（用于识别新页响应）
   * @param {number} timeoutMs
   */
  async function nextPageCapture(ruleId, before, timeoutMs = DEFAULT_CAPTURE_MS, opts = {}) {
    const cfg = dom();
    const nextBtn = findPaginationNextButton(cfg);
    if (!nextBtn || isPaginationButtonDisabled(nextBtn)) {
      return { ok: false, error: '没有下一页按钮（已到末页）', atEnd: true };
    }

    const responsePaths = opts.responsePaths || ['data.data_result'];
    const leafId = opts.expectedCategoryId || null;
    const pageNoOf = (url) => {
      try { return Number(new URL(url).searchParams.get('page_no')) || 0; } catch (_) { return 0; }
    };
    let emptyFallback = null;
    let emptyTimer = null;
    let emptyResolve = null;
    const emptyP = new Promise((resolve) => { emptyResolve = resolve; });
    const EMPTY_GRACE_MS = 2500;
    const isNewPage = (msg) => {
      const d = msg && msg.data;
      if (!d || (d.st !== undefined && d.st !== 0)) return false;
      const arr = rowsAt(d, responsePaths);
      if (!Array.isArray(arr)) return false;
      const meta = msg.meta || {};
      const pn = pageNoOf(meta.url);
      if (before > 0 && pn <= before) return false; // 旧页残留，跳过
      // 类目一致性：翻页响应必须仍带目标叶子 id，避免切榜/切类目残留
      if (!urlHasCategory(meta.url, leafId)) return false;
      if (arr.length > 0) return true;
      if (!emptyFallback) {
        emptyFallback = { data: d, meta: msg.meta || null, pageNo: pn };
        emptyTimer = setTimeout(() => { if (emptyResolve) emptyResolve('empty'); }, EMPTY_GRACE_MS);
      }
      return false;
    };
    const captureP = waitCapture(ruleId, isNewPage, timeoutMs);

    const init = { bubbles: true, cancelable: true, view: window, button: 0 };
    for (const t of ['mousedown', 'mouseup', 'click']) nextBtn.dispatchEvent(new MouseEvent(t, init));

    const raced = await Promise.race([captureP, emptyP]);
    if (emptyTimer) clearTimeout(emptyTimer);
    let captured = raced === 'empty' ? null : raced;
    if (!captured && emptyFallback) captured = emptyFallback;
    const state = paginationState();
    if (!captured || !captured.data) {
      return {
        ok: false, error: '翻页后未捕获到榜单响应', state,
        diagnostics: captureDiagnostics(ruleId)
      };
    }
    return {
      ok: true,
      pageNo: captured.pageNo || pageNoOf((captured.meta || {}).url) || (state.current || before + 1),
      captured,
      state
    };
  }

  // ------------------------------------------------------------- 注入层消息（严格 type 分流）
  window.addEventListener('message', (event) => {
    if (event.source !== window) return;
    const msg = event.data;
    if (!msg || msg.source !== SRC_FROM_INJECT) return;
    if (!INJECT_TYPES.has(msg.type)) return;                       // A. 非白名单 type 直接丢弃
    if (msg.type !== 'INJECT_READY' && msg.channelToken !== channelToken) return; // B. token 校验

    switch (msg.type) {
      case 'INJECT_READY':
        if (channelToken) toInject('SET_CHANNEL_TOKEN', { channelToken, selectors });
        break;

      case 'CHANNEL_READY':
        ready = Boolean(msg.ready);
        chrome.runtime.sendMessage({ type: 'PROBE_EVENT', event: 'channel', ready });
        if (ready && selectors) {
          toInject('SET_INTERCEPT_RULES', { rules: buildRules() });
        }
        break;

      case 'CATEGORY_DATA':
        // 只走 CATEGORY_DATA，单独缓存，绝不写进其它键
        lastCategory = msg.data;
        for (const w of categoryWaiters.splice(0)) {
          clearTimeout(w.timer);
          w.resolve({ data: msg.data, meta: msg.meta || null });
        }
        chrome.runtime.sendMessage({ type: 'PROBE_EVENT', event: 'category', ok: true });
        break;

      case 'API_RESPONSE': {
        const ruleId = msg.meta && msg.meta.ruleId;
        if (ruleId && msg.data && (msg.data.st === undefined || msg.data.st === 0)) {
          lastCapturedByRule.set(ruleId, { data: msg.data, meta: msg.meta || null, at: Date.now() });
        }
        const waiters = captureWaiters.get(ruleId) || [];
        const rest = [];
        for (const w of waiters) {
          if (w.predicate && !w.predicate(msg)) { rest.push(w); continue; }
          clearTimeout(w.timer);
          w.resolve({ data: msg.data, meta: msg.meta || null });
        }
        captureWaiters.set(ruleId, rest);
        // 无等待器的自发响应也上报，供服务端做缓存（不带凭证）
        if (!waiters.length) {
          chrome.runtime.sendMessage({
            type: 'PROBE_EVENT', event: 'capture', ruleId,
            data: msg.data, meta: msg.meta || null
          });
        }
        break;
      }

      case 'PAGE_FETCH_RESULT': {
        const item = pendingFetches.get(msg.requestId);
        if (!item) return;
        clearTimeout(item.timer);
        pendingFetches.delete(msg.requestId);
        item.resolve({
          ok: Boolean(msg.ok), status: msg.status || 0,
          body: msg.body === undefined ? null : msg.body,
          error: msg.error || null
        });
        break;
      }
    }
  });

  /** 把 selectors.json 的 rankRules 与 searchAnalysis 规则转成注入规则。 */
  function buildRules() {
    if (!selectors) return [];
    const rules = [];
    if (Array.isArray(selectors.rankRules)) {
      for (const r of selectors.rankRules) {
        rules.push({
          id: r.id,
          match: r.match,
          request: { query: {}, body: {} },
          captureResponse: true
        });
      }
    }
    const sa = selectors.searchAnalysis;
    if (sa && sa.wordRank && sa.wordRank.url) {
      rules.push({
        id: sa.wordRank.id || 'search_word_rank',
        match: sa.wordRank.match || { url: sa.wordRank.url },
        request: { query: {}, body: {} },
        captureResponse: true
      });
    }
    if (sa && sa.wordProducts && sa.wordProducts.url) {
      rules.push({
        id: sa.wordProducts.id || 'search_word_products',
        match: sa.wordProducts.match || { url: sa.wordProducts.url },
        request: { query: {}, body: {} },
        captureResponse: true
      });
    }
    return rules;
  }

  function setRules(rules) {
    toInject('SET_INTERCEPT_RULES', { rules: Array.isArray(rules) ? rules : [] });
    return { ok: true, count: Array.isArray(rules) ? rules.length : 0 };
  }

  function pageFetch(url, init, timeoutMs = 30000) {
    const requestId = `page-fetch-${Date.now()}-${++fetchSeq}`;
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        pendingFetches.delete(requestId);
        resolve({ ok: false, status: 0, body: null, error: '罗盘接口请求超时（页面桥接）' });
      }, timeoutMs);
      pendingFetches.set(requestId, { resolve, timer });
      toInject('PAGE_FETCH', { requestId, url, init: init || { method: 'GET' } });
    });
  }

  function waitCapture(ruleId, predicate, timeoutMs = DEFAULT_CAPTURE_MS) {
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        const list = captureWaiters.get(ruleId) || [];
        captureWaiters.set(ruleId, list.filter((w) => w !== waiter));
        resolve(null);
      }, timeoutMs);
      const waiter = { resolve, timer, predicate: predicate || null };
      const list = captureWaiters.get(ruleId) || [];
      list.push(waiter);
      captureWaiters.set(ruleId, list);
    });
  }

  function waitCategory(timeoutMs = 15000) {
    if (lastCategory) return Promise.resolve({ data: lastCategory, meta: null, cached: true });
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        const i = categoryWaiters.indexOf(waiter);
        if (i >= 0) categoryWaiters.splice(i, 1);
        resolve(null);
      }, timeoutMs);
      const waiter = { resolve, timer };
      categoryWaiters.push(waiter);
    });
  }

  // ------------------------------------------------------------- UI 驱动选类目 + 捕获
  /**
   * 用「真实鼠标事件序列」模拟用户操作罗盘行业类目级联选择器。
   *
   * 背景（实测结论，勿退化）：
   *   - 罗盘榜单数据带一次性反爬签名（verifyFp/msToken/a_bogus），服务端自拼或重放 URL 一律
   *     拿到 total=0；只有「页面自身发出的那一次请求」能被 inject 捕获到真实数据。
   *   - aurora-cascader 只认 mousedown→mouseup→click 完整序列；单纯 el.click() 只改显示值
   *     不触发 React onChange，不发请求（2026-11-19 实测）。
   *   - 每个级联项带 data-path-key，形如 5__RC_CASCADER_SPLIT__1000004647__...，
   *     后缀即该级 cate_id；据此可用 categoryId 精确定位，无需脆弱的中文名匹配。
   *
   * @param {string[]} path 逐级 cate_id（一级→叶子）；最后一级点选后页面会自行发榜单项请求。
   * @param {string} ruleId 捕获规则 id（用于 waitCapture 匹配 API_RESPONSE）。
   * @returns {Promise<{ok, display, captured, error}>}
   */
  async function selectCategory(path, ruleId, timeoutMs = DEFAULT_CAPTURE_MS, opts = {}) {
    const SPLIT = '__RC_CASCADER_SPLIT__';
    const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
    const responsePaths = opts.responsePaths || ['data.data_result'];
    // 目标叶子 id：显式传入优先，否则取 path 末级
    const leafId = opts.expectedCategoryId || (Array.isArray(path) ? String(path[path.length - 1] || '') : '');
    // ensureOnly：只确保类目被选中（首次点击 + 短等待），不在此捕获数据；
    //   数据捕获交给后续 SWITCH_TAB_CAPTURE（切榜时页面才发目标榜请求）。
    // skipIfPrimed：若本 tab 已选过同类目则跳过点击——「类目只触发一次」。
    const ensureOnly = Boolean(opts.ensureOnly);
    const skipIfPrimed = Boolean(opts.skipIfPrimed);
    const cfg = (dom().categoryCascader) || {};
    const rootSel = cfg.rootSelector || '.aurora-cascader';
    const itemSel = cfg.itemSelector || '.aurora-cascader-menu-item';
    const menuSel = cfg.menuSelector || '.aurora-cascader-menu';
    const valueSel = cfg.valueSelector || '.aurora-select-content-value';
    const triggerSel = cfg.triggerSelector || '.aurora-select-content';
    const ids = (Array.isArray(path) ? path : []).map(String).filter(Boolean);
    if (!ids.length) return { ok: false, error: '缺少类目路径 path' };

    // 完整鼠标事件序列——aurora cascader 必须，否则只改显示不发请求
    const fireClick = (el) => {
      const init = { bubbles: true, cancelable: true, view: window, button: 0 };
      for (const t of ['mousedown', 'mouseup', 'click']) {
        el.dispatchEvent(new MouseEvent(t, init));
      }
    };
    const visibleCascader = () => [...document.querySelectorAll(rootSel)].find(
      (el) => el.getBoundingClientRect().width > 0
    );
    const visibleMenus = () => [...document.querySelectorAll(menuSel)].filter(
      (el) => el.getBoundingClientRect().width > 0
    );
    const displayValue = () => {
      const c = visibleCascader();
      const v = c && c.querySelector(valueSel);
      return v ? (v.getAttribute('title') || v.textContent || '').trim() : null;
    };
    // 在某级菜单里按 path-key 后缀（即该级 cate_id）定位目标项
    const findItem = (cateId) => {
      for (const menu of visibleMenus()) {
        const items = [...menu.querySelectorAll(itemSel)];
        const hit = items.find((it) => {
          const pk = it.getAttribute('data-path-key') || '';
          if (!pk) return false;
          const parts = pk.split(SPLIT);
          return parts[parts.length - 1] === cateId;
        });
        if (hit) return hit;
      }
      return null;
    };

    // 幂等：本 tab 已选过同类目（页面切榜会保留类目值）→ 跳过点击，类目只触发一次。
    if (skipIfPrimed && leafId && lastSelectedCategoryId === leafId) {
      return { ok: true, primed: true, skipped: true, leafId, walked: [], display: displayValue() };
    }

    // 一次任务只允许一个采集等待器；先注册捕获，再触发点击（顺序关键）。
    // 逐级点击每一级都会触发榜单请求，前几级是中间态（data_result=[]）；只接受
    // 「全部点选完成后」返回的、含真实商品的响应，避免捕获到中间态空数据。
    let armed = false;
    let emptyFallback = null;
    // 数据正确性等位：armed 之后若捕获到「有商品但类目不匹配」的响应，说明页面只筛到
    // 上级类目就发了请求（如短视频榜只到二级家清纸品）→ 记为残留证据，绝不采信。
    let staleFallback = null;
    const isFinalRank = (msg) => {
      const d = msg && msg.data;
      let ok = false;
      try {
        if (!d || (d.st !== undefined && d.st !== 0)) return false;
        const arr = rowsAt(d, responsePaths);
        if (!Array.isArray(arr)) return false;
        const meta = msg.meta || {};
        // 类目一致性：响应 url 的 category_id 参数必须含目标叶子 id。
        // 中间态（逐级点击）本就带各级 id，故只在 armed（叶子已点选）后判定残留。
        if (armed && leafId && !urlHasCategory(meta.url, leafId)) {
          if (arr.length > 0) staleFallback = { data: d, meta: msg.meta || null };
          return false;
        }
        if (arr.length > 0) { ok = Boolean(armed); return ok; }
        // 记住最后一个空响应：目标类目确实无商品时如实上报 total=0，而非误报"未捕获"
        if (armed) emptyFallback = { data: d, meta: msg.meta || null };
        return false;
      } finally {
        noteCapture(msg, responsePaths, leafId, ok);
      }
    };
    // ensureOnly 模式不注册捕获等待器（避免留下悬挂等待器），只用短等待让点击落地。
    const captureP = ensureOnly ? null : waitCapture(ruleId, isFinalRank, timeoutMs);
    try {
      const cascader = visibleCascader();
      if (!cascader) return { ok: false, error: '未找到行业类目级联选择器（页面可能未停在商品榜单页）' };

      const alreadyOpen = cascader.querySelector('input[role=combobox]')?.getAttribute('aria-expanded') === 'true';
      if (!alreadyOpen) {
        const trigger = cascader.querySelector(triggerSel) || cascader;
        fireClick(trigger);
        await sleep(300);
      }

      const walked = [];
      for (const cateId of ids) {
        const item = findItem(cateId);
        if (!item) {
          return {
            ok: false,
            error: `类目级联中未找到 id=${cateId}（已选 ${walked.join('>') || '无'}）；请确认该类目属于当前榜单`,
            walked,
            display: displayValue()
          };
        }
        fireClick(item);
        walked.push(cateId);
        await sleep(260); // 等下一级菜单渲染
      }

      // 叶子级已点选：从这里开始才接受有商品的响应（过滤前面各级中间态）
      armed = true;
      // 记住已选类目：后续切榜复用（类目只点一次）。ensureOnly 模式不捕获数据，
      // 仅给页面一点时间让点击落地，随后由 SWITCH_TAB_CAPTURE 捕获切榜请求。
      if (lastSelectedCategoryId !== leafId) lastSelectedCategoryId = leafId;
      if (ensureOnly) {
        await sleep(200);
        return { ok: true, walked, display: displayValue(), leafId, ensureOnly: true };
      }
      let captured = await captureP;
      if (!captured && emptyFallback) captured = emptyFallback;
      const display = displayValue();
      if (!captured || !captured.data) {
        // 有商品数据但类目不匹配 → 明确报数据正确性错误，不采信上级类目残留
        if (staleFallback) {
          return {
            ok: false, categoryMismatch: true, walked, display,
            error: `榜单响应携带的是上级类目数据，不含目标类目 ${leafId}（该榜可能只筛选到上级类目）；已拒绝采信残留数据，避免返回错误商品`
          };
        }
        return {
          ok: false, error: '已选类目但未捕获到榜单响应（可能请求超时或登录态失效）', walked, display,
          diagnostics: captureDiagnostics(ruleId)
        };
      }
      return { ok: true, walked, display, captured, categoryMatched: true };
    } catch (e) {
      return { ok: false, error: 'UI 选类目异常：' + (e && e.message || e) };
    }
  }

  /** 清空已选行业类目（用于无 categoryId 的全量总榜/商品卡榜采集）。 */
  async function clearCategory() {
    lastSelectedCategoryId = null;
    const cfg = (dom().categoryCascader) || (selectors && selectors.categoryCascader) || {};
    const rootSel = cfg.rootSelector || '.aurora-cascader';
    const clearSel = cfg.clearSelector || '.aurora-select-clear, .aurora-cascader-clear, .aurora-cascader-picker-clear, [class*="cascader-clear"], [class*="select-clear"]';
    const cascader = [...document.querySelectorAll(rootSel)].find((el) => isVisibleElement(el));
    if (!cascader) return { ok: true, cleared: false, reason: 'cascader_not_found' };
    const clearBtn = [...cascader.querySelectorAll(clearSel)].find((el) => isVisibleElement(el));
    if (!clearBtn) return { ok: true, cleared: false, reason: 'already_clear_or_no_button' };
    const init = { bubbles: true, cancelable: true, view: window, button: 0 };
    for (const t of ['mousedown', 'mouseup', 'click']) clearBtn.dispatchEvent(new MouseEvent(t, init));
    await sleepMs(300);
    return { ok: true, cleared: true };
  }

  function sleepMs(ms) {
    return new Promise((r) => setTimeout(r, ms));
  }

  function setReactInputValue(input, value) {
    try {
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      setter.call(input, String(value));
    } catch (_) {
      input.value = String(value);
    }
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
  }

  /** UI 驱动采集搜索词榜（compass_rank_v3）：优先复用刚刚页面自动发出的首屏响应，否则通过 UI 切榜/触发搜索捕获带签名的响应。 */
  async function captureSearchWords(ruleId = 'search_word_rank', timeoutMs = DEFAULT_CAPTURE_MS, opts = {}) {
    const responsePaths = opts.responsePaths || ['data.module_data.info_list.compass_general_table_value.data'];
    const freshMs = Number.isFinite(opts.freshMs) ? Number(opts.freshMs) : 12000;
    const cached = lastCapturedByRule.get(ruleId);
    if (cached && Date.now() - cached.at <= freshMs) {
      const arr = rowsAt(cached.data, responsePaths);
      let pn = 1;
      try { pn = Number(new URL((cached.meta && cached.meta.url) || '').searchParams.get('page_no')) || 1; } catch (_) {}
      if (Array.isArray(arr) && arr.length > 0 && pn === 1) {
        return { ok: true, captured: { data: cached.data, meta: cached.meta }, source: 'fresh-page-load' };
      }
    }

    let emptyFallback = null;
    let emptyTimer = null;
    let emptyResolve = null;
    const emptyP = new Promise((resolve) => { emptyResolve = resolve; });
    const isWordRank = (msg) => {
      const d = msg && msg.data;
      let ok = false;
      try {
        if (!d || (d.st !== undefined && d.st !== 0)) return false;
        const arr = rowsAt(d, responsePaths);
        if (!Array.isArray(arr)) return false;
        if (arr.length > 0) { ok = true; return true; }
        if (!emptyFallback) {
          emptyFallback = { data: d, meta: msg.meta || null };
          emptyTimer = setTimeout(() => { if (emptyResolve) emptyResolve('empty'); }, 2500);
        }
        return false;
      } finally {
        noteCapture(msg, responsePaths, null, ok);
      }
    };

    const captureP = waitCapture(ruleId, isWordRank, timeoutMs);
    const cfg = dom();
    const tabs = Array.from(document.querySelectorAll(cfg.tabButtons || '[role=tab], .aurora-tabs-tab-btn, .ecom-tabs-tab-btn'))
      .filter((b) => isVisibleElement(b));
    if (tabs.length >= 2) {
      const active = tabs.find((b) => b.getAttribute('aria-selected') === 'true' || String(b.className || '').includes('active')) || tabs[0];
      const other = tabs.find((b) => b !== active && !String(b.className || '').includes('disabled'));
      if (other) {
        other.click();
        await sleepMs(1200);
        active.click();
      }
    } else {
      const saCfg = cfg.searchAnalysis || {};
      const btn = Array.from(document.querySelectorAll(saCfg.searchButton || 'button[type="submit"], [class*="search"] button'))
        .find((b) => isVisibleElement(b) && !b.disabled);
      if (btn) btn.click();
    }

    const raced = await Promise.race([captureP, emptyP]);
    if (emptyTimer) clearTimeout(emptyTimer);
    let captured = raced === 'empty' ? null : raced;
    if (!captured && emptyFallback) captured = emptyFallback;
    if (!captured || !captured.data) {
      return {
        ok: false,
        error: '搜索词分析页面未捕获到搜词榜响应',
        diagnostics: captureDiagnostics(ruleId)
      };
    }
    return { ok: true, captured, source: 'ui-driven-capture' };
  }

  /** UI 驱动采集词下商品（industry_detail_list_v2）：在搜索词分析页搜索并点击对应词详情，捕获带签名的响应。 */
  async function captureWordProducts(word, ruleId = 'search_word_products', timeoutMs = DEFAULT_CAPTURE_MS, opts = {}) {
    const targetWord = String(word || '').trim();
    if (!targetWord) return { ok: false, error: 'word 不能为空' };
    const responsePaths = opts.responsePaths || ['data.module_data.info_list.compass_general_table_value.data'];
    let emptyFallback = null;
    let emptyTimer = null;
    let emptyResolve = null;
    const emptyP = new Promise((resolve) => { emptyResolve = resolve; });
    const isWordProducts = (msg) => {
      const d = msg && msg.data;
      let ok = false;
      try {
        if (!d || (d.st !== undefined && d.st !== 0)) return false;
        const arr = rowsAt(d, responsePaths);
        if (!Array.isArray(arr)) return false;
        const metaUrl = (msg.meta && msg.meta.url) || '';
        try {
          const q = new URL(metaUrl).searchParams.get('query');
          if (q && q.trim() !== targetWord) return false;
        } catch (_) {}
        if (arr.length > 0) { ok = true; return true; }
        if (!emptyFallback) {
          emptyFallback = { data: d, meta: msg.meta || null };
          emptyTimer = setTimeout(() => { if (emptyResolve) emptyResolve('empty'); }, 2500);
        }
        return false;
      } finally {
        noteCapture(msg, responsePaths, null, ok);
      }
    };

    let resolved = false;
    const captureP = waitCapture(ruleId, isWordProducts, timeoutMs).then((res) => {
      resolved = true;
      return res;
    });

    const saCfg = (dom().searchAnalysis) || {};
    const input = Array.from(document.querySelectorAll(saCfg.searchInput || "input[placeholder*='搜索'], input[type='search']"))
      .find((el) => isVisibleElement(el));
    if (input) {
      input.focus();
      setReactInputValue(input, targetWord);
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
      input.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', bubbles: true }));
      const btn = Array.from(document.querySelectorAll(saCfg.searchButton || 'button[type="submit"], [class*="search"] button'))
        .find((b) => isVisibleElement(b) && !b.disabled);
      if (btn) btn.click();
      await sleepMs(1200);
    }

    if (!resolved) {
      const rows = Array.from(document.querySelectorAll(dom().tableRow || 'tbody tr')).filter((r) => isVisibleElement(r));
      const matchedRow = rows.find((r) => (r.textContent || '').includes(targetWord)) || rows[0];
      if (matchedRow) {
        const triggers = Array.from(matchedRow.querySelectorAll(saCfg.detailTriggers || 'a, button, [role="button"], [class*="detail"], [class*="product"]'))
          .filter((el) => isVisibleElement(el));
        const detailBtn = triggers.find((el) => /商品|详情|分析|查看/.test(el.textContent || '')) || triggers[0];
        if (detailBtn) detailBtn.click();
      }
    }

    const raced = await Promise.race([captureP, emptyP]);
    if (emptyTimer) clearTimeout(emptyTimer);
    let captured = raced === 'empty' ? null : raced;
    if (!captured && emptyFallback) captured = emptyFallback;
    if (!captured || !captured.data) {
      return {
        ok: false,
        error: `「${targetWord}」词下商品未捕获到响应`,
        diagnostics: captureDiagnostics(ruleId)
      };
    }
    return { ok: true, captured, source: 'ui-driven-capture' };
  }

  // ------------------------------------------------------------- SW 指令入口
  chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!message || message.type !== 'PROBE_EXEC') return;

    const { commandId, action, params = {} } = message;
    (async () => {
      // 每条指令都携带 SW 当前 channelToken（execOnPage 统一注入）。
      // 这里无条件同步：服务重启 / 多标签页场景下，HELLO 可能下发给了另一个 tab，
      // 导致本 tab 的 inject 没有 token、PAGE_FETCH 被 inject 静默丢弃而超时。
      // 收到任意指令时纠正 token，保证当前 tab 的 MAIN world 探针始终可用。
      if (message.channelToken && message.channelToken !== channelToken) {
        channelToken = message.channelToken;
        toInject('SET_CHANNEL_TOKEN', { channelToken, selectors: params.selectors || selectors });
      }

      switch (action) {
        case 'HELLO':
          // 首次握手：把 SW 拿到的 channelToken + selectors 下发给 inject
          channelToken = message.channelToken || (params && params.token) || channelToken;
          selectors = message.selectors || (params && params.selectors) || selectors;
          if (channelToken) toInject('SET_CHANNEL_TOKEN', { channelToken, selectors });
          return { ok: true, url: location.href, loggedIn: detectLogin(), title: document.title };

        case 'WAIT_READY':
          return await waitReady(params.selectors, params.timeoutMs || 15000);

        case 'SET_RULES':
          return setRules(params.rules);

        case 'PAGE_FETCH':
          return await pageFetch(params.url, params.init, params.timeoutMs || 30000);

        case 'WAIT_CAPTURE':
          return await waitCapture(params.ruleId, null, params.timeoutMs || DEFAULT_CAPTURE_MS) || { ok: false, error: '等待榜单响应超时' };

        case 'GET_CATEGORY':
          return (await waitCategory(params.timeoutMs || 15000)) || { ok: false, error: '等待类目数据超时' };

        case 'SELECT_CATEGORY':
          return await selectCategory(params.path, params.ruleId, params.timeoutMs || DEFAULT_CAPTURE_MS, {
            responsePaths: params.responsePaths,
            expectedCategoryId: params.expectedCategoryId,
            ensureOnly: params.ensureOnly,
            skipIfPrimed: params.skipIfPrimed
          });

        case 'CLEAR_CATEGORY':
          return await clearCategory();

        case 'CAPTURE_SEARCH_WORDS':
          return await captureSearchWords(params.ruleId || 'search_word_rank', params.timeoutMs || DEFAULT_CAPTURE_MS, {
            responsePaths: params.responsePaths,
            freshMs: params.freshMs
          });

        case 'CAPTURE_WORD_PRODUCTS':
          return await captureWordProducts(params.word, params.ruleId || 'search_word_products', params.timeoutMs || DEFAULT_CAPTURE_MS, {
            responsePaths: params.responsePaths
          });

        case 'SWITCH_TAB':
          return await switchTab(String(params.label || ''), {
            force: Boolean(params.force), reclickMs: params.reclickMs
          });

        case 'SWITCH_TAB_CAPTURE':
          return await switchTabCapture(
            String(params.label || ''),
            params.ruleId,
            params.timeoutMs || DEFAULT_CAPTURE_MS,
            {
              responsePaths: params.responsePaths,
              expectedCategoryId: params.expectedCategoryId,
              guardMs: params.guardMs,
              loadMs: params.loadMs,
              reclickMs: params.reclickMs
            }
          );

        case 'NEXT_PAGE':
          return nextPage();

        case 'NEXT_PAGE_CAPTURE':
          return await nextPageCapture(
            params.ruleId,
            Number(params.before) || 0,
            params.timeoutMs || DEFAULT_CAPTURE_MS,
            {
              responsePaths: params.responsePaths,
              expectedCategoryId: params.expectedCategoryId
            }
          );

        case 'PAGINATION':
          return paginationState();

        case 'READ_PRICES':
          return await readPrices(params);

        case 'PING':
          return { ok: true, url: location.href, loggedIn: detectLogin() };

        default:
          return { ok: false, error: `未知探针指令：${action}` };
      }
    })()
      .then((payload) => sendResponse({ commandId, ok: true, payload }))
      .catch((e) => sendResponse({ commandId, ok: false, error: String(e && e.message || e) }));

    return true; // 异步 sendResponse
  });

  chrome.runtime.sendMessage({ type: 'PROBE_EVENT', event: 'ready', url: location.href, loggedIn: detectLogin() });
})();
