'use strict';

(function () {
  let ctx = null;

  const STATUS_LABELS = {
    draft: { label: '草稿箱 (draft)', cls: 'is-accent' },
    pending: { label: '待同步 (pending)', cls: 'is-muted' },
    auditing: { label: '审核中 (auditing)', cls: 'is-warn' },
    online: { label: '已上架 (online)', cls: 'is-ok' },
    rejected: { label: '审核驳回 (rejected)', cls: 'is-danger' },
  };

  const st = {
    resetEpoch: 0,
    allSeq: 0,
    listingsSeq: 0,
    searchTimer: null,
    loading: false,
    error: '',
    rows: [],
    summary: { total: 0, draftCount: 0, pendingCount: 0, auditingCount: 0, onlineCount: 0, rejectedCount: 0 },
    shops: [],
    projects: [],
    filterShopId: 'all',
    filterStatus: 'all',
    filterKeyword: '',
    submitting: false,
    syncingId: '',
    advancedOpen: false,
    form: {
      projectId: '',
      shopId: '',
      listingMode: '0',
      autoMatch: true,
      title: '',
      shortTitle: '',
      desc: '',
      salePriceYuan: '',
      stock: '',
      catsText: '',
      expressTemplateId: '',
      afterSaleAddressId: '',
      brandId: '2100000000',
    },
  };

  function init(shared) {
    ctx = shared;
  }

  function reset() {
    st.resetEpoch += 1;
    if (st.searchTimer) {
      clearTimeout(st.searchTimer);
      st.searchTimer = null;
    }
    st.loading = false;
    st.error = '';
    st.rows = [];
    st.summary = { total: 0, draftCount: 0, pendingCount: 0, auditingCount: 0, onlineCount: 0, rejectedCount: 0 };
    st.shops = [];
    st.projects = [];
    st.filterShopId = 'all';
    st.filterStatus = 'all';
    st.filterKeyword = '';
    st.submitting = false;
    st.syncingId = '';
    st.advancedOpen = false;
    st.form = {
      projectId: '',
      shopId: '',
      listingMode: '0',
      autoMatch: true,
      title: '',
      shortTitle: '',
      desc: '',
      salePriceYuan: '',
      stock: '',
      catsText: '',
      expressTemplateId: '',
      afterSaleAddressId: '',
      brandId: '2100000000',
    };
  }

  function normalizeListRows(data) {
    if (Array.isArray(data)) return data;
    return Array.isArray(data?.rows) ? data.rows : [];
  }

  function computeSummary(rows, serverSummary) {
    if (serverSummary && typeof serverSummary === 'object') return serverSummary;
    return {
      total: rows.length,
      draftCount: rows.filter((r) => r.channelStatus === 'draft').length,
      pendingCount: rows.filter((r) => r.channelStatus === 'pending').length,
      auditingCount: rows.filter((r) => r.channelStatus === 'auditing').length,
      onlineCount: rows.filter((r) => r.channelStatus === 'online').length,
      rejectedCount: rows.filter((r) => r.channelStatus === 'rejected').length,
    };
  }

  function pickDefaultShopId(shops) {
    if (!shops.length) return '';
    const scope = ctx?.state?.settings?.other?.storeScope || '';
    if (scope && scope !== '__all__') {
      const fromScope = shops.find((s) => s.shopId === scope || s.shopName === scope || s.id === scope || s.name === scope);
      if (fromScope) return fromScope.shopId || fromScope.id;
    }
    const jianju = shops.find((s) => (s.shopId || s.id) === 'wx_jjlp' || (s.shopName || s.name) === '简居良品店');
    if (jianju) return jianju.shopId || jianju.id;
    return shops[0].shopId || shops[0].id || '';
  }

  function pickDefaultProjectId(projects) {
    if (!projects.length) return '';
    const preferred = ctx?.state?.listingSelectedProjectId || st.form.projectId;
    if (preferred) {
      const hit = projects.find((p) => String(p.id) === String(preferred) || String(p.projectNo) === String(preferred));
      if (hit) return String(hit.id);
    }
    return String(projects[0].id);
  }

  function buildListingQuery() {
    const qp = new URLSearchParams();
    if (st.filterShopId && st.filterShopId !== 'all') qp.set('shopId', st.filterShopId);
    if (st.filterStatus && st.filterStatus !== 'all') qp.set('status', st.filterStatus);
    if (st.filterKeyword.trim()) qp.set('keyword', st.filterKeyword.trim());
    return qp.toString() ? `?${qp.toString()}` : '';
  }

  async function loadAll() {
    if (!ctx) return { ok: false, aborted: true };
    const epoch = st.resetEpoch;
    const seq = ++st.allSeq;
    const lseq = ++st.listingsSeq;
    st.loading = true;
    st.error = '';

    const qs = buildListingQuery();

    const [listingsRes, shopsRes, projectsRes] = await Promise.all([
      ctx.apiRequest('GET', `/api/business/listings${qs}`),
      ctx.apiRequest('GET', '/api/business/shops'),
      ctx.apiRequest('GET', '/api/business/studio/projects'),
    ]);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.loading = false;
      return { ok: false, aborted: true };
    }
    if (seq !== st.allSeq) {
      return { ok: false, aborted: true };
    }
    st.loading = false;

    if (lseq === st.listingsSeq) {
      if (!listingsRes.ok) {
        st.error = listingsRes.error || '加载上架记录失败';
        ctx.toast(st.error, 'error');
      } else {
        st.rows = normalizeListRows(listingsRes.data);
        st.summary = computeSummary(st.rows, listingsRes.data?.summary);
      }
    }

    if (shopsRes.ok) {
      st.shops = Array.isArray(shopsRes.data?.rows) ? shopsRes.data.rows : (Array.isArray(shopsRes.data) ? shopsRes.data : []);
      if (!st.form.shopId || !st.shops.some((s) => (s.shopId || s.id) === st.form.shopId)) {
        st.form.shopId = pickDefaultShopId(st.shops);
      }
    }

    if (projectsRes.ok) {
      st.projects = normalizeListRows(projectsRes.data);
      if (!st.form.projectId && st.projects.length) {
        st.form.projectId = pickDefaultProjectId(st.projects);
      }
    }
    return { ok: true, aborted: false };
  }

  async function loadListingsOnly() {
    if (!ctx) return { ok: false, aborted: true };
    const epoch = st.resetEpoch;
    const lseq = ++st.listingsSeq;
    st.loading = true;
    st.error = '';

    const res = await ctx.apiRequest('GET', `/api/business/listings${buildListingQuery()}`);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.loading = false;
      return { ok: false, aborted: true };
    }
    if (lseq !== st.listingsSeq) {
      return { ok: false, aborted: true };
    }
    st.loading = false;

    if (!res.ok) {
      st.error = res.error || '加载上架记录失败';
      ctx.toast(st.error, 'error');
      return { ok: false, aborted: false };
    }
    st.rows = normalizeListRows(res.data);
    st.summary = computeSummary(st.rows, res.data?.summary);
    return { ok: true, aborted: false };
  }

  async function openProject(projectId) {
    if (!ctx) return;
    if (projectId) {
      st.form.projectId = String(projectId);
      if (ctx.state) ctx.state.listingSelectedProjectId = projectId;
    }
    if (ctx.state.view !== 'listing') {
      ctx.showView('listing');
      return;
    }
    await renderListingPage();
  }

  function formatDateTime(val) {
    if (!val) return '—';
    const d = new Date(val);
    if (Number.isNaN(d.getTime())) return String(val);
    return d.toLocaleString('zh-CN', { hour12: false });
  }

  function formatPriceYuan(yuan) {
    const n = Number(yuan);
    if (!Number.isFinite(n) || n <= 0) return '—';
    return '¥' + n.toFixed(2);
  }

  function renderKpiHTML() {
    const s = st.summary || {};
    const cards = [
      { label: '上架记录总计', value: s.total ?? st.rows.length, tone: '' },
      { label: '草稿箱 (draft)', value: s.draftCount ?? 0, tone: 'is-accent' },
      { label: '审核中 / 待同步', value: (s.auditingCount ?? 0) + (s.pendingCount ?? 0), tone: 'is-warn' },
      { label: '已正式上架', value: s.onlineCount ?? 0, tone: 'is-ok' },
      { label: '驳回待修改', value: s.rejectedCount ?? 0, tone: 'is-danger' },
    ];
    return `<div class="listing-kpi-grid">
      ${cards.map((c) => `<div class="src-kpi-card ${c.tone}">
        <div class="src-kpi-label">${ctx.esc(c.label)}</div>
        <div class="src-kpi-val">${ctx.esc(c.value)}</div>
      </div>`).join('')}
    </div>`;
  }

  function renderDraftFormHTML() {
    const f = st.form;
    const selectedShop = st.shops.find((s) => (s.shopId || s.id) === f.shopId) || null;
    return `<section class="config-card listing-form-card">
      <header class="card-head">
        <div>
          <h2>创建微信小店草稿箱商品</h2>
          <span class="card-note">默认推送至目标店铺「草稿箱」（listing=0），自动上传本地素材至微信 CDN 并匹配类目/运费/售后地址</span>
        </div>
        <button type="button" class="btn small ghost" data-action="toggle-listing-advanced">${st.advancedOpen ? '收起高级参数' : '展开高级覆盖参数'}</button>
      </header>
      <form id="listingDraftForm" data-listing="0" novalidate>
        <div class="listing-form-grid">
          <div class="field">
            <label for="listingProjectIdInput">工坊商品项目 *</label>
            <select id="listingProjectIdInput" class="text-input">
              <option value=""${!f.projectId ? ' selected' : ''}>-- 请选择商品项目 --</option>
              ${st.projects.map((p) => `<option value="${ctx.esc(p.id)}"${String(f.projectId) === String(p.id) ? ' selected' : ''}>${ctx.esc(p.projectNo || `#${p.id}`)} · ${ctx.esc(p.title)}</option>`).join('')}
            </select>
          </div>
          <div class="field">
            <label for="listingShopIdInput">目标店铺 *</label>
            <select id="listingShopIdInput" class="text-input">
              <option value=""${!f.shopId ? ' selected' : ''}>-- 请选择目标店铺 --</option>
              ${st.shops.map((s) => {
                const sid = s.shopId || s.id;
                const sname = s.shopName || s.name;
                return `<option value="${ctx.esc(sid)}"${f.shopId === sid ? ' selected' : ''}>${ctx.esc(sname)} (${ctx.esc(s.platform || '微信小店')})</option>`;
              }).join('')}
            </select>
            ${selectedShop ? `<div class="field-hint">AppID：<code>${ctx.esc(selectedShop.appIdMasked || '已配置')}</code> · ${ctx.esc(selectedShop.auth || '授权正常')}</div>` : ''}
          </div>
          <div class="field">
            <label for="listingModeInput">上架模式</label>
            <select id="listingModeInput" class="text-input" data-listing="0">
              <option value="0"${f.listingMode === '0' ? ' selected' : ''}>微信小店草稿箱 (listing=0)</option>
            </select>
          </div>
        </div>

        <label class="modal-check listing-automatch-row">
          <input type="checkbox" id="listingAutoMatchChk" ${f.autoMatch ? 'checked' : ''}>
          <span>开启智能匹配（autoMatch=true：未填类目、运费模板、售后地址与品牌时自动匹配并应用安全默认值）</span>
        </label>

        <div id="listingAdvancedBox" class="listing-advanced-box" ${st.advancedOpen ? '' : 'hidden'}>
          <div class="listing-adv-grid">
            <div class="field">
              <label for="listingTitleInput">覆盖商品标题（可选，≤120字）</label>
              <input id="listingTitleInput" class="text-input" value="${ctx.esc(f.title)}" maxlength="120" placeholder="留空默认使用工坊项目标题">
            </div>
            <div class="field">
              <label for="listingShortTitleInput">商品短标题（可选，≤20字）</label>
              <input id="listingShortTitleInput" class="text-input" value="${ctx.esc(f.shortTitle)}" maxlength="20" placeholder="留空自动截取">
            </div>
            <div class="field">
              <label for="listingPriceYuanInput">覆盖售价（元，可选）</label>
              <input id="listingPriceYuanInput" type="number" step="0.01" min="0" class="text-input" value="${ctx.esc(f.salePriceYuan)}" placeholder="留空使用项目建议售价">
            </div>
            <div class="field">
              <label for="listingStockInput">覆盖库存（可选）</label>
              <input id="listingStockInput" type="number" min="0" class="text-input" value="${ctx.esc(f.stock)}" placeholder="留空使用 SKU 库存">
            </div>
            <div class="field">
              <label for="listingExpressIdInput">运费模板 ID（可选）</label>
              <input id="listingExpressIdInput" class="text-input mono" value="${ctx.esc(f.expressTemplateId)}" placeholder="留空自动匹配店铺首个运费模板">
            </div>
            <div class="field">
              <label for="listingAfterSaleIdInput">售后地址 ID（可选）</label>
              <input id="listingAfterSaleIdInput" class="text-input mono" value="${ctx.esc(f.afterSaleAddressId)}" placeholder="留空自动匹配默认售后地址">
            </div>
            <div class="field">
              <label for="listingBrandIdInput">品牌 ID（可选，无品牌默认 2100000000）</label>
              <input id="listingBrandIdInput" class="text-input mono" value="${ctx.esc(f.brandId)}" placeholder="2100000000">
            </div>
            <div class="field">
              <label for="listingCatsInput">类目 JSON 数组（可选）</label>
              <input id="listingCatsInput" class="text-input mono" value="${ctx.esc(f.catsText)}" placeholder='如 [{"cat_id":"..."}]'>
            </div>
          </div>
          <div class="field">
            <label for="listingDescInput">商品补充描述（可选）</label>
            <input id="listingDescInput" class="text-input" value="${ctx.esc(f.desc)}" placeholder="用于详情说明">
          </div>
        </div>

        <div class="listing-form-foot">
          <button type="submit" class="btn primary small" id="listingSubmitDraftBtn" ${st.submitting ? 'disabled' : ''}>
            ${st.submitting ? '<span class="spinner"></span>正在上传素材并写入草稿箱…' : '推送至微信小店草稿箱'}
          </button>
        </div>
      </form>
    </section>`;
  }

  function renderRowsHTML() {
    if (st.error && !st.rows.length) {
      return `<div class="config-card">
        <div class="mcp-alert">${ctx.esc(st.error)}</div>
        <div class="stores-empty-actions"><button type="button" class="btn primary small" data-action="reload-listings">重试加载</button></div>
      </div>`;
    }
    if (!st.rows.length) {
      return '<div class="config-card"><div class="empty-line" id="listingRows">暂无上架/草稿记录，请在上方选择工坊项目与「简居良品店」推送至草稿箱。</div></div>';
    }

    return `<section class="config-card">
      <header class="card-head">
        <h2>渠道上架与草稿列表（${st.rows.length}）</h2>
        <span class="card-note">点击「回查同步」可实时向微信小店查询草稿详情与审核状态</span>
      </header>
      <div class="users-table-wrap">
        <table class="users-table listing-table">
          <thead>
            <tr>
              <th>商品项目 / 渠道标题</th>
              <th>目标店铺</th>
              <th>微信商品 ID / 类目</th>
              <th>状态</th>
              <th>渠道售价</th>
              <th>审核与同步时间</th>
              <th>操作</th>
            </tr>
          </thead>
          <tbody id="listingRows">
            ${st.rows.map((row) => {
              const lid = row.id ?? row.listingId;
              const statusKey = String(row.channelStatus || 'draft').toLowerCase();
              const meta = STATUS_LABELS[statusKey] || { label: statusKey, cls: 'is-muted' };
              const isSyncing = String(st.syncingId) === String(lid);
              return `<tr class="listing-row" data-listing-id="${ctx.esc(lid)}">
                <td>
                  <div class="listing-title-main"><b>${ctx.esc(row.channelTitle || row.projectTitle || `项目 #${row.projectId}`)}</b></div>
                  <div class="src-tbl-sub mono">${ctx.esc(row.projectNo || `projectId=${row.projectId}`)}</div>
                </td>
                <td>
                  <div>${ctx.esc(row.shopName || row.shopId)}</div>
                  <div class="src-tbl-sub mono">${ctx.esc(row.appIdMasked || row.platform || 'weixin_shop')}</div>
                </td>
                <td>
                  <div class="listing-pid mono">${ctx.esc(row.onlineProductId || '待回写')}</div>
                  <div class="src-tbl-sub mono">类目 ${ctx.esc(row.channelCategoryId || '自动匹配')}</div>
                </td>
                <td>
                  <span class="mcp-status-pill listing-status ${meta.cls}">${ctx.esc(meta.label)}</span>
                  ${row.auditRejectReason ? `<div class="listing-reject-reason">${ctx.esc(row.auditRejectReason)}</div>` : ''}
                </td>
                <td><b>${ctx.esc(formatPriceYuan(row.onlinePrice))}</b></td>
                <td>
                  <div>同步：${ctx.esc(formatDateTime(row.lastSyncAt))}</div>
                  <div class="src-tbl-sub">发布：${ctx.esc(formatDateTime(row.publishedAt))}</div>
                </td>
                <td>
                  <button type="button" class="btn small" data-action="sync-listing" data-listing-id="${ctx.esc(lid)}" ${isSyncing ? 'disabled' : ''}>
                    ${isSyncing ? '<span class="spinner"></span>同步中…' : '回查同步'}
                  </button>
                </td>
              </tr>`;
            }).join('')}
          </tbody>
        </table>
      </div>
    </section>`;
  }

  function renderDOM() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'listing') return;
    const main = ctx.$('#appMain');
    if (!main) return;
    const activeEl = typeof document !== 'undefined' ? document.activeElement : null;
    const restoreSearch = activeEl && activeEl.id === 'listingSearchInput';
    const selStart = restoreSearch && typeof activeEl.selectionStart === 'number'
      ? activeEl.selectionStart
      : st.filterKeyword.length;
    const selEnd = restoreSearch && typeof activeEl.selectionEnd === 'number'
      ? activeEl.selectionEnd
      : selStart;

    main.innerHTML = `<div class="wide-stage listing-stage" id="listingView">
      <div class="page-head">
        <div>
          <div class="eyebrow">WECHAT SHOP DRAFT BOX &amp; CHANNEL SYNC</div>
          <h1>多平台上架</h1>
          <p>一键将工坊商品与本地生成素材上传至微信小店 CDN 并写入草稿箱（listing=0），支持在线状态回查同步</p>
        </div>
        <div class="ag-inline-actions">
          <button type="button" class="btn small" data-action="reload-listings" ${st.loading ? 'disabled' : ''}>
            ${ctx.icon('refresh')}<span>${st.loading ? '刷新中…' : '刷新上架列表'}</span>
          </button>
        </div>
      </div>

      <div id="listingKpiWrap">${renderKpiHTML()}</div>
      ${renderDraftFormHTML()}

      <section class="listing-toolbar">
        <input id="listingSearchInput" type="search" class="text-input listing-search" value="${ctx.esc(st.filterKeyword)}" placeholder="搜索商品标题、渠道商品 ID 或项目编号…">
        <select id="listingFilterShop" class="mini-select">
          <option value="all"${st.filterShopId === 'all' ? ' selected' : ''}>全部店铺</option>
          ${st.shops.map((s) => {
            const sid = s.shopId || s.id;
            return `<option value="${ctx.esc(sid)}"${st.filterShopId === sid ? ' selected' : ''}>${ctx.esc(s.shopName || s.name)}</option>`;
          }).join('')}
        </select>
        <select id="listingFilterStatus" class="mini-select">
          <option value="all"${st.filterStatus === 'all' ? ' selected' : ''}>全部状态</option>
          <option value="draft"${st.filterStatus === 'draft' ? ' selected' : ''}>草稿箱 (draft)</option>
          <option value="pending"${st.filterStatus === 'pending' ? ' selected' : ''}>待同步 (pending)</option>
          <option value="auditing"${st.filterStatus === 'auditing' ? ' selected' : ''}>审核中 (auditing)</option>
          <option value="online"${st.filterStatus === 'online' ? ' selected' : ''}>已上架 (online)</option>
          <option value="rejected"${st.filterStatus === 'rejected' ? ' selected' : ''}>审核驳回 (rejected)</option>
        </select>
      </section>

      <div id="listingRowsWrap">${renderRowsHTML()}</div>
    </div>`;

    if (restoreSearch) {
      const inp = ctx.$('#listingSearchInput');
      if (inp) {
        inp.focus?.();
        if (typeof inp.setSelectionRange === 'function') {
          inp.setSelectionRange(selStart, selEnd);
        }
      }
    }
  }

  function scheduleListingSearch() {
    if (st.searchTimer) {
      clearTimeout(st.searchTimer);
      st.searchTimer = null;
    }
    const epoch = st.resetEpoch;
    st.searchTimer = setTimeout(() => {
      st.searchTimer = null;
      if (epoch !== st.resetEpoch || !ctx?.state?.user || ctx.state.view !== 'listing') return;
      refreshListingsByFilter();
    }, 250);
  }

  async function refreshListingsByFilter() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'listing') return;
    const epoch = st.resetEpoch;
    const res = await loadListingsOnly();
    if (!res || res.aborted || epoch !== st.resetEpoch || !ctx.state?.user || ctx.state.view !== 'listing') return;
    const kpiWrap = ctx.$('#listingKpiWrap');
    const rowsWrap = ctx.$('#listingRowsWrap');
    if (kpiWrap && rowsWrap) {
      kpiWrap.innerHTML = renderKpiHTML();
      rowsWrap.innerHTML = renderRowsHTML();
      return;
    }
    renderDOM();
  }

  async function renderListingPage() {
    if (!ctx) return;
    const epoch = st.resetEpoch;
    const main = ctx.$('#appMain');
    if (ctx.state.view === 'listing' && main && !ctx.$('#listingView')) {
      main.innerHTML = '<div class="wide-stage"><div class="empty-line"><span class="spinner"></span>正在加载上架草稿箱与店铺列表…</div></div>';
    }
    const res = await loadAll();
    if (!res || res.aborted || epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'listing') {
      renderDOM();
    }
  }

  async function submitDraftForm(event) {
    event.preventDefault();
    if (st.submitting) return;

    const projectIdVal = String(ctx.$('#listingProjectIdInput')?.value ?? st.form.projectId ?? '').trim();
    const shopIdVal = String(ctx.$('#listingShopIdInput')?.value ?? st.form.shopId ?? '').trim();
    const titleVal = String(ctx.$('#listingTitleInput')?.value ?? st.form.title ?? '').trim();
    const shortTitleVal = String(ctx.$('#listingShortTitleInput')?.value ?? st.form.shortTitle ?? '').trim();
    const descVal = String(ctx.$('#listingDescInput')?.value ?? st.form.desc ?? '').trim();
    const priceYuanRaw = String(ctx.$('#listingPriceYuanInput')?.value ?? st.form.salePriceYuan ?? '').trim();
    const stockRaw = String(ctx.$('#listingStockInput')?.value ?? st.form.stock ?? '').trim();
    const expressId = String(ctx.$('#listingExpressIdInput')?.value ?? st.form.expressTemplateId ?? '').trim();
    const afterSaleId = String(ctx.$('#listingAfterSaleIdInput')?.value ?? st.form.afterSaleAddressId ?? '').trim();
    const brandId = String(ctx.$('#listingBrandIdInput')?.value ?? st.form.brandId ?? '').trim();
    const catsText = String(ctx.$('#listingCatsInput')?.value ?? st.form.catsText ?? '').trim();
    const autoMatchEl = ctx.$('#listingAutoMatchChk');
    const autoMatch = autoMatchEl ? Boolean(autoMatchEl.checked) : Boolean(st.form.autoMatch);

    if (!projectIdVal) {
      ctx.toast('请选择要推送至草稿箱的工坊商品项目', 'error');
      return;
    }
    if (!shopIdVal) {
      ctx.toast('请选择目标店铺', 'error');
      return;
    }
    if (titleVal.length > 120) {
      ctx.toast('商品标题不能超过 120 个字符', 'error');
      return;
    }
    if (shortTitleVal.length > 20) {
      ctx.toast('商品短标题不能超过 20 个字符', 'error');
      return;
    }

    const body = {
      projectId: /^\d+$/.test(projectIdVal) ? Number(projectIdVal) : projectIdVal,
      shopId: shopIdVal,
      listing: 0,
      autoList: false,
      autoMatch,
    };

    if (titleVal) body.title = titleVal;
    if (shortTitleVal) body.shortTitle = shortTitleVal;
    if (descVal) body.desc = descVal;
    if (expressId) body.expressTemplateId = expressId;
    if (afterSaleId) body.afterSaleAddressId = afterSaleId;
    if (brandId) body.brandId = brandId;

    if (priceYuanRaw) {
      const priceNum = Number(priceYuanRaw);
      if (!Number.isFinite(priceNum) || priceNum <= 0) {
        ctx.toast('覆盖售价必须大于 0', 'error');
        return;
      }
      body.salePriceCents = Math.round(priceNum * 100);
    }
    if (stockRaw) {
      const stockNum = Number(stockRaw);
      if (!Number.isFinite(stockNum) || stockNum < 0) {
        ctx.toast('覆盖库存不能为负数', 'error');
        return;
      }
      body.stock = Math.round(stockNum);
    }
    if (catsText) {
      try {
        const parsedCats = JSON.parse(catsText);
        if (!Array.isArray(parsedCats)) {
          ctx.toast('类目覆盖参数必须是 JSON 数组', 'error');
          return;
        }
        body.cats = parsedCats;
      } catch (_) {
        ctx.toast('类目 JSON 格式无效', 'error');
        return;
      }
    }

    const epoch = st.resetEpoch;
    st.submitting = true;
    renderDOM();

    const res = await ctx.apiRequest('POST', '/api/business/listings/draft', body);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.submitting = false;
      return;
    }
    st.submitting = false;

    if (!res.ok) {
      ctx.toast(`草稿创建失败：${res.error}`, 'error');
      if (ctx.state.view === 'listing') renderDOM();
      return;
    }

    const listing = res.data?.listing || res.data || {};
    const pid = listing.onlineProductId || '';
    ctx.toast(`已推送至微信小店草稿箱${pid ? `（product_id: ${pid}）` : ''}`);
    await loadAll();
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'listing') renderDOM();
  }

  async function syncListing(listingId) {
    if (!listingId || st.syncingId) return;
    const epoch = st.resetEpoch;
    st.syncingId = String(listingId);
    renderDOM();

    const res = await ctx.apiRequest('POST', `/api/business/listings/${encodeURIComponent(listingId)}/sync`, {});
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.syncingId = '';
      return;
    }
    st.syncingId = '';

    if (!res.ok) {
      ctx.toast(`回查同步失败：${res.error}`, 'error');
      if (ctx.state.view === 'listing') renderDOM();
      return;
    }

    const updated = res.data?.listing || res.data || {};
    ctx.toast(`状态已回查同步：${updated.channelStatus || 'draft'}（${updated.onlineProductId || ''}）`);
    await loadAll();
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'listing') renderDOM();
  }

  function handleClick(event) {
    if (!ctx || ctx.state.view !== 'listing') return false;
    const actionEl = event.target.closest('[data-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.action;

    if (action === 'reload-listings') {
      renderListingPage();
      return true;
    }
    if (action === 'toggle-listing-advanced') {
      st.advancedOpen = !st.advancedOpen;
      renderDOM();
      return true;
    }
    if (action === 'sync-listing') {
      syncListing(actionEl.dataset.listingId || '');
      return true;
    }
    return false;
  }

  function handleChange(event) {
    if (!ctx || ctx.state.view !== 'listing') return false;
    const t = event.target;
    if (t.id === 'listingProjectIdInput') {
      st.form.projectId = t.value;
      return true;
    }
    if (t.id === 'listingShopIdInput') {
      st.form.shopId = t.value;
      renderDOM();
      return true;
    }
    if (t.id === 'listingModeInput') {
      st.form.listingMode = t.value || '0';
      return true;
    }
    if (t.id === 'listingAutoMatchChk') {
      st.form.autoMatch = Boolean(t.checked);
      return true;
    }
    if (t.id === 'listingFilterShop') {
      st.filterShopId = t.value || 'all';
      refreshListingsByFilter();
      return true;
    }
    if (t.id === 'listingFilterStatus') {
      st.filterStatus = t.value || 'all';
      refreshListingsByFilter();
      return true;
    }
    return false;
  }

  function handleInput(event) {
    if (!ctx || ctx.state.view !== 'listing') return false;
    const t = event.target;
    if (t.id === 'listingProjectIdInput') { st.form.projectId = t.value; return true; }
    if (t.id === 'listingShopIdInput') { st.form.shopId = t.value; return true; }
    if (t.id === 'listingSearchInput') {
      st.filterKeyword = t.value;
      scheduleListingSearch();
      return true;
    }
    if (t.id === 'listingTitleInput') { st.form.title = t.value; return true; }
    if (t.id === 'listingShortTitleInput') { st.form.shortTitle = t.value; return true; }
    if (t.id === 'listingDescInput') { st.form.desc = t.value; return true; }
    if (t.id === 'listingPriceYuanInput') { st.form.salePriceYuan = t.value; return true; }
    if (t.id === 'listingStockInput') { st.form.stock = t.value; return true; }
    if (t.id === 'listingExpressIdInput') { st.form.expressTemplateId = t.value; return true; }
    if (t.id === 'listingAfterSaleIdInput') { st.form.afterSaleAddressId = t.value; return true; }
    if (t.id === 'listingBrandIdInput') { st.form.brandId = t.value; return true; }
    if (t.id === 'listingCatsInput') { st.form.catsText = t.value; return true; }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    if (event.target?.id === 'listingDraftForm') {
      submitDraftForm(event);
      return true;
    }
    return false;
  }

  window.ListingUI = {
    init,
    reset,
    renderListingPage,
    openProject,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
  };
})();
