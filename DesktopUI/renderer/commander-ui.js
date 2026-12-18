'use strict';

(function () {
  let ctx = null;

  const STAGE_STATUS_META = {
    pending: { label: '待推进', cls: 'is-muted' },
    running: { label: '执行中', cls: 'is-accent' },
    waiting_human: { label: '待人工审批', cls: 'is-warn' },
    completed: { label: '已完成', cls: 'is-ok' },
    failed: { label: '失败', cls: 'is-danger' },
    blocked: { label: '阻塞', cls: 'is-warn' },
    paused: { label: '已暂停', cls: 'is-muted' },
    cancelled: { label: '已终止', cls: 'is-danger' },
  };

  const APPROVAL_STATUS_META = {
    pending: { label: '待审批', cls: 'is-warn' },
    approved: { label: '已批准', cls: 'is-ok' },
    rejected: { label: '已驳回', cls: 'is-danger' },
  };

  const ADHOC_TASKS = [
    { title: '1688 以图找货', icon: 'image', cmd: '针对当前重点 SKU，在 1688 上寻找更低起批量的源头货源' },
    { title: '重制主图/详图', icon: 'wand', cmd: '为重点 SKU 重新制作 1 套美区高转化主图和 5 张卖点详情图' },
    { title: '批量生成投流视频', icon: 'film', cmd: '批量生成 5 条不同开头的投流广告短视频脚本与分镜' },
    { title: '排查异常毛利单', icon: 'alert', cmd: '筛选毛利异常订单并给出调价拦截方案' },
  ];

  const cmd = {
    tab: 'tasks',
    dashboard: null,
    dashboardLoading: false,
    dashboardError: null,

    products: [],
    productsLoading: false,
    productsLoaded: false,
    productsError: null,
    taskFilter: 'active',
    taskSearch: '',
    taskBusyId: null,

    approvals: [],
    approvalsLoading: false,
    approvalsLoaded: false,
    approvalsError: null,
    approvalFilter: 'pending',
    approvalBusyId: null,
    highlightApprovalId: '',

    activity: [],
    activityLoading: false,
    activityLoaded: false,
    activityError: null,
    activityFilter: 'all',

    recipes: [],
    recipeIssues: [],
    recipesLoading: false,
    recipesLoaded: false,
    recipesError: null,
    recipeBusyId: null,

    queue: { bootId: '', paused: false, runningProjectNo: null, queuedProjectNos: [], pendingRecovery: [] },
    promptedBootId: '',

    // 抖店罗盘实时类目树：仅放页面内存（零落盘、零 localStorage 持久化），点「同步类目」强制刷新
    compassTree: [],
    compassTotalNodes: 0,
    compassLeafCount: 0,
    compassSyncedAt: '',
    compassSyncing: false,
    compassError: '',

    pollTimer: null,
  };

  function init(shared) {
    ctx = shared;
  }

  function reset() {
    stopPolling();
    cmd.tab = 'tasks';
    cmd.dashboard = null;
    cmd.dashboardLoading = false;
    cmd.dashboardError = null;

    cmd.products = [];
    cmd.productsLoading = false;
    cmd.productsLoaded = false;
    cmd.productsError = null;
    cmd.taskFilter = 'active';
    cmd.taskSearch = '';
    cmd.taskBusyId = null;

    cmd.approvals = [];
    cmd.approvalsLoading = false;
    cmd.approvalsLoaded = false;
    cmd.approvalsError = null;
    cmd.approvalFilter = 'pending';
    cmd.approvalBusyId = null;
    cmd.highlightApprovalId = '';

    cmd.activity = [];
    cmd.activityLoading = false;
    cmd.activityLoaded = false;
    cmd.activityError = null;
    cmd.activityFilter = 'all';

    cmd.recipes = [];
    cmd.recipeIssues = [];
    cmd.recipesLoading = false;
    cmd.recipesLoaded = false;
    cmd.recipesError = null;
    cmd.recipeBusyId = null;

    cmd.queue = { bootId: '', paused: false, runningProjectNo: null, queuedProjectNos: [], pendingRecovery: [] };
    cmd.promptedBootId = '';
    cmd.compassTree = [];
    cmd.compassTotalNodes = 0;
    cmd.compassLeafCount = 0;
    cmd.compassSyncedAt = '';
    cmd.compassSyncing = false;
    cmd.compassError = '';
  }

  function fmtTime(value) {
    if (!value) return '—';
    const dt = new Date(value);
    if (Number.isNaN(dt.getTime())) return String(value);
    const pad = (n) => String(n).padStart(2, '0');
    return `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())} ${pad(dt.getHours())}:${pad(dt.getMinutes())}`;
  }

  function prettyJson(raw) {
    if (!raw) return '{}';
    try {
      return JSON.stringify(JSON.parse(raw), null, 2);
    } catch (_) {
      return String(raw);
    }
  }

  function agentLabel(key) {
    const list = window.AgentsUI?.getAgents?.() || [];
    const hit = list.find((a) => String(a.key || '').toLowerCase() === String(key || '').toLowerCase());
    return hit ? `${hit.displayName || hit.name} (${hit.key})` : (key || '—');
  }

  function startPolling() {
    stopPolling();
    if (!ctx || ctx.state.view !== 'commander') return;
    cmd.pollTimer = setInterval(() => {
      if (!ctx?.state?.user || ctx.state.view !== 'commander') {
        stopPolling();
        return;
      }
      silentPoll();
    }, 30000);
  }

  function stopPolling() {
    if (cmd.pollTimer) {
      clearInterval(cmd.pollTimer);
      cmd.pollTimer = null;
    }
  }

  async function silentPoll() {
    if (!ctx || ctx.state.modal) return;
    const activeEl = document.activeElement;
    if (activeEl && activeEl.closest('.cmd-workspace') && (activeEl.tagName === 'INPUT' || activeEl.tagName === 'TEXTAREA')) {
      return;
    }
    await Promise.all([
      loadDashboard(true, { silent: true }),
      loadApprovals(true, { silent: true }),
      loadActivity(true, { silent: true }),
      loadQueue({ silent: true }),
      cmd.tab === 'tasks' ? loadProducts(true, { silent: true }) : Promise.resolve(),
    ]);
    if (ctx.state.view === 'commander' && !ctx.state.modal) {
      refreshViewParts();
      maybePromptRecovery();
    }
  }

  /* ---------------- Data Loaders ---------------- */
  async function loadDashboard(force = false, opts = {}) {
    if (!ctx || cmd.dashboardLoading) return;
    if (cmd.dashboard && !force) return;
    cmd.dashboardLoading = true;
    cmd.dashboardError = null;
    const res = await ctx.apiRequest('GET', '/api/business/dashboard');
    cmd.dashboardLoading = false;
    if (!res.ok) cmd.dashboardError = res.error || '看板读取失败';
    else cmd.dashboard = res.data || null;
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  async function loadProducts(force = false, opts = {}) {
    if (!ctx || cmd.productsLoading) return;
    if (cmd.productsLoaded && !force) return;
    cmd.productsLoading = true;
    cmd.productsError = null;
    const res = await ctx.apiRequest('GET', '/api/business/products');
    cmd.productsLoading = false;
    if (!res.ok) {
      cmd.productsError = res.error || '任务列表读取失败';
    } else {
      cmd.products = Array.isArray(res.data?.rows) ? res.data.rows : [];
      cmd.productsLoaded = true;
    }
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  async function loadApprovals(force = false, opts = {}) {
    if (!ctx || cmd.approvalsLoading) return;
    if (cmd.approvalsLoaded && !force) return;
    cmd.approvalsLoading = true;
    cmd.approvalsError = null;
    const res = await ctx.apiRequest('GET', '/api/approvals?limit=100');
    cmd.approvalsLoading = false;
    if (!res.ok) {
      cmd.approvalsError = res.error || '审批队列读取失败';
    } else {
      cmd.approvals = Array.isArray(res.data) ? res.data : [];
      cmd.approvalsLoaded = true;
    }
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  async function loadActivity(force = false, opts = {}) {
    if (!ctx || cmd.activityLoading) return;
    if (cmd.activityLoaded && !force) return;
    cmd.activityLoading = true;
    cmd.activityError = null;
    const res = await ctx.apiRequest('GET', '/api/commander/activity?limit=40');
    cmd.activityLoading = false;
    if (!res.ok) {
      cmd.activityError = res.error || '协同动态读取失败';
    } else {
      cmd.activity = Array.isArray(res.data) ? res.data : [];
      cmd.activityLoaded = true;
    }
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  async function loadRecipes(force = false, opts = {}) {
    if (!ctx || cmd.recipesLoading) return;
    if (cmd.recipesLoaded && !force) return;
    cmd.recipesLoading = true;
    cmd.recipesError = null;
    const res = await ctx.apiRequest('GET', '/api/pipelines');
    cmd.recipesLoading = false;
    if (!res.ok) {
      cmd.recipesError = res.error || '工作流配方读取失败';
    } else {
      cmd.recipes = Array.isArray(res.data?.pipelines) ? res.data.pipelines : [];
      cmd.recipeIssues = Array.isArray(res.data?.issues) ? res.data.issues : [];
      cmd.recipesLoaded = true;
    }
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  async function loadQueue(opts = {}) {
    if (!ctx) return;
    const res = await ctx.apiRequest('GET', '/api/pipelines/queue');
    if (res.ok && res.data) {
      cmd.queue = {
        bootId: res.data.bootId || '',
        paused: !!res.data.paused,
        runningProjectNo: res.data.runningProjectNo || null,
        queuedProjectNos: Array.isArray(res.data.queuedProjectNos) ? res.data.queuedProjectNos : [],
        pendingRecovery: Array.isArray(res.data.pendingRecovery) ? res.data.pendingRecovery : [],
      };
    }
    if (!opts.silent && ctx.state.view === 'commander') refreshViewParts();
  }

  function maybePromptRecovery() {
    if (!ctx || ctx.state.view !== 'commander' || ctx.state.modal) return;
    const pending = cmd.queue.pendingRecovery;
    if (!pending.length || !cmd.queue.bootId || cmd.promptedBootId === cmd.queue.bootId) return;
    cmd.promptedBootId = cmd.queue.bootId;
    ctx.state.modal = {
      type: 'cmd-recovery',
      bootId: cmd.queue.bootId,
      items: pending,
    };
    ctx.renderModal();
  }

  async function loadAll(force = false, silentToast = true) {
    await Promise.all([
      loadDashboard(force, { silent: true }),
      loadRecipes(force, { silent: true }),
      loadProducts(force, { silent: true }),
      loadApprovals(force, { silent: true }),
      loadActivity(force, { silent: true }),
      loadQueue({ silent: true }),
      window.AgentsUI?.loadAgents?.(false, { silent: true, silentToast: true }),
    ]);
    if (ctx.state.view === 'commander') {
      refreshViewParts();
      maybePromptRecovery();
    }
    if (force && !silentToast) ctx.toast('指挥官看板与流水线已刷新');
  }

  function refreshViewParts() {
    if (!ctx || ctx.state.view !== 'commander') return;
    const kpiEl = ctx.$('#cmdKpiSection');
    if (kpiEl) kpiEl.innerHTML = renderKpiSectionHTML();
    const wsEl = ctx.$('#cmdWorkspace');
    if (wsEl) wsEl.innerHTML = renderWorkspaceHTML();
  }

  /* ---------------- Main Page Rendering ---------------- */
  function renderCommanderPage() {
    if (!ctx) return;
    const main = ctx.$('#appMain');
    if (!main) return;

    main.innerHTML = `<div class="commander-stage">
      <section class="hero-card">
        <div class="hero-head">
          <div class="hero-id">
            <span class="hero-icon">${ctx.icon('cpu')}</span>
            <div>
              <h2>MAF 指挥官总控台</h2>
              <p>真实流水线编排、HITL 人工审批与多 Agent 群聊协同指挥中心</p>
            </div>
          </div>
          <div class="cmd-hero-actions">
            <button type="button" class="btn small" data-cmd-action="refresh-all" title="刷新全站看板、任务与审批" ${cmd.dashboardLoading ? 'disabled' : ''}>${ctx.icon('refresh')}<span>刷新</span></button>
            <button type="button" class="btn small" data-cmd-action="open-new-group">${ctx.icon('users')}<span>发起群聊会诊</span></button>
            <button type="button" class="btn primary small" data-cmd-action="open-new-task">${ctx.icon('plus')}<span>新建流水线任务</span></button>
          </div>
        </div>
        <div id="heroComposerWrap">${window.AgentsUI ? window.AgentsUI.renderHeroComposerHTML() : ''}</div>
        <div class="adhoc-row">
          <span class="adhoc-label">快捷单品任务：</span>
          ${ADHOC_TASKS.map((task) => `<button type="button" class="adhoc-chip" data-action="dispatch" data-text="${ctx.esc(task.cmd)}">${ctx.icon(task.icon)}<span>${ctx.esc(task.title)}</span></button>`).join('')}
        </div>
      </section>

      <section id="cmdKpiSection" class="cmd-kpi-section">${renderKpiSectionHTML()}</section>

      <section id="cmdWorkspace" class="cmd-workspace">${renderWorkspaceHTML()}</section>

      <section class="block">
        <div class="block-head">
          <h3>${ctx.icon('bot', 'emerald')}专职 Agent 矩阵（点击前往 Agent 矩阵配置模型 / MCP / Skills / 记忆体）</h3>
        </div>
        <div class="agent-matrix" id="commanderAgentMatrix">${window.AgentsUI ? window.AgentsUI.renderCommanderMatrix() : ''}</div>
      </section>
    </div>`;

    loadAll(false, true);
    startPolling();
  }

  function renderKpiSectionHTML() {
    if (cmd.dashboardLoading && !cmd.dashboard) {
      return '<div class="ag-card"><div class="empty-line"><span class="spinner"></span>正在读取经营与审批看板 (/api/business/dashboard)…</div></div>';
    }
    if (cmd.dashboardError && !cmd.dashboard) {
      return `<div class="ag-card"><div class="empty-line">${ctx.esc(cmd.dashboardError)}</div></div>`;
    }
    const kpis = Array.isArray(cmd.dashboard?.kpis) ? cmd.dashboard.kpis : [];
    const pipeline = Array.isArray(cmd.dashboard?.pipeline) ? cmd.dashboard.pipeline : [];
    if (!kpis.length) return '';

    return `<div class="cmd-kpi-grid">
      ${kpis.map((k) => {
        const isHitl = k.id === 'hitl';
        const Tag = isHitl ? 'button' : 'div';
        return `<${Tag} ${isHitl ? 'type="button" data-cmd-action="goto-hitl"' : ''} class="cmd-kpi-card ${k.warn ? 'is-warn' : ''} ${isHitl ? 'is-clickable' : ''}">
          <div class="cmd-kpi-top">
            <span class="cmd-kpi-label">${ctx.esc(k.label)}</span>
            ${isHitl ? '<span class="cmd-kpi-link">查看队列 →</span>' : ''}
          </div>
          <div class="cmd-kpi-val">
            ${k.prefix ? `<span class="cmd-kpi-prefix">${ctx.esc(k.prefix)}</span>` : ''}
            <b>${ctx.esc(k.value)}</b>
            ${k.unit ? `<span class="cmd-kpi-unit">${ctx.esc(k.unit)}</span>` : ''}
          </div>
          <div class="cmd-kpi-meta">${ctx.esc(k.meta || '')}</div>
        </${Tag}>`;
      }).join('')}
    </div>
    ${pipeline.length ? `<div class="cmd-funnel-bar">
      <span class="cmd-funnel-title">商品阶段分布</span>
      <div class="cmd-funnel-items">
        ${pipeline.map((p) => `<span class="cmd-funnel-chip ag-tone-${ctx.esc(p.tone || 'slate')}">
          <span>${ctx.esc(p.label)}</span><b>${Number(p.count) || 0}</b>
        </span>`).join('')}
      </div>
    </div>` : ''}`;
  }

  function renderWorkspaceHTML() {
    const activeTasksCount = cmd.products.filter((p) => p.pipelineId && p.rawStatus !== 'archived' && p.stageStatus !== 'completed' && p.stageStatus !== 'cancelled').length;
    const pendingApprovalsCount = cmd.approvals.filter((a) => a.status === 'pending').length;

    const tabs = [
      { key: 'tasks', label: '流水线任务', badge: activeTasksCount ? `${activeTasksCount}` : `${cmd.products.length}` },
      { key: 'approvals', label: '待我审批', badge: pendingApprovalsCount ? `${pendingApprovalsCount}` : `${cmd.approvals.length}`, warn: pendingApprovalsCount > 0 },
      { key: 'activity', label: '协同动态', badge: cmd.activity.length ? `${cmd.activity.length}` : '' },
      { key: 'recipes', label: '配方目录', badge: cmd.recipes.length ? `${cmd.recipes.length}` : '' },
    ];

    let bodyHTML = '';
    if (cmd.tab === 'tasks') bodyHTML = renderTasksTabHTML();
    else if (cmd.tab === 'approvals') bodyHTML = renderApprovalsTabHTML();
    else if (cmd.tab === 'activity') bodyHTML = renderActivityTabHTML();
    else bodyHTML = renderRecipesTabHTML();

    return `<div class="cmd-panel">
      <nav class="ag-tabs" role="tablist" aria-label="指挥官工作区">
        ${tabs.map((t) => `<button type="button" class="ag-tab ${cmd.tab === t.key ? 'active' : ''}" role="tab" aria-selected="${cmd.tab === t.key ? 'true' : 'false'}" data-cmd-action="set-tab" data-cmd-tab="${t.key}">
          <span>${t.label}</span>
          ${t.badge ? `<em class="ag-tab-badge ${t.warn ? 'is-warn' : ''}">${ctx.esc(t.badge)}</em>` : ''}
        </button>`).join('')}
      </nav>
      <div class="cmd-panel-body">${bodyHTML}</div>
    </div>`;
  }

  /* ---------------- Tab 1: Pipeline Tasks ---------------- */
  function filteredTasks() {
    const q = String(cmd.taskSearch || '').trim().toLowerCase();
    return cmd.products.filter((p) => {
      const archived = p.rawStatus === 'archived';
      const finished = p.stageStatus === 'completed' || p.stageStatus === 'cancelled';
      if (cmd.taskFilter === 'active' && (archived || finished)) return false;
      if (cmd.taskFilter === 'completed' && (!finished || archived)) return false;
      if (cmd.taskFilter === 'archived' && !archived) return false;
      if (!q) return true;
      return [p.id, p.name, p.category, p.pipelineName, p.currentStageName].some((v) => String(v || '').toLowerCase().includes(q));
    });
  }

  function renderQueueBarHTML() {
    const running = cmd.queue.runningProjectNo;
    const queued = cmd.queue.queuedProjectNos || [];
    const paused = !!cmd.queue.paused;
    const dotCls = paused ? 'is-paused' : running || queued.length ? 'is-busy' : '';
    const summary = running
      ? `正在执行：<code>${ctx.esc(running)}</code>`
      : queued.length
        ? '准备调度下一条任务…'
        : '执行通道空闲（新建任务可勾选多道/单道工序自动入队）';
    return `<div class="cmd-queue-bar">
      <div class="cmd-queue-info">
        <span class="cmd-queue-dot ${dotCls}"></span>
        <b>后台任务队列（FIFO）</b>
        <span>${summary}</span>
        <span class="ag-meta-pill">排队：${queued.length} 条</span>
        ${paused ? '<span class="mcp-status-pill is-warn">队列已暂停</span>' : ''}
      </div>
      <div class="ag-inline-actions">
        ${cmd.queue.pendingRecovery.length ? `<button type="button" class="user-act-btn" data-cmd-action="open-recovery">待恢复旧任务(${cmd.queue.pendingRecovery.length})</button>` : ''}
        <button type="button" class="user-act-btn" data-cmd-action="toggle-queue">${paused ? '恢复队列' : '暂停队列'}</button>
      </div>
    </div>`;
  }

  function renderTasksTabHTML() {
    if (cmd.productsLoading && !cmd.productsLoaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取商品流水线任务…</div>';
    }
    if (cmd.productsError && !cmd.productsLoaded) {
      return `<div class="empty-line">${ctx.esc(cmd.productsError)}</div>`;
    }
    const list = filteredTasks();

    return `<div class="ag-stack">
      ${renderQueueBarHTML()}
      <div class="ag-toolbar">
        <div class="ag-filter-pills">
          ${[['active', '进行中'], ['completed', '已结束'], ['archived', '已归档'], ['all', '全部']].map(([k, label]) => `
            <button type="button" class="ag-pill-btn ${cmd.taskFilter === k ? 'active' : ''}" data-cmd-action="filter-tasks" data-status="${k}">${label}</button>
          `).join('')}
        </div>
        <div class="ag-inline-actions">
          <div class="mcp-search-wrap ag-toolbar-search-sm">
            ${ctx.icon('search', 'mcp-search-icon')}
            <input id="cmdTaskSearch" type="text" class="mcp-search-input" value="${ctx.esc(cmd.taskSearch)}" placeholder="搜索任务名或编号…" autocomplete="off">
          </div>
          <button type="button" class="btn small" data-cmd-action="refresh-tasks">${ctx.icon('refresh')}<span>刷新</span></button>
          <button type="button" class="btn primary small" data-cmd-action="open-new-task">${ctx.icon('plus')}<span>新建任务</span></button>
        </div>
      </div>

      <div id="cmdTaskListWrap">${renderTaskListBodyHTML(list)}</div>
    </div>`;
  }

  function renderTaskListBodyHTML(list) {
    if (list.length) {
      return `<div class="ag-stack">${list.map((p) => renderTaskCardHTML(p)).join('')}</div>`;
    }
    return `<div class="empty-line">${cmd.products.length ? '当前筛选下没有匹配的流水线任务。' : '暂无流水线任务，点击「新建任务」或从配方目录发起。'}</div>`;
  }

  function resolveEffectiveStages(recipe, selectedStages) {
    const all = Array.isArray(recipe?.stages) ? recipe.stages : [];
    if (!Array.isArray(selectedStages) || !selectedStages.length) return all;
    return selectedStages.map((code) => all.find((s) => s.code === code) || { code, name: code, type: 'auto' });
  }

  function renderTaskCardHTML(p) {
    const isPersonal = p.taskOrigin === 'personal' || !p.pipelineId;
    const st = String(p.stageStatus || 'pending').toLowerCase();
    const stMeta = STAGE_STATUS_META[st] || { label: st, cls: 'is-muted' };
    const archived = p.rawStatus === 'archived';
    const busy = cmd.taskBusyId === p.id;
    const recipe = p.pipelineId ? cmd.recipes.find((r) => r.pipelineId === p.pipelineId) : null;
    const stages = resolveEffectiveStages(recipe, p.selectedStages);
    const currentIdx = stages.findIndex((s) => s.code === p.currentStage);
    const isQueuedRunning = cmd.queue.runningProjectNo === p.id;
    const queuePos = (cmd.queue.queuedProjectNos || []).indexOf(p.id);
    const isCustomSlice = Array.isArray(p.selectedStages) && p.selectedStages.length > 0;

    return `<article class="ag-card cmd-task-card">
      <div class="ag-card-head">
        <div>
          <div class="ag-inline-title">
            <h3>${ctx.esc(p.name)}</h3>
            <code class="ag-key-pill">${ctx.esc(p.id)}</code>
            ${p.pipelineName ? `<span class="ag-meta-pill is-accent">${ctx.esc(p.pipelineName)}</span>` : '<span class="ag-meta-pill">个人采集任务</span>'}
            ${isCustomSlice ? `<span class="ag-meta-pill">自选 ${stages.length} 步</span>` : ''}
            ${p.parentProjectNo ? `<span class="ag-meta-pill">派生自 ${ctx.esc(p.parentProjectNo)}</span>` : ''}
            ${!isPersonal ? `<span class="mcp-status-pill ${stMeta.cls}">${ctx.esc(stMeta.label)}</span>` : ''}
            ${isQueuedRunning ? '<span class="mcp-status-pill is-ok">队列执行中…</span>' : ''}
            ${!isQueuedRunning && queuePos >= 0 ? `<span class="ag-meta-pill is-accent">排队中 #${queuePos + 1}</span>` : ''}
            ${archived ? '<span class="ag-meta-pill">已归档</span>' : ''}
          </div>
          <div class="ag-mem-meta">
            ${p.category ? `<span>类目：${ctx.esc(p.category)}</span>` : ''}
            ${p.taskParams?.categoryId ? `<span>类目ID：<code>${ctx.esc(p.taskParams.categoryId)}</code></span>` : ''}
            <span>渠道：${ctx.esc(p.channel || '未上架')}</span>
            <span>状态：${ctx.esc(p.status || p.rawStatus || '—')}</span>
            ${p.stageTotal ? `<span>工序：${p.stageIndex}/${p.stageTotal} · ${ctx.esc(p.currentStageName || p.currentStage || '')}</span>` : ''}
            <span>更新：${ctx.esc(fmtTime(p.updatedAt))}</span>
          </div>
        </div>
        <div class="ag-inline-actions">
          ${renderTaskButtonsHTML(p, isPersonal, st, archived, busy, isQueuedRunning, queuePos)}
        </div>
      </div>

      ${!isPersonal && stages.length ? `<div class="cmd-stage-track">
        ${stages.map((stage, idx) => {
          let cls = 'is-todo';
          if (st === 'completed' || (currentIdx >= 0 && idx < currentIdx)) cls = 'is-done';
          else if (idx === currentIdx) cls = st === 'waiting_human' ? 'is-wait' : st === 'failed' || st === 'cancelled' ? 'is-fail' : 'is-now';
          return `${idx > 0 ? '<span class="cmd-stage-arrow">→</span>' : ''}
            <span class="cmd-stage-node ${cls}" title="${ctx.esc(stage.code)}${stage.agent ? ` · ${stage.agent}` : ''}">
              ${stage.type === 'hitl_gate' ? '⛩ ' : ''}${ctx.esc(stage.name || stage.code)}
            </span>`;
        }).join('')}
      </div>` : ''}

      ${p.taskPrompt ? `<div class="ag-card-note">附加要求：${ctx.esc(p.taskPrompt)}</div>` : ''}
      ${p.stageNote ? `<div class="ag-card-note">${ctx.esc(p.stageNote)}</div>` : ''}
    </article>`;
  }

  function renderTaskButtonsHTML(p, isPersonal, st, archived, busy, isQueuedRunning, queuePos) {
    if (isPersonal) return '<span class="ag-card-note">仅选品容器</span>';
    if (archived) {
      return `<button type="button" class="user-act-btn danger" data-cmd-action="pipe-op" data-op="delete" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>${ctx.icon('trash')}<span>彻底删除</span></button>`;
    }
    const btns = [];
    if (st === 'waiting_human') {
      btns.push(`<button type="button" class="btn primary small" data-cmd-action="pipe-op" data-op="approve" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>通过闸口</button>`);
      btns.push(`<button type="button" class="user-act-btn danger" data-cmd-action="pipe-op" data-op="reject" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>驳回</button>`);
    } else if (st === 'paused') {
      btns.push(`<button type="button" class="btn primary small" data-cmd-action="pipe-op" data-op="resume" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>恢复</button>`);
    } else if (st !== 'completed' && st !== 'cancelled') {
      if (!isQueuedRunning && queuePos < 0 && (st === 'pending' || st === 'failed' || st === 'blocked')) {
        btns.push(`<button type="button" class="user-act-btn" data-cmd-action="pipe-op" data-op="enqueue" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>加入队列</button>`);
      }
      btns.push(`<button type="button" class="btn primary small" data-cmd-action="pipe-op" data-op="advance" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>立即推进</button>`);
      btns.push(`<button type="button" class="user-act-btn" data-cmd-action="pipe-op" data-op="complete" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>完成当前步</button>`);
      btns.push(`<button type="button" class="user-act-btn" data-cmd-action="pipe-op" data-op="pause" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>暂停</button>`);
    }
    btns.push(`<button type="button" class="user-act-btn" data-cmd-action="derive-task" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>派生下一步</button>`);
    if (st !== 'completed' && st !== 'cancelled') {
      btns.push(`<button type="button" class="user-act-btn danger" data-cmd-action="pipe-op" data-op="cancel" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>终止</button>`);
    } else {
      btns.push(`<button type="button" class="user-act-btn" data-cmd-action="pipe-op" data-op="archive" data-id="${ctx.esc(p.id)}" ${busy ? 'disabled' : ''}>${ctx.icon('archive')}<span>归档</span></button>`);
    }
    return btns.join('');
  }

  /* ---------------- Tab 2: HITL Approvals ---------------- */
  function renderApprovalsTabHTML() {
    if (cmd.approvalsLoading && !cmd.approvalsLoaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取 HITL 人工审批队列…</div>';
    }
    if (cmd.approvalsError && !cmd.approvalsLoaded) {
      return `<div class="empty-line">${ctx.esc(cmd.approvalsError)}</div>`;
    }

    const list = cmd.approvals.filter((a) => cmd.approvalFilter === 'all' || a.status === cmd.approvalFilter);
    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="ag-filter-pills">
          ${[['pending', '待审批'], ['approved', '已批准'], ['rejected', '已驳回'], ['all', '全部']].map(([k, label]) => `
            <button type="button" class="ag-pill-btn ${cmd.approvalFilter === k ? 'active' : ''}" data-cmd-action="filter-approvals" data-status="${k}">${label}</button>
          `).join('')}
        </div>
        <button type="button" class="btn small" data-cmd-action="refresh-approvals">${ctx.icon('refresh')}<span>刷新审批</span></button>
      </div>

      <div class="cmd-hitl-notice">
        ${ctx.icon('shield')}
        <span>治理口径：不可逆与写入操作必须由人工决策；批准后服务端不自动偷跑，请在 Agent 对话中确认继续执行即可真正调用工具。</span>
      </div>

      ${list.length ? `<div class="ag-stack">
        ${list.map((item) => {
          const stMeta = APPROVAL_STATUS_META[item.status] || { label: item.status, cls: 'is-muted' };
          const isPending = item.status === 'pending';
          const busy = cmd.approvalBusyId === item.id;
          const riskCls = item.risk === 'irreversible' ? 'is-danger' : 'is-warn';
          const hl = cmd.highlightApprovalId && String(cmd.highlightApprovalId) === String(item.id);
          return `<article class="ag-card cmd-approval-card ${hl ? 'is-highlight' : ''}">
            <div class="ag-card-head">
              <div>
                <div class="ag-inline-title">
                  <h3>${ctx.esc(item.serverId)}.${ctx.esc(item.toolName)}</h3>
                  <span class="ag-risk-pill ${riskCls}">${ctx.esc(item.risk === 'irreversible' ? '不可逆' : '写入')}</span>
                  <span class="mcp-status-pill ${stMeta.cls}">${ctx.esc(stMeta.label)}</span>
                </div>
                <div class="ag-mem-meta">
                  <span>发起角色：${ctx.esc(agentLabel(item.agentKey))}</span>
                  <span>操作 ID：<code>${ctx.esc(item.operationId)}</code></span>
                  <span>创建：${ctx.esc(fmtTime(item.createdAt))}</span>
                  ${item.decidedAt ? `<span>决策：${ctx.esc(fmtTime(item.decidedAt))}</span>` : ''}
                </div>
              </div>
              <code class="ag-key-pill">${ctx.esc(item.id)}</code>
            </div>

            <details class="ag-chat-trace">
              <summary>查看调用参数 JSON</summary>
              <pre class="ag-prompt-pre expanded" style="margin-top:6px">${ctx.esc(prettyJson(item.argumentsJson))}</pre>
            </details>

            ${isPending ? `<div class="cmd-approval-actions">
              <input type="text" class="mcp-input cmd-approval-note" data-approval-note="${ctx.esc(item.id)}" placeholder="审批备注（可选，例如：核对成本无误同意执行）">
              <button type="button" class="user-act-btn danger" data-cmd-action="decide-approval" data-decision="reject" data-id="${ctx.esc(item.id)}" ${busy ? 'disabled' : ''}>驳回</button>
              <button type="button" class="btn primary small" data-cmd-action="decide-approval" data-decision="approve" data-id="${ctx.esc(item.id)}" ${busy ? 'disabled' : ''}>批准执行</button>
            </div>` : (item.note ? `<div class="ag-card-note">审批备注：${ctx.esc(item.note)}</div>` : '')}
          </article>`;
        }).join('')}
      </div>` : `<div class="empty-line">${cmd.approvalFilter === 'pending' ? '当前没有待审批的 HITL 请求。' : '当前筛选下没有审批记录。'}</div>`}
    </div>`;
  }

  /* ---------------- Tab 3: Activity Feed ---------------- */
  function renderActivityTabHTML() {
    if (cmd.activityLoading && !cmd.activityLoaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取协同动态…</div>';
    }
    if (cmd.activityError && !cmd.activityLoaded) {
      return `<div class="empty-line">${ctx.esc(cmd.activityError)}</div>`;
    }
    const list = cmd.activity.filter((i) => cmd.activityFilter === 'all' || i.kind === cmd.activityFilter);

    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="ag-filter-pills">
          ${[['all', '全部'], ['agent', 'Agent 会话'], ['pipeline', '流水线状态']].map(([k, label]) => `
            <button type="button" class="ag-pill-btn ${cmd.activityFilter === k ? 'active' : ''}" data-cmd-action="filter-activity" data-kind="${k}">${label}</button>
          `).join('')}
        </div>
        <button type="button" class="btn small" data-cmd-action="refresh-activity">${ctx.icon('refresh')}<span>刷新动态</span></button>
      </div>

      ${list.length ? `<div class="cmd-activity-list">
        ${list.map((item) => {
          const isPipeline = item.kind === 'pipeline';
          return `<div class="cmd-activity-item">
            <span class="cmd-act-icon ${isPipeline ? 'is-pipe' : 'is-agent'}">${ctx.icon(isPipeline ? 'workflow' : 'messageSquare')}</span>
            <div class="cmd-act-body">
              <div class="cmd-act-head">
                <b>${ctx.esc(isPipeline ? '流水线状态' : agentLabel(item.agentKey))}</b>
                <span class="ag-meta-pill">${ctx.esc(item.role || item.kind)}</span>
                <span class="cmd-act-time">${ctx.esc(fmtTime(item.at))}</span>
              </div>
              <div class="cmd-act-text">${ctx.esc(item.text)}</div>
            </div>
          </div>`;
        }).join('')}
      </div>` : '<div class="empty-line">暂无近期协同与流水线动态记录。</div>'}
    </div>`;
  }

  /* ---------------- Tab 4: Pipeline Recipes ---------------- */
  function renderRecipesTabHTML() {
    if (cmd.recipesLoading && !cmd.recipesLoaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取工作流配方…</div>';
    }
    if (cmd.recipesError && !cmd.recipesLoaded) {
      return `<div class="empty-line">${ctx.esc(cmd.recipesError)}</div>`;
    }

    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="ag-toolbar-info">
          <b>工作流配方（pipelines/*.yaml）</b>
          <span>共 ${cmd.recipes.length} 个配方（纯可视化表单编辑，保存热生效）</span>
        </div>
        <div class="ag-inline-actions">
          <button type="button" class="btn small" data-cmd-action="refresh-recipes">${ctx.icon('refresh')}<span>刷新</span></button>
          <button type="button" class="btn primary small" data-cmd-action="new-recipe">${ctx.icon('plus')}<span>新建配方</span></button>
        </div>
      </div>

      ${cmd.recipeIssues.length ? `<div class="mcp-alert">${cmd.recipeIssues.slice(0, 4).map((i) => `${ctx.esc(i.level || 'warn')}: ${ctx.esc(i.message || '')}`).join('<br>')}</div>` : ''}

      ${cmd.recipes.length ? `<div class="ag-stack">
        ${cmd.recipes.map((r) => {
          const stages = Array.isArray(r.stages) ? r.stages : [];
          const busy = cmd.recipeBusyId === r.pipelineId;
          return `<article class="ag-card cmd-recipe-card">
            <div class="ag-card-head">
              <div>
                <div class="ag-inline-title">
                  <h3>${ctx.esc(r.name)}</h3>
                  <code class="ag-key-pill">${ctx.esc(r.pipelineId)}</code>
                  <span class="ag-meta-pill">来源：${ctx.esc(r.triggerSource || '—')}</span>
                  <span class="mcp-status-pill ${r.enabled ? 'is-ok' : 'is-muted'}">${r.enabled ? '已启用' : '已停用'}</span>
                </div>
                <p class="ag-card-note">${ctx.esc(r.description || '无描述')}</p>
              </div>
              <div class="ag-inline-actions">
                <button type="button" class="switch ${r.enabled ? 'on' : ''}" data-cmd-action="toggle-recipe" data-id="${ctx.esc(r.pipelineId)}" ${busy ? 'disabled' : ''} aria-label="${r.enabled ? '停用配方' : '启用配方'}"></button>
                <button type="button" class="btn primary small" data-cmd-action="new-task-from-recipe" data-id="${ctx.esc(r.pipelineId)}">${ctx.icon('play')}<span>发起任务</span></button>
                <button type="button" class="user-act-btn" data-cmd-action="edit-recipe" data-id="${ctx.esc(r.pipelineId)}" ${busy ? 'disabled' : ''}>${ctx.icon('edit')}<span>编辑</span></button>
                <button type="button" class="user-act-btn danger" data-cmd-action="delete-recipe" data-id="${ctx.esc(r.pipelineId)}" ${busy ? 'disabled' : ''}>${ctx.icon('trash')}</button>
              </div>
            </div>
            <div class="cmd-stage-track">
              ${stages.map((s, idx) => `${idx > 0 ? '<span class="cmd-stage-arrow">→</span>' : ''}
                <span class="cmd-stage-node is-recipe">
                  ${s.type === 'hitl_gate' ? '⛩ ' : ''}${ctx.esc(s.name || s.code)}
                  ${s.agent ? `<em>${ctx.esc(s.agent)}</em>` : ''}
                </span>`).join('')}
            </div>
          </article>`;
        }).join('')}
      </div>` : '<div class="empty-line">暂无工作流配方，点击「新建配方」添加。</div>'}
    </div>`;
  }

  /* ---------------- Modals ---------------- */
  function buildDefaultRecipeStages() {
    return [
      { code: 'step_1', name: '选品初筛', type: 'auto', agent: 'scout', skill: '', mode: '', autoRule: '', requireHuman: true },
      { code: 'gate_1', name: '人工确认闸口', type: 'hitl_gate', agent: 'commander', skill: '', mode: '', autoRule: '预估毛利 ≥ 20% 且无侵权风险', requireHuman: true },
    ];
  }

  function renderRecipeStagesEditorHTML(stages) {
    const agents = window.AgentsUI?.getAgents?.() || [];
    return stages.map((st, idx) => `<div class="cmd-stage-row" data-stage-idx="${idx}">
      <div class="cmd-stage-row-head">
        <span class="ag-meta-pill">工序 ${idx + 1}</span>
        <div class="ag-inline-actions">
          <button type="button" class="user-act-btn" data-cmd-action="stage-up" data-idx="${idx}" ${idx === 0 ? 'disabled' : ''}>上移</button>
          <button type="button" class="user-act-btn" data-cmd-action="stage-down" data-idx="${idx}" ${idx === stages.length - 1 ? 'disabled' : ''}>下移</button>
          <button type="button" class="user-act-btn danger" data-cmd-action="stage-del" data-idx="${idx}" ${stages.length <= 1 ? 'disabled' : ''}>${ctx.icon('trash')}</button>
        </div>
      </div>
      <div class="ag-grid3">
        <div class="field">
          <label>节点代号 (code)</label>
          <input class="text-input mono cmd-st-field" data-idx="${idx}" data-field="code" value="${ctx.esc(st.code || '')}" placeholder="如 scout_ingest">
        </div>
        <div class="field">
          <label>显示名称</label>
          <input class="text-input cmd-st-field" data-idx="${idx}" data-field="name" value="${ctx.esc(st.name || '')}" placeholder="如 选品初筛">
        </div>
        <div class="field">
          <label>节点类型</label>
          <select class="text-input cmd-st-field" data-idx="${idx}" data-field="type">
            <option value="auto"${st.type !== 'hitl_gate' ? ' selected' : ''}>自动执行 (auto)</option>
            <option value="hitl_gate"${st.type === 'hitl_gate' ? ' selected' : ''}>人工审批闸口 (hitl_gate)</option>
          </select>
        </div>
      </div>
      <div class="ag-grid3">
        <div class="field">
          <label>负责 Agent</label>
          <select class="text-input cmd-st-field" data-idx="${idx}" data-field="agent">
            <option value="">不指定（人工完成）</option>
            ${agents.map((a) => `<option value="${ctx.esc(a.key)}"${a.key === st.agent ? ' selected' : ''}>${ctx.esc(a.displayName || a.name)} (${ctx.esc(a.key)})</option>`).join('')}
          </select>
        </div>
        <div class="field">
          <label>绑定 Skill（可选）</label>
          <input class="text-input mono cmd-st-field" data-idx="${idx}" data-field="skill" value="${ctx.esc(st.skill || '')}" placeholder="如 compass-nine-rank-sop">
        </div>
        <div class="field">
          <label>执行模式 / 口径</label>
          <input class="text-input cmd-st-field" data-idx="${idx}" data-field="autoRule" value="${ctx.esc(st.autoRule || '')}" placeholder="${st.type === 'hitl_gate' ? '人工放行口径' : '可选规则说明'}">
        </div>
      </div>
    </div>`).join('');
  }

  function createTaskModalDraft(opts = {}) {
    const recipes = cmd.recipes;
    const defaultId = opts.pipelineId || recipes.find((r) => r.enabled)?.pipelineId || recipes[0]?.pipelineId || '';
    const recipe = recipes.find((r) => r.pipelineId === defaultId) || recipes[0] || null;
    const allCodes = (recipe?.stages || []).map((s) => s.code);
    return {
      title: opts.title || '',
      pipelineId: defaultId,
      triggerSource: recipe?.triggerSource || '',
      batchId: opts.batchId || '',
      parentProjectNo: opts.parentProjectNo || '',
      selectedStages: Array.isArray(opts.selectedStages) && opts.selectedStages.length ? [...opts.selectedStages] : allCodes,
      taskParams: opts.taskParams && typeof opts.taskParams === 'object' ? { ...opts.taskParams } : {},
      taskPrompt: opts.taskPrompt || '',
      autoEnqueue: opts.autoEnqueue !== false,
      catOpen: false,
      catPath: [],
      catFilter: '',
    };
  }

  function findCompassNodeTrail(roots, targetId, trail = []) {
    for (const n of roots || []) {
      const next = [...trail, n];
      if (String(n.id) === String(targetId)) return next;
      const hit = findCompassNodeTrail(n.children, targetId, next);
      if (hit) return hit;
    }
    return null;
  }

  function flattenCompassNodes(roots, out = []) {
    for (const n of roots || []) {
      out.push(n);
      if (Array.isArray(n.children) && n.children.length) flattenCompassNodes(n.children, out);
    }
    return out;
  }

  function stageNeedsSelectionInput(recipe, selectedCodes) {
    if (!recipe || !Array.isArray(recipe.stages)) return false;
    const chosen = new Set(selectedCodes || []);
    return recipe.stages.some((s) => chosen.has(s.code) && (s.code === 'scout_ingest' || s.agent === 'scout'));
  }

  function renderCompassCascaderHTML(draft) {
    const roots = cmd.compassTree || [];
    const hasTree = roots.length > 0;
    const tp = draft.taskParams || {};
    const selectedLabel = tp.categoryPath
      ? `${tp.categoryPath}${tp.categoryIsLeaf === false ? '（含全部下级）' : ''}`
      : '';
    const filterVal = String(draft.catFilter || '').trim().toLowerCase();

    let panelHTML = '';
    if (draft.catOpen) {
      if (!hasTree) {
        panelHTML = `<div class="cmd-cascader-panel"><div class="ag-card-note">暂无实时类目树，请先点击右侧「同步类目」从当前店铺罗盘拉取。</div></div>`;
      } else if (filterVal) {
        const hits = flattenCompassNodes(roots)
          .filter((n) => String(n.path || n.name || '').toLowerCase().includes(filterVal) || String(n.id || '').includes(filterVal))
          .slice(0, 30);
        panelHTML = `<div class="cmd-cascader-panel">
          <input id="cmdCatFilter" class="text-input" value="${ctx.esc(draft.catFilter)}" placeholder="输入类目关键词过滤（如 宠物、服装）…" autocomplete="off">
          <div class="cmd-cascader-hits">
            ${hits.map((h) => `<button type="button" class="cmd-cascader-hit" data-cmd-action="cat-pick-hit" data-id="${ctx.esc(h.id)}">
              <span>${ctx.esc(h.path || h.name)}</span>
              <span class="ag-meta-pill">${h.isLeaf ? '叶子' : '父级'}</span>
            </button>`).join('') || '<div class="ag-card-note">未找到匹配类目，可清空搜索框或换关键词。</div>'}
          </div>
        </div>`;
      } else {
        const columns = [{ parentNode: null, nodes: roots }];
        let curList = roots;
        for (const nodeId of draft.catPath || []) {
          const hit = curList.find((n) => String(n.id) === String(nodeId));
          if (!hit || !Array.isArray(hit.children) || !hit.children.length) break;
          columns.push({ parentNode: hit, nodes: hit.children });
          curList = hit.children;
        }
        panelHTML = `<div class="cmd-cascader-panel">
          <input id="cmdCatFilter" class="text-input" value="${ctx.esc(draft.catFilter)}" placeholder="输入类目关键词快速定位（父级/叶子均可选）…" autocomplete="off">
          <div class="cmd-cascader-cols">
            ${columns.map((col, colIdx) => `<div class="cmd-cascader-col">
              ${col.parentNode ? `<button type="button" class="cmd-cascader-item cmd-cascader-all ${String(tp.categoryId || '') === String(col.parentNode.id) ? 'is-selected' : ''}" data-cmd-action="cat-select-parent" data-id="${ctx.esc(col.parentNode.id)}">
                <span>全部（选此父级：${ctx.esc(col.parentNode.name)}）</span>
              </button>` : ''}
              ${col.nodes.map((n) => {
                const isLeaf = !Array.isArray(n.children) || !n.children.length;
                const onPath = String((draft.catPath || [])[colIdx] || '') === String(n.id);
                const selected = String(tp.categoryId || '') === String(n.id);
                return `<button type="button" class="cmd-cascader-item ${onPath ? 'is-active' : ''} ${selected ? 'is-selected' : ''}" data-cmd-action="cat-node" data-id="${ctx.esc(n.id)}" data-col="${colIdx}">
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
      <label>抖店罗盘类目（实时店铺类目 · 支持选父级全部或下钻到叶子）</label>
      <div class="cmd-cat-row">
        <div class="cmd-cascader">
          <button type="button" class="cmd-cascader-trigger" data-cmd-action="cat-toggle">
            <span class="${selectedLabel ? 'cmd-cascader-val' : 'cmd-cascader-placeholder'}">
              ${selectedLabel ? ctx.esc(selectedLabel) : (hasTree ? '点击展开多级类目选择（父级/叶子均可）' : '请先点击右侧「同步类目」')}
            </span>
            <span class="cmd-cascader-tools">
              ${tp.categoryId ? '<span class="cmd-cascader-clear" data-cmd-action="cat-clear" title="清除类目">×</span>' : ''}
              <span>▾</span>
            </span>
          </button>
          ${panelHTML}
        </div>
        <button type="button" class="btn small" data-cmd-action="sync-compass-cats" ${cmd.compassSyncing ? 'disabled' : ''}>
          ${ctx.icon('refresh')}<span>${cmd.compassSyncing ? '同步中…' : '同步类目'}</span>
        </button>
      </div>
      ${cmd.compassSyncedAt
        ? `<div class="field-hint">已同步 ${roots.length} 个一级类目 / ${cmd.compassLeafCount} 个叶子节点（时间 ${ctx.esc(fmtTime(cmd.compassSyncedAt))}）${tp.categoryId ? ` · 当前 ID：<code>${ctx.esc(tp.categoryId)}</code>` : ''}</div>`
        : (cmd.compassError
          ? `<div class="field-hint" style="color:#f87171">${ctx.esc(cmd.compassError)}</div>`
          : '<div class="field-hint">类目树不持久化；每次点击「同步类目」都会实时拉取当前店铺经营类目。</div>')}
    </div>`;
  }

  const SOURCE_INPUT_ADAPTERS = {
    douyin_compass(draft) {
      return renderCompassCascaderHTML(draft);
    },
    jushuitan(draft) {
      const tp = draft.taskParams || {};
      return `<div class="mcp-grid2">
        <div class="field">
          <label for="cmdSrcWarehouse">聚水潭货盘 / 仓库（可选）</label>
          <input id="cmdSrcWarehouse" class="text-input cmd-src-param" data-param="warehouse" value="${ctx.esc(tp.warehouse || '')}" placeholder="如：默认主仓">
        </div>
        <div class="field">
          <label for="cmdSrcKeyword">货盘筛选关键词（可选）</label>
          <input id="cmdSrcKeyword" class="text-input cmd-src-param" data-param="keyword" value="${ctx.esc(tp.keyword || '')}" placeholder="如：秋季外套 / 库存≥50">
        </div>
      </div>`;
    },
    default(draft, recipe) {
      const tp = draft.taskParams || {};
      return `<div class="field">
        <label for="cmdSrcNotes">${ctx.esc(recipe?.triggerSource || '选品来源')} 采集范围 / 参数（可选）</label>
        <input id="cmdSrcNotes" class="text-input cmd-src-param" data-param="sourceNotes" value="${ctx.esc(tp.sourceNotes || '')}" placeholder="可选填该选品渠道的目标品类、URL 或过滤条件">
      </div>`;
    },
  };

  function renderSourceParamsHTML(draft, recipe) {
    if (!recipe || !stageNeedsSelectionInput(recipe, draft.selectedStages)) {
      return `<div class="field-hint">当前已跳过选品工序，仅执行后续选中工序，无需填写上游选品来源参数。</div>`;
    }
    const sourceKey = String(recipe.triggerSource || '').trim().toLowerCase();
    const adapter = SOURCE_INPUT_ADAPTERS[sourceKey] || SOURCE_INPUT_ADAPTERS.default;
    return adapter(draft, recipe);
  }

  function renderStagePickerHTML(draft, recipe) {
    const stages = Array.isArray(recipe?.stages) ? recipe.stages : [];
    if (!stages.length) return '<div class="ag-card-note">该配方暂无可用工序</div>';
    const chosen = new Set(draft.selectedStages || []);
    return `<div class="cmd-stage-picker">
      <div class="cmd-stage-presets">
        <span class="cmd-stage-preset-label">工序可拆可合（勾选 1~N 步作为独立任务）：</span>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="all">全流程</button>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="scout">仅选品</button>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="sourcing">仅寻源</button>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="creative">仅内容</button>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="publish">仅上架</button>
        <button type="button" class="user-act-btn" data-cmd-action="stage-preset" data-preset="content_publish">内容+上架</button>
      </div>
      <div class="cmd-stage-check-list">
        ${stages.map((s) => `<label class="cmd-stage-chip">
          <input type="checkbox" class="cmd-task-stage-chk" value="${ctx.esc(s.code)}" ${chosen.has(s.code) ? 'checked' : ''}>
          <span>${s.type === 'hitl_gate' ? '⛩ ' : ''}${ctx.esc(s.name || s.code)}</span>
          ${s.agent ? `<em>${ctx.esc(s.agent)}</em>` : ''}
        </label>`).join('')}
      </div>
    </div>`;
  }

  function refreshNewTaskModalDynamicParts() {
    const m = ctx?.state?.modal;
    if (!m || m.type !== 'cmd-new-task' || !m.taskDraft) return;
    const draft = m.taskDraft;
    const recipe = cmd.recipes.find((r) => r.pipelineId === draft.pipelineId) || cmd.recipes[0] || null;
    const stagesWrap = ctx.$('#cmdStagesPickerWrap');
    if (stagesWrap) stagesWrap.innerHTML = renderStagePickerHTML(draft, recipe);
    const srcWrap = ctx.$('#cmdSourceParamsWrap');
    if (srcWrap) srcWrap.innerHTML = renderSourceParamsHTML(draft, recipe);
  }

  function renderModal() {
    const m = ctx?.state?.modal;
    const root = ctx?.$('#modalRoot');
    if (!m || !root) return false;

    if (m.type === 'cmd-new-task') {
      const recipes = cmd.recipes;
      if (!m.taskDraft) m.taskDraft = createTaskModalDraft(m);
      const draft = m.taskDraft;
      const recipe = recipes.find((r) => r.pipelineId === draft.pipelineId) || recipes[0] || null;
      if (recipe && !draft.pipelineId) draft.pipelineId = recipe.pipelineId;

      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal cmd-modal-xl" data-stop role="dialog" aria-modal="true" aria-labelledby="cmdTaskModalTitle">
          <header class="modal-head">
            <div class="eyebrow">可拆可合流水线任务</div>
            <h2 id="cmdTaskModalTitle">${draft.parentProjectNo ? `派生后续任务（前置 ${ctx.esc(draft.parentProjectNo)}）` : '新建流水线任务'}</h2>
          </header>
          <form id="cmdNewTaskForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="cmdTaskTitle">商品 / 任务标题</label>
                  <input id="cmdTaskTitle" class="text-input" value="${ctx.esc(draft.title || '')}" placeholder="例如：宠物衣服秋冬上新选品" autofocus>
                </div>
                <div class="field">
                  <label for="cmdTaskPipeline">工作流配方（决定选品来源与可用工序）</label>
                  <select id="cmdTaskPipeline" class="text-input">
                    ${recipes.map((r) => `<option value="${ctx.esc(r.pipelineId)}"${r.pipelineId === draft.pipelineId ? ' selected' : ''}>${ctx.esc(r.name)} (${ctx.esc(r.triggerSource || r.pipelineId)} · ${r.stageCount || (r.stages || []).length}步)${r.enabled ? '' : ' [已停用]'}</option>`).join('') || '<option value="">暂无可用配方</option>'}
                  </select>
                </div>
              </div>

              <div class="field">
                <label>执行工序组合</label>
                <div id="cmdStagesPickerWrap">${renderStagePickerHTML(draft, recipe)}</div>
              </div>

              <div id="cmdSourceParamsWrap">${renderSourceParamsHTML(draft, recipe)}</div>

              <div class="mcp-grid2">
                <div class="field">
                  <label for="cmdTaskBatch">批次号（可选）</label>
                  <input id="cmdTaskBatch" class="text-input" value="${ctx.esc(draft.batchId || '')}" placeholder="例如：2026-W48">
                </div>
                <div class="field">
                  <label for="cmdTaskParent">关联前置任务编号（可选）</label>
                  <input id="cmdTaskParent" class="text-input mono" value="${ctx.esc(draft.parentProjectNo || '')}" placeholder="如：T-20261128-01">
                </div>
              </div>

              <div class="field">
                <label for="cmdTaskPrompt">附加任务要求（可选，将注入负责 Agent 上下文）</label>
                <textarea id="cmdTaskPrompt" class="text-input ag-textarea" rows="2" placeholder="例如：跳过 1688 找货，直接按既定规格生成 3 条投流脚本并准备上架">${ctx.esc(draft.taskPrompt || '')}</textarea>
              </div>

              <label class="modal-check">
                <input type="checkbox" id="cmdTaskAutoEnqueue" ${draft.autoEnqueue !== false ? 'checked' : ''}>
                <span>创建后立即加入 FIFO 任务队列，排到后自动执行</span>
              </label>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary" ${recipes.length ? '' : 'disabled'}>创建并入队</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => ctx.$('#cmdTaskTitle')?.focus());
      return true;
    }

    if (m.type === 'cmd-recovery') {
      const items = Array.isArray(m.items) ? m.items : [];
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="cmdRecoveryTitle">
          <header class="modal-head">
            <div class="eyebrow">服务重启未完成任务检测</div>
            <h2 id="cmdRecoveryTitle">检测到 ${items.length} 个未完成的流水线任务，是否继续执行？</h2>
          </header>
          <form id="cmdRecoveryForm">
            <div class="modal-body">
              <p class="ag-card-note" style="margin-bottom:10px">为防止服务重启误跑历史任务，已自动暂停调度。请勾选需要加入队列继续运行的任务，或选择暂不执行。</p>
              <div class="cmd-recovery-list">
                ${items.map((item) => `<label class="cmd-recovery-item">
                  <input type="checkbox" class="cmd-recovery-chk" value="${ctx.esc(item.id)}" checked>
                  <div class="cmd-recovery-body">
                    <div class="cmd-recovery-top">
                      <b>${ctx.esc(item.title)}</b>
                      <code class="ag-key-pill">${ctx.esc(item.id)}</code>
                      ${item.pipelineName ? `<span class="ag-meta-pill is-accent">${ctx.esc(item.pipelineName)}</span>` : ''}
                    </div>
                    <div class="cmd-recovery-meta">
                      <span>当前工序：${ctx.esc(item.currentStageName || item.currentStage || '待开始')}</span>
                      ${item.category ? `<span>类目：${ctx.esc(item.category)}</span>` : ''}
                      <span>更新：${ctx.esc(fmtTime(item.updatedAt))}</span>
                    </div>
                  </div>
                </label>`).join('')}
              </div>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-cmd-action="recovery-dismiss">暂不执行（保留待命）</button>
              <button type="submit" class="btn primary">继续执行选中任务</button>
            </footer>
          </form>
        </div>
      </div>`;
      return true;
    }

    if (m.type === 'cmd-recipe') {
      const isEdit = m.mode === 'edit';
      const draft = m.draft;
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal cmd-modal-xl" data-stop role="dialog" aria-modal="true" aria-labelledby="cmdRecipeModalTitle">
          <header class="modal-head">
            <div class="eyebrow">工作流配方（纯可视化表单）</div>
            <h2 id="cmdRecipeModalTitle">${isEdit ? `编辑配方 · ${ctx.esc(draft.name || draft.pipelineId)}` : '新建工作流配方'}</h2>
          </header>
          <form id="cmdRecipeForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="cmdRecId">配方 ID (pipelineId)</label>
                  <input id="cmdRecId" class="text-input mono ${isEdit ? 'readonly' : ''}" value="${ctx.esc(draft.pipelineId || '')}" placeholder="小写字母/数字/._-，如 summer_fast_flow" ${isEdit ? 'readonly' : 'autofocus'}>
                </div>
                <div class="field">
                  <label for="cmdRecName">配方名称</label>
                  <input id="cmdRecName" class="text-input" value="${ctx.esc(draft.name || '')}" placeholder="例如：夏季快测选品上架流">
                </div>
              </div>
              <div class="mcp-grid2">
                <div class="field">
                  <label for="cmdRecSource">触发来源 (triggerSource)</label>
                  <input id="cmdRecSource" class="text-input mono" value="${ctx.esc(draft.triggerSource || '')}" placeholder="如 douyin_compass / manual / ai_autonomous">
                </div>
                <div class="field">
                  <label for="cmdRecDesc">说明（可选）</label>
                  <input id="cmdRecDesc" class="text-input" value="${ctx.esc(draft.description || '')}" placeholder="一句话说明适用业务链路">
                </div>
              </div>
              <label class="modal-check">
                <input type="checkbox" id="cmdRecEnabled" ${draft.enabled !== false ? 'checked' : ''}>
                <span>启用该配方</span>
              </label>

              <div class="cmd-stages-head">
                <span>工序节点链表（按顺序自动串联 next 指针）</span>
                <button type="button" class="btn small" data-cmd-action="stage-add">${ctx.icon('plus')}<span>添加工序</span></button>
              </div>
              <div class="cmd-stages-list" id="cmdStagesList">
                ${renderRecipeStagesEditorHTML(draft.stages)}
              </div>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">${isEdit ? '保存配方' : '创建配方'}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => (isEdit ? ctx.$('#cmdRecName') : ctx.$('#cmdRecId'))?.focus());
      return true;
    }

    if (m.type === 'cmd-new-group') {
      const agents = (window.AgentsUI?.getAgents?.() || []).filter((a) => a.key !== 'commander' && a.enabled !== false);
      const selected = new Set(m.participants || agents.slice(0, 3).map((a) => a.key));
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="cmdGroupModalTitle">
          <header class="modal-head">
            <div class="eyebrow">多 Agent 群聊会诊</div>
            <h2 id="cmdGroupModalTitle">发起专职 Agent 联席会诊</h2>
          </header>
          <form id="cmdNewGroupForm">
            <div class="modal-body">
              <div class="field">
                <label for="cmdGroupTitle">会诊主题</label>
                <input id="cmdGroupTitle" class="text-input" value="${ctx.esc(m.title || '')}" placeholder="例如：SKU-204 上架前选品与货源成本会诊" autofocus>
              </div>
              <div class="field">
                <label>选择参会专员（指挥官默认主持收敛，最多选 5 位专员）</label>
                <div class="ag-check-chips">
                  ${agents.map((a) => `<label class="ag-check-chip">
                    <input type="checkbox" class="cmd-grp-part-chk" value="${ctx.esc(a.key)}" ${selected.has(a.key) ? 'checked' : ''}>
                    <span>${ctx.esc(a.displayName || a.name)} (${ctx.esc(a.key)})</span>
                  </label>`).join('') || '<span class="ag-card-note">暂无可用专员</span>'}
                </div>
              </div>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">创建并进入群聊</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => ctx.$('#cmdGroupTitle')?.focus());
      return true;
    }

    return false;
  }

  /* ---------------- Actions & Mutations ---------------- */
  async function runPipelineOp(projectNo, op) {
    if (!projectNo || cmd.taskBusyId) return;
    if (op === 'cancel' && !window.confirm(`确定终止任务「${projectNo}」？终止后只能归档，不能继续推进。`)) return;
    if (op === 'delete' && !window.confirm(`确定彻底删除已归档任务「${projectNo}」？`)) return;

    cmd.taskBusyId = projectNo;
    refreshViewParts();

    let method = 'POST';
    let url = `/api/business/products/${encodeURIComponent(projectNo)}/pipeline/${op}`;
    let body = {};
    if (op === 'advance') body = undefined;
    else if (op === 'approve') body = { approved: true, note: '指挥官控制台人工确认通过' };
    else if (op === 'reject') {
      url = `/api/business/products/${encodeURIComponent(projectNo)}/pipeline/approve`;
      body = { approved: false, note: '指挥官控制台人工驳回' };
    } else if (op === 'delete') {
      method = 'DELETE';
      url = `/api/business/products/${encodeURIComponent(projectNo)}/pipeline`;
      body = undefined;
    }

    const res = await ctx.apiRequest(method, url, body);
    cmd.taskBusyId = null;
    if (!res.ok) {
      refreshViewParts();
      ctx.toast(`流水线操作失败：${res.error}`, 'error');
      return;
    }
    await Promise.all([
      loadProducts(true, { silent: true }),
      loadDashboard(true, { silent: true }),
      loadActivity(true, { silent: true }),
      loadQueue({ silent: true }),
    ]);
    refreshViewParts();
    ctx.toast(op === 'enqueue' ? `任务 ${projectNo} 已加入后台 FIFO 执行队列` : `任务 ${projectNo} 已更新`);
  }

  async function decideApproval(id, decision) {
    if (!id || cmd.approvalBusyId) return;
    const noteEl = ctx.$(`[data-approval-note="${CSS.escape ? CSS.escape(id) : id}"]`) || ctx.$$('.cmd-approval-note').find((el) => el.dataset.approvalNote === id);
    const note = noteEl?.value?.trim() || null;
    cmd.approvalBusyId = id;
    refreshViewParts();
    const res = await ctx.apiRequest('POST', `/api/approvals/${encodeURIComponent(id)}/${decision}`, { note });
    cmd.approvalBusyId = null;
    if (!res.ok) {
      refreshViewParts();
      ctx.toast(`审批操作失败：${res.error}`, 'error');
      return;
    }
    await Promise.all([loadApprovals(true, { silent: true }), loadDashboard(true, { silent: true })]);
    refreshViewParts();
    ctx.toast(decision === 'approve' ? '审批已通过；请回到对话确认继续执行对应指令' : '已驳回该审批请求');
  }

  async function gotoApproval(approvalId) {
    cmd.tab = 'approvals';
    cmd.approvalFilter = 'pending';
    cmd.highlightApprovalId = approvalId || '';
    ctx.state.drawer = false;
    ctx.renderDrawer();
    if (ctx.state.view !== 'commander') {
      ctx.showView('commander');
    } else {
      refreshViewParts();
    }
    await loadApprovals(true);
    if (approvalId) {
      const target = cmd.approvals.find((a) => String(a.id) === String(approvalId));
      if (target && target.status !== 'pending') {
        cmd.approvalFilter = 'all';
        refreshViewParts();
      }
    }
  }

  function collectRecipeDraftFromModal() {
    const m = ctx.state.modal;
    if (!m || m.type !== 'cmd-recipe') return null;
    const draft = m.draft;
    draft.pipelineId = String(ctx.$('#cmdRecId')?.value || draft.pipelineId || '').trim();
    draft.name = String(ctx.$('#cmdRecName')?.value || '').trim();
    draft.triggerSource = String(ctx.$('#cmdRecSource')?.value || '').trim();
    draft.description = String(ctx.$('#cmdRecDesc')?.value || '').trim();
    draft.enabled = !!ctx.$('#cmdRecEnabled')?.checked;
    ctx.$$('.cmd-st-field').forEach((el) => {
      const idx = Number(el.dataset.idx);
      const field = el.dataset.field;
      if (draft.stages[idx] && field) draft.stages[idx][field] = el.value;
    });
    return draft;
  }

  /* ---------------- Event Delegation ---------------- */
  function handleClick(event) {
    if (!ctx) return false;
    const actionEl = event.target.closest('[data-cmd-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.cmdAction;

    if (action === 'set-tab') {
      cmd.tab = actionEl.dataset.cmdTab || 'tasks';
      refreshViewParts();
      if (cmd.tab === 'approvals') loadApprovals(false);
      else if (cmd.tab === 'activity') loadActivity(false);
      else if (cmd.tab === 'recipes') loadRecipes(false);
      else loadProducts(false);
      return true;
    }
    if (action === 'refresh-all') {
      loadAll(true, false);
      return true;
    }
    if (action === 'goto-hitl') {
      cmd.tab = 'approvals';
      cmd.approvalFilter = 'pending';
      refreshViewParts();
      loadApprovals(true);
      return true;
    }
    if (action === 'goto-approval') {
      gotoApproval(actionEl.dataset.id || '');
      return true;
    }
    if (action === 'filter-tasks') {
      cmd.taskFilter = actionEl.dataset.status || 'active';
      refreshViewParts();
      return true;
    }
    if (action === 'refresh-tasks') {
      loadProducts(true);
      return true;
    }
    if (action === 'pipe-op') {
      runPipelineOp(actionEl.dataset.id, actionEl.dataset.op);
      return true;
    }
    if (action === 'filter-approvals') {
      cmd.approvalFilter = actionEl.dataset.status || 'pending';
      refreshViewParts();
      return true;
    }
    if (action === 'refresh-approvals') {
      loadApprovals(true);
      return true;
    }
    if (action === 'decide-approval') {
      decideApproval(actionEl.dataset.id, actionEl.dataset.decision);
      return true;
    }
    if (action === 'filter-activity') {
      cmd.activityFilter = actionEl.dataset.kind || 'all';
      refreshViewParts();
      return true;
    }
    if (action === 'refresh-activity') {
      loadActivity(true);
      return true;
    }
    if (action === 'refresh-recipes') {
      loadRecipes(true);
      return true;
    }
    if (action === 'open-new-task' || action === 'new-task-from-recipe') {
      ctx.state.modal = {
        type: 'cmd-new-task',
        pipelineId: actionEl.dataset.id || '',
        title: actionEl.dataset.title || '',
      };
      ctx.renderModal();
      return true;
    }
    if (action === 'derive-task') {
      const src = cmd.products.find((p) => p.id === actionEl.dataset.id);
      if (src) {
        const recipe = cmd.recipes.find((r) => r.pipelineId === src.pipelineId) || null;
        const allStages = Array.isArray(recipe?.stages) ? recipe.stages : [];
        const downstream = allStages
          .filter((s) => s.code !== 'scout_ingest' && s.code !== 'sourcing_1688' && s.code !== 'qualification_gate')
          .map((s) => s.code);
        ctx.state.modal = {
          type: 'cmd-new-task',
          pipelineId: src.pipelineId || '',
          title: src.name || '',
          parentProjectNo: src.id,
          selectedStages: downstream.length ? downstream : allStages.slice(-1).map((s) => s.code),
        };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'toggle-queue') {
      ctx.apiRequest('POST', '/api/pipelines/queue/toggle', { paused: !cmd.queue.paused }).then((res) => {
        if (!res.ok) return ctx.toast(`切换队列失败：${res.error}`, 'error');
        if (res.data) cmd.queue = { ...cmd.queue, ...res.data };
        refreshViewParts();
        ctx.toast(cmd.queue.paused ? '后台任务队列已暂停' : '后台任务队列已恢复');
      });
      return true;
    }
    if (action === 'open-recovery') {
      ctx.state.modal = { type: 'cmd-recovery', bootId: cmd.queue.bootId, items: cmd.queue.pendingRecovery };
      ctx.renderModal();
      return true;
    }
    if (action === 'recovery-dismiss') {
      ctx.apiRequest('POST', '/api/pipelines/queue/recovery', { action: 'dismiss' }).then((res) => {
        if (!res.ok) return ctx.toast(`操作失败：${res.error}`, 'error');
        if (res.data?.snapshot) cmd.queue = res.data.snapshot;
        else cmd.queue.pendingRecovery = [];
        ctx.state.modal = null;
        ctx.renderModal();
        refreshViewParts();
        ctx.toast('已保留未完成任务待命，可随时手动入队执行');
      });
      return true;
    }
    if (action === 'sync-compass-cats') {
      if (cmd.compassSyncing) return true;
      cmd.compassSyncing = true;
      cmd.compassError = '';
      refreshNewTaskModalDynamicParts();
      ctx.apiRequest('POST', '/api/business/compass/categories/sync').then((res) => {
        cmd.compassSyncing = false;
        if (!res.ok) {
          cmd.compassError = res.error || '类目同步失败，请检查抖店罗盘探针连接';
          refreshNewTaskModalDynamicParts();
          return ctx.toast(cmd.compassError, 'error');
        }
        cmd.compassTree = Array.isArray(res.data?.roots) ? res.data.roots : [];
        cmd.compassTotalNodes = Number(res.data?.totalNodes) || 0;
        cmd.compassLeafCount = Number(res.data?.leafCount) || 0;
        cmd.compassSyncedAt = res.data?.syncedAt || new Date().toISOString();
        const draft = ctx.state.modal?.taskDraft;
        if (draft) {
          draft.catPath = [];
          draft.catOpen = cmd.compassTree.length > 0;
        }
        refreshNewTaskModalDynamicParts();
        ctx.toast(`已同步抖店罗盘类目（${cmd.compassTree.length} 个一级 / ${cmd.compassLeafCount} 个叶子）`);
      });
      return true;
    }
    if (action === 'cat-toggle') {
      const draft = ctx.state.modal?.taskDraft;
      if (draft) {
        draft.catOpen = !draft.catOpen;
        refreshNewTaskModalDynamicParts();
      }
      return true;
    }
    if (action === 'cat-clear') {
      event.stopPropagation();
      const draft = ctx.state.modal?.taskDraft;
      if (draft) {
        draft.taskParams = { ...(draft.taskParams || {}), categoryId: '', categoryPath: '', categoryName: '', categoryIsLeaf: true };
        draft.catPath = [];
        refreshNewTaskModalDynamicParts();
      }
      return true;
    }
    if (action === 'cat-node') {
      const draft = ctx.state.modal?.taskDraft;
      if (!draft) return true;
      const trail = findCompassNodeTrail(cmd.compassTree, actionEl.dataset.id);
      if (!trail || !trail.length) return true;
      const last = trail[trail.length - 1];
      const isLeaf = !Array.isArray(last.children) || !last.children.length;
      if (isLeaf) {
        draft.taskParams = {
          ...(draft.taskParams || {}),
          categoryId: last.id,
          categoryName: last.name,
          categoryPath: last.path || trail.map((n) => n.name).join(' / '),
          categoryIsLeaf: true,
        };
        draft.catPath = trail.slice(0, -1).map((n) => n.id);
        draft.catOpen = false;
      } else {
        draft.catPath = trail.map((n) => n.id);
      }
      refreshNewTaskModalDynamicParts();
      return true;
    }
    if (action === 'cat-select-parent' || action === 'cat-pick-hit') {
      const draft = ctx.state.modal?.taskDraft;
      if (!draft) return true;
      const trail = findCompassNodeTrail(cmd.compassTree, actionEl.dataset.id);
      if (!trail || !trail.length) return true;
      const node = trail[trail.length - 1];
      draft.taskParams = {
        ...(draft.taskParams || {}),
        categoryId: node.id,
        categoryName: node.name,
        categoryPath: node.path || trail.map((n) => n.name).join(' / '),
        categoryIsLeaf: !!node.isLeaf,
      };
      draft.catOpen = false;
      refreshNewTaskModalDynamicParts();
      return true;
    }
    if (action === 'stage-preset') {
      const draft = ctx.state.modal?.taskDraft;
      if (!draft) return true;
      const recipe = cmd.recipes.find((r) => r.pipelineId === draft.pipelineId);
      const stages = Array.isArray(recipe?.stages) ? recipe.stages : [];
      const preset = actionEl.dataset.preset;
      let picked = [];
      if (preset === 'all') picked = stages.map((s) => s.code);
      else if (preset === 'scout') picked = stages.filter((s) => s.agent === 'scout' || s.code === 'scout_ingest').map((s) => s.code);
      else if (preset === 'sourcing') picked = stages.filter((s) => s.agent === 'sourcing' || s.code === 'sourcing_1688').map((s) => s.code);
      else if (preset === 'creative') picked = stages.filter((s) => s.agent === 'creative' || s.code === 'creative_media').map((s) => s.code);
      else if (preset === 'publish') picked = stages.filter((s) => s.agent === 'publisher' || s.code.includes('publish') || s.code.includes('draft')).map((s) => s.code);
      else if (preset === 'content_publish') picked = stages.filter((s) => s.agent === 'creative' || s.agent === 'publisher' || s.code === 'creative_media' || s.code.includes('publish')).map((s) => s.code);
      if (!picked.length && stages.length) picked = [stages[0].code];
      draft.selectedStages = picked;
      refreshNewTaskModalDynamicParts();
      return true;
    }
    if (action === 'open-new-group') {
      ctx.state.modal = { type: 'cmd-new-group', title: '' };
      ctx.renderModal();
      return true;
    }
    if (action === 'new-recipe') {
      ctx.state.modal = {
        type: 'cmd-recipe',
        mode: 'create',
        draft: {
          pipelineId: '',
          name: '',
          triggerSource: '',
          description: '',
          enabled: true,
          stages: buildDefaultRecipeStages(),
        },
      };
      ctx.renderModal();
      return true;
    }
    if (action === 'edit-recipe') {
      const r = cmd.recipes.find((x) => x.pipelineId === actionEl.dataset.id);
      if (r) {
        ctx.state.modal = {
          type: 'cmd-recipe',
          mode: 'edit',
          draft: {
            pipelineId: r.pipelineId,
            name: r.name,
            triggerSource: r.triggerSource || '',
            description: r.description || '',
            enabled: r.enabled !== false,
            stages: (r.stages || []).map((s) => ({ ...s })),
          },
        };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'toggle-recipe') {
      const r = cmd.recipes.find((x) => x.pipelineId === actionEl.dataset.id);
      if (r && !cmd.recipeBusyId) {
        cmd.recipeBusyId = r.pipelineId;
        refreshViewParts();
        const payload = { ...r, enabled: !r.enabled };
        ctx.apiRequest('PUT', `/api/pipelines/${encodeURIComponent(r.pipelineId)}`, payload).then(async (res) => {
          cmd.recipeBusyId = null;
          if (!res.ok) {
            refreshViewParts();
            return ctx.toast(`切换配方失败：${res.error}`, 'error');
          }
          await loadRecipes(true);
          ctx.toast(`配方「${r.name}」已${r.enabled ? '停用' : '启用'}`);
        });
      }
      return true;
    }
    if (action === 'delete-recipe') {
      const id = actionEl.dataset.id;
      if (!id || cmd.recipeBusyId) return true;
      if (!window.confirm(`确定删除工作流配方「${id}」？`)) return true;
      cmd.recipeBusyId = id;
      refreshViewParts();
      ctx.apiRequest('DELETE', `/api/pipelines/${encodeURIComponent(id)}`).then(async (res) => {
        cmd.recipeBusyId = null;
        if (!res.ok) {
          refreshViewParts();
          return ctx.toast(`删除失败：${res.error}`, 'error');
        }
        await loadRecipes(true);
        ctx.toast(`已删除配方 ${id}`);
      });
      return true;
    }
    if (action === 'stage-add') {
      const draft = collectRecipeDraftFromModal();
      if (draft) {
        draft.stages.push({
          code: `step_${draft.stages.length + 1}`,
          name: `工序 ${draft.stages.length + 1}`,
          type: 'auto',
          agent: 'scout',
          skill: '',
          mode: '',
          autoRule: '',
          requireHuman: true,
        });
        const listEl = ctx.$('#cmdStagesList');
        if (listEl) listEl.innerHTML = renderRecipeStagesEditorHTML(draft.stages);
      }
      return true;
    }
    if (action === 'stage-up' || action === 'stage-down' || action === 'stage-del') {
      const draft = collectRecipeDraftFromModal();
      const idx = Number(actionEl.dataset.idx);
      if (draft && Number.isInteger(idx)) {
        if (action === 'stage-del' && draft.stages.length > 1) draft.stages.splice(idx, 1);
        else if (action === 'stage-up' && idx > 0) [draft.stages[idx - 1], draft.stages[idx]] = [draft.stages[idx], draft.stages[idx - 1]];
        else if (action === 'stage-down' && idx < draft.stages.length - 1) [draft.stages[idx + 1], draft.stages[idx]] = [draft.stages[idx], draft.stages[idx + 1]];
        const listEl = ctx.$('#cmdStagesList');
        if (listEl) listEl.innerHTML = renderRecipeStagesEditorHTML(draft.stages);
      }
      return true;
    }
    return false;
  }

  function handleChange(event) {
    if (!ctx) return false;
    const target = event.target;
    const m = ctx.state.modal;
    if (!m || m.type !== 'cmd-new-task' || !m.taskDraft) return false;
    const draft = m.taskDraft;

    if (target.id === 'cmdTaskPipeline') {
      const nextId = target.value;
      const nextRecipe = cmd.recipes.find((r) => r.pipelineId === nextId) || null;
      const prevSource = String(draft.triggerSource || '').toLowerCase();
      const nextSource = String(nextRecipe?.triggerSource || '').toLowerCase();
      draft.pipelineId = nextId;
      draft.triggerSource = nextRecipe?.triggerSource || '';
      draft.selectedStages = (nextRecipe?.stages || []).map((s) => s.code);
      if (prevSource !== nextSource) {
        draft.taskParams = {};
        draft.catOpen = false;
        draft.catPath = [];
        draft.catFilter = '';
      }
      refreshNewTaskModalDynamicParts();
      return true;
    }

    if (target.classList.contains('cmd-task-stage-chk')) {
      const recipe = cmd.recipes.find((r) => r.pipelineId === draft.pipelineId);
      const checked = new Set(ctx.$$('.cmd-task-stage-chk').filter((el) => el.checked).map((el) => el.value));
      draft.selectedStages = (recipe?.stages || []).map((s) => s.code).filter((code) => checked.has(code));
      refreshNewTaskModalDynamicParts();
      return true;
    }

    if (target.id === 'cmdTaskAutoEnqueue') {
      draft.autoEnqueue = !!target.checked;
      return true;
    }
    return false;
  }

  function handleInput(event) {
    if (!ctx) return false;
    const target = event.target;
    if (target.id === 'cmdTaskSearch') {
      cmd.taskSearch = target.value;
      const wrap = ctx.$('#cmdTaskListWrap');
      if (wrap) wrap.innerHTML = renderTaskListBodyHTML(filteredTasks());
      return true;
    }
    const draft = ctx.state.modal?.type === 'cmd-new-task' ? ctx.state.modal.taskDraft : null;
    if (!draft) return false;
    if (target.id === 'cmdCatFilter') {
      draft.catFilter = target.value;
      refreshNewTaskModalDynamicParts();
      const inp = ctx.$('#cmdCatFilter');
      if (inp) {
        inp.focus();
        inp.setSelectionRange?.(inp.value.length, inp.value.length);
      }
      return true;
    }
    if (target.classList.contains('cmd-src-param')) {
      const key = target.dataset.param;
      if (key) draft.taskParams = { ...(draft.taskParams || {}), [key]: target.value };
      return true;
    }
    if (target.id === 'cmdTaskTitle') { draft.title = target.value; return true; }
    if (target.id === 'cmdTaskBatch') { draft.batchId = target.value; return true; }
    if (target.id === 'cmdTaskParent') { draft.parentProjectNo = target.value; return true; }
    if (target.id === 'cmdTaskPrompt') { draft.taskPrompt = target.value; return true; }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    const id = event.target?.id;

    if (id === 'cmdNewTaskForm') {
      event.preventDefault();
      const draft = ctx.state.modal?.taskDraft || createTaskModalDraft();
      const title = String(ctx.$('#cmdTaskTitle')?.value || draft.title || '').trim();
      const pipelineId = String(ctx.$('#cmdTaskPipeline')?.value || draft.pipelineId || '').trim();
      const batchId = String(ctx.$('#cmdTaskBatch')?.value || draft.batchId || '').trim();
      const parentProjectNo = String(ctx.$('#cmdTaskParent')?.value || draft.parentProjectNo || '').trim();
      const taskPrompt = String(ctx.$('#cmdTaskPrompt')?.value || draft.taskPrompt || '').trim();
      const autoEnqueue = !!ctx.$('#cmdTaskAutoEnqueue')?.checked;

      if (!title) {
        ctx.toast('任务标题不能为空', 'error');
        ctx.$('#cmdTaskTitle')?.focus();
        return true;
      }
      if (!pipelineId) {
        ctx.toast('请选择工作流配方', 'error');
        return true;
      }
      const recipe = cmd.recipes.find((r) => r.pipelineId === pipelineId);
      const selectedStages = (draft.selectedStages || []).filter(Boolean);
      if (!selectedStages.length) {
        ctx.toast('请至少勾选 1 道要执行的工序', 'error');
        return true;
      }

      const needsSelection = stageNeedsSelectionInput(recipe, selectedStages);
      const sourceKey = String(recipe?.triggerSource || '').trim().toLowerCase();
      let taskParams = null;
      let categoryDisplay = '';

      if (needsSelection) {
        ctx.$$('.cmd-src-param').forEach((el) => {
          if (el.dataset.param) draft.taskParams = { ...(draft.taskParams || {}), [el.dataset.param]: el.value.trim() };
        });
        if (sourceKey === 'douyin_compass' && !draft.taskParams?.categoryId) {
          ctx.toast('抖店罗盘选品需先点击「同步类目」并选择目标类目（父级或叶子均可）', 'error');
          return true;
        }
        const cleaned = {};
        Object.entries(draft.taskParams || {}).forEach(([k, v]) => {
          if (v !== '' && v !== null && v !== undefined) cleaned[k] = v;
        });
        if (Object.keys(cleaned).length) {
          taskParams = cleaned;
          categoryDisplay = cleaned.categoryPath || cleaned.categoryName || '';
        }
      }

      ctx.apiRequest('POST', '/api/business/products', {
        title,
        pipelineId,
        category: categoryDisplay || null,
        batchId: batchId || null,
        taskOrigin: 'assigned',
        selectedStages,
        parentProjectNo: parentProjectNo || null,
        taskParams,
        taskPrompt: taskPrompt || null,
        autoEnqueue,
      }).then(async (res) => {
        if (!res.ok) return ctx.toast(`创建任务失败：${res.error}`, 'error');
        ctx.state.modal = null;
        ctx.renderModal();
        cmd.tab = 'tasks';
        cmd.taskFilter = 'active';
        await Promise.all([
          loadProducts(true, { silent: true }),
          loadDashboard(true, { silent: true }),
          loadActivity(true, { silent: true }),
          loadQueue({ silent: true }),
        ]);
        refreshViewParts();
        ctx.toast(res.data?.queued
          ? `已创建任务 ${res.data?.id || ''} 并加入 FIFO 执行队列`
          : `已创建流水线任务 ${res.data?.id || ''}`);
      });
      return true;
    }

    if (id === 'cmdRecoveryForm') {
      event.preventDefault();
      const selected = ctx.$$('.cmd-recovery-chk').filter((el) => el.checked).map((el) => el.value);
      const action = selected.length ? 'resume_selected' : 'dismiss';
      ctx.apiRequest('POST', '/api/pipelines/queue/recovery', { action, projectNos: selected }).then(async (res) => {
        if (!res.ok) return ctx.toast(`恢复入队失败：${res.error}`, 'error');
        if (res.data?.snapshot) cmd.queue = res.data.snapshot;
        else cmd.queue.pendingRecovery = [];
        ctx.state.modal = null;
        ctx.renderModal();
        await loadProducts(true, { silent: true });
        refreshViewParts();
        ctx.toast(selected.length ? `已将 ${selected.length} 个未完成任务恢复入队` : '已保留任务待命');
      });
      return true;
    }

    if (id === 'cmdRecipeForm') {
      event.preventDefault();
      const m = ctx.state.modal;
      const draft = collectRecipeDraftFromModal();
      if (!draft) return true;
      if (!/^[a-z0-9][a-z0-9._-]{0,63}$/.test(draft.pipelineId)) {
        ctx.toast('配方 ID 只允许小写字母、数字、._-，且以字母或数字开头', 'error');
        return true;
      }
      if (!draft.name) {
        ctx.toast('配方名称不能为空', 'error');
        return true;
      }
      if (!draft.triggerSource) {
        ctx.toast('触发来源 triggerSource 不能为空', 'error');
        return true;
      }
      if (!draft.stages.length || draft.stages.some((s) => !String(s.code || '').trim())) {
        ctx.toast('每个工序节点必须填写唯一的 code', 'error');
        return true;
      }
      const payload = {
        pipelineId: draft.pipelineId,
        name: draft.name,
        triggerSource: draft.triggerSource,
        description: draft.description || null,
        enabled: draft.enabled,
        stages: draft.stages.map((s) => ({
          code: String(s.code || '').trim(),
          name: String(s.name || '').trim() || null,
          type: s.type || 'auto',
          agent: String(s.agent || '').trim() || null,
          skill: String(s.skill || '').trim() || null,
          mode: String(s.mode || '').trim() || null,
          autoRule: String(s.autoRule || '').trim() || null,
          requireHuman: s.type === 'hitl_gate',
        })),
      };
      const isEdit = m.mode === 'edit';
      const url = isEdit ? `/api/pipelines/${encodeURIComponent(draft.pipelineId)}` : '/api/pipelines';
      ctx.apiRequest(isEdit ? 'PUT' : 'POST', url, payload).then(async (res) => {
        if (!res.ok) return ctx.toast(`${isEdit ? '保存' : '创建'}配方失败：${res.error}`, 'error');
        ctx.state.modal = null;
        ctx.renderModal();
        await loadRecipes(true);
        ctx.toast(isEdit ? `已更新配方「${payload.name}」` : `已创建配方「${payload.name}」`);
      });
      return true;
    }

    if (id === 'cmdNewGroupForm') {
      event.preventDefault();
      const title = String(ctx.$('#cmdGroupTitle')?.value || '').trim() || '多 Agent 联席会诊';
      const participants = ctx.$$('.cmd-grp-part-chk').filter((el) => el.checked).map((el) => el.value);
      if (!participants.length) {
        ctx.toast('请至少选择 1 位参会专员', 'error');
        return true;
      }
      ctx.apiRequest('POST', '/api/agents/groups', { title, participants }).then((res) => {
        if (!res.ok) return ctx.toast(`创建群聊失败：${res.error}`, 'error');
        ctx.state.modal = null;
        ctx.renderModal();
        window.AgentsUI?.openGroupDrawer?.(res.data);
        ctx.toast(`群聊「${res.data?.title || title}」已建立`);
      });
      return true;
    }

    return false;
  }

  async function openNewTaskModal(opts = {}) {
    if (!ctx) return;
    if (!cmd.recipesLoaded) {
      await loadRecipes(true, { silent: true });
    }
    ctx.state.modal = {
      type: 'cmd-new-task',
      ...opts,
    };
    ctx.renderModal();
  }

  window.CommanderUI = {
    init,
    reset,
    renderCommanderPage,
    renderModal,
    openNewTaskModal,
    startPolling,
    stopPolling,
    gotoApproval,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
  };
})();
