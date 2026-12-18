'use strict';

(function () {
  let ctx = null;

  const RANK_LABELS = {
    rank_total: '总榜',
    rank_search: '搜索榜',
    rank_live: '直播榜',
    rank_card: '商品卡榜',
    rank_author: '达人带货榜',
    rank_video: '短视频榜',
    rank_realtime: '实时爆品榜',
    rank_refund_after_buy: '退后购买榜',
    rank_peer_low_refund: '同行低退榜',
  };

  const STATUS_META = {
    pending: { label: '待评估', cls: 'is-muted' },
    shortlisted: { label: '已入选 · 待找货', cls: 'is-accent' },
    promoted: { label: '已立项/上架', cls: 'is-ok' },
    rejected: { label: '已淘汰', cls: 'is-danger' },
  };

  const AI_REVIEW_META = {
    pending: { label: 'AI 待初审', cls: 'is-muted' },
    passed: { label: 'AI 初审通过', cls: 'is-ok' },
    flagged: { label: 'AI 提示复核', cls: 'is-warn' },
    rejected: { label: 'AI 建议淘汰', cls: 'is-danger' },
    failed: { label: 'AI 审核异常', cls: 'is-danger' },
  };

  const RISK_META = {
    none: { label: '无侵权风险', cls: 'is-ok' },
    low: { label: '低风险', cls: 'is-ok' },
    medium: { label: '中风险', cls: 'is-warn' },
    high: { label: '高风险', cls: 'is-danger' },
  };

  const PLATFORM_LABELS = {
    douyin: '抖音电商',
    taobao: '淘宝',
    tmall: '天猫',
    pinduoduo: '拼多多',
    jd: '京东',
    xiaohongshu: '小红书',
    weixin_shop: '微信小店',
    amazon: 'Amazon',
    '1688': '1688',
    other: '其他平台',
  };

  const DEFAULT_SOURCE = 'mcp-douyin-compass';

  const SOURCE_LABELS = {
    'mcp-douyin-compass': '罗盘商品榜单',
    'mcp-douyin-compass:search': '罗盘搜索词',
    url_import: 'URL 导入',
    jushuitan: '聚水潭货盘',
    'mcp-jst': '聚水潭 ERP',
  };

  function safeHref(raw) {
    const text = String(raw || '').trim();
    if (!text) return '';
    const normalized = text.startsWith('//') ? `https:${text}` : text;
    return /^https?:\/\//i.test(normalized) ? normalized : '';
  }

  const src = {
    loading: false,
    loaded: false,
    error: '',
    rows: [],
    rankFacets: [],
    summary: {
      totalAll: 0,
      pendingCount: 0,
      shortlistedCount: 0,
      rejectedCount: 0,
      promotedCount: 0,
      sourcedCount: 0,
      pricedCount: 0,
    },
    providers: {
      selectionChannels: [],
      supplierProviders: [],
      marketPlatforms: [],
    },
    providersLoaded: false,

    viewMode: 'cards', // cards | table
    advancedOpen: false,
    selectedIds: new Set(),
    batchSourceBusy: false,
    batchReviewBusy: false,
    promotingId: 0,

    filters: {
      status: 'all',
      aiReviewStatus: 'all',
      source: DEFAULT_SOURCE,
      rank: 'all',
      q: '',
      taskId: 'all',
      priceMin: '',
      priceMax: '',
      rankMax: '',
      hitMin: '',
      salesMin: '',
      ordersMin: '',
      rateMin: '',
      hasSupplier: 'all',
      hasMarketPrice: 'all',
      timeRange: 'all',
      sortBy: 'rank',
      sortDir: 'asc',
    },

    // 罗盘实时类目树（仅存内存，同步自 /api/business/compass/categories/sync）
    compassTree: [],
    compassLeafCount: 0,
    compassSyncedAt: '',
    compassSyncing: false,
    compassError: '',

    // 采集弹窗状态
    collect: {
      tab: 'douyin_compass_rank',
      catOpen: false,
      catPath: [],
      catFilter: '',
      selectedCategoryId: '',
      selectedCategoryPath: '',
      selectedCategoryIsLeaf: true,
      taskId: '',
      dateRange: '7',
      pages: 1,
      busy: false,
      lastResult: null,
      // 搜索词
      wordCategoryId: '',
      wordsDateRange: '7',
      wordsPages: 1,
      wordsLoading: false,
      wordsList: [],
      selectedWords: new Set(),
      manualWords: '',
      wordProductsBusy: false,
      // URL 导入
      rawUrls: '',
      urlTaskId: '',
      urlNote: '',
      urlShortlist: false,
      urlBusy: false,
    },

    // 详情/找货/全网比价弹窗状态
    detail: {
      id: 0,
      loading: false,
      error: '',
      data: null, // { candidate, suppliers, marketPrices, pricingAnalysis }
      tab: 'suppliers', // overview | suppliers | pricing
      supplierProvider: '1688',
      searchMode: 'keyword', // keyword | image
      searchQuery: '',
      searchImageUrl: '',
      searchSort: 'relevance',
      searching: false,
      searchError: '',
      searchOffers: [],
      manualOpen: false,
      refreshingQuoteId: 0,
      // 互动定价模型参数
      pricing: {
        retailYuan: '',
        targetMarginPct: 35,
        fulfillmentShippingYuan: 3.5,
        commissionPct: 5,
        returnLossPct: 8,
        adPct: 12,
      },
    },
  };

  let errorListenerAttached = false;
  function ensureImageErrorFallback() {
    if (errorListenerAttached || typeof document === 'undefined' || !document.addEventListener) return;
    errorListenerAttached = true;
    document.addEventListener('error', (event) => {
      const img = event.target;
      if (!img || img.tagName !== 'IMG') return;
      if (!img.classList?.contains('src-thumb') && !img.classList?.contains('src-tbl-img') && !img.classList?.contains('src-detail-thumb') && !img.classList?.contains('src-offer-img')) {
        return;
      }
      img.hidden = true;
      const wrap = img.parentElement;
      if (wrap && !wrap.querySelector('.src-thumb-fallback')) {
        const ph = document.createElement('div');
        ph.className = 'src-thumb-fallback';
        ph.innerHTML = ctx ? ctx.icon('image') : '';
        wrap.appendChild(ph);
      }
    }, true);
  }

  function init(shared) {
    ctx = shared;
    ensureImageErrorFallback();
  }

  function reset() {
    src.loaded = false;
    src.rows = [];
    src.rankFacets = [];
    src.selectedIds = new Set();
    src.detail.data = null;
    src.detail.id = 0;
  }

  /* ---------------- Formatting Helpers ---------------- */
  function centsToYuan(cents, fallback = '—') {
    const n = Number(cents);
    if (!Number.isFinite(n) || n <= 0) return fallback;
    return '¥' + (n / 100).toFixed(2).replace(/\.00$/, '');
  }

  function centsToNumStr(cents) {
    const n = Number(cents);
    if (!Number.isFinite(n) || n <= 0) return '';
    return (n / 100).toFixed(2).replace(/\.00$/, '');
  }

  function fmtCompact(num) {
    const n = Number(num);
    if (!Number.isFinite(n) || n <= 0) return '—';
    if (n >= 10000) return (n / 10000).toFixed(1).replace(/\.0$/, '') + '万';
    return String(Math.round(n));
  }

  function fmtPercent(rate01) {
    const n = Number(rate01);
    if (!Number.isFinite(n) || n <= 0) return '—';
    return (n * 100).toFixed(1) + '%';
  }

  function rankLabel(code) {
    if (!code) return '';
    if (RANK_LABELS[code]) return RANK_LABELS[code];
    if (code.startsWith('search_word:')) return `词:${code.slice('search_word:'.length)}`;
    return PLATFORM_LABELS[code] || code;
  }

  function sourceLabel(server) {
    if (!server) return '未知来源';
    return SOURCE_LABELS[server] || server;
  }

  function platformLabel(code) {
    return PLATFORM_LABELS[String(code || '').toLowerCase()] || code || '其他';
  }

  function marginTone(rate01, targetRate01 = 0.35) {
    const r = Number(rate01) || 0;
    if (r >= targetRate01) return 'is-ok';
    if (r >= 0.15) return 'is-warn';
    return 'is-danger';
  }

  function purchasePriceCents(quote) {
    if (!quote) return 0;
    return Math.max(0, Number(quote.unitPriceCents) || 0) + Math.max(0, Number(quote.shippingFeeCents) || 0);
  }

  function purchaseBreakdownHTML(quote) {
    const unit = Math.max(0, Number(quote?.unitPriceCents) || 0);
    const ship = Math.max(0, Number(quote?.shippingFeeCents) || 0);
    const total = unit + ship;
    const shipLabel = ship > 0 ? `运 ${centsToYuan(ship)}` : '包邮';
    return `<b>${centsToYuan(total)}</b> <small>(货 ${centsToYuan(unit)} + ${shipLabel})</small>`;
  }

  function aiReviewMeta(status) {
    const key = String(status || 'pending').toLowerCase();
    return AI_REVIEW_META[key] || { label: status || 'AI 待初审', cls: 'is-muted' };
  }

  function riskMeta(level) {
    const key = String(level || '').toLowerCase();
    return RISK_META[key] || { label: level || '未评估', cls: 'is-muted' };
  }

  function parseSellingPoints(row) {
    if (Array.isArray(row?.sellingPoints)) return row.sellingPoints.filter(Boolean);
    if (typeof row?.sellingPointsJson === 'string' && row.sellingPointsJson.trim()) {
      try {
        const arr = JSON.parse(row.sellingPointsJson);
        return Array.isArray(arr) ? arr.filter(Boolean) : [];
      } catch (_) {
        return [];
      }
    }
    return [];
  }

  /** 与后端 SourcingPricingHelper.Analyze 完全同公式的实时测算函数 */
  function computePricingModel(candidate, selectedSupplier, marketPrices, pricingOpts) {
    const validMarket = (marketPrices || [])
      .map((m) => Number(m.salePriceCents) || 0)
      .filter((p) => p > 0)
      .sort((a, b) => a - b);

    let marketMin = 0, marketMedian = 0, marketMax = 0, marketAvg = 0;
    if (validMarket.length) {
      marketMin = validMarket[0];
      marketMax = validMarket[validMarket.length - 1];
      const mid = Math.floor(validMarket.length / 2);
      marketMedian = validMarket.length % 2 === 1
        ? validMarket[mid]
        : Math.round((validMarket[mid - 1] + validMarket[mid]) / 2);
      marketAvg = Math.round(validMarket.reduce((s, v) => s + v, 0) / validMarket.length);
    }

    const recommendedCents = marketMedian > 0 ? marketMedian : Math.max(0, Number(candidate?.priceSuggestedCents) || 0);
    const manualRetailYuan = parseFloat(pricingOpts?.retailYuan);
    const appliedRetail = Number.isFinite(manualRetailYuan) && manualRetailYuan > 0
      ? Math.round(manualRetailYuan * 100)
      : recommendedCents;

    const unitPrice = selectedSupplier ? Math.max(0, Number(selectedSupplier.unitPriceCents) || 0) : 0;
    const supShip = selectedSupplier ? Math.max(0, Number(selectedSupplier.shippingFeeCents) || 0) : 0;
    const fulShip = Math.max(0, Math.round((parseFloat(pricingOpts?.fulfillmentShippingYuan) || 0) * 100));

    const targetMargin = Math.min(0.9, Math.max(0, (parseFloat(pricingOpts?.targetMarginPct) || 0) / 100));
    const commRate = Math.min(0.9, Math.max(0, (parseFloat(pricingOpts?.commissionPct) || 0) / 100));
    const retRate = Math.min(0.9, Math.max(0, (parseFloat(pricingOpts?.returnLossPct) || 0) / 100));
    const adRate = Math.min(0.9, Math.max(0, (parseFloat(pricingOpts?.adPct) || 0) / 100));

    const platformFee = Math.round(appliedRetail * commRate);
    const returnLoss = Math.round(appliedRetail * retRate);
    const adCost = Math.round(appliedRetail * adRate);
    const totalCost = unitPrice + supShip + fulShip + platformFee + returnLoss + adCost;
    const grossProfit = appliedRetail - totalCost;
    const grossMarginRate = appliedRetail > 0 ? grossProfit / appliedRetail : 0;

    const maxRateBudget = Math.max(0, 1 - targetMargin - commRate - retRate - adRate);
    const maxAcceptablePurchaseCents = appliedRetail > 0
      ? Math.max(0, Math.floor(appliedRetail * maxRateBudget) - fulShip - supShip)
      : 0;

    return {
      sampleCount: validMarket.length,
      marketMinCents: marketMin,
      marketMedianCents: marketMedian,
      marketAvgCents: marketAvg,
      marketMaxCents: marketMax,
      recommendedRetailCents: recommendedCents,
      appliedRetailCents: appliedRetail,
      unitPriceCents: unitPrice,
      supplierShippingCents: supShip,
      fulfillmentShippingCents: fulShip,
      platformFeeCents: platformFee,
      returnLossCents: returnLoss,
      adCostCents: adCost,
      totalCostCents: totalCost,
      grossProfitCents: grossProfit,
      grossMarginRate,
      targetMarginRate: targetMargin,
      maxAcceptablePurchaseCents,
      hasSupplier: Boolean(selectedSupplier),
      meetsTargetMargin: appliedRetail > 0 && Boolean(selectedSupplier) && grossMarginRate >= targetMargin,
    };
  }

  /* ---------------- Data Loading ---------------- */
  function buildQueryString() {
    const f = src.filters;
    const p = new URLSearchParams();
    p.set('limit', '200');
    if (f.status && f.status !== 'all') p.set('status', f.status);
    if (f.aiReviewStatus && f.aiReviewStatus !== 'all') p.set('aiReviewStatus', f.aiReviewStatus);
    if (f.source && f.source !== 'all') p.set('source', f.source);
    if (f.rank && f.rank !== 'all') p.set('rank', f.rank);
    if (f.taskId && f.taskId !== 'all') p.set('taskId', f.taskId);
    if (f.q && f.q.trim()) p.set('q', f.q.trim());
    if (f.priceMin !== '') p.set('priceMin', f.priceMin);
    if (f.priceMax !== '') p.set('priceMax', f.priceMax);
    if (f.rankMax !== '') p.set('rankMax', f.rankMax);
    if (f.hitMin !== '') p.set('hitMin', f.hitMin);
    if (f.salesMin !== '') p.set('salesMin', f.salesMin);
    if (f.ordersMin !== '') p.set('ordersMin', f.ordersMin);
    if (f.rateMin !== '') p.set('rateMin', f.rateMin);
    if (f.hasSupplier && f.hasSupplier !== 'all') p.set('hasSupplier', f.hasSupplier);
    if (f.hasMarketPrice && f.hasMarketPrice !== 'all') p.set('hasMarketPrice', f.hasMarketPrice);
    if (f.timeRange && f.timeRange !== 'all') p.set('timeRange', f.timeRange);
    if (f.sortBy) p.set('sortBy', f.sortBy);
    if (f.sortDir) p.set('sortDir', f.sortDir);
    return p.toString();
  }

  async function loadProviders(silent = true) {
    const res = await ctx.apiRequest('GET', '/api/business/sourcing/providers');
    if (res.ok && res.data) {
      src.providers = {
        selectionChannels: Array.isArray(res.data.selectionChannels) ? res.data.selectionChannels : [],
        supplierProviders: Array.isArray(res.data.supplierProviders) ? res.data.supplierProviders : [],
        marketPlatforms: Array.isArray(res.data.marketPlatforms) ? res.data.marketPlatforms : [],
      };
      src.providersLoaded = true;
      if (!silent && ctx.state.view === 'sourcing') refreshViewParts();
    }
  }

  async function loadCandidates(force = false, opts = {}) {
    if (!ctx) return;
    if (src.loading && !force) return;
    src.loading = true;
    src.error = '';
    if (!opts.silent && ctx.state.view === 'sourcing') refreshViewParts();

    const qs = buildQueryString();
    const res = await ctx.apiRequest('GET', `/api/business/selection-candidates?${qs}`);
    src.loading = false;

    if (!res.ok) {
      src.error = res.error || '加载选品候选池失败';
      if (!opts.silentToast) ctx.toast(src.error, 'error');
    } else {
      src.loaded = true;
      src.rows = Array.isArray(res.data?.rows) ? res.data.rows : [];
      src.rankFacets = Array.isArray(res.data?.rankFacets) ? res.data.rankFacets : [];
      if (res.data?.summary) src.summary = res.data.summary;
      // 保留当前仍在列表里的勾选
      const alive = new Set(src.rows.map((r) => r.id));
      src.selectedIds = new Set([...src.selectedIds].filter((id) => alive.has(id)));
    }

    if (ctx.state.view === 'sourcing') refreshViewParts();
  }

  async function refreshAll() {
    await Promise.all([loadProviders(true), loadCandidates(true)]);
  }

  /* ---------------- Main Page Render ---------------- */
  function getSourceOptions() {
    const channels = src.providers.selectionChannels || [];
    const sourceOptions = [
      ['all', '全部选品来源'],
      ...channels.map((c) => [c.sourceServer, c.name]),
    ];
    // 确保包含已有数据里的来源但不重复
    const seenSources = new Set(sourceOptions.map(([k]) => k));
    for (const [k, label] of Object.entries(SOURCE_LABELS)) {
      if (!seenSources.has(k)) sourceOptions.push([k, label]);
    }
    return sourceOptions;
  }

  function renderSourceOptionsHTML(selectedSource) {
    return getSourceOptions()
      .map(([k, label]) => `<option value="${ctx.esc(k)}"${selectedSource === k ? ' selected' : ''}>${ctx.esc(label)}</option>`)
      .join('');
  }

  function renderSourcingPage() {
    const main = ctx.$('#appMain');
    if (!main) return;
    main.innerHTML = `<div class="wide-stage src-stage" id="srcStage">
      <div id="srcHeaderWrap">${renderHeaderHTML()}</div>
      ${renderToolbarHTML()}
      <div id="srcSubFilterWrap">${renderSubFilterPanelHTML()}</div>
      <div id="srcBodyWrap">${renderBodyHTML()}</div>
    </div>`;

    if (!src.providersLoaded) loadProviders(false);
    if (!src.loaded && !src.loading) loadCandidates(false, { silent: true });
  }

  function refreshViewParts() {
    if (!ctx || ctx.state.view !== 'sourcing') return;
    const stage = ctx.$('#srcStage');
    if (!stage) {
      renderSourcingPage();
      return;
    }
    const headerWrap = ctx.$('#srcHeaderWrap');
    if (headerWrap) headerWrap.innerHTML = renderHeaderHTML();
    const row1 = ctx.$('#srcToolbarRow1');
    if (row1) row1.innerHTML = renderToolbarRow1HTML();
    const sourceSel = ctx.$('#srcFilterSource');
    if (sourceSel && document.activeElement !== sourceSel) {
      sourceSel.innerHTML = renderSourceOptionsHTML(src.filters.source);
    }
    const subWrap = ctx.$('#srcSubFilterWrap');
    if (subWrap) subWrap.innerHTML = renderSubFilterPanelHTML();
    const body = ctx.$('#srcBodyWrap');
    if (body) body.innerHTML = renderBodyHTML();
  }

  function renderHeaderHTML() {
    return `<div class="page-head src-head" id="srcHeader">
      <div>
        <div class="eyebrow">EXTENSIBLE SELECTION &amp; SOURCING WORKBENCH</div>
        <h1>选品 &amp; 1688 找货工作台</h1>
      </div>
      <div class="src-head-actions">
        <button type="button" class="btn small" data-src-action="refresh" ${src.loading ? 'disabled' : ''}>${ctx.icon('refresh')}<span>${src.loading ? '加载中…' : '刷新'}</span></button>
        <button type="button" class="btn small" data-src-action="open-workflow">${ctx.icon('workflow')}<span>发起工作流</span></button>
        <button type="button" class="btn small" data-src-action="ai-overview">${ctx.icon('sparkle')}<span>AI 选品统筹</span></button>
        <button type="button" class="btn primary small" data-src-action="open-collect">${ctx.icon('plus')}<span>发起选品采集</span></button>
      </div>
    </div>`;
  }

  function renderToolbarRow1HTML() {
    const f = src.filters;
    const s = src.summary || {};
    const statusPills = [
      ['all', '全部', s.totalAll ?? 0],
      ['pending', '待评估', s.pendingCount ?? 0],
      ['shortlisted', '已入选', s.shortlistedCount ?? 0],
      ['promoted', '已立项', s.promotedCount ?? 0],
      ['rejected', '已淘汰', s.rejectedCount ?? 0],
    ];
    return `<div class="ag-filter-pills">
        ${statusPills.map(([k, label, count]) => `<button type="button" class="ag-pill-btn ${f.status === k ? 'active' : ''}" data-src-action="filter-status" data-status="${k}">${label}<span class="src-pill-count">${count}</span></button>`).join('')}
      </div>
      <div class="src-view-switch">
        <button type="button" class="user-act-btn ${src.advancedOpen ? 'is-on' : ''}" data-src-action="toggle-advanced">${ctx.icon('sliders')}<span>高级筛选</span></button>
        <button type="button" class="ag-pill-btn ${src.viewMode === 'cards' ? 'active' : ''}" data-src-action="view-mode" data-mode="cards">卡片</button>
        <button type="button" class="ag-pill-btn ${src.viewMode === 'table' ? 'active' : ''}" data-src-action="view-mode" data-mode="table">表格</button>
      </div>`;
  }

  function renderSortSelectHTML(f) {
    return `<select id="srcFilterSort" class="mini-select src-subfilter-sort">
      <option value="rank:asc"${f.sortBy === 'rank' && f.sortDir === 'asc' ? ' selected' : ''}>按最好名次 ↑</option>
      <option value="hit:desc"${f.sortBy === 'hit' ? ' selected' : ''}>按上榜次数 ↓</option>
      <option value="sales:desc"${f.sortBy === 'sales' ? ' selected' : ''}>按销售额 ↓</option>
      <option value="orders:desc"${f.sortBy === 'orders' ? ' selected' : ''}>按销量 ↓</option>
      <option value="rate:desc"${f.sortBy === 'rate' ? ' selected' : ''}>按转化率 ↓</option>
      <option value="price:desc"${f.sortBy === 'price' && f.sortDir === 'desc' ? ' selected' : ''}>按建议价 ↓</option>
      <option value="price:asc"${f.sortBy === 'price' && f.sortDir === 'asc' ? ' selected' : ''}>按建议价 ↑</option>
      <option value="created:desc"${f.sortBy === 'created' ? ' selected' : ''}>最新入库 ↓</option>
    </select>`;
  }

  function renderToolbarHTML() {
    const f = src.filters;
    const uniqueTasks = [...new Set(src.rows.map((r) => r.taskId).filter(Boolean))];

    return `<section class="src-filter-card">
      <div class="src-filter-row1" id="srcToolbarRow1">
        ${renderToolbarRow1HTML()}
      </div>

      <div class="src-filter-row2">
        <input id="srcSearchQ" type="search" class="text-input src-search-input" value="${ctx.esc(f.q)}" placeholder="搜索商品标题 / 商品 ID / 任务号 / 淘汰原因…">
        <select id="srcFilterSource" class="mini-select">
          ${renderSourceOptionsHTML(f.source)}
        </select>
        <select id="srcFilterAiReview" class="mini-select">
          <option value="all"${f.aiReviewStatus === 'all' ? ' selected' : ''}>AI 初审：全部</option>
          <option value="pending"${f.aiReviewStatus === 'pending' ? ' selected' : ''}>待初审</option>
          <option value="passed"${f.aiReviewStatus === 'passed' ? ' selected' : ''}>已通过</option>
          <option value="flagged"${f.aiReviewStatus === 'flagged' ? ' selected' : ''}>提示复核</option>
          <option value="rejected"${f.aiReviewStatus === 'rejected' ? ' selected' : ''}>建议淘汰</option>
          <option value="failed"${f.aiReviewStatus === 'failed' ? ' selected' : ''}>审核异常</option>
        </select>
      </div>

      <div id="srcAdvPanel" class="src-adv-panel" ${src.advancedOpen ? '' : 'hidden'}>
        <div class="src-adv-grid">
          <div class="field"><label>售价范围(元)</label><div class="src-range-pair"><input id="srcPriceMin" type="number" class="text-input" placeholder="最低" value="${ctx.esc(f.priceMin)}"><span>~</span><input id="srcPriceMax" type="number" class="text-input" placeholder="最高" value="${ctx.esc(f.priceMax)}"></div></div>
          <div class="field"><label>名次不差于</label><input id="srcRankMax" type="number" class="text-input" placeholder="如 20" value="${ctx.esc(f.rankMax)}"></div>
          <div class="field"><label>多榜命中 ≥</label><input id="srcHitMin" type="number" class="text-input" placeholder="如 2" value="${ctx.esc(f.hitMin)}"></div>
          <div class="field"><label>销售额 ≥(元)</label><input id="srcSalesMin" type="number" class="text-input" placeholder="如 10000" value="${ctx.esc(f.salesMin)}"></div>
          <div class="field"><label>销量 ≥</label><input id="srcOrdersMin" type="number" class="text-input" placeholder="如 100" value="${ctx.esc(f.ordersMin)}"></div>
          <div class="field"><label>转化率 ≥(%)</label><input id="srcRateMin" type="number" step="0.1" class="text-input" placeholder="如 3" value="${ctx.esc(f.rateMin)}"></div>
          <div class="field"><label>货源状态</label>
            <select id="srcHasSupplier" class="text-input">
              <option value="all"${f.hasSupplier === 'all' ? ' selected' : ''}>全部</option>
              <option value="yes"${f.hasSupplier === 'yes' ? ' selected' : ''}>已匹配供应商</option>
              <option value="no"${f.hasSupplier === 'no' ? ' selected' : ''}>未找货</option>
            </select>
          </div>
          <div class="field"><label>全网比价</label>
            <select id="srcHasMarketPrice" class="text-input">
              <option value="all"${f.hasMarketPrice === 'all' ? ' selected' : ''}>全部</option>
              <option value="yes"${f.hasMarketPrice === 'yes' ? ' selected' : ''}>已有全网比价</option>
              <option value="no"${f.hasMarketPrice === 'no' ? ' selected' : ''}>待做比价</option>
            </select>
          </div>
          <div class="field"><label>入库时间</label>
            <select id="srcTimeRange" class="text-input">
              <option value="all"${f.timeRange === 'all' ? ' selected' : ''}>全部时间</option>
              <option value="today"${f.timeRange === 'today' ? ' selected' : ''}>今天</option>
              <option value="7d"${f.timeRange === '7d' ? ' selected' : ''}>近 7 天</option>
              <option value="30d"${f.timeRange === '30d' ? ' selected' : ''}>近 30 天</option>
            </select>
          </div>
          <div class="field"><label>归属任务单</label>
            <select id="srcTaskId" class="text-input">
              <option value="all"${f.taskId === 'all' ? ' selected' : ''}>全部任务</option>
              ${uniqueTasks.map((t) => `<option value="${ctx.esc(t)}"${f.taskId === t ? ' selected' : ''}>${ctx.esc(t)}</option>`).join('')}
            </select>
          </div>
        </div>
        <div class="src-adv-foot">
          <button type="button" class="btn small" data-src-action="reset-filters">重置全部条件</button>
          <button type="button" class="btn primary small" data-src-action="apply-filters">应用筛选</button>
        </div>
      </div>
    </section>`;
  }

  function getSubFilterConfig() {
    const f = src.filters;
    const source = f.source || DEFAULT_SOURCE;
    const facets = Array.isArray(src.rankFacets) ? src.rankFacets : [];
    const facetMap = new Map(facets.map((x) => [x.code, Number(x.count) || 0]));

    const buildFromEntries = (entries, includeExtras = true) => {
      const items = entries.map(([code, label]) => ({
        code,
        label,
        count: facetMap.get(code) || 0,
      }));
      if (includeExtras) {
        const seen = new Set(items.map((x) => x.code));
        for (const { code, count } of facets) {
          if (!seen.has(code)) {
            items.push({ code, label: rankLabel(code), count: Number(count) || 0 });
          }
        }
      }
      return items;
    };

    if (source === 'mcp-douyin-compass') {
      return {
        title: '罗盘榜单',
        mode: 'rank',
        allLabel: '全部榜单',
        items: buildFromEntries(Object.entries(RANK_LABELS)),
        emptyHint: '',
      };
    }

    if (source === 'mcp-douyin-compass:search') {
      const items = facets.map(({ code, count }) => ({
        code,
        label: code.startsWith('search_word:') ? code.slice('search_word:'.length) : rankLabel(code),
        count: Number(count) || 0,
      }));
      return {
        title: '搜索词',
        mode: 'rank',
        allLabel: '全部搜索词',
        items,
        emptyHint: items.length ? '' : '暂无已采集搜索词，可通过右上角「发起选品采集 → 搜索词分析」采集',
      };
    }

    if (source === 'url_import') {
      return {
        title: '来源平台',
        mode: 'rank',
        allLabel: '全部平台',
        items: buildFromEntries(Object.entries(PLATFORM_LABELS)),
        emptyHint: '',
      };
    }

    if (source === 'jushuitan' || source === 'mcp-jst') {
      if (facets.length > 0) {
        return {
          title: '货盘标签',
          mode: 'rank',
          allLabel: '全部货盘',
          items: facets.map(({ code, count }) => ({
            code,
            label: rankLabel(code),
            count: Number(count) || 0,
          })),
          emptyHint: '',
        };
      }
      return {
        title: '货盘筛选',
        mode: 'jushuitan-quick',
        allLabel: '全部货盘',
        items: [
          { kind: 'pending', label: '待评估', active: f.status === 'pending' && f.hasSupplier === 'all' },
          { kind: 'shortlisted', label: '已入选待找货', active: f.status === 'shortlisted' && f.hasSupplier === 'all' },
          { kind: 'sup-yes', label: '已匹配供应商', active: f.hasSupplier === 'yes' },
          { kind: 'sup-no', label: '未找货', active: f.hasSupplier === 'no' },
        ],
        isAllActive: f.status === 'all' && f.hasSupplier === 'all',
        emptyHint: '',
      };
    }

    // source === 'all' 或其他未枚举扩展来源：展示当前数据聚合出的全部榜单/渠道标签
    const allItems = facets.length
      ? facets.map(({ code, count }) => ({ code, label: rankLabel(code), count: Number(count) || 0 }))
      : buildFromEntries(Object.entries(RANK_LABELS), false);
    return {
      title: '榜单 / 渠道标签',
      mode: 'rank',
      allLabel: '全部',
      items: allItems,
      emptyHint: '',
    };
  }

  function renderSubFilterPanelHTML() {
    const f = src.filters;
    const cfg = getSubFilterConfig();

    if (cfg.mode === 'jushuitan-quick') {
      return `<section class="src-subfilter-panel" id="srcSubFilterPanel">
        <span class="src-subfilter-label">${ctx.esc(cfg.title)}</span>
        <div class="ag-filter-pills src-subfilter-pills">
          <button type="button" class="ag-pill-btn ${cfg.isAllActive ? 'active' : ''}" data-src-action="filter-jst-quick" data-kind="all">${ctx.esc(cfg.allLabel)}</button>
          ${cfg.items.map((it) => `<button type="button" class="ag-pill-btn ${it.active ? 'active' : ''}" data-src-action="filter-jst-quick" data-kind="${ctx.esc(it.kind)}">${ctx.esc(it.label)}</button>`).join('')}
        </div>
      </section>`;
    }

    const showSort = (f.source || DEFAULT_SOURCE) === 'mcp-douyin-compass';

    return `<section class="src-subfilter-panel" id="srcSubFilterPanel">
      <span class="src-subfilter-label">${ctx.esc(cfg.title)}</span>
      <div class="ag-filter-pills src-subfilter-pills">
        <button type="button" class="ag-pill-btn ${f.rank === 'all' ? 'active' : ''}" data-src-action="filter-rank" data-rank="all">${ctx.esc(cfg.allLabel)}</button>
        ${cfg.items.map((it) => `<button type="button" class="ag-pill-btn ${f.rank === it.code ? 'active' : ''}" data-src-action="filter-rank" data-rank="${ctx.esc(it.code)}">${ctx.esc(it.label)}${it.count > 0 ? `<span class="src-pill-count">${it.count}</span>` : ''}</button>`).join('')}
        ${cfg.emptyHint ? `<span class="src-subfilter-hint">${ctx.esc(cfg.emptyHint)}</span>` : ''}
      </div>
      ${showSort ? renderSortSelectHTML(f) : ''}
    </section>`;
  }

  function renderBatchBarHTML() {
    if (!src.rows.length) return '';
    const allChecked = src.rows.length > 0 && src.selectedIds.size === src.rows.length;
    const count = src.selectedIds.size;
    return `<div class="src-batch-bar">
      <label class="src-check-all">
        <input type="checkbox" id="srcCheckAll" ${allChecked ? 'checked' : ''}>
        <span>${count > 0 ? `已选 ${count} / ${src.rows.length} 条` : `共 ${src.rows.length} 条候选（勾选可批量操作）`}</span>
      </label>
      <div class="ag-inline-actions">
        <button type="button" class="btn small" data-src-action="batch-source" ${src.batchSourceBusy ? 'disabled' : ''}>${src.batchSourceBusy ? '<span class="spinner"></span>1688 寻源中…' : '批量 1688 寻源算毛利'}</button>
        <button type="button" class="btn small" data-src-action="batch-ai-review" ${src.batchReviewBusy ? 'disabled' : ''}>${src.batchReviewBusy ? '<span class="spinner"></span>AI 初审中…' : '批量 AI 初审'}</button>
        ${count > 0 ? `
          <button type="button" class="user-act-btn" data-src-action="batch-status" data-status="shortlisted">批量入选待找货</button>
          <button type="button" class="btn primary small" data-src-action="batch-workflow">${ctx.icon('workflow')}<span>批量派发 1688 找货流</span></button>
          <button type="button" class="user-act-btn danger" data-src-action="batch-status" data-status="rejected">批量淘汰</button>
          <button type="button" class="user-act-btn" data-src-action="export-csv">导出 CSV</button>
          <button type="button" class="user-act-btn" data-src-action="clear-select">清空</button>
        ` : `<button type="button" class="user-act-btn" data-src-action="export-csv">导出当前列表 CSV</button>`}
      </div>
    </div>`;
  }

  function renderBodyHTML() {
    if (src.loading && !src.loaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取选品候选池与供应商比价数据…</div>';
    }
    if (src.error && !src.rows.length) {
      return `<div class="config-card"><div class="empty-line">${ctx.esc(src.error)}</div>
        <div class="model-add"><button type="button" class="btn primary small" data-src-action="refresh">重试加载</button></div></div>`;
    }
    if (!src.rows.length) {
      return renderEmptyLaunchpadHTML();
    }

    return `${renderBatchBarHTML()}
      ${src.viewMode === 'table' ? renderTableHTML() : renderCardsGridHTML()}`;
  }

  function renderEmptyLaunchpadHTML() {
    const channels = src.providers.selectionChannels || [];
    return `<div class="src-empty-panel">
      <div class="src-empty-head">
        ${ctx.icon('packageSearch')}
        <div>
          <h2>当前筛选下暂无选品候选</h2>
          <p>你可以通过以下任意选品通道采集商品进入候选池，再做 1688 以图/关键词寻源与全网销售价分析。</p>
        </div>
      </div>
      <div class="src-launch-grid">
        ${(channels.length ? channels : [
          { code: 'douyin_compass_rank', name: '抖音罗盘 · 商品榜单', description: '按实时行业类目抓 9 榜并去重入池', status: 'ready' },
          { code: 'douyin_compass_search', name: '抖音罗盘 · 搜索词分析', description: '先看热门搜索词，再采词下商品', status: 'ready' },
          { code: 'url_import', name: '单/多 URL 批量导入', description: '粘贴各大平台商品链接即刻建档', status: 'ready' },
          { code: 'jushuitan_erp', name: '聚水潭 ERP 货盘', description: '直走工作流草稿先行配方', status: 'planned' },
        ]).map((ch) => `<button type="button" class="src-launch-card" data-src-action="open-collect" data-tab="${ctx.esc(ch.code)}">
          <div class="src-launch-top">
            <b>${ctx.esc(ch.name)}</b>
            <span class="mcp-status-pill ${ch.status === 'ready' ? 'is-ok' : (ch.status === 'offline' ? 'is-danger' : 'is-muted')}">${ch.status === 'ready' ? '可用' : (ch.status === 'offline' ? '离线' : '扩展位')}</span>
          </div>
          <p>${ctx.esc(ch.description)}</p>
        </button>`).join('')}
      </div>
      <div class="src-empty-actions">
        <button type="button" class="btn small" data-src-action="reset-filters" data-reset-source="all">清除筛选查看全部</button>
        <button type="button" class="btn primary small" data-src-action="ai-overview">${ctx.icon('sparkle')}<span>让选品专家 / 指挥官先做一轮选品</span></button>
      </div>
    </div>`;
  }

  function renderCardsGridHTML() {
    return `<div class="src-cards-grid">
      ${src.rows.map((row) => {
        const st = STATUS_META[row.status] || { label: row.status || '未知', cls: 'is-muted' };
        const checked = src.selectedIds.has(row.id);
        const ranks = Array.isArray(row.rankTypes) ? row.rankTypes : [];
        const sup = row.selectedSupplier;
        const mkt = row.marketPriceSummary || {};
        const est = row.pricingEstimate || {};
        const marginPct = est.hasSupplier && est.recommendedRetailCents > 0
          ? `${(Number(est.grossMarginRate || 0) * 100).toFixed(1)}%`
          : null;
        const mTone = marginTone(est.grossMarginRate || 0);
        const aiMeta = aiReviewMeta(row.aiReviewStatus);
        const rkMeta = row.infringeRiskLevel ? riskMeta(row.infringeRiskLevel) : null;
        const points = parseSellingPoints(row);
        const isPromoting = src.promotingId === row.id;

        return `<article class="src-card ${checked ? 'is-checked' : ''}" data-id="${row.id}">
          <div class="src-card-top">
            <label class="src-card-chk">
              <input type="checkbox" class="src-row-chk" value="${row.id}" ${checked ? 'checked' : ''}>
              <span class="src-source-tag">${ctx.esc(sourceLabel(row.sourceServer))}</span>
            </label>
            <span class="mcp-status-pill ${st.cls}">${ctx.esc(st.label)}</span>
          </div>

          <div class="src-card-main" data-src-action="open-detail" data-id="${row.id}" data-tab="suppliers">
            <div class="src-thumb-wrap">
              ${row.imageUrl
                ? `<img class="src-thumb" src="${ctx.esc(row.imageUrl)}" alt="" loading="lazy" referrerpolicy="no-referrer">`
                : `<div class="src-thumb-fallback">${ctx.icon('image')}</div>`}
              ${row.bestRank > 0 ? `<span class="src-rank-badge">#${row.bestRank}</span>` : ''}
            </div>
            <div class="src-card-info">
              <h3 class="src-card-title" title="${ctx.esc(row.title)}">${ctx.esc(row.title)}</h3>
              <div class="src-price-line">
                <strong class="src-price-main">${centsToYuan(row.priceSuggestedCents)}</strong>
                ${row.priceMinCents > 0 && row.priceMaxCents > row.priceMinCents
                  ? `<span class="src-price-band">(${centsToYuan(row.priceMinCents)}~${centsToYuan(row.priceMaxCents)})</span>`
                  : ''}
                <span class="src-hit-pill">命中 ${row.hitCount || 1} 榜</span>
              </div>
              <div class="src-rank-tags">
                ${ranks.slice(0, 3).map((r) => `<span class="ag-meta-pill">${ctx.esc(rankLabel(r))}</span>`).join('')}
                ${ranks.length > 3 ? `<span class="ag-meta-pill">+${ranks.length - 3}</span>` : ''}
              </div>
            </div>
          </div>

          <div class="src-metrics-row">
            <div><span>销售额</span><b>${centsToYuan(row.metrics?.payAmountCents)}</b></div>
            <div><span>销量</span><b>${fmtCompact(row.metrics?.orders)}</b></div>
            <div><span>点击</span><b>${fmtCompact(row.metrics?.clicks)}</b></div>
            <div><span>转化</span><b>${fmtPercent(row.metrics?.payRate)}</b></div>
          </div>

          <div class="src-sourcing-box">
            <div class="src-sourcing-line">
              <span class="src-box-k">货源</span>
              ${sup
                ? `<span class="src-box-v is-ok">${purchaseBreakdownHTML(sup)} · ${ctx.esc(sup.supplierName)} <small>(MOQ ${sup.moq})</small></span>`
                : `<span class="src-box-v is-muted">未匹配供应商（共 ${row.supplierCount || 0} 家对比）</span>`}
            </div>
            <div class="src-sourcing-line">
              <span class="src-box-k">全网价</span>
              <span class="src-box-v">
                ${mkt.sampleCount > 0
                  ? `<b>${centsToYuan(mkt.minCents)}~${centsToYuan(mkt.maxCents)}</b> <small>(${mkt.sampleCount}平台样本 · 建议${centsToYuan(est.recommendedRetailCents)})</small>`
                  : `建议卖 ${centsToYuan(est.recommendedRetailCents)} · <small>35%毛利采购上限 ${centsToYuan(est.maxAcceptablePurchaseCents)}</small>`}
              </span>
              ${marginPct ? `<span class="mcp-status-pill ${mTone}">毛利 ${marginPct}</span>` : ''}
            </div>
            <div class="src-sourcing-line src-ai-review-line">
              <span class="src-box-k">AI初审</span>
              <span class="mcp-status-pill ${aiMeta.cls}">${ctx.esc(aiMeta.label)}</span>
              ${rkMeta ? `<span class="mcp-status-pill ${rkMeta.cls}">${ctx.esc(rkMeta.label)}</span>` : ''}
              ${row.aiSummary ? `<span class="src-box-v src-ai-summary-inline" title="${ctx.esc(row.aiSummary)}">${ctx.esc(row.aiSummary)}</span>` : ''}
            </div>
            ${points.length ? `<div class="src-rank-tags">${points.slice(0, 3).map((pt) => `<span class="ag-meta-pill">${ctx.esc(pt)}</span>`).join('')}</div>` : ''}
          </div>

          <div class="src-card-foot">
            <button type="button" class="btn primary small" data-src-action="open-detail" data-id="${row.id}" data-tab="suppliers">${ctx.icon('search')}<span>1688 找货</span></button>
            <button type="button" class="btn small" data-src-action="promote-to-studio" data-id="${row.id}" ${isPromoting ? 'disabled' : ''}>${isPromoting ? '立项中…' : '立项进工坊'}</button>
            <button type="button" class="user-act-btn" data-src-action="open-detail" data-id="${row.id}" data-tab="pricing">定价分析</button>
            <button type="button" class="user-act-btn" data-src-action="ai-single" data-id="${row.id}">${ctx.icon('sparkle')}<span>AI</span></button>
            <button type="button" class="user-act-btn" data-src-action="workflow-single" data-id="${row.id}" title="派发工作流任务">${ctx.icon('workflow')}</button>
            ${row.status === 'rejected'
              ? `<button type="button" class="user-act-btn" data-src-action="set-status" data-id="${row.id}" data-status="pending">恢复</button>`
              : (row.status === 'shortlisted'
                ? `<button type="button" class="user-act-btn danger" data-src-action="set-status" data-id="${row.id}" data-status="rejected">淘汰</button>`
                : `<button type="button" class="user-act-btn" data-src-action="set-status" data-id="${row.id}" data-status="shortlisted">入选</button>`)}
          </div>
        </article>`;
      }).join('')}
    </div>`;
  }

  function renderTableHTML() {
    return `<div class="users-table-wrap src-table-wrap">
      <table class="users-table">
        <thead>
          <tr>
            <th style="width:32px">选</th>
            <th>商品标题 / 来源</th>
            <th>罗盘价</th>
            <th>核心指标（销额/销量/转化）</th>
            <th>主选供应商（1688/工厂）</th>
            <th>全网价带 &amp; 采购上限</th>
            <th>预估毛利</th>
            <th>AI 初审 / 风险</th>
            <th>状态</th>
            <th style="width:240px">操作</th>
          </tr>
        </thead>
        <tbody>
          ${src.rows.map((row) => {
            const st = STATUS_META[row.status] || { label: row.status, cls: 'is-muted' };
            const sup = row.selectedSupplier;
            const mkt = row.marketPriceSummary || {};
            const est = row.pricingEstimate || {};
            const checked = src.selectedIds.has(row.id);
            const aiMeta = aiReviewMeta(row.aiReviewStatus);
            const rkMeta = row.infringeRiskLevel ? riskMeta(row.infringeRiskLevel) : null;
            return `<tr>
              <td><input type="checkbox" class="src-row-chk" value="${row.id}" ${checked ? 'checked' : ''}></td>
              <td>
                <div class="src-tbl-prod">
                  ${row.imageUrl ? `<img class="src-tbl-img" src="${ctx.esc(row.imageUrl)}" alt="" referrerpolicy="no-referrer">` : ''}
                  <div>
                    <div class="src-tbl-title" data-src-action="open-detail" data-id="${row.id}" data-tab="suppliers">${ctx.esc(row.title)}</div>
                    <div class="src-tbl-sub">${ctx.esc(sourceLabel(row.sourceServer))} · ${row.bestRank > 0 ? `#${row.bestRank} · ` : ''}命中${row.hitCount || 1}榜</div>
                  </div>
                </div>
              </td>
              <td><b>${centsToYuan(row.priceSuggestedCents)}</b></td>
              <td>
                <div>${centsToYuan(row.metrics?.payAmountCents)} / ${fmtCompact(row.metrics?.orders)}单</div>
                <div class="src-tbl-sub">点击 ${fmtCompact(row.metrics?.clicks)} · 转化 ${fmtPercent(row.metrics?.payRate)}</div>
              </td>
              <td>
                ${sup
                  ? `<div>${purchaseBreakdownHTML(sup)}</div>
                     <div class="src-tbl-sub">${ctx.esc(sup.supplierName)} · MOQ ${sup.moq}</div>`
                  : `<span class="src-tbl-sub">待匹配 (${row.supplierCount || 0})</span>`}
              </td>
              <td>
                <div>${mkt.sampleCount > 0 ? `${centsToYuan(mkt.minCents)}~${centsToYuan(mkt.maxCents)}` : `参考 ${centsToYuan(est.recommendedRetailCents)}`}</div>
                <div class="src-tbl-sub">采购上限 ${centsToYuan(est.maxAcceptablePurchaseCents)}</div>
              </td>
              <td>
                ${est.hasSupplier && est.recommendedRetailCents > 0
                  ? `<span class="mcp-status-pill ${marginTone(est.grossMarginRate)}">${(Number(est.grossMarginRate || 0) * 100).toFixed(1)}%</span>`
                  : '—'}
              </td>
              <td>
                <span class="mcp-status-pill ${aiMeta.cls}">${ctx.esc(aiMeta.label)}</span>
                ${rkMeta ? `<div class="src-tbl-sub"><span class="mcp-status-pill ${rkMeta.cls}">${ctx.esc(rkMeta.label)}</span></div>` : ''}
              </td>
              <td><span class="mcp-status-pill ${st.cls}">${ctx.esc(st.label)}</span></td>
              <td>
                <div class="ag-inline-actions">
                  <button type="button" class="user-act-btn" data-src-action="open-detail" data-id="${row.id}" data-tab="suppliers">找货</button>
                  <button type="button" class="user-act-btn" data-src-action="promote-to-studio" data-id="${row.id}">立项进工坊</button>
                  <button type="button" class="user-act-btn" data-src-action="open-detail" data-id="${row.id}" data-tab="pricing">比价</button>
                  <button type="button" class="user-act-btn" data-src-action="ai-single" data-id="${row.id}">AI</button>
                </div>
              </td>
            </tr>`;
          }).join('')}
        </tbody>
      </table>
    </div>`;
  }

  /* ---------------- Modals: 1) Collect Modal ---------------- */
  function flattenNodes(roots, out = []) {
    for (const n of roots || []) {
      out.push(n);
      if (Array.isArray(n.children) && n.children.length) flattenNodes(n.children, out);
    }
    return out;
  }

  function findNodeTrail(roots, targetId, trail = []) {
    for (const n of roots || []) {
      const next = [...trail, n];
      if (String(n.id) === String(targetId)) return next;
      const hit = findNodeTrail(n.children, targetId, next);
      if (hit) return hit;
    }
    return null;
  }

  function renderCollectCascaderHTML() {
    const c = src.collect;
    const roots = src.compassTree || [];
    const hasTree = roots.length > 0;
    const label = c.selectedCategoryPath
      ? `${c.selectedCategoryPath}${c.selectedCategoryIsLeaf === false ? '（含下级）' : ''}`
      : '';
    const filterVal = String(c.catFilter || '').trim().toLowerCase();

    let panelHTML = '';
    if (c.catOpen) {
      if (!hasTree) {
        panelHTML = '<div class="cmd-cascader-panel"><div class="ag-card-note">尚未加载实时类目树，请点击右侧「同步类目」从罗盘探针拉取。</div></div>';
      } else if (filterVal) {
        const hits = flattenNodes(roots)
          .filter((n) => String(n.path || n.name || '').toLowerCase().includes(filterVal) || String(n.id || '').includes(filterVal))
          .slice(0, 30);
        panelHTML = `<div class="cmd-cascader-panel">
          <input id="srcCatFilter" class="text-input" value="${ctx.esc(c.catFilter)}" placeholder="输入类目关键词过滤（如 宠物服装、外套）…" autocomplete="off">
          <div class="cmd-cascader-hits">
            ${hits.map((h) => `<button type="button" class="cmd-cascader-hit" data-src-action="cat-pick" data-id="${ctx.esc(h.id)}">
              <span>${ctx.esc(h.path || h.name)}</span>
              <span class="ag-meta-pill">${h.isLeaf ? '叶子' : '父级'}</span>
            </button>`).join('') || '<div class="ag-card-note">未匹配到类目。</div>'}
          </div>
        </div>`;
      } else {
        const columns = [{ parentNode: null, nodes: roots }];
        let curList = roots;
        for (const nid of c.catPath || []) {
          const hit = curList.find((n) => String(n.id) === String(nid));
          if (!hit || !Array.isArray(hit.children) || !hit.children.length) break;
          columns.push({ parentNode: hit, nodes: hit.children });
          curList = hit.children;
        }
        panelHTML = `<div class="cmd-cascader-panel">
          <input id="srcCatFilter" class="text-input" value="${ctx.esc(c.catFilter)}" placeholder="输入类目关键词快速定位…" autocomplete="off">
          <div class="cmd-cascader-cols">
            ${columns.map((col, colIdx) => `<div class="cmd-cascader-col">
              ${col.parentNode ? `<button type="button" class="cmd-cascader-item cmd-cascader-all ${String(c.selectedCategoryId) === String(col.parentNode.id) ? 'is-selected' : ''}" data-src-action="cat-pick" data-id="${ctx.esc(col.parentNode.id)}">
                <span>全部（${ctx.esc(col.parentNode.name)}）</span>
              </button>` : ''}
              ${col.nodes.map((n) => {
                const isLeaf = !Array.isArray(n.children) || !n.children.length;
                const onPath = String((c.catPath || [])[colIdx] || '') === String(n.id);
                const selected = String(c.selectedCategoryId) === String(n.id);
                return `<button type="button" class="cmd-cascader-item ${onPath ? 'is-active' : ''} ${selected ? 'is-selected' : ''}" data-src-action="cat-node" data-id="${ctx.esc(n.id)}" data-col="${colIdx}">
                  <span>${ctx.esc(n.name)}</span>
                  ${isLeaf ? '' : '<span>›</span>'}
                </button>`;
              }).join('')}
            </div>`).join('')}
          </div>
        </div>`;
      }
    }

    return `<div class="field">
      <label>抖店罗盘实时类目（不长存本地，实时从当前店铺罗盘拉取）</label>
      <div class="cmd-cat-row">
        <div class="cmd-cascader">
          <button type="button" class="cmd-cascader-trigger" data-src-action="cat-toggle">
            <span class="${label ? 'cmd-cascader-val' : 'cmd-cascader-placeholder'}">
              ${label ? ctx.esc(label) : (hasTree ? '点击选择类目（支持父级与叶子）' : '请先点击右侧「同步类目」')}
            </span>
            <span class="cmd-cascader-tools">
              ${c.selectedCategoryId ? '<span class="cmd-cascader-clear" data-src-action="cat-clear" title="清除">×</span>' : ''}
              <span>▾</span>
            </span>
          </button>
          ${panelHTML}
        </div>
        <button type="button" class="btn small" data-src-action="sync-compass-cats" ${src.compassSyncing ? 'disabled' : ''}>
          ${ctx.icon('refresh')}<span>${src.compassSyncing ? '同步中…' : '同步类目'}</span>
        </button>
      </div>
      ${src.compassError ? `<div class="field-hint" style="color:#fb7185">${ctx.esc(src.compassError)}</div>` : ''}
      ${c.selectedCategoryId ? `<div class="field-hint">已选类目 ID：<code>${ctx.esc(c.selectedCategoryId)}</code></div>` : ''}
    </div>`;
  }

  function renderCollectModalHTML() {
    const c = src.collect;
    const tabs = [
      ['douyin_compass_rank', '抖音罗盘 · 商品榜单'],
      ['douyin_compass_search', '抖音罗盘 · 搜索词分析'],
      ['url_import', '单/多 URL 导入'],
      ['jushuitan_erp', '聚水潭 / 扩展通道'],
    ];

    let bodyHTML = '';
    if (c.tab === 'douyin_compass_rank') {
      bodyHTML = `<div class="src-modal-pane">
        <div class="src-info-banner">探针会自动通过 URL 定位到 <code>/shop/chance/merchandise-product-rank</code> 再切榜抓数，并自动按 productId + 标题双表查重入候选池。</div>
        ${renderCollectCascaderHTML()}
        <div class="ag-grid3">
          <div class="field">
            <label for="srcCollectDateRange">时间窗</label>
            <select id="srcCollectDateRange" class="text-input">
              <option value="7"${c.dateRange === '7' ? ' selected' : ''}>近 7 天</option>
              <option value="30"${c.dateRange === '30' ? ' selected' : ''}>近 30 天</option>
              <option value="1"${c.dateRange === '1' ? ' selected' : ''}>近 1 天</option>
            </select>
          </div>
          <div class="field">
            <label for="srcCollectPages">每榜抓取页数（1-20，可达 Top 200）</label>
            <input id="srcCollectPages" type="number" min="1" max="20" class="text-input" value="${c.pages}">
          </div>
          <div class="field">
            <label for="srcCollectTaskId">归属任务编号（留空自动创建）</label>
            <input id="srcCollectTaskId" class="text-input mono" value="${ctx.esc(c.taskId)}" placeholder="自动生成 T-yyyyMMdd-NN">
          </div>
        </div>
        ${c.lastResult ? `<div class="src-result-box">
          <b>上次采集结果</b>：成功 ${c.lastResult.succeededRanks ?? 0}/${c.lastResult.requestedRanks ?? 9} 榜 · 原始 ${c.lastResult.rawRows ?? 0} 条 · 去重后新增入库 <b>${c.lastResult.ingested ?? 0}</b> 条（任务 <code>${ctx.esc(c.lastResult.taskId || '')}</code>）
        </div>` : ''}
        <div class="src-pane-actions">
          <button type="button" class="btn small" data-src-action="collect-to-workflow">${ctx.icon('workflow')}<span>转为工作流队列任务</span></button>
          <button type="button" class="btn small" data-src-action="collect-ai-scout">${ctx.icon('sparkle')}<span>交给选品专家 AI 执行</span></button>
          <button type="button" class="btn primary small" data-src-action="run-nine-rank" ${c.busy ? 'disabled' : ''}>${c.busy ? '<span class="spinner"></span>抓取九榜中…' : '立即抓取九榜并入池'}</button>
        </div>
      </div>`;
    } else if (c.tab === 'douyin_compass_search') {
      bodyHTML = `<div class="src-modal-pane">
        <div class="src-info-banner">先通过 URL 定位到搜索词分析页拉取热门搜词，挑选高潜搜词后进一步抓取词下商品入候选池。</div>
        <div class="ag-grid3">
          <div class="field">
            <label for="srcWordCatId">类目 ID（可选）</label>
            <input id="srcWordCatId" class="text-input mono" value="${ctx.esc(c.wordCategoryId || c.selectedCategoryId)}" placeholder="可留空或填叶子类目 ID">
          </div>
          <div class="field">
            <label for="srcWordsDateRange">日期窗口</label>
            <select id="srcWordsDateRange" class="text-input">
              <option value="7"${c.wordsDateRange === '7' ? ' selected' : ''}>近 7 天</option>
              <option value="30"${c.wordsDateRange === '30' ? ' selected' : ''}>近 30 天</option>
            </select>
          </div>
          <div class="field" style="align-self:end">
            <button type="button" class="btn primary small" data-src-action="fetch-search-words" ${c.wordsLoading ? 'disabled' : ''}>${c.wordsLoading ? '<span class="spinner"></span>拉取中…' : '1. 拉取热门搜索词'}</button>
          </div>
        </div>
        ${c.wordsList.length ? `<div class="src-words-list">
          ${c.wordsList.map((w, idx) => {
            const text = w.word || w.query || '';
            const checked = c.selectedWords.has(text);
            return `<label class="cmd-stage-chip">
              <input type="checkbox" class="src-word-chk" value="${ctx.esc(text)}" ${checked ? 'checked' : ''}>
              <span>${idx + 1}. ${ctx.esc(text)}</span>
              ${w.searchIndex || w.searchCnt ? `<em>热度 ${fmtCompact(w.searchIndex || w.searchCnt)}</em>` : ''}
            </label>`;
          }).join('')}
        </div>` : '<div class="ag-card-note">点击「拉取热门搜索词」，或在下方直接输入要挖掘的搜索词。</div>'}
        <div class="field">
          <label for="srcManualWords">附加/指定搜索词（逗号或换行分隔，可不依赖上面拉词直接使用）</label>
          <input id="srcManualWords" class="text-input" value="${ctx.esc(c.manualWords)}" placeholder="例如：宠物防水雨衣, 狗狗秋冬加绒卫衣">
        </div>
        <div class="src-pane-actions">
          <button type="button" class="btn primary small" data-src-action="fetch-word-products" ${c.wordProductsBusy ? 'disabled' : ''}>${c.wordProductsBusy ? '<span class="spinner"></span>抓取词下商品…' : '2. 抓取词下商品并入候选池'}</button>
        </div>
      </div>`;
    } else if (c.tab === 'url_import') {
      bodyHTML = `<div class="src-modal-pane">
        <div class="src-info-banner">支持粘贴单个或多个抖音/淘宝/天猫/拼多多/京东/1688/小红书商品地址（每行一条）。可选格式：<code>https://... | 商品标题 | 售价(元)</code>。</div>
        <div class="field">
          <label for="srcUrlLines">商品 URL 列表（最多 50 条）</label>
          <textarea id="srcUrlLines" class="text-input ag-textarea" rows="5" placeholder="https://haohuo.jinritemai.com/views/product/item2?id=37123456 | 宠物防水雨衣 | 39.9&#10;https://detail.1688.com/offer/674199987929.html">${ctx.esc(c.rawUrls)}</textarea>
        </div>
        <div class="mcp-grid2">
          <div class="field">
            <label for="srcUrlTaskId">任务批次号（可选）</label>
            <input id="srcUrlTaskId" class="text-input mono" value="${ctx.esc(c.urlTaskId)}" placeholder="留空自动生成 URL-yyyyMMdd-HHmmss">
          </div>
          <div class="field">
            <label for="srcUrlNote">采集备注（可选）</label>
            <input id="srcUrlNote" class="text-input" value="${ctx.esc(c.urlNote)}" placeholder="如：竞品店爆款追踪">
          </div>
        </div>
        <label class="modal-check">
          <input type="checkbox" id="srcUrlShortlist" ${c.urlShortlist ? 'checked' : ''}>
          <span>导入后直接标记为「已入选 · 待找货」</span>
        </label>
        <div class="src-pane-actions">
          <button type="button" class="btn primary small" data-src-action="submit-url-import" ${c.urlBusy ? 'disabled' : ''}>${c.urlBusy ? '<span class="spinner"></span>解析入库…' : '批量解析并写入候选池'}</button>
        </div>
      </div>`;
    } else {
      const jst = src.providers.selectionChannels.find((x) => x.code === 'jushuitan_erp');
      bodyHTML = `<div class="src-modal-pane">
        <div class="src-ext-card">
          <h3>聚水潭 ERP 货盘 &amp; 新选品来源接入位</h3>
          <p>当前状态：<b>${ctx.esc(jst?.statusText || '工作流就绪')}</b>。系统已按插槽模式将选品来源解耦：任何新增选品通道（聚水潭 ERP / 快手电商 / 小红书 / 独立站）均可通过新增 MCP 服务并在 <code>pipelines/*.yaml</code> 声明 <code>trigger_source</code> 无缝接入此工作台。</p>
          <div class="src-pane-actions">
            <button type="button" class="btn primary small" data-src-action="launch-jst-workflow">${ctx.icon('workflow')}<span>立即创建「聚水潭货盘草稿流」任务</span></button>
          </div>
        </div>
      </div>`;
    }

    return `<div class="modal-backdrop" data-action="backdrop-close">
      <div class="modal cmd-modal-xl" data-stop role="dialog" aria-modal="true" aria-labelledby="srcCollectTitle">
        <header class="modal-head src-modal-head">
          <div>
            <div class="eyebrow">可扩展多来源选品采集</div>
            <h2 id="srcCollectTitle">发起选品采集</h2>
          </div>
          <button type="button" class="icon-btn" data-action="close-modal" aria-label="关闭">${ctx.icon('x')}</button>
        </header>
        <div class="modal-body ag-modal-scroll">
          <div class="settings-tabs src-subtabs">
            ${tabs.map(([k, label]) => `<button type="button" class="settings-tab ${c.tab === k ? 'active' : ''}" data-src-action="collect-tab" data-tab="${k}">${label}</button>`).join('')}
          </div>
          ${bodyHTML}
        </div>
      </div>
    </div>`;
  }

  /* ---------------- Modals: 2) Detail + 1688 Sourcing + Pricing Analysis ---------------- */
  async function openDetailModal(id, defaultTab = 'suppliers') {
    src.detail.id = id;
    src.detail.tab = defaultTab;
    src.detail.loading = true;
    src.detail.error = '';
    src.detail.searchOffers = [];
    src.detail.searchError = '';
    src.detail.manualOpen = false;
    ctx.state.modal = { type: 'src-detail', id };
    ctx.renderModal();

    const res = await ctx.apiRequest('GET', `/api/business/selection-candidates/${id}/detail`);
    src.detail.loading = false;
    if (!res.ok) {
      src.detail.error = res.error || '加载商品详情失败';
    } else {
      src.detail.data = res.data;
      const cand = res.data?.candidate || {};
      src.detail.searchQuery = cand.title || '';
      src.detail.searchImageUrl = cand.imageUrl || '';
      const recCents = res.data?.pricingAnalysis?.recommendedRetailCents || cand.priceSuggestedCents || 0;
      src.detail.pricing.retailYuan = recCents > 0 ? (recCents / 100).toFixed(2).replace(/\.00$/, '') : '';
    }
    if (ctx.state.modal?.type === 'src-detail' && ctx.state.modal.id === id) {
      ctx.renderModal();
    }
  }

  function renderDetailModalHTML() {
    const d = src.detail;
    const data = d.data;
    const cand = data?.candidate;
    const suppliers = data?.suppliers || [];
    const marketPrices = data?.marketPrices || [];
    const selectedSupplier = suppliers.find((s) => s.isSelected) || suppliers[0] || null;
    const pricing = cand ? computePricingModel(cand, selectedSupplier, marketPrices, d.pricing) : null;

    return `<div class="modal-backdrop" data-action="backdrop-close">
      <div class="modal src-modal-xxl" data-stop role="dialog" aria-modal="true" aria-labelledby="srcDetailTitle">
        <header class="modal-head src-modal-head">
          <div class="src-detail-title-wrap">
            ${cand?.imageUrl ? `<img class="src-detail-thumb" src="${ctx.esc(cand.imageUrl)}" alt="" referrerpolicy="no-referrer">` : ''}
            <div>
              <div class="eyebrow">${cand ? `${ctx.esc(sourceLabel(cand.sourceServer))} · 任务 ${ctx.esc(cand.taskId)} · 商品ID ${ctx.esc(cand.productId)}` : '候选详情'}</div>
              <h2 id="srcDetailTitle">${cand ? ctx.esc(cand.title) : '加载候选详情…'}</h2>
            </div>
          </div>
          <div class="ag-inline-actions">
            ${cand ? `
              <button type="button" class="btn small" data-src-action="promote-to-studio" data-id="${cand.id}">${ctx.icon('clapperboard')}<span>立项进工坊</span></button>
              <button type="button" class="btn small" data-src-action="detail-workflow">${ctx.icon('workflow')}<span>派发工作流</span></button>
              <button type="button" class="btn primary small" data-src-action="detail-ai-hand">${ctx.icon('sparkle')}<span>AI 协同处理</span></button>
            ` : ''}
            <button type="button" class="icon-btn" data-action="close-modal" aria-label="关闭">${ctx.icon('x')}</button>
          </div>
        </header>

        <div class="modal-body ag-modal-scroll">
          ${d.loading && !cand ? '<div class="empty-line"><span class="spinner"></span>正在加载商品、供应商报价与全网价格样本…</div>' : ''}
          ${d.error && !cand ? `<div class="empty-line">${ctx.esc(d.error)}</div>` : ''}
          ${cand ? `
            <div class="src-detail-bar">
              <div class="settings-tabs src-subtabs" style="margin-bottom:0">
                <button type="button" class="settings-tab ${d.tab === 'suppliers' ? 'active' : ''}" data-src-action="detail-tab" data-tab="suppliers">1688 &amp; 供应商找货 (${suppliers.length})</button>
                <button type="button" class="settings-tab ${d.tab === 'pricing' ? 'active' : ''}" data-src-action="detail-tab" data-tab="pricing">全网销售价分析 &amp; 定价 (${marketPrices.length})</button>
                <button type="button" class="settings-tab ${d.tab === 'overview' ? 'active' : ''}" data-src-action="detail-tab" data-tab="overview">选品数据 &amp; 工作流切片</button>
              </div>
              <div class="ag-inline-actions">
                <span class="src-box-k">状态</span>
                ${[
                  ['pending', '待评估'],
                  ['shortlisted', '已入选'],
                  ['promoted', '已立项'],
                  ['rejected', '已淘汰'],
                ].map(([st, lbl]) => `<button type="button" class="ag-pill-btn ${cand.status === st ? 'active' : ''}" data-src-action="detail-status" data-status="${st}">${lbl}</button>`).join('')}
              </div>
            </div>

            ${d.tab === 'suppliers' ? renderDetailSuppliersTabHTML(cand, suppliers, pricing) : ''}
            ${d.tab === 'pricing' ? renderDetailPricingTabHTML(cand, selectedSupplier, marketPrices, pricing) : ''}
            ${d.tab === 'overview' ? renderDetailOverviewTabHTML(cand, pricing) : ''}
          ` : ''}
        </div>
      </div>
    </div>`;
  }

  function renderDetailSuppliersTabHTML(cand, suppliers, pricing) {
    const d = src.detail;
    const provs = src.providers.supplierProviders.length
      ? src.providers.supplierProviders
      : [
          { code: '1688', name: '1688 批发寻源', status: 'ready', statusText: '支持以图/关键词搜同款' },
          { code: 'manual_factory', name: '自有 / 线下工厂录入', status: 'ready', statusText: '手工录入工厂报价' },
          { code: 'pinduoduo_wholesale', name: '拼多多批发 (扩展位)', status: 'planned', statusText: '预留扩展通道' },
          { code: 'jushuitan_erp', name: '聚水潭 ERP 供应商 (扩展位)', status: 'planned', statusText: '预留扩展通道' },
        ];
    const activeProv = provs.find((p) => p.code === d.supplierProvider) || provs[0];
    const ceiling = pricing?.maxAcceptablePurchaseCents || 0;

    return `<div class="ag-stack" style="margin-top:14px">
      <div class="src-provider-strip">
        ${provs.map((p) => `<button type="button" class="src-prov-chip ${d.supplierProvider === p.code ? 'active' : ''}" data-src-action="supplier-provider" data-code="${ctx.esc(p.code)}">
          <b>${ctx.esc(p.name)}</b>
          <span class="mcp-status-pill ${p.status === 'ready' ? 'is-ok' : (p.status === 'offline' ? 'is-danger' : 'is-muted')}">${p.status === 'ready' ? '在线' : (p.status === 'offline' ? '离线' : '扩展位')}</span>
        </button>`).join('')}
      </div>

      ${ceiling > 0 ? `<div class="src-info-banner">
        定价目标倒推：按当前目标售价 <b>${centsToYuan(pricing.appliedRetailCents)}</b>（目标毛利率 <b>${(pricing.targetMarginRate * 100).toFixed(0)}%</b>）测算，你的裸采购成本上限建议控制在 <b>${centsToYuan(ceiling)}</b> 以内。
      </div>` : ''}

      ${d.supplierProvider === '1688' ? `<section class="config-card src-subcard">
        <div class="src-search-head">
          <div class="ag-inline-actions">
            <button type="button" class="ag-pill-btn ${d.searchMode === 'keyword' ? 'active' : ''}" data-src-action="search-mode" data-mode="keyword">关键词搜同款</button>
            <button type="button" class="ag-pill-btn ${d.searchMode === 'image' ? 'active' : ''}" data-src-action="search-mode" data-mode="image">以图搜同款</button>
          </div>
          <div class="ag-inline-actions">
            <button type="button" class="user-act-btn" data-src-action="toggle-manual-quote">${d.manualOpen ? '收起手工录入' : '+ 手工录入报价'}</button>
            <button type="button" class="user-act-btn" data-src-action="ai-sourcing-1688">${ctx.icon('sparkle')}<span>让供应链专家 AI 找货</span></button>
          </div>
        </div>

        ${d.searchMode === 'keyword' ? `<div class="src-1688-bar">
          <input id="src1688Query" class="text-input" value="${ctx.esc(d.searchQuery)}" placeholder="输入 1688 搜索关键词…">
          <select id="src1688Sort" class="mini-select">
            <option value="relevance"${d.searchSort === 'relevance' ? ' selected' : ''}>综合排序</option>
            <option value="best-selling"${d.searchSort === 'best-selling' ? ' selected' : ''}>30天销量 ↓</option>
            <option value="price-asc"${d.searchSort === 'price-asc' ? ' selected' : ''}>价格从低到高</option>
            <option value="price-desc"${d.searchSort === 'price-desc' ? ' selected' : ''}>价格从高到低</option>
          </select>
          <button type="button" class="btn primary small" data-src-action="run-1688-search" ${d.searching ? 'disabled' : ''}>${d.searching ? '<span class="spinner"></span>搜索 1688…' : '搜索 1688 同款'}</button>
        </div>` : `<div class="src-1688-bar">
          <input id="src1688ImageUrl" class="text-input" value="${ctx.esc(d.searchImageUrl)}" placeholder="粘贴或使用商品主图 URL（http/https）…">
          <button type="button" class="btn primary small" data-src-action="run-1688-search" ${d.searching ? 'disabled' : ''}>${d.searching ? '<span class="spinner"></span>以图搜款中…' : '1688 以图搜同款'}</button>
        </div>`}

        ${d.searchError ? `<div class="mcp-alert" style="margin-top:10px">${ctx.esc(d.searchError)}</div>` : ''}

        ${d.searchOffers.length ? `<div class="src-offer-grid">
          ${d.searchOffers.map((o, idx) => {
            const underCeiling = ceiling > 0 && o.unitPriceCents > 0 && o.unitPriceCents <= ceiling;
            return `<div class="src-offer-card">
              <div class="src-offer-top">
                ${o.imageUrl ? `<img class="src-offer-img" src="${ctx.esc(o.imageUrl)}" alt="" referrerpolicy="no-referrer">` : ''}
                <div class="src-offer-info">
                  <div class="src-offer-title" title="${ctx.esc(o.title)}">${ctx.esc(o.title)}</div>
                  <div class="src-offer-price">
                    <b>${ctx.esc(o.priceText || centsToYuan(o.unitPriceCents))}</b>
                    <span>MOQ ${ctx.esc(o.moq || 1)}</span>
                    ${underCeiling ? '<span class="mcp-status-pill is-ok">符合采购上限</span>' : ''}
                  </div>
                  <div class="src-tbl-sub">${ctx.esc(o.supplierName)} ${o.dispatchAddress ? `· ${ctx.esc(o.dispatchAddress)}` : ''} ${o.factoryScore ? `· 评分 ${ctx.esc(o.factoryScore)}` : ''}</div>
                  ${(o.demandText || o.repurchaseText) ? `<div class="src-tbl-sub">${ctx.esc(o.demandText || '')} ${ctx.esc(o.repurchaseText || '')}</div>` : ''}
                </div>
              </div>
              <div class="src-offer-actions">
                <button type="button" class="btn primary small" data-src-action="save-offer-quote" data-idx="${idx}" data-match="exact">收藏为同款</button>
                <button type="button" class="user-act-btn" data-src-action="save-offer-quote" data-idx="${idx}" data-match="similar">收藏相似款</button>
                ${(() => { const u = safeHref(o.offerUrl); return u ? `<a class="user-act-btn" href="${ctx.esc(u)}" target="_blank" rel="noreferrer">打开 1688</a>` : ''; })()}
              </div>
            </div>`;
          }).join('')}
        </div>` : ''}
      </section>` : `<div class="src-info-banner">${ctx.esc(activeProv.name)}：${ctx.esc(activeProv.statusText)}。你可以直接下方录入该通道找到的工厂/货盘报价参与横向对比。</div>`}

      ${(d.supplierProvider !== '1688' || d.manualOpen) ? `<form id="srcManualQuoteForm" class="config-card src-subcard">
        <header class="card-head"><h3>录入供应商报价（渠道：${ctx.esc(activeProv.name)}）</h3></header>
        <div class="src-form-grid">
          <div class="field"><label>供应商 / 工厂名称 *</label><input id="srcQName" class="text-input" placeholder="如：义乌市某某宠物用品厂" required></div>
          <div class="field"><label>采购单价(元) *</label><input id="srcQPrice" type="number" step="0.01" class="text-input" placeholder="如：12.5" required></div>
          <div class="field"><label>首件运费(元)</label><input id="srcQShip" type="number" step="0.01" class="text-input" value="0"></div>
          <div class="field"><label>起订量 MOQ</label><input id="srcQMoq" type="number" min="1" class="text-input" value="1"></div>
          <div class="field"><label>匹配口径</label>
            <select id="srcQMatch" class="text-input"><option value="exact">同款</option><option value="similar">相似款</option></select>
          </div>
          <div class="field"><label>发货地</label><input id="srcQAddr" class="text-input" placeholder="如：浙江 义乌"></div>
          <div class="field"><label>工厂评分</label><input id="srcQScore" type="number" step="0.1" max="5" class="text-input" placeholder="如：4.8"></div>
          <div class="field"><label>商品直达链接</label><input id="srcQUrl" class="text-input" placeholder="https://detail.1688.com/..."></div>
        </div>
        <div class="src-pane-actions" style="margin-top:10px">
          <button type="submit" class="btn primary small">保存到供应商对比表</button>
        </div>
      </form>` : ''}

      <section class="config-card src-subcard">
        <header class="card-head"><h3>已保存供应商横向对比（${suppliers.length} 家）</h3></header>
        ${suppliers.length ? `<div class="users-table-wrap">
          <table class="users-table">
            <thead>
              <tr>
                <th>渠道</th><th>供应商</th><th>采购价（含运费）</th><th>起订量</th><th>评分 / 发货地</th><th>口径</th><th>当前定价毛利</th><th>操作</th>
              </tr>
            </thead>
            <tbody>
              ${suppliers.map((q) => {
                const sim = computePricingModel(cand, q, [], d.pricing);
                const simPct = pricing && pricing.appliedRetailCents > 0
                  ? ((pricing.appliedRetailCents - (q.unitPriceCents + q.shippingFeeCents + pricing.fulfillmentShippingCents + pricing.platformFeeCents + pricing.returnLossCents + pricing.adCostCents)) / pricing.appliedRetailCents)
                  : sim.grossMarginRate;
                return `<tr class="${q.isSelected ? 'is-selected-row' : ''}">
                  <td><span class="ag-meta-pill">${ctx.esc(q.providerCode)}</span></td>
                  <td>
                    <div><b>${ctx.esc(q.supplierName)}</b> ${q.isSelected ? '<span class="mcp-status-pill is-ok">主选</span>' : ''}</div>
                    ${q.title ? `<div class="src-tbl-sub">${ctx.esc(q.title)}</div>` : ''}
                  </td>
                  <td>${purchaseBreakdownHTML(q)}</td>
                  <td>${ctx.esc(q.moq)}</td>
                  <td>${ctx.esc(q.factoryScore || '—')} · ${ctx.esc(q.dispatchAddress || '—')}</td>
                  <td><span class="ag-meta-pill">${q.matchType === 'similar' ? '相似款' : '同款'}</span></td>
                  <td><span class="mcp-status-pill ${marginTone(simPct)}">${(simPct * 100).toFixed(1)}%</span></td>
                  <td>
                    <div class="ag-inline-actions">
                      ${!q.isSelected ? `<button type="button" class="user-act-btn" data-src-action="select-quote" data-qid="${q.id}">设为主选</button>` : ''}
                      ${q.providerCode === '1688' && q.offerId ? `<button type="button" class="user-act-btn" data-src-action="refresh-quote-price" data-qid="${q.id}" title="打开 1688 详情页核实代发单价+运费" ${d.refreshingQuoteId === q.id ? 'disabled' : ''}>${d.refreshingQuoteId === q.id ? '核价中…' : '核实代发价'}</button>` : ''}
                      ${(() => { const u = safeHref(q.offerUrl); return u ? `<a class="user-act-btn" href="${ctx.esc(u)}" target="_blank" rel="noreferrer">链接</a>` : ''; })()}
                      <button type="button" class="user-act-btn danger" data-src-action="delete-quote" data-qid="${q.id}">${ctx.icon('trash')}</button>
                    </div>
                  </td>
                </tr>`;
              }).join('')}
            </tbody>
          </table>
        </div>` : '<div class="empty-line">尚未保存任何供应商报价；可在上方通过 1688 搜索并点击「收藏」，或手工录入工厂报价。</div>'}
      </section>
    </div>`;
  }

  function renderDetailPricingTabHTML(cand, selectedSupplier, marketPrices, pricing) {
    const d = src.detail;
    const p = d.pricing;
    const platforms = src.providers.marketPlatforms.length
      ? src.providers.marketPlatforms
      : Object.entries(PLATFORM_LABELS).map(([code, name]) => ({ code, name }));

    const bandMin = pricing.marketMinCents || cand.priceMinCents || pricing.appliedRetailCents || 0;
    const bandMax = Math.max(bandMin + 100, pricing.marketMaxCents || cand.priceMaxCents || pricing.appliedRetailCents || 100);
    const pctPos = (val) => Math.max(0, Math.min(100, ((val - bandMin) / (bandMax - bandMin)) * 100));

    return `<div class="ag-stack" style="margin-top:14px">
      <div class="src-pricing-grid">
        <section class="config-card src-subcard">
          <header class="card-head">
            <h3>全网销售价带定位 &amp; 互动定价推演</h3>
            <div class="ag-inline-actions">
              ${pricing.marketMinCents > 0 ? `<button type="button" class="user-act-btn" data-src-action="apply-retail-preset" data-cents="${pricing.marketMinCents}">跟打最低 ${centsToYuan(pricing.marketMinCents)}</button>` : ''}
              ${pricing.recommendedRetailCents > 0 ? `<button type="button" class="user-act-btn" data-src-action="apply-retail-preset" data-cents="${pricing.recommendedRetailCents}">主流中位 ${centsToYuan(pricing.recommendedRetailCents)}</button>` : ''}
              ${pricing.recommendedRetailCents > 0 ? `<button type="button" class="user-act-btn" data-src-action="apply-retail-preset" data-cents="${Math.round(pricing.recommendedRetailCents * 1.15)}">高溢价 ${centsToYuan(Math.round(pricing.recommendedRetailCents * 1.15))}</button>` : ''}
            </div>
          </header>

          ${bandMax > bandMin ? `<div class="src-band-box">
            <div class="src-band-labels">
              <span>全网/参考最低：<b>${centsToYuan(bandMin)}</b></span>
              <span>中位建议：<b>${centsToYuan(pricing.recommendedRetailCents)}</b></span>
              <span>全网/参考最高：<b>${centsToYuan(bandMax)}</b></span>
            </div>
            <div class="src-band-track">
              <div class="src-band-fill"></div>
              <span class="src-band-dot" style="left:${pctPos(pricing.appliedRetailCents)}%" title="当前设定售价"></span>
            </div>
            <div class="field-hint">蓝点 = 你的当前设定售价 <b>${centsToYuan(pricing.appliedRetailCents)}</b></div>
          </div>` : ''}

          <div class="src-form-grid" style="margin-top:10px">
            <div class="field"><label>目标零售价 (元)</label><input id="srcPRetail" type="number" step="0.01" class="text-input src-price-calc" value="${ctx.esc(p.retailYuan)}" placeholder="如：59.00"></div>
            <div class="field"><label>期望毛利率 (%)</label><input id="srcPTargetMargin" type="number" step="1" class="text-input src-price-calc" value="${ctx.esc(p.targetMarginPct)}"></div>
            <div class="field"><label>履约快递费 (元/单)</label><input id="srcPFulShip" type="number" step="0.1" class="text-input src-price-calc" value="${ctx.esc(p.fulfillmentShippingYuan)}"></div>
            <div class="field"><label>平台佣金 (%)</label><input id="srcPComm" type="number" step="0.5" class="text-input src-price-calc" value="${ctx.esc(p.commissionPct)}"></div>
            <div class="field"><label>预估退货损耗 (%)</label><input id="srcPReturn" type="number" step="0.5" class="text-input src-price-calc" value="${ctx.esc(p.returnLossPct)}"></div>
            <div class="field"><label>投流/推广费率 (%)</label><input id="srcPAd" type="number" step="0.5" class="text-input src-price-calc" value="${ctx.esc(p.adPct)}"></div>
          </div>

          <div class="src-calc-summary">
            <div class="src-calc-card is-highlight">
              <span>倒推最高可接受裸采购价（达成 ${p.targetMarginPct}% 毛利）</span>
              <strong>${centsToYuan(pricing.maxAcceptablePurchaseCents, '¥0')}</strong>
              <small>找 1688/工厂货源时，裸价高于此值会击穿目标毛利</small>
            </div>
            <div class="src-calc-card">
              <span>当前主选采购成本</span>
              <strong>${selectedSupplier ? centsToYuan(pricing.unitPriceCents + pricing.supplierShippingCents) : '未选货源'}</strong>
              <small>${selectedSupplier ? `${ctx.esc(selectedSupplier.supplierName)} (${centsToYuan(pricing.unitPriceCents)}+运${centsToYuan(pricing.supplierShippingCents, '0')})` : '去「供应商找货」选中一家即自动算净利'}</small>
            </div>
            <div class="src-calc-card">
              <span>单单预估毛利 / 净毛利率</span>
              <strong class="${marginTone(pricing.grossMarginRate, pricing.targetMarginRate)}">${centsToYuan(pricing.grossProfitCents, '¥0')} · ${(pricing.grossMarginRate * 100).toFixed(1)}%</strong>
              <small>全口径总成本 ${centsToYuan(pricing.totalCostCents, '¥0')}（含佣金/退货/投流/快递）</small>
            </div>
          </div>

          <div class="src-pane-actions" style="margin-top:10px">
            <button type="button" class="user-act-btn" data-src-action="detail-tab" data-tab="suppliers">按采购上限 ${centsToYuan(pricing.maxAcceptablePurchaseCents)} 去 1688 找货</button>
            <button type="button" class="btn primary small" data-src-action="ai-price-research">${ctx.icon('sparkle')}<span>让 AI 数据分析师评估全网定价</span></button>
          </div>
        </section>

        <section class="config-card src-subcard">
          <header class="card-head">
            <h3>各大电商平台畅销在售价样本 (${marketPrices.length})</h3>
            <span class="card-note">支撑定价与比价依据</span>
          </header>

          <form id="srcMarketPriceForm" class="src-mkt-form">
            <select id="srcMktPlatform" class="text-input">
              ${platforms.map((pf) => `<option value="${ctx.esc(pf.code)}">${ctx.esc(pf.name)}</option>`).join('')}
            </select>
            <input id="srcMktPrice" type="number" step="0.01" class="text-input" placeholder="在售价(元) *" required>
            <input id="srcMktOrigPrice" type="number" step="0.01" class="text-input" placeholder="划线原价(元)">
            <input id="srcMktSales" class="text-input" placeholder="月销/热度，如 月销3000+">
            <input id="srcMktShop" class="text-input" placeholder="店铺名 / 链接备注">
            <input id="srcMktUrl" class="text-input" placeholder="竞品商品 URL（可选）">
            <button type="submit" class="btn primary small">+ 添加平台样本价</button>
          </form>

          ${marketPrices.length ? `<div class="users-table-wrap" style="margin-top:10px">
            <table class="users-table">
              <thead>
                <tr><th>平台</th><th>在售价 / 划线价</th><th>销量热度 / 店铺</th><th>来源</th><th>操作</th></tr>
              </thead>
              <tbody>
                ${marketPrices.map((m) => `<tr>
                  <td><span class="ag-meta-pill">${ctx.esc(platformLabel(m.platformCode))}</span></td>
                  <td><b>${centsToYuan(m.salePriceCents)}</b> ${m.originalPriceCents > m.salePriceCents ? `<small style="text-decoration:line-through;opacity:.65">${centsToYuan(m.originalPriceCents)}</small>` : ''}</td>
                  <td>
                    <div>${ctx.esc(m.monthlySalesText || '—')}</div>
                    <div class="src-tbl-sub">${ctx.esc(m.shopName || m.notes || '')}</div>
                  </td>
                  <td><span class="ag-meta-pill">${ctx.esc(m.sourceType || 'manual')}</span></td>
                  <td>
                    <div class="ag-inline-actions">
                      ${(() => { const u = safeHref(m.productUrl); return u ? `<a class="user-act-btn" href="${ctx.esc(u)}" target="_blank" rel="noreferrer">看链接</a>` : ''; })()}
                      <button type="button" class="user-act-btn danger" data-src-action="delete-market-price" data-pid="${m.id}">${ctx.icon('trash')}</button>
                    </div>
                  </td>
                </tr>`).join('')}
              </tbody>
            </table>
          </div>` : '<div class="empty-line" style="margin-top:10px">暂无跨平台在售价样本。可录入淘宝/拼多多/抖音/京东同款畅销价格，系统将自动算出中位推荐价。</div>'}
        </section>
      </div>
    </div>`;
  }

  function renderDetailOverviewTabHTML(cand, pricing) {
    const ranks = Array.isArray(cand.rankTypes) ? cand.rankTypes : [];
    const aiMeta = aiReviewMeta(cand.aiReviewStatus);
    const rkMeta = cand.infringeRiskLevel ? riskMeta(cand.infringeRiskLevel) : null;
    const points = parseSellingPoints(cand);
    return `<div class="ag-stack" style="margin-top:14px">
      <div class="src-metrics-row is-detail">
        <div><span>罗盘建议价</span><b>${centsToYuan(cand.priceSuggestedCents)}</b></div>
        <div><span>价格带</span><b>${centsToYuan(cand.priceMinCents)} ~ ${centsToYuan(cand.priceMaxCents)}</b></div>
        <div><span>最好榜位</span><b>${cand.bestRank > 0 ? `#${cand.bestRank}` : '—'}</b></div>
        <div><span>上榜次数</span><b>${cand.hitCount || 1} 榜</b></div>
        <div><span>销售额</span><b>${centsToYuan(cand.payAmountCents)}</b></div>
        <div><span>销量</span><b>${fmtCompact(cand.orders)}</b></div>
        <div><span>点击量</span><b>${fmtCompact(cand.clicks)}</b></div>
        <div><span>转化率</span><b>${fmtPercent(cand.payRate)}</b></div>
      </div>

      <section class="config-card src-subcard">
        <header class="card-head">
          <h3>AI 初审结论与侵权风控</h3>
          <div class="ag-inline-actions">
            <span class="mcp-status-pill ${aiMeta.cls}">${ctx.esc(aiMeta.label)}</span>
            ${rkMeta ? `<span class="mcp-status-pill ${rkMeta.cls}">侵权风险：${ctx.esc(rkMeta.label)}</span>` : ''}
          </div>
        </header>
        <div class="src-ai-detail-grid">
          <div><span class="src-box-k">初审摘要</span><div class="src-ai-detail-val">${ctx.esc(cand.aiSummary || '暂未执行 AI 初审')}</div></div>
          <div><span class="src-box-k">风险说明</span><div class="src-ai-detail-val">${ctx.esc(cand.infringeReason || '无侵权风险提示')}</div></div>
          <div><span class="src-box-k">核心卖点</span><div class="src-rank-tags">${points.length ? points.map((pt) => `<span class="ag-meta-pill">${ctx.esc(pt)}</span>`).join('') : '<span class="src-tbl-sub">暂无卖点标签</span>'}</div></div>
          <div><span class="src-box-k">初审时间</span><div class="src-ai-detail-val mono">${ctx.esc(cand.aiReviewedAt || '—')}</div></div>
        </div>
      </section>

      <section class="config-card src-subcard">
        <header class="card-head"><h3>上榜溯源 &amp; 可拆可合工作流派生</h3></header>
        <div class="src-rank-tags">${ranks.map((r) => `<span class="ag-meta-pill">${ctx.esc(rankLabel(r))}</span>`).join('') || '无榜单标签'}</div>
        <div class="src-pane-actions" style="margin-top:12px;justify-content:flex-start">
          <button type="button" class="btn primary small" data-src-action="workflow-slice" data-slice="sourcing">只跑「1688 寻源比价」</button>
          <button type="button" class="btn small" data-src-action="workflow-slice" data-slice="sourcing_gate">「寻源 + 人工审核」</button>
          <button type="button" class="btn small" data-src-action="workflow-slice" data-slice="content_publish">跳过找货 → 直接「内容 + 上架」</button>
          <button type="button" class="btn small" data-src-action="detail-workflow">完整自定义工序弹窗…</button>
        </div>
      </section>

      ${cand.rawMetrics ? `<details class="ag-chat-trace">
        <summary>查看采集原始指标 JSON</summary>
        <pre class="ag-prompt-pre expanded" style="margin-top:8px">${ctx.esc(JSON.stringify(cand.rawMetrics, null, 2))}</pre>
      </details>` : ''}
    </div>`;
  }

  function renderModal() {
    const m = ctx?.state?.modal;
    const root = ctx?.$('#modalRoot');
    if (!m || !root) return false;
    if (m.type === 'src-collect') {
      root.innerHTML = renderCollectModalHTML();
      return true;
    }
    if (m.type === 'src-detail') {
      root.innerHTML = renderDetailModalHTML();
      return true;
    }
    return false;
  }

  /* ---------------- Actions ---------------- */
  async function syncCompassCategories() {
    if (src.compassSyncing) return;
    src.compassSyncing = true;
    src.compassError = '';
    ctx.renderModal();
    const res = await ctx.apiRequest('POST', '/api/business/compass/categories/sync', {});
    src.compassSyncing = false;
    if (!res.ok) {
      src.compassError = res.error || '同步类目失败，请确认罗盘探针在线且已登录';
      ctx.toast(src.compassError, 'error');
    } else {
      src.compassTree = Array.isArray(res.data?.roots) ? res.data.roots : [];
      src.compassLeafCount = Number(res.data?.leafCount) || 0;
      src.compassSyncedAt = res.data?.syncedAt || new Date().toISOString();
      src.collect.catOpen = true;
      ctx.toast(`已实时同步 ${src.compassTree.length} 个一级类目（${src.compassLeafCount} 个叶子）`);
    }
    if (ctx.state.modal?.type === 'src-collect') ctx.renderModal();
  }

  async function ensurePersonalTaskIdIfEmpty() {
    const existing = String(src.collect.taskId || '').trim();
    if (existing) return existing;
    const catName = src.collect.selectedCategoryPath || src.collect.selectedCategoryId;
    const res = await ctx.apiRequest('POST', '/api/business/products', {
      title: `罗盘九榜选品 · ${catName}`,
      taskOrigin: 'personal',
      category: catName,
    });
    if (!res.ok || !res.data?.id) {
      throw new Error(res.error || '创建选品任务单失败');
    }
    src.collect.taskId = res.data.id;
    return res.data.id;
  }

  async function runNineRankCollect() {
    const c = src.collect;
    if (!c.selectedCategoryId) {
      return ctx.toast('请先同步并选择抖店罗盘类目', 'error');
    }
    c.busy = true;
    c.lastResult = null;
    ctx.renderModal();
    try {
      const taskId = await ensurePersonalTaskIdIfEmpty();
      const res = await ctx.apiRequest('POST', '/api/agents/scout/selection-candidates/fetch', {
        taskId,
        categoryId: c.selectedCategoryId,
        categoryName: c.selectedCategoryPath || c.selectedCategoryId,
        dateRange: c.dateRange || '7',
        pages: Number(c.pages) || 1,
      });
      c.busy = false;
      if (!res.ok) {
        ctx.toast(`九榜采集失败：${res.error}`, 'error');
        ctx.renderModal();
        return;
      }
      c.lastResult = { ...(res.data || {}), taskId };
      ctx.toast(`采集完成：入库 ${res.data?.ingested ?? 0} 条，当前共 ${res.data?.succeededRanks ?? 0} 个榜成功`);
      await loadCandidates(true, { silent: true });
      refreshViewParts();
      if (ctx.state.modal?.type === 'src-collect') ctx.renderModal();
    } catch (err) {
      c.busy = false;
      ctx.toast(err.message || '抓取异常', 'error');
      ctx.renderModal();
    }
  }

  async function fetchSearchWords() {
    const c = src.collect;
    c.wordsLoading = true;
    ctx.renderModal();
    const res = await ctx.apiRequest('POST', '/api/business/sourcing/compass/search-words', {
      categoryId: (c.wordCategoryId || c.selectedCategoryId || '').trim() || null,
      dateRange: c.wordsDateRange || '7',
      pages: Number(c.wordsPages) || 1,
    });
    c.wordsLoading = false;
    if (!res.ok) {
      ctx.toast(`拉取搜索词失败：${res.error}`, 'error');
      ctx.renderModal();
      return;
    }
    const payload = res.data?.data || res.data || {};
    c.wordsList = Array.isArray(payload.top) ? payload.top : [];
    c.selectedWords = new Set(c.wordsList.slice(0, 3).map((w) => w.word || w.query).filter(Boolean));
    ctx.toast(`已拉取 ${c.wordsList.length} 个热门搜索词`);
    ctx.renderModal();
  }

  async function fetchWordProducts() {
    const c = src.collect;
    const manual = String(c.manualWords || '').split(/[,，\n]/).map((s) => s.trim()).filter(Boolean);
    const words = [...new Set([...c.selectedWords, ...manual])];
    if (!words.length) {
      return ctx.toast('请勾选至少 1 个搜索词或手动输入关键词', 'error');
    }
    c.wordProductsBusy = true;
    ctx.renderModal();
    const res = await ctx.apiRequest('POST', '/api/business/sourcing/compass/word-products', {
      words,
      categoryId: (c.wordCategoryId || c.selectedCategoryId || '').trim() || null,
      pages: 1,
      ingestToPool: true,
    });
    c.wordProductsBusy = false;
    if (!res.ok) {
      ctx.toast(`抓取词下商品失败：${res.error}`, 'error');
      ctx.renderModal();
      return;
    }
    ctx.toast(`搜索词选品已入库 ${res.data?.ingested ?? 0} 条候选商品`);
    await loadCandidates(true, { silent: true });
    refreshViewParts();
    ctx.renderModal();
  }

  async function submitUrlImport() {
    const c = src.collect;
    const rawUrls = String(ctx.$('#srcUrlLines')?.value || c.rawUrls || '').trim();
    if (!rawUrls) return ctx.toast('请输入至少 1 个商品 URL 地址', 'error');
    c.urlBusy = true;
    ctx.renderModal();
    const res = await ctx.apiRequest('POST', '/api/business/selection-candidates/import-urls', {
      rawUrls,
      taskId: String(ctx.$('#srcUrlTaskId')?.value || c.urlTaskId || '').trim() || null,
      note: String(ctx.$('#srcUrlNote')?.value || c.urlNote || '').trim() || null,
      shortlistDirectly: !!ctx.$('#srcUrlShortlist')?.checked,
    });
    c.urlBusy = false;
    if (!res.ok) {
      ctx.toast(`URL 导入失败：${res.error}`, 'error');
      ctx.renderModal();
      return;
    }
    c.rawUrls = '';
    ctx.toast(`成功解析 ${res.data?.parsed ?? 0} 条，新增入池 ${res.data?.inserted ?? 0} 条`);
    ctx.state.modal = null;
    ctx.renderModal();
    await loadCandidates(true);
  }

  async function updateCandidateStatus(id, status, reason = null) {
    const res = await ctx.apiRequest('POST', `/api/business/selection-candidates/${id}/status`, { status, reason });
    if (!res.ok) return ctx.toast(`状态更新失败：${res.error}`, 'error');
    ctx.toast(`已更新为「${STATUS_META[status]?.label || status}」`);
    await loadCandidates(true, { silent: true });
    refreshViewParts();
    if (src.detail.data?.candidate?.id === id && ctx.state.modal?.type === 'src-detail') {
      await openDetailModal(id, src.detail.tab);
    }
  }

  async function batchUpdateStatus(status) {
    const ids = [...src.selectedIds];
    if (!ids.length) return ctx.toast('请先勾选候选商品', 'error');
    let reason = null;
    if (status === 'rejected' && typeof window.prompt === 'function') {
      reason = window.prompt(`批量淘汰 ${ids.length} 条候选，输入淘汰原因（可留空）：`, '毛利不足') ?? null;
    }
    const res = await ctx.apiRequest('POST', '/api/business/selection-candidates/batch-status', { ids, status, reason });
    if (!res.ok) return ctx.toast(`批量操作失败：${res.error}`, 'error');
    ctx.toast(`已批量更新 ${res.data?.updated ?? ids.length} 条商品`);
    src.selectedIds.clear();
    await loadCandidates(true);
  }

  async function run1688Search() {
    const d = src.detail;
    d.searching = true;
    d.searchError = '';
    d.searchOffers = [];
    ctx.renderModal();
    const res = await ctx.apiRequest('POST', '/api/business/sourcing/search-suppliers', {
      providerCode: d.supplierProvider || '1688',
      mode: d.searchMode,
      query: d.searchMode === 'keyword' ? d.searchQuery : null,
      imageUrl: d.searchMode === 'image' ? d.searchImageUrl : null,
      sort: d.searchSort || 'relevance',
      max: 15,
    });
    d.searching = false;
    if (!res.ok) {
      d.searchError = res.error || '1688 搜索失败';
    } else {
      d.searchOffers = Array.isArray(res.data?.offers) ? res.data.offers : [];
      if (!d.searchOffers.length) d.searchError = '1688 未返回匹配货源，可尝试精简关键词或改用「手工录入报价」。';
    }
    ctx.renderModal();
  }

  async function saveOfferAsQuote(idx, matchType) {
    const d = src.detail;
    const offer = d.searchOffers[idx];
    const cand = d.data?.candidate;
    if (!offer || !cand) return;
    if (!offer.unitPriceCents || offer.unitPriceCents <= 0) {
      return ctx.toast('该货源价格为面议/0，请用手工录入明确采购单价', 'error');
    }
    if (offer.offerId) {
      ctx.toast('正在打开 1688 详情页核实代发价与运费…');
    }
    const res = await ctx.apiRequest('POST', `/api/business/selection-candidates/${cand.id}/suppliers`, {
      providerCode: offer.providerCode || '1688',
      supplierName: offer.supplierName || '1688 供应商',
      supplierUrl: offer.supplierUrl || null,
      offerId: offer.offerId || null,
      offerUrl: offer.offerUrl || null,
      imageUrl: offer.imageUrl || null,
      title: offer.title || null,
      unitPriceCents: offer.unitPriceCents,
      shippingFeeCents: 0,
      moq: offer.moq || 1,
      factoryScore: offer.factoryScore || null,
      dispatchAddress: offer.dispatchAddress || null,
      matchType,
      enrichDropshipPrice: Boolean(offer.offerId),
    });
    if (!res.ok) return ctx.toast(`保存报价失败：${res.error}`, 'error');
    const saved = res.data || {};
    const total = purchasePriceCents(saved);
    ctx.toast(total > 0
      ? `已收藏：采购价 ${centsToYuan(total)}（货 ${centsToYuan(saved.unitPriceCents)} + 运 ${centsToYuan(saved.shippingFeeCents || 0, '0')}）`
      : '已收藏至供应商对比表');
    await Promise.all([openDetailModal(cand.id, 'suppliers'), loadCandidates(true, { silent: true })]);
    refreshViewParts();
  }

  async function refreshQuoteDropshipPrice(quoteId) {
    const d = src.detail;
    const cand = d.data?.candidate;
    if (!cand || !quoteId) return;
    d.refreshingQuoteId = quoteId;
    ctx.renderModal();
    const res = await ctx.apiRequest(
      'POST',
      `/api/business/selection-candidates/${cand.id}/suppliers/${quoteId}/refresh-dropship-price`,
    );
    d.refreshingQuoteId = 0;
    if (!res.ok) {
      ctx.renderModal();
      return ctx.toast(`核实代发价失败：${res.error}`, 'error');
    }
    const q = res.data || {};
    ctx.toast(`已核实采购价：${centsToYuan(purchasePriceCents(q))}（货 ${centsToYuan(q.unitPriceCents)} + 运 ${centsToYuan(q.shippingFeeCents || 0, '0')}）`);
    await Promise.all([openDetailModal(cand.id, 'suppliers'), loadCandidates(true, { silent: true })]);
    refreshViewParts();
  }

  function exportCsv() {
    const list = src.selectedIds.size > 0
      ? src.rows.filter((r) => src.selectedIds.has(r.id))
      : src.rows;
    if (!list.length) return ctx.toast('没有可导出的数据', 'error');
    const headers = ['ID', '任务单', '来源', '状态', '标题', '建议售价(元)', '主选供应商', '采购价(元)', '全网价带', '倒推采购上限(元)', '预估毛利率'];
    const escapeCell = (v) => `"${String(v ?? '').replace(/"/g, '""')}"`;
    const lines = [headers.join(',')];
    for (const r of list) {
      const sup = r.selectedSupplier;
      const mkt = r.marketPriceSummary || {};
      const est = r.pricingEstimate || {};
      lines.push([
        r.id,
        r.taskId,
        sourceLabel(r.sourceServer),
        STATUS_META[r.status]?.label || r.status,
        r.title,
        centsToNumStr(r.priceSuggestedCents),
        sup?.supplierName || '',
        sup ? centsToNumStr(purchasePriceCents(sup)) : '',
        mkt.sampleCount > 0 ? `${centsToNumStr(mkt.minCents)}~${centsToNumStr(mkt.maxCents)}` : '',
        centsToNumStr(est.maxAcceptablePurchaseCents),
        est.hasSupplier ? `${(Number(est.grossMarginRate || 0) * 100).toFixed(1)}%` : '',
      ].map(escapeCell).join(','));
    }
    if (typeof Blob === 'undefined' || typeof URL?.createObjectURL !== 'function') {
      return ctx.toast('当前运行环境不支持文件下载导出', 'error');
    }
    const blob = new Blob(['\uFEFF' + lines.join('\n')], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `wizstar-selection-${Date.now()}.csv`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    ctx.toast(`已导出 ${list.length} 条候选选品记录`);
  }

  async function batchSource1688() {
    if (src.batchSourceBusy) return;
    const ids = [...src.selectedIds];
    const body = ids.length
      ? { candidateIds: ids.slice(0, 100), onlyWithoutSupplier: false, mode: 'auto', format: 'json' }
      : {
          status: src.filters.status !== 'all' ? src.filters.status : null,
          keyword: src.filters.q.trim() || null,
          taskId: src.filters.taskId !== 'all' ? src.filters.taskId : null,
          onlyWithoutSupplier: true,
          limit: 20,
          mode: 'auto',
          format: 'json',
        };
    src.batchSourceBusy = true;
    refreshViewParts();
    const res = await ctx.apiRequest('POST', '/api/business/sourcing/batch-source', body);
    src.batchSourceBusy = false;
    if (!res.ok) {
      ctx.toast(`批量 1688 寻源失败：${res.error}`, 'error');
      refreshViewParts();
      return;
    }
    const s = res.data?.summary || {};
    ctx.toast(`批量寻源完成：处理 ${s.totalProcessed ?? 0} 条（新查1688 ${s.sourcedFrom1688 ?? 0} · 复用 ${s.reusedExisting ?? 0} · 达标毛利 ${s.meetsTargetCount ?? 0} · 失败 ${s.failedCount ?? 0}）`);
    await loadCandidates(true);
  }

  async function batchAiReview() {
    if (src.batchReviewBusy) return;
    const ids = [...src.selectedIds];
    const body = ids.length
      ? { candidateIds: ids.slice(0, 200), onlyUnreviewed: false, batchSize: 10, concurrency: 3, format: 'json' }
      : {
          status: src.filters.status !== 'all' ? src.filters.status : null,
          keyword: src.filters.q.trim() || null,
          taskId: src.filters.taskId !== 'all' ? src.filters.taskId : null,
          onlyUnreviewed: true,
          limit: 50,
          batchSize: 10,
          concurrency: 3,
          format: 'json',
        };
    src.batchReviewBusy = true;
    refreshViewParts();
    const res = await ctx.apiRequest('POST', '/api/business/selection-candidates/batch-ai-review', body);
    src.batchReviewBusy = false;
    if (!res.ok) {
      const msg = res.status === 503
        ? (res.error || 'LLM 处于离线模式，无法执行批量 AI 初审')
        : `批量 AI 初审失败：${res.error}`;
      ctx.toast(msg, 'error');
      refreshViewParts();
      return;
    }
    const s = res.data?.summary || {};
    if (s.offline) {
      ctx.toast(s.offlineReason || 'LLM 处于离线模式，部分批次未完成', 'error');
    } else {
      ctx.toast(`AI 初审完成：共 ${s.reviewedCount ?? s.totalProcessed ?? 0} 条（通过 ${s.passedCount ?? 0} · 复核 ${s.flaggedCount ?? 0} · 建议淘汰 ${s.rejectedCount ?? 0}）`);
    }
    await loadCandidates(true);
  }

  async function promoteCandidateToStudio(id) {
    if (!id || src.promotingId) return;
    src.promotingId = id;
    refreshViewParts();
    const scope = ctx.state?.settings?.other?.storeScope || '';
    const body = scope && scope !== '__all__' && !scope.startsWith('全部店铺') ? { shopId: scope } : {};
    const res = await ctx.apiRequest('POST', `/api/business/selection-candidates/${encodeURIComponent(id)}/promote`, body);
    src.promotingId = 0;
    if (!res.ok) {
      ctx.toast(`立项进工坊失败：${res.error}`, 'error');
      refreshViewParts();
      return;
    }
    const projectId = res.data?.project?.id || res.data?.projectId || null;
    ctx.toast(res.data?.alreadyPromoted ? '商品已立项，正在打开内容制作工坊' : '立项成功，已进入内容制作工坊');
    if (ctx.state?.modal?.type === 'src-detail') {
      ctx.state.modal = null;
      ctx.renderModal();
    }
    await loadCandidates(true, { silent: true });
    if (window.StudioUI?.openProject) {
      window.StudioUI.openProject(projectId);
    } else {
      if (ctx.state) ctx.state.studioSelectedProjectId = projectId;
      ctx.showView('studio');
    }
  }

  function openAiForCandidate(cand, agentKey = 'commander', customTopic = '') {
    if (!cand) return;
    const sup = src.detail.data?.candidate?.id === cand.id
      ? (src.detail.data?.suppliers?.find((s) => s.isSelected) || src.detail.data?.suppliers?.[0])
      : cand.selectedSupplier;
    const prompt = customTopic || [
      `请协助处理候选商品（候选ID=${cand.id}，任务=${cand.taskId}）：`,
      `- 标题：${cand.title}`,
      `- 罗盘建议价：${centsToYuan(cand.priceSuggestedCents)}（区间 ${centsToYuan(cand.priceMinCents)}~${centsToYuan(cand.priceMaxCents)}），最好名次 #${cand.bestRank || '—'}`,
      cand.imageUrl ? `- 主图 URL：${cand.imageUrl}` : '',
      sup ? `- 当前主选货源：${sup.supplierName}，采购价 ${centsToYuan(sup.unitPriceCents)} + 运费 ${centsToYuan(sup.shippingFeeCents, '0')}，MOQ ${sup.moq}` : '- 尚未找到主选供应商，请在 1688 以图或关键词搜同款比价',
      '请结合市场热度、全网竞品价格带、1688 货源与毛利上限给出可落地建议。',
    ].filter(Boolean).join('\n');
    ctx.openChatDrawer(agentKey, prompt);
  }

  function openWorkflowForCandidates(candidatesList, preset = 'sourcing') {
    if (!window.CommanderUI?.openNewTaskModal) {
      return ctx.toast('工作流模块未就绪', 'error');
    }
    const first = candidatesList[0];
    const titles = candidatesList.map((x) => x.title).slice(0, 3).join(' / ');
    let selectedStages = null;
    if (preset === 'sourcing') selectedStages = ['sourcing_1688'];
    else if (preset === 'sourcing_gate') selectedStages = ['sourcing_1688', 'qualification_gate'];
    else if (preset === 'content_publish') selectedStages = ['creative_media', 'publish_online'];

    window.CommanderUI.openNewTaskModal({
      pipelineId: 'douyin_compass_flow',
      title: candidatesList.length > 1 ? `批量寻源 ${candidatesList.length} 款：${titles}` : (first ? first.title : ''),
      parentProjectNo: first?.taskId || '',
      selectedStages,
      taskPrompt: candidatesList.map((c) => `候选#${c.id}: ${c.title} (售价 ${centsToYuan(c.priceSuggestedCents)}, 图 ${c.imageUrl || '无'})`).join('\n'),
    });
  }

  /* ---------------- Event Delegation ---------------- */
  function handleClick(event) {
    if (!ctx) return false;
    const actionEl = event.target.closest('[data-src-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.srcAction;

    if (action === 'refresh') { refreshAll(); return true; }
    if (action === 'filter-status') {
      src.filters.status = actionEl.dataset.status || 'all';
      refreshViewParts();
      loadCandidates(true);
      return true;
    }
    if (action === 'view-mode') {
      src.viewMode = actionEl.dataset.mode === 'table' ? 'table' : 'cards';
      refreshViewParts();
      return true;
    }
    if (action === 'toggle-advanced') {
      src.advancedOpen = !src.advancedOpen;
      const panel = ctx.$('#srcAdvPanel');
      if (panel) panel.hidden = !src.advancedOpen;
      actionEl.classList.toggle('is-on', src.advancedOpen);
      return true;
    }
    if (action === 'filter-rank') {
      src.filters.rank = actionEl.dataset.rank || 'all';
      refreshViewParts();
      loadCandidates(true);
      return true;
    }
    if (action === 'filter-jst-quick') {
      const kind = actionEl.dataset.kind || 'all';
      if (kind === 'all') {
        src.filters.status = 'all';
        src.filters.hasSupplier = 'all';
      } else if (kind === 'pending' || kind === 'shortlisted') {
        src.filters.status = kind;
        src.filters.hasSupplier = 'all';
      } else if (kind === 'sup-yes') {
        src.filters.hasSupplier = 'yes';
      } else if (kind === 'sup-no') {
        src.filters.hasSupplier = 'no';
      }
      const supSel = ctx.$('#srcHasSupplier');
      if (supSel) supSel.value = src.filters.hasSupplier;
      refreshViewParts();
      loadCandidates(true);
      return true;
    }
    if (action === 'apply-filters') { loadCandidates(true); return true; }
    if (action === 'reset-filters') {
      const targetSource = actionEl.dataset.resetSource || DEFAULT_SOURCE;
      src.rankFacets = [];
      src.filters = {
        status: 'all', aiReviewStatus: 'all', source: targetSource, rank: 'all', q: '', taskId: 'all',
        priceMin: '', priceMax: '', rankMax: '', hitMin: '', salesMin: '', ordersMin: '', rateMin: '',
        hasSupplier: 'all', hasMarketPrice: 'all', timeRange: 'all', sortBy: 'rank', sortDir: 'asc',
      };
      renderSourcingPage();
      loadCandidates(true);
      return true;
    }
    if (action === 'export-csv') { exportCsv(); return true; }
    if (action === 'clear-select') { src.selectedIds.clear(); refreshViewParts(); return true; }
    if (action === 'batch-source') { batchSource1688(); return true; }
    if (action === 'batch-ai-review') { batchAiReview(); return true; }
    if (action === 'promote-to-studio') { promoteCandidateToStudio(Number(actionEl.dataset.id)); return true; }
    if (action === 'batch-status') { batchUpdateStatus(actionEl.dataset.status); return true; }
    if (action === 'batch-workflow') {
      const picked = src.rows.filter((r) => src.selectedIds.has(r.id));
      openWorkflowForCandidates(picked, 'sourcing');
      return true;
    }
    if (action === 'open-workflow') {
      const picked = src.rows.filter((r) => src.selectedIds.has(r.id));
      openWorkflowForCandidates(picked, picked.length ? 'sourcing' : null);
      return true;
    }
    if (action === 'ai-overview') {
      const s = src.summary;
      ctx.openChatDrawer('commander', `当前选品候选池统计：待评估 ${s.pendingCount || 0} 条，已入选 ${s.shortlistedCount || 0} 条，已匹配供应商 ${s.sourcedCount || 0} 条，有全网比价 ${s.pricedCount || 0} 条。请帮我梳理下一步最值得优先找货或补充选品的动作。`);
      return true;
    }
    if (action === 'open-collect') {
      if (actionEl.dataset.tab) src.collect.tab = actionEl.dataset.tab;
      ctx.state.modal = { type: 'src-collect' };
      ctx.renderModal();
      return true;
    }
    if (action === 'collect-tab') {
      src.collect.tab = actionEl.dataset.tab || 'douyin_compass_rank';
      ctx.renderModal();
      return true;
    }
    if (action === 'cat-toggle') {
      src.collect.catOpen = !src.collect.catOpen;
      ctx.renderModal();
      return true;
    }
    if (action === 'cat-clear') {
      event.stopPropagation();
      src.collect.selectedCategoryId = '';
      src.collect.selectedCategoryPath = '';
      src.collect.catPath = [];
      ctx.renderModal();
      return true;
    }
    if (action === 'cat-node') {
      const nodeId = String(actionEl.dataset.id || '');
      const col = Number(actionEl.dataset.col || 0);
      const trail = findNodeTrail(src.compassTree, nodeId);
      const node = trail?.[trail.length - 1];
      src.collect.catPath = [...(src.collect.catPath || []).slice(0, col), nodeId];
      if (node && (!node.children || !node.children.length)) {
        src.collect.selectedCategoryId = node.id;
        src.collect.selectedCategoryPath = node.path || node.name;
        src.collect.selectedCategoryIsLeaf = true;
        src.collect.catOpen = false;
      }
      ctx.renderModal();
      return true;
    }
    if (action === 'cat-pick') {
      const nodeId = String(actionEl.dataset.id || '');
      const trail = findNodeTrail(src.compassTree, nodeId);
      const node = trail?.[trail.length - 1];
      if (node) {
        src.collect.selectedCategoryId = node.id;
        src.collect.selectedCategoryPath = node.path || node.name;
        src.collect.selectedCategoryIsLeaf = Boolean(node.isLeaf);
        src.collect.catPath = trail.map((x) => x.id);
        src.collect.catOpen = false;
      }
      ctx.renderModal();
      return true;
    }
    if (action === 'sync-compass-cats') { syncCompassCategories(); return true; }
    if (action === 'run-nine-rank') { runNineRankCollect(); return true; }
    if (action === 'collect-to-workflow') {
      if (!src.collect.selectedCategoryId) return ctx.toast('请先选择罗盘类目', 'error');
      window.CommanderUI?.openNewTaskModal?.({
        pipelineId: 'douyin_compass_flow',
        title: `${src.collect.selectedCategoryPath || src.collect.selectedCategoryId} 九榜选品`,
        selectedStages: ['scout_ingest'],
        taskParams: {
          categoryId: src.collect.selectedCategoryId,
          categoryPath: src.collect.selectedCategoryPath,
          categoryIsLeaf: src.collect.selectedCategoryIsLeaf,
        },
      });
      return true;
    }
    if (action === 'collect-ai-scout') {
      if (!src.collect.selectedCategoryId) return ctx.toast('请先选择罗盘类目', 'error');
      ctx.state.modal = null;
      ctx.renderModal();
      ctx.openChatDrawer('scout', `请帮我基于抖店罗盘类目「${src.collect.selectedCategoryPath}」（categoryId=${src.collect.selectedCategoryId}，近 ${src.collect.dateRange} 天）抓取榜单数据并分析高潜款。`);
      return true;
    }
    if (action === 'fetch-search-words') { fetchSearchWords(); return true; }
    if (action === 'fetch-word-products') { fetchWordProducts(); return true; }
    if (action === 'submit-url-import') { submitUrlImport(); return true; }
    if (action === 'launch-jst-workflow') {
      window.CommanderUI?.openNewTaskModal?.({
        pipelineId: 'jushuitan_erp_flow',
        title: '聚水潭货盘选品与草稿推送',
      });
      return true;
    }
    if (action === 'open-detail') {
      openDetailModal(Number(actionEl.dataset.id), actionEl.dataset.tab || 'suppliers');
      return true;
    }
    if (action === 'set-status') {
      updateCandidateStatus(Number(actionEl.dataset.id), actionEl.dataset.status);
      return true;
    }
    if (action === 'ai-single') {
      const r = src.rows.find((x) => x.id === Number(actionEl.dataset.id));
      openAiForCandidate(r, 'commander');
      return true;
    }
    if (action === 'workflow-single') {
      const r = src.rows.find((x) => x.id === Number(actionEl.dataset.id));
      if (r) openWorkflowForCandidates([r], 'sourcing');
      return true;
    }
    if (action === 'detail-tab') {
      src.detail.tab = actionEl.dataset.tab || 'suppliers';
      ctx.renderModal();
      return true;
    }
    if (action === 'detail-status') {
      if (src.detail.data?.candidate) updateCandidateStatus(src.detail.data.candidate.id, actionEl.dataset.status);
      return true;
    }
    if (action === 'supplier-provider') {
      src.detail.supplierProvider = actionEl.dataset.code || '1688';
      ctx.renderModal();
      return true;
    }
    if (action === 'search-mode') {
      src.detail.searchMode = actionEl.dataset.mode === 'image' ? 'image' : 'keyword';
      ctx.renderModal();
      return true;
    }
    if (action === 'toggle-manual-quote') {
      src.detail.manualOpen = !src.detail.manualOpen;
      ctx.renderModal();
      return true;
    }
    if (action === 'run-1688-search') { run1688Search(); return true; }
    if (action === 'save-offer-quote') {
      saveOfferAsQuote(Number(actionEl.dataset.idx), actionEl.dataset.match || 'exact');
      return true;
    }
    if (action === 'select-quote') {
      const cid = src.detail.data?.candidate?.id;
      const qid = Number(actionEl.dataset.qid);
      if (cid && qid) {
        ctx.apiRequest('POST', `/api/business/selection-candidates/${cid}/suppliers/${qid}/select`).then(async (res) => {
          if (!res.ok) return ctx.toast(`切换主选失败：${res.error}`, 'error');
          ctx.toast('已切换为主选供应商');
          await Promise.all([openDetailModal(cid, 'suppliers'), loadCandidates(true, { silent: true })]);
          refreshViewParts();
        });
      }
      return true;
    }
    if (action === 'refresh-quote-price') {
      refreshQuoteDropshipPrice(Number(actionEl.dataset.qid));
      return true;
    }
    if (action === 'delete-quote') {
      const cid = src.detail.data?.candidate?.id;
      const qid = Number(actionEl.dataset.qid);
      if (cid && qid && window.confirm('确定删除这条供应商报价记录？')) {
        ctx.apiRequest('DELETE', `/api/business/selection-candidates/${cid}/suppliers/${qid}`).then(async (res) => {
          if (!res.ok) return ctx.toast(`删除失败：${res.error}`, 'error');
          await Promise.all([openDetailModal(cid, 'suppliers'), loadCandidates(true, { silent: true })]);
          refreshViewParts();
        });
      }
      return true;
    }
    if (action === 'apply-retail-preset') {
      const cents = Number(actionEl.dataset.cents || 0);
      if (cents > 0) {
        src.detail.pricing.retailYuan = (cents / 100).toFixed(2).replace(/\.00$/, '');
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'delete-market-price') {
      const cid = src.detail.data?.candidate?.id;
      const pid = Number(actionEl.dataset.pid);
      if (cid && pid) {
        ctx.apiRequest('DELETE', `/api/business/selection-candidates/${cid}/market-prices/${pid}`).then(async (res) => {
          if (!res.ok) return ctx.toast(`删除失败：${res.error}`, 'error');
          await Promise.all([openDetailModal(cid, 'pricing'), loadCandidates(true, { silent: true })]);
          refreshViewParts();
        });
      }
      return true;
    }
    if (action === 'ai-sourcing-1688') {
      const cand = src.detail.data?.candidate;
      const p = cand ? computePricingModel(cand, null, src.detail.data?.marketPrices, src.detail.pricing) : null;
      openAiForCandidate(cand, 'sourcing', `请通过 1688 为商品「${cand?.title}」找同款或高性价比替代款${cand?.imageUrl ? `（主图：${cand.imageUrl}）` : ''}，目标裸采购价上限为 ${centsToYuan(p?.maxAcceptablePurchaseCents)}，对比 3 家供应商的采购价、起订量、评分与发货地。`);
      return true;
    }
    if (action === 'ai-price-research') {
      const cand = src.detail.data?.candidate;
      openAiForCandidate(cand, 'analyst', `请分析商品「${cand?.title}」在各大电商平台（抖音/淘宝/拼多多/京东）的主流畅销价格带、罗盘参考价（${centsToYuan(cand?.priceSuggestedCents)}）与推荐定价策略，并评估毛利率与退货风险。`);
      return true;
    }
    if (action === 'detail-ai-hand') {
      openAiForCandidate(src.detail.data?.candidate, 'commander');
      return true;
    }
    if (action === 'detail-workflow') {
      if (src.detail.data?.candidate) openWorkflowForCandidates([src.detail.data.candidate], null);
      return true;
    }
    if (action === 'workflow-slice') {
      if (src.detail.data?.candidate) openWorkflowForCandidates([src.detail.data.candidate], actionEl.dataset.slice || 'sourcing');
      return true;
    }

    return false;
  }

  function handleChange(event) {
    if (!ctx) return false;
    const t = event.target;
    if (t.id === 'srcCheckAll') {
      if (t.checked) src.selectedIds = new Set(src.rows.map((r) => r.id));
      else src.selectedIds.clear();
      refreshViewParts();
      return true;
    }
    if (t.classList.contains('src-row-chk')) {
      const id = Number(t.value);
      if (t.checked) src.selectedIds.add(id);
      else src.selectedIds.delete(id);
      refreshViewParts();
      return true;
    }
    if (t.classList.contains('src-word-chk')) {
      if (t.checked) src.collect.selectedWords.add(t.value);
      else src.collect.selectedWords.delete(t.value);
      return true;
    }
    if (t.id === 'srcFilterSource') {
      src.filters.source = t.value;
      src.filters.rank = 'all';
      if (t.value !== 'mcp-douyin-compass') {
        src.filters.sortBy = 'rank';
        src.filters.sortDir = 'asc';
      }
      src.rankFacets = [];
      refreshViewParts();
      loadCandidates(true);
      return true;
    }
    if (t.id === 'srcFilterAiReview') { src.filters.aiReviewStatus = t.value; loadCandidates(true); return true; }
    if (t.id === 'srcFilterSort') {
      const [by, dir] = String(t.value || 'rank:asc').split(':');
      src.filters.sortBy = by || 'rank';
      src.filters.sortDir = dir || 'asc';
      loadCandidates(true);
      return true;
    }
    if (t.id === 'srcHasSupplier') { src.filters.hasSupplier = t.value; return true; }
    if (t.id === 'srcHasMarketPrice') { src.filters.hasMarketPrice = t.value; return true; }
    if (t.id === 'srcTimeRange') { src.filters.timeRange = t.value; return true; }
    if (t.id === 'srcTaskId') { src.filters.taskId = t.value; return true; }
    if (t.id === 'srcCollectDateRange') { src.collect.dateRange = t.value; return true; }
    if (t.id === 'srcWordsDateRange') { src.collect.wordsDateRange = t.value; return true; }
    if (t.id === 'src1688Sort') { src.detail.searchSort = t.value; return true; }
    if (t.id === 'srcUrlShortlist') { src.collect.urlShortlist = !!t.checked; return true; }
    return false;
  }

  let searchTimer = null;
  function handleInput(event) {
    if (!ctx) return false;
    const t = event.target;
    if (t.id === 'srcSearchQ') {
      src.filters.q = t.value;
      if (searchTimer) clearTimeout(searchTimer);
      searchTimer = setTimeout(() => loadCandidates(true, { silent: true }), 280);
      return true;
    }
    if (t.id === 'srcPriceMin') { src.filters.priceMin = t.value; return true; }
    if (t.id === 'srcPriceMax') { src.filters.priceMax = t.value; return true; }
    if (t.id === 'srcRankMax') { src.filters.rankMax = t.value; return true; }
    if (t.id === 'srcHitMin') { src.filters.hitMin = t.value; return true; }
    if (t.id === 'srcSalesMin') { src.filters.salesMin = t.value; return true; }
    if (t.id === 'srcOrdersMin') { src.filters.ordersMin = t.value; return true; }
    if (t.id === 'srcRateMin') { src.filters.rateMin = t.value; return true; }

    if (t.id === 'srcCatFilter') {
      src.collect.catFilter = t.value;
      ctx.renderModal();
      const inp = ctx.$('#srcCatFilter');
      if (inp) { inp.focus(); inp.setSelectionRange?.(inp.value.length, inp.value.length); }
      return true;
    }
    if (t.id === 'srcCollectPages') { src.collect.pages = t.value; return true; }
    if (t.id === 'srcCollectTaskId') { src.collect.taskId = t.value; return true; }
    if (t.id === 'srcWordCatId') { src.collect.wordCategoryId = t.value; return true; }
    if (t.id === 'srcManualWords') { src.collect.manualWords = t.value; return true; }
    if (t.id === 'srcUrlLines') { src.collect.rawUrls = t.value; return true; }
    if (t.id === 'srcUrlTaskId') { src.collect.urlTaskId = t.value; return true; }
    if (t.id === 'srcUrlNote') { src.collect.urlNote = t.value; return true; }
    if (t.id === 'src1688Query') { src.detail.searchQuery = t.value; return true; }
    if (t.id === 'src1688ImageUrl') { src.detail.searchImageUrl = t.value; return true; }

    if (t.classList.contains('src-price-calc')) {
      const p = src.detail.pricing;
      if (t.id === 'srcPRetail') p.retailYuan = t.value;
      else if (t.id === 'srcPTargetMargin') p.targetMarginPct = t.value;
      else if (t.id === 'srcPFulShip') p.fulfillmentShippingYuan = t.value;
      else if (t.id === 'srcPComm') p.commissionPct = t.value;
      else if (t.id === 'srcPReturn') p.returnLossPct = t.value;
      else if (t.id === 'srcPAd') p.adPct = t.value;
      ctx.renderModal();
      const focusEl = ctx.$(`#${t.id}`);
      if (focusEl) { focusEl.focus(); }
      return true;
    }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    const id = event.target?.id;
    if (id === 'srcManualQuoteForm') {
      event.preventDefault();
      const cand = src.detail.data?.candidate;
      if (!cand) return true;
      const name = String(ctx.$('#srcQName')?.value || '').trim();
      const unitYuan = parseFloat(ctx.$('#srcQPrice')?.value || '0');
      const shipYuan = parseFloat(ctx.$('#srcQShip')?.value || '0');
      const moq = parseInt(ctx.$('#srcQMoq')?.value || '1', 10) || 1;
      const matchType = ctx.$('#srcQMatch')?.value || 'exact';
      const addr = String(ctx.$('#srcQAddr')?.value || '').trim() || null;
      const scoreRaw = parseFloat(ctx.$('#srcQScore')?.value || '');
      const url = String(ctx.$('#srcQUrl')?.value || '').trim() || null;
      if (!name || !(unitYuan > 0)) {
        ctx.toast('请填写供应商名称和大于 0 的采购单价', 'error');
        return true;
      }
      ctx.apiRequest('POST', `/api/business/selection-candidates/${cand.id}/suppliers`, {
        providerCode: src.detail.supplierProvider || 'manual_factory',
        supplierName: name,
        offerUrl: url,
        unitPriceCents: Math.round(unitYuan * 100),
        shippingFeeCents: Math.max(0, Math.round((Number.isFinite(shipYuan) ? shipYuan : 0) * 100)),
        moq,
        factoryScore: Number.isFinite(scoreRaw) ? scoreRaw : null,
        dispatchAddress: addr,
        matchType,
      }).then(async (res) => {
        if (!res.ok) return ctx.toast(`保存报价失败：${res.error}`, 'error');
        ctx.toast('已保存供应商报价');
        src.detail.manualOpen = false;
        await Promise.all([openDetailModal(cand.id, 'suppliers'), loadCandidates(true, { silent: true })]);
        refreshViewParts();
      });
      return true;
    }

    if (id === 'srcMarketPriceForm') {
      event.preventDefault();
      const cand = src.detail.data?.candidate;
      if (!cand) return true;
      const saleYuan = parseFloat(ctx.$('#srcMktPrice')?.value || '0');
      const origYuan = parseFloat(ctx.$('#srcMktOrigPrice')?.value || '0');
      if (!(saleYuan > 0)) {
        ctx.toast('请输入大于 0 的平台在售价', 'error');
        return true;
      }
      ctx.apiRequest('POST', `/api/business/selection-candidates/${cand.id}/market-prices`, {
        platformCode: ctx.$('#srcMktPlatform')?.value || 'douyin',
        salePriceCents: Math.round(saleYuan * 100),
        originalPriceCents: Number.isFinite(origYuan) && origYuan > 0 ? Math.round(origYuan * 100) : 0,
        monthlySalesText: String(ctx.$('#srcMktSales')?.value || '').trim() || null,
        shopName: String(ctx.$('#srcMktShop')?.value || '').trim() || null,
        productUrl: String(ctx.$('#srcMktUrl')?.value || '').trim() || null,
        sourceType: 'manual',
      }).then(async (res) => {
        if (!res.ok) return ctx.toast(`添加比价记录失败：${res.error}`, 'error');
        ctx.toast('已添加全网参考销售价');
        await Promise.all([openDetailModal(cand.id, 'pricing'), loadCandidates(true, { silent: true })]);
        refreshViewParts();
      });
      return true;
    }

    return false;
  }

  window.SourcingUI = {
    init,
    reset,
    renderSourcingPage,
    renderModal,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
    computePricingModel,
  };
})();
