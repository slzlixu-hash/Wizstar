'use strict';

(function () {
  let ctx = null;

  const PLATFORM_OPTIONS = [
    { value: 'weixin_shop', label: '微信小店' },
    { value: 'douyin', label: '抖音电商' },
    { value: 'pinduoduo', label: '拼多多' },
    { value: 'taobao', label: '淘宝' },
    { value: 'jd', label: '京东' },
  ];

  const st = {
    resetEpoch: 0,
    loadSeq: 0,
    loading: false,
    loaded: false,
    error: '',
    stats: [],
    rows: [],
    keyword: '',
    platformFilter: 'all',
    busyShopId: '',
    verifyingShopId: '',
    submitting: false,
    editShopId: '',
    formOpen: true,
    form: {
      shopId: '',
      shopName: '',
      platform: 'weixin_shop',
      appId: '',
      appIdMasked: '',
      appSecret: '',
      dailyListingLimit: '30',
      dsrScore: '4.80',
      browserEnvId: '',
      settingsText: '',
      originalHadSettings: false,
    },
  };

  function init(shared) {
    ctx = shared;
  }

  function reset() {
    st.resetEpoch += 1;
    st.loading = false;
    st.loaded = false;
    st.error = '';
    st.stats = [];
    st.rows = [];
    st.keyword = '';
    st.platformFilter = 'all';
    st.busyShopId = '';
    st.verifyingShopId = '';
    st.submitting = false;
    clearForm();
  }

  function clearForm() {
    st.editShopId = '';
    st.form = {
      shopId: '',
      shopName: '',
      platform: 'weixin_shop',
      appId: '',
      appIdMasked: '',
      appSecret: '',
      dailyListingLimit: '30',
      dsrScore: '4.80',
      browserEnvId: '',
      settingsText: '',
      originalHadSettings: false,
    };
  }

  function authBadgeMeta(row) {
    const raw = String(row.authStatus || row.rawAuth || 'valid').toLowerCase();
    if (raw === 'expired') {
      return { label: row.auth || '已过期', cls: 'is-danger', code: 'expired' };
    }
    if (raw === 'expiring') {
      return { label: row.auth || '即将到期', cls: 'is-warn', code: 'expiring' };
    }
    return { label: row.auth || '授权正常', cls: 'is-ok', code: 'valid' };
  }

  function formatDateTime(value) {
    if (!value) return '暂未同步';
    const d = new Date(value);
    if (Number.isNaN(d.getTime())) return String(value);
    return d.toLocaleString('zh-CN', { hour12: false });
  }

  function formatSettingsPreview(settings) {
    if (!settings || typeof settings !== 'object') return '默认配置';
    try {
      const str = JSON.stringify(settings);
      return str.length > 68 ? str.slice(0, 65) + '…' : str;
    } catch (_) {
      return '已配置';
    }
  }

  async function loadStores(force = false) {
    if (!ctx) return;
    if (st.loading && !force) return;
    const epoch = st.resetEpoch;
    const seq = ++st.loadSeq;
    st.loading = true;
    st.error = '';

    const res = await ctx.apiRequest('GET', '/api/business/shops');
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.loading = false;
      return;
    }
    if (seq !== st.loadSeq) return;
    st.loading = false;

    if (!res.ok) {
      st.error = res.error || '加载店铺列表失败';
      ctx.toast(st.error, 'error');
      return;
    }

    const payload = res.data || {};
    st.stats = Array.isArray(payload.stats) ? payload.stats : [];
    st.rows = Array.isArray(payload.rows) ? payload.rows : [];
    st.loaded = true;
  }

  function filteredRows() {
    const kw = st.keyword.trim().toLowerCase();
    const pf = st.platformFilter;
    return st.rows.filter((row) => {
      const rawPf = String(row.rawPlatform || row.platform || '').toLowerCase();
      if (pf !== 'all' && rawPf !== pf) return false;
      if (!kw) return true;
      return (
        String(row.shopName || row.name || '').toLowerCase().includes(kw) ||
        String(row.shopId || row.id || '').toLowerCase().includes(kw) ||
        String(row.platform || '').toLowerCase().includes(kw)
      );
    });
  }

  function renderStatsHTML() {
    const total = st.rows.length;
    const validCount = st.rows.filter((r) => (r.authStatus || r.rawAuth) === 'valid').length;
    const expiredCount = st.rows.filter((r) => (r.authStatus || r.rawAuth) === 'expired').length;
    const stats = st.stats.length
      ? st.stats
      : [
          { label: '已绑定店铺', value: String(total), unit: '家' },
          { label: '授权正常', value: String(validCount), unit: '家' },
          { label: '今日 GMV', value: '¥0.00', unit: '' },
          { label: '异常/过期', value: String(expiredCount), unit: '家' },
        ];
    return `<div class="stores-kpi-grid">
      ${stats.map((item) => `<div class="src-kpi-card">
        <div class="src-kpi-label">${ctx.esc(item.label)}</div>
        <div class="src-kpi-val">${ctx.esc(item.value)}${item.unit ? `<small class="stores-kpi-unit">${ctx.esc(item.unit)}</small>` : ''}</div>
      </div>`).join('')}
    </div>`;
  }

  function renderFormHTML() {
    const isEdit = Boolean(st.editShopId);
    const f = st.form;
    return `<section class="config-card stores-form-card">
      <header class="card-head">
        <div>
          <h2>${isEdit ? `编辑店铺 · ${ctx.esc(st.editShopId)}` : '绑定新店铺'}</h2>
          <span class="card-note">AppSecret 使用 AES-256-GCM 加密存储，界面永不回显明文密钥</span>
        </div>
        ${isEdit ? '<button type="button" class="btn small ghost" data-action="cancel-edit-store">退出编辑</button>' : ''}
      </header>
      <form id="storeCreateForm" novalidate>
        <div class="stores-form-grid">
          <div class="field">
            <label for="storeNameInput">店铺名称 *</label>
            <input id="storeNameInput" class="text-input" value="${ctx.esc(f.shopName)}" placeholder="例如：简居良品店（1-64字）" maxlength="64" autocomplete="off">
          </div>
          <div class="field">
            <label for="storePlatformSelect">所属平台 *</label>
            <select id="storePlatformSelect" class="text-input">
              ${PLATFORM_OPTIONS.map((opt) => `<option value="${ctx.esc(opt.value)}"${f.platform === opt.value ? ' selected' : ''}>${ctx.esc(opt.label)}</option>`).join('')}
            </select>
          </div>
          <div class="field">
            <label for="storeShopIdInput">店铺 ID（可选）</label>
            <input id="storeShopIdInput" class="text-input mono ${isEdit ? 'readonly' : ''}" value="${ctx.esc(f.shopId)}" placeholder="留空自动生成，如 wx_jjlp" maxlength="64" ${isEdit ? 'readonly' : ''} autocomplete="off">
          </div>
          <div class="field">
            <label for="storeAppIdInput">${isEdit ? `AppID（留空保持 ${ctx.esc(f.appIdMasked || '已配置')}）` : 'AppID *'}</label>
            <input id="storeAppIdInput" class="text-input mono" value="${ctx.esc(f.appId)}" placeholder="${isEdit ? `留空保持 ${ctx.esc(f.appIdMasked || '原 AppID')}` : '输入平台 AppID（1-128字）'}" maxlength="128" autocomplete="off">
          </div>
          <div class="field">
            <label for="storeSecretInput">${isEdit ? 'AppSecret（留空保留原加密密钥）' : 'AppSecret *'}</label>
            <input id="storeSecretInput" type="password" class="text-input mono" value="" placeholder="${isEdit ? '留空表示不修改现有密钥' : '输入平台 AppSecret'}" autocomplete="new-password">
          </div>
          <div class="field">
            <label for="storeLimitInput">日上架限额（1-500）</label>
            <input id="storeLimitInput" type="number" min="1" max="500" class="text-input" value="${ctx.esc(f.dailyListingLimit)}">
          </div>
          <div class="field">
            <label for="storeDsrInput">店铺 DSR 评分（0-5）</label>
            <input id="storeDsrInput" type="number" min="0" max="5" step="0.01" class="text-input" value="${ctx.esc(f.dsrScore)}">
          </div>
          <div class="field">
            <label for="storeBrowserEnvInput">浏览器环境标识（可选）</label>
            <input id="storeBrowserEnvInput" class="text-input mono" value="${ctx.esc(f.browserEnvId)}" placeholder="如 ego-profile-main" maxlength="64" autocomplete="off">
          </div>
        </div>
        <div class="field stores-settings-field">
          <label for="storeSettingsInput">店铺扩展配置 JSON（可选）</label>
          <input id="storeSettingsInput" class="text-input mono" value="${ctx.esc(f.settingsText)}" placeholder='例如：{"defaultExpressTemplateId":"123","autoMatch":true}'>
        </div>
        <div class="stores-form-foot">
          <button type="submit" class="btn primary small" id="storeSubmitBtn" ${st.submitting ? 'disabled' : ''}>
            ${st.submitting ? '<span class="spinner"></span>保存中…' : (isEdit ? '保存店铺修改' : '确认绑定店铺')}
          </button>
          ${isEdit ? '<button type="button" class="btn small ghost" data-action="cancel-edit-store">取消</button>' : ''}
        </div>
      </form>
    </section>`;
  }

  function renderRowsHTML() {
    const list = filteredRows();
    if (st.error && !st.rows.length) {
      return `<div class="config-card">
        <div class="mcp-alert">${ctx.esc(st.error)}</div>
        <div class="stores-empty-actions"><button type="button" class="btn primary small" data-action="reload-stores">重试加载</button></div>
      </div>`;
    }
    if (!list.length) {
      return `<div class="config-card">
        <div class="empty-line" id="storesRows">${st.rows.length ? '当前搜索/筛选条件下暂无匹配店铺。' : '暂未绑定任何店铺，请使用上方表单绑定微信小店或其他平台店铺。'}</div>
      </div>`;
    }
    return `<section class="config-card">
      <header class="card-head">
        <div>
          <h2>已绑定店铺列表（${list.length}）</h2>
          <span class="card-note">支持实时接口连通性校验、限额调整与凭证安全轮换</span>
        </div>
      </header>
      <div class="users-table-wrap">
        <table class="users-table stores-table">
          <thead>
            <tr>
              <th>店铺名称 / ID</th>
              <th>平台</th>
              <th>凭证状态（脱敏）</th>
              <th>授权状态</th>
              <th>日限额 / DSR / GMV</th>
              <th>最近同步 / 配置</th>
              <th>操作</th>
            </tr>
          </thead>
          <tbody id="storesRows">
            ${list.map((row) => {
              const sid = row.shopId || row.id;
              const sname = row.shopName || row.name;
              const badge = authBadgeMeta(row);
              const isVerifying = st.verifyingShopId === sid;
              const isBusy = st.busyShopId === sid;
              const gmvText = row.gmv || (Number.isFinite(Number(row.todayGmv)) ? `¥${Number(row.todayGmv).toFixed(2)}` : '¥0.00');
              return `<tr class="store-row" data-shop-id="${ctx.esc(sid)}">
                <td>
                  <div class="stores-name-main"><b>${ctx.esc(sname)}</b></div>
                  <div class="src-tbl-sub mono">${ctx.esc(sid)}</div>
                </td>
                <td><span class="ag-meta-pill">${ctx.esc(row.platform || row.rawPlatform || '微信小店')}</span></td>
                <td>
                  <div class="mono stores-appid">${ctx.esc(row.appIdMasked || '未设置')}</div>
                  <div class="src-tbl-sub">${row.hasAppSecret ? 'AppSecret 已加密托管' : '缺少 AppSecret'}</div>
                </td>
                <td>
                  <span class="mcp-status-pill ${badge.cls}">${ctx.esc(badge.label)}</span>
                  <div class="src-tbl-sub mono">${ctx.esc(badge.code)}</div>
                </td>
                <td>
                  <div>限额 <b>${ctx.esc(row.dailyListingLimit ?? row.listingLimit ?? 30)}</b>/日 · DSR <b>${ctx.esc(row.dsrScore ?? row.dsr ?? '4.80')}</b></div>
                  <div class="src-tbl-sub">今日 GMV ${ctx.esc(gmvText)}</div>
                </td>
                <td>
                  <div>${ctx.esc(formatDateTime(row.lastSyncAt))}</div>
                  <div class="src-tbl-sub mono">${ctx.esc(formatSettingsPreview(row.settings))}</div>
                </td>
                <td>
                  <div class="ag-inline-actions">
                    <button type="button" class="btn small" data-action="verify-store" data-shop-id="${ctx.esc(sid)}" ${isVerifying || isBusy ? 'disabled' : ''}>
                      ${isVerifying ? '<span class="spinner"></span>校验中' : '校验连通'}
                    </button>
                    <button type="button" class="user-act-btn" data-action="edit-store" data-shop-id="${ctx.esc(sid)}" ${isBusy ? 'disabled' : ''}>编辑</button>
                    <button type="button" class="user-act-btn danger" data-action="delete-store" data-shop-id="${ctx.esc(sid)}" ${isBusy ? 'disabled' : ''}>删除</button>
                  </div>
                </td>
              </tr>`;
            }).join('')}
          </tbody>
        </table>
      </div>
    </section>`;
  }

  function renderDOM() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'stores') return;
    const main = ctx.$('#appMain');
    if (!main) return;
    const activeEl = typeof document !== 'undefined' ? document.activeElement : null;
    const restoreSearch = activeEl && activeEl.id === 'storesSearchInput';
    const selStart = restoreSearch && typeof activeEl.selectionStart === 'number'
      ? activeEl.selectionStart
      : st.keyword.length;
    const selEnd = restoreSearch && typeof activeEl.selectionEnd === 'number'
      ? activeEl.selectionEnd
      : selStart;

    main.innerHTML = `<div class="wide-stage stores-stage" id="storesView">
      <div class="page-head">
        <div>
          <div class="eyebrow">STORE CREDENTIALS &amp; AUTHORIZATION</div>
          <h1>店铺管理</h1>
          <p>管理多平台店铺绑定、加密 API 凭证、连通性校验与全局店铺作用域同步</p>
        </div>
        <div class="ag-inline-actions">
          <button type="button" class="btn small" data-action="reload-stores" ${st.loading ? 'disabled' : ''}>
            ${ctx.icon('refresh')}<span>${st.loading ? '刷新中…' : '刷新店铺'}</span>
          </button>
        </div>
      </div>

      ${renderStatsHTML()}

      <section class="stores-toolbar">
        <input id="storesSearchInput" type="search" class="text-input stores-search" value="${ctx.esc(st.keyword)}" placeholder="搜索店铺名称、ShopID 或平台…">
        <select id="storesPlatformFilter" class="mini-select">
          <option value="all"${st.platformFilter === 'all' ? ' selected' : ''}>全部平台</option>
          ${PLATFORM_OPTIONS.map((opt) => `<option value="${ctx.esc(opt.value)}"${st.platformFilter === opt.value ? ' selected' : ''}>${ctx.esc(opt.label)}</option>`).join('')}
        </select>
      </section>

      ${renderFormHTML()}
      <div id="storesListWrap">${renderRowsHTML()}</div>
    </div>`;

    if (restoreSearch) {
      const inp = ctx.$('#storesSearchInput');
      if (inp) {
        inp.focus?.();
        if (typeof inp.setSelectionRange === 'function') {
          inp.setSelectionRange(selStart, selEnd);
        }
      }
    }
  }

  function refreshRowsOnly() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'stores') return;
    const wrap = ctx.$('#storesListWrap');
    if (wrap) {
      wrap.innerHTML = renderRowsHTML();
      return;
    }
    renderDOM();
  }

  async function renderStoresPage() {
    if (!ctx) return;
    const epoch = st.resetEpoch;
    const main = ctx.$('#appMain');
    if (ctx.state.view === 'stores' && main && !ctx.$('#storesView')) {
      main.innerHTML = '<div class="wide-stage"><div class="empty-line"><span class="spinner"></span>正在加载店铺列表与授权状态…</div></div>';
    }
    await loadStores(true);
    if (epoch === st.resetEpoch && ctx.state?.user && ctx.state.view === 'stores') {
      renderDOM();
    }
  }

  function beginEditStore(shopId) {
    const row = st.rows.find((r) => (r.shopId || r.id) === shopId);
    if (!row) return;
    st.editShopId = shopId;
    st.form = {
      shopId: row.shopId || row.id || '',
      shopName: row.shopName || row.name || '',
      platform: row.rawPlatform || 'weixin_shop',
      appId: '',
      appIdMasked: row.appIdMasked || '',
      appSecret: '',
      dailyListingLimit: String(row.dailyListingLimit ?? row.listingLimit ?? 30),
      dsrScore: String(row.dsrScore ?? row.dsr ?? '4.80'),
      browserEnvId: row.browserEnvId || '',
      settingsText: row.settings && typeof row.settings === 'object' ? JSON.stringify(row.settings) : '',
      originalHadSettings: Boolean(row.settings && typeof row.settings === 'object'),
    };
    renderDOM();
    ctx.$('#storeNameInput')?.focus();
  }

  async function verifyStore(shopId) {
    if (!shopId || st.verifyingShopId) return;
    const epoch = st.resetEpoch;
    st.verifyingShopId = shopId;
    renderDOM();
    const res = await ctx.apiRequest('POST', `/api/business/shops/${encodeURIComponent(shopId)}/verify`, {});
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.verifyingShopId = '';
      return;
    }
    st.verifyingShopId = '';
    if (!res.ok) {
      ctx.toast(`连通性校验失败：${res.error}`, 'error');
      await loadStores(true);
      if (epoch !== st.resetEpoch || !ctx.state?.user) return;
      await ctx.refreshStoreScope?.();
      if (ctx.state.view === 'stores') renderDOM();
      return;
    }
    const online = res.data?.totalOnlineProducts ?? 0;
    ctx.toast(`店铺 ${shopId} 授权校验成功（在线商品 ${online} 个）`);
    await loadStores(true);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    await ctx.refreshStoreScope?.();
    if (ctx.state.view === 'stores') renderDOM();
  }

  async function deleteStore(shopId) {
    if (!shopId) return;
    if (typeof window.confirm === 'function' && !window.confirm(`确认解绑并删除店铺 ${shopId}？`)) {
      return;
    }
    const epoch = st.resetEpoch;
    st.busyShopId = shopId;
    renderDOM();
    const res = await ctx.apiRequest('DELETE', `/api/business/shops/${encodeURIComponent(shopId)}`);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.busyShopId = '';
      return;
    }
    st.busyShopId = '';
    if (!res.ok) {
      ctx.toast(`删除店铺失败：${res.error}`, 'error');
      if (ctx.state.view === 'stores') renderDOM();
      return;
    }
    if (st.editShopId === shopId) clearForm();
    ctx.toast(`已删除店铺 ${shopId}`);
    await loadStores(true);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    await ctx.refreshStoreScope?.();
    if (ctx.state.view === 'stores') renderDOM();
  }

  async function submitStoreForm(event) {
    event.preventDefault();
    if (st.submitting) return;

    const isEdit = Boolean(st.editShopId);
    const shopName = String(ctx.$('#storeNameInput')?.value ?? st.form.shopName ?? '').trim();
    const platform = String(ctx.$('#storePlatformSelect')?.value ?? st.form.platform ?? 'weixin_shop').trim() || 'weixin_shop';
    const shopId = String(ctx.$('#storeShopIdInput')?.value ?? st.form.shopId ?? '').trim();
    const appId = String(ctx.$('#storeAppIdInput')?.value ?? st.form.appId ?? '').trim();
    const appSecret = String(ctx.$('#storeSecretInput')?.value ?? st.form.appSecret ?? '').trim();
    const limitRaw = Number(ctx.$('#storeLimitInput')?.value ?? st.form.dailyListingLimit ?? 30);
    const dsrRaw = Number(ctx.$('#storeDsrInput')?.value ?? st.form.dsrScore ?? 4.8);
    const browserEnvId = String(ctx.$('#storeBrowserEnvInput')?.value ?? st.form.browserEnvId ?? '').trim();
    const settingsText = String(ctx.$('#storeSettingsInput')?.value ?? st.form.settingsText ?? '').trim();

    if (!shopName || shopName.length > 64) {
      ctx.toast('店铺名称不能为空且不能超过 64 个字符', 'error');
      return;
    }
    if (!isEdit && (!appId || appId.length > 128)) {
      ctx.toast('AppID 不能为空且不能超过 128 个字符', 'error');
      return;
    }
    if (isEdit && appId.length > 128) {
      ctx.toast('AppID 不能超过 128 个字符', 'error');
      return;
    }
    if (!isEdit && !appSecret) {
      ctx.toast('新建店铺必须填写 AppSecret', 'error');
      return;
    }
    if (!Number.isFinite(limitRaw) || limitRaw < 1 || limitRaw > 500) {
      ctx.toast('日上架限额须在 1 到 500 之间', 'error');
      return;
    }
    if (!Number.isFinite(dsrRaw) || dsrRaw < 0 || dsrRaw > 5) {
      ctx.toast('DSR 评分须在 0 到 5 之间', 'error');
      return;
    }

    let parsedSettings = undefined;
    if (settingsText) {
      try {
        parsedSettings = JSON.parse(settingsText);
        if (!parsedSettings || typeof parsedSettings !== 'object') {
          ctx.toast('店铺扩展配置必须是 JSON 对象或数组', 'error');
          return;
        }
      } catch (_) {
        ctx.toast('店铺扩展配置 JSON 格式无效', 'error');
        return;
      }
    }

    const payload = {
      shopName,
      platform,
      dailyListingLimit: Math.round(limitRaw),
      dsrScore: Number(dsrRaw.toFixed(2)),
    };
    if (!isEdit && shopId) payload.shopId = shopId;
    if (appId) payload.appId = appId;
    if (appSecret) payload.appSecret = appSecret;
    if (browserEnvId) payload.browserEnvId = browserEnvId;
    if (parsedSettings !== undefined) {
      payload.settings = parsedSettings;
    } else if (isEdit && !settingsText && st.form.originalHadSettings) {
      payload.settings = null;
      payload.settingsJson = '';
    }

    const epoch = st.resetEpoch;
    st.submitting = true;
    renderDOM();

    const method = isEdit ? 'PUT' : 'POST';
    const endpoint = isEdit ? `/api/business/shops/${encodeURIComponent(st.editShopId)}` : '/api/business/shops';
    const res = await ctx.apiRequest(method, endpoint, payload);

    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.submitting = false;
      return;
    }

    st.submitting = false;
    st.form.appSecret = '';
    const secretEl = ctx.$('#storeSecretInput');
    if (secretEl) secretEl.value = '';

    if (!res.ok) {
      ctx.toast(`${isEdit ? '更新店铺失败' : '绑定店铺失败'}：${res.error}`, 'error');
      if (ctx.state.view === 'stores') renderDOM();
      return;
    }

    ctx.toast(isEdit ? `已更新店铺 ${shopName}` : `已成功绑定店铺 ${shopName}`);
    clearForm();
    await loadStores(true);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    await ctx.refreshStoreScope?.();
    if (ctx.state.view === 'stores') renderDOM();
  }

  function handleClick(event) {
    if (!ctx || ctx.state.view !== 'stores') return false;
    const actionEl = event.target.closest('[data-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.action;

    if (action === 'reload-stores') {
      renderStoresPage();
      return true;
    }
    if (action === 'verify-store') {
      verifyStore(actionEl.dataset.shopId || '');
      return true;
    }
    if (action === 'edit-store') {
      beginEditStore(actionEl.dataset.shopId || '');
      return true;
    }
    if (action === 'cancel-edit-store') {
      clearForm();
      renderDOM();
      return true;
    }
    if (action === 'delete-store') {
      deleteStore(actionEl.dataset.shopId || '');
      return true;
    }
    return false;
  }

  function handleChange(event) {
    if (!ctx || ctx.state.view !== 'stores') return false;
    const t = event.target;
    if (t.id === 'storesPlatformFilter') {
      st.platformFilter = t.value || 'all';
      refreshRowsOnly();
      return true;
    }
    if (t.id === 'storePlatformSelect') {
      st.form.platform = t.value || 'weixin_shop';
      return true;
    }
    return false;
  }

  function handleInput(event) {
    if (!ctx || ctx.state.view !== 'stores') return false;
    const t = event.target;
    if (t.id === 'storesSearchInput') {
      st.keyword = t.value;
      refreshRowsOnly();
      return true;
    }
    if (t.id === 'storeNameInput') { st.form.shopName = t.value; return true; }
    if (t.id === 'storeShopIdInput') { st.form.shopId = t.value; return true; }
    if (t.id === 'storeAppIdInput') { st.form.appId = t.value; return true; }
    if (t.id === 'storeSecretInput') { st.form.appSecret = t.value; return true; }
    if (t.id === 'storeLimitInput') { st.form.dailyListingLimit = t.value; return true; }
    if (t.id === 'storeDsrInput') { st.form.dsrScore = t.value; return true; }
    if (t.id === 'storeBrowserEnvInput') { st.form.browserEnvId = t.value; return true; }
    if (t.id === 'storeSettingsInput') { st.form.settingsText = t.value; return true; }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    if (event.target?.id === 'storeCreateForm') {
      submitStoreForm(event);
      return true;
    }
    return false;
  }

  window.StoresUI = {
    init,
    reset,
    renderStoresPage,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
  };
})();
