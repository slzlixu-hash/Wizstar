'use strict';

(function () {
  let ctx = null;

  const MEDIA_TYPE_LABELS = {
    all: '全部素材',
    image_main: '商品主图',
    image_detail: '详情长图',
    video_generated: 'AI 成片视频',
    video_source: '1688 原始视频',
  };

  const SOURCE_TYPE_LABELS = {
    raw_1688: '1688 采集',
    ai_generated: 'AI 生成',
    manual: '人工上传',
  };

  const st = {
    resetEpoch: 0,
    projectsSeq: 0,
    mediaSeq: 0,
    renderSeq: 0,
    loading: false,
    mediaLoading: false,
    error: '',
    projects: [],
    summary: { totalProjects: 0, totalMedia: 0, aiGeneratedMedia: 0, creativeReadyCount: 0 },
    selectedProjectId: null,
    hydratedProjectId: null,
    selectedProject: null,
    media: [],
    mediaCounts: null,
    mediaFilter: 'all',
    keyword: '',
    searchTimer: null,
    collectOfferId: '',
    collecting: false,
    mediaDataUrls: new Map(), // mediaId -> dataUrl
    pendingHydrateIds: new Set(),
  };

  function init(shared) {
    ctx = shared;
  }

  function clearAllTimers() {
    if (st.searchTimer) {
      clearTimeout(st.searchTimer);
      st.searchTimer = null;
    }
  }

  function reset() {
    st.resetEpoch += 1;
    clearAllTimers();
    st.loading = false;
    st.mediaLoading = false;
    st.error = '';
    st.projects = [];
    st.summary = { totalProjects: 0, totalMedia: 0, aiGeneratedMedia: 0, creativeReadyCount: 0 };
    st.selectedProjectId = null;
    st.hydratedProjectId = null;
    st.selectedProject = null;
    st.media = [];
    st.mediaCounts = null;
    st.mediaFilter = 'all';
    st.keyword = '';
    st.collectOfferId = '';
    st.collecting = false;
    st.mediaDataUrls.clear();
    st.pendingHydrateIds.clear();
  }

  function normalizeProjectsPayload(data) {
    const rows = Array.isArray(data) ? data : (Array.isArray(data?.rows) ? data.rows : []);
    const summary = data?.summary || {
      totalProjects: rows.length,
      totalMedia: rows.reduce((sum, p) => sum + Number(p.mediaCounts?.totalMediaCount ?? p.mediaCounts?.total ?? 0), 0),
      aiGeneratedMedia: rows.reduce((sum, p) => sum + Number(p.mediaCounts?.aiGeneratedCount ?? 0), 0),
      creativeReadyCount: rows.filter((p) => p.status === 'creative_ready').length,
    };
    return { rows, summary };
  }

  function normalizeMediaPayload(data) {
    if (Array.isArray(data)) {
      return { project: null, media: data, counts: null };
    }
    return {
      project: data?.project || null,
      media: Array.isArray(data?.media) ? data.media : [],
      counts: data?.counts || null,
    };
  }

  function normalizeProjectCounts(project) {
    const mc = project?.mediaCounts || {};
    return {
      total: Number(mc.totalMediaCount ?? mc.total ?? 0),
      main: Number(mc.mainImageCount ?? mc.imageMain ?? 0),
      detail: Number(mc.detailImageCount ?? mc.imageDetail ?? 0),
      video: Number(mc.videoCount ?? ((mc.videoGenerated ?? 0) + (mc.videoSource ?? 0))),
      ai: Number(mc.aiGeneratedCount ?? 0),
    };
  }

  function resolveMediaApiUrl(item) {
    if (item?.previewUrl && String(item.previewUrl).startsWith('/api/business/studio/media/')) {
      return item.previewUrl;
    }
    return `/api/business/studio/media/${item.id}/file`;
  }

  function isLocalStreamMedia(item) {
    if (item?.isLocalFile) return true;
    const raw = String(item?.previewUrl || item?.url || '');
    return raw.startsWith('/api/business/studio/media/');
  }

  function isVideoMedia(item) {
    const mt = String(item?.mediaType || '').toLowerCase();
    const ct = String(item?.contentType || '').toLowerCase();
    const url = String(item?.url || '').toLowerCase();
    return mt.includes('video') || ct.startsWith('video/') || /\.(mp4|webm|mov)(\?|$)/.test(url);
  }

  function resolveOfferId(project) {
    return String(project?.sourcing?.supplierOfferId || project?.offerId || '');
  }

  function switchProjectState(nextProjectId, matchedProject = null) {
    const prevHydrated = st.hydratedProjectId;
    const isNewProject = nextProjectId != null && String(prevHydrated) !== String(nextProjectId);
    if (isNewProject) {
      st.media = [];
      st.mediaCounts = null;
      st.collectOfferId = '';
    }
    st.selectedProjectId = nextProjectId;
    st.selectedProject = matchedProject;
    if (ctx?.state) ctx.state.studioSelectedProjectId = nextProjectId;

    if (matchedProject) {
      if (isNewProject) {
        st.collectOfferId = resolveOfferId(matchedProject);
        st.hydratedProjectId = matchedProject.id;
      } else {
        if (!st.collectOfferId) st.collectOfferId = resolveOfferId(matchedProject);
        if (st.hydratedProjectId == null) st.hydratedProjectId = matchedProject.id;
      }
    } else if (isNewProject) {
      st.hydratedProjectId = null;
    }
  }

  async function loadProjects(opts = {}) {
    if (!ctx) return { ok: false, aborted: true };
    const epoch = st.resetEpoch;
    const seq = ++st.projectsSeq;
    st.loading = true;
    st.error = '';
    const qs = st.keyword.trim() ? `?keyword=${encodeURIComponent(st.keyword.trim())}` : '';
    const res = await ctx.apiRequest('GET', `/api/business/studio/projects${qs}`);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.loading = false;
      return { ok: false, aborted: true };
    }
    if (seq !== st.projectsSeq) {
      return { ok: false, aborted: true };
    }
    st.loading = false;

    if (!res.ok) {
      st.error = res.error || '加载工坊项目失败';
      ctx.toast(st.error, 'error');
      return { ok: false, aborted: false };
    }

    const norm = normalizeProjectsPayload(res.data);
    st.projects = norm.rows;
    st.summary = norm.summary;

    if (opts.preserveSelectionOnSearch && st.selectedProjectId != null) {
      const refreshedCurrent = st.projects.find((p) => String(p.id) === String(st.selectedProjectId));
      if (refreshedCurrent) {
        st.selectedProject = refreshedCurrent;
      }
      return { ok: true, aborted: false };
    }

    const preferredId = ctx.state?.studioSelectedProjectId || st.selectedProjectId;
    const matched =
      st.projects.find((p) => String(p.id) === String(preferredId) || String(p.projectNo) === String(preferredId)) ||
      st.projects[0] ||
      null;

    if (matched) {
      switchProjectState(matched.id, matched);
    } else {
      st.selectedProjectId = null;
      st.hydratedProjectId = null;
      st.selectedProject = null;
      st.media = [];
      st.mediaCounts = null;
      st.collectOfferId = '';
    }
    return { ok: true, aborted: false };
  }

  async function loadMedia(projectId) {
    if (!ctx || !projectId) {
      st.media = [];
      return;
    }
    const epoch = st.resetEpoch;
    const seq = ++st.mediaSeq;
    const reqProjectId = projectId;
    st.mediaLoading = true;
    const res = await ctx.apiRequest('GET', `/api/business/studio/projects/${encodeURIComponent(projectId)}/media`);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.mediaLoading = false;
      return;
    }
    if (seq !== st.mediaSeq || String(st.selectedProjectId) !== String(reqProjectId)) {
      return;
    }
    st.mediaLoading = false;
    if (!res.ok) {
      ctx.toast(`加载项目素材失败：${res.error}`, 'error');
      return;
    }
    const norm = normalizeMediaPayload(res.data);
    st.media = norm.media;
    if (norm.project) {
      st.selectedProject = norm.project;
      if (st.hydratedProjectId == null) {
        if (!st.collectOfferId) st.collectOfferId = resolveOfferId(norm.project);
        st.hydratedProjectId = norm.project.id ?? reqProjectId;
      }
    }
    if (norm.counts) st.mediaCounts = norm.counts;
  }

  async function openProject(projectId) {
    if (!ctx) return;
    if (st.searchTimer) {
      clearTimeout(st.searchTimer);
      st.searchTimer = null;
    }
    if (projectId) {
      const hit = st.projects.find((p) => String(p.id) === String(projectId) || String(p.projectNo) === String(projectId)) || null;
      if (!hit && st.keyword) {
        st.keyword = '';
      }
      const targetId = hit ? hit.id : projectId;
      if (String(st.selectedProjectId) !== String(targetId) || String(st.hydratedProjectId) !== String(targetId)) {
        switchProjectState(targetId, hit);
      }
    }
    if (ctx.state.view !== 'studio') {
      ctx.showView('studio');
      return;
    }
    await renderStudioPage();
  }

  async function hydrateAuthMedia() {
    if (typeof window === 'undefined' || !window.desktop?.apiMedia || !ctx) return;
    const epoch = st.resetEpoch;
    const targets = ctx.$$('[data-auth-media]');
    for (const el of targets) {
      const apiPath = el.getAttribute('data-auth-media');
      const mid = el.getAttribute('data-media-id');
      if (!apiPath || !mid) continue;
      if (st.mediaDataUrls.has(mid)) {
        el.src = st.mediaDataUrls.get(mid);
        continue;
      }
      if (st.pendingHydrateIds.has(mid)) continue;
      st.pendingHydrateIds.add(mid);
      window.desktop.apiMedia(apiPath).then((res) => {
        st.pendingHydrateIds.delete(mid);
        if (epoch !== st.resetEpoch || !ctx?.state?.user || ctx.state.view !== 'studio') return;
        if (res?.ok && res.dataUrl) {
          st.mediaDataUrls.set(mid, res.dataUrl);
          const current = ctx.$(`[data-auth-media][data-media-id="${mid}"]`);
          if (current) current.src = res.dataUrl;
        }
      }).catch(() => {
        st.pendingHydrateIds.delete(mid);
      });
    }
  }

  function renderKpiHTML() {
    const s = st.summary || {};
    const cards = [
      { label: '工坊项目总数', value: s.totalProjects ?? st.projects.length, tone: '' },
      { label: '素材资产总数', value: s.totalMedia ?? st.media.length, tone: 'is-accent' },
      { label: 'AI 生成素材', value: s.aiGeneratedMedia ?? 0, tone: 'is-ok' },
      { label: '内容就绪项目', value: s.creativeReadyCount ?? 0, tone: 'is-violet' },
    ];
    return `<div class="studio-kpi-grid">
      ${cards.map((c) => `<div class="src-kpi-card ${c.tone}">
        <div class="src-kpi-label">${ctx.esc(c.label)}</div>
        <div class="src-kpi-val">${ctx.esc(c.value)}</div>
      </div>`).join('')}
    </div>`;
  }

  function renderProjectsListHTML() {
    if (st.error && !st.projects.length) {
      return `<div class="mcp-alert">${ctx.esc(st.error)}</div>`;
    }
    if (!st.projects.length) {
      return '<div class="empty-line">暂无立项项目，请先在「选品 &amp; 1688 找货」中将候选商品立项进工坊。</div>';
    }
    return `<div class="studio-project-list" id="studioProjects">
      ${st.projects.map((p) => {
        const active = String(p.id) === String(st.selectedProjectId);
        const c = normalizeProjectCounts(p);
        return `<button type="button" class="studio-project ${active ? 'active' : ''}" data-action="select-studio-project" data-project-id="${ctx.esc(p.id)}">
          <div class="studio-proj-top">
            <span class="ag-meta-pill mono">${ctx.esc(p.projectNo || `#${p.id}`)}</span>
            <span class="mcp-status-pill ${p.status === 'creative_ready' ? 'is-ok' : 'is-muted'}">${ctx.esc(p.status || 'sourcing')}</span>
          </div>
          <div class="studio-proj-title">${ctx.esc(p.title)}</div>
          <div class="src-tbl-sub">主图 ${c.main} · 详情 ${c.detail} · 视频 ${c.video} · 总计 ${c.total}</div>
        </button>`;
      }).join('')}
    </div>`;
  }

  function renderMediaGridHTML() {
    const filtered = st.mediaFilter === 'all'
      ? st.media
      : st.media.filter((m) => m.mediaType === st.mediaFilter);

    if (st.mediaLoading && !st.media.length) {
      return '<div class="empty-line" id="studioMediaGrid"><span class="spinner"></span>正在加载项目素材…</div>';
    }
    if (!filtered.length) {
      return `<div class="empty-line" id="studioMediaGrid">${st.media.length ? '当前类型筛选下暂无素材。' : '当前项目暂无素材，可先点击「1688 全量素材采集」采集商品素材。'}</div>`;
    }

    return `<div class="studio-media-grid" id="studioMediaGrid">
      ${filtered.map((m, idx) => {
        const apiUrl = resolveMediaApiUrl(m);
        const isLocal = isLocalStreamMedia(m);
        const isVid = isVideoMedia(m);
        const cachedDataUrl = st.mediaDataUrls.get(String(m.id)) || '';
        const directSrc = isLocal ? cachedDataUrl : (m.url || apiUrl);
        return `<article class="media-card ${m.isCover ? 'is-cover' : ''}" data-media-id="${ctx.esc(m.id)}" data-cover="${m.isCover ? '1' : '0'}" data-media-url="${ctx.esc(apiUrl)}">
          <div class="media-preview-box">
            ${isVid
              ? `<video class="media-preview-el" ${isLocal ? `data-auth-media="${ctx.esc(apiUrl)}" data-media-id="${ctx.esc(m.id)}"` : ''} ${directSrc ? `src="${ctx.esc(directSrc)}"` : ''} controls muted playsinline></video>`
              : `<img class="media-preview-el" ${isLocal ? `data-auth-media="${ctx.esc(apiUrl)}" data-media-id="${ctx.esc(m.id)}"` : ''} ${directSrc ? `src="${ctx.esc(directSrc)}"` : ''} alt="${ctx.esc(MEDIA_TYPE_LABELS[m.mediaType] || '素材预览')}">`}
            ${m.isCover ? '<span class="media-cover-tag">封面主图</span>' : ''}
            <span class="media-order-tag">#${idx + 1}</span>
          </div>
          <div class="media-card-body">
            <div class="media-meta-row">
              <span class="ag-meta-pill">${ctx.esc(MEDIA_TYPE_LABELS[m.mediaType] || m.mediaType)}</span>
              <span class="mcp-status-pill ${m.sourceType === 'ai_generated' ? 'is-ok' : 'is-muted'}">${ctx.esc(SOURCE_TYPE_LABELS[m.sourceType] || m.sourceType)}</span>
            </div>
            <div class="media-actions-row">
              <button type="button" class="user-act-btn" data-action="set-cover" data-media-id="${ctx.esc(m.id)}" ${m.isCover ? 'disabled' : ''}>${m.isCover ? '已设封面' : '设为封面'}</button>
              <button type="button" class="user-act-btn" data-action="move-media-up" data-media-id="${ctx.esc(m.id)}" ${idx === 0 ? 'disabled' : ''}>上移</button>
              <button type="button" class="user-act-btn" data-action="move-media-down" data-media-id="${ctx.esc(m.id)}" ${idx === filtered.length - 1 ? 'disabled' : ''}>下移</button>
              <button type="button" class="user-act-btn danger" data-action="delete-media" data-media-id="${ctx.esc(m.id)}">删除</button>
            </div>
          </div>
        </article>`;
      }).join('')}
    </div>`;
  }

  function renderDOM() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'studio') return;
    const main = ctx.$('#appMain');
    if (!main) return;
    const proj = st.selectedProject;
    const activeEl = typeof document !== 'undefined' ? document.activeElement : null;
    const restoreSearch = activeEl && activeEl.id === 'studioSearchInput';
    const selStart = restoreSearch && typeof activeEl.selectionStart === 'number'
      ? activeEl.selectionStart
      : st.keyword.length;
    const selEnd = restoreSearch && typeof activeEl.selectionEnd === 'number'
      ? activeEl.selectionEnd
      : selStart;

    main.innerHTML = `<div class="wide-stage studio-stage" id="studioView">
      <div class="page-head">
        <div>
          <div class="eyebrow">1688 ASSET COLLECTION &amp; MEDIA STUDIO</div>
          <h1>内容制作工坊</h1>
          <p>采集 1688 主图/详情图/视频与 SKU，管理商品素材资产并同步至多平台上架</p>
        </div>
        <div class="ag-inline-actions">
          <button type="button" class="btn small" data-action="reload-studio" ${st.loading ? 'disabled' : ''}>
            ${ctx.icon('refresh')}<span>${st.loading ? '刷新中…' : '刷新工坊'}</span>
          </button>
          ${proj ? `<button type="button" class="btn primary small" data-action="goto-listing" data-project-id="${ctx.esc(proj.id)}">
            ${ctx.icon('upload')}<span>前往多平台上架（草稿箱）</span>
          </button>` : ''}
        </div>
      </div>

      ${renderKpiHTML()}

      <div class="studio-layout">
        <aside class="config-card studio-sidebar-card">
          <header class="card-head">
            <h2 id="studioProjectsCount">立项商品（${st.projects.length}）</h2>
          </header>
          <input id="studioSearchInput" type="search" class="text-input" value="${ctx.esc(st.keyword)}" placeholder="搜索项目编号或标题…">
          <div id="studioProjectsWrap">${renderProjectsListHTML()}</div>
        </aside>

        <div class="studio-workspace">
          ${proj ? `
            <section class="config-card studio-project-bar">
              <div class="studio-proj-summary">
                <div>
                  <div class="eyebrow">${ctx.esc(proj.projectNo || `#${proj.id}`)} · ${ctx.esc(proj.categoryName || '未分类')}</div>
                  <h2>${ctx.esc(proj.title)}</h2>
                  <div class="src-tbl-sub">
                    ${proj.sourcing ? `主选供应商：${ctx.esc(proj.sourcing.supplierShopName || '1688')} · Offer ${ctx.esc(proj.sourcing.supplierOfferId || '—')}` : '尚未关联 1688 Offer'}
                    ${proj.variantCount ? ` · SKU 规格 ${proj.variantCount} 项` : ''}
                  </div>
                </div>
                <div class="studio-collect-box">
                  <input id="studioCollectOfferIdInput" class="text-input mono" value="${ctx.esc(st.collectOfferId)}" placeholder="1688 Offer ID（6-20位数字）">
                  <button type="button" class="btn small" id="studioCollect1688Btn" data-action="collect-1688" ${st.collecting ? 'disabled' : ''}>
                    ${st.collecting ? '<span class="spinner"></span>采集中…' : '1688 全量素材采集'}
                  </button>
                </div>
              </div>
            </section>

            <section class="config-card studio-media-card">
              <header class="card-head">
                <h2>素材资产库（${st.media.length}）</h2>
                <div class="ag-filter-pills">
                  ${[
                    ['all', '全部'],
                    ['image_main', '主图'],
                    ['image_detail', '详情图'],
                    ['video_generated', 'AI 视频'],
                    ['video_source', '原视频'],
                  ].map(([k, lbl]) => `<button type="button" class="ag-pill-btn ${st.mediaFilter === k ? 'active' : ''}" data-action="studio-media-filter" data-filter="${k}">${lbl}</button>`).join('')}
                </div>
              </header>
              ${renderMediaGridHTML()}
            </section>
          ` : '<div class="config-card"><div class="empty-line">请选择左侧项目或先从选品工作台立项商品。</div></div>'}
        </div>
      </div>
    </div>`;

    hydrateAuthMedia();
    if (restoreSearch) {
      const inp = ctx.$('#studioSearchInput');
      if (inp) {
        inp.focus?.();
        if (typeof inp.setSelectionRange === 'function') {
          inp.setSelectionRange(selStart, selEnd);
        }
      }
    }
  }

  function scheduleProjectSearch() {
    if (st.searchTimer) {
      clearTimeout(st.searchTimer);
      st.searchTimer = null;
    }
    const epoch = st.resetEpoch;
    st.searchTimer = setTimeout(() => {
      st.searchTimer = null;
      if (epoch !== st.resetEpoch || !ctx?.state?.user || ctx.state.view !== 'studio') return;
      refreshProjectsBySearch();
    }, 250);
  }

  async function refreshProjectsBySearch() {
    if (!ctx || !ctx.state?.user || ctx.state.view !== 'studio') return;
    const epoch = st.resetEpoch;
    const prevSelectedId = st.selectedProjectId;
    const res = await loadProjects({ preserveSelectionOnSearch: true });
    if (!res || res.aborted || epoch !== st.resetEpoch || !ctx.state?.user || ctx.state.view !== 'studio') return;
    const selectionChanged = String(prevSelectedId) !== String(st.selectedProjectId);
    if (!selectionChanged) {
      const countEl = ctx.$('#studioProjectsCount');
      if (countEl) countEl.textContent = `立项商品（${st.projects.length}）`;
      const wrap = ctx.$('#studioProjectsWrap');
      if (wrap) {
        wrap.innerHTML = renderProjectsListHTML();
        return;
      }
    }
    if (st.selectedProjectId && selectionChanged) {
      await loadMedia(st.selectedProjectId);
      if (epoch !== st.resetEpoch || !ctx.state?.user || ctx.state.view !== 'studio') return;
    }
    if (ctx.state.view === 'studio') renderDOM();
  }

  async function renderStudioPage() {
    if (!ctx) return;
    const epoch = st.resetEpoch;
    const rseq = ++st.renderSeq;
    const main = ctx.$('#appMain');
    if (ctx.state.view === 'studio' && main && !ctx.$('#studioView')) {
      main.innerHTML = '<div class="wide-stage"><div class="empty-line"><span class="spinner"></span>正在加载工坊项目与媒体素材…</div></div>';
    }
    const projRes = await loadProjects();
    if (!projRes || projRes.aborted || epoch !== st.resetEpoch || rseq !== st.renderSeq || !ctx.state?.user) return;
    if (st.selectedProjectId) {
      await loadMedia(st.selectedProjectId);
      if (epoch !== st.resetEpoch || rseq !== st.renderSeq || !ctx.state?.user) return;
    }
    if (ctx.state.view === 'studio') {
      renderDOM();
    }
  }

  async function collect1688() {
    if (!st.selectedProjectId || st.collecting) return;
    const offerId = String(ctx.$('#studioCollectOfferIdInput')?.value ?? st.collectOfferId ?? '').trim();
    if (offerId && !/^\d{6,20}$/.test(offerId)) {
      ctx.toast('1688 Offer ID 需为 6-20 位数字', 'error');
      return;
    }
    const epoch = st.resetEpoch;
    const reqProjectId = st.selectedProjectId;
    st.collecting = true;
    renderDOM();

    const body = offerId ? { offerId } : {};
    const res = await ctx.apiRequest('POST', `/api/business/studio/projects/${encodeURIComponent(reqProjectId)}/collect-1688`, body);
    if (epoch !== st.resetEpoch || !ctx.state?.user) {
      st.collecting = false;
      return;
    }
    st.collecting = false;

    if (!res.ok) {
      ctx.toast(`1688 采集失败：${res.error}`, 'error');
      if (ctx.state.view === 'studio') renderDOM();
      return;
    }

    const added = res.data?.addedMediaCount ?? res.data?.collectedCount ?? res.data?.media?.length ?? 0;
    ctx.toast(`1688 全量素材采集完成（新增 ${added} 项素材）`);
    await Promise.all([loadProjects(), loadMedia(st.selectedProjectId)]);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'studio') renderDOM();
  }

  async function setCover(mediaId) {
    if (!mediaId) return;
    const epoch = st.resetEpoch;
    const res = await ctx.apiRequest('PUT', `/api/business/studio/media/${encodeURIComponent(mediaId)}`, { isCover: true });
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (!res.ok) {
      ctx.toast(`设置封面失败：${res.error}`, 'error');
      return;
    }
    ctx.toast('已更新项目封面主图');
    await Promise.all([loadProjects(), loadMedia(st.selectedProjectId)]);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'studio') renderDOM();
  }

  async function moveMedia(mediaId, delta) {
    const filtered = st.mediaFilter === 'all' ? st.media : st.media.filter((m) => m.mediaType === st.mediaFilter);
    const idx = filtered.findIndex((m) => String(m.id) === String(mediaId));
    if (idx < 0) return;
    const targetIdx = idx + delta;
    if (targetIdx < 0 || targetIdx >= filtered.length) return;

    const current = filtered[idx];
    const neighbor = filtered[targetIdx];
    const curOrder = Number.isFinite(Number(current.sortOrder)) ? Number(current.sortOrder) : idx;
    const nbOrder = Number.isFinite(Number(neighbor.sortOrder)) ? Number(neighbor.sortOrder) : targetIdx;
    const nextCurOrder = curOrder === nbOrder ? targetIdx : nbOrder;
    const nextNbOrder = curOrder === nbOrder ? idx : curOrder;

    const epoch = st.resetEpoch;
    const [r1, r2] = await Promise.all([
      ctx.apiRequest('PUT', `/api/business/studio/media/${encodeURIComponent(current.id)}`, { sortOrder: nextCurOrder }),
      ctx.apiRequest('PUT', `/api/business/studio/media/${encodeURIComponent(neighbor.id)}`, { sortOrder: nextNbOrder }),
    ]);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (!r1.ok || !r2.ok) {
      ctx.toast('调整素材排序失败', 'error');
      return;
    }
    await loadMedia(st.selectedProjectId);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'studio') renderDOM();
  }

  async function deleteMedia(mediaId) {
    if (!mediaId) return;
    const epoch = st.resetEpoch;
    const res = await ctx.apiRequest('DELETE', `/api/business/studio/media/${encodeURIComponent(mediaId)}`);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (!res.ok) {
      ctx.toast(`删除素材失败：${res.error}`, 'error');
      return;
    }
    st.mediaDataUrls.delete(String(mediaId));
    ctx.toast('已删除素材');
    await Promise.all([loadProjects(), loadMedia(st.selectedProjectId)]);
    if (epoch !== st.resetEpoch || !ctx.state?.user) return;
    if (ctx.state.view === 'studio') renderDOM();
  }

  function handleClick(event) {
    if (!ctx || ctx.state.view !== 'studio') return false;
    const actionEl = event.target.closest('[data-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.action;

    if (action === 'reload-studio') {
      renderStudioPage();
      return true;
    }
    if (action === 'select-studio-project') {
      const pid = actionEl.dataset.projectId;
      if (pid) openProject(pid);
      return true;
    }
    if (action === 'collect-1688') {
      collect1688();
      return true;
    }
    if (action === 'studio-media-filter') {
      st.mediaFilter = actionEl.dataset.filter || 'all';
      renderDOM();
      return true;
    }
    if (action === 'set-cover') {
      setCover(actionEl.dataset.mediaId);
      return true;
    }
    if (action === 'move-media-up') {
      moveMedia(actionEl.dataset.mediaId, -1);
      return true;
    }
    if (action === 'move-media-down') {
      moveMedia(actionEl.dataset.mediaId, 1);
      return true;
    }
    if (action === 'delete-media') {
      deleteMedia(actionEl.dataset.mediaId);
      return true;
    }
    if (action === 'goto-listing') {
      const pid = actionEl.dataset.projectId || st.selectedProjectId;
      if (window.ListingUI?.openProject) {
        window.ListingUI.openProject(pid);
      } else {
        if (ctx.state) ctx.state.listingSelectedProjectId = pid;
        ctx.showView('listing');
      }
      return true;
    }
    return false;
  }

  function handleChange() {
    return false;
  }

  function handleInput(event) {
    if (!ctx || ctx.state.view !== 'studio') return false;
    const t = event.target;
    if (t.id === 'studioSearchInput') {
      st.keyword = t.value;
      scheduleProjectSearch();
      return true;
    }
    if (t.id === 'studioCollectOfferIdInput') { st.collectOfferId = t.value; return true; }
    return false;
  }

  function handleSubmit() {
    return false;
  }

  window.StudioUI = {
    init,
    reset,
    renderStudioPage,
    openProject,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
  };
})();
