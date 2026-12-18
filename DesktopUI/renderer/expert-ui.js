'use strict';

(function () {
  let ctx = null;
  let host = null;

  const STYLE_OPTIONS = ['专业', '友好', '创意', '简洁', '随意', '专家'];
  const DEFAULT_CATEGORIES = ['团队调度', '选品调研', '供应链采购', '内容设计', '商品上架', '数据分析', '订单履约', '客户服务', '通用助手'];
  const TONE_OPTIONS = [
    { value: 'blue', label: '沉稳蓝' },
    { value: 'cyan', label: '洞察青' },
    { value: 'violet', label: '调度紫' },
    { value: 'green', label: '采购绿' },
    { value: 'rose', label: '创意粉' },
    { value: 'amber', label: '履约橙' },
    { value: 'teal', label: '客服青' },
    { value: 'slate', label: '极简灰' },
  ];

  const exp = {
    hubTab: 'mine', // 'mine' | 'market'
    category: 'all',
    search: '',
    openMenuKey: '',
    busyAction: '',

    templates: [],
    templatesLoaded: false,
    templatesLoading: false,
    templatesError: null,

    pluginsCatalog: [],
    pluginsCatalogLoaded: false,

    skillsDirectory: [],
    skillsDirLoaded: false,

    settings: null,
    creator: null,
  };

  function reset() {
    exp.hubTab = 'mine';
    exp.category = 'all';
    exp.search = '';
    exp.openMenuKey = '';
    exp.busyAction = '';
    exp.templates = [];
    exp.templatesLoaded = false;
    exp.templatesLoading = false;
    exp.templatesError = null;
    exp.pluginsCatalog = [];
    exp.pluginsCatalogLoaded = false;
    exp.skillsDirectory = [];
    exp.skillsDirLoaded = false;
    exp.settings = null;
    exp.creator = null;
  }

  function init(sharedCtx, agentHost) {
    ctx = sharedCtx;
    host = agentHost;
  }

  function esc(v) {
    return ctx ? ctx.esc(v) : String(v ?? '');
  }

  function icon(name, cls = '') {
    return ctx ? ctx.icon(name, cls) : '';
  }

  function allCategories(items) {
    const set = new Set(DEFAULT_CATEGORIES);
    (items || []).forEach((item) => {
      if (item?.category) set.add(String(item.category).trim());
    });
    return ['all', ...set];
  }

  async function ensureTemplatesLoaded(force = false) {
    if (!ctx || exp.templatesLoading) return;
    if (exp.templatesLoaded && !force) return;
    exp.templatesLoading = true;
    exp.templatesError = null;
    if (ctx.state.view === 'agents') host?.renderAgentsPage();
    const res = await ctx.apiRequest('GET', '/api/agents/templates');
    exp.templatesLoading = false;
    if (!res.ok) {
      exp.templatesError = res.error || '专家模板市场读取失败';
    } else {
      exp.templates = Array.isArray(res.data) ? res.data : [];
      exp.templatesLoaded = true;
    }
    if (ctx.state.view === 'agents') host?.renderAgentsPage();
  }

  async function ensurePluginsCatalogLoaded(force = false) {
    if (!ctx) return [];
    if (exp.pluginsCatalogLoaded && !force) return exp.pluginsCatalog;
    const res = await ctx.apiRequest('GET', '/api/agents/commander/plugins');
    if (res.ok && res.data && Array.isArray(res.data.plugins)) {
      exp.pluginsCatalog = res.data.plugins;
      exp.pluginsCatalogLoaded = true;
    }
    return exp.pluginsCatalog;
  }

  async function ensureSkillsDirectoryLoaded(force = false) {
    if (!ctx) return [];
    if (exp.skillsDirLoaded && !force) return exp.skillsDirectory;
    const res = await ctx.apiRequest('GET', '/api/skills');
    if (res.ok && res.data) {
      exp.skillsDirectory = Array.isArray(res.data.directory)
        ? res.data.directory
        : (Array.isArray(res.data.skills) ? res.data.skills : []);
      exp.skillsDirLoaded = true;
    }
    return exp.skillsDirectory;
  }

  /* ======================================================================
   * 1. Accio-style Expert Hub
   * ====================================================================== */
  function filterItems(items) {
    const q = String(exp.search || '').trim().toLowerCase();
    return (items || []).filter((item) => {
      if (exp.category !== 'all' && String(item.category || '').trim() !== exp.category) return false;
      if (!q) return true;
      return [item.displayName, item.name, item.key, item.description, item.category, item.style]
        .some((v) => String(v || '').toLowerCase().includes(q));
    });
  }

  function renderMineCardHTML(agent) {
    const ag = host?.ag;
    const enabled = agent.enabled !== false;
    const model = host?.boundModelFor ? host.boundModelFor(agent.key) : '';
    const styleLabel = agent.style || '专业';
    const menuOpen = exp.openMenuKey === agent.key;
    const pluginCount = Array.isArray(agent.allowedTools) ? agent.allowedTools.length : 0;
    const skillCount = Array.isArray(ag?.skillsByKey?.[agent.key]) ? ag.skillsByKey[agent.key].length : null;
    const badgeTag = agent.builtin ? '内置专家' : '自定义';

    return `<article class="exp-card ${enabled ? '' : 'is-disabled'}" data-exp-key="${esc(agent.key)}">
      <div class="exp-card-top">
        <span class="exp-card-badge ${enabled ? 'is-live' : 'is-off'}">${esc(agent.category || badgeTag)}</span>
        <div class="exp-card-menu-wrap" data-stop>
          <button type="button" class="exp-more-btn" data-exp-action="toggle-card-menu" data-key="${esc(agent.key)}" title="更多操作" aria-label="更多操作">
            ${icon('more')}
          </button>
          ${menuOpen ? `<div class="exp-card-menu" role="menu">
            <button type="button" class="exp-menu-item" data-exp-action="open-settings" data-key="${esc(agent.key)}">${icon('sliders')}<span>专家设置</span></button>
            <button type="button" class="exp-menu-item" data-exp-action="goto-workbench" data-key="${esc(agent.key)}">${icon('shield')}<span>高级运维（切片/记忆）</span></button>
            <button type="button" class="exp-menu-item" data-exp-action="clone-agent" data-key="${esc(agent.key)}">${icon('copy')}<span>复制为新专家</span></button>
            ${!agent.builtin ? `<button type="button" class="exp-menu-item is-danger" data-exp-action="delete-agent" data-key="${esc(agent.key)}">${icon('trash')}<span>删除专家</span></button>` : ''}
          </div>` : ''}
        </div>
      </div>

      <div class="exp-card-avatar-wrap" data-exp-action="open-settings" data-key="${esc(agent.key)}" title="点击配置专家">
        <div class="exp-avatar-halo">
          ${host.agentAvatarBadge(agent, 'xl')}
          <span class="exp-online-dot ${enabled ? 'is-on' : 'is-off'}"></span>
        </div>
      </div>

      <div class="exp-card-body">
        <h3 class="exp-card-title" data-exp-action="open-settings" data-key="${esc(agent.key)}">${esc(agent.displayName || agent.name || agent.key)}</h3>
        <div class="exp-card-verified">
          ${icon('check')}
          <span>${esc(styleLabel)}${model ? ` · ${esc(model)}` : ''}</span>
        </div>
        <p class="exp-card-desc">${esc(agent.description || '点击「对话」直接开始任务执行，或打开专家设置调整插件与技能。')}</p>
        <div class="exp-card-chips">
          <span class="exp-mini-chip">授权 ${agent.allowedTools?.includes('*') ? '全量' : pluginCount}</span>
          ${skillCount != null ? `<span class="exp-mini-chip">技能 ${skillCount}</span>` : ''}
          ${!enabled ? '<span class="exp-mini-chip is-muted">已停用</span>' : ''}
        </div>
      </div>

      <div class="exp-card-foot">
        <button type="button" class="exp-chat-cta" data-ag-action="open-agent-chat" data-key="${esc(agent.key)}">
          ${icon('messageSquare')}
          <span>对话</span>
        </button>
      </div>
    </article>`;
  }

  function renderMarketCardHTML(tpl) {
    const busy = exp.busyAction === `adopt:${tpl.key}`;
    const plugins = Array.isArray(tpl.recommendedPlugins) ? tpl.recommendedPlugins : [];
    const skills = Array.isArray(tpl.recommendedSkills) ? tpl.recommendedSkills : [];
    return `<article class="exp-card exp-card--market">
      <div class="exp-card-top">
        <span class="exp-card-badge is-market">上新 · ${esc(tpl.category || '精选专家')}</span>
        <span class="exp-card-free">模板</span>
      </div>
      <div class="exp-card-avatar-wrap">
        <div class="exp-avatar-halo">
          ${host.agentAvatarBadge(tpl, 'xl')}
          <span class="exp-online-dot is-on"></span>
        </div>
      </div>
      <div class="exp-card-body">
        <h3 class="exp-card-title">${esc(tpl.displayName || tpl.key)}</h3>
        <div class="exp-card-verified">
          ${icon('check')}
          <span>${esc(tpl.style || '专业')} · 官方精选</span>
        </div>
        <p class="exp-card-desc">${esc(tpl.description || '')}</p>
        <div class="exp-card-chips">
          ${plugins.slice(0, 2).map((p) => `<span class="exp-mini-chip">${esc(p.name || p.id)}</span>`).join('')}
          ${skills.length ? `<span class="exp-mini-chip">${skills.length} 技能</span>` : ''}
        </div>
      </div>
      <div class="exp-card-foot">
        <button type="button" class="exp-chat-cta is-adopt" data-exp-action="adopt-template" data-template="${esc(tpl.key)}" ${busy ? 'disabled' : ''}>
          ${busy ? '<span class="spinner"></span><span>添加中…</span>' : `${icon('plus')}<span>一键添加</span>`}
        </button>
      </div>
    </article>`;
  }

  function renderHubPage() {
    if (!ctx || !host) return false;
    const main = ctx.$('#appMain');
    const ag = host.ag;
    if (!main || !ag) return false;

    main.classList.add('app-main--agents');

    if (ag.agentsLoading && !ag.agents.length) {
      main.innerHTML = `<div class="exp-hub-shell"><div class="ag-empty-pane"><span class="spinner"></span><span>正在加载你的专家团队…</span></div></div>`;
      return true;
    }

    if (ag.agentsError && !ag.agents.length) {
      main.innerHTML = `<div class="exp-hub-shell"><div class="ag-empty-pane">
        <p>${esc(ag.agentsError)}</p>
        <button type="button" class="btn primary small" data-ag-action="refresh-all">${icon('refresh')}<span>重新加载</span></button>
      </div></div>`;
      return true;
    }

    const categories = allCategories(exp.hubTab === 'market' ? exp.templates : ag.agents);
    const items = exp.hubTab === 'market' ? filterItems(exp.templates) : filterItems(ag.agents);

    let gridHTML = '';
    if (exp.hubTab === 'market' && exp.templatesLoading && !exp.templates.length) {
      gridHTML = `<div class="exp-empty"><span class="spinner"></span><span>正在加载精选专家模板…</span></div>`;
    } else if (exp.hubTab === 'market' && exp.templatesError && !exp.templates.length) {
      gridHTML = `<div class="exp-empty"><p>${esc(exp.templatesError)}</p><button type="button" class="btn small primary" data-exp-action="reload-templates">重试</button></div>`;
    } else if (!items.length) {
      gridHTML = `<div class="exp-empty">
        <p>${exp.search || exp.category !== 'all' ? '当前筛选下没有匹配的专家，试试清空搜索条件或点击右上角创建一个新专家。' : '还没有专家角色，点击右上角「对话创建」或「引导创建」。'}</p>
        <div class="exp-empty-actions">
          <button type="button" class="btn primary small" data-exp-action="open-creator" data-mode="chat">${icon('sparkle')}<span>对话创建专家</span></button>
          <button type="button" class="btn small" data-exp-action="open-creator" data-mode="wizard">${icon('plus')}<span>引导创建</span></button>
        </div>
      </div>`;
    } else {
      gridHTML = `<div class="exp-card-grid">
        ${exp.hubTab === 'market'
          ? items.map(renderMarketCardHTML).join('')
          : items.map(renderMineCardHTML).join('')}
      </div>`;
    }

    main.innerHTML = `<div class="exp-hub-shell">
      <header class="exp-hub-header">
        <div class="exp-hub-title-block">
          <h1>专家</h1>
          <p>管理你的个性化 AI 专家助手，按插件与技能一键装配能力，直接对话执行任务。</p>
        </div>
        <div class="exp-hub-actions">
          <button type="button" class="btn small ghost" data-exp-action="switch-workbench" title="查看底层逐工具 MCP 切片与记忆白盒面板">
            ${icon('sliders')}<span>高级运维视图</span>
          </button>
          <button type="button" class="btn small" data-exp-action="open-creator" data-mode="wizard">
            ${icon('plus')}<span>引导创建</span>
          </button>
          <button type="button" class="exp-btn-emerald" data-exp-action="open-creator" data-mode="chat">
            ${icon('sparkle')}<span>对话创建</span>
          </button>
        </div>
      </header>

      <div class="exp-hub-filterbar">
        <div class="exp-underline-tabs" role="tablist">
          <button type="button" class="exp-utab ${exp.hubTab === 'mine' ? 'active' : ''}" data-exp-action="set-hub-tab" data-tab="mine">
            <span>我的</span>
            <em>${ag.agents.length}</em>
          </button>
          <button type="button" class="exp-utab ${exp.hubTab === 'market' ? 'active' : ''}" data-exp-action="set-hub-tab" data-tab="market">
            <span>市场</span>
            ${exp.templates.length ? `<em>${exp.templates.length}</em>` : ''}
          </button>
        </div>

        <div class="exp-filter-right">
          <select id="expCategorySelect" class="mini-select exp-cat-select" aria-label="按分类筛选">
            ${categories.map((cat) => `<option value="${esc(cat)}"${exp.category === cat ? ' selected' : ''}>${cat === 'all' ? '分类 · 全部' : esc(cat)}</option>`).join('')}
          </select>
          <div class="mcp-search-wrap exp-search-box">
            ${icon('search', 'mcp-search-icon')}
            <input id="expHubSearchInput" type="text" class="mcp-search-input" value="${esc(exp.search)}" placeholder="搜索专家名称、能力或关键词…" autocomplete="off">
          </div>
        </div>
      </div>

      <section class="exp-section">
        <div class="exp-section-title">
          <h2>${exp.hubTab === 'market' ? '精选市场模板' : '精选我的专家'}</h2>
          <span>${items.length} 位${exp.category !== 'all' ? ` · ${esc(exp.category)}` : ''}</span>
        </div>
        ${gridHTML}
      </section>
    </div>`;
    return true;
  }

  /* ======================================================================
   * 2. 4-Tab Expert Settings Modal (身份 / 插件 / 技能 / 核心文件)
   * ====================================================================== */
  async function openSettingsModal(agentKey, initialTab = 'identity') {
    if (!ctx || !host) return;
    exp.openMenuKey = '';
    const baseAgent = host.detailFor(agentKey) || { key: agentKey, displayName: agentKey };
    const currentModel = host.boundModelFor(agentKey);

    exp.settings = {
      agentKey,
      tab: initialTab || 'identity',
      loading: true,
      saving: false,
      autoLearnBusy: false,
      skillSearch: '',
      expandedCats: {},
      draft: {
        displayName: baseAgent.displayName || baseAgent.name || agentKey,
        description: baseAgent.description || '',
        category: baseAgent.category || '通用助手',
        style: baseAgent.style || '专业',
        tone: baseAgent.tone || 'blue',
        avatar: baseAgent.avatar || agentKey,
        modelId: currentModel || '',
        autoLearnSkill: !!baseAgent.autoLearnSkill,
        systemPrompt: baseAgent.systemPrompt || baseAgent.systemPromptPreview || '',
        maxSteps: Number(baseAgent.maxSteps || 8),
        enabled: baseAgent.enabled !== false,
        builtin: !!baseAgent.builtin,
        quickPromptsText: Array.isArray(baseAgent.quickPrompts) ? baseAgent.quickPrompts.join('\n') : '',
      },
      plugins: [],
      selectedPlugins: new Set(),
      pluginsLoaded: false,
      skills: [],
      skillsLoaded: false,
    };

    ctx.state.modal = { type: 'expert-settings', agentKey };
    ctx.renderModal();
    if (!ctx.state.llm && !ctx.state.llmLoading) ctx.loadLlmSettings?.(false);

    const [detailRes, pluginsRes, skillsRes] = await Promise.all([
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(agentKey)}`),
      ctx.apiRequest('GET', `/api/agents/${encodeURIComponent(agentKey)}/plugins`),
      ctx.apiRequest('GET', `/api/skills?agent=${encodeURIComponent(agentKey)}`),
    ]);

    if (!exp.settings || exp.settings.agentKey !== agentKey) return;
    exp.settings.loading = false;

    if (detailRes.ok && detailRes.data) {
      const full = detailRes.data;
      host.ag.detailsByKey[agentKey] = full;
      const d = exp.settings.draft;
      d.displayName = full.displayName || full.name || agentKey;
      d.description = full.description || '';
      d.category = full.category || '通用助手';
      d.style = full.style || '专业';
      d.tone = full.tone || 'blue';
      d.avatar = full.avatar || agentKey;
      d.autoLearnSkill = !!full.autoLearnSkill;
      d.systemPrompt = full.systemPrompt || '';
      d.maxSteps = Number(full.maxSteps || 8);
      d.enabled = full.enabled !== false;
      d.builtin = !!full.builtin;
      d.quickPromptsText = Array.isArray(full.quickPrompts) ? full.quickPrompts.join('\n') : '';
    }

    if (pluginsRes.ok && pluginsRes.data && Array.isArray(pluginsRes.data.plugins)) {
      exp.settings.plugins = pluginsRes.data.plugins;
      exp.settings.selectedPlugins = new Set(
        pluginsRes.data.plugins.filter((p) => p.enabled).map((p) => p.id),
      );
      exp.settings.pluginsLoaded = true;
    }

    if (skillsRes.ok && skillsRes.data) {
      exp.settings.skills = Array.isArray(skillsRes.data.skills) ? skillsRes.data.skills : [];
      if (Array.isArray(skillsRes.data.directory)) {
        exp.skillsDirectory = skillsRes.data.directory;
        exp.skillsDirLoaded = true;
      }
      exp.settings.skillsLoaded = true;
    }

    if (ctx.state.modal?.type === 'expert-settings') ctx.renderModal();
  }

  function renderSettingsIdentityHTML(s) {
    const d = s.draft;
    const llm = ctx.state.llm;
    const modelOptions = Array.isArray(llm?.modelOptions) ? llm.modelOptions : [];
    const defaultModel = llm?.defaultModel || '';
    const previewAgent = { key: s.agentKey, displayName: d.displayName, tone: d.tone, avatar: d.avatar };

    return `<div class="exp-id-layout">
      <div class="exp-id-form">
        <div class="exp-id-hero-row">
          ${host.agentAvatarBadge(previewAgent, 'lg')}
          <div class="mcp-grid2 exp-id-name-grid">
            <div class="field">
              <label for="expSetName">专家名称</label>
              <input id="expSetName" class="text-input" value="${esc(d.displayName)}" placeholder="例如：1688 采购专家">
            </div>
            <div class="field">
              <label for="expSetCategory">所属分类</label>
              <input id="expSetCategory" class="text-input" value="${esc(d.category)}" placeholder="例如：供应链采购">
            </div>
          </div>
        </div>

        <div class="field">
          <label for="expSetDesc">这个专家是做什么的？</label>
          <textarea id="expSetDesc" class="text-input ag-textarea" rows="3" placeholder="简明描述该专家的核心职责和擅长领域…">${esc(d.description)}</textarea>
        </div>

        <div class="field">
          <label>风格</label>
          <div class="exp-pill-group">
            ${STYLE_OPTIONS.map((st) => `<button type="button" class="exp-choice-pill ${d.style === st ? 'active' : ''}" data-exp-action="set-settings-style" data-style="${esc(st)}">${esc(st)}</button>`).join('')}
          </div>
        </div>

        <div class="field">
          <label>模型供应商 / 实例</label>
          <div class="exp-pill-group">
            <button type="button" class="exp-choice-pill ${!d.modelId || d.modelId === defaultModel ? 'active' : ''}" data-exp-action="set-settings-model" data-model="${esc(defaultModel)}">Auto${defaultModel ? ` (${esc(defaultModel)})` : ''}</button>
            ${modelOptions.map((mid) => `<button type="button" class="exp-choice-pill ${d.modelId === mid ? 'active' : ''}" data-exp-action="set-settings-model" data-model="${esc(mid)}">${esc(mid)}</button>`).join('')}
          </div>
        </div>

        <div class="field">
          <label>主题色徽章</label>
          <div class="exp-pill-group">
            ${TONE_OPTIONS.map((t) => `<button type="button" class="exp-tone-pill ag-tone-${t.value} ${d.tone === t.value ? 'active' : ''}" data-exp-action="set-settings-tone" data-tone="${t.value}">${esc(t.label)}</button>`).join('')}
          </div>
        </div>
      </div>

      <aside class="exp-preview-pane">
        <div class="exp-preview-card">
          <div class="exp-preview-avatar">${host.agentAvatarBadge(previewAgent, 'xl')}</div>
          <h3 id="expPreviewName">${esc(d.displayName || s.agentKey)}</h3>
          <span class="exp-verified-tag">${icon('check')}<span>身份已验证</span></span>
          <p id="expPreviewDesc" class="exp-preview-quote">“${esc(d.description || '尚未填写职责介绍')}”</p>
          <div class="exp-preview-divider"></div>
          <div class="exp-preview-kv"><span>分类</span><b id="expPreviewCat">${esc(d.category || '通用助手')}</b></div>
          <div class="exp-preview-kv"><span>风格</span><b>${esc(d.style || '专业')}</b></div>
          <div class="exp-preview-kv"><span>模型</span><b>${esc(d.modelId || defaultModel || 'Auto')}</b></div>
        </div>
      </aside>
    </div>`;
  }

  function renderSettingsPluginsHTML(s) {
    if (s.loading && !s.pluginsLoaded) {
      return '<div class="empty-line"><span class="spinner"></span>正在读取插件能力目录…</div>';
    }
    const plugins = s.plugins || [];
    return `<div class="exp-tab-stack">
      <p class="exp-tab-hint">这里选择的插件会绑定到该专家，并对其所有会话生效（单开关自动装配完整工具权限）。</p>
      ${plugins.length ? `<div class="exp-plugin-list">
        ${plugins.map((p) => {
          const on = s.selectedPlugins.has(p.id);
          const connected = p.status === 'connected';
          return `<div class="exp-plugin-row ${on ? 'is-on' : ''}">
            <div class="exp-plugin-left">
              <span class="exp-plugin-ico ${p.kind === 'mcp' ? 'is-mcp' : 'is-pack'}">${icon(p.kind === 'mcp' ? 'plug' : 'sparkles')}</span>
              <div class="exp-plugin-meta">
                <div class="exp-plugin-title-row">
                  <b>${esc(p.name || p.id)}</b>
                  <span class="exp-mini-chip">${p.kind === 'mcp' ? (connected ? `在线 · ${p.toolCount} 工具` : '离线/待连接') : '内置能力包'}</span>
                </div>
                <p>${esc(p.description || p.id)}</p>
              </div>
            </div>
            <button type="button" class="switch ${on ? 'on' : ''}" data-exp-action="toggle-settings-plugin" data-plugin-id="${esc(p.id)}" aria-label="切换插件 ${esc(p.name || p.id)}"></button>
          </div>`;
        }).join('')}
      </div>` : '<div class="empty-line">暂无可配置的插件包。</div>'}
    </div>`;
  }

  function renderSettingsSkillsHTML(s) {
    const d = s.draft;
    const ownSkills = s.skills || [];
    const ownCodes = new Set(ownSkills.map((k) => k.code));
    const dir = exp.skillsDirectory || [];
    const q = String(s.skillSearch || '').trim().toLowerCase();

    const grouped = new Map();
    for (const item of dir) {
      if (q && ![item.name, item.code, item.description, item.category].some((v) => String(v || '').toLowerCase().includes(q))) {
        continue;
      }
      const cat = item.category || '通用技能';
      if (!grouped.has(cat)) grouped.set(cat, []);
      grouped.get(cat).push(item);
    }

    return `<div class="exp-tab-stack">
      <div class="exp-autolearn-card">
        <div class="exp-autolearn-top">
          <div class="exp-autolearn-info">
            <span class="exp-autolearn-ico">${icon('sparkle')}</span>
            <div>
              <div class="exp-autolearn-title">自动提炼 Skill</div>
              <div class="exp-autolearn-sub">在对话与执行复盘后自动从历史经验中提炼并沉淀 SOP 技能，无需每次手动编写。</div>
            </div>
          </div>
          <div class="exp-inline-actions">
            <button type="button" class="btn small ghost" data-exp-action="run-settings-learn" ${s.autoLearnBusy ? 'disabled' : ''}>
              ${s.autoLearnBusy ? '<span class="spinner"></span><span>提炼中…</span>' : `${icon('refresh')}<span>立即提炼</span>`}
            </button>
            <button type="button" class="switch ${d.autoLearnSkill ? 'on' : ''}" data-exp-action="toggle-auto-learn" aria-label="自动提炼 Skill"></button>
          </div>
        </div>
      </div>

      <div class="exp-skills-own-head">
        <span><b>${ownSkills.length}</b> skills 已绑定</span>
        <button type="button" class="btn small ghost" data-exp-action="reload-settings-skills" title="刷新技能">${icon('refresh')}</button>
      </div>

      ${ownSkills.length ? `<div class="exp-own-skill-list">
        ${ownSkills.map((sk) => `<div class="exp-own-skill-row">
          <div class="exp-own-skill-meta">
            <b>${esc(sk.name || sk.code)}</b>
            <span class="exp-mini-chip">${esc(sk.category || 'SOP')}</span>
            <p>${esc(sk.description || '已绑定到此专家的标准作业技能')}</p>
          </div>
          <div class="exp-inline-actions">
            <button type="button" class="user-act-btn danger" data-exp-action="uninstall-settings-skill" data-code="${esc(sk.code)}">移除</button>
          </div>
        </div>`).join('')}
      </div>` : `<div class="exp-skills-empty">
        ${icon('box')}
        <span>暂无自有技能，请从下方技能目录中一键安装</span>
      </div>`}

      <div class="exp-skill-dir">
        <div class="exp-skill-dir-head">从技能目录中选择额外的技能一起安装到此专家</div>
        <div class="mcp-search-wrap">
          ${icon('search', 'mcp-search-icon')}
          <input id="expSetSkillSearch" type="text" class="mcp-search-input" value="${esc(s.skillSearch)}" placeholder="搜索技能名称、分类或关键词…" autocomplete="off">
        </div>
        <div class="exp-skill-cats">
          ${[...grouped.entries()].map(([cat, list]) => {
            const open = q.length > 0 || s.expandedCats[cat] !== false;
            return `<div class="exp-skill-cat-grp">
              <button type="button" class="exp-skill-cat-head" data-exp-action="toggle-skill-cat" data-cat="${esc(cat)}">
                <span class="exp-cat-arrow">${open ? '▾' : '▸'}</span>
                <b>${esc(cat)}</b>
                <em>${list.length} 个技能</em>
              </button>
              ${open ? `<div class="exp-skill-cat-body">
                ${list.map((sk) => {
                  const installed = ownCodes.has(sk.code);
                  return `<div class="exp-dir-skill-row">
                    <div class="exp-dir-skill-info">
                      <b>${esc(sk.name || sk.code)}</b>
                      <p>${esc(sk.description || '')}</p>
                    </div>
                    <button type="button" class="exp-skill-add-btn ${installed ? 'is-installed' : ''}"
                      data-exp-action="${installed ? 'uninstall-settings-skill' : 'install-settings-skill'}"
                      data-code="${esc(sk.code)}">
                      ${installed ? '已安装' : '添加技能'}
                    </button>
                  </div>`;
                }).join('')}
              </div>` : ''}
            </div>`;
          }).join('') || '<div class="empty-line">没有匹配的目录技能。</div>'}
        </div>
      </div>
    </div>`;
  }

  function renderSettingsCoreHTML(s) {
    const d = s.draft;
    return `<div class="exp-tab-stack">
      <div class="exp-core-banner">
        <div>
          <b>核心提示词与运行约束</b>
          <p>支持直接在线编辑并写回 <code>agents.yaml</code>（支持热更新）；如需逐工具级 MCP 切片或记忆白盒预览，可进入高级运维视图。</p>
        </div>
        <button type="button" class="btn small" data-exp-action="goto-workbench-from-modal">${icon('sliders')}<span>进入高级运维视图</span></button>
      </div>

      <div class="field">
        <label for="expSetPrompt">System Prompt（核心角色指令）</label>
        <textarea id="expSetPrompt" class="text-input ag-textarea mono" rows="8">${esc(d.systemPrompt)}</textarea>
      </div>

      <div class="mcp-grid2">
        <div class="field">
          <label for="expSetMaxSteps">单轮最大推演步数（MaxSteps: 1–20）</label>
          <input id="expSetMaxSteps" type="number" min="1" max="20" class="text-input" value="${Number(d.maxSteps || 8)}">
        </div>
        <div class="field">
          <label>启用状态</label>
          <div class="exp-toggle-box">
            <span>${d.enabled ? '已启用（允许对话与被指挥官调度）' : '已停用（暂停调度）'}</span>
            <button type="button" class="switch ${d.enabled ? 'on' : ''}" data-exp-action="toggle-settings-enabled" aria-label="启用状态"></button>
          </div>
        </div>
      </div>

      <div class="field">
        <label for="expSetQuickPrompts">快捷提示词（每行一条）</label>
        <textarea id="expSetQuickPrompts" class="text-input ag-textarea" rows="3" placeholder="例如：帮我分析最近7天爆款趋势">${esc(d.quickPromptsText)}</textarea>
      </div>
    </div>`;
  }

  function renderSettingsModalHTML() {
    const s = exp.settings;
    if (!s) return '';
    const d = s.draft;
    const tabs = [
      { key: 'identity', label: '身份', iconName: 'users' },
      { key: 'plugins', label: '插件', iconName: 'plug' },
      { key: 'skills', label: '技能', iconName: 'sparkles' },
      { key: 'core', label: '核心文件', iconName: 'fileText' },
    ];
    let bodyHTML = '';
    if (s.tab === 'identity') bodyHTML = renderSettingsIdentityHTML(s);
    else if (s.tab === 'plugins') bodyHTML = renderSettingsPluginsHTML(s);
    else if (s.tab === 'skills') bodyHTML = renderSettingsSkillsHTML(s);
    else bodyHTML = renderSettingsCoreHTML(s);

    return `<div class="modal-backdrop" data-action="backdrop-close">
      <div class="modal exp-modal-xl" data-stop role="dialog" aria-modal="true" aria-labelledby="expSettingsTitle">
        <header class="exp-modal-head">
          <div class="exp-modal-head-id">
            ${host.agentAvatarBadge({ key: s.agentKey, tone: d.tone, avatar: d.avatar }, 'md')}
            <div>
              <h2 id="expSettingsTitle">${esc(d.displayName || s.agentKey)}</h2>
              <div class="exp-modal-id-sub">ID: ${esc(s.agentKey)} · ${d.builtin ? '内置专家' : '自定义专家'}</div>
            </div>
          </div>
          <button type="button" class="icon-btn" data-action="close-modal" aria-label="关闭">${icon('x')}</button>
        </header>

        <div class="exp-modal-split">
          <nav class="exp-modal-nav" aria-label="专家设置分页">
            ${tabs.map((t) => `<button type="button" class="exp-nav-btn ${s.tab === t.key ? 'active' : ''}" data-exp-action="set-settings-tab" data-tab="${t.key}">
              ${icon(t.iconName)}
              <span>${t.label}</span>
            </button>`).join('')}
          </nav>
          <section class="exp-modal-content">${bodyHTML}</section>
        </div>

        <footer class="exp-modal-foot">
          <div class="exp-foot-left">
            ${!d.builtin ? `<button type="button" class="btn small danger" data-exp-action="delete-agent" data-key="${esc(s.agentKey)}" ${s.saving ? 'disabled' : ''}>${icon('trash')}<span>删除专家</span></button>` : '<span class="exp-foot-note">内置专家仅支持编辑与停用，不可删除</span>'}
          </div>
          <div class="exp-inline-actions">
            <button type="button" class="btn ghost" data-action="close-modal" ${s.saving ? 'disabled' : ''}>取消</button>
            <button type="button" class="exp-btn-emerald" data-exp-action="save-expert-settings" ${s.saving ? 'disabled' : ''}>
              ${s.saving ? '<span class="spinner"></span><span>保存中…</span>' : '保存'}
            </button>
          </div>
        </footer>
      </div>
    </div>`;
  }

  async function saveExpertSettings() {
    const s = exp.settings;
    if (!s || s.saving) return;
    const d = s.draft;
    const displayName = String(d.displayName || '').trim();
    if (!displayName) {
      ctx.toast('请填写专家名称', 'error');
      return;
    }

    s.saving = true;
    ctx.renderModal();

    const quickPrompts = String(d.quickPromptsText || '')
      .split(/\r?\n/)
      .map((l) => l.trim())
      .filter(Boolean);

    const putAgentRes = await ctx.apiRequest('PUT', `/api/agents/${encodeURIComponent(s.agentKey)}`, {
      displayName,
      description: String(d.description || '').trim(),
      category: String(d.category || '通用助手').trim(),
      style: String(d.style || '专业').trim(),
      tone: d.tone || 'blue',
      avatar: d.avatar || s.agentKey,
      autoLearnSkill: !!d.autoLearnSkill,
      systemPrompt: String(d.systemPrompt || '').trim() || undefined,
      maxSteps: Math.max(1, Math.min(20, Number(d.maxSteps || 8))),
      enabled: d.enabled !== false,
      quickPrompts,
    });

    if (!putAgentRes.ok) {
      s.saving = false;
      ctx.renderModal();
      ctx.toast(`保存专家身份失败：${putAgentRes.error}`, 'error');
      return;
    }

    if (s.pluginsLoaded) {
      const pluginsRes = await ctx.apiRequest('PUT', `/api/agents/${encodeURIComponent(s.agentKey)}/plugins`, {
        plugins: [...s.selectedPlugins],
      });
      if (!pluginsRes.ok) {
        s.saving = false;
        ctx.renderModal();
        ctx.toast(`插件绑定保存失败：${pluginsRes.error}`, 'error');
        return;
      }
    }

    if (d.modelId) {
      const curBound = host.boundModelFor(s.agentKey);
      if (d.modelId !== curBound) {
        await ctx.apiRequest('PUT', '/api/llm/bindings', {
          bindings: { [s.agentKey]: d.modelId },
        });
        await ctx.loadLlmSettings?.(true);
      }
    }

    s.saving = false;
    delete host.ag.detailsByKey[s.agentKey];
    host.ag.toolsLoaded = false;
    ctx.state.modal = null;
    exp.settings = null;
    ctx.renderModal();
    await host.loadAgents(true, { silentToast: true });
    ctx.toast(`专家「${displayName}」设置已保存`);
  }

  /* ======================================================================
   * 3. Dual-Mode Expert Creator (对话创建 / 引导页创建)
   * ====================================================================== */
  async function openCreatorModal(mode = 'chat') {
    if (!ctx || !host) return;
    exp.openMenuKey = '';
    exp.creator = {
      mode: mode === 'wizard' ? 'wizard' : 'chat',
      wizardStep: 1,
      creating: false,
      chatBusy: false,
      chatInput: '',
      chatMessages: [
        {
          role: 'assistant',
          content: '告诉我你想创建什么样的电商专家（比如：1688 比价采购专员、小红书爆款脚本作家、退款客诉风控官），我会实时为你设计身份、插件与技能蓝图。',
        },
      ],
      draft: {
        key: '',
        displayName: '',
        description: '',
        category: '通用助手',
        style: '专业',
        tone: 'blue',
        systemPrompt: '',
        plugins: [],
        skills: [],
        maxSteps: 8,
        quickPromptsText: '',
      },
    };

    ctx.state.modal = { type: 'expert-creator' };
    ctx.renderModal();

    await Promise.all([
      ensurePluginsCatalogLoaded(false),
      ensureSkillsDirectoryLoaded(false),
    ]);
    if (ctx.state.modal?.type === 'expert-creator') ctx.renderModal();
  }

  async function sendCreatorChat(promptText) {
    const c = exp.creator;
    if (!c || c.chatBusy) return;
    const text = String(promptText ?? c.chatInput ?? '').trim();
    if (!text) return;

    c.chatMessages.push({ role: 'user', content: text });
    c.chatInput = '';
    c.chatBusy = true;
    ctx.renderModal();

    const res = await ctx.apiRequest('POST', '/api/agents/architect/chat', {
      messages: c.chatMessages.map((m) => ({ role: m.role, content: m.content })),
      currentDraft: c.draft,
    });
    c.chatBusy = false;

    if (!res.ok) {
      c.chatMessages.push({ role: 'assistant', content: `设计请求失败：${res.error || '请稍后重试'}` });
      ctx.renderModal();
      return;
    }

    const data = res.data || {};
    c.chatMessages.push({ role: 'assistant', content: data.reply || '已根据你的需求更新右侧专家蓝图。' });
    if (data.blueprint) {
      const bp = data.blueprint;
      c.draft.key = bp.key || c.draft.key;
      c.draft.displayName = bp.displayName || c.draft.displayName;
      c.draft.description = bp.description || c.draft.description;
      c.draft.category = bp.category || c.draft.category;
      c.draft.style = bp.style || c.draft.style;
      c.draft.tone = bp.tone || c.draft.tone;
      c.draft.systemPrompt = bp.systemPrompt || c.draft.systemPrompt;
      c.draft.plugins = Array.isArray(bp.plugins) ? bp.plugins : c.draft.plugins;
      c.draft.skills = Array.isArray(bp.skills) ? bp.skills : c.draft.skills;
      c.draft.maxSteps = Number(bp.maxSteps || c.draft.maxSteps || 8);
      if (Array.isArray(bp.quickPrompts)) {
        c.draft.quickPromptsText = bp.quickPrompts.join('\n');
      }
    }
    ctx.renderModal();
  }

  function renderCreatorChatModeHTML(c) {
    const d = c.draft;
    const quickIdeas = [
      '帮我创建一个 1688 比价找货与起批成本核算采购专员',
      '创建一个抖音/小红书爆款短视频分镜脚本与素材创作专家',
      '创建一个高退货率监控与差评客诉安抚售后专家',
    ];
    return `<div class="exp-creator-chat-grid">
      <div class="exp-creator-conv">
        <div class="exp-creator-msgs">
          ${c.chatMessages.map((m) => `<div class="exp-cmsg ${m.role === 'user' ? 'is-user' : 'is-bot'}">${esc(m.content)}</div>`).join('')}
          ${c.chatBusy ? '<div class="exp-cmsg is-bot"><span class="spinner"></span><span>正在架构专家人设与插件方案…</span></div>' : ''}
        </div>
        <div class="exp-creator-suggests">
          ${quickIdeas.map((t) => `<button type="button" class="exp-suggest-chip" data-exp-action="creator-suggest" data-text="${esc(t)}" ${c.chatBusy ? 'disabled' : ''}>${esc(t)}</button>`).join('')}
        </div>
        <form id="expCreatorChatForm" class="exp-creator-inputrow">
          <input id="expCreatorChatInput" class="text-input" value="${esc(c.chatInput)}" placeholder="描述你想打造的专家角色、目标和要使用的平台工具…" ${c.chatBusy ? 'disabled' : ''} autocomplete="off">
          <button type="submit" class="exp-btn-emerald" ${c.chatBusy ? 'disabled' : ''}>发送</button>
        </form>
      </div>

      <aside class="exp-creator-blueprint">
        <div class="exp-bp-head">
          ${host.agentAvatarBadge({ key: d.key || 'bot', tone: d.tone, avatar: d.key || 'bot' }, 'lg')}
          <div>
            <h3>${esc(d.displayName || '待命名专家')}</h3>
            <span class="exp-mini-chip">${esc(d.category || '通用助手')} · ${esc(d.style || '专业')}</span>
          </div>
        </div>
        <div class="field">
          <label for="expBpName">专家名称</label>
          <input id="expBpName" class="text-input" value="${esc(d.displayName)}" placeholder="例如：1688 比价采购专家">
        </div>
        <div class="mcp-grid2">
          <div class="field">
            <label for="expBpCategory">分类</label>
            <input id="expBpCategory" class="text-input" value="${esc(d.category)}" placeholder="例如：供应链采购">
          </div>
          <div class="field">
            <label for="expBpKey">唯一标识 Key（可选）</label>
            <input id="expBpKey" class="text-input mono" value="${esc(d.key)}" placeholder="留空自动生成">
          </div>
        </div>
        <div class="field">
          <label for="expBpDesc">职责描述</label>
          <textarea id="expBpDesc" class="text-input" rows="2">${esc(d.description)}</textarea>
        </div>
        <div class="exp-bp-caps">
          <div>
            <span class="exp-bp-lbl">推荐插件 (${d.plugins.length})</span>
            <div class="exp-card-chips">${d.plugins.length ? d.plugins.map((p) => `<span class="exp-mini-chip">${esc(p)}</span>`).join('') : '<span class="exp-mini-chip is-muted">暂未挂载</span>'}</div>
          </div>
          <div>
            <span class="exp-bp-lbl">推荐技能 (${d.skills.length})</span>
            <div class="exp-card-chips">${d.skills.length ? d.skills.map((s) => `<span class="exp-mini-chip">${esc(s)}</span>`).join('') : '<span class="exp-mini-chip is-muted">无预设技能</span>'}</div>
          </div>
        </div>
        <div class="field">
          <label for="expBpPrompt">人设指令（System Prompt 预览）</label>
          <textarea id="expBpPrompt" class="text-input ag-textarea mono" rows="4" placeholder="系统将根据名称、风格与职责自动补全，也可在此微调…">${esc(d.systemPrompt)}</textarea>
        </div>
      </aside>
    </div>`;
  }

  function renderCreatorWizardModeHTML(c) {
    const d = c.draft;
    const step = c.wizardStep;
    const plugins = exp.pluginsCatalog || [];
    const skills = exp.skillsDirectory || [];
    const selectedPlugins = new Set(d.plugins || []);
    const selectedSkills = new Set(d.skills || []);

    return `<div class="exp-wizard-wrap">
      <div class="exp-wizard-steps">
        ${[[1, '1. 角色与风格'], [2, '2. 挂载插件与技能'], [3, '3. 核心指令确认']].map(([idx, lbl]) => `
          <button type="button" class="exp-wstep ${step === idx ? 'active' : (step > idx ? 'is-done' : '')}" data-exp-action="creator-step" data-step="${idx}">${lbl}</button>
        `).join('')}
      </div>

      ${step === 1 ? `<div class="exp-wizard-pane">
        <div class="mcp-grid2">
          <div class="field">
            <label for="expWzName">专家名称 *</label>
            <input id="expWzName" class="text-input" value="${esc(d.displayName)}" placeholder="例如：跨境比价采购专员">
          </div>
          <div class="field">
            <label for="expWzCategory">所属分类</label>
            <input id="expWzCategory" class="text-input" value="${esc(d.category)}" placeholder="例如：供应链采购">
          </div>
        </div>
        <div class="field">
          <label for="expWzDesc">这个专家是做什么的？ *</label>
          <textarea id="expWzDesc" class="text-input ag-textarea" rows="3" placeholder="用 1–2 句话描述核心业务目标与输出要求…">${esc(d.description)}</textarea>
        </div>
        <div class="field">
          <label>沟通风格</label>
          <div class="exp-pill-group">
            ${STYLE_OPTIONS.map((st) => `<button type="button" class="exp-choice-pill ${d.style === st ? 'active' : ''}" data-exp-action="creator-style" data-style="${esc(st)}">${esc(st)}</button>`).join('')}
          </div>
        </div>
        <div class="field">
          <label>主题色</label>
          <div class="exp-pill-group">
            ${TONE_OPTIONS.map((t) => `<button type="button" class="exp-tone-pill ag-tone-${t.value} ${d.tone === t.value ? 'active' : ''}" data-exp-action="creator-tone" data-tone="${t.value}">${esc(t.label)}</button>`).join('')}
          </div>
        </div>
      </div>` : ''}

      ${step === 2 ? `<div class="exp-wizard-pane">
        <div class="exp-wz-sec">
          <h4>勾选插件能力包（可多选，后续可在专家设置单开关调整）</h4>
          <div class="exp-plugin-list">
            ${plugins.map((p) => {
              const on = selectedPlugins.has(p.id);
              return `<div class="exp-plugin-row ${on ? 'is-on' : ''}">
                <div class="exp-plugin-left">
                  <span class="exp-plugin-ico ${p.kind === 'mcp' ? 'is-mcp' : 'is-pack'}">${icon(p.kind === 'mcp' ? 'plug' : 'sparkles')}</span>
                  <div class="exp-plugin-meta">
                    <b>${esc(p.name || p.id)}</b>
                    <p>${esc(p.description || '')}</p>
                  </div>
                </div>
                <button type="button" class="switch ${on ? 'on' : ''}" data-exp-action="creator-toggle-plugin" data-plugin-id="${esc(p.id)}"></button>
              </div>`;
            }).join('') || '<div class="empty-line">暂无插件目录</div>'}
          </div>
        </div>
        <div class="exp-wz-sec">
          <h4>勾选预装 SOP 技能（可选）</h4>
          <div class="ag-check-chips">
            ${skills.map((sk) => `<label class="ag-check-chip">
              <input type="checkbox" class="exp-wz-skill-chk" value="${esc(sk.code)}" ${selectedSkills.has(sk.code) ? 'checked' : ''}>
              <span>${esc(sk.name || sk.code)}</span>
            </label>`).join('') || '<span class="exp-mini-chip is-muted">暂无技能目录</span>'}
          </div>
        </div>
      </div>` : ''}

      ${step === 3 ? `<div class="exp-wizard-pane">
        <div class="mcp-grid2">
          <div class="field">
            <label for="expWzKey">自定义 Key（可选）</label>
            <input id="expWzKey" class="text-input mono" value="${esc(d.key)}" placeholder="小写字母/数字/-，留空自动生成">
          </div>
          <div class="field">
            <label for="expWzSteps">最大执行步数 (1–20)</label>
            <input id="expWzSteps" type="number" min="1" max="20" class="text-input" value="${Number(d.maxSteps || 8)}">
          </div>
        </div>
        <div class="field">
          <label for="expWzPrompt">System Prompt（留空将根据前两步自动生成）</label>
          <textarea id="expWzPrompt" class="text-input ag-textarea mono" rows="6" placeholder="描述角色使命、工作流程、数据核实准则与红线…">${esc(d.systemPrompt)}</textarea>
        </div>
        <div class="field">
          <label for="expWzPrompts">快捷开场指令（可选，每行一条）</label>
          <textarea id="expWzPrompts" class="text-input" rows="2" placeholder="例如：帮我检索同类爆款与1688货源">${esc(d.quickPromptsText)}</textarea>
        </div>
      </div>` : ''}
    </div>`;
  }

  function renderCreatorModalHTML() {
    const c = exp.creator;
    if (!c) return '';
    return `<div class="modal-backdrop" data-action="backdrop-close">
      <div class="modal exp-modal-xl" data-stop role="dialog" aria-modal="true" aria-labelledby="expCreatorTitle">
        <header class="exp-modal-head">
          <div>
            <div class="eyebrow">创建新专家</div>
            <h2 id="expCreatorTitle">选择创建方式：对话一句话生成 或 引导页分步装配</h2>
          </div>
          <div class="exp-creator-mode-switch" role="tablist">
            <button type="button" class="exp-mode-btn ${c.mode === 'chat' ? 'active' : ''}" data-exp-action="creator-mode" data-mode="chat">${icon('sparkle')}<span>对话创建</span></button>
            <button type="button" class="exp-mode-btn ${c.mode === 'wizard' ? 'active' : ''}" data-exp-action="creator-mode" data-mode="wizard">${icon('compass')}<span>引导页创建</span></button>
          </div>
          <button type="button" class="icon-btn" data-action="close-modal" aria-label="关闭">${icon('x')}</button>
        </header>

        <div class="exp-creator-body">
          ${c.mode === 'chat' ? renderCreatorChatModeHTML(c) : renderCreatorWizardModeHTML(c)}
        </div>

        <footer class="exp-modal-foot">
          <div class="exp-foot-left">
            ${c.mode === 'wizard' && c.wizardStep > 1
              ? `<button type="button" class="btn small" data-exp-action="creator-step" data-step="${c.wizardStep - 1}">上一步</button>`
              : '<span class="exp-foot-note">创建后自动持久化到 agents.yaml 并可随时在专家设置中微调</span>'}
          </div>
          <div class="exp-inline-actions">
            <button type="button" class="btn ghost" data-action="close-modal" ${c.creating ? 'disabled' : ''}>取消</button>
            ${c.mode === 'wizard' && c.wizardStep < 3
              ? `<button type="button" class="exp-btn-emerald" data-exp-action="creator-step" data-step="${c.wizardStep + 1}">下一步</button>`
              : `<button type="button" class="exp-btn-emerald" data-exp-action="submit-creator" ${c.creating ? 'disabled' : ''}>
                  ${c.creating ? '<span class="spinner"></span><span>创建中…</span>' : `${icon('check')}<span>创建专家并启用</span>`}
                </button>`}
          </div>
        </footer>
      </div>
    </div>`;
  }

  async function submitCreator() {
    const c = exp.creator;
    if (!c || c.creating) return;
    const d = c.draft;
    const displayName = String(d.displayName || '').trim();
    if (!displayName) {
      ctx.toast('请先填写专家名称（或先用左侧对话生成蓝图）', 'error');
      return;
    }

    c.creating = true;
    ctx.renderModal();

    const quickPrompts = String(d.quickPromptsText || '')
      .split(/\r?\n/)
      .map((l) => l.trim())
      .filter(Boolean);

    const res = await ctx.apiRequest('POST', '/api/agents', {
      key: String(d.key || '').trim() || undefined,
      displayName,
      description: String(d.description || '').trim() || displayName,
      category: String(d.category || '通用助手').trim(),
      style: String(d.style || '专业').trim(),
      tone: d.tone || 'blue',
      systemPrompt: String(d.systemPrompt || '').trim() || undefined,
      plugins: Array.isArray(d.plugins) ? d.plugins : [],
      skills: Array.isArray(d.skills) ? d.skills : [],
      maxSteps: Math.max(1, Math.min(20, Number(d.maxSteps || 8))),
      enabled: true,
      quickPrompts,
    });

    c.creating = false;
    if (!res.ok) {
      ctx.renderModal();
      ctx.toast(`创建专家失败：${res.error}`, 'error');
      return;
    }

    const created = res.data;
    ctx.state.modal = null;
    exp.creator = null;
    exp.hubTab = 'mine';
    ctx.renderModal();
    await host.loadAgents(true, { silentToast: true });
    ctx.toast(`专家「${created?.displayName || displayName}」已创建成功`);
  }

  function renderModal() {
    const m = ctx?.state?.modal;
    const root = ctx?.$('#modalRoot');
    if (!m || !root) return false;
    if (m.type === 'expert-settings') {
      root.innerHTML = renderSettingsModalHTML();
      return true;
    }
    if (m.type === 'expert-creator') {
      root.innerHTML = renderCreatorModalHTML();
      return true;
    }
    return false;
  }

  /* ======================================================================
   * 4. Delegated Events
   * ====================================================================== */
  function handleClick(event) {
    if (!ctx || !host) return false;
    const ag = host.ag;

    if (exp.openMenuKey && !event.target.closest?.('.exp-card-menu-wrap')) {
      exp.openMenuKey = '';
      if (ctx.state.view === 'agents' && ag.viewMode !== 'workbench') renderHubPage();
    }

    const actionEl = event.target.closest?.('[data-exp-action]');
    if (!actionEl) return false;
    const action = actionEl.dataset.expAction;

    if (action === 'switch-workbench') {
      ag.viewMode = 'workbench';
      host.renderAgentsPage();
      return true;
    }
    if (action === 'switch-hub') {
      ag.viewMode = 'hub';
      host.renderAgentsPage();
      return true;
    }
    if (action === 'goto-workbench') {
      const k = actionEl.dataset.key;
      exp.openMenuKey = '';
      if (k) ag.activeKey = k;
      ag.viewMode = 'workbench';
      host.selectAgent(k || ag.activeKey);
      return true;
    }
    if (action === 'goto-workbench-from-modal') {
      const k = exp.settings?.agentKey || ag.activeKey;
      ctx.state.modal = null;
      exp.settings = null;
      ctx.renderModal();
      ag.viewMode = 'workbench';
      if (k) host.selectAgent(k);
      else host.renderAgentsPage();
      return true;
    }
    if (action === 'set-hub-tab') {
      exp.hubTab = actionEl.dataset.tab === 'market' ? 'market' : 'mine';
      exp.openMenuKey = '';
      renderHubPage();
      if (exp.hubTab === 'market') ensureTemplatesLoaded(false);
      return true;
    }
    if (action === 'reload-templates') {
      ensureTemplatesLoaded(true);
      return true;
    }
    if (action === 'toggle-card-menu') {
      const k = actionEl.dataset.key || '';
      exp.openMenuKey = exp.openMenuKey === k ? '' : k;
      renderHubPage();
      return true;
    }
    if (action === 'open-settings') {
      const k = actionEl.dataset.key || ag.activeKey || 'commander';
      openSettingsModal(k, actionEl.dataset.tab || 'identity');
      return true;
    }
    if (action === 'open-creator') {
      openCreatorModal(actionEl.dataset.mode || 'chat');
      return true;
    }
    if (action === 'adopt-template') {
      const tplKey = actionEl.dataset.template;
      if (!tplKey || exp.busyAction) return true;
      exp.busyAction = `adopt:${tplKey}`;
      renderHubPage();
      ctx.apiRequest('POST', '/api/agents/from-template', { templateKey: tplKey }).then(async (res) => {
        exp.busyAction = '';
        if (!res.ok) {
          renderHubPage();
          ctx.toast(`添加失败：${res.error}`, 'error');
          return;
        }
        exp.hubTab = 'mine';
        await host.loadAgents(true, { silentToast: true });
        ctx.toast(`已从模板添加「${res.data?.displayName || tplKey}」`);
      });
      return true;
    }
    if (action === 'clone-agent') {
      const src = host.detailFor(actionEl.dataset.key);
      exp.openMenuKey = '';
      if (src) {
        openCreatorModal('wizard').then(() => {
          if (exp.creator) {
            exp.creator.draft.displayName = `${src.displayName || src.key} 副本`;
            exp.creator.draft.description = src.description || '';
            exp.creator.draft.category = src.category || '通用助手';
            exp.creator.draft.style = src.style || '专业';
            exp.creator.draft.tone = src.tone || 'blue';
            exp.creator.draft.systemPrompt = src.systemPrompt || src.systemPromptPreview || '';
            exp.creator.draft.maxSteps = Number(src.maxSteps || 8);
            ctx.renderModal();
          }
        });
      }
      return true;
    }
    if (action === 'delete-agent') {
      const k = actionEl.dataset.key;
      exp.openMenuKey = '';
      if (!k) return true;
      const confirmed = typeof window.confirm === 'function'
        ? window.confirm(`确定删除自定义专家「${k}」？删除后将从 agents.yaml 移除。`)
        : true;
      if (!confirmed) return true;
      ctx.apiRequest('DELETE', `/api/agents/${encodeURIComponent(k)}`).then(async (res) => {
        if (!res.ok) {
          ctx.toast(`删除失败：${res.error}`, 'error');
          return;
        }
        if (ctx.state.modal?.type === 'expert-settings' && exp.settings?.agentKey === k) {
          ctx.state.modal = null;
          exp.settings = null;
          ctx.renderModal();
        }
        await host.loadAgents(true, { silentToast: true });
        ctx.toast(`已删除专家 ${k}`);
      });
      return true;
    }

    // Settings Modal actions
    if (action === 'set-settings-tab' && exp.settings) {
      exp.settings.tab = actionEl.dataset.tab || 'identity';
      ctx.renderModal();
      return true;
    }
    if (action === 'set-settings-style' && exp.settings) {
      exp.settings.draft.style = actionEl.dataset.style || '专业';
      ctx.renderModal();
      return true;
    }
    if (action === 'set-settings-model' && exp.settings) {
      exp.settings.draft.modelId = actionEl.dataset.model || '';
      ctx.renderModal();
      return true;
    }
    if (action === 'set-settings-tone' && exp.settings) {
      exp.settings.draft.tone = actionEl.dataset.tone || 'blue';
      ctx.renderModal();
      return true;
    }
    if (action === 'toggle-settings-plugin' && exp.settings) {
      const pid = actionEl.dataset.pluginId;
      if (pid) {
        if (exp.settings.selectedPlugins.has(pid)) exp.settings.selectedPlugins.delete(pid);
        else exp.settings.selectedPlugins.add(pid);
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'toggle-auto-learn' && exp.settings) {
      exp.settings.draft.autoLearnSkill = !exp.settings.draft.autoLearnSkill;
      ctx.renderModal();
      return true;
    }
    if (action === 'toggle-settings-enabled' && exp.settings) {
      exp.settings.draft.enabled = !exp.settings.draft.enabled;
      ctx.renderModal();
      return true;
    }
    if (action === 'toggle-skill-cat' && exp.settings) {
      const cat = actionEl.dataset.cat;
      if (cat) {
        const cur = exp.settings.expandedCats[cat] !== false;
        exp.settings.expandedCats[cat] = !cur;
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'install-settings-skill' && exp.settings) {
      const code = actionEl.dataset.code;
      const agentKey = exp.settings.agentKey;
      if (!code) return true;
      ctx.apiRequest('POST', `/api/skills/${encodeURIComponent(code)}/install`, { agentKey }).then(async (res) => {
        if (!res.ok) return ctx.toast(`安装技能失败：${res.error}`, 'error');
        const refresh = await ctx.apiRequest('GET', `/api/skills?agent=${encodeURIComponent(agentKey)}`);
        if (refresh.ok && refresh.data && exp.settings) {
          exp.settings.skills = refresh.data.skills || [];
          ctx.renderModal();
        }
        host.loadAgentSkills?.(agentKey, true);
        ctx.toast(`技能「${code}」已安装到专家`);
      });
      return true;
    }
    if (action === 'uninstall-settings-skill' && exp.settings) {
      const code = actionEl.dataset.code;
      const agentKey = exp.settings.agentKey;
      if (!code) return true;
      ctx.apiRequest('DELETE', `/api/skills/${encodeURIComponent(code)}/install?agentKey=${encodeURIComponent(agentKey)}`).then(async (res) => {
        if (!res.ok) return ctx.toast(`移除技能失败：${res.error}`, 'error');
        const refresh = await ctx.apiRequest('GET', `/api/skills?agent=${encodeURIComponent(agentKey)}`);
        if (refresh.ok && refresh.data && exp.settings) {
          exp.settings.skills = refresh.data.skills || [];
          ctx.renderModal();
        }
        host.loadAgentSkills?.(agentKey, true);
        ctx.toast(`已从专家移除技能「${code}」`);
      });
      return true;
    }
    if (action === 'reload-settings-skills' && exp.settings) {
      ctx.apiRequest('GET', `/api/skills?agent=${encodeURIComponent(exp.settings.agentKey)}`).then((res) => {
        if (res.ok && res.data && exp.settings) {
          exp.settings.skills = res.data.skills || [];
          ctx.renderModal();
        }
      });
      return true;
    }
    if (action === 'run-settings-learn' && exp.settings) {
      if (exp.settings.autoLearnBusy) return true;
      exp.settings.autoLearnBusy = true;
      ctx.renderModal();
      ctx.apiRequest('POST', `/api/agents/${encodeURIComponent(exp.settings.agentKey)}/memory/learn`, {}).then((res) => {
        if (exp.settings) exp.settings.autoLearnBusy = false;
        ctx.renderModal();
        if (!res.ok) return ctx.toast(`提炼失败：${res.error}`, 'error');
        ctx.toast(`复盘归纳完成：新增 ${res.data?.added ?? 0} 条候选经验`);
      });
      return true;
    }
    if (action === 'save-expert-settings') {
      saveExpertSettings();
      return true;
    }

    // Creator Modal actions
    if (action === 'creator-mode' && exp.creator) {
      exp.creator.mode = actionEl.dataset.mode === 'wizard' ? 'wizard' : 'chat';
      ctx.renderModal();
      return true;
    }
    if (action === 'creator-step' && exp.creator) {
      const nextStep = Number(actionEl.dataset.step || 1);
      exp.creator.wizardStep = Math.max(1, Math.min(3, nextStep));
      ctx.renderModal();
      return true;
    }
    if (action === 'creator-style' && exp.creator) {
      exp.creator.draft.style = actionEl.dataset.style || '专业';
      ctx.renderModal();
      return true;
    }
    if (action === 'creator-tone' && exp.creator) {
      exp.creator.draft.tone = actionEl.dataset.tone || 'blue';
      ctx.renderModal();
      return true;
    }
    if (action === 'creator-toggle-plugin' && exp.creator) {
      const pid = actionEl.dataset.pluginId;
      if (pid) {
        const list = exp.creator.draft.plugins || [];
        if (list.includes(pid)) exp.creator.draft.plugins = list.filter((x) => x !== pid);
        else exp.creator.draft.plugins = [...list, pid];
        ctx.renderModal();
      }
      return true;
    }
    if (action === 'creator-suggest' && exp.creator) {
      sendCreatorChat(actionEl.dataset.text || '');
      return true;
    }
    if (action === 'submit-creator') {
      submitCreator();
      return true;
    }

    return false;
  }

  function handleChange(event) {
    if (!ctx) return false;
    const t = event.target;
    if (t.id === 'expCategorySelect') {
      exp.category = t.value || 'all';
      renderHubPage();
      return true;
    }
    if (t.classList?.contains('exp-wz-skill-chk') && exp.creator) {
      const code = t.value;
      const list = exp.creator.draft.skills || [];
      if (t.checked && !list.includes(code)) exp.creator.draft.skills = [...list, code];
      if (!t.checked) exp.creator.draft.skills = list.filter((x) => x !== code);
      return true;
    }
    return false;
  }

  function handleInput(event) {
    if (!ctx) return false;
    const t = event.target;
    if (t.id === 'expHubSearchInput') {
      exp.search = t.value;
      renderHubPage();
      const input = ctx.$('#expHubSearchInput');
      if (input && typeof input.setSelectionRange === 'function') {
        const len = input.value.length;
        input.focus?.();
        input.setSelectionRange(len, len);
      }
      return true;
    }
    if (exp.settings) {
      const d = exp.settings.draft;
      if (t.id === 'expSetName') {
        d.displayName = t.value;
        const p = ctx.$('#expPreviewName');
        if (p) p.textContent = t.value || exp.settings.agentKey;
        return true;
      }
      if (t.id === 'expSetCategory') {
        d.category = t.value;
        const p = ctx.$('#expPreviewCat');
        if (p) p.textContent = t.value || '通用助手';
        return true;
      }
      if (t.id === 'expSetDesc') {
        d.description = t.value;
        const p = ctx.$('#expPreviewDesc');
        if (p) p.textContent = `“${t.value || '尚未填写职责介绍'}”`;
        return true;
      }
      if (t.id === 'expSetPrompt') { d.systemPrompt = t.value; return true; }
      if (t.id === 'expSetMaxSteps') { d.maxSteps = Number(t.value || 8); return true; }
      if (t.id === 'expSetQuickPrompts') { d.quickPromptsText = t.value; return true; }
      if (t.id === 'expSetSkillSearch') {
        exp.settings.skillSearch = t.value;
        ctx.renderModal();
        const si = ctx.$('#expSetSkillSearch');
        if (si && typeof si.setSelectionRange === 'function') {
          const len = si.value.length;
          si.focus?.();
          si.setSelectionRange(len, len);
        }
        return true;
      }
    }
    if (exp.creator) {
      const d = exp.creator.draft;
      if (t.id === 'expCreatorChatInput') { exp.creator.chatInput = t.value; return true; }
      if (t.id === 'expBpName' || t.id === 'expWzName') { d.displayName = t.value; return true; }
      if (t.id === 'expBpCategory' || t.id === 'expWzCategory') { d.category = t.value; return true; }
      if (t.id === 'expBpKey' || t.id === 'expWzKey') { d.key = t.value; return true; }
      if (t.id === 'expBpDesc' || t.id === 'expWzDesc') { d.description = t.value; return true; }
      if (t.id === 'expBpPrompt' || t.id === 'expWzPrompt') { d.systemPrompt = t.value; return true; }
      if (t.id === 'expWzSteps') { d.maxSteps = Number(t.value || 8); return true; }
      if (t.id === 'expWzPrompts') { d.quickPromptsText = t.value; return true; }
    }
    return false;
  }

  function handleSubmit(event) {
    if (!ctx) return false;
    if (event.target?.id === 'expCreatorChatForm') {
      event.preventDefault();
      sendCreatorChat();
      return true;
    }
    return false;
  }

  window.ExpertUI = {
    init,
    reset,
    renderHubPage,
    renderModal,
    openSettingsModal,
    openCreatorModal,
    handleClick,
    handleChange,
    handleInput,
    handleSubmit,
  };
})();
