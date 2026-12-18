'use strict';

(function () {
  let ctx = null;

  const TONE_MAP = {
    violet: 'violet',
    cyan: 'cyan',
    green: 'green',
    rose: 'rose',
    blue: 'blue',
    amber: 'amber',
    slate: 'slate',
    teal: 'teal',
  };

  const ROLE_ICON_MAP = {
    commander: 'cpu',
    scout: 'compass',
    sourcing: 'packageSearch',
    creative: 'clapperboard',
    publisher: 'upload',
    analyst: 'chart',
    fulfillment: 'orders',
    service: 'headset',
  };

  const MEMORY_STATUS_LABELS = {
    verified: '生效中',
    pending: '待审核',
    archived: '已归档',
    rejected: '已驳回',
  };

  const SOURCE_TYPE_LABELS = {
    manual: '人工录入',
    selflearn: '自学习',
    system: '系统',
  };

  const TRIGGER_MODE_LABELS = {
    chat: '对话触发',
    auto: '自动管线',
    both: '对话 + 自动',
  };

  const ag = {
    viewMode: 'hub', // 'hub' | 'workbench'
    agents: [],
    agentsLoading: false,
    agentsLoaded: false,
    agentsError: null,
    activeKey: '',
    tab: 'overview',
    search: '',
    statusFilter: 'all',
    detailsByKey: {},
    detailLoading: {},
    promptExpanded: {},

    toolsCatalog: [],
    toolsLoaded: false,
    toolsLoading: false,
    toolsError: null,
    mcpServers: [],
    slicesByKey: {},
    sliceDrafts: {},
    mcpLoadingByKey: {},
    mcpSearch: '',
    mcpBusy: null,

    skillsByKey: {},
    skillsIssues: [],
    skillsLoadingByKey: {},
    skillsErrorByKey: {},
    skillsBusy: null,

    memorySubTab: 'rules',
    memoryBundleByKey: {},
    memoryLoadingByKey: {},
    memoryErrorByKey: {},
    memoryBusy: null,
    memoryStatusFilter: 'all',
    memorySearch: '',
    learnResultByKey: {},
    previewTagsByKey: {},
    previewResultByKey: {},
    previewLoading: false,
    teamMemories: [],
    teamOverview: [],
    teamLoaded: false,
    teamLoading: false,
    teamError: null,

    chatAgentKey: 'commander',
    chatConversationId: '',
    chatSkillKey: '',
    chatMessages: [],
    chatSessions: [],
    chatSessionsLoading: false,
    chatLoading: false,
    chatSending: false,
    chatDraft: '',
    chatAttachments: [],
    chatMode: 'single',
    groupId: '',
    groupTitle: '',
    groupParticipants: [],
    groupMessages: [],
    groupMentions: [],
    groupList: [],
    groupListLoading: false,
    groupLoading: false,
    groupEditingParticipants: false,
    heroDraft: '',
    heroAttachments: [],
  };

  function reset() {
    ag.viewMode = 'hub';
    ag.agents = [];
    ag.agentsLoading = false;
    ag.agentsLoaded = false;
    ag.agentsError = null;
    ag.activeKey = '';
    ag.tab = 'overview';
    ag.search = '';
    ag.statusFilter = 'all';
    ag.detailsByKey = {};
    ag.detailLoading = {};
    ag.promptExpanded = {};

    ag.toolsCatalog = [];
    ag.toolsLoaded = false;
    ag.toolsLoading = false;
    ag.toolsError = null;
    ag.mcpServers = [];
    ag.slicesByKey = {};
    ag.sliceDrafts = {};
    ag.mcpLoadingByKey = {};
    ag.mcpSearch = '';
    ag.mcpBusy = null;

    ag.skillsByKey = {};
    ag.skillsIssues = [];
    ag.skillsLoadingByKey = {};
    ag.skillsErrorByKey = {};
    ag.skillsBusy = null;

    ag.memorySubTab = 'rules';
    ag.memoryBundleByKey = {};
    ag.memoryLoadingByKey = {};
    ag.memoryErrorByKey = {};
    ag.memoryBusy = null;
    ag.memoryStatusFilter = 'all';
    ag.memorySearch = '';
    ag.learnResultByKey = {};
    ag.previewTagsByKey = {};
    ag.previewResultByKey = {};
    ag.previewLoading = false;
    ag.teamMemories = [];
    ag.teamOverview = [];
    ag.teamLoaded = false;
    ag.teamLoading = false;
    ag.teamError = null;

    ag.chatAgentKey = 'commander';
    ag.chatConversationId = '';
    ag.chatSkillKey = '';
    ag.chatMessages = [];
    ag.chatSessions = [];
    ag.chatSessionsLoading = false;
    ag.chatLoading = false;
    ag.chatSending = false;
    ag.chatDraft = '';
    ag.chatAttachments = [];
    ag.chatMode = 'single';
    ag.groupId = '';
    ag.groupTitle = '';
    ag.groupParticipants = [];
    ag.groupMessages = [];
    ag.groupMentions = [];
    ag.groupList = [];
    ag.groupListLoading = false;
    ag.groupLoading = false;
    ag.groupEditingParticipants = false;
    ag.heroDraft = '';
    ag.heroAttachments = [];
  }

  function init(shared) {
    ctx = shared;
    window.ExpertUI?.init(ctx, {
      ag,
      agentAvatarBadge,
      detailFor,
      boundModelFor,
      loadAgents,
      loadAgentSkills,
      selectAgent,
      openChatDrawer,
      updateAgentModel,
      renderAgentsPage,
    });
  }

  function agentTone(agent) {
    const t = String(agent?.tone || '').trim().toLowerCase();
    return TONE_MAP[t] || 'blue';
  }

  function agentIconName(agent) {
    const key = String(agent?.avatar || agent?.key || '').trim().toLowerCase();
    return ROLE_ICON_MAP[key] || 'bot';
  }

  function agentAvatarBadge(agent, sizeClass = '') {
    const tone = agentTone(agent);
    const iconName = agentIconName(agent);
    return `<span class="ag-badge ag-tone-${ctx.esc(tone)} ${sizeClass}">${ctx.icon(iconName)}</span>`;
  }

  function currentAgent() {
    return ag.agents.find((a) => a.key === ag.activeKey) || ag.agents[0] || null;
  }

  function detailFor(key) {
    return ag.detailsByKey[key] || ag.agents.find((a) => a.key === key) || null;
  }

  function boundModelFor(key) {
    const llm = ctx.state.llm;
    if (!llm) return '';
    const row = Array.isArray(llm.bindings)
      ? llm.bindings.find((b) => String(b.agentId || '').toLowerCase() === String(key || '').toLowerCase())
      : null;
    return row?.model || llm.defaultModel || '';
  }

  function fmtDateTime(value, withTime = true) {
    if (!value) return '—';
    const dt = new Date(value);
    if (Number.isNaN(dt.getTime())) return String(value);
    const pad = (n) => String(n).padStart(2, '0');
    const datePart = `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())}`;
    if (!withTime) return datePart;
    return `${datePart} ${pad(dt.getHours())}:${pad(dt.getMinutes())}`;
  }

  function toDatetimeLocalValue(value) {
    if (!value) return '';
    const dt = new Date(value);
    if (Number.isNaN(dt.getTime())) return '';
    const pad = (n) => String(n).padStart(2, '0');
    return `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())}T${pad(dt.getHours())}:${pad(dt.getMinutes())}`;
  }

  function patternMatchesTool(patterns, serverId, toolName) {
    if (!Array.isArray(patterns) || !patterns.length) return false;
    const canonical = `${serverId}.${toolName}`;
    return patterns.some((raw) => {
      const p = String(raw || '').trim();
      if (!p) return false;
      if (p === '*') return true;
      if (p === `${serverId}.*`) return true;
      return p === canonical;
    });
  }

  function rerenderIfActive() {
    if (!ctx) return;
    if (ctx.state.view === 'agents') renderAgentsPage();
    else if (ctx.state.view === 'commander') {
      renderCommanderMatrixIntoDom();
      refreshComposerTarget('hero');
    }
    if (ctx.state.drawer) refreshComposerTarget('chat');
    ctx.updateTopbarAgentOnline?.();
  }

  function renderCommanderMatrixIntoDom() {
    const el = ctx.$('#commanderAgentMatrix');
    if (el) el.innerHTML = renderCommanderMatrix();
  }

  /* ---------------- data loading ---------------- */
  async function loadAgents(force = false, opts = {}) {
    if (!ctx) return;
    if (ag.agentsLoading) return;
    if (ag.agentsLoaded && !force) {
      if (ctx.state.view === 'agents') ensureActiveTabData();
      return;
    }
    ag.agentsLoading = true;
    ag.agentsError = null;
    if (ctx.state.view === 'agents' && !opts.silent) renderAgentsPage();

    const [agentsRes, llmPromise] = await Promise.all([
      ctx.apiRequest('GET', '/api/agents'),
      ctx.state.llmLoaded ? Promise.resolve(null) : ctx.loadLlmSettings(false),
    ]);
    void llmPromise;

    ag.agentsLoading = false;
    if (!agentsRes.ok) {
      ag.agentsError = agentsRes.error || 'Agent 名册读取失败';
      if (!ag.agents.length) ag.agentsLoaded = false;
    } else {
      ag.agents = Array.isArray(agentsRes.data) ? agentsRes.data : [];
      ag.agentsLoaded = true;
      if (!ag.agents.some((a) => a.key === ag.activeKey)) {
        ag.activeKey = ag.agents[0]?.key || '';
      }
      if (!ag.agents.some((a) => a.key === ag.chatAgentKey)) {
        ag.chatAgentKey = ag.agents[0]?.key || 'commander';
      }
    }

    ctx.updateTopbarAgentOnline?.();
    if (ctx.state.view === 'commander') renderCommanderMatrixIntoDom();
    if (ctx.state.view === 'agents') {
      renderAgentsPage();
      if (ag.activeKey) ensureActiveTabData(force);
    }
    if (ctx.state.drawer) renderChatDrawer();
    if (force && agentsRes.ok && !opts.silentToast) ctx.toast('Agent 名册与状态已刷新');
  }

  async function loadAgentDetail(key, force = false) {
    if (!key || !ctx) return;
    if (ag.detailLoading[key]) return;
    if (ag.detailsByKey[key] && !force) return;
    ag.detailLoading[key] = true;
    const res = await ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(key)}`);
    ag.detailLoading[key] = false;
    if (res.ok && res.data) {
      ag.detailsByKey[key] = res.data;
      if (ctx.state.view === 'agents' && ag.activeKey === key) renderAgentsPage();
    }
  }

  async function loadToolsCatalog(force = false) {
    if (!ctx) return;
    if (ag.toolsLoading) return;
    if (ag.toolsLoaded && !force) return;
    ag.toolsLoading = true;
    ag.toolsError = null;
    const [toolsRes, serversRes] = await Promise.all([
      ctx.apiRequest('GET', '/api/skills/tools'),
      ctx.apiRequest('GET', '/api/mcp/servers'),
    ]);
    ag.toolsLoading = false;
    if (toolsRes.ok) {
      ag.toolsCatalog = Array.isArray(toolsRes.data) ? toolsRes.data : [];
      ag.toolsLoaded = true;
    } else {
      ag.toolsError = toolsRes.error || '工具目录读取失败';
    }
    if (serversRes.ok) {
      ag.mcpServers = Array.isArray(serversRes.data) ? serversRes.data : [];
    }
  }

  async function loadAgentMcpSlices(key, force = false) {
    if (!key || !ctx) return;
    if (ag.mcpLoadingByKey[key]) return;
    if (ag.slicesByKey[key] && ag.toolsLoaded && !force) return;
    ag.mcpLoadingByKey[key] = true;
    if (ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'mcp') renderAgentsPage();

    const [, slicesRes] = await Promise.all([
      loadToolsCatalog(force),
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(key)}/mcp-slices`),
    ]);

    ag.mcpLoadingByKey[key] = false;
    if (slicesRes.ok && slicesRes.data) {
      ag.slicesByKey[key] = slicesRes.data.slices || {};
      delete ag.sliceDrafts[key];
    } else if (!slicesRes.ok) {
      ctx.toast(`MCP 切片读取失败：${slicesRes.error}`, 'error');
    }
    if (ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'mcp') renderAgentsPage();
  }

  async function loadAgentSkills(key, force = false) {
    if (!key || !ctx) return;
    if (ag.skillsLoadingByKey[key]) return;
    if (ag.skillsByKey[key] && !force) return;
    ag.skillsLoadingByKey[key] = true;
    ag.skillsErrorByKey[key] = null;
    if (ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'skills') renderAgentsPage();

    const [skillsRes] = await Promise.all([
      ctx.apiRequest('GET', `/api/skills?agent=${encodeURIComponent(key)}`),
      loadToolsCatalog(false),
    ]);

    ag.skillsLoadingByKey[key] = false;
    if (!skillsRes.ok) {
      ag.skillsErrorByKey[key] = skillsRes.error || 'Skills 读取失败';
    } else {
      ag.skillsByKey[key] = Array.isArray(skillsRes.data?.skills) ? skillsRes.data.skills : [];
      ag.skillsIssues = Array.isArray(skillsRes.data?.issues) ? skillsRes.data.issues : [];
    }
    if ((ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'skills') || ctx.state.drawer) {
      if (ctx.state.view === 'agents') renderAgentsPage();
      if (ctx.state.drawer) renderChatDrawer();
    }
  }

  async function loadAgentMemory(key, force = false) {
    if (!key || !ctx) return;
    if (ag.memoryLoadingByKey[key]) return;
    if (ag.memoryBundleByKey[key] && !force) {
      if (ag.memorySubTab === 'team' && !ag.teamLoaded) loadTeamMemories(key, false);
      return;
    }
    ag.memoryLoadingByKey[key] = true;
    ag.memoryErrorByKey[key] = null;
    if (ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'memory') renderAgentsPage();

    const res = await ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(key)}/memory`);
    ag.memoryLoadingByKey[key] = false;
    if (!res.ok) {
      ag.memoryErrorByKey[key] = res.error || '记忆与知识读取失败';
    } else {
      ag.memoryBundleByKey[key] = res.data || { memories: [], knowledge: [], settings: {}, lastSnapshot: null };
    }
    if (ag.memorySubTab === 'team') await loadTeamMemories(key, force);
    if (ctx.state.view === 'agents' && ag.activeKey === key && ag.tab === 'memory') renderAgentsPage();
  }

  async function loadTeamMemories(key, force = false) {
    const targetKey = key || ag.activeKey || 'commander';
    if (!targetKey || !ctx) return;
    if (ag.teamLoading) return;
    if (ag.teamLoaded && !force) return;
    ag.teamLoading = true;
    ag.teamError = null;
    if (ctx.state.view === 'agents' && ag.tab === 'memory' && ag.memorySubTab === 'team') renderAgentsPage();

    const [teamRes, overviewRes] = await Promise.all([
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(targetKey)}/memory/team?limit=50`),
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(targetKey)}/memory/team/overview`),
    ]);

    ag.teamLoading = false;
    if (!teamRes.ok) {
      ag.teamError = teamRes.error || '团队共享规则读取失败';
    } else {
      ag.teamMemories = Array.isArray(teamRes.data) ? teamRes.data : [];
      ag.teamOverview = overviewRes.ok && Array.isArray(overviewRes.data) ? overviewRes.data : [];
      ag.teamLoaded = true;
    }
    if (ctx.state.view === 'agents' && ag.tab === 'memory' && ag.memorySubTab === 'team') renderAgentsPage();
  }

  function ensureActiveTabData(force = false) {
    const key = ag.activeKey;
    if (!key) return;
    loadAgentDetail(key, force);
    if (ag.tab === 'mcp') loadAgentMcpSlices(key, force);
    else if (ag.tab === 'skills') loadAgentSkills(key, force);
    else if (ag.tab === 'memory') loadAgentMemory(key, force);
  }

  function selectAgent(key, tab) {
    if (!key) return;
    ag.activeKey = key;
    if (tab) ag.tab = tab;
    renderAgentsPage();
    ensureActiveTabData(false);
  }

  /* ---------------- Commander matrix sync ---------------- */
  function renderCommanderMatrix() {
    if (ag.agentsLoading && !ag.agents.length) {
      return '<div class="empty-line"><span class="spinner"></span>正在加载真实 Agent 名册…</div>';
    }
    if (ag.agentsError && !ag.agents.length) {
      return `<div class="empty-line">${ctx.esc(ag.agentsError)}</div>`;
    }
    if (!ag.agents.length) {
      return '<div class="empty-line">暂无 Agent 名册数据。</div>';
    }
    return ag.agents.map((agent) => {
      const model = boundModelFor(agent.key);
      const toolPatterns = Array.isArray(agent.allowedTools) ? agent.allowedTools : [];
      const enabled = agent.enabled !== false;
      return `<button type="button" class="agent-tile" data-ag-action="goto-agent" data-key="${ctx.esc(agent.key)}">
        <div class="agent-tile-top">
          <div class="ag-tile-id">
            ${agentAvatarBadge(agent, 'sm')}
            <span class="agent-name">${ctx.esc(agent.displayName || agent.name || agent.key)}</span>
          </div>
          <span class="agent-status ${enabled ? '' : 'is-off'}">${enabled ? '就绪' : '已停用'}</span>
        </div>
        <div class="agent-role">${ctx.esc(agent.description || '')}</div>
        <div class="agent-chips">
          <span class="agent-chip mono">${ctx.esc(agent.key)}</span>
          <span class="agent-chip">授权×${toolPatterns.includes('*') ? '全部' : toolPatterns.length}</span>
          ${model ? `<span class="agent-chip memory">${ctx.esc(model)}</span>` : ''}
        </div>
      </button>`;
    }).join('');
  }

  /* ---------------- Master-Detail Workbench ---------------- */
  function filteredAgents() {
    const q = String(ag.search || '').trim().toLowerCase();
    return ag.agents.filter((a) => {
      const enabled = a.enabled !== false;
      if (ag.statusFilter === 'enabled' && !enabled) return false;
      if (ag.statusFilter === 'disabled' && enabled) return false;
      if (!q) return true;
      return [a.displayName, a.name, a.key, a.description].some((v) => String(v || '').toLowerCase().includes(q));
    });
  }

  function renderAgentsPage() {
    if (!ctx) return;
    const main = ctx.$('#appMain');
    if (!main) return;
    main.classList.add('app-main--agents');

    if (ag.viewMode !== 'workbench' && window.ExpertUI?.renderHubPage()) {
      return;
    }

    if (ag.agentsLoading && !ag.agents.length) {
      main.innerHTML = `<div class="ag-wb ag-wb--single">
        <section class="ag-main"><div class="ag-empty-pane"><span class="spinner"></span><span>正在从 Wizstar.Api 读取 Agent 名册…</span></div></section>
      </div>`;
      return;
    }

    if (ag.agentsError && !ag.agents.length) {
      main.innerHTML = `<div class="ag-wb ag-wb--single">
        <section class="ag-main"><div class="ag-empty-pane">
          <p>${ctx.esc(ag.agentsError)}</p>
          <button type="button" class="btn primary small" data-ag-action="refresh-all">${ctx.icon('refresh')}<span>重新加载</span></button>
        </div></section>
      </div>`;
      return;
    }

    const list = filteredAgents();
    const agent = currentAgent();

    main.innerHTML = `<div class="ag-wb">
      <aside class="ag-side" aria-label="Agent 名册">
        <header class="ag-side-head">
          <div class="ag-side-title-row">
            <h2>Agent 名册</h2>
            <span class="ag-count-pill">${ag.agents.length}</span>
          </div>
          <div class="ag-inline-actions">
            <button type="button" class="btn small ghost" data-exp-action="switch-hub" title="返回 Accio 专家广场">${iconOrFallback('grid')}<span>专家视图</span></button>
            <button type="button" class="mcp-icon-btn" data-ag-action="refresh-all" title="刷新 Agent 与配置" aria-label="刷新 Agent 与配置" ${ag.agentsLoading ? 'disabled' : ''}>${ctx.icon('refresh')}</button>
          </div>
        </header>
        <div class="ag-side-controls">
          <div class="mcp-search-wrap">
            ${ctx.icon('search', 'mcp-search-icon')}
            <input id="agSearchInput" type="text" class="mcp-search-input" value="${ctx.esc(ag.search)}" placeholder="搜索名称、key 或职责…" autocomplete="off">
          </div>
          <div class="ag-filter-pills" role="group" aria-label="状态筛选">
            ${[['all', '全部'], ['enabled', '已启用'], ['disabled', '已停用']].map(([k, label]) => `
              <button type="button" class="ag-pill-btn ${ag.statusFilter === k ? 'active' : ''}" data-ag-action="filter-status" data-status="${k}">${label}</button>
            `).join('')}
          </div>
        </div>
        <div class="ag-list" id="agAgentList">
          ${renderAgentListHTML(list)}
        </div>
      </aside>
      <section class="ag-main" id="agMainPane">
        ${agent ? renderDetailPaneHTML(agent) : '<div class="ag-empty-pane">请选择左侧一位 Agent 查看或配置。</div>'}
      </section>
    </div>`;
  }

  function renderAgentListHTML(list) {
    if (!list.length) {
      return '<div class="ag-list-empty">没有匹配的 Agent。</div>';
    }
    return list.map((item) => {
      const active = item.key === ag.activeKey;
      const enabled = item.enabled !== false;
      const model = boundModelFor(item.key);
      return `<button type="button" class="ag-item ${active ? 'active' : ''}" data-ag-action="select-agent" data-key="${ctx.esc(item.key)}">
        <div class="ag-item-top">
          <div class="ag-item-id">
            ${agentAvatarBadge(item, 'sm')}
            <div class="ag-item-names">
              <b>${ctx.esc(item.displayName || item.name || item.key)}</b>
              <span>${ctx.esc(item.key)}</span>
            </div>
          </div>
          <span class="ag-status-dot ${enabled ? 'is-on' : 'is-off'}" title="${enabled ? '已启用' : '已停用'}"></span>
        </div>
        <div class="ag-item-desc">${ctx.esc(item.description || '')}</div>
        <div class="ag-item-foot">
          <span class="ag-mini-tag">${ctx.esc(model || '未绑定模型')}</span>
          <span class="ag-mini-tag">步数 ${Number(item.maxSteps) || 8}</span>
        </div>
      </button>`;
    }).join('');
  }

  function renderDetailPaneHTML(agent) {
    const full = detailFor(agent.key) || agent;
    const enabled = full.enabled !== false;
    const slices = ag.slicesByKey[agent.key];
    const sliceCount = slices ? Object.keys(slices).length : null;
    const skills = ag.skillsByKey[agent.key];
    const memBundle = ag.memoryBundleByKey[agent.key];
    const pendingCount = memBundle ? (memBundle.memories || []).filter((m) => m.status === 'pending').length : 0;
    const activeMemCount = memBundle ? (memBundle.memories || []).filter((m) => m.status === 'verified').length : null;

    const tabs = [
      { key: 'overview', label: '概览与模型', badge: '' },
      { key: 'mcp', label: 'MCP 工具', badge: sliceCount != null ? `${sliceCount} 定制` : '' },
      { key: 'skills', label: 'Skills 技能', badge: skills ? `${skills.length}` : '' },
      { key: 'memory', label: '记忆与知识', badge: activeMemCount != null ? `${activeMemCount}${pendingCount ? ` · ${pendingCount}待审` : ''}` : '' },
    ];

    return `<header class="ag-detail-head">
      <div class="ag-detail-id">
        ${agentAvatarBadge(full, 'lg')}
        <div class="ag-detail-meta">
          <div class="ag-detail-title-row">
            <h2>${ctx.esc(full.displayName || full.name || full.key)}</h2>
            <code class="ag-key-pill">${ctx.esc(full.key)}</code>
            <span class="mcp-status-pill ${enabled ? 'is-ok' : 'is-muted'}">${enabled ? '已启用' : '已停用'}</span>
            <span class="ag-meta-pill">最大步数 ${Number(full.maxSteps) || 8}</span>
          </div>
          <p class="ag-detail-desc">${ctx.esc(full.description || '')}</p>
        </div>
      </div>
      <div class="ag-detail-actions">
        <button type="button" class="btn primary small" data-ag-action="open-agent-chat" data-key="${ctx.esc(full.key)}">
          ${ctx.icon('messageSquare')}<span>对话调试</span>
        </button>
      </div>
    </header>
    <nav class="ag-tabs" role="tablist" aria-label="Agent 配置分页">
      ${tabs.map((t) => `<button type="button" class="ag-tab ${ag.tab === t.key ? 'active' : ''}" role="tab" aria-selected="${ag.tab === t.key ? 'true' : 'false'}" data-ag-action="set-tab" data-ag-tab="${t.key}">
        <span>${t.label}</span>
        ${t.badge ? `<em class="ag-tab-badge">${ctx.esc(t.badge)}</em>` : ''}
      </button>`).join('')}
    </nav>
    <div class="ag-tab-body" id="agTabBody">
      ${renderActiveTabHTML(full)}
    </div>`;
  }

  function renderActiveTabHTML(agent) {
    if (ag.tab === 'overview') return renderOverviewTabHTML(agent);
    if (ag.tab === 'mcp') return renderMcpTabHTML(agent);
    if (ag.tab === 'skills') return renderSkillsTabHTML(agent);
    return renderMemoryTabHTML(agent);
  }

  /* ---------------- Tab 1: Overview ---------------- */
  function renderOverviewTabHTML(agent) {
    const llm = ctx.state.llm;
    const modelOptions = Array.isArray(llm?.modelOptions) ? llm.modelOptions : [];
    const defaultModel = llm?.defaultModel || '';
    const currentModel = boundModelFor(agent.key) || defaultModel;
    const mergedOptions = [...new Set([currentModel, ...modelOptions].filter(Boolean))];
    const prompts = Array.isArray(agent.quickPrompts) ? agent.quickPrompts : [];
    const allowedTools = Array.isArray(agent.allowedTools) ? agent.allowedTools : [];
    const systemPrompt = agent.systemPrompt || agent.systemPromptPreview || '';
    const expanded = !!ag.promptExpanded[agent.key];

    return `<div class="ag-stack">
      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>大模型分派</h3>
            <p class="ag-card-note">保存后立即热切换该 Agent 的推理模型（PUT /api/llm/bindings）</p>
          </div>
          <span class="ag-meta-pill">${ctx.esc(llm?.chatMode === 'live' ? '通道：live' : '通道：离线兜底')}</span>
        </div>
        ${llm ? `<div class="ag-model-row">
          <div class="ag-model-meta">
            <b>当前使用模型</b>
            <span>全局默认：${ctx.esc(defaultModel || '未设置')}</span>
          </div>
          <select id="agModelSelect" class="mini-select ag-model-select" data-key="${ctx.esc(agent.key)}" ${mergedOptions.length ? '' : 'disabled'}>
            ${mergedOptions.length
              ? mergedOptions.map((id) => `<option value="${ctx.esc(id)}"${id === currentModel ? ' selected' : ''}>${ctx.esc(id)}${id === defaultModel ? '（全局默认）' : ''}</option>`).join('')
              : '<option value="">请先在系统设置中配置模型</option>'}
          </select>
        </div>` : '<div class="empty-line"><span class="spinner"></span>正在读取大模型配置…</div>'}
      </section>

      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>快捷调试指令</h3>
            <p class="ag-card-note">来自 config/agents.yaml 的预设指令，点击直接唤起对话调试并发送</p>
          </div>
        </div>
        ${prompts.length ? `<div class="ag-prompt-list">
          ${prompts.map((text) => `<button type="button" class="ag-prompt-btn" data-ag-action="run-quick-prompt" data-key="${ctx.esc(agent.key)}" data-text="${ctx.esc(text)}">
            ${ctx.icon('sparkle')}
            <span>${ctx.esc(text)}</span>
            ${ctx.icon('arrowUpRight', 'ag-prompt-arrow')}
          </button>`).join('')}
        </div>` : '<div class="empty-line">该 Agent 暂未配置快捷指令。</div>'}
      </section>

      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>名册默认工具授权</h3>
            <p class="ag-card-note">agents.yaml 定义的默认通配范围；如需逐工具精确控制，请前往「MCP 工具」分页</p>
          </div>
          <button type="button" class="btn small" data-ag-action="set-tab" data-ag-tab="mcp">去配置 MCP 切片</button>
        </div>
        ${allowedTools.length ? `<div class="agent-chips">
          ${allowedTools.map((p) => `<span class="agent-chip mono">${ctx.esc(p)}</span>`).join('')}
        </div>` : '<div class="empty-line">未授予任何默认工具（allowedTools 为空）。</div>'}
      </section>

      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>固化人设（System Prompt）</h3>
            <p class="ag-card-note">后端 config/agents.yaml 只读固化，防止运行期越权篡改角色定位</p>
          </div>
          <div class="ag-inline-actions">
            <span class="mcp-builtin-pill">只读固化</span>
            <button type="button" class="btn small" data-ag-action="copy-prompt" data-key="${ctx.esc(agent.key)}">${ctx.icon('copy')}<span>复制</span></button>
            <button type="button" class="btn small" data-ag-action="toggle-prompt-expand" data-key="${ctx.esc(agent.key)}">${expanded ? '收起' : '展开全部'}</button>
          </div>
        </div>
        ${ag.detailLoading[agent.key] && !ag.detailsByKey[agent.key]
          ? '<div class="empty-line"><span class="spinner"></span>正在读取完整 System Prompt…</div>'
          : `<pre class="ag-prompt-pre ${expanded ? 'expanded' : ''}">${ctx.esc(systemPrompt || '暂无 System Prompt')}</pre>`}
      </section>
    </div>`;
  }

  /* ---------------- Tab 2: MCP Tool Slices ---------------- */
  function getDraftSetForServer(key, serverId, serverTools) {
    const slices = ag.slicesByKey[key] || {};
    const draftMap = ag.sliceDrafts[key];
    if (draftMap && draftMap[serverId]) {
      return draftMap[serverId];
    }
    if (Object.prototype.hasOwnProperty.call(slices, serverId)) {
      return new Set(slices[serverId] || []);
    }
    const agent = detailFor(key);
    const patterns = Array.isArray(agent?.allowedTools) ? agent.allowedTools : [];
    const initial = new Set();
    for (const tool of serverTools) {
      if (patternMatchesTool(patterns, serverId, tool.name)) {
        initial.add(tool.name);
      }
    }
    return initial;
  }

  function ensureDraftMap(key) {
    if (!ag.sliceDrafts[key]) ag.sliceDrafts[key] = {};
    return ag.sliceDrafts[key];
  }

  function renderMcpTabHTML(agent) {
    if (ag.mcpLoadingByKey[agent.key] && !ag.toolsLoaded) {
      return '<div class="ag-card"><div class="empty-line"><span class="spinner"></span>正在读取 MCP 服务与工具切片…</div></div>';
    }
    if (ag.toolsError && !ag.toolsLoaded) {
      return `<div class="ag-card"><div class="empty-line">${ctx.esc(ag.toolsError)}</div></div>`;
    }

    const slices = ag.slicesByKey[agent.key] || {};
    const patterns = Array.isArray(agent.allowedTools) ? agent.allowedTools : [];
    const search = String(ag.mcpSearch || '').trim().toLowerCase();

    const byServer = new Map();
    for (const srv of ag.mcpServers) {
      byServer.set(srv.id, { serverId: srv.id, kind: 'mcp', server: srv, tools: [] });
    }
    for (const tool of ag.toolsCatalog) {
      const sid = String(tool.serverId || '');
      if (!sid) continue;
      if (!byServer.has(sid)) {
        byServer.set(sid, { serverId: sid, kind: tool.kind || (sid.startsWith('mcp-') ? 'mcp' : 'builtin'), server: null, tools: [] });
      }
      const entry = byServer.get(sid);
      if (tool.kind === 'mcp') entry.kind = 'mcp';
      entry.tools.push(tool);
    }

    const mcpGroups = [];
    const otherGroups = [];
    for (const group of byServer.values()) {
      if (group.kind === 'mcp' || group.server) mcpGroups.push(group);
      else otherGroups.push(group);
    }

    const filterTool = (t) => !search
      || String(t.name || '').toLowerCase().includes(search)
      || String(t.description || '').toLowerCase().includes(search)
      || String(t.serverId || '').toLowerCase().includes(search);

    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="mcp-search-wrap ag-toolbar-search">
          ${ctx.icon('search', 'mcp-search-icon')}
          <input id="agMcpToolSearch" type="text" class="mcp-search-input" value="${ctx.esc(ag.mcpSearch)}" placeholder="过滤 MCP 服务或工具名称…" autocomplete="off">
        </div>
        <button type="button" class="btn small" data-ag-action="refresh-mcp" ${ag.mcpLoadingByKey[agent.key] ? 'disabled' : ''}>${ctx.icon('refresh')}<span>刷新工具与切片</span></button>
      </div>

      ${mcpGroups.length ? mcpGroups.map((group) => {
        const sid = group.serverId;
        const srv = group.server;
        const serverTools = group.tools;
        const visibleTools = serverTools.filter(filterTool);
        if (search && !sid.toLowerCase().includes(search) && !(srv?.name || '').toLowerCase().includes(search) && !visibleTools.length) {
          return '';
        }
        const hasSlice = Object.prototype.hasOwnProperty.call(slices, sid);
        const selectedSet = getDraftSetForServer(agent.key, sid, serverTools);
        const dirty = !!(ag.sliceDrafts[agent.key]?.[sid]);
        const stateRaw = String(srv?.state || (serverTools.length ? 'connected' : 'offline')).toLowerCase();
        const stateLabel = stateRaw === 'connected' ? '已连接' : stateRaw === 'disabled' ? '已停用' : '未连接';
        const stateTone = stateRaw === 'connected' ? 'is-ok' : stateRaw === 'disabled' ? 'is-muted' : 'is-warn';
        const busySave = ag.mcpBusy === `save:${sid}`;
        const busyReset = ag.mcpBusy === `reset:${sid}`;

        return `<section class="ag-card">
          <div class="ag-card-head">
            <div>
              <div class="ag-inline-title">
                <h3>${ctx.esc(srv?.name || sid)}</h3>
                <code class="ag-key-pill">${ctx.esc(sid)}</code>
                <span class="mcp-status-pill ${stateTone}">${stateLabel}</span>
                <span class="ag-meta-pill ${hasSlice ? 'is-accent' : ''}">${hasSlice ? `自定义切片 (${selectedSet.size}/${serverTools.length})` : '沿用名册默认'}</span>
                ${dirty ? '<span class="ag-dirty-pill">有未保存勾选</span>' : ''}
              </div>
              <p class="ag-card-note">${serverTools.length ? `已发现 ${serverTools.length} 个工具；保存后只对该服务生效，其他服务保持默认。` : '当前未探测到可用工具（服务未连接或未注册工具），仍可清空并保存空白切片。'}</p>
            </div>
            <div class="ag-inline-actions">
              <button type="button" class="btn small" data-ag-action="slice-select-all" data-server="${ctx.esc(sid)}" ${serverTools.length ? '' : 'disabled'}>全选</button>
              <button type="button" class="btn small" data-ag-action="slice-clear" data-server="${ctx.esc(sid)}" ${serverTools.length ? '' : 'disabled'}>清空</button>
              <button type="button" class="btn small" data-ag-action="slice-reset" data-server="${ctx.esc(sid)}" ${hasSlice && !ag.mcpBusy ? '' : 'disabled'}>${busyReset ? '<span class="spinner"></span>重置中' : '恢复默认'}</button>
              <button type="button" class="btn primary small" data-ag-action="slice-save" data-server="${ctx.esc(sid)}" ${ag.mcpBusy ? 'disabled' : ''}>${busySave ? '<span class="spinner"></span>保存中' : '保存切片'}</button>
            </div>
          </div>
          ${visibleTools.length ? `<div class="ag-tool-grid">
            ${visibleTools.map((t) => {
              const checked = selectedSet.has(t.name);
              const risk = String(t.declaredRisk || 'read').toLowerCase();
              const riskLabel = risk === 'irreversible' ? '不可逆' : risk === 'write' ? '写入' : '只读';
              const riskClass = risk === 'irreversible' ? 'is-danger' : risk === 'write' ? 'is-warn' : 'is-read';
              return `<label class="ag-tool-item ${checked ? 'is-checked' : ''}">
                <input type="checkbox" class="ag-slice-chk" data-server="${ctx.esc(sid)}" data-tool="${ctx.esc(t.name)}" ${checked ? 'checked' : ''}>
                <div class="ag-tool-body">
                  <div class="ag-tool-top">
                    <code>${ctx.esc(t.name)}</code>
                    <span class="ag-risk-pill ${riskClass}">${riskLabel}</span>
                  </div>
                  ${t.description ? `<p>${ctx.esc(t.description)}</p>` : ''}
                </div>
              </label>`;
            }).join('')}
          </div>` : `<div class="empty-line">${search ? '当前过滤条件下无匹配工具。' : '该 MCP 服务暂无在线工具列表。'}</div>`}
        </section>`;
      }).join('') : '<div class="ag-card"><div class="empty-line">当前未发现已注册的 MCP 服务。</div></div>'}

      ${otherGroups.length ? `<section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>内置与平台复合工具（由名册默认授权控制）</h3>
            <p class="ag-card-note">这类工具不由 MCP 切片覆盖，直接依据 agents.yaml 的 allowedTools 决定是否装配</p>
          </div>
        </div>
        <div class="ag-other-tools">
          ${otherGroups.map((g) => `<div class="ag-other-group">
            <div class="ag-other-title"><code>${ctx.esc(g.serverId)}</code><span>${ctx.esc(g.kind)}</span></div>
            <div class="agent-chips">
              ${g.tools.filter(filterTool).map((t) => {
                const allowed = patternMatchesTool(patterns, g.serverId, t.name);
                return `<span class="agent-chip mono ${allowed ? 'memory' : ''}" title="${ctx.esc(t.description || t.canonical)}">${allowed ? '✓ ' : ''}${ctx.esc(t.name)}</span>`;
              }).join('') || '<span class="ag-card-note">无匹配</span>'}
            </div>
          </div>`).join('')}
        </div>
      </section>` : ''}
    </div>`;
  }

  /* ---------------- Tab 3: Skills ---------------- */
  function renderSkillsTabHTML(agent) {
    if (ag.skillsLoadingByKey[agent.key] && !ag.skillsByKey[agent.key]) {
      return '<div class="ag-card"><div class="empty-line"><span class="spinner"></span>正在读取 Skills 目录…</div></div>';
    }
    const err = ag.skillsErrorByKey[agent.key];
    if (err && !ag.skillsByKey[agent.key]) {
      return `<div class="ag-card"><div class="empty-line">${ctx.esc(err)}</div><button type="button" class="btn primary small" data-ag-action="refresh-skills">重试</button></div>`;
    }

    const skills = ag.skillsByKey[agent.key] || [];
    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="ag-toolbar-info">
          <b>${ctx.esc(agent.displayName)} · Skills 技能</b>
          <span>共 ${skills.length} 个（保存后热加载，纯表单管理）</span>
        </div>
        <div class="ag-inline-actions">
          <button type="button" class="btn small" data-ag-action="refresh-skills" ${ag.skillsLoadingByKey[agent.key] ? 'disabled' : ''}>${ctx.icon('refresh')}<span>刷新</span></button>
          <button type="button" class="btn primary small" data-ag-action="new-skill">${ctx.icon('plus')}<span>新建 Skill</span></button>
        </div>
      </div>

      ${ag.skillsIssues.length ? `<div class="mcp-alert">${ag.skillsIssues.slice(0, 3).map((i) => `${ctx.esc(i.level || 'warn')}: ${ctx.esc(i.message || '')}`).join('<br>')}</div>` : ''}

      ${skills.length ? `<div class="ag-card-grid">
        ${skills.map((skill) => {
          const modeLabel = TRIGGER_MODE_LABELS[String(skill.triggerMode || 'chat').toLowerCase()] || skill.triggerMode;
          const busy = ag.skillsBusy === skill.code;
          const canChat = skill.enabled && String(skill.triggerMode || 'chat').toLowerCase() !== 'auto';
          return `<article class="ag-card ag-skill-card">
            <div class="ag-card-head">
              <div>
                <div class="ag-inline-title">
                  <h3>${ctx.esc(skill.name)}</h3>
                  <code class="ag-key-pill">${ctx.esc(skill.code)}</code>
                  <span class="ag-meta-pill">${ctx.esc(modeLabel)}</span>
                </div>
                <p class="ag-card-note">${ctx.esc(skill.description || '无描述')}</p>
              </div>
              <button type="button" class="switch ${skill.enabled ? 'on' : ''}" data-ag-action="toggle-skill" data-code="${ctx.esc(skill.code)}" ${busy ? 'disabled' : ''} aria-label="${skill.enabled ? '停用 Skill' : '启用 Skill'}"></button>
            </div>
            ${Array.isArray(skill.allowedTools) && skill.allowedTools.length ? `<div class="agent-chips">
              ${skill.allowedTools.map((t) => `<span class="agent-chip mono">${ctx.esc(t)}</span>`).join('')}
            </div>` : '<div class="ag-card-note">未限定精确工具（按 Agent 默认授权运行）</div>'}
            <div class="ag-skill-prompt">${ctx.esc(skill.prompt || '')}</div>
            <div class="ag-card-foot">
              <div class="ag-skill-params">
                <span>Temp ${Number(skill.temperature ?? 0.7).toFixed(1)}</span>
                <span>MaxTokens ${Number(skill.maxOutputTokens ?? 2048)}</span>
                <span>Retry ${Number(skill.retry ?? 2)}</span>
              </div>
              <div class="ag-inline-actions">
                ${canChat ? `<button type="button" class="user-act-btn" data-ag-action="chat-with-skill" data-key="${ctx.esc(agent.key)}" data-code="${ctx.esc(skill.code)}">${ctx.icon('play')}<span>测试</span></button>` : ''}
                <button type="button" class="user-act-btn" data-ag-action="edit-skill" data-code="${ctx.esc(skill.code)}" ${busy ? 'disabled' : ''}>${ctx.icon('edit')}<span>编辑</span></button>
                <button type="button" class="user-act-btn danger" data-ag-action="delete-skill" data-code="${ctx.esc(skill.code)}" ${busy ? 'disabled' : ''}>${ctx.icon('trash')}</button>
              </div>
            </div>
          </article>`;
        }).join('')}
      </div>` : `<div class="ag-card"><div class="empty-line">当前 Agent 还没有绑定任何 Skill，点击「新建 Skill」创建 SOP 作业指导书。</div></div>`}
    </div>`;
  }

  /* ---------------- Tab 4: Memory & Knowledge ---------------- */
  function renderMemoryTabHTML(agent) {
    if (ag.memoryLoadingByKey[agent.key] && !ag.memoryBundleByKey[agent.key]) {
      return '<div class="ag-card"><div class="empty-line"><span class="spinner"></span>正在读取记忆、自学习候选与知识库…</div></div>';
    }
    const err = ag.memoryErrorByKey[agent.key];
    if (err && !ag.memoryBundleByKey[agent.key]) {
      return `<div class="ag-card"><div class="empty-line">${ctx.esc(err)}</div><button type="button" class="btn primary small" data-ag-action="refresh-memory">重试</button></div>`;
    }

    const bundle = ag.memoryBundleByKey[agent.key] || { memories: [], knowledge: [], settings: {}, lastSnapshot: null };
    const memories = Array.isArray(bundle.memories) ? bundle.memories : [];
    const knowledge = Array.isArray(bundle.knowledge) ? bundle.knowledge : [];
    const pendingCount = memories.filter((m) => m.status === 'pending').length;

    const subtabs = [
      { key: 'rules', label: '专属记忆', count: memories.length },
      { key: 'learn', label: '自学习候选', count: pendingCount },
      { key: 'knowledge', label: '知识库与上下文', count: knowledge.length },
      { key: 'team', label: '团队共享与白盒预览', count: null },
    ];

    let bodyHTML = '';
    if (ag.memorySubTab === 'rules') bodyHTML = renderMemoryRulesHTML(agent, memories);
    else if (ag.memorySubTab === 'learn') bodyHTML = renderMemoryLearnHTML(agent, memories);
    else if (ag.memorySubTab === 'knowledge') bodyHTML = renderMemoryKnowledgeHTML(agent, bundle);
    else bodyHTML = renderMemoryTeamAndPreviewHTML(agent);

    return `<div class="ag-stack">
      <div class="ag-subtabs-row">
        <div class="ag-subtabs" role="tablist">
          ${subtabs.map((s) => `<button type="button" class="ag-subtab ${ag.memorySubTab === s.key ? 'active' : ''}" data-ag-action="set-memory-subtab" data-subtab="${s.key}">
            <span>${s.label}</span>
            ${s.count != null ? `<em>${s.count}</em>` : ''}
          </button>`).join('')}
        </div>
        <button type="button" class="btn small" data-ag-action="refresh-memory" ${ag.memoryLoadingByKey[agent.key] ? 'disabled' : ''}>${ctx.icon('refresh')}<span>刷新</span></button>
      </div>
      ${bodyHTML}
    </div>`;
  }

  function renderMemoryRulesHTML(agent, memories) {
    const q = String(ag.memorySearch || '').trim().toLowerCase();
    const list = memories.filter((m) => {
      if (ag.memoryStatusFilter !== 'all' && m.status !== ag.memoryStatusFilter) return false;
      if (!q) return true;
      return [m.subject, m.metric, m.valueText, m.tags].some((v) => String(v || '').toLowerCase().includes(q));
    });

    return `<div class="ag-stack">
      <div class="ag-toolbar">
        <div class="ag-filter-pills">
          ${[['all', '全部'], ['verified', '生效中'], ['pending', '待审核'], ['archived', '已归档'], ['rejected', '已驳回']].map(([k, label]) => `
            <button type="button" class="ag-pill-btn ${ag.memoryStatusFilter === k ? 'active' : ''}" data-ag-action="filter-memory-status" data-status="${k}">${label}</button>
          `).join('')}
        </div>
        <div class="ag-inline-actions">
          <div class="mcp-search-wrap ag-toolbar-search-sm">
            ${ctx.icon('search', 'mcp-search-icon')}
            <input id="agMemorySearchInput" type="text" class="mcp-search-input" value="${ctx.esc(ag.memorySearch)}" placeholder="搜索主题、指标或标签…" autocomplete="off">
          </div>
          <button type="button" class="btn primary small" data-ag-action="new-memory">${ctx.icon('plus')}<span>新增记忆</span></button>
        </div>
      </div>

      ${list.length ? `<div class="ag-stack">
        ${list.map((m) => {
          const st = String(m.status || 'pending').toLowerCase();
          const pillCls = st === 'verified' ? 'is-ok' : st === 'pending' ? 'is-warn' : st === 'rejected' ? 'is-danger' : 'is-muted';
          const syncList = Array.isArray(m.syncAgentKeys) ? m.syncAgentKeys : [];
          return `<article class="ag-card">
            <div class="ag-card-head">
              <div>
                <div class="ag-inline-title">
                  <h3>${ctx.esc(m.subject)}</h3>
                  ${m.metric ? `<span class="ag-meta-pill">${ctx.esc(m.metric)}</span>` : ''}
                  <span class="mcp-status-pill ${pillCls}">${ctx.esc(MEMORY_STATUS_LABELS[st] || st)}</span>
                </div>
                <div class="ag-mem-meta">
                  <span>标签：${ctx.esc(m.tags || '#全局')}</span>
                  <span>来源：${ctx.esc(SOURCE_TYPE_LABELS[m.sourceType] || m.sourceType)}</span>
                  <span>置信度 ${Number(m.confidence ?? 1).toFixed(2)}</span>
                  <span>命中 ${Number(m.hitCount || 0)} 次</span>
                  ${m.expiresAt ? `<span>到期：${ctx.esc(fmtDateTime(m.expiresAt, false))}</span>` : ''}
                </div>
              </div>
              <div class="ag-inline-actions">
                <button type="button" class="user-act-btn" data-ag-action="edit-memory" data-id="${m.id}">${ctx.icon('edit')}<span>编辑</span></button>
                ${st !== 'archived' ? `<button type="button" class="user-act-btn" data-ag-action="archive-memory" data-id="${m.id}">归档</button>` : ''}
                <button type="button" class="user-act-btn danger" data-ag-action="delete-memory" data-id="${m.id}">${ctx.icon('trash')}</button>
              </div>
            </div>
            <div class="ag-mem-value">${ctx.esc(m.valueText)}</div>
            ${syncList.length ? `<div class="ag-sync-row">
              <span>共享给：</span>
              ${syncList.map((k) => `<span class="agent-chip mono">${ctx.esc(k)}</span>`).join('')}
            </div>` : ''}
            ${m.conflict ? `<div class="mcp-alert">存在同主题旧规则 #${m.conflict.id}（${ctx.esc(m.conflict.subject)}）：${ctx.esc(m.conflict.valueText)}</div>` : ''}
          </article>`;
        }).join('')}
      </div>` : `<div class="ag-card"><div class="empty-line">${memories.length ? '当前筛选下没有匹配的记忆规则。' : `${ctx.esc(agent.displayName)} 暂无专属记忆规则，点击「新增记忆」添加。`}</div></div>`}
    </div>`;
  }

  function renderMemoryLearnHTML(agent, memories) {
    const pending = memories.filter((m) => m.status === 'pending');
    const learnRes = ag.learnResultByKey[agent.key];
    const busy = ag.memoryBusy === 'learn';
    const otherAgents = ag.agents.filter((a) => a.key !== agent.key && a.enabled !== false);

    return `<div class="ag-stack">
      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>自学习归纳引擎</h3>
            <p class="ag-card-note">扫描近 7 天人工驳回审批、微信小店审核驳回与高退货率商品，归纳 0–5 条待确认规则</p>
          </div>
          <button type="button" class="btn primary small" data-ag-action="run-learn" ${busy ? 'disabled' : ''}>
            ${busy ? '<span class="spinner"></span><span>扫描中…</span>' : `${ctx.icon('sparkle')}<span>立即扫描自学习</span>`}
          </button>
        </div>
        ${learnRes ? `<div class="ag-learn-summary">
          <span>已扫描样本 <b>${learnRes.scanned}</b> 条</span>
          <span>本次新增候选 <b>${learnRes.added}</b> 条</span>
          ${(learnRes.sources || []).map((s) => `<span>${ctx.esc(s.source)}：${s.count}</span>`).join('')}
        </div>` : ''}
      </section>

      ${pending.length ? pending.map((cand) => {
        const currentSync = new Set(Array.isArray(cand.syncAgentKeys) ? cand.syncAgentKeys : []);
        return `<article class="ag-card" data-learn-id="${cand.id}">
          <div class="ag-card-head">
            <div>
              <div class="ag-inline-title">
                <h3>${ctx.esc(cand.subject)}</h3>
                ${cand.metric ? `<span class="ag-meta-pill">${ctx.esc(cand.metric)}</span>` : ''}
                <span class="mcp-status-pill is-warn">待审核</span>
              </div>
              <div class="ag-mem-meta">
                <span>来源：${ctx.esc(SOURCE_TYPE_LABELS[cand.sourceType] || cand.sourceType)}</span>
                ${cand.sampleCount != null ? `<span>样本数：${cand.sampleCount}</span>` : ''}
                <span>置信度：${Number(cand.confidence ?? 0.7).toFixed(2)}</span>
                <span>标签：${ctx.esc(cand.tags || '#全局')}</span>
              </div>
            </div>
          </div>
          <div class="ag-mem-value">${ctx.esc(cand.valueText)}</div>
          ${cand.conflict ? `<div class="mcp-alert">
            <b>冲突提示：</b>已存在同主题生效规则 #${cand.conflict.id}「${ctx.esc(cand.conflict.valueText)}」
          </div>` : ''}
          ${otherAgents.length ? `<div class="ag-learn-sync">
            <span class="ag-learn-sync-label">确认后同步共享给：</span>
            <div class="ag-check-chips">
              ${otherAgents.map((o) => `<label class="ag-check-chip">
                <input type="checkbox" class="ag-cand-sync-chk" data-id="${cand.id}" value="${ctx.esc(o.key)}" ${currentSync.has(o.key) ? 'checked' : ''}>
                <span>${ctx.esc(o.displayName)}</span>
              </label>`).join('')}
            </div>
          </div>` : ''}
          <div class="ag-card-foot">
            <span class="ag-card-note">${cand.expiresAt ? `默认有效期至 ${ctx.esc(fmtDateTime(cand.expiresAt, false))}` : ''}</span>
            <div class="ag-inline-actions">
              <button type="button" class="user-act-btn danger" data-ag-action="reject-candidate" data-id="${cand.id}">驳回</button>
              ${cand.conflict
                ? `<button type="button" class="btn primary small" data-ag-action="confirm-candidate" data-id="${cand.id}" data-replace="1">确认并替换旧规则</button>`
                : `<button type="button" class="btn primary small" data-ag-action="confirm-candidate" data-id="${cand.id}" data-replace="0">确认入库</button>`}
            </div>
          </div>
        </article>`;
      }).join('') : '<div class="ag-card"><div class="empty-line">当前没有待审核的自学习候选规则。</div></div>'}
    </div>`;
  }

  function renderMemoryKnowledgeHTML(agent, bundle) {
    const settings = bundle.settings || {};
    const snapshot = bundle.lastSnapshot;
    const knowledge = Array.isArray(bundle.knowledge) ? bundle.knowledge : [];

    return `<div class="ag-stack">
      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>上下文预算与自动提取</h3>
            <p class="ag-card-note">控制注入到 System Prompt 的记忆与知识最大字符上限（200–32,000）</p>
          </div>
          ${snapshot ? `<span class="ag-meta-pill ${snapshot.truncated ? 'is-warn' : ''}">上次注入：记忆 ${snapshot.memoryCount} · 知识 ${snapshot.knowledgeCount} · ${snapshot.totalChars} 字${snapshot.truncated ? '（已截断）' : ''}</span>` : ''}
        </div>
        <form id="agContextForm" class="ag-ctx-form">
          <div class="mcp-grid2">
            <div class="mcp-field">
              <label for="agMaxMemChars">最大记忆字符数</label>
              <input id="agMaxMemChars" type="number" class="mcp-input" min="200" max="32000" value="${Number(settings.maxMemoryChars ?? 4000)}">
            </div>
            <div class="mcp-field">
              <label for="agMaxKnowChars">最大知识字符数</label>
              <input id="agMaxKnowChars" type="number" class="mcp-input" min="200" max="32000" value="${Number(settings.maxKnowledgeChars ?? 4000)}">
            </div>
          </div>
          <div class="ag-card-foot">
            <label class="modal-check">
              <input type="checkbox" id="agEnableL1" ${settings.enableL1Extraction !== false ? 'checked' : ''}>
              <span>启用对话后 L1 自动摘要提取</span>
            </label>
            <button type="submit" class="btn primary small" ${ag.memoryBusy === 'context' ? 'disabled' : ''}>保存预算设置</button>
          </div>
        </form>
      </section>

      <div class="ag-toolbar">
        <div class="ag-toolbar-info">
          <b>专属知识库文档</b>
          <span>共 ${knowledge.length} 篇（仅注入给 ${ctx.esc(agent.displayName)}）</span>
        </div>
        <button type="button" class="btn primary small" data-ag-action="new-knowledge">${ctx.icon('plus')}<span>新增知识</span></button>
      </div>

      ${knowledge.length ? `<div class="ag-stack">
        ${knowledge.map((doc) => `<article class="ag-card">
          <div class="ag-card-head">
            <div>
              <div class="ag-inline-title">
                <h3>${ctx.esc(doc.title)}</h3>
                ${doc.tags ? `<span class="ag-meta-pill">${ctx.esc(doc.tags)}</span>` : ''}
                <span class="ag-meta-pill">${Number(doc.chars || 0)} 字符</span>
              </div>
              <p class="ag-card-note">更新于 ${ctx.esc(fmtDateTime(doc.updatedAt))}</p>
            </div>
            <div class="ag-inline-actions">
              <button type="button" class="switch ${doc.enabled ? 'on' : ''}" data-ag-action="toggle-knowledge" data-id="${doc.id}" aria-label="${doc.enabled ? '停用知识' : '启用知识'}"></button>
              <button type="button" class="user-act-btn" data-ag-action="edit-knowledge" data-id="${doc.id}">${ctx.icon('edit')}<span>编辑</span></button>
              <button type="button" class="user-act-btn danger" data-ag-action="delete-knowledge" data-id="${doc.id}">${ctx.icon('trash')}</button>
            </div>
          </div>
          <div class="ag-know-content">${ctx.esc(doc.content || '')}</div>
        </article>`).join('')}
      </div>` : '<div class="ag-card"><div class="empty-line">暂无专属知识文档，点击「新增知识」录入 SOP 或业务手册。</div></div>'}
    </div>`;
  }

  function renderMemoryTeamAndPreviewHTML(agent) {
    const tagsVal = ag.previewTagsByKey[agent.key] ?? '';
    const preview = ag.previewResultByKey[agent.key];

    return `<div class="ag-stack">
      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>白盒注入预览（System Prompt Layer 3）</h3>
            <p class="ag-card-note">输入场景标签（如 保温杯, 微信小店），实时演算当前 Agent 会注入的规则与字符占用</p>
          </div>
        </div>
        <form id="agPreviewForm" class="ag-preview-bar">
          <input id="agPreviewTagsInput" type="text" class="mcp-input" value="${ctx.esc(tagsVal)}" placeholder="场景标签，逗号分隔，例如：保温杯, 退货（留空测试 #全局 规则）">
          <button type="submit" class="btn primary small" ${ag.previewLoading ? 'disabled' : ''}>
            ${ag.previewLoading ? '<span class="spinner"></span><span>演算中…</span>' : `${ctx.icon('eye')}<span>运行白盒预览</span>`}
          </button>
        </form>
        ${preview ? `<div class="ag-preview-result">
          <div class="ag-preview-stats">
            <span>命中规则：<b>${(preview.rules || []).length}</b> 条</span>
            <span>记忆：<b>${preview.memoryChars}</b> / ${preview.maxMemoryChars} 字</span>
            <span>知识：<b>${preview.knowledgeChars}</b> / ${preview.maxKnowledgeChars} 字</span>
            <span>总字符：<b>${preview.totalChars}</b></span>
            ${preview.truncated ? '<span class="mcp-status-pill is-warn">已截断</span>' : '<span class="mcp-status-pill is-ok">未截断</span>'}
          </div>
          <pre class="ag-prompt-pre expanded">${ctx.esc(preview.layerText || '')}</pre>
        </div>` : ''}
      </section>

      <section class="ag-card">
        <div class="ag-card-head">
          <div>
            <h3>团队共享记忆</h3>
            <p class="ag-card-note">跨 Agent 同步的规则覆盖率与集中管理</p>
          </div>
          <div class="ag-inline-actions">
            <button type="button" class="btn small" data-ag-action="refresh-team" ${ag.teamLoading ? 'disabled' : ''}>${ctx.icon('refresh')}<span>刷新</span></button>
            <button type="button" class="btn primary small" data-ag-action="broadcast-team" ${ag.memoryBusy === 'broadcast' ? 'disabled' : ''}>${ctx.icon('share')}<span>一键广播本 Agent 记忆</span></button>
          </div>
        </div>

        ${ag.teamLoading && !ag.teamLoaded
          ? '<div class="empty-line"><span class="spinner"></span>正在读取团队共享规则…</div>'
          : ag.teamError && !ag.teamLoaded
            ? `<div class="empty-line">${ctx.esc(ag.teamError)}</div>`
            : `${ag.teamOverview.length ? `<div class="ag-team-overview">
                ${ag.teamOverview.map((ov) => `<div class="ag-ov-chip">
                  <b>${ctx.esc(ov.agentName || ov.agentKey)}</b>
                  <span>覆盖 ${ov.sharedRules}/${ov.totalRules} (${ov.coverage}%) · 命中 ${ov.hitCount}</span>
                </div>`).join('')}
              </div>` : ''}
              ${ag.teamMemories.length ? `<div class="ag-stack" style="margin-top:10px">
                ${ag.teamMemories.map((rule) => `<div class="ag-team-rule">
                  <div class="ag-card-head">
                    <div>
                      <div class="ag-inline-title">
                        <span class="ag-meta-pill">${ctx.esc(rule.agentName || rule.agentKey)}</span>
                        <b>${ctx.esc(rule.subject)}</b>
                        ${rule.metric ? `<span class="ag-meta-pill">${ctx.esc(rule.metric)}</span>` : ''}
                      </div>
                      <div class="ag-mem-meta">
                        <span>标签：${ctx.esc(rule.tags || '#全局')}</span>
                        <span>命中 ${Number(rule.hitCount || 0)} 次</span>
                        <span>同步给：${ctx.esc((rule.syncAgentKeys || []).join(', ') || '—')}</span>
                      </div>
                    </div>
                    <div class="ag-inline-actions">
                      <button type="button" class="user-act-btn" data-ag-action="edit-team-rule" data-id="${rule.id}">${ctx.icon('edit')}<span>编辑共享</span></button>
                      <button type="button" class="user-act-btn danger" data-ag-action="unshare-team-rule" data-id="${rule.id}">取消共享</button>
                    </div>
                  </div>
                  <div class="ag-mem-value">${ctx.esc(rule.valueText)}</div>
                </div>`).join('')}
              </div>` : '<div class="empty-line">暂无跨 Agent 共享的规则。</div>'}`}
      </section>
    </div>`;
  }

  function iconOrFallback(name) {
    return ctx?.icon ? ctx.icon(name) : '';
  }

  /* ---------------- Modals ---------------- */
  function renderModal() {
    const m = ctx?.state?.modal;
    const root = ctx?.$('#modalRoot');
    if (!m || !root) return false;

    if (window.ExpertUI?.renderModal()) {
      return true;
    }

    if (m.type === 'agent-skill') {
      const isEdit = m.mode === 'edit';
      const s = m.skill || {};
      const selected = new Set(Array.isArray(s.allowedTools) ? s.allowedTools : []);
      const catalogSet = new Set(ag.toolsCatalog.map((t) => t.canonical));
      const extraWildcards = [...selected].filter((t) => !catalogSet.has(t)).join(', ');
      const grouped = new Map();
      for (const tool of ag.toolsCatalog) {
        if (!grouped.has(tool.serverId)) grouped.set(tool.serverId, []);
        grouped.get(tool.serverId).push(tool);
      }

      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="agSkillModalTitle">
          <header class="modal-head">
            <div class="eyebrow">Skill 技能（纯可视化表单）</div>
            <h2 id="agSkillModalTitle">${isEdit ? `编辑 Skill · ${ctx.esc(s.name || s.code)}` : `新建 Skill · ${ctx.esc(detailFor(m.agentKey)?.displayName || m.agentKey)}`}</h2>
          </header>
          <form id="agSkillForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agSkillCode">唯一标识（code）</label>
                  <input id="agSkillCode" class="text-input mono ${isEdit ? 'readonly' : ''}" value="${ctx.esc(s.code || '')}" placeholder="小写字母/数字/-/_，如 trend-sop" ${isEdit ? 'readonly' : 'autofocus'} autocomplete="off">
                </div>
                <div class="field">
                  <label for="agSkillName">技能名称</label>
                  <input id="agSkillName" class="text-input" value="${ctx.esc(s.name || '')}" placeholder="例如：爆款趋势选品 SOP">
                </div>
              </div>
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agSkillTrigger">触发模式</label>
                  <select id="agSkillTrigger" class="text-input">
                    <option value="chat"${(s.triggerMode || 'chat') === 'chat' ? ' selected' : ''}>对话触发（chat）</option>
                    <option value="auto"${s.triggerMode === 'auto' ? ' selected' : ''}>自动管线（auto）</option>
                    <option value="both"${s.triggerMode === 'both' ? ' selected' : ''}>对话 + 自动（both）</option>
                  </select>
                </div>
                <div class="field">
                  <label for="agSkillDesc">简要说明</label>
                  <input id="agSkillDesc" class="text-input" value="${ctx.esc(s.description || '')}" placeholder="一句话说明适用场景">
                </div>
              </div>
              <div class="field">
                <label>授权挂载工具（可选，不勾选则沿用 Agent 默认授权）</label>
                <div class="ag-modal-tools">
                  ${[...grouped.entries()].map(([sid, list]) => `<div class="ag-modal-tool-grp">
                    <div class="ag-modal-tool-sid"><code>${ctx.esc(sid)}</code></div>
                    <div class="ag-check-chips">
                      ${list.map((t) => `<label class="ag-check-chip">
                        <input type="checkbox" class="ag-skill-tool-chk" value="${ctx.esc(t.canonical)}" ${selected.has(t.canonical) ? 'checked' : ''}>
                        <span>${ctx.esc(t.name)}</span>
                      </label>`).join('')}
                    </div>
                  </div>`).join('') || '<div class="ag-card-note">暂无可用工具目录</div>'}
                </div>
                <input id="agSkillExtraTools" class="text-input mono" style="margin-top:6px" value="${ctx.esc(extraWildcards)}" placeholder="额外通配模式（可选，逗号分隔，例如 mcp-1688.*, *）">
              </div>
              <div class="field">
                <label for="agSkillPrompt">SOP 核心作业指令（Prompt）</label>
                <textarea id="agSkillPrompt" class="text-input ag-textarea" rows="5" placeholder="填写该 Skill 运行时拼入 System Prompt 的详细作业步骤与约束…">${ctx.esc(s.prompt || '')}</textarea>
              </div>
              <div class="ag-grid3">
                <div class="field">
                  <label for="agSkillTemp">Temperature (0–2)</label>
                  <input id="agSkillTemp" type="number" step="0.1" min="0" max="2" class="text-input" value="${Number(s.temperature ?? 0.7)}">
                </div>
                <div class="field">
                  <label for="agSkillTokens">MaxOutputTokens</label>
                  <input id="agSkillTokens" type="number" min="128" max="32000" class="text-input" value="${Number(s.maxOutputTokens ?? 2048)}">
                </div>
                <div class="field">
                  <label for="agSkillRetry">Retry (0–5)</label>
                  <input id="agSkillRetry" type="number" min="0" max="5" class="text-input" value="${Number(s.retry ?? 2)}">
                </div>
              </div>
              <label class="modal-check">
                <input type="checkbox" id="agSkillEnabled" ${s.enabled !== false ? 'checked' : ''}>
                <span>启用该 Skill</span>
              </label>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">${isEdit ? '保存 Skill' : '创建 Skill'}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => (isEdit ? ctx.$('#agSkillName') : ctx.$('#agSkillCode'))?.focus());
      return true;
    }

    if (m.type === 'agent-memory') {
      const isEdit = m.mode === 'edit';
      const mem = m.memory || {};
      const syncSet = new Set(Array.isArray(mem.syncAgentKeys) ? mem.syncAgentKeys : []);
      const others = ag.agents.filter((a) => a.key !== m.agentKey);
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="agMemModalTitle">
          <header class="modal-head">
            <div class="eyebrow">专属记忆规则</div>
            <h2 id="agMemModalTitle">${isEdit ? `编辑记忆 #${mem.id}` : `新增记忆 · ${ctx.esc(detailFor(m.agentKey)?.displayName || m.agentKey)}`}</h2>
          </header>
          <form id="agMemoryForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agMemSubject">规则主题（Subject）</label>
                  <input id="agMemSubject" class="text-input" value="${ctx.esc(mem.subject || '')}" placeholder="例如：美区禁用医疗词">
                </div>
                <div class="field">
                  <label for="agMemMetric">指标 / 口径（可选）</label>
                  <input id="agMemMetric" class="text-input" value="${ctx.esc(mem.metric || '')}" placeholder="例如：毛利率 ≥ 25%">
                </div>
              </div>
              <div class="field">
                <label for="agMemValue">规则正文（ValueText）</label>
                <textarea id="agMemValue" class="text-input ag-textarea" rows="4" placeholder="具体执行的业务规则或红线要求…">${ctx.esc(mem.valueText || '')}</textarea>
              </div>
              <div class="ag-grid3">
                <div class="field">
                  <label for="agMemTags">场景标签</label>
                  <input id="agMemTags" class="text-input" value="${ctx.esc(mem.tags || '#全局')}" placeholder="#全局 或 逗号分隔">
                </div>
                <div class="field">
                  <label for="agMemConfidence">置信度 (0–1)</label>
                  <input id="agMemConfidence" type="number" step="0.05" min="0" max="1" class="text-input" value="${Number(mem.confidence ?? 1.0)}">
                </div>
                <div class="field">
                  <label for="agMemExpires">有效期至（可选）</label>
                  <input id="agMemExpires" type="datetime-local" class="text-input" value="${ctx.esc(toDatetimeLocalValue(mem.expiresAt))}">
                </div>
              </div>
              ${others.length ? `<div class="field">
                <label>跨 Agent 同步共享（可选）</label>
                <div class="ag-check-chips">
                  ${others.map((o) => `<label class="ag-check-chip">
                    <input type="checkbox" class="ag-mem-sync-chk" value="${ctx.esc(o.key)}" ${syncSet.has(o.key) ? 'checked' : ''}>
                    <span>${ctx.esc(o.displayName)}</span>
                  </label>`).join('')}
                </div>
              </div>` : ''}
              <label class="modal-check">
                <input type="checkbox" id="agMemConfirmed" ${(mem.status ? mem.status === 'verified' : true) ? 'checked' : ''}>
                <span>确认生效（勾选后立即注入对话上下文）</span>
              </label>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">${isEdit ? '保存规则' : '创建规则'}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => ctx.$('#agMemSubject')?.focus());
      return true;
    }

    if (m.type === 'agent-knowledge') {
      const isEdit = m.mode === 'edit';
      const doc = m.doc || {};
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="agKnowModalTitle">
          <header class="modal-head">
            <div class="eyebrow">专属知识库</div>
            <h2 id="agKnowModalTitle">${isEdit ? `编辑知识 #${doc.id}` : `新增知识 · ${ctx.esc(detailFor(m.agentKey)?.displayName || m.agentKey)}`}</h2>
          </header>
          <form id="agKnowledgeForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agKnowTitle">文档标题</label>
                  <input id="agKnowTitle" class="text-input" value="${ctx.esc(doc.title || '')}" placeholder="例如：美区类目违禁词核查手册">
                </div>
                <div class="field">
                  <label for="agKnowTags">标签（可选）</label>
                  <input id="agKnowTags" class="text-input" value="${ctx.esc(doc.tags || '')}" placeholder="例如：合规, Amazon">
                </div>
              </div>
              <div class="field">
                <label for="agKnowContent">知识正文</label>
                <textarea id="agKnowContent" class="text-input ag-textarea" rows="7" placeholder="输入知识库条目内容…">${ctx.esc(doc.content || '')}</textarea>
              </div>
              ${isEdit ? `<label class="modal-check">
                <input type="checkbox" id="agKnowEnabled" ${doc.enabled !== false ? 'checked' : ''}>
                <span>启用该知识条目</span>
              </label>` : ''}
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">${isEdit ? '保存知识' : '创建知识'}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => ctx.$('#agKnowTitle')?.focus());
      return true;
    }

    if (m.type === 'agent-team-memory') {
      const rule = m.rule || {};
      const syncSet = new Set(Array.isArray(rule.syncAgentKeys) ? rule.syncAgentKeys : []);
      const others = ag.agents.filter((a) => a.key !== rule.agentKey);
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal ag-modal-wide" data-stop role="dialog" aria-modal="true" aria-labelledby="agTeamModalTitle">
          <header class="modal-head">
            <div class="eyebrow">团队共享规则</div>
            <h2 id="agTeamModalTitle">编辑共享规则 #${rule.id}（归属：${ctx.esc(rule.agentName || rule.agentKey)}）</h2>
          </header>
          <form id="agTeamRuleForm">
            <div class="modal-body ag-modal-scroll">
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agTeamSubject">规则主题</label>
                  <input id="agTeamSubject" class="text-input" value="${ctx.esc(rule.subject || '')}">
                </div>
                <div class="field">
                  <label for="agTeamMetric">指标 / 口径（可选）</label>
                  <input id="agTeamMetric" class="text-input" value="${ctx.esc(rule.metric || '')}">
                </div>
              </div>
              <div class="field">
                <label for="agTeamValue">规则正文</label>
                <textarea id="agTeamValue" class="text-input ag-textarea" rows="4">${ctx.esc(rule.valueText || '')}</textarea>
              </div>
              <div class="mcp-grid2">
                <div class="field">
                  <label for="agTeamTags">场景标签</label>
                  <input id="agTeamTags" class="text-input" value="${ctx.esc(rule.tags || '#全局')}">
                </div>
                <div class="field">
                  <label for="agTeamExpires">有效期至（可选）</label>
                  <input id="agTeamExpires" type="datetime-local" class="text-input" value="${ctx.esc(toDatetimeLocalValue(rule.expiresAt))}">
                </div>
              </div>
              <div class="field">
                <label>同步接收 Agent（全不勾选等同取消共享）</label>
                <div class="ag-check-chips">
                  ${others.map((o) => `<label class="ag-check-chip">
                    <input type="checkbox" class="ag-team-sync-chk" value="${ctx.esc(o.key)}" ${syncSet.has(o.key) ? 'checked' : ''}>
                    <span>${ctx.esc(o.displayName)}</span>
                  </label>`).join('')}
                </div>
              </div>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal">取消</button>
              <button type="submit" class="btn primary">保存共享设置</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => ctx.$('#agTeamSubject')?.focus());
      return true;
    }

    return false;
  }

  /* ---------------- Upgraded Real Agent Chat Drawer & Rich Composer ---------------- */
  const TEXT_EXT_RE = /\.(txt|md|markdown|csv|tsv|json|yaml|yml|xml|html|htm|css|js|ts|jsx|tsx|cs|py|sql|log|ini|conf)$/i;
  const MAX_ATTACH_FILES = 5;
  const MAX_ATTACH_BYTES = 10 * 1024 * 1024;
  const MAX_TEXT_CHARS = 32000;

  function formatFileSize(bytes) {
    const n = Number(bytes) || 0;
    if (n < 1024) return `${n}B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1).replace(/\.0$/, '')}KB`;
    return `${(n / (1024 * 1024)).toFixed(1).replace(/\.0$/, '')}MB`;
  }

  function isTextFile(file) {
    const mime = String(file?.type || '').toLowerCase();
    if (mime.startsWith('text/') || /json|xml|yaml|csv|javascript/.test(mime)) return true;
    return TEXT_EXT_RE.test(String(file?.name || ''));
  }

  function readFileAsAttachment(file) {
    return new Promise((resolve) => {
      const base = {
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
        name: file.name || 'attachment',
        mime: file.type || 'application/octet-stream',
        size: Number(file.size) || 0,
        text: null,
        previewUrl: null,
      };
      if (typeof FileReader === 'undefined') {
        resolve(base);
        return;
      }
      if (isTextFile(file)) {
        const reader = new FileReader();
        reader.onload = () => {
          const content = String(reader.result || '');
          base.text = content.length > MAX_TEXT_CHARS
            ? `${content.slice(0, MAX_TEXT_CHARS)}\n...(已截断，总长 ${content.length} 字符)`
            : content;
          resolve(base);
        };
        reader.onerror = () => resolve(base);
        reader.readAsText(file, 'utf-8');
        return;
      }
      if (base.mime.startsWith('image/') && base.size <= 4 * 1024 * 1024) {
        const reader = new FileReader();
        reader.onload = () => {
          const url = String(reader.result || '');
          if (url.startsWith('data:image/')) base.previewUrl = url;
          resolve(base);
        };
        reader.onerror = () => resolve(base);
        reader.readAsDataURL(file);
        return;
      }
      resolve(base);
    });
  }

  function refreshComposerTarget(target) {
    if (!ctx) return;
    if (target === 'hero') {
      const wrap = ctx.$('#heroComposerWrap');
      if (wrap) wrap.innerHTML = renderHeroComposerHTML();
      return;
    }
    const wrap = ctx.$('.drawer-compose-wrap');
    if (wrap) {
      const active = detailFor(ag.chatAgentKey) || ag.agents[0] || { key: ag.chatAgentKey, displayName: ag.chatAgentKey };
      const skills = (ag.skillsByKey[active.key] || []).filter(
        (s) => s.enabled && String(s.triggerMode || 'chat').toLowerCase() !== 'auto',
      );
      wrap.innerHTML = renderChatComposerHTML(active, skills);
    } else if (ctx.state.drawer) {
      renderChatDrawer();
    }
  }

  async function addAttachments(target, fileList) {
    const files = [...(fileList || [])].filter(Boolean);
    if (!files.length) return;
    const list = target === 'hero' ? ag.heroAttachments : ag.chatAttachments;
    let rejected = 0;
    for (const file of files) {
      if (list.length >= MAX_ATTACH_FILES) {
        ctx.toast(`最多挂载 ${MAX_ATTACH_FILES} 个附件`, 'error');
        break;
      }
      if (file.size > MAX_ATTACH_BYTES) {
        rejected += 1;
        continue;
      }
      const item = await readFileAsAttachment(file);
      list.push(item);
    }
    if (rejected > 0) ctx.toast(`有 ${rejected} 个文件超过 10MB 限制已跳过`, 'error');
    refreshComposerTarget(target);
  }

  function modelOptionsFor(agentKey) {
    const llm = ctx?.state?.llm;
    const defaultModel = llm?.defaultModel || '';
    const modelOptions = Array.isArray(llm?.modelOptions) ? llm.modelOptions : [];
    const currentModel = boundModelFor(agentKey) || defaultModel;
    const options = [...new Set([currentModel, ...modelOptions].filter(Boolean))];
    return { currentModel, defaultModel, options };
  }

  function renderAttachChipsHTML(items, target) {
    if (!Array.isArray(items) || !items.length) return '';
    return `<div class="ag-attach-list">
      ${items.map((item) => `<span class="ag-attach-chip" title="${ctx.esc(item.name)} (${formatFileSize(item.size)})">
        ${item.previewUrl ? `<img class="ag-attach-thumb" src="${ctx.esc(item.previewUrl)}" alt="${ctx.esc(item.name)}">` : ctx.icon('paperclip')}
        <span class="ag-attach-name">${ctx.esc(item.name)}</span>
        <span class="ag-attach-size">${formatFileSize(item.size)}</span>
        <button type="button" class="ag-attach-rm" data-ag-action="${target}-remove-attach" data-attach-id="${ctx.esc(item.id)}" aria-label="移除附件">${ctx.icon('x')}</button>
      </span>`).join('')}
    </div>`;
  }

  function renderChatComposerHTML(active, skills) {
    const isGroup = ag.chatMode === 'group';
    const targetKey = isGroup ? 'commander' : active.key;
    const { currentModel, options } = modelOptionsFor(targetKey);
    const placeholder = isGroup
      ? '在群聊中发言（可选上方 @提及 指定专员，留空则全体参会专员接力发言）…'
      : `向 ${active.displayName || active.key} 发送消息...（Enter 发送，Shift+Enter 换行）`;
    return `<input type="file" id="chatAttachFile" multiple hidden>
    <form class="ag-rich-composer" id="commanderForm">
      ${renderAttachChipsHTML(ag.chatAttachments, 'chat')}
      <textarea id="commanderInput" class="ag-rich-input" rows="2" placeholder="${ctx.esc(placeholder)}" ${ag.chatSending ? 'disabled' : ''}>${ctx.esc(ag.chatDraft)}</textarea>
      <div class="ag-rich-bar">
        <div class="ag-rich-left">
          <button type="button" class="ag-rich-icon-btn" data-ag-action="chat-pick-attach" title="上传附件" aria-label="上传附件" ${ag.chatSending ? 'disabled' : ''}>${ctx.icon('plus')}</button>
          <div class="ag-rich-select-wrap" title="${isGroup ? '切换指挥官总结模型' : '切换当前 Agent 模型'}">
            <select id="chatModelSelect" class="ag-rich-select" data-key="${ctx.esc(targetKey)}" aria-label="切换模型" ${!options.length || ag.chatSending ? 'disabled' : ''}>
              ${options.length
                ? options.map((id) => `<option value="${ctx.esc(id)}"${id === currentModel ? ' selected' : ''}>${ctx.esc(id)}</option>`).join('')
                : '<option value="">默认模型</option>'}
            </select>
            ${ctx.icon('chevronDown', 'ag-rich-chev')}
          </div>
        </div>
        <div class="ag-rich-right">
          ${isGroup
            ? `<span class="ag-rich-hint">${ag.groupMentions.length ? `已选 @${ag.groupMentions.length} 位` : '全体接力'}</span>`
            : `<div class="ag-rich-select-wrap is-compact" title="指定 Skill 技能">
                ${ctx.icon('shield', 'ag-rich-prefix')}
                <select id="chatSkillSelect" class="ag-rich-select" aria-label="指定 Skill" ${ag.chatSending ? 'disabled' : ''}>
                  <option value=""${!ag.chatSkillKey ? ' selected' : ''}>自动</option>
                  ${skills.map((s) => `<option value="${ctx.esc(s.code)}"${s.code === ag.chatSkillKey ? ' selected' : ''}>${ctx.esc(s.name)}</option>`).join('')}
                </select>
                ${ctx.icon('chevronDown', 'ag-rich-chev')}
              </div>`}
          <button type="submit" class="ag-rich-send" title="发送（Enter）" aria-label="发送" ${ag.chatSending ? 'disabled' : ''}>${ctx.icon('arrow')}</button>
        </div>
      </div>
    </form>`;
  }

  function renderHeroComposerHTML() {
    if (!ctx) return '';
    if (!ctx.state.llm && !ctx.state.llmLoading) ctx.loadLlmSettings?.(false);
    const commander = detailFor('commander') || { key: 'commander', displayName: '指挥官' };
    const { currentModel, options } = modelOptionsFor('commander');
    return `<input type="file" id="heroAttachFile" multiple hidden>
    <form class="ag-rich-composer ag-rich-composer--hero" id="heroCommanderForm">
      ${renderAttachChipsHTML(ag.heroAttachments, 'hero')}
      <textarea id="heroCommanderInput" class="ag-rich-input" rows="2" placeholder="向指挥官下达任务，例如：用 SKU-204 产品图去 1688 找源头工厂，并批量生成 5 条投流视频...（Enter 发送，Shift+Enter 换行）">${ctx.esc(ag.heroDraft)}</textarea>
      <div class="ag-rich-bar">
        <div class="ag-rich-left">
          <button type="button" class="ag-rich-icon-btn" data-ag-action="hero-pick-attach" title="上传附件" aria-label="上传附件">${ctx.icon('plus')}</button>
          <div class="ag-rich-select-wrap" title="切换指挥官模型">
            <select id="heroModelSelect" class="ag-rich-select" data-key="${ctx.esc(commander.key)}" aria-label="切换指挥官模型" ${options.length ? '' : 'disabled'}>
              ${options.length
                ? options.map((id) => `<option value="${ctx.esc(id)}"${id === currentModel ? ' selected' : ''}>${ctx.esc(commander.displayName)} · ${ctx.esc(id)}</option>`).join('')
                : '<option value="">加载模型中…</option>'}
            </select>
            ${ctx.icon('chevronDown', 'ag-rich-chev')}
          </div>
        </div>
        <div class="ag-rich-right">
          <span class="ag-rich-hint">支持文本/图片附件</span>
          <button type="submit" class="ag-rich-send" title="发送指令（Enter）" aria-label="下达指令">${ctx.icon('arrow')}</button>
        </div>
      </div>
    </form>`;
  }

  async function openChatDrawer(agentKey, initialPrompt = '', skillKey = '', initialAttachments = null) {
    if (!ctx) return;
    const key = agentKey || ag.activeKey || ag.agents[0]?.key || 'commander';
    const agentChanged = ag.chatAgentKey !== key;
    ag.chatMode = 'single';
    ag.chatAgentKey = key;
    if (skillKey) ag.chatSkillKey = skillKey;
    else if (agentChanged) ag.chatSkillKey = '';

    if (agentChanged) {
      ag.chatConversationId = '';
      ag.chatMessages = [];
      ag.chatSessions = [];
      ag.chatDraft = '';
      ag.chatAttachments = [];
    }

    ctx.state.agentDetail = null;
    ctx.state.drawer = true;
    renderChatDrawer();

    if (!ctx.state.llm && !ctx.state.llmLoading) ctx.loadLlmSettings?.(false);
    if (!ag.agentsLoaded && !ag.agentsLoading) await loadAgents(false, { silent: true });
    loadAgentSkills(key, false);
    await loadChatSessions(key);

    const hasAttachments = Array.isArray(initialAttachments) && initialAttachments.length > 0;
    if (initialPrompt || hasAttachments) {
      await sendChatMessage(initialPrompt, initialAttachments);
    }
  }

  async function loadGroupList(force = false) {
    if (!ctx || ag.groupListLoading) return;
    if (ag.groupList.length && !force) return;
    ag.groupListLoading = true;
    const res = await ctx.apiRequest('GET', '/api/agents/groups?limit=20');
    ag.groupListLoading = false;
    if (res.ok) {
      ag.groupList = Array.isArray(res.data) ? res.data : [];
    }
    if (ctx.state.drawer && ag.chatMode === 'group') renderChatDrawer();
  }

  function applyGroupView(view) {
    if (!view) return;
    ag.groupId = view.conversationId || '';
    ag.groupTitle = view.title || '群聊会诊';
    ag.groupParticipants = Array.isArray(view.participants) ? view.participants : [];
    ag.groupMessages = Array.isArray(view.messages) ? view.messages : [];
    ag.groupMentions = ag.groupMentions.filter((m) => ag.groupParticipants.includes(m));
  }

  async function selectGroupSession(groupId) {
    ag.groupId = groupId || '';
    ag.groupMessages = [];
    ag.groupParticipants = [];
    ag.groupMentions = [];
    ag.groupEditingParticipants = false;
    if (!ag.groupId) {
      renderChatDrawer();
      return;
    }
    ag.groupLoading = true;
    renderChatDrawer();
    const res = await ctx.apiRequest('GET', `/api/agents/groups/${encodeURIComponent(ag.groupId)}`);
    ag.groupLoading = false;
    if (!res.ok) {
      ctx.toast(`群聊读取失败：${res.error}`, 'error');
    } else {
      applyGroupView(res.data);
    }
    renderChatDrawer();
    scrollChatToBottom();
  }

  async function openGroupDrawer(groupOrId = null) {
    if (!ctx) return;
    ag.chatMode = 'group';
    ag.chatAttachments = [];
    ag.groupEditingParticipants = false;
    ctx.state.agentDetail = null;
    ctx.state.drawer = true;

    if (!ctx.state.llm && !ctx.state.llmLoading) ctx.loadLlmSettings?.(false);
    if (!ag.agentsLoaded && !ag.agentsLoading) await loadAgents(false, { silent: true });

    if (groupOrId && typeof groupOrId === 'object') {
      applyGroupView(groupOrId);
      renderChatDrawer();
      scrollChatToBottom();
      await loadGroupList(true);
      return;
    }

    renderChatDrawer();
    await loadGroupList(true);
    const targetId = (typeof groupOrId === 'string' && groupOrId) || ag.groupId || ag.groupList[0]?.conversationId || '';
    if (targetId) {
      await selectGroupSession(targetId);
    }
  }

  async function saveGroupParticipants() {
    if (!ag.groupId || !ctx) return;
    const picked = ctx.$$('.ag-grp-edit-chk').filter((el) => el.checked).map((el) => el.value);
    if (!picked.length) {
      ctx.toast('群聊至少需要保留 1 位专员', 'error');
      return;
    }
    const res = await ctx.apiRequest(
      'PUT',
      `/api/agents/groups/${encodeURIComponent(ag.groupId)}/participants`,
      { participants: picked },
    );
    if (!res.ok) {
      ctx.toast(`更新参会人失败：${res.error}`, 'error');
      return;
    }
    ag.groupEditingParticipants = false;
    applyGroupView(res.data);
    renderChatDrawer();
    ctx.toast('群聊参会成员已更新');
  }

  async function sendGroupTurn(rawText) {
    if (ag.chatSending) return;
    if (!ag.groupId) {
      ctx.state.modal = { type: 'cmd-new-group', title: '' };
      ctx.renderModal();
      return;
    }
    const attachments = [...ag.chatAttachments];
    const raw = String(rawText || '').trim();
    if (!raw && !attachments.length) {
      ctx.toast('先输入要发起群聊讨论的问题或上传附件', 'error');
      ctx.$('#commanderInput')?.focus();
      return;
    }
    const text = raw || '请结合上传附件进行联合会诊分析';
    ag.chatDraft = '';
    ag.chatAttachments = [];
    ag.groupMessages.push({ role: 'user', name: '你', text, meta: attachments.length ? `附件 ${attachments.length} 个` : null });
    ag.chatSending = true;
    renderChatDrawer();
    scrollChatToBottom();

    const payload = {
      message: text,
      mentions: ag.groupMentions.length ? [...ag.groupMentions] : null,
      attachments: attachments.map(({ name, mime, size, text: txt }) => ({
        name,
        mime: mime || null,
        size: Number(size) || 0,
        text: txt || null,
      })),
    };
    const res = await ctx.apiRequest(
      'POST',
      `/api/agents/groups/${encodeURIComponent(ag.groupId)}/turn`,
      payload,
    );
    ag.chatSending = false;
    if (!res.ok) {
      ag.groupMessages.push({ role: 'error', name: '系统', text: `群聊发言失败：${res.error || '未知错误'}` });
    } else {
      applyGroupView(res.data);
      loadGroupList(true);
    }
    if (ctx.state.drawer) renderChatDrawer();
    scrollChatToBottom();
  }

  async function loadChatSessions(key) {
    if (!key || !ctx) return;
    ag.chatSessionsLoading = true;
    if (ctx.state.drawer && ag.chatAgentKey === key) renderChatDrawer();
    const res = await ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(key)}/sessions?limit=20`);
    ag.chatSessionsLoading = false;
    if (res.ok && res.data) {
      ag.chatSessions = Array.isArray(res.data.sessions) ? res.data.sessions : [];
    }
    if (ctx.state.drawer && ag.chatAgentKey === key) renderChatDrawer();
  }

  async function selectChatSession(conversationId) {
    const picked = ag.chatSessions.find((s) => s.conversationId === conversationId);
    if (picked && picked.kind === 'group') {
      await openGroupDrawer(picked.conversationId);
      return;
    }
    ag.chatConversationId = conversationId || '';
    ag.chatMessages = [];
    if (!ag.chatConversationId) {
      renderChatDrawer();
      return;
    }
    ag.chatLoading = true;
    renderChatDrawer();
    const res = await ctx.apiRequest(
      'GET',
      `/api/agents/${encodeURIComponent(ag.chatAgentKey)}/conversations/${encodeURIComponent(ag.chatConversationId)}`,
    );
    ag.chatLoading = false;
    if (!res.ok) {
      ctx.toast(`会话历史加载失败：${res.error}`, 'error');
    } else {
      const msgs = Array.isArray(res.data?.messages) ? res.data.messages : [];
      ag.chatMessages = msgs.map((m) => ({
        role: m.role === 'user' ? 'user' : 'assistant',
        text: m.text || '',
      }));
    }
    renderChatDrawer();
    scrollChatToBottom();
  }

  function scrollChatToBottom() {
    requestAnimationFrame(() => {
      const el = ctx.$('#drawerChat');
      if (el) el.scrollTop = el.scrollHeight;
    });
  }

  async function sendChatMessage(rawText, explicitAttachments = null) {
    if (ag.chatSending) return;
    const attachments = Array.isArray(explicitAttachments) ? explicitAttachments : [...ag.chatAttachments];
    const raw = String(rawText || '').trim();
    if (!raw && !attachments.length) {
      ctx.toast('先输入要发送的指令或上传附件', 'error');
      ctx.$('#commanderInput')?.focus();
      return;
    }
    const text = raw || '请查看我上传的附件';
    const key = ag.chatAgentKey || 'commander';
    ag.chatDraft = '';
    if (!explicitAttachments) ag.chatAttachments = [];
    ag.chatMessages.push({ role: 'user', text, attachments });
    ag.chatSending = true;
    renderChatDrawer();
    scrollChatToBottom();

    const payload = {
      message: text,
      conversationId: ag.chatConversationId || null,
      skillKey: ag.chatSkillKey || null,
      attachments: attachments.map(({ name, mime, size, text: txt }) => ({
        name,
        mime: mime || null,
        size: Number(size) || 0,
        text: txt || null,
      })),
    };
    const res = await ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(key)}/chat`, payload);
    ag.chatSending = false;

    if (!res.ok) {
      ag.chatMessages.push({ role: 'error', text: `调用失败：${res.error || '未知错误'}` });
      if (ctx.state.drawer) renderChatDrawer();
      scrollChatToBottom();
      return;
    }

    const data = res.data || {};
    if (data.conversationId) ag.chatConversationId = data.conversationId;
    const replyText = data.output || data.message || `状态：${data.status || 'completed'}`;
    ag.chatMessages.push({
      role: 'assistant',
      text: replyText,
      meta: {
        mode: data.mode,
        status: data.status,
        model: data.model,
        skill: data.skill,
        elapsedMs: data.elapsedMs,
        assembledTools: data.assembledTools,
        contextChars: data.contextChars,
        pendingApprovalIds: Array.isArray(data.pendingApprovalIds) ? data.pendingApprovalIds : [],
      },
      trace: Array.isArray(data.trace) ? data.trace : [],
    });

    if (ctx.state.drawer) renderChatDrawer();
    scrollChatToBottom();
    loadChatSessions(key);
  }

  function renderGroupBodyHTML() {
    if (ag.groupLoading) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取群聊会诊记录…</div>';
    }
    if (!ag.groupId) {
      return `<div class="chat-row agent"><div class="chat-bubble agent">
        <div>当前还没有选中的群聊会诊。点击上方 <b>+ 建群</b> 或在顶部「发起群聊会诊」中勾选专员开始多 Agent 协同讨论。</div>
      </div></div>`;
    }
    if (!ag.groupMessages.length) {
      return `<div class="chat-row agent"><div class="chat-bubble agent">
        <div>群聊「<strong>${ctx.esc(ag.groupTitle)}</strong>」已就绪。点选上方 <code>@专员</code> 可定向点名发言，不选则全体参会专员接力讨论后由指挥官收敛。</div>
      </div></div>`;
    }
    return ag.groupMessages.map((msg) => {
      if (msg.role === 'user') {
        return `<div class="chat-row user"><div class="chat-bubble user">
          ${msg.meta ? `<div class="ag-msg-attachments"><span class="ag-msg-attach-chip">${ctx.icon('paperclip')}<span>${ctx.esc(msg.meta)}</span></span></div>` : ''}
          <div>${ctx.esc(msg.text)}</div>
        </div></div>`;
      }
      if (msg.role === 'error') {
        return `<div class="chat-row agent"><div class="chat-bubble agent ag-chat-error">${ctx.esc(msg.text)}</div></div>`;
      }
      const speaker = ag.agents.find((a) => a.key === msg.role) || { key: msg.role, displayName: msg.name || msg.role };
      return `<div class="chat-row agent">
        <div class="chat-bubble agent ag-group-bubble">
          <div class="ag-group-speaker">
            ${agentAvatarBadge(speaker, 'xs')}
            <b>${ctx.esc(msg.name || speaker.displayName || msg.role)}</b>
            ${msg.meta ? `<span class="ag-meta-pill">${ctx.esc(msg.meta)}</span>` : ''}
          </div>
          <div class="ag-chat-md">${ctx.fmt(msg.text).replace(/\n/g, '<br>')}</div>
          ${msg.canAdopt ? `<div class="ag-group-adopt">
            <button type="button" class="user-act-btn" data-cmd-action="open-new-task" data-title="${ctx.esc(ag.groupTitle || '群聊会诊方案落地')}">${ctx.icon('plus')}<span>采纳并新建任务</span></button>
          </div>` : ''}
        </div>
      </div>`;
    }).join('');
  }

  function renderChatDrawer() {
    if (!ctx) return;
    const root = ctx.$('#drawerRoot');
    if (!root) return;
    if (!ctx.state.drawer) {
      root.innerHTML = '';
      return;
    }

    const isGroup = ag.chatMode === 'group';
    const active = detailFor(ag.chatAgentKey) || ag.agents[0] || { key: ag.chatAgentKey, displayName: ag.chatAgentKey, quickPrompts: [] };
    const prompts = isGroup ? [] : (Array.isArray(active.quickPrompts) ? active.quickPrompts : []);
    const skills = isGroup ? [] : (ag.skillsByKey[active.key] || []).filter(
      (s) => s.enabled && String(s.triggerMode || 'chat').toLowerCase() !== 'auto',
    );
    const agentOptions = ag.agents.length ? ag.agents : [active];
    const specialists = ag.agents.filter((a) => a.key !== 'commander' && a.enabled !== false);
    const participantObjs = ag.groupParticipants
      .map((k) => ag.agents.find((a) => a.key === k) || { key: k, displayName: k })
      .filter((a) => a.key !== 'commander');

    root.innerHTML = `<div class="ag-drawer-backdrop" data-ag-action="close-chat-drawer" aria-hidden="true"></div>
    <aside class="commander-drawer ag-chat-drawer" data-stop>
      <div class="drawer-top">
        <div class="drawer-title-row">
          <div class="ag-mode-tabs" role="tablist">
            <button type="button" class="ag-mode-tab ${!isGroup ? 'active' : ''}" data-ag-action="chat-mode-single">单聊</button>
            <button type="button" class="ag-mode-tab ${isGroup ? 'active' : ''}" data-ag-action="chat-mode-group">群聊会诊</button>
          </div>
          <div class="ag-inline-actions">
            ${isGroup
              ? `<button type="button" class="user-act-btn" data-cmd-action="open-new-group">${ctx.icon('plus')}<span>建群</span></button>`
              : `<button type="button" class="user-act-btn" data-ag-action="chat-new-session" title="新建空白会话">${ctx.icon('plus')}<span>新会话</span></button>`}
            <button type="button" class="drawer-close" data-ag-action="close-chat-drawer" data-action="close-drawer" title="收起抽屉" aria-label="收起抽屉">${ctx.icon('x')}</button>
          </div>
        </div>

        ${isGroup ? `
          <div class="ag-drawer-session-row">
            <select id="chatGroupSelect" class="ag-drawer-select ag-drawer-session-select" aria-label="选择群聊会诊">
              <option value="">${ag.groupList.length ? '请选择群聊会诊…' : '暂无群聊会诊'}</option>
              ${ag.groupList.map((g) => `<option value="${ctx.esc(g.conversationId)}"${g.conversationId === ag.groupId ? ' selected' : ''}>${ctx.esc(g.title)} (${Number(g.messageCount || 0)}条)</option>`).join('')}
            </select>
            <button type="button" class="mcp-icon-btn" data-ag-action="group-refresh" title="刷新群聊" ${ag.groupListLoading ? 'disabled' : ''}>${ctx.icon('refresh')}</button>
            <button type="button" class="user-act-btn" data-ag-action="group-toggle-members" ${ag.groupId ? '' : 'disabled'}>成员(${ag.groupParticipants.length})</button>
          </div>
          ${ag.groupEditingParticipants && ag.groupId ? `<div class="ag-group-members-edit">
            <div class="ag-check-chips">
              ${specialists.map((s) => `<label class="ag-check-chip">
                <input type="checkbox" class="ag-grp-edit-chk" value="${ctx.esc(s.key)}" ${ag.groupParticipants.includes(s.key) ? 'checked' : ''}>
                <span>${ctx.esc(s.displayName)}</span>
              </label>`).join('')}
            </div>
            <div class="ag-inline-actions" style="justify-content:flex-end;margin-top:6px">
              <button type="button" class="btn small" data-ag-action="group-toggle-members">取消</button>
              <button type="button" class="btn primary small" data-ag-action="group-save-members">保存成员</button>
            </div>
          </div>` : (ag.groupId && participantObjs.length ? `<div class="ag-mention-bar">
            <span class="ag-mention-label">@点名：</span>
            ${participantObjs.map((p) => {
              const on = ag.groupMentions.includes(p.key);
              return `<button type="button" class="ag-mention-chip ${on ? 'active' : ''}" data-ag-action="group-toggle-mention" data-key="${ctx.esc(p.key)}">@${ctx.esc(p.displayName)}</button>`;
            }).join('')}
          </div>` : '')}
        ` : `
          <div class="ag-drawer-agent-row">
            <div class="drawer-title">
              ${agentAvatarBadge(active, 'xs')}
              <select id="chatAgentSelect" class="ag-drawer-select" aria-label="选择对话 Agent">
                ${agentOptions.map((a) => `<option value="${ctx.esc(a.key)}"${a.key === active.key ? ' selected' : ''}>${ctx.esc(a.displayName || a.name)} (${ctx.esc(a.key)})</option>`).join('')}
              </select>
            </div>
            <button type="button" class="user-act-btn" data-exp-action="open-settings" data-key="${ctx.esc(active.key)}" title="配置专家身份、插件与技能">${ctx.icon('sliders')}<span>专家设置</span></button>
          </div>

          <div class="ag-drawer-session-row">
            <select id="chatSessionSelect" class="ag-drawer-select ag-drawer-session-select" aria-label="历史会话">
              <option value=""${!ag.chatConversationId ? ' selected' : ''}>当前新会话</option>
              ${ag.chatSessions.map((s) => {
                const rawTitle = s.kind === 'group' && s.title ? `[群聊] ${s.title}` : (s.preview || s.conversationId);
                const shortTitle = rawTitle.length > 24 ? `${rawTitle.slice(0, 24)}…` : rawTitle;
                return `<option value="${ctx.esc(s.conversationId)}" title="${ctx.esc(rawTitle)}"${s.conversationId === ag.chatConversationId ? ' selected' : ''}>${ctx.esc(shortTitle)} (${Number(s.messageCount || 0)}条)</option>`;
              }).join('')}
            </select>
            <button type="button" class="mcp-icon-btn" data-ag-action="chat-refresh-sessions" title="刷新会话列表" ${ag.chatSessionsLoading ? 'disabled' : ''}>${ctx.icon('refresh')}</button>
            <button type="button" class="mcp-icon-btn" data-ag-action="chat-archive-session" title="归档当前会话" ${ag.chatConversationId ? '' : 'disabled'}>${ctx.icon('archive')}</button>
            <button type="button" class="mcp-icon-btn danger" data-ag-action="chat-delete-session" title="删除当前会话" ${ag.chatConversationId ? '' : 'disabled'}>${ctx.icon('trash')}</button>
          </div>

          ${prompts.length ? `<div class="drawer-quick">
            ${prompts.map((p) => `<button type="button" class="quick-chip" data-ag-action="chat-quick" data-text="${ctx.esc(p)}">${ctx.esc(p)}</button>`).join('')}
          </div>` : ''}
        `}
      </div>

      <div class="drawer-chat" id="drawerChat">
        ${isGroup
          ? renderGroupBodyHTML()
          : (ag.chatLoading
            ? '<div class="empty-line"><span class="spinner"></span>正在加载会话历史…</div>'
            : ag.chatMessages.length
              ? ag.chatMessages.map(renderChatBubbleHTML).join('')
              : `<div class="chat-row agent"><div class="chat-bubble agent">
                  <div>当前对话角色：<strong>${ctx.esc(active.displayName || active.key)}</strong>（<code>${ctx.esc(active.key)}</code>）。${ctx.esc(active.description || '')}</div>
                  <div class="ag-chat-hint">点击上方快捷指令或直接输入消息，将真实调用 <code>POST /api/agents/${ctx.esc(active.key)}/chat</code>。</div>
                </div></div>`)}
        ${ag.chatSending ? `<div class="chat-row agent"><div class="chat-bubble agent"><span class="spinner"></span>${isGroup ? '正在等待各专员与指挥官接力发言…' : '正在等待 Agent 执行与回复…'}</div></div>` : ''}
      </div>

      <div class="drawer-compose-wrap">
        ${renderChatComposerHTML(active, skills)}
      </div>
    </aside>`;
    requestAnimationFrame(() => ctx.$('#commanderInput')?.focus());
  }

  function renderChatBubbleHTML(msg) {
    if (msg.role === 'user') {
      const files = Array.isArray(msg.attachments) ? msg.attachments : [];
      return `<div class="chat-row user"><div class="chat-bubble user">
        ${files.length ? `<div class="ag-msg-attachments">
          ${files.map((f) => `<span class="ag-msg-attach-chip">${ctx.icon('paperclip')}<span>${ctx.esc(f.name)}</span></span>`).join('')}
        </div>` : ''}
        <div>${ctx.esc(msg.text)}</div>
      </div></div>`;
    }
    if (msg.role === 'error') {
      return `<div class="chat-row agent"><div class="chat-bubble agent ag-chat-error">${ctx.esc(msg.text)}</div></div>`;
    }
    const meta = msg.meta;
    const trace = Array.isArray(msg.trace) ? msg.trace : [];
    const metaTags = meta ? [
      meta.mode ? `模式:${meta.mode}` : '',
      meta.model ? `模型:${meta.model}` : '',
      meta.skill ? `Skill:${meta.skill}` : '',
      meta.elapsedMs != null ? `${meta.elapsedMs}ms` : '',
      meta.assembledTools != null ? `工具:${meta.assembledTools}` : '',
      meta.contextChars ? `上下文:${meta.contextChars}字` : '',
    ].filter(Boolean) : [];

    return `<div class="chat-row agent">
      <div class="chat-bubble agent">
        <div class="ag-chat-md">${ctx.fmt(msg.text).replace(/\n/g, '<br>')}</div>
        ${meta?.pendingApprovalIds?.length ? `<div class="mcp-alert cmd-chat-approval" style="margin-top:8px">
          <div>已触发人工审批挂起（${meta.pendingApprovalIds.length} 项）：<code>${ctx.esc(meta.pendingApprovalIds.join(', '))}</code></div>
          <button type="button" class="user-act-btn" data-cmd-action="goto-approval" data-id="${ctx.esc(meta.pendingApprovalIds[0])}">去审批 →</button>
        </div>` : ''}
        ${metaTags.length ? `<div class="ag-chat-meta">${metaTags.map((t) => `<span>${ctx.esc(t)}</span>`).join('')}</div>` : ''}
        ${trace.length ? `<details class="ag-chat-trace">
          <summary>工具调用轨迹（${trace.length} 次）</summary>
          <div class="ag-trace-list">
            ${trace.map((item) => `<div class="ag-trace-item">
              <div class="ag-trace-top">
                <code>${ctx.esc(item.tool || item.name || item.toolName || 'tool')}</code>
                <span>${ctx.esc(item.status || '')}${item.elapsedMs != null ? ` · ${item.elapsedMs}ms` : ''}</span>
              </div>
              ${item.summary || item.error || item.output ? `<div class="ag-trace-detail">${ctx.esc(item.summary || item.error || item.output)}</div>` : ''}
            </div>`).join('')}
          </div>
        </details>` : ''}
      </div>
    </div>`;
  }

  /* ---------------- Actions & Submissions ---------------- */
  async function updateAgentModel(key, modelId) {
    if (!key || !modelId || !ctx.state.llm) return;
    const bindings = {};
    for (const b of ctx.state.llm.bindings || []) {
      if (b.agentId && b.model) bindings[b.agentId] = b.model;
    }
    bindings[key] = modelId;
    const res = await ctx.apiRequest('PUT', '/api/llm/bindings', { bindings });
    if (!res.ok) {
      ctx.toast(`模型分派失败：${res.error}`, 'error');
      renderAgentsPage();
      return;
    }
    ctx.state.llm = res.data || ctx.state.llm;
    rerenderIfActive();
    ctx.toast(`${detailFor(key)?.displayName || key} 已切换至 ${modelId}`);
  }

  async function saveServerSlice(serverId) {
    const key = ag.activeKey;
    if (!key || !serverId || ag.mcpBusy) return;
    const serverTools = ag.toolsCatalog.filter((t) => t.serverId === serverId);
    const selected = [...getDraftSetForServer(key, serverId, serverTools)];
    ag.mcpBusy = `save:${serverId}`;
    renderAgentsPage();
    const res = await ctx.apiRequest(
      'PUT',
      `/api/agents/${encodeURIComponent(key)}/mcp-slices/${encodeURIComponent(serverId)}`,
      { tools: selected },
    );
    ag.mcpBusy = null;
    if (!res.ok) {
      renderAgentsPage();
      ctx.toast(`保存切片失败：${res.error}`, 'error');
      return;
    }
    if (!ag.slicesByKey[key]) ag.slicesByKey[key] = {};
    ag.slicesByKey[key][serverId] = Array.isArray(res.data?.tools) ? res.data.tools : selected;
    if (ag.sliceDrafts[key]) delete ag.sliceDrafts[key][serverId];
    renderAgentsPage();
    ctx.toast(`已保存 ${serverId} 工具切片（${selected.length} 个工具）`);
  }

  async function resetServerSlice(serverId) {
    const key = ag.activeKey;
    if (!key || !serverId || ag.mcpBusy) return;
    ag.mcpBusy = `reset:${serverId}`;
    renderAgentsPage();
    const res = await ctx.apiRequest(
      'DELETE',
      `/api/agents/${encodeURIComponent(key)}/mcp-slices/${encodeURIComponent(serverId)}`,
    );
    ag.mcpBusy = null;
    if (!res.ok) {
      renderAgentsPage();
      ctx.toast(`恢复默认失败：${res.error}`, 'error');
      return;
    }
    if (ag.slicesByKey[key]) delete ag.slicesByKey[key][serverId];
    if (ag.sliceDrafts[key]) delete ag.sliceDrafts[key][serverId];
    renderAgentsPage();
    ctx.toast(`已恢复 ${serverId} 为名册默认授权`);
  }

  async function submitSkillForm(event) {
    event.preventDefault();
    const m = ctx.state.modal;
    if (!m || m.type !== 'agent-skill') return;
    const isEdit = m.mode === 'edit';
    const code = String(ctx.$('#agSkillCode')?.value || '').trim();
    const name = String(ctx.$('#agSkillName')?.value || '').trim();
    const description = String(ctx.$('#agSkillDesc')?.value || '').trim();
    const triggerMode = String(ctx.$('#agSkillTrigger')?.value || 'chat');
    const prompt = String(ctx.$('#agSkillPrompt')?.value || '').trim();
    const temperature = Number(ctx.$('#agSkillTemp')?.value ?? 0.7);
    const maxOutputTokens = Number(ctx.$('#agSkillTokens')?.value ?? 2048);
    const retry = Number(ctx.$('#agSkillRetry')?.value ?? 2);
    const enabled = !!ctx.$('#agSkillEnabled')?.checked;

    if (!/^[a-z0-9][a-z0-9-_]{1,63}$/.test(code)) {
      ctx.toast('Skill code 需以小写字母/数字开头，2–64 位（含小写字母/数字/-/_）', 'error');
      ctx.$('#agSkillCode')?.focus();
      return;
    }
    if (!name) {
      ctx.toast('Skill 名称不能为空', 'error');
      ctx.$('#agSkillName')?.focus();
      return;
    }
    if (!prompt) {
      ctx.toast('SOP 核心作业指令不能为空', 'error');
      ctx.$('#agSkillPrompt')?.focus();
      return;
    }

    const checkedTools = ctx.$$('.ag-skill-tool-chk').filter((el) => el.checked).map((el) => el.value);
    const extraTools = String(ctx.$('#agSkillExtraTools')?.value || '')
      .split(/[,，\n]+/)
      .map((s) => s.trim())
      .filter(Boolean);
    const allowedTools = [...new Set([...checkedTools, ...extraTools])];

    const body = {
      code,
      name,
      description: description || null,
      agent: m.agentKey,
      enabled,
      triggerMode,
      allowedTools,
      prompt,
      temperature: Number.isFinite(temperature) ? temperature : 0.7,
      maxOutputTokens: Number.isFinite(maxOutputTokens) ? maxOutputTokens : 2048,
      retry: Number.isFinite(retry) ? retry : 2,
    };

    const res = isEdit
      ? await ctx.apiRequest('PUT', `/api/skills/${encodeURIComponent(code)}`, body)
      : await ctx.apiRequest('POST', '/api/skills', body);
    if (!res.ok) {
      ctx.toast(`${isEdit ? '更新' : '创建'} Skill 失败：${res.error}`, 'error');
      return;
    }
    ctx.state.modal = null;
    ctx.renderModal();
    await loadAgentSkills(m.agentKey, true);
    ctx.toast(isEdit ? `已更新 Skill「${name}」` : `已创建 Skill「${name}」`);
  }

  async function submitMemoryForm(event) {
    event.preventDefault();
    const m = ctx.state.modal;
    if (!m || m.type !== 'agent-memory') return;
    const subject = String(ctx.$('#agMemSubject')?.value || '').trim();
    const metric = String(ctx.$('#agMemMetric')?.value || '').trim();
    const valueText = String(ctx.$('#agMemValue')?.value || '').trim();
    const tags = String(ctx.$('#agMemTags')?.value || '').trim();
    const confidence = Number(ctx.$('#agMemConfidence')?.value ?? 1.0);
    const expRaw = String(ctx.$('#agMemExpires')?.value || '').trim();
    const expiresAt = expRaw ? new Date(expRaw).toISOString() : null;
    const syncAgentKeys = ctx.$$('.ag-mem-sync-chk').filter((el) => el.checked).map((el) => el.value);
    const confirmed = !!ctx.$('#agMemConfirmed')?.checked;

    if (!subject || !valueText) {
      ctx.toast('规则主题与内容不能为空', 'error');
      return;
    }

    const body = {
      subject,
      metric: metric || null,
      valueText,
      confidence: Number.isFinite(confidence) ? confidence : 1.0,
      tags: tags || null,
      expiresAt,
      syncAgentKeys,
      confirmed,
    };
    const isEdit = m.mode === 'edit';
    const url = isEdit
      ? `/api/agents/${encodeURIComponent(m.agentKey)}/memory/${m.memory.id}`
      : `/api/agents/${encodeURIComponent(m.agentKey)}/memory`;
    const res = await ctx.apiRequest(isEdit ? 'PUT' : 'POST', url, body);
    if (!res.ok) {
      ctx.toast(`${isEdit ? '更新' : '创建'}记忆失败：${res.error}`, 'error');
      return;
    }
    ctx.state.modal = null;
    ctx.renderModal();
    ag.teamLoaded = false;
    await loadAgentMemory(m.agentKey, true);
    ctx.toast(isEdit ? '记忆规则已更新' : '记忆规则已创建');
  }

  async function submitKnowledgeForm(event) {
    event.preventDefault();
    const m = ctx.state.modal;
    if (!m || m.type !== 'agent-knowledge') return;
    const title = String(ctx.$('#agKnowTitle')?.value || '').trim();
    const tags = String(ctx.$('#agKnowTags')?.value || '').trim();
    const content = String(ctx.$('#agKnowContent')?.value || '').trim();
    const enabled = ctx.$('#agKnowEnabled') ? !!ctx.$('#agKnowEnabled').checked : true;
    if (!title || !content) {
      ctx.toast('知识标题与正文不能为空', 'error');
      return;
    }
    const isEdit = m.mode === 'edit';
    const url = isEdit
      ? `/api/agents/${encodeURIComponent(m.agentKey)}/knowledge/${m.doc.id}`
      : `/api/agents/${encodeURIComponent(m.agentKey)}/knowledge`;
    const res = await ctx.apiRequest(isEdit ? 'PUT' : 'POST', url, isEdit ? { title, tags: tags || null, content, enabled } : { title, tags: tags || null, content });
    if (!res.ok) {
      ctx.toast(`${isEdit ? '保存' : '创建'}知识失败：${res.error}`, 'error');
      return;
    }
    ctx.state.modal = null;
    ctx.renderModal();
    await loadAgentMemory(m.agentKey, true);
    ctx.toast(isEdit ? '知识条目已更新' : '知识条目已添加');
  }

  async function submitTeamRuleForm(event) {
    event.preventDefault();
    const m = ctx.state.modal;
    if (!m || m.type !== 'agent-team-memory') return;
    const subject = String(ctx.$('#agTeamSubject')?.value || '').trim();
    const metric = String(ctx.$('#agTeamMetric')?.value || '').trim();
    const valueText = String(ctx.$('#agTeamValue')?.value || '').trim();
    const tags = String(ctx.$('#agTeamTags')?.value || '').trim();
    const expRaw = String(ctx.$('#agTeamExpires')?.value || '').trim();
    const expiresAt = expRaw ? new Date(expRaw).toISOString() : null;
    const syncAgentKeys = ctx.$$('.ag-team-sync-chk').filter((el) => el.checked).map((el) => el.value);
    if (!subject || !valueText) {
      ctx.toast('共享规则主题与正文不能为空', 'error');
      return;
    }
    const res = await ctx.apiRequest(
      'PUT',
      `/api/agents/${encodeURIComponent(m.agentKey)}/memory/team/${m.rule.id}`,
      { subject, metric: metric || null, valueText, tags: tags || null, syncAgentKeys, expiresAt },
    );
    if (!res.ok) {
      ctx.toast(`更新共享规则失败：${res.error}`, 'error');
      return;
    }
    ctx.state.modal = null;
    ctx.renderModal();
    ag.teamLoaded = false;
    await loadAgentMemory(m.agentKey, true);
    ctx.toast('团队共享规则已更新');
  }

  /* ---------------- Global Event Delegation ---------------- */
  function handleClick(event) {
    if (!ctx) return false;
    if (window.ExpertUI?.handleClick(event)) return true;
    const actionEl = event.target.closest('[data-ag-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.agAction;
    const agent = currentAgent();

    if (action === 'goto-agent') {
      const key = actionEl.dataset.key;
      if (key) {
        ag.activeKey = key;
        ctx.showView('agents');
        ensureActiveTabData(false);
      }
      return true;
    }
    if (action === 'select-agent') {
      selectAgent(actionEl.dataset.key);
      return true;
    }
    if (action === 'filter-status') {
      ag.statusFilter = actionEl.dataset.status || 'all';
      renderAgentsPage();
      return true;
    }
    if (action === 'refresh-all') {
      if (ag.activeKey) delete ag.detailsByKey[ag.activeKey];
      ag.toolsLoaded = false;
      ag.teamLoaded = false;
      loadAgents(true);
      return true;
    }
    if (action === 'set-tab') {
      ag.tab = actionEl.dataset.agTab || 'overview';
      renderAgentsPage();
      ensureActiveTabData(false);
      return true;
    }
    if (action === 'close-chat-drawer') {
      ctx.state.drawer = false;
      ctx.state.agentDetail = null;
      renderChatDrawer();
      return true;
    }
    if (action === 'open-agent-chat') {
      const targetKey = actionEl.dataset.key || agent?.key || 'commander';
      if (ctx.state.drawer && ag.chatAgentKey === targetKey) {
        ctx.state.drawer = false;
        ctx.state.agentDetail = null;
        renderChatDrawer();
      } else {
        openChatDrawer(targetKey);
      }
      return true;
    }
    if (action === 'run-quick-prompt') {
      openChatDrawer(actionEl.dataset.key || agent?.key || 'commander', actionEl.dataset.text || '');
      return true;
    }
    if (action === 'copy-prompt') {
      const full = detailFor(actionEl.dataset.key || agent?.key);
      const text = full?.systemPrompt || full?.systemPromptPreview || '';
      if (text && navigator.clipboard?.writeText) {
        navigator.clipboard.writeText(text).then(() => ctx.toast('人设 System Prompt 已复制')).catch(() => ctx.toast('复制成功（预览环境）'));
      } else {
        ctx.toast('人设 System Prompt 已准备就绪');
      }
      return true;
    }
    if (action === 'toggle-prompt-expand') {
      const k = actionEl.dataset.key || agent?.key;
      if (k) {
        ag.promptExpanded[k] = !ag.promptExpanded[k];
        renderAgentsPage();
      }
      return true;
    }

    // MCP slice actions
    if (action === 'refresh-mcp' && agent) {
      ag.toolsLoaded = false;
      loadAgentMcpSlices(agent.key, true);
      return true;
    }
    if ((action === 'slice-select-all' || action === 'slice-clear') && agent) {
      const sid = actionEl.dataset.server;
      const serverTools = ag.toolsCatalog.filter((t) => t.serverId === sid);
      const drafts = ensureDraftMap(agent.key);
      drafts[sid] = action === 'slice-select-all' ? new Set(serverTools.map((t) => t.name)) : new Set();
      renderAgentsPage();
      return true;
    }
    if (action === 'slice-save') {
      saveServerSlice(actionEl.dataset.server);
      return true;
    }
    if (action === 'slice-reset') {
      resetServerSlice(actionEl.dataset.server);
      return true;
    }

    // Skill actions
    if (action === 'refresh-skills' && agent) {
      loadAgentSkills(agent.key, true);
      return true;
    }
    if (action === 'new-skill' && agent) {
      ctx.state.modal = { type: 'agent-skill', mode: 'create', agentKey: agent.key, skill: null };
      ctx.renderModal();
      return true;
    }
    if (action === 'edit-skill' && agent) {
      const list = ag.skillsByKey[agent.key] || [];
      const skill = list.find((s) => s.code === actionEl.dataset.code);
      if (skill) {
        ctx.state.modal = { type: 'agent-skill', mode: 'edit', agentKey: agent.key, skill };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'toggle-skill' && agent) {
      const code = actionEl.dataset.code;
      const list = ag.skillsByKey[agent.key] || [];
      const skill = list.find((s) => s.code === code);
      if (skill && !ag.skillsBusy) {
        ag.skillsBusy = code;
        renderAgentsPage();
        ctx.apiRequest('POST', `/api/skills/${encodeURIComponent(code)}/toggle`, { enabled: !skill.enabled }).then((res) => {
          ag.skillsBusy = null;
          if (!res.ok) {
            renderAgentsPage();
            ctx.toast(`切换失败：${res.error}`, 'error');
            return;
          }
          loadAgentSkills(agent.key, true);
          ctx.toast(`Skill「${skill.name}」已${skill.enabled ? '停用' : '启用'}`);
        });
      }
      return true;
    }
    if (action === 'delete-skill' && agent) {
      const code = actionEl.dataset.code;
      if (!code || ag.skillsBusy) return true;
      if (!window.confirm(`确定删除 Skill「${code}」？删除后对应 YAML 文件将被移除。`)) return true;
      ag.skillsBusy = code;
      renderAgentsPage();
      ctx.apiRequest('DELETE', `/api/skills/${encodeURIComponent(code)}`).then((res) => {
        ag.skillsBusy = null;
        if (!res.ok) {
          renderAgentsPage();
          ctx.toast(`删除失败：${res.error}`, 'error');
          return;
        }
        loadAgentSkills(agent.key, true);
        ctx.toast(`已删除 Skill ${code}`);
      });
      return true;
    }
    if (action === 'chat-with-skill') {
      openChatDrawer(actionEl.dataset.key || agent?.key || 'commander', '', actionEl.dataset.code || '');
      return true;
    }

    // Memory & Knowledge actions
    if (action === 'set-memory-subtab') {
      ag.memorySubTab = actionEl.dataset.subtab || 'rules';
      renderAgentsPage();
      if (ag.memorySubTab === 'team' && agent && !ag.teamLoaded) loadTeamMemories(agent.key, false);
      return true;
    }
    if (action === 'refresh-memory' && agent) {
      ag.teamLoaded = false;
      loadAgentMemory(agent.key, true);
      return true;
    }
    if (action === 'filter-memory-status') {
      ag.memoryStatusFilter = actionEl.dataset.status || 'all';
      renderAgentsPage();
      return true;
    }
    if (action === 'new-memory' && agent) {
      ctx.state.modal = { type: 'agent-memory', mode: 'create', agentKey: agent.key, memory: null };
      ctx.renderModal();
      return true;
    }
    if (action === 'edit-memory' && agent) {
      const list = ag.memoryBundleByKey[agent.key]?.memories || [];
      const memory = list.find((m) => String(m.id) === String(actionEl.dataset.id));
      if (memory) {
        ctx.state.modal = { type: 'agent-memory', mode: 'edit', agentKey: agent.key, memory };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'archive-memory' && agent) {
      const id = actionEl.dataset.id;
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/${encodeURIComponent(id)}/archive`, {}).then((res) => {
        if (!res.ok) return ctx.toast(`归档失败：${res.error}`, 'error');
        ag.teamLoaded = false;
        loadAgentMemory(agent.key, true);
        ctx.toast('记忆规则已归档');
      });
      return true;
    }
    if (action === 'delete-memory' && agent) {
      const id = actionEl.dataset.id;
      if (!window.confirm('确定删除这条记忆规则？')) return true;
      ctx.apiRequest('DELETE', `/api/agents/${encodeURIComponent(agent.key)}/memory/${encodeURIComponent(id)}`).then((res) => {
        if (!res.ok) return ctx.toast(`删除失败：${res.error}`, 'error');
        ag.teamLoaded = false;
        loadAgentMemory(agent.key, true);
        ctx.toast('记忆规则已删除');
      });
      return true;
    }
    if (action === 'run-learn' && agent) {
      if (ag.memoryBusy) return true;
      ag.memoryBusy = 'learn';
      renderAgentsPage();
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/learn`, {}).then((res) => {
        ag.memoryBusy = null;
        if (!res.ok) {
          renderAgentsPage();
          return ctx.toast(`自学习扫描失败：${res.error}`, 'error');
        }
        ag.learnResultByKey[agent.key] = res.data;
        loadAgentMemory(agent.key, true);
        ctx.toast(`扫描完成：新增 ${res.data?.added ?? 0} 条候选规则`);
      });
      return true;
    }
    if (action === 'confirm-candidate' && agent) {
      const id = actionEl.dataset.id;
      const replace = actionEl.dataset.replace === '1';
      const card = actionEl.closest('[data-learn-id]');
      const syncAgentKeys = card
        ? ctx.$$('.ag-cand-sync-chk', card).filter((el) => el.checked).map((el) => el.value)
        : [];
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/${encodeURIComponent(id)}/confirm`, {
        replace,
        syncAgentKeys,
      }).then((res) => {
        if (!res.ok) return ctx.toast(`确认失败：${res.error}`, 'error');
        ag.teamLoaded = false;
        loadAgentMemory(agent.key, true);
        ctx.toast(replace ? '已确认新规则并归档冲突旧规则' : '候选规则已确认入库');
      });
      return true;
    }
    if (action === 'reject-candidate' && agent) {
      const id = actionEl.dataset.id;
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/${encodeURIComponent(id)}/reject`, {}).then((res) => {
        if (!res.ok) return ctx.toast(`驳回失败：${res.error}`, 'error');
        loadAgentMemory(agent.key, true);
        ctx.toast('已驳回该候选规则');
      });
      return true;
    }
    if (action === 'new-knowledge' && agent) {
      ctx.state.modal = { type: 'agent-knowledge', mode: 'create', agentKey: agent.key, doc: null };
      ctx.renderModal();
      return true;
    }
    if (action === 'edit-knowledge' && agent) {
      const list = ag.memoryBundleByKey[agent.key]?.knowledge || [];
      const doc = list.find((d) => String(d.id) === String(actionEl.dataset.id));
      if (doc) {
        ctx.state.modal = { type: 'agent-knowledge', mode: 'edit', agentKey: agent.key, doc };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'toggle-knowledge' && agent) {
      const list = ag.memoryBundleByKey[agent.key]?.knowledge || [];
      const doc = list.find((d) => String(d.id) === String(actionEl.dataset.id));
      if (doc) {
        ctx.apiRequest('PUT', `/api/agents/${encodeURIComponent(agent.key)}/knowledge/${doc.id}`, {
          title: doc.title,
          tags: doc.tags || null,
          content: doc.content,
          enabled: !doc.enabled,
        }).then((res) => {
          if (!res.ok) return ctx.toast(`切换失败：${res.error}`, 'error');
          loadAgentMemory(agent.key, true);
          ctx.toast(`知识条目已${doc.enabled ? '停用' : '启用'}`);
        });
      }
      return true;
    }
    if (action === 'delete-knowledge' && agent) {
      const id = actionEl.dataset.id;
      if (!window.confirm('确定删除该知识文档？')) return true;
      ctx.apiRequest('DELETE', `/api/agents/${encodeURIComponent(agent.key)}/knowledge/${encodeURIComponent(id)}`).then((res) => {
        if (!res.ok) return ctx.toast(`删除失败：${res.error}`, 'error');
        loadAgentMemory(agent.key, true);
        ctx.toast('知识文档已删除');
      });
      return true;
    }
    if (action === 'refresh-team' && agent) {
      loadTeamMemories(agent.key, true);
      return true;
    }
    if (action === 'broadcast-team' && agent) {
      if (ag.memoryBusy) return true;
      if (!window.confirm(`确定将「${agent.displayName}」的所有生效记忆一键同步给其他启用中的 Agent？`)) return true;
      ag.memoryBusy = 'broadcast';
      renderAgentsPage();
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/team/broadcast`, {}).then((res) => {
        ag.memoryBusy = null;
        if (!res.ok) {
          renderAgentsPage();
          return ctx.toast(`广播失败：${res.error}`, 'error');
        }
        ag.teamLoaded = false;
        loadAgentMemory(agent.key, true);
        ctx.toast(`已同步 ${res.data?.shared ?? 0} 条规则给团队成员`);
      });
      return true;
    }
    if (action === 'edit-team-rule' && agent) {
      const rule = ag.teamMemories.find((r) => String(r.id) === String(actionEl.dataset.id));
      if (rule) {
        ctx.state.modal = { type: 'agent-team-memory', agentKey: agent.key, rule };
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'unshare-team-rule' && agent) {
      const id = actionEl.dataset.id;
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(agent.key)}/memory/team/${encodeURIComponent(id)}/unshare`, {}).then((res) => {
        if (!res.ok) return ctx.toast(`取消共享失败：${res.error}`, 'error');
        ag.teamLoaded = false;
        loadAgentMemory(agent.key, true);
        ctx.toast('已取消该规则的团队共享');
      });
      return true;
    }

    // Chat drawer & composer actions
    if (action === 'chat-pick-attach') {
      ctx.$('#chatAttachFile')?.click();
      return true;
    }
    if (action === 'hero-pick-attach') {
      ctx.$('#heroAttachFile')?.click();
      return true;
    }
    if (action === 'chat-remove-attach') {
      const id = actionEl.dataset.attachId;
      ag.chatAttachments = ag.chatAttachments.filter((item) => item.id !== id);
      refreshComposerTarget('chat');
      return true;
    }
    if (action === 'hero-remove-attach') {
      const id = actionEl.dataset.attachId;
      ag.heroAttachments = ag.heroAttachments.filter((item) => item.id !== id);
      refreshComposerTarget('hero');
      return true;
    }
    if (action === 'chat-mode-single') {
      ag.chatMode = 'single';
      ag.groupEditingParticipants = false;
      renderChatDrawer();
      return true;
    }
    if (action === 'chat-mode-group') {
      openGroupDrawer(ag.groupId || null);
      return true;
    }
    if (action === 'group-refresh') {
      loadGroupList(true);
      if (ag.groupId) selectGroupSession(ag.groupId);
      return true;
    }
    if (action === 'group-toggle-members') {
      ag.groupEditingParticipants = !ag.groupEditingParticipants;
      renderChatDrawer();
      return true;
    }
    if (action === 'group-save-members') {
      saveGroupParticipants();
      return true;
    }
    if (action === 'group-toggle-mention') {
      const k = actionEl.dataset.key;
      if (k) {
        if (ag.groupMentions.includes(k)) ag.groupMentions = ag.groupMentions.filter((x) => x !== k);
        else ag.groupMentions = [...ag.groupMentions, k];
        renderChatDrawer();
      }
      return true;
    }
    if (action === 'chat-quick') {
      sendChatMessage(actionEl.dataset.text || '');
      return true;
    }
    if (action === 'chat-new-session') {
      ag.chatConversationId = '';
      ag.chatMessages = [];
      renderChatDrawer();
      return true;
    }
    if (action === 'chat-refresh-sessions') {
      loadChatSessions(ag.chatAgentKey);
      return true;
    }
    if (action === 'chat-archive-session' && ag.chatConversationId) {
      ctx.apiRequest(
        'POST',
        `/api/agents/${encodeURIComponent(ag.chatAgentKey)}/sessions/${encodeURIComponent(ag.chatConversationId)}/archive`,
        { archived: true },
      ).then((res) => {
        if (!res.ok) return ctx.toast(`归档失败：${res.error}`, 'error');
        ag.chatConversationId = '';
        ag.chatMessages = [];
        loadChatSessions(ag.chatAgentKey);
        ctx.toast('会话已归档');
      });
      return true;
    }
    if (action === 'chat-delete-session' && ag.chatConversationId) {
      if (!window.confirm('确定删除当前会话历史？删除后不可恢复。')) return true;
      ctx.apiRequest(
        'DELETE',
        `/api/agents/${encodeURIComponent(ag.chatAgentKey)}/sessions/${encodeURIComponent(ag.chatConversationId)}`,
      ).then((res) => {
        if (!res.ok) return ctx.toast(`删除失败：${res.error}`, 'error');
        ag.chatConversationId = '';
        ag.chatMessages = [];
        loadChatSessions(ag.chatAgentKey);
        ctx.toast('会话已删除');
      });
      return true;
    }

    return false;
  }

  function handleChange(event) {
    if (!ctx) return false;
    if (window.ExpertUI?.handleChange(event)) return true;
    const target = event.target;
    if (target.id === 'agModelSelect') {
      updateAgentModel(target.dataset.key, target.value);
      return true;
    }
    if (target.classList.contains('ag-slice-chk') && ag.activeKey) {
      const sid = target.dataset.server;
      const toolName = target.dataset.tool;
      const serverTools = ag.toolsCatalog.filter((t) => t.serverId === sid);
      const current = new Set(getDraftSetForServer(ag.activeKey, sid, serverTools));
      if (target.checked) current.add(toolName);
      else current.delete(toolName);
      ensureDraftMap(ag.activeKey)[sid] = current;
      renderAgentsPage();
      return true;
    }
    if (target.id === 'chatAgentSelect') {
      openChatDrawer(target.value);
      return true;
    }
    if (target.id === 'chatGroupSelect') {
      selectGroupSession(target.value);
      return true;
    }
    if (target.id === 'chatSessionSelect') {
      selectChatSession(target.value);
      return true;
    }
    if (target.id === 'chatSkillSelect') {
      ag.chatSkillKey = target.value;
      return true;
    }
    if (target.id === 'chatModelSelect' || target.id === 'heroModelSelect') {
      updateAgentModel(target.dataset.key, target.value);
      return true;
    }
    if (target.id === 'chatAttachFile') {
      const files = [...(target.files || [])];
      target.value = '';
      addAttachments('chat', files);
      return true;
    }
    if (target.id === 'heroAttachFile') {
      const files = [...(target.files || [])];
      target.value = '';
      addAttachments('hero', files);
      return true;
    }
    return false;
  }

  function autoResizeInput(el) {
    if (!el || !el.style) return;
    el.style.height = 'auto';
    if (el.scrollHeight > 0) {
      el.style.height = `${Math.min(el.scrollHeight, 140)}px`;
    }
  }

  function handlePaste(event) {
    if (!ctx) return false;
    const id = event.target?.id;
    if (id !== 'commanderInput' && id !== 'heroCommanderInput') return false;
    const files = [...(event.clipboardData?.files || [])].filter(Boolean);
    if (!files.length) return false;
    event.preventDefault();
    addAttachments(id === 'heroCommanderInput' ? 'hero' : 'chat', files);
    return true;
  }

  function handleInput(event) {
    if (!ctx) return false;
    if (window.ExpertUI?.handleInput(event)) return true;
    const target = event.target;
    if (target.id === 'commanderInput') {
      ag.chatDraft = target.value;
      autoResizeInput(target);
      return true;
    }
    if (target.id === 'heroCommanderInput') {
      ag.heroDraft = target.value;
      autoResizeInput(target);
      return true;
    }
    if (target.id === 'agSearchInput') {
      ag.search = target.value;
      const listEl = ctx.$('#agAgentList');
      if (listEl) listEl.innerHTML = renderAgentListHTML(filteredAgents());
      return true;
    }
    if (target.id === 'agMcpToolSearch') {
      ag.mcpSearch = target.value;
      const body = ctx.$('#agTabBody');
      const agent = currentAgent();
      if (body && agent) body.innerHTML = renderMcpTabHTML(detailFor(agent.key) || agent);
      return true;
    }
    if (target.id === 'agMemorySearchInput') {
      ag.memorySearch = target.value;
      const body = ctx.$('#agTabBody');
      const agent = currentAgent();
      if (body && agent) body.innerHTML = renderMemoryTabHTML(detailFor(agent.key) || agent);
      return true;
    }
    if (target.id === 'agPreviewTagsInput' && ag.activeKey) {
      ag.previewTagsByKey[ag.activeKey] = target.value;
      return true;
    }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    if (window.ExpertUI?.handleSubmit(event)) return true;
    const id = event.target?.id;
    if (id === 'agSkillForm') {
      submitSkillForm(event);
      return true;
    }
    if (id === 'agMemoryForm') {
      submitMemoryForm(event);
      return true;
    }
    if (id === 'agKnowledgeForm') {
      submitKnowledgeForm(event);
      return true;
    }
    if (id === 'agTeamRuleForm') {
      submitTeamRuleForm(event);
      return true;
    }
    if (id === 'agContextForm') {
      event.preventDefault();
      const agent = currentAgent();
      if (!agent || ag.memoryBusy) return true;
      const maxMemoryChars = Number(ctx.$('#agMaxMemChars')?.value ?? 4000);
      const maxKnowledgeChars = Number(ctx.$('#agMaxKnowChars')?.value ?? 4000);
      const enableL1Extraction = !!ctx.$('#agEnableL1')?.checked;
      ag.memoryBusy = 'context';
      renderAgentsPage();
      ctx.apiRequest('PUT', `/api/agents/${encodeURIComponent(agent.key)}/context`, {
        maxMemoryChars,
        maxKnowledgeChars,
        enableL1Extraction,
      }).then((res) => {
        ag.memoryBusy = null;
        if (!res.ok) {
          renderAgentsPage();
          return ctx.toast(`保存上下文设置失败：${res.error}`, 'error');
        }
        loadAgentMemory(agent.key, true);
        ctx.toast('上下文预算设置已保存');
      });
      return true;
    }
    if (id === 'agPreviewForm') {
      event.preventDefault();
      const agent = currentAgent();
      if (!agent || ag.previewLoading) return true;
      const tags = String(ctx.$('#agPreviewTagsInput')?.value || '').trim();
      ag.previewTagsByKey[agent.key] = tags;
      ag.previewLoading = true;
      renderAgentsPage();
      const qs = tags ? `?tags=${encodeURIComponent(tags)}` : '';
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(agent.key)}/memory/preview${qs}`).then((res) => {
        ag.previewLoading = false;
        if (!res.ok) {
          renderAgentsPage();
          return ctx.toast(`白盒预览失败：${res.error}`, 'error');
        }
        ag.previewResultByKey[agent.key] = res.data;
        renderAgentsPage();
      });
      return true;
    }
    if (id === 'commanderForm') {
      event.preventDefault();
      const input = ctx.$('#commanderInput');
      const text = input ? input.value : ag.chatDraft;
      if (input) input.value = '';
      if (ag.chatMode === 'group') sendGroupTurn(text);
      else sendChatMessage(text);
      return true;
    }
    if (id === 'heroCommanderForm') {
      event.preventDefault();
      const input = ctx.$('#heroCommanderInput');
      const text = String(input ? input.value : ag.heroDraft).trim();
      const attachments = [...ag.heroAttachments];
      if (!text && !attachments.length) {
        ctx.toast('先写下要指挥官完成的任务或上传附件', 'error');
        input?.focus();
        return true;
      }
      ag.heroDraft = '';
      ag.heroAttachments = [];
      if (input) input.value = '';
      refreshComposerTarget('hero');
      openChatDrawer('commander', text, '', attachments);
      return true;
    }
    return false;
  }

  window.AgentsUI = {
    init,
    reset,
    getAgents() { return ag.agents; },
    agentAvatarBadge,
    loadAgents,
    selectAgent,
    renderAgentsPage,
    renderCommanderMatrix,
    renderHeroComposerHTML,
    renderModal,
    renderChatDrawer,
    openChatDrawer,
    openGroupDrawer,
    handleClick,
    handleChange,
    handleInput,
    handlePaste,
    handleSubmit,
    getStats() {
      const total = ag.agents.length;
      const enabled = ag.agents.filter((a) => a.enabled !== false).length;
      return { total, enabled };
    },
  };
})();
