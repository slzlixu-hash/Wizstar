'use strict';

(function () {
  const $ = (selector, root = document) => root.querySelector(selector);
  const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];
  const esc = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch]));
  const fmt = (value) => esc(value)
    .replace(/\*\*(.*?)\*\*/g, '<strong>$1</strong>')
    .replace(/`(.*?)`/g, '<code class="inline-code">$1</code>');
  const THEME_KEY = 'desktopui_theme';

  // 图标与参考文件使用的 lucide 0.460.0 一致（24×24，2px 描边，圆角端点）
  const ICONS = {
    command: '<rect width="16" height="16" x="4" y="4" rx="2"/><rect width="6" height="6" x="9" y="9" rx="1"/><path d="M15 2v2"/><path d="M15 20v2"/><path d="M2 15h2"/><path d="M2 9h2"/><path d="M20 15h2"/><path d="M20 9h2"/><path d="M9 2v2"/><path d="M9 20v2"/>',
    cpu: '<rect width="16" height="16" x="4" y="4" rx="2"/><rect width="6" height="6" x="9" y="9" rx="1"/><path d="M15 2v2"/><path d="M15 20v2"/><path d="M2 15h2"/><path d="M2 9h2"/><path d="M20 15h2"/><path d="M20 9h2"/><path d="M9 2v2"/><path d="M9 20v2"/>',
    bot: '<path d="M12 8V4H8"/><rect width="16" height="12" x="4" y="8" rx="2"/><path d="M2 14h2"/><path d="M20 14h2"/><path d="M15 13v2"/><path d="M9 13v2"/>',
    workflow: '<rect width="8" height="8" x="3" y="3" rx="2"/><path d="M7 11v4a2 2 0 0 0 2 2h4"/><rect width="8" height="8" x="13" y="13" rx="2"/>',
    arrowUpRight: '<path d="M7 7h10v10"/><path d="M7 17 17 7"/>',
    image: '<rect width="18" height="18" x="3" y="3" rx="2" ry="2"/><circle cx="9" cy="9" r="2"/><path d="m21 15-3.086-3.086a2 2 0 0 0-2.828 0L6 21"/>',
    wand: '<path d="m21.64 3.64-1.28-1.28a1.21 1.21 0 0 0-1.72 0L2.36 18.64a1.21 1.21 0 0 0 0 1.72l1.28 1.28a1.2 1.2 0 0 0 1.72 0L21.64 5.36a1.2 1.2 0 0 0 0-1.72"/><path d="m14 7 3 3"/><path d="M5 6v4"/><path d="M19 14v4"/><path d="M10 2v2"/><path d="M7 8H3"/><path d="M21 16h-4"/><path d="M11 3H9"/>',
    alert: '<path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3"/><path d="M12 9v4"/><path d="M12 17h.01"/>',
    search: '<circle cx="11" cy="11" r="8"/><path d="m21 21-4.3-4.3"/>',
    film: '<rect width="18" height="18" x="3" y="3" rx="2"/><path d="M7 3v18"/><path d="M3 7.5h4"/><path d="M3 12h18"/><path d="M3 16.5h4"/><path d="M17 3v18"/><path d="M17 7.5h4"/><path d="M17 16.5h4"/>',
    upload: '<path d="M12 13v8"/><path d="M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242"/><path d="m8 17 4-4 4 4"/>',
    box: '<path d="M21 8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16Z"/><path d="m3.3 7 8.7 5 8.7-5"/><path d="M12 22V12"/>',
    orders: '<path d="M6 2 3 6v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V6l-3-4Z"/><path d="M3 6h18"/><path d="M16 10a4 4 0 0 1-8 0"/>',
    chart: '<path d="M3 3v16a2 2 0 0 0 2 2h16"/><path d="M18 17V9"/><path d="M13 17V5"/><path d="M8 17v-3"/>',
    headset: '<path d="M3 14h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h3"/>',
    store: '<path d="m2 7 4.41-4.41A2 2 0 0 1 7.83 2h8.34a2 2 0 0 1 1.42.59L22 7"/><path d="M4 12v8a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-8"/><path d="M15 22v-4a2 2 0 0 0-2-2h-2a2 2 0 0 0-2 2v4"/><path d="M2 7h20"/><path d="M22 7v3a2 2 0 0 1-2 2a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 16 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 12 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 8 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 4 12a2 2 0 0 1-2-2V7"/>',
    sliders: '<line x1="21" x2="14" y1="4" y2="4"/><line x1="10" x2="3" y1="4" y2="4"/><line x1="21" x2="12" y1="12" y2="12"/><line x1="8" x2="3" y1="12" y2="12"/><line x1="21" x2="16" y1="20" y2="20"/><line x1="12" x2="3" y1="20" y2="20"/><line x1="14" x2="14" y1="2" y2="6"/><line x1="8" x2="8" y1="10" y2="14"/><line x1="16" x2="16" y1="18" y2="22"/>',
    sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2v2"/><path d="M12 20v2"/><path d="m4.93 4.93 1.41 1.41"/><path d="m17.66 17.66 1.41 1.41"/><path d="M2 12h2"/><path d="M20 12h2"/><path d="m6.34 17.66-1.41 1.41"/><path d="m19.07 4.93-1.41 1.41"/>',
    moon: '<path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"/>',
    sparkle: '<path d="M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z"/><path d="M20 3v4"/><path d="M22 5h-4"/><path d="M4 17v2"/><path d="M5 18H3"/>',
    gear: '<path d="M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.38a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2z"/><circle cx="12" cy="12" r="3"/>',
    logout: '<path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" x2="9" y1="12" y2="12"/>',
    trash: '<path d="M3 6h18"/><path d="M19 6v14c0 1-1 2-2 2H7c-1 0-2-1-2-2V6"/><path d="M8 6V4c0-1 1-2 2-2h4c1 0 2 1 2 2v2"/><line x1="10" x2="10" y1="11" y2="17"/><line x1="14" x2="14" y1="11" y2="17"/>',
    plus: '<path d="M5 12h14"/><path d="M12 5v14"/>',
    eye: '<path d="M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0"/><circle cx="12" cy="12" r="3"/>',
    eyeOff: '<path d="M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49"/><path d="M14.084 14.158a3 3 0 0 1-4.242-4.242"/><path d="M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143"/><path d="m2 2 20 20"/>',
    check: '<path d="M20 6 9 17l-5-5"/>',
    x: '<path d="M18 6 6 18"/><path d="m6 6 12 12"/>',
    cloud: '<path d="M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z"/>',
    key: '<path d="M2.586 17.414A2 2 0 0 0 2 18.828V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.172a2 2 0 0 0 1.414-.586l.814-.814a6.5 6.5 0 1 0-4-4z"/><circle cx="16.5" cy="7.5" r=".5" fill="currentColor"/>',
    refresh: '<path d="M3 12a9 9 0 0 1 9-9 9.75 9.75 0 0 1 6.74 2.74L21 8"/><path d="M21 3v5h-5"/><path d="M21 12a9 9 0 0 1-9 9 9.75 9.75 0 0 1-6.74-2.74L3 16"/><path d="M8 16H3v5"/>',
    chevron: '<path d="m9 18 6-6-6-6"/>',
    arrow: '<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>',
    folder: '<path d="M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z"/>',
    shield: '<path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z"/>',
    send: '<path d="M14.536 21.686a.5.5 0 0 0 .937-.024l6.5-19a.496.496 0 0 0-.635-.635l-19 6.5a.5.5 0 0 0-.024.937l7.93 3.18a2 2 0 0 1 1.112 1.11z"/><path d="m21.854 2.147-10.94 10.939"/>',
    pause: '<rect x="14" y="4" width="4" height="16" rx="1"/><rect x="6" y="4" width="4" height="16" rx="1"/>',
    play: '<polygon points="6 3 20 12 6 21 6 3"/>',
    more: '<circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/><circle cx="5" cy="12" r="1"/>',
    panelLeft: '<rect width="18" height="18" x="3" y="3" rx="2"/><path d="M9 3v18"/>',
    power: '<path d="M12 2v10"/><path d="M18.4 6.6a9 9 0 1 1-12.77.04"/>',
    wifi: '<path d="M12 20h.01"/><path d="M2 8.82a15 15 0 0 1 20 0"/><path d="M5 12.859a10 10 0 0 1 14 0"/><path d="M8.5 16.429a5 5 0 0 1 7 0"/>',
    users: '<path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M22 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>',
    edit: '<path d="M12 20h9"/><path d="M16.376 3.622a1 1 0 0 1 3.002 3.002L7.368 18.635a2 2 0 0 1-.855.506l-2.872.838a.5.5 0 0 1-.62-.62l.838-2.872a2 2 0 0 1 .506-.854z"/>',
    packageSearch: '<path d="M21 10V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l2-1.14"/><path d="m7.5 4.27 9 5.15"/><polyline points="3.29 7 12 12 20.71 7"/><line x1="12" x2="12" y1="22" y2="12"/><circle cx="18.5" cy="15.5" r="2.5"/><path d="M20.27 17.27 22 19"/>',
    clapperboard: '<path d="M20.2 6 3 11l-.9-2.4c-.3-1.1.3-2.2 1.3-2.5l13.5-4c1.1-.3 2.2.3 2.5 1.3Z"/><path d="m6.2 5.3 3.1 3.9"/><path d="m12.4 3.4 3.1 4"/><path d="M3 11h18v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z"/>',
    copy: '<rect width="14" height="14" x="8" y="8" rx="2" ry="2"/><path d="M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2"/>',
    compass: '<circle cx="12" cy="12" r="10"/><polygon points="16.24 7.76 14.12 14.12 7.76 16.24 9.88 9.88 16.24 7.76"/>',
    messageSquare: '<path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/>',
    share: '<circle cx="18" cy="5" r="3"/><circle cx="6" cy="12" r="3"/><circle cx="18" cy="19" r="3"/><line x1="8.59" x2="15.42" y1="13.51" y2="17.49"/><line x1="15.41" x2="8.59" y1="6.51" y2="10.49"/>',
    archive: '<rect width="20" height="5" x="2" y="3" rx="1"/><path d="M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8"/><path d="M10 12h4"/>',
    paperclip: '<path d="m21.44 11.05-9.19 9.19a6 6 0 0 1-8.49-8.49l8.57-8.57A4 4 0 1 1 18 8.84l-8.59 8.57a2 2 0 0 1-2.83-2.83l8.49-8.48"/>',
    chevronDown: '<path d="m6 9 6 6 6-6"/>',
    plug: '<path d="M12 22v-5"/><path d="M9 8V2"/><path d="M15 8V2"/><path d="M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8Z"/>',
    sparkles: '<path d="M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z"/><path d="M20 3v4"/><path d="M22 5h-4"/>',
    fileText: '<path d="M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z"/><path d="M14 2v4a2 2 0 0 0 2 2h4"/><path d="M10 9H8"/><path d="M16 13H8"/><path d="M16 17H8"/>',
    grid: '<rect width="7" height="7" x="3" y="3" rx="1"/><rect width="7" height="7" x="14" y="3" rx="1"/><rect width="7" height="7" x="14" y="14" rx="1"/><rect width="7" height="7" x="3" y="14" rx="1"/>',
  };
  function icon(name, cls = '') {
    return `<svg class="i ${cls}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${ICONS[name] || ICONS.more}</svg>`;
  }

  const NAV = [
    {
      section: '核心调度',
      items: [
        { key: 'commander', label: '指挥官控制台', icon: 'cpu' },
        { key: 'agents', label: '专家中心', icon: 'bot' },
      ],
    },
    {
      section: '产研与上架',
      items: [
        { key: 'sourcing', label: '选品 & 1688找货', icon: 'packageSearch' },
        { key: 'studio', label: '内容制作工坊', icon: 'clapperboard' },
        { key: 'listing', label: '多平台上架', icon: 'upload' },
      ],
    },
    {
      section: '履约与经营',
      items: [
        { key: 'products', label: '商品管理', icon: 'box' },
        { key: 'orders', label: '订单管理', icon: 'orders', badge: 2 },
        { key: 'analytics', label: '运营分析', icon: 'chart' },
        { key: 'service', label: '售后客服', icon: 'headset' },
      ],
    },
    {
      section: '系统与店铺',
      items: [
        { key: 'stores', label: '店铺管理', icon: 'store' },
        { key: 'settings', label: '系统设置', icon: 'sliders' },
      ],
    },
  ];

  function fallbackSettings() {
    return {
      mcp: { autoStart: true },
      other: { startPage: 'commander', autoUpdate: true, logLevel: 'info', eyeCare: false, storeScope: '__all__', theme: 'dark' },
    };
  }

  const state = {
    user: null,
    settings: null,
    view: 'commander',
    tab: 'llm',
    theme: 'dark',
    activeProvider: '',
    llm: null,
    llmLoading: false,
    llmLoaded: false,
    llmError: null,
    mcpServers: [],
    mcpTools: [],
    mcpLoading: false,
    mcpLoaded: false,
    mcpError: null,
    mcpActiveId: '',
    mcpIsNew: false,
    mcpSearch: '',
    mcpDraft: null,
    mcpTerminals: {},
    mcpBusy: null,
    mcpAgentsByServer: {},
    mcpAgentsLoading: {},
    users: [],
    usersLoading: false,
    usersLoaded: false,
    usersError: null,
    userSearch: '',
    userRoleFilter: 'all',
    userBusyId: null,
    userSubmitting: false,
    dataDir: '',
    drawer: false,
    agentDetail: null,
    modal: null,
    chat: [],
    saveTimer: null,
    lastTest: null,
    testLoading: false,
    stores: [],
    storesLoaded: false,
    studioSelectedProjectId: null,
    listingSelectedProjectId: null,
  };

  async function apiRequest(method, path, body) {
    if (!window.desktop?.apiRequest) {
      return { ok: false, status: 0, error: 'API 桥接不可用，请在 Electron 中运行' };
    }
    try {
      const res = await window.desktop.apiRequest(method, path, body);
      if (!res) return { ok: false, status: 0, error: 'API 无响应' };
      if (res.status === 401) {
        return { ok: false, status: 401, error: '登录已过期，请重新登录' };
      }
      if (!res.ok || !res.body || res.body.success !== true) {
        const message =
          res.body?.error?.message ||
          res.error ||
          (res.status ? `请求失败（HTTP ${res.status}）` : '请求失败');
        return { ok: false, status: res.status || 0, error: message, body: res.body };
      }
      return { ok: true, status: res.status, data: res.body.data };
    } catch (error) {
      return { ok: false, status: 0, error: error?.message || '请求异常' };
    }
  }

  function providerList() {
    return Array.isArray(state.llm?.providers) ? state.llm.providers : [];
  }
  function currentProvider() {
    const list = providerList();
    return list.find((item) => item.code === state.activeProvider) || list[0] || null;
  }
  function providerColor(index) {
    return ['#4382ef', '#8b6ce8', '#d98a2b', '#4aa8a0', '#c47f93', '#6b7280'][index % 6];
  }
  function providerLogoSrc(item) {
    const haystack = [item?.code, item?.name, item?.baseUrl].join(' ').toLowerCase();
    if (haystack.includes('deepseek')) return './assets/providers/deepseek.png';
    if (haystack.includes('qwen') || haystack.includes('dashscope') || haystack.includes('千问') || haystack.includes('通义')) {
      return './assets/providers/qwen.png';
    }
    if (haystack.includes('volcengine') || haystack.includes('volces') || haystack.includes('doubao') || haystack.includes('火山') || haystack.includes('豆包')) {
      return './assets/providers/volcengine.png';
    }
    return '';
  }
  function providerLogoHTML(item, index) {
    const src = providerLogoSrc(item);
    if (src) {
      return `<span class="p-logo"><img src="${src}" alt="${esc(item.name || item.code)}"></span>`;
    }
    return `<span class="p-icon" style="--pc:${providerColor(index)}">${esc((item.name || item.code).slice(0, 2).toUpperCase())}</span>`;
  }
  function activeNav() {
    for (const section of NAV) {
      const item = section.items.find((entry) => entry.key === state.view);
      if (item) return item;
    }
    return { key: 'commander', label: '指挥官控制台' };
  }

  const DEFAULT_AVATAR_SRC = './assets/default-avatar.jpg';
  function userAvatarSrc(user) {
    return user?.avatar || DEFAULT_AVATAR_SRC;
  }
  function userRoleDesc(role) {
    const key = String(role || '').trim().toLowerCase();
    if (key === 'admin') return '总指挥官权限';
    if (key === 'operator') return '操作员权限';
    if (key === 'viewer') return '只读权限';
    return role || '总指挥官权限';
  }

  function storeScopeOptionsHTML() {
    const stores = Array.isArray(state.stores) ? state.stores : [];
    const saved = String(state.settings?.other?.storeScope || '__all__');
    const isAllSelected = !saved || saved === '__all__' || saved.startsWith('全部店铺');
    const allLabel = state.storesLoaded ? `全部店铺 (${stores.length})` : '全部店铺';
    const opts = [`<option value="__all__"${isAllSelected ? ' selected' : ''}>${esc(allLabel)}</option>`];
    for (const s of stores) {
      const sid = String(s.shopId || s.id || '');
      const sname = String(s.shopName || s.name || sid);
      const pf = String(s.platform || s.rawPlatform || '');
      if (!sid) continue;
      const isSel = !isAllSelected && (saved === sid || saved === sname);
      const label = pf ? `${sname} (${pf})` : sname;
      opts.push(`<option value="${esc(sid)}"${isSel ? ' selected' : ''}>${esc(label)}</option>`);
    }
    return opts.join('');
  }

  function storeScopeLabel(scopeValue) {
    const val = String(scopeValue || '__all__');
    if (!val || val === '__all__' || val.startsWith('全部店铺')) {
      return state.storesLoaded ? `全部店铺 (${state.stores.length})` : '全部店铺';
    }
    const matched = (state.stores || []).find((s) => (s.shopId || s.id) === val || (s.shopName || s.name) === val);
    return matched ? `${matched.shopName || matched.name}` : val;
  }

  async function loadStoreScope(force = false) {
    if (!state.user) return;
    if (state.storesLoaded && !force) return;
    const res = await apiRequest('GET', '/api/business/shops');
    if (res.ok) {
      const rows = Array.isArray(res.data?.rows)
        ? res.data.rows
        : (Array.isArray(res.data) ? res.data : []);
      state.stores = rows;
      state.storesLoaded = true;
      const sel = $('#storeScope');
      if (sel) sel.innerHTML = storeScopeOptionsHTML();
    }
  }

  function shellHTML(user) {
    return `<div class="shell">
      <header class="app-topbar" id="appTopbar">
        <div class="topbar-left">
          <div class="traffic">
            <button type="button" class="tl close" data-action="win-close" title="关闭" aria-label="关闭窗口"></button>
            <button type="button" class="tl min" data-action="win-min" title="最小化" aria-label="最小化窗口"></button>
            <button type="button" class="tl max" data-action="win-max" title="最大化" aria-label="最大化窗口"></button>
          </div>
          <span class="tb-divider" aria-hidden="true"></span>
          <button type="button" class="tb-icon" data-action="toggle-sidebar" title="折叠/展开导航栏" aria-label="折叠/展开导航栏">${icon('panelLeft')}</button>
          <div class="brandline">
            <span class="app-mark">M</span>
            <span class="app-name">MAF Commerce OS</span>
            <span class="crumb" id="crumb">/ 指挥官控制台</span>
          </div>
        </div>
        <div class="top-actions">
          <span class="agent-online" id="topbarAgentOnline"><i></i>MAF Agent 加载中</span>
          <button type="button" class="tb-icon theme-btn" data-action="theme-toggle" title="${state.theme === 'light' ? '切换到暗色主题' : '切换到亮色主题'}" aria-label="${state.theme === 'light' ? '切换到暗色主题' : '切换到亮色主题'}">${icon(state.theme === 'light' ? 'moon' : 'sun')}</button>
          <button type="button" class="btn primary commander-btn" data-action="open-commander">${icon('sparkle')}<span>唤起指挥官</span></button>
        </div>
      </header>
      <div class="shell-body">
        <aside class="sidebar" id="leftSidebar">
          <div class="side-top">
            <div class="scope-box">
              <label for="storeScope">当前店铺作用域</label>
              <select id="storeScope">
                ${storeScopeOptionsHTML()}
              </select>
            </div>
            <nav class="nav" id="nav"></nav>
          </div>
          <div class="side-user">
            <img class="avatar-img" id="sidebarAvatarImg" src="${esc(userAvatarSrc(user))}" alt="${esc(user?.name || user?.account || 'admin')}">
            <div class="who"><b id="sidebarUserName">${esc(user?.name || user?.account || 'admin')}</b><span id="sidebarUserRole">${esc(userRoleDesc(user?.role))}</span></div>
            <div class="side-actions">
              <button type="button" class="side-icon" data-action="open-admin-settings" title="管理员设置" aria-label="管理员设置">${icon('gear')}</button>
              <button type="button" class="side-icon" data-action="logout" title="退出登录" aria-label="退出登录">${icon('logout')}</button>
            </div>
          </div>
        </aside>
        <main class="app-main" id="appMain"></main>
      </div>
    </div>`;
  }

  function renderNav() {
    const nav = $('#nav');
    if (!nav) return;
    nav.innerHTML = NAV.map((section) => `
      <div class="nav-section">
        <div class="nav-label">${esc(section.section)}</div>
        <div class="nav-list">
          ${section.items.map((item) => `<button type="button" class="nav-item ${state.view === item.key ? 'active' : ''}" data-view="${item.key}" title="${esc(item.label)}">
            ${icon(item.icon)}<span>${esc(item.label)}</span>
            ${item.badge ? `<em class="nav-badge">${item.badge}</em>` : ''}
          </button>`).join('')}
        </div>
      </div>
    `).join('');
  }

  function updateTopbarAgentOnline() {
    const el = $('#topbarAgentOnline');
    if (!el) return;
    const stats = window.AgentsUI?.getStats ? window.AgentsUI.getStats() : { total: 0, enabled: 0 };
    if (!stats.total) {
      el.innerHTML = '<i></i>MAF Agent 在线';
      return;
    }
    el.innerHTML = stats.enabled === stats.total
      ? `<i></i>MAF ${stats.enabled}-Agent 在线`
      : `<i></i>MAF ${stats.enabled}/${stats.total} Agent 在线`;
  }

  function showView(key) {
    if (!state.settings) return;
    state.view = key;
    const nav = activeNav();
    const crumb = $('#crumb');
    if (crumb) crumb.textContent = `/ ${nav.label}`;
    renderNav();
    const main = $('#appMain');
    if (!main) return;
    main.classList.toggle('app-main--agents', key === 'agents');
    if (key !== 'commander') window.CommanderUI?.stopPolling?.();
    if (key === 'settings') renderSettingsPage();
    else if (key === 'commander') renderCommanderPage();
    else if (key === 'agents') renderAgentsPage();
    else if (key === 'sourcing') renderSourcingPage();
    else if (key === 'stores') renderStoresPage();
    else if (key === 'studio') renderStudioPage();
    else if (key === 'listing') renderListingPage();
    else renderPlaceholder(nav);
    main.scrollTop = 0;
  }

  function renderPlaceholder(item) {
    const descriptions = {
      products: '跨平台商品、SKU、价格与库存。',
      orders: '订单同步、发货、异常与售后入口。',
      analytics: '毛利、转化、内容产出与工序耗时。',
      service: '售后工单、客服知识库与自动回复。',
    };
    $('#appMain').innerHTML = `<div class="wide-stage">
      <div class="page-head">
        <div><div class="eyebrow">MAF COMMERCE OS</div><h1>${esc(item.label)}</h1><p>${esc(descriptions[item.key] || '该模块将在后续步骤接入。')}</p></div>
      </div>
      <div class="placeholder-card">
        ${icon(item.icon)}
        <h2>${esc(item.label)}正在搭建</h2>
        <p>这一步先把系统设置与整体壳层落地；${esc(item.label)}会在后续参考图里继续还原。</p>
        <button type="button" class="btn primary" data-view="settings">${icon('sliders')}先去看系统设置</button>
      </div>
    </div>`;
  }

  function renderStoresPage() {
    if (window.StoresUI) {
      window.StoresUI.renderStoresPage();
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">StoresUI 模块未加载</div>';
  }

  function renderStudioPage() {
    if (window.StudioUI) {
      window.StudioUI.renderStudioPage();
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">StudioUI 模块未加载</div>';
  }

  function renderListingPage() {
    if (window.ListingUI) {
      window.ListingUI.renderListingPage();
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">ListingUI 模块未加载</div>';
  }

  function renderCommanderPage() {
    if (window.CommanderUI) {
      window.CommanderUI.renderCommanderPage();
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">CommanderUI 模块未加载</div>';
  }

  function renderAgentsPage() {
    if (window.AgentsUI) {
      window.AgentsUI.renderAgentsPage();
      window.AgentsUI.loadAgents(false, { silent: true });
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">AgentsUI 模块未加载</div>';
  }

  function renderSourcingPage() {
    if (window.SourcingUI) {
      window.SourcingUI.renderSourcingPage();
      return;
    }
    $('#appMain').innerHTML = '<div class="empty-line">SourcingUI 模块未加载</div>';
  }

  /* ---------------- settings ---------------- */
  function renderSettingsPage() {
    const main = $('#appMain');
    main.innerHTML = `<div class="settings-stage">
      <div class="page-head">
        <div><h1>系统设置</h1><p>统一配置大模型供应商、MCP 服务节点及 Electron 桌面端参数（修改自动生效）</p></div>
        <div class="save-state" id="saveState" hidden></div>
      </div>
      <div class="settings-tabs" role="tablist">
        ${[['llm', '大模型'], ['mcp', 'MCP'], ['users', '系统用户'], ['other', '其他']].map(([key, label]) => `<button type="button" class="settings-tab ${state.tab === key ? 'active' : ''}" data-tab="${key}">${label}</button>`).join('')}
      </div>
      <div id="settingsBody"></div>
    </div>`;
    renderSettingsBody();
    if (state.tab === 'llm' || state.tab === 'other') loadLlmSettings();
    else if (state.tab === 'mcp') loadMcpSettings();
    else if (state.tab === 'users') loadUsers();
  }

  function setTab(tab) {
    state.tab = tab;
    $$('.settings-tab').forEach((button) => button.classList.toggle('active', button.dataset.tab === tab));
    renderSettingsBody();
    if (tab === 'llm' || tab === 'other') loadLlmSettings();
    else if (tab === 'mcp') loadMcpSettings();
    else if (tab === 'users') loadUsers();
  }

  function renderSettingsBody() {
    const body = $('#settingsBody');
    if (!body) return;
    if (state.tab === 'llm') body.innerHTML = llmHTML();
    else if (state.tab === 'mcp') body.innerHTML = mcpHTML();
    else if (state.tab === 'users') body.innerHTML = usersHTML();
    else body.innerHTML = otherHTML();
  }

  function llmHTML() {
    if (state.llmLoading && !state.llm) {
      return `<section class="config-card"><div class="empty-line"><span class="spinner"></span>正在读取 Wizstar.Api /api/llm/settings…</div></section>`;
    }
    if (state.llmError && !state.llm) {
      return `<section class="config-card"><div class="empty-line">${esc(state.llmError)}</div><div class="model-add"><button type="button" class="btn primary" data-action="reload-llm">重试</button></div></section>`;
    }
    const list = providerList();
    if (!list.length) {
      return `<section class="config-card">
        <header class="card-head"><h2>大模型供应商</h2><span class="card-note">来自 Wizstar.Api</span></header>
        <div class="empty-line">Wizstar.Api 尚未配置任何供应商。</div>
        <button type="button" class="add-provider" data-action="add-provider">${icon('plus')}添加服务商</button>
      </section>`;
    }
    const current = currentProvider();
    const models = current?.models || [];
    const defaultModel = state.llm?.defaultModel || '';
    return `<div class="llm-grid">
      <aside class="provider-card">
        <div class="provider-list">
          ${list.map((item, index) => `<button type="button" class="provider ${item.code === current?.code ? 'active' : ''}" data-provider="${esc(item.code)}">
            ${providerLogoHTML(item, index)}
            <span class="p-name">${esc(item.name)}</span>
          </button>`).join('')}
        </div>
        <button type="button" class="add-provider" data-action="add-provider">${icon('plus')}添加服务商</button>
      </aside>
      <div class="config-stack">
        <section class="config-card">
          <header class="card-head">
            <div>
              <h2>${esc(current.name)} 接口配置</h2>
              <span class="card-note">${current.isSeed ? '内置供应商' : '自定义供应商'} · ${current.enabled ? '已启用' : '已停用'}</span>
            </div>
            <div class="card-actions">
              <button type="button" class="switch ${current.enabled ? 'on' : ''}" data-action="toggle-provider" title="${current.enabled ? '停用供应商' : '启用供应商'}" aria-label="${current.enabled ? '停用供应商' : '启用供应商'}"></button>
              <button type="button" class="btn primary small" data-action="test-llm" ${state.testLoading ? 'disabled' : ''}>${state.testLoading ? '<span class="spinner"></span>测试中' : '测试连通性'}</button>
              <button type="button" class="btn small" data-action="save-provider">保存配置</button>
            </div>
          </header>
          <div class="field">
            <label for="baseUrl">API Base URL</label>
            <input class="text-input" id="baseUrl" value="${esc(current.baseUrl)}" spellcheck="false" autocomplete="off">
          </div>
          <div class="field">
            <label for="apiKey">API Key</label>
            <input class="text-input" id="apiKey" type="password" value="" placeholder="${current.hasKey ? '••••••••••••••••••' : '请输入 API Key'}" autocomplete="off" spellcheck="false">
            <div class="card-note" style="margin-top:6px">Key 由 Wizstar.Api 加密落库；${current.hasKey ? `当前 ${esc(current.apiKeyHint || '已配置')}，留空保持不变。` : '尚未配置，输入后保存。'}</div>
          </div>
          <div class="test-result" id="testResult">${testResultHTML()}</div>
          ${current.isSeed ? '' : `<div class="provider-danger"><button type="button" class="btn small danger" data-action="delete-provider">删除供应商</button></div>`}
        </section>

        <section class="config-card">
          <header class="card-head"><h2>支持的模型</h2><span class="card-note">${models.length} 个</span></header>
          <div class="model-list">
            ${models.map((model) => `<div class="model-row">
              <span class="model-name">${esc(model.name || model.id)}</span>
              <code>${esc(model.id)}</code>
              ${model.id === defaultModel ? '<span class="model-default">默认</span>' : ''}
              <button type="button" class="model-del" data-action="del-model" data-model="${esc(model.id)}" title="删除模型">${icon('trash')}</button>
            </div>`).join('') || '<div class="empty-line">该供应商还没有模型，添加一个开始使用。</div>'}
          </div>
          <div class="model-add">
            <input class="text-input" id="modelDraft" placeholder="模型 ID，例如 deepseek-chat" autocomplete="off">
            <button type="button" class="btn primary" data-action="add-model">${icon('plus')}添加</button>
          </div>
        </section>
      </div>
    </div>`;
  }

  function testResultHTML() {
    if (!state.lastTest) return '';
    if (state.lastTest.loading) return `<span class="test-loading"><span class="spinner"></span>正在请求 Wizstar.Api /api/llm/test…</span>`;
    if (state.lastTest.ok) {
      const latency = state.lastTest.elapsedMs != null ? ` · ${state.lastTest.elapsedMs}ms` : '';
      const status = state.lastTest.status ? ` · HTTP ${state.lastTest.status}` : '';
      return `<span class="test-ok">${icon('check')}连接成功 · ${esc(state.lastTest.model || '')}${latency}${status}</span>`;
    }
    return `<span class="test-fail">${icon('x')}${esc(state.lastTest.error || state.lastTest.reason || '连接失败')}</span>`;
  }

  function mcpBlankDraft() {
    return {
      id: '',
      name: '',
      url: '',
      authType: 'none',
      authKeyId: '',
      authSecret: '',
      headers: [],
      autoStart: true,
      maxConcurrency: 4,
      minIntervalMs: 0,
      queueTimeoutMs: 30000,
      maxQueueDepth: 32,
    };
  }

  function mcpDraftFromServer(server) {
    if (!server) return mcpBlankDraft();
    const rawAuth = String(server.authType || 'none').toLowerCase();
    const authType = rawAuth === 'bearer' || rawAuth === 'hmac' ? rawAuth : 'none';
    const headerKeys = Array.isArray(server.headerKeys) ? server.headerKeys : [];
    const conc = server.concurrency || {};
    return {
      id: String(server.id || ''),
      name: String(server.name || ''),
      url: String(server.url || ''),
      authType,
      authKeyId: String(server.authKeyId || ''),
      authSecret: '',
      headers: headerKeys.map((key) => ({ key: String(key || ''), value: '', existing: true })),
      autoStart: server.autoStart !== false,
      maxConcurrency: Number(conc.maxConcurrency ?? server.maxConcurrency ?? 4),
      minIntervalMs: Number(conc.minIntervalMs ?? server.minIntervalMs ?? 0),
      queueTimeoutMs: Number(conc.queueTimeoutMs ?? 30000),
      maxQueueDepth: Number(conc.maxQueueDepth ?? 32),
    };
  }

  function mcpCurrentServer() {
    if (state.mcpIsNew) return null;
    return state.mcpServers.find((item) => item.id === state.mcpActiveId) || state.mcpServers[0] || null;
  }

  function mcpStateMeta(server) {
    if (!server) return { label: '待接入', tone: 'muted' };
    const raw = String(server.state || 'offline').toLowerCase();
    if (raw === 'connected') return { label: '运行正常', tone: 'ok' };
    if (raw === 'connecting') return { label: '握手中', tone: 'warn' };
    if (raw === 'disabled') return { label: '已停用', tone: 'muted' };
    if (raw === 'offline') return { label: '离线', tone: 'danger' };
    return { label: '异常', tone: 'danger' };
  }

  function mcpDeriveId(url, name) {
    const match = /^https?:\/\/([^/:]+)(?::(\d+))?/i.exec(String(url || '').trim());
    if (match) {
      const rawHost = match[1].toLowerCase();
      const host = rawHost === 'localhost' || rawHost === '127.0.0.1' ? 'local' : rawHost.replace(/[^a-z0-9.-]/g, '');
      if (match[2]) return `${host === 'local' ? 'mcp-local' : `mcp-${host}`}-${match[2]}`.slice(0, 64);
      if (host) return `mcp-${host}`.slice(0, 64);
    }
    const slug = String(name || 'mcp')
      .toLowerCase()
      .replace(/[^a-z0-9._-]+/g, '-')
      .replace(/^[^a-z0-9]+|-+$/g, '')
      .slice(0, 48);
    return slug || `mcp-${String(Date.now()).slice(-4)}`;
  }

  function mcpTermKey() {
    return state.mcpIsNew ? '__new__' : (state.mcpActiveId || '__none__');
  }

  function mcpDefaultTerminal(server, draft) {
    const targetUrl = String(draft?.url || server?.url || '').trim();
    if (state.mcpIsNew) {
      return `$ mcp-cli ping --url ${targetUrl || 'http://127.0.0.1:5210'}\n# 新建服务已就绪，请填写 Endpoint 后点击「探活 & 抓取 Schema」或「保存配置 & 首次握手」。`;
    }
    if (!server) {
      return '$ 暂无已选中的 MCP 服务\n# 请在左侧选择服务，或点击「接入新服务」声明新的 MCP 节点。';
    }
    const ownTools = state.mcpTools.filter((tool) => String(tool.serverId || '') === String(server.id || ''));
    const toolCount = Number(server.toolCount) || ownTools.length;
    const raw = String(server.state || '').toLowerCase();
    const lines = [`$ mcp-cli ping --url ${targetUrl || server.id}`];
    if (raw === 'connected' && toolCount > 0) {
      const names = ownTools.slice(0, 8).map((tool) => tool.name).filter(Boolean);
      const preview = names.length ? `：${names.join(', ')}${toolCount > names.length ? ` 等共 ${toolCount} 个` : ''}` : '';
      lines.push(`# 就绪：运行正常 · 已缓存 ${toolCount} 个工具${preview}。`);
    } else if (raw === 'disabled') {
      lines.push('# 当前已停用：点击右上角「启用服务」或下方「保存配置 & 重启服务」重新握手。');
    } else if (server.lastError) {
      lines.push(`# 最近状态：${server.lastError}`);
    }
    lines.push('# 点击「探活 & 抓取 Schema」发起 initialize + tools/list，原始 JSON 会打印在这里。');
    return lines.join('\n');
  }

  function mcpPrettyJson(value) {
    if (value === undefined || value === null) return '# (empty)';
    try {
      return JSON.stringify(value, null, 2);
    } catch (_) {
      return String(value);
    }
  }

  function mcpServerListHTML() {
    const query = String(state.mcpSearch || '').trim().toLowerCase();
    const filtered = state.mcpServers.filter((server) => {
      if (!query) return true;
      return [server.name, server.id, server.url].some((field) => String(field || '').toLowerCase().includes(query));
    });
    if (!filtered.length) {
      return `<div class="mcp-list-empty">${state.mcpServers.length ? '未找到匹配的 MCP 服务' : '暂无已声明的 MCP 服务，点击右上角「接入新服务」添加。'}</div>`;
    }
    return filtered.map((server) => {
      const id = String(server.id || '');
      const active = !state.mcpIsNew && id === state.mcpActiveId;
      const meta = mcpStateMeta(server);
      const ownCount = Number(server.toolCount) || state.mcpTools.filter((t) => String(t.serverId || '') === id).length;
      const maxConc = Number(server.maxConcurrency ?? server.concurrency?.maxConcurrency ?? 4);
      const activeCalls = Number(server.activeCalls || 0);
      const queuedCalls = Number(server.queuedCalls || 0);
      const concHint = activeCalls > 0 || queuedCalls > 0 ? ` · 运行 ${activeCalls}/${maxConc}（排队 ${queuedCalls}）` : ` · 并发≤${maxConc}`;
      const statusSuffix = (meta.tone === 'ok' && ownCount > 0 ? ` · ${ownCount} 工具` : '') + concHint;
      return `<button type="button" class="mcp-srv-item ${active ? 'active' : ''}" data-action="mcp-select" data-id="${esc(id)}">
        <div class="mcp-srv-row">
          <span class="mcp-srv-name">${esc(server.name || id)}</span>
          ${server.builtin ? '<span class="mcp-srv-tag">内置</span>' : ''}
        </div>
        <div class="mcp-srv-status is-${meta.tone}">● ${esc(meta.label)}${esc(statusSuffix)}</div>
        <div class="mcp-srv-url" title="${esc(server.url || '')}">${esc(server.url || '未配置 Endpoint')}</div>
      </button>`;
    }).join('');
  }

  function mcpHeadersHTML(headers) {
    if (!headers || !headers.length) {
      return '暂无自定义请求头。企业网关的租户 / 路由头可在这里追加。';
    }
    return headers.map((header, idx) => `<div class="mcp-hdr-row" data-hdr-row="${idx}">
      <input type="text" class="mcp-hdr-input" data-hdr-idx="${idx}" data-hdr-field="key" value="${esc(header.key)}" placeholder="Header Key，如 X-Tenant-Id" autocomplete="off" spellcheck="false">
      <input type="text" class="mcp-hdr-input" data-hdr-idx="${idx}" data-hdr-field="value" value="${esc(header.value)}" placeholder="${header.existing ? '已配置，留空沿用旧值' : 'Header Value'}" autocomplete="off" spellcheck="false">
      <button type="button" class="mcp-hdr-del" data-action="mcp-del-header" data-idx="${idx}" title="移除 Header" aria-label="移除 Header">${icon('x')}</button>
    </div>`).join('');
  }

  function mcpAuthHintText(authType) {
    if (authType === 'bearer') return '将在请求头中自动附加 Authorization: Bearer <Token>';
    if (authType === 'hmac') return '将使用 HMAC-SHA256 对请求体进行签名校验（需填写 Key ID 与 Secret）。';
    return '免签模式：不发送任何鉴权头。需要租户 / 路由头时，在下方「自定义 Header」中追加。';
  }

  function mcpAuthFieldsHTML(draft, server) {
    const hasSecret = !!server?.hasAuthSecret;
    if (draft.authType === 'bearer') {
      return `<input id="mcpAuthSecret" type="password" class="mcp-input mono" value="${esc(draft.authSecret)}" placeholder="${hasSecret ? '已配置 Token，留空沿用已保存值' : '输入 Bearer Token...'}" autocomplete="new-password" spellcheck="false">`;
    }
    if (draft.authType === 'hmac') {
      return `<div class="mcp-grid2">
        <div class="mcp-field">
          <label for="mcpAuthKeyId">Key ID</label>
          <input id="mcpAuthKeyId" type="text" class="mcp-input mono" value="${esc(draft.authKeyId)}" placeholder="例如：wizstar-local" autocomplete="off" spellcheck="false">
        </div>
        <div class="mcp-field">
          <label for="mcpAuthSecret">HMAC Secret</label>
          <input id="mcpAuthSecret" type="password" class="mcp-input mono" value="${esc(draft.authSecret)}" placeholder="${hasSecret ? '已配置 Secret，留空沿用已保存值' : '输入 HMAC Secret...'}" autocomplete="new-password" spellcheck="false">
        </div>
      </div>`;
    }
    return '';
  }

  function mcpConfigPanelHTML() {
    const isNew = state.mcpIsNew;
    const server = mcpCurrentServer();
    if (!isNew && !server) {
      return `<section class="mcp-cfg-card mcp-cfg-empty">
        ${icon('cloud')}
        <h3>选择一个 MCP 服务</h3>
        <p>从左侧列表选择已声明的服务节点，或点击「接入新服务」新增外部 MCP 网关。</p>
        <button type="button" class="mcp-add-btn" data-action="mcp-add">${icon('plus')}<span>接入新服务</span></button>
      </section>`;
    }
    const draft = state.mcpDraft || (isNew ? mcpBlankDraft() : mcpDraftFromServer(server));
    const meta = mcpStateMeta(server);
    const builtin = !!server?.builtin;
    const disabled = !!(server && String(server.state || '').toLowerCase() === 'disabled');
    const busy = state.mcpBusy;
    const legacyHeaderAuth = !isNew && String(server?.authType || '').toLowerCase() === 'header';
    const terminalText = state.mcpTerminals[mcpTermKey()] || mcpDefaultTerminal(server, draft);
    const idBadge = isNew ? (draft.id.trim() || 'new-server') : server.id;
    const noteText = builtin
      ? '内置服务：可改配置 / 可停用，不可删除'
      : isNew
        ? '新接入服务：保存后写入清单并自动握手'
        : '自定义服务：可随时修改或删除';

    return `<section class="mcp-cfg-card" id="mcpConfigPanel">
      <div class="mcp-cfg-head">
        <div class="mcp-cfg-title-group">
          ${icon('sun', 'mcp-cfg-icon')}
          <span class="mcp-cfg-title">全局 MCP 配置</span>
          <span id="mcpCfgIdBadge" class="mcp-cfg-id">${esc(idBadge)}</span>
        </div>
        <div class="mcp-cfg-badges">
          <span class="mcp-status-pill is-${meta.tone}">● ${esc(meta.label)}</span>
          ${!isNew ? `<span class="ag-meta-pill" title="跨 Agent 实时并发与冷却遥测">活跃 ${Number(server?.activeCalls || 0)}/${Number(server?.maxConcurrency ?? server?.concurrency?.maxConcurrency ?? 4)} · 排队 ${Number(server?.queuedCalls || 0)} · 冷却 ${Number(server?.minIntervalMs ?? server?.concurrency?.minIntervalMs ?? 0)}ms</span>` : ''}
          ${builtin ? '<span class="mcp-builtin-pill">内置服务</span>' : ''}
          ${!isNew ? `<button type="button" class="mcp-power-btn" data-action="mcp-toggle-enable" ${busy ? 'disabled' : ''}>
            ${busy === 'toggle' ? '<span class="spinner"></span>' : icon('power')}
            <span>${disabled ? '启用服务' : '停用服务'}</span>
          </button>` : ''}
        </div>
      </div>

      ${!isNew && server?.lastError && String(server.state || '').toLowerCase() !== 'connected'
        ? `<div class="mcp-alert">${esc(server.lastError)}</div>`
        : ''}

      <div class="mcp-sec">
        <div class="mcp-sec-title">基本配置 (Basic Configuration)</div>
        <div class="mcp-grid2">
          <div class="mcp-field">
            <label for="mcpCfgName">服务名称 (Name)</label>
            <input id="mcpCfgName" type="text" class="mcp-input" value="${esc(draft.name)}" placeholder="例如：抖店罗盘选品（本地）" autocomplete="off">
          </div>
          <div class="mcp-field">
            <label for="mcpCfgServerId">服务 ID (Server ID)</label>
            <input id="mcpCfgServerId" type="text" class="mcp-input mono ${isNew ? '' : 'readonly'}" value="${esc(isNew ? draft.id : server.id)}" placeholder="${isNew ? '留空按 URL 自动生成' : ''}" ${isNew ? '' : 'readonly'} autocomplete="off" spellcheck="false">
          </div>
        </div>
        <div class="mcp-field">
          <label for="mcpCfgUrl">服务 URL (Endpoint)</label>
          <div class="mcp-url-row">
            <input id="mcpCfgUrl" type="text" class="mcp-input mono" value="${esc(draft.url)}" placeholder="http://127.0.0.1:5206" autocomplete="off" spellcheck="false">
            <button type="button" class="mcp-ping-btn" data-action="mcp-ping" ${busy ? 'disabled' : ''}>
              ${busy === 'ping' ? '<span class="spinner"></span><span>探活中…</span>' : `${icon('wifi')}<span>探活 &amp; 连接</span>`}
            </button>
          </div>
        </div>
      </div>

      <div class="mcp-sec">
        <div class="mcp-sec-title">鉴权方式 (Auth Settings)</div>
        <div class="mcp-radio-group">
          ${[['none', '免鉴权 None'], ['bearer', 'Bearer Token'], ['hmac', 'HMAC 签名']].map(([val, label]) => `<label class="mcp-radio">
            <input type="radio" name="mcp-auth-mode" value="${val}"${draft.authType === val ? ' checked' : ''}>
            <span>${label}</span>
          </label>`).join('')}
        </div>
        <div id="mcpAuthHint" class="mcp-auth-hint">${esc(mcpAuthHintText(draft.authType))}</div>
        ${legacyHeaderAuth ? '<div class="mcp-auth-hint is-warn">当前服务使用旧版 Header 鉴权；保存后将按所选模式更新，建议改用 Bearer 或下方自定义 Header。</div>' : ''}
        <div id="mcpAuthFields">${mcpAuthFieldsHTML(draft, server)}</div>
      </div>

      <div class="mcp-sec">
        <div class="mcp-sec-head">
          <span class="mcp-sec-title">自定义 Header (Custom Headers)</span>
          <button type="button" class="mcp-link-btn" data-action="mcp-add-header">+ 添加 Header</button>
        </div>
        <div id="mcpHeadersContainer" class="mcp-hdr-box">${mcpHeadersHTML(draft.headers)}</div>
      </div>

      <div class="mcp-sec">
        <div class="mcp-sec-title">跨 Agent 并发与冷却门控 (Multi-Agent Concurrency)</div>
        <div class="mcp-grid2">
          <div class="mcp-field">
            <label for="mcpCfgMaxConc">最大并发数 (1–64，浏览类建议 1)</label>
            <input id="mcpCfgMaxConc" type="number" min="1" max="64" class="mcp-input" value="${Number(draft.maxConcurrency ?? 4)}">
          </div>
          <div class="mcp-field">
            <label for="mcpCfgMinInterval">最小冷却间隔 (ms, 0–60000)</label>
            <input id="mcpCfgMinInterval" type="number" min="0" max="60000" step="50" class="mcp-input" value="${Number(draft.minIntervalMs ?? 0)}">
          </div>
          <div class="mcp-field">
            <label for="mcpCfgQueueTimeout">排队超时 (ms)</label>
            <input id="mcpCfgQueueTimeout" type="number" min="1000" max="300000" step="500" class="mcp-input" value="${Number(draft.queueTimeoutMs ?? 30000)}">
          </div>
          <div class="mcp-field">
            <label for="mcpCfgMaxQueue">最大排队深度</label>
            <input id="mcpCfgMaxQueue" type="number" min="1" max="500" class="mcp-input" value="${Number(draft.maxQueueDepth ?? 32)}">
          </div>
        </div>
      </div>

      ${!isNew ? `<div class="mcp-sec">
        <div class="mcp-sec-head">
          <span class="mcp-sec-title">多 Agent 共享授权 (${esc(server.id)})</span>
          <button type="button" class="mcp-link-btn" data-action="mcp-load-agents" data-id="${esc(server.id)}">${state.mcpAgentsLoading?.[server.id] ? '加载中…' : '刷新授权名单'}</button>
        </div>
        <div id="mcpServerAgentsBox">${mcpServerAgentsHTML(server.id)}</div>
      </div>` : ''}

      <div class="mcp-sec">
        <div class="mcp-sec-head">
          <span class="mcp-sec-title">在线调试终端 (Terminal)</span>
          <button type="button" class="mcp-schema-btn" data-action="mcp-schema" ${busy ? 'disabled' : ''}>
            ${busy === 'schema' ? '<span class="spinner"></span><span>抓取中…</span>' : `${icon('play')}<span>探活 &amp; 抓取 Schema</span>`}
          </button>
        </div>
        <pre id="mcpTerminalOutput" class="mcp-term">${esc(terminalText)}</pre>
      </div>

      <div class="mcp-cfg-foot">
        <div class="mcp-foot-left">
          <button type="button" class="mcp-del-btn" data-action="mcp-delete" ${isNew || builtin || busy ? 'disabled' : ''}>
            ${icon('trash')}<span>删除服务</span>
          </button>
          <span class="mcp-foot-note">${esc(noteText)}</span>
        </div>
        <button type="button" class="mcp-save-btn" data-action="mcp-save-restart" ${busy ? 'disabled' : ''}>
          ${busy === 'save' ? '<span class="spinner"></span><span>保存中…</span>' : esc(isNew ? '保存配置 & 首次握手' : '保存配置 & 重启服务')}
        </button>
      </div>
    </section>`;
  }

  function mcpHTML() {
    if (state.mcpLoading && !state.mcpLoaded) {
      return `<section class="config-card"><div class="empty-line"><span class="spinner"></span>正在读取 Wizstar.Api /api/mcp/servers…</div></section>`;
    }
    if (state.mcpError && !state.mcpLoaded) {
      return `<section class="config-card"><div class="empty-line">${esc(state.mcpError)}</div><div class="model-add"><button type="button" class="btn primary" data-action="reload-mcp">重试</button></div></section>`;
    }
    return `${state.mcpError ? `<div class="mcp-alert" style="margin-bottom:12px">${esc(state.mcpError)}</div>` : ''}
    <div class="mcp-gw-grid">
      <aside class="mcp-side-card">
        <div class="mcp-side-head">
          <div class="mcp-side-title">全局 MCP 服务</div>
          <div class="mcp-side-actions">
            <button type="button" class="mcp-icon-btn" data-action="reconcile-mcp" title="重新对账并刷新状态" aria-label="重新对账并刷新状态" ${state.mcpBusy || state.mcpLoading ? 'disabled' : ''}>${icon('refresh')}</button>
            <button type="button" class="mcp-add-btn" data-action="mcp-add">${icon('plus')}<span>接入新服务</span></button>
          </div>
        </div>
        <div class="mcp-search-wrap">
          ${icon('search', 'mcp-search-icon')}
          <input id="mcpSearchInput" type="text" class="mcp-search-input" value="${esc(state.mcpSearch)}" placeholder="搜索服务..." autocomplete="off">
        </div>
        <div id="mcpServerList" class="mcp-srv-list">${mcpServerListHTML()}</div>
      </aside>
      ${mcpConfigPanelHTML()}
    </div>`;
  }

  const ROLE_LABELS = {
    admin: '管理员',
    operator: '操作员',
    viewer: '只读',
  };

  function userRoleLabel(role) {
    const key = String(role || 'operator').toLowerCase();
    return ROLE_LABELS[key] || role || '操作员';
  }

  function isSelfUser(user) {
    if (!user || !state.user) return false;
    if (state.user.id != null && user.id != null && Number(state.user.id) === Number(user.id)) return true;
    const acc = String(state.user.account || '').trim().toLowerCase();
    return !!acc && String(user.username || '').trim().toLowerCase() === acc;
  }

  function fmtUserTime(value, withTime = true) {
    if (!value) return '—';
    const dt = new Date(value);
    if (Number.isNaN(dt.getTime())) return String(value);
    const pad = (n) => String(n).padStart(2, '0');
    const datePart = `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())}`;
    if (!withTime) return datePart;
    return `${datePart} ${pad(dt.getHours())}:${pad(dt.getMinutes())}`;
  }

  function usersTableHTML() {
    const query = String(state.userSearch || '').trim().toLowerCase();
    const roleFilter = String(state.userRoleFilter || 'all').toLowerCase();
    const filtered = state.users.filter((user) => {
      const role = String(user.role || 'operator').toLowerCase();
      if (roleFilter !== 'all' && role !== roleFilter) return false;
      if (!query) return true;
      return [user.username, user.displayName, userRoleLabel(role)].some((v) => String(v || '').toLowerCase().includes(query));
    });
    if (!filtered.length) {
      return `<div class="empty-line">${state.users.length ? '没有匹配的账号，请调整搜索或角色筛选条件。' : '暂无系统账号，点击右上角「新增用户」创建。'}</div>`;
    }
    return `<div class="users-table-wrap">
      <table class="users-table">
        <thead>
          <tr>
            <th>用户</th>
            <th>角色</th>
            <th>状态</th>
            <th>最近登录</th>
            <th>创建时间</th>
            <th class="col-actions">操作</th>
          </tr>
        </thead>
        <tbody>
          ${filtered.map((user) => {
            const role = String(user.role || 'operator').toLowerCase();
            const self = isSelfUser(user);
            const busy = state.userBusyId === user.id;
            const active = !!user.isActive;
            const initial = esc((user.displayName || user.username || 'U').slice(0, 1).toUpperCase());
            return `<tr>
              <td>
                <div class="user-cell">
                  ${user.avatar ? `<img class="user-avatar-img" src="${esc(user.avatar)}" alt="${esc(user.displayName || user.username)}">` : `<span class="user-avatar">${initial}</span>`}
                  <div class="user-meta">
                    <div class="user-name-row">
                      <b>${esc(user.displayName || user.username)}</b>
                      ${self ? '<span class="user-tag self">当前登录</span>' : ''}
                      ${user.isBuiltin ? '<span class="user-tag builtin">内置</span>' : ''}
                    </div>
                    <span class="user-username">@${esc(user.username)}</span>
                  </div>
                </div>
              </td>
              <td><span class="role-pill is-${esc(role)}">${esc(userRoleLabel(role))}</span></td>
              <td><span class="user-status ${active ? 'is-active' : 'is-disabled'}">● ${active ? '启用' : '已停用'}</span></td>
              <td class="user-time">${esc(fmtUserTime(user.lastLoginAt, true))}</td>
              <td class="user-time">${esc(fmtUserTime(user.createdAt, false))}</td>
              <td class="col-actions">
                <div class="user-actions">
                  <button type="button" class="user-act-btn" data-action="edit-user" data-id="${esc(user.id)}" ${busy ? 'disabled' : ''}>${icon('edit')}<span>编辑</span></button>
                  <button type="button" class="user-act-btn" data-action="toggle-user" data-id="${esc(user.id)}" ${self || busy ? 'disabled' : ''} title="${self ? '不能停用当前登录账号' : (active ? '停用账号' : '启用账号')}">${active ? '停用' : '启用'}</button>
                  <button type="button" class="user-act-btn danger" data-action="delete-user" data-id="${esc(user.id)}" ${user.isBuiltin || self || busy ? 'disabled' : ''} title="${user.isBuiltin ? '默认管理员不可删除' : (self ? '不能删除当前登录账号' : '删除账号')}">${icon('trash')}</button>
                </div>
              </td>
            </tr>`;
          }).join('')}
        </tbody>
      </table>
    </div>`;
  }

  function usersHTML() {
    if (state.usersLoading && !state.usersLoaded) {
      return `<section class="config-card"><div class="empty-line"><span class="spinner"></span>正在读取 Wizstar.Api /api/users…</div></section>`;
    }
    if (state.usersError && !state.usersLoaded) {
      return `<section class="config-card"><div class="empty-line">${esc(state.usersError)}</div><div class="model-add"><button type="button" class="btn primary" data-action="reload-users">重试</button></div></section>`;
    }
    const activeCount = state.users.filter((u) => u.isActive).length;
    return `<section class="config-card users-card">
      <header class="users-head">
        <div>
          <h2>系统用户</h2>
          <p class="card-note">管理系统登录账号、角色权限与启停状态（共 ${state.users.length} 位用户 · ${activeCount} 位启用）</p>
        </div>
        <div class="users-toolbar">
          <div class="users-search-wrap">
            ${icon('search', 'users-search-icon')}
            <input id="userSearchInput" type="text" class="users-search-input" value="${esc(state.userSearch)}" placeholder="搜索账号或姓名…" autocomplete="off">
          </div>
          <select id="userRoleFilter" class="mini-select" aria-label="按角色筛选">
            <option value="all"${state.userRoleFilter === 'all' ? ' selected' : ''}>全部角色</option>
            <option value="admin"${state.userRoleFilter === 'admin' ? ' selected' : ''}>管理员</option>
            <option value="operator"${state.userRoleFilter === 'operator' ? ' selected' : ''}>操作员</option>
            <option value="viewer"${state.userRoleFilter === 'viewer' ? ' selected' : ''}>只读</option>
          </select>
          <button type="button" class="btn small" data-action="reload-users" ${state.usersLoading ? 'disabled' : ''}>${state.usersLoading ? '<span class="spinner"></span>刷新中' : `${icon('refresh')}<span>刷新</span>`}</button>
          <button type="button" class="btn primary small" data-action="add-user">${icon('plus')}<span>新增用户</span></button>
        </div>
      </header>
      ${state.usersError ? `<div class="mcp-alert" style="margin-bottom:12px">${esc(state.usersError)}</div>` : ''}
      <div id="usersTableWrap">${usersTableHTML()}</div>
    </section>`;
  }

  function otherLlmRoutingHTML() {
    if (state.llmLoading && !state.llm) {
      return `<section class="config-card full"><div class="empty-line"><span class="spinner"></span>正在读取默认模型与 Agent 模型分派…</div></section>`;
    }
    if (state.llmError && !state.llm) {
      return `<section class="config-card full">
        <header class="card-head"><h2>默认模型与 Agent 分派</h2><button type="button" class="btn small primary" data-action="reload-llm">重试</button></header>
        <div class="empty-line">${esc(state.llmError)}</div>
      </section>`;
    }
    const defaultModel = state.llm?.defaultModel || '';
    const options = state.llm?.modelOptions || [];
    const bindings = state.llm?.bindings || [];
    const chatMode = state.llm?.chatMode || '';
    const offlineReason = state.llm?.chatOfflineReason || '';
    return `<section class="config-card full">
        <header class="card-head"><h2>默认模型</h2><span class="card-note">/api/llm/test 与未绑定 Agent 使用</span></header>
        <div class="setting-row">
          <div><b>全局默认模型</b><span>推理通道：${esc(chatMode || '—')}${offlineReason ? ` · ${esc(offlineReason)}` : ''}</span></div>
          <select class="mini-select" id="defaultModel" ${options.length ? '' : 'disabled'}>
            ${options.map((id) => `<option value="${esc(id)}"${id === defaultModel ? ' selected' : ''}>${esc(id)}</option>`).join('') || '<option>未配置模型</option>'}
          </select>
        </div>
      </section>
      <section class="config-card full">
        <header class="card-head"><h2>Agent 模型分派</h2><span class="card-note">PUT /api/llm/bindings</span></header>
        ${bindings.length ? bindings.map((binding) => `<div class="setting-row">
          <div><b>${esc(binding.label || binding.agentId)}</b><span>${esc(binding.agentId)}</span></div>
          <select class="mini-select binding-select" data-agent="${esc(binding.agentId)}">
            ${[...new Set([binding.model, ...options].filter(Boolean))].map((id) => `<option value="${esc(id)}"${id === (binding.model || defaultModel) ? ' selected' : ''}>${esc(id)}</option>`).join('')}
          </select>
        </div>`).join('') : '<div class="empty-line">Wizstar.Api 未返回 Agent 分派信息。</div>'}
      </section>`;
  }

  function otherHTML() {
    const other = state.settings.other;
    return `<div class="other-grid">
      ${otherLlmRoutingHTML()}
      <section class="config-card">
        <header class="card-head"><h2>启动与外观</h2></header>
        <div class="setting-row">
          <div><b>登录后打开</b><span>下次登录进入的页面。</span></div>
          <select class="mini-select" id="startPage">
            <option value="settings"${other.startPage === 'settings' ? ' selected' : ''}>系统设置</option>
            <option value="commander"${other.startPage === 'commander' ? ' selected' : ''}>指挥官控制台</option>
          </select>
        </div>
        <div class="setting-row">
          <div><b>护眼模式</b><span>轻微降低亮度与蓝光，适合长时间盯盘。</span></div>
          <button type="button" class="switch ${other.eyeCare ? 'on' : ''}" data-action="toggle-setting" data-scope="other" data-key="eyeCare" aria-label="护眼模式"></button>
        </div>
      </section>
      <section class="config-card">
        <header class="card-head"><h2>更新与日志</h2></header>
        <div class="setting-row">
          <div><b>自动检查更新</b><span>启动时检查 Electron 客户端版本。</span></div>
          <button type="button" class="switch ${other.autoUpdate ? 'on' : ''}" data-action="toggle-setting" data-scope="other" data-key="autoUpdate" aria-label="自动检查更新"></button>
        </div>
        <div class="setting-row">
          <div><b>日志级别</b><span>写入本机日志的详细程度。</span></div>
          <select class="mini-select" id="logLevel">
            ${['info', 'debug', 'warn'].map((level) => `<option value="${level}"${other.logLevel === level ? ' selected' : ''}>${level}</option>`).join('')}
          </select>
        </div>
      </section>
      <section class="config-card">
        <header class="card-head"><h2>数据与本机</h2></header>
        <div class="setting-row">
          <div><b>数据目录</b><span class="mono-path">${esc(state.dataDir || '用户数据目录')}</span></div>
          <button type="button" class="btn small" data-action="open-data">${icon('folder')}打开</button>
        </div>
        <div class="setting-row">
          <div><b>客户端版本</b><span>Electron 桌面端。</span></div>
          <span class="version-pill" id="appVersion">v2.6.0-electron</span>
        </div>
      </section>
    </div>`;
  }

  /* ---------------- commander drawer ---------------- */
  function renderDrawer() {
    if (window.AgentsUI) {
      window.AgentsUI.renderChatDrawer();
      return;
    }
    const root = $('#drawerRoot');
    if (root) root.innerHTML = '';
  }

  function openCommander(agentKey = 'commander') {
    if (window.AgentsUI) {
      window.AgentsUI.openChatDrawer(agentKey || 'commander');
      return;
    }
    state.agentDetail = null;
    state.drawer = true;
    renderDrawer();
  }
  function closeCommander() {
    state.drawer = false;
    state.agentDetail = null;
    renderDrawer();
  }

  function dispatchCommander(text, agentKey = 'commander') {
    const value = String(text || '').trim();
    if (!value) return;
    if (window.AgentsUI) {
      window.AgentsUI.openChatDrawer(agentKey || 'commander', value);
      return;
    }
    state.agentDetail = null;
    state.drawer = true;
    renderDrawer();
  }

  /* ---------------- modal ---------------- */
  function renderModal() {
    const root = $('#modalRoot');
    if (!root) return;
    if (!state.modal) {
      root.innerHTML = '';
      return;
    }
    if (window.AgentsUI?.renderModal?.()) {
      return;
    }
    if (window.CommanderUI?.renderModal?.()) {
      return;
    }
    if (window.SourcingUI?.renderModal?.()) {
      return;
    }
    if (window.StoresUI?.renderModal?.()) {
      return;
    }
    if (window.StudioUI?.renderModal?.()) {
      return;
    }
    if (window.ListingUI?.renderModal?.()) {
      return;
    }
    if (state.modal.type === 'provider') {
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal" data-stop role="dialog" aria-modal="true" aria-labelledby="modalTitle">
          <header class="modal-head"><div class="eyebrow">供应商</div><h2 id="modalTitle">添加服务商</h2></header>
          <form id="providerForm">
            <div class="modal-body">
              <div class="field"><label for="providerName">显示名称</label><input class="text-input" id="providerName" placeholder="例如：Moonshot" autofocus></div>
              <div class="field"><label for="providerBase">API Base URL</label><input class="text-input" id="providerBase" placeholder="https://api.example.com/v1"></div>
              <div class="field"><label for="providerKey">API Key</label><input class="text-input" id="providerKey" type="password" placeholder="sk-..."></div>
              <div class="field"><label for="providerModel">首个模型 ID</label><input class="text-input" id="providerModel" placeholder="例如：moonshot-v1-8k"></div>
            </div>
            <footer class="modal-foot"><button type="button" class="btn ghost" data-action="close-modal">取消</button><button type="submit" class="btn primary">添加服务商</button></footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => $('#providerName')?.focus());
    } else if (state.modal.type === 'user') {
      const isEdit = state.modal.mode === 'edit';
      const u = state.modal.user || {};
      const role = String(u.role || 'operator').toLowerCase();
      const isBuiltin = !!u.isBuiltin;
      const isSelf = isEdit && isSelfUser(u);
      const active = isEdit ? !!u.isActive : true;
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal" data-stop role="dialog" aria-modal="true" aria-labelledby="userModalTitle">
          <header class="modal-head">
            <div class="eyebrow">系统用户</div>
            <h2 id="userModalTitle">${isEdit ? `编辑用户 · ${esc(u.username)}` : '新增系统用户'}</h2>
          </header>
          <form id="userForm">
            <div class="modal-body">
              <div class="field">
                <label for="userUsername">登录账号</label>
                <input class="text-input ${isEdit ? 'readonly' : ''}" id="userUsername" value="${esc(u.username || '')}" placeholder="2-64 位字母、数字或 ._@-" ${isEdit ? 'readonly' : 'autofocus'} autocomplete="off" spellcheck="false">
              </div>
              <div class="field">
                <label for="userDisplayName">显示名称</label>
                <input class="text-input" id="userDisplayName" value="${esc(u.displayName || '')}" placeholder="例如：运营专员张三" autocomplete="off">
              </div>
              <div class="field">
                <label for="userPassword">${isEdit ? '重置密码（可选）' : '登录密码'}</label>
                <input class="text-input" id="userPassword" type="password" value="" placeholder="${isEdit ? '留空保持原密码不变（至少 6 位）' : '至少 6 位密码'}" autocomplete="new-password">
              </div>
              <div class="field">
                <label for="userRole">角色权限</label>
                <select class="text-input" id="userRole" ${isBuiltin ? 'disabled' : ''}>
                  <option value="admin"${role === 'admin' ? ' selected' : ''}>管理员 (admin)</option>
                  <option value="operator"${role === 'operator' ? ' selected' : ''}>操作员 (operator)</option>
                  <option value="viewer"${role === 'viewer' ? ' selected' : ''}>只读 (viewer)</option>
                </select>
                ${isBuiltin ? '<div class="card-note" style="margin-top:4px">默认管理员账号 admin 角色锁定为管理员。</div>' : ''}
              </div>
              <div class="field">
                <label class="modal-check ${isSelf ? 'is-disabled' : ''}">
                  <input type="checkbox" id="userActive" ${active ? 'checked' : ''} ${isSelf ? 'disabled' : ''}>
                  <span>启用该账号${isSelf ? '（当前登录账号不可停用）' : ''}</span>
                </label>
              </div>
            </div>
            <footer class="modal-foot">
              <button type="button" class="btn ghost" data-action="close-modal" ${state.userSubmitting ? 'disabled' : ''}>取消</button>
              <button type="submit" class="btn primary" ${state.userSubmitting ? 'disabled' : ''}>${state.userSubmitting ? '<span class="spinner"></span>保存中…' : (isEdit ? '保存修改' : '创建用户')}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => (isEdit ? $('#userDisplayName') : $('#userUsername'))?.focus());
    } else if (state.modal.type === 'admin-profile') {
      const previewSrc = state.modal.pendingAvatar || userAvatarSrc(state.user);
      const displayName = state.user?.name || state.user?.account || 'admin';
      root.innerHTML = `<div class="modal-backdrop" data-action="backdrop-close">
        <div class="modal admin-modal" data-stop role="dialog" aria-modal="true" aria-labelledby="adminModalTitle">
          <header class="admin-modal-head">
            <div class="admin-modal-title">${icon('gear')}<span id="adminModalTitle">管理员设置</span></div>
            <button type="button" class="icon-btn" data-action="close-modal" aria-label="关闭">${icon('x')}</button>
          </header>
          <form id="adminProfileForm">
            <div class="modal-body admin-modal-body">
              <div class="admin-avatar-row">
                <div class="admin-avatar-info">
                  <img id="adminAvatarPreview" class="admin-avatar-preview" src="${esc(previewSrc)}" alt="头像预览">
                  <div>
                    <div class="admin-avatar-title">头像设置</div>
                    <div class="admin-avatar-hint">支持 JPG / PNG 本地图片</div>
                  </div>
                </div>
                <input type="file" id="adminAvatarFile" accept="image/jpeg,image/png,image/webp" hidden>
                <button type="button" class="btn small admin-upload-btn" data-action="pick-admin-avatar">更换头像</button>
              </div>
              <div class="field">
                <label for="adminDisplayName">管理员账号</label>
                <input class="text-input" id="adminDisplayName" value="${esc(displayName)}" placeholder="请输入显示名称" autocomplete="off">
              </div>
              <div class="field">
                <label for="adminNewPwd">新密码（留空则不修改）</label>
                <input class="text-input" id="adminNewPwd" type="password" value="" placeholder="输入新密码" autocomplete="new-password">
              </div>
              <div class="field">
                <label for="adminConfirmPwd">确认新密码</label>
                <input class="text-input" id="adminConfirmPwd" type="password" value="" placeholder="再次输入新密码" autocomplete="new-password">
              </div>
            </div>
            <footer class="modal-foot admin-modal-foot">
              <button type="button" class="btn small admin-cancel-btn" data-action="close-modal" ${state.userSubmitting ? 'disabled' : ''}>取消</button>
              <button type="submit" class="btn primary small" ${state.userSubmitting ? 'disabled' : ''}>${state.userSubmitting ? '<span class="spinner"></span>保存中…' : '保存设置'}</button>
            </footer>
          </form>
        </div>
      </div>`;
      requestAnimationFrame(() => $('#adminDisplayName')?.focus());
    }
  }

  async function addProvider(event) {
    event.preventDefault();
    const name = $('#providerName')?.value.trim();
    const baseUrl = $('#providerBase')?.value.trim();
    const apiKey = $('#providerKey')?.value.trim() || '';
    const model = $('#providerModel')?.value.trim();
    if (!name || !baseUrl) {
      toast('显示名称与 Base URL 必填', 'error');
      return;
    }
    if (!/^https?:\/\//i.test(baseUrl)) {
      toast('Base URL 必须是 http/https 地址', 'error');
      return;
    }
    const before = new Set(providerList().map((item) => item.code));
    const res = await apiRequest('POST', '/api/llm/providers', {
      name,
      baseUrl: baseUrl.replace(/\/+$/, ''),
      apiKey: apiKey || null,
      models: model ? [model] : [],
    });
    if (!res.ok) {
      toast(`添加失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || state.llm;
    state.llmLoaded = !!state.llm;
    const created = providerList().find((item) => !before.has(item.code)) || providerList().find((item) => item.name === name);
    if (created) state.activeProvider = created.code;
    state.modal = null;
    renderModal();
    renderSettingsBody();
    toast(`已添加 ${name}`);
  }

  /* ---------------- persistence ---------------- */
  function setSaveState(text) {
    const el = $('#saveState');
    if (el) {
      el.hidden = false;
      el.innerHTML = `${icon(text === '保存失败' ? 'x' : 'check')}${esc(text)}`;
    }
  }
  function scheduleSave() {
    setSaveState('保存中…');
    if (state.saveTimer) clearTimeout(state.saveTimer);
    state.saveTimer = setTimeout(persist, 500);
  }
  async function persist() {
    state.saveTimer = null;
    if (!window.desktop?.settingsSave) {
      setSaveState('已自动保存');
      return;
    }
    const result = await window.desktop.settingsSave({
      mcp: state.settings.mcp,
      other: state.settings.other,
    });
    setSaveState(result?.ok === false ? '保存失败' : '已自动保存');
    if (result?.ok === false) toast(result.error || '设置保存失败', 'error');
  }

  async function loadSettings() {
    let loaded = null;
    try {
      loaded = await window.desktop?.settingsLoad();
    } catch (_) {
      loaded = null;
    }
    state.settings = loaded || fallbackSettings();
    if (!state.settings.other) state.settings.other = fallbackSettings().other;
    if (!state.settings.mcp) state.settings.mcp = fallbackSettings().mcp;
    try {
      state.dataDir = (await window.desktop?.dataDir()) || '';
    } catch (_) {
      state.dataDir = '';
    }
    if (state.settings.other.eyeCare) document.body.classList.add('eye-care');
  }
  async function loadLlmSettings(force = false) {
    if (state.llmLoading) return;
    if (state.llmLoaded && !force) return;
    state.llmLoading = true;
    state.llmError = null;
    if (state.tab === 'llm' || state.tab === 'other') renderSettingsBody();
    const res = await apiRequest('GET', '/api/llm/settings');
    state.llmLoading = false;
    if (!res.ok) {
      state.llmError = res.error || '大模型配置读取失败';
      if (!state.llm) state.llmLoaded = false;
    } else {
      state.llm = res.data || null;
      state.llmLoaded = !!state.llm;
      if (!providerList().some((item) => item.code === state.activeProvider)) {
        state.activeProvider = providerList()[0]?.code || '';
      }
    }
    if (state.tab === 'llm' || state.tab === 'other') renderSettingsBody();
    if (state.view === 'agents') window.AgentsUI?.renderAgentsPage();
    else if (state.view === 'commander') {
      const m = $('#commanderAgentMatrix');
      if (m && window.AgentsUI) m.innerHTML = window.AgentsUI.renderCommanderMatrix();
      const hw = $('#heroComposerWrap');
      if (hw && window.AgentsUI?.renderHeroComposerHTML) hw.innerHTML = window.AgentsUI.renderHeroComposerHTML();
    }
    if (state.drawer) window.AgentsUI?.renderChatDrawer();
  }

  async function loadMcpSettings(force = false, opts = {}) {
    if (state.mcpLoading) return;
    if (state.mcpLoaded && !force) return;
    state.mcpLoading = true;
    state.mcpError = null;
    if (state.tab === 'mcp' && !opts.silent) renderSettingsBody();
    const [serversRes, toolsRes] = await Promise.all([
      apiRequest('GET', '/api/mcp/servers'),
      apiRequest('GET', '/api/mcp/tools'),
    ]);
    state.mcpLoading = false;
    if (!serversRes.ok) {
      state.mcpError = serversRes.error || 'MCP 清单读取失败';
      if (!state.mcpServers.length) state.mcpLoaded = false;
    } else {
      state.mcpServers = Array.isArray(serversRes.data) ? serversRes.data : [];
      state.mcpTools = toolsRes.ok && Array.isArray(toolsRes.data) ? toolsRes.data : [];
      state.mcpLoaded = true;
      if (!state.mcpIsNew) {
        const matched = state.mcpServers.find((item) => item.id === state.mcpActiveId) || state.mcpServers[0] || null;
        state.mcpActiveId = matched ? matched.id : '';
        if (!opts.keepDraft) {
          state.mcpDraft = matched ? mcpDraftFromServer(matched) : null;
        }
        if (matched && !state.mcpAgentsByServer[matched.id]) {
          loadMcpServerAgents(matched.id);
        }
      }
      if (!toolsRes.ok && !opts.silentToast) toast(`工具清单读取失败：${toolsRes.error || '未知错误'}`, 'error');
    }
    if (state.tab === 'mcp') renderSettingsBody();
    if (force && serversRes.ok && !opts.silentToast) toast('MCP 状态已刷新');
  }

  async function testLlm() {
    if (state.testLoading) return;
    state.testLoading = true;
    state.lastTest = { loading: true };
    renderSettingsBody();
    const res = await apiRequest('POST', '/api/llm/test', {});
    state.testLoading = false;
    if (!res.ok) {
      state.lastTest = { loading: false, ok: false, error: res.error };
    } else {
      const data = res.data || {};
      state.lastTest = {
        loading: false,
        ok: !!data.reachable,
        model: data.model || '',
        elapsedMs: data.elapsedMs,
        status: data.status,
        endpoint: data.endpoint,
        error: data.reason || '',
      };
    }
    if (state.tab === 'llm') renderSettingsBody();
    const ok = !!state.lastTest?.ok;
    toast(
      ok
        ? `连通性正常：${state.lastTest.model || '默认模型'}（${state.lastTest.elapsedMs || 0}ms）`
        : `连通性异常：${state.lastTest?.error || '未通过'}`,
      ok ? 'ok' : 'error',
    );
  }

  async function saveProvider() {
    const current = currentProvider();
    if (!current) return;
    const baseUrl = String($('#baseUrl')?.value || '').trim();
    const apiKey = String($('#apiKey')?.value || '').trim();
    if (!/^https?:\/\//i.test(baseUrl)) {
      toast('Base URL 必须是 http/https 绝对地址', 'error');
      return;
    }
    const body = { baseUrl };
    if (apiKey) body.apiKey = apiKey;
    const res = await apiRequest('PUT', `/api/llm/providers/${encodeURIComponent(current.code)}`, body);
    if (!res.ok) {
      toast(`保存失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || state.llm;
    state.llmLoaded = true;
    state.lastTest = null;
    const keyInput = $('#apiKey');
    if (keyInput) keyInput.value = '';
    renderSettingsBody();
    toast('供应商配置已保存');
  }

  async function toggleProvider() {
    const current = currentProvider();
    if (!current) return;
    const res = await apiRequest('PUT', `/api/llm/providers/${encodeURIComponent(current.code)}`, {
      enabled: !current.enabled,
    });
    if (!res.ok) {
      toast(`切换失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || state.llm;
    state.lastTest = null;
    renderSettingsBody();
    toast(`${current.name} 已${current.enabled ? '停用' : '启用'}`);
  }

  async function deleteProvider() {
    const current = currentProvider();
    if (!current || current.isSeed) return;
    if (!window.confirm(`删除供应商「${current.name}」及其模型？该操作不可恢复。`)) return;
    const res = await apiRequest('DELETE', `/api/llm/providers/${encodeURIComponent(current.code)}`);
    if (!res.ok) {
      toast(`删除失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || null;
    state.activeProvider = providerList()[0]?.code || '';
    state.llmLoaded = !!state.llm;
    renderSettingsBody();
    toast(`已删除供应商 ${current.name}`);
  }

  async function addModel() {
    const current = currentProvider();
    const input = $('#modelDraft');
    if (!current || !input) return;
    const value = input.value.trim();
    if (!value) {
      toast('请输入模型 ID', 'error');
      input.focus();
      return;
    }
    if ((current.models || []).some((model) => model.id === value)) {
      toast('这个模型已经在列表里', 'error');
      input.focus();
      return;
    }
    const res = await apiRequest('POST', `/api/llm/providers/${encodeURIComponent(current.code)}/models`, {
      modelId: value,
      displayName: null,
    });
    if (!res.ok) {
      toast(`添加失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || state.llm;
    input.value = '';
    renderSettingsBody();
    setTimeout(() => $('#modelDraft')?.focus(), 0);
    toast(`模型已添加：${value}`);
  }

  async function removeModel(model) {
    const current = currentProvider();
    if (!current || !model) return;
    const res = await apiRequest(
      'DELETE',
      `/api/llm/providers/${encodeURIComponent(current.code)}/models?modelId=${encodeURIComponent(model)}`,
    );
    if (!res.ok) {
      toast(`删除失败：${res.error}`, 'error');
      return;
    }
    state.llm = res.data || state.llm;
    renderSettingsBody();
    toast(`模型已删除：${model}`);
  }

  function mcpCollectDraft() {
    if (!state.mcpDraft) {
      state.mcpDraft = state.mcpIsNew ? mcpBlankDraft() : mcpDraftFromServer(mcpCurrentServer());
    }
    const draft = state.mcpDraft;
    const nameEl = $('#mcpCfgName');
    const idEl = $('#mcpCfgServerId');
    const urlEl = $('#mcpCfgUrl');
    const keyIdEl = $('#mcpAuthKeyId');
    const secretEl = $('#mcpAuthSecret');
    if (nameEl) draft.name = String(nameEl.value || '');
    if (idEl && state.mcpIsNew) draft.id = String(idEl.value || '');
    if (urlEl) draft.url = String(urlEl.value || '');
    if (keyIdEl) draft.authKeyId = String(keyIdEl.value || '');
    if (secretEl) draft.authSecret = String(secretEl.value || '');
    const rows = $$('#mcpHeadersContainer [data-hdr-row]');
    if (rows.length) {
      draft.headers = rows.map((row, idx) => ({
        key: String(row.querySelector('[data-hdr-field="key"]')?.value || ''),
        value: String(row.querySelector('[data-hdr-field="value"]')?.value || ''),
        existing: !!draft.headers?.[idx]?.existing,
      }));
    }
    const maxConcEl = $('#mcpCfgMaxConc');
    const minIntEl = $('#mcpCfgMinInterval');
    const qTimeEl = $('#mcpCfgQueueTimeout');
    const maxQEl = $('#mcpCfgMaxQueue');
    if (maxConcEl) draft.maxConcurrency = Number(maxConcEl.value || 4);
    if (minIntEl) draft.minIntervalMs = Number(minIntEl.value || 0);
    if (qTimeEl) draft.queueTimeoutMs = Number(qTimeEl.value || 30000);
    if (maxQEl) draft.maxQueueDepth = Number(maxQEl.value || 32);
    return draft;
  }

  function mcpBuildPayload({ probe = false } = {}) {
    const draft = mcpCollectDraft();
    const server = mcpCurrentServer();
    const isNew = state.mcpIsNew;
    const name = String(draft.name || '').trim();
    const url = String(draft.url || '').trim();
    if (!url) return { error: '请填写服务 URL (Endpoint)' };
    if (!/^https?:\/\/[^\s]+$/i.test(url)) return { error: '服务 URL 必须是合法的 http(s) 地址' };
    if (!probe && !name) return { error: '请填写服务名称 (Name)' };

    let id = isNew ? String(draft.id || '').trim().toLowerCase() : String(server?.id || '');
    if (isNew && !id) id = mcpDeriveId(url, name);
    if (!probe && !/^[a-z0-9][a-z0-9._-]{0,63}$/.test(id)) {
      return { error: '服务 ID 只允许小写字母 / 数字 / ._-，且以字母或数字开头' };
    }

    const authType = draft.authType === 'bearer' || draft.authType === 'hmac' ? draft.authType : 'none';
    const hasOldSecret = !isNew && !!server?.hasAuthSecret;
    const hasOldKeyId = !isNew && !!server?.authKeyId;
    const keyId = String(draft.authKeyId || '').trim();
    const secret = String(draft.authSecret || '');
    if (authType === 'bearer' && !secret.trim() && !hasOldSecret) {
      return { error: 'Bearer Token 模式需要填写 Token' };
    }
    if (authType === 'hmac') {
      if (!keyId && !hasOldKeyId) return { error: 'HMAC 签名模式需要填写 Key ID' };
      if (!secret.trim() && !hasOldSecret) return { error: 'HMAC 签名模式需要填写 Secret' };
    }

    const headers = {};
    (draft.headers || []).forEach((row) => {
      const key = String(row.key || '').trim();
      if (key) headers[key] = String(row.value || '');
    });

    const body = {
      name: name || String(server?.name || id || 'probe'),
      transport: 'http',
      url,
      autoStart: isNew ? true : server?.autoStart !== false,
      authType,
      headers,
      concurrency: {
        maxConcurrency: Math.max(1, Math.min(64, Number(draft.maxConcurrency ?? 4))),
        minIntervalMs: Math.max(0, Math.min(60000, Number(draft.minIntervalMs ?? 0))),
        queueTimeoutMs: Math.max(1000, Math.min(300000, Number(draft.queueTimeoutMs ?? 30000))),
        maxQueueDepth: Math.max(1, Math.min(500, Number(draft.maxQueueDepth ?? 32))),
      },
    };
    if (id) body.id = id;
    if (authType === 'bearer' && secret.trim()) {
      body.authSecret = secret;
    } else if (authType === 'hmac') {
      if (keyId) body.authKeyId = keyId;
      if (secret.trim()) body.authSecret = secret;
    }
    return { body, id, name: body.name };
  }

  function mcpSetTerminal(text, key = mcpTermKey()) {
    state.mcpTerminals[key] = text;
    const pre = $('#mcpTerminalOutput');
    if (pre && key === mcpTermKey()) {
      pre.textContent = text;
      pre.scrollTop = pre.scrollHeight;
    }
  }

  function mcpServerAgentsHTML(serverId) {
    const rows = state.mcpAgentsByServer?.[serverId];
    if (!rows) {
      return '<div class="mcp-auth-hint">正在读取哪些 Agent 可调用此 MCP 服务…</div>';
    }
    if (!rows.length) {
      return '<div class="mcp-auth-hint">暂无 Agent 名册记录。</div>';
    }
    return `<div class="mcp-agent-chips">
      ${rows.map((row) => {
        const active = row.mode === 'explicit' || row.mode === 'inherited';
        const modeText = row.mode === 'explicit'
          ? `切片×${(row.slice || []).length}`
          : row.mode === 'inherited'
            ? '全量继承'
            : row.mode === 'disabled'
              ? '已停用'
              : '未授权';
        return `<button type="button" class="mcp-agent-pill ${active ? 'is-on' : ''}" data-action="mcp-toggle-agent-access" data-server="${esc(serverId)}" data-agent="${esc(row.agentKey)}" data-mode="${esc(row.mode)}" title="点击切换该 Agent 是否允许共享调用此 MCP 服务">
          <b>${esc(row.displayName || row.agentKey)}</b>
          <span>${esc(modeText)}</span>
        </button>`;
      }).join('')}
    </div>`;
  }

  async function loadMcpServerAgents(serverId) {
    if (!serverId || state.mcpAgentsLoading[serverId]) return;
    state.mcpAgentsLoading[serverId] = true;
    const res = await apiRequest('GET', `/api/mcp/servers/${encodeURIComponent(serverId)}/agents`);
    state.mcpAgentsLoading[serverId] = false;
    if (res.ok && res.data && Array.isArray(res.data.agents)) {
      state.mcpAgentsByServer[serverId] = res.data.agents;
    }
    const box = $('#mcpServerAgentsBox');
    if (box && state.mcpActiveId === serverId) box.innerHTML = mcpServerAgentsHTML(serverId);
  }

  async function toggleMcpServerAgentAccess(serverId, agentKey, currentMode) {
    if (!serverId || !agentKey) return;
    const enable = currentMode === 'none' || currentMode === 'disabled';
    const nextSlice = enable ? ['*'] : [];
    const res = await apiRequest('PUT', `/api/mcp/servers/${encodeURIComponent(serverId)}/agents`, {
      slices: { [agentKey]: nextSlice },
    });
    if (!res.ok) {
      toast(`更新 Agent 授权失败：${res.error}`, 'error');
      return;
    }
    if (res.data && Array.isArray(res.data.agents)) {
      state.mcpAgentsByServer[serverId] = res.data.agents;
    }
    const box = $('#mcpServerAgentsBox');
    if (box && state.mcpActiveId === serverId) box.innerHTML = mcpServerAgentsHTML(serverId);
    toast(`${agentKey} 对 ${serverId} 的调用已${enable ? '开启（全量切片）' : '停用'}`);
  }

  function mcpSelectServer(id) {
    const server = state.mcpServers.find((item) => item.id === id);
    if (!server) return;
    state.mcpIsNew = false;
    state.mcpActiveId = server.id;
    state.mcpDraft = mcpDraftFromServer(server);
    if (!state.mcpAgentsByServer[server.id]) loadMcpServerAgents(server.id);
    renderSettingsBody();
  }

  function mcpStartNew() {
    state.mcpIsNew = true;
    state.mcpDraft = mcpBlankDraft();
    delete state.mcpTerminals.__new__;
    renderSettingsBody();
    requestAnimationFrame(() => $('#mcpCfgName')?.focus());
  }

  async function mcpProbe(mode) {
    if (state.mcpBusy) return;
    const built = mcpBuildPayload({ probe: true });
    if (built.error) {
      toast(built.error, 'error');
      return;
    }
    const key = mcpTermKey();
    const { body, name } = built;
    const cmdLine = mode === 'schema' ? `$ mcp-cli inspect --url ${body.url}` : `$ mcp-cli ping --url ${body.url}`;
    state.mcpBusy = mode;
    mcpSetTerminal(`${cmdLine}\n# 正在经 Wizstar.Api /api/mcp/probe 握手并拉取工具清单…`, key);
    renderSettingsBody();
    const started = Date.now();
    const res = await apiRequest('POST', '/api/mcp/probe', body);
    const elapsed = Date.now() - started;
    state.mcpBusy = null;
    if (!res.ok) {
      mcpSetTerminal(`${cmdLine}\n[ERROR] ${res.error || '探活失败'}`, key);
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`探活失败：${res.error || '服务不可达'}`, 'error');
      return;
    }
    const data = res.data || {};
    const toolCount = Number(data.toolCount) || (Array.isArray(data.tools) ? data.tools.length : 0);
    if (mode === 'schema') {
      const schemaText = [
        cmdLine,
        `[200 OK] ${elapsed}ms · server=${data.serverName || data.probeId || built.id || 'mcp'} ${data.serverVersion || ''} · protocolVersion="${data.protocolVersion || '?'}" · tools=${toolCount}`.trim(),
        '',
        '// initialize',
        mcpPrettyJson(data.raw?.initialize || { serverInfo: { name: data.serverName, version: data.serverVersion }, protocolVersion: data.protocolVersion }),
        '',
        '// tools/list',
        mcpPrettyJson(data.raw?.toolsList || { tools: data.tools || [] }),
      ].join('\n');
      mcpSetTerminal(schemaText, key);
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`已抓取最新 MCP Schema（${toolCount} 个工具）`);
    } else {
      const toolNames = Array.isArray(data.tools) ? data.tools.slice(0, 6).map((t) => t.name).filter(Boolean) : [];
      const toolsLine = toolNames.length
        ? `\nTools (${toolCount}): ${toolNames.join(', ')}${toolCount > toolNames.length ? ' ...' : ''}`
        : `\nTools: ${toolCount}`;
      mcpSetTerminal(
        `${cmdLine}\n[200 OK] Connected to ${data.serverName || data.probeId || built.id || 'mcp'} in ${elapsed}ms (protocolVersion: "${data.protocolVersion || '?'}")${toolsLine}`,
        key,
      );
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`${name} 探活成功（${elapsed}ms · ${toolCount} 个工具）`);
    }
  }

  async function mcpToggleEnable() {
    if (state.mcpBusy || state.mcpIsNew) return;
    const server = mcpCurrentServer();
    if (!server) return;
    const disabled = String(server.state || '').toLowerCase() === 'disabled';
    state.mcpBusy = 'toggle';
    renderSettingsBody();
    const res = disabled
      ? await apiRequest('POST', `/api/mcp/servers/${encodeURIComponent(server.id)}/handshake`, {})
      : await apiRequest('POST', `/api/mcp/servers/${encodeURIComponent(server.id)}/disconnect`, {});
    state.mcpBusy = null;
    if (!res.ok) {
      mcpSetTerminal(`$ mcp-cli ${disabled ? 'enable' : 'disable'} --id ${server.id}\n[ERROR] ${res.error || '操作失败'}`, server.id);
      await loadMcpSettings(true, { silent: true, silentToast: true, keepDraft: true });
      toast(`${disabled ? '启用' : '停用'}失败：${res.error}`, 'error');
      return;
    }
    mcpSetTerminal(
      `$ mcp-cli ${disabled ? 'enable' : 'disable'} --id ${server.id}\n[200 OK] ${server.name || server.id} 已${disabled ? '启用并完成握手' : '停用（清单保留）'}`,
      server.id,
    );
    await loadMcpSettings(true, { silent: true, silentToast: true });
    toast(`${server.name || server.id} 已${disabled ? '启用' : '停用'}`);
  }

  async function mcpSaveAndRestart() {
    if (state.mcpBusy) return;
    const built = mcpBuildPayload({ probe: false });
    if (built.error) {
      toast(built.error, 'error');
      return;
    }
    const isNew = state.mcpIsNew;
    const server = mcpCurrentServer();
    const { body, id, name } = built;
    state.mcpBusy = 'save';
    renderSettingsBody();
    const res = isNew
      ? await apiRequest('POST', '/api/mcp/servers', body)
      : await apiRequest('PUT', `/api/mcp/servers/${encodeURIComponent(server.id)}`, body);
    state.mcpBusy = null;
    if (!res.ok) {
      mcpSetTerminal(`$ mcp-cli save --id ${id}\n[ERROR] ${res.error || '保存失败'}`);
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`${isNew ? '接入' : '保存'}失败：${res.error}`, 'error');
      return;
    }
    const data = res.data || {};
    const savedId = String(data.id || id);
    const connected = !!data.connected;
    state.mcpIsNew = false;
    state.mcpActiveId = savedId;
    delete state.mcpTerminals.__new__;
    mcpSetTerminal(
      [
        `$ mcp-cli save --id ${savedId} --url ${body.url}`,
        connected
          ? `[200 OK] 配置已写入清单并重新握手成功（${Number(data.snapshot?.toolCount) || 0} 个工具）`
          : `[WARN] 配置已写入清单，但握手未连通：${data.snapshot?.lastError || '请检查服务端是否已启动'}`,
        mcpPrettyJson(data.snapshot || data),
      ].join('\n'),
      savedId,
    );
    await loadMcpSettings(true, { silent: true, silentToast: true });
    toast(
      connected
        ? `${name} 配置已保存并${isNew ? '完成握手' : '重启成功'}`
        : `${name} 配置已保存，但握手未连通`,
      connected ? 'ok' : 'error',
    );
  }

  async function mcpDeleteServer() {
    if (state.mcpBusy || state.mcpIsNew) return;
    const server = mcpCurrentServer();
    if (!server) return;
    if (server.builtin) {
      toast('内置服务不可删除：可改配置或停用', 'error');
      return;
    }
    if (!window.confirm(`确定删除 MCP 服务「${server.name || server.id}」？将从声明清单移除并停用。`)) return;
    state.mcpBusy = 'delete';
    renderSettingsBody();
    const res = await apiRequest('DELETE', `/api/mcp/servers/${encodeURIComponent(server.id)}`);
    state.mcpBusy = null;
    if (!res.ok) {
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`删除失败：${res.error}`, 'error');
      return;
    }
    delete state.mcpTerminals[server.id];
    state.mcpActiveId = '';
    state.mcpDraft = null;
    await loadMcpSettings(true, { silent: true, silentToast: true });
    toast(`已删除 ${server.name || server.id}`);
  }

  async function reconcileMcp() {
    if (state.mcpBusy) return;
    state.mcpBusy = 'reconcile';
    renderSettingsBody();
    const res = await apiRequest('POST', '/api/mcp/reconcile', {});
    state.mcpBusy = null;
    if (!res.ok) {
      if (state.tab === 'mcp') renderSettingsBody();
      toast(`对账失败：${res.error}`, 'error');
      return;
    }
    await loadMcpSettings(true, { silent: true, silentToast: true });
    toast('MCP 清单已重新对账');
  }

  async function syncCurrentUserProfile() {
    if (!state.user || !window.desktop?.apiRequest) return;
    const res = await apiRequest('GET', '/api/auth/me');
    if (!res.ok || !res.data || !state.user) return;
    if (res.data.id != null) state.user.id = res.data.id;
    if (res.data.username) state.user.account = res.data.username;
    if (res.data.displayName) state.user.name = res.data.displayName;
    if (res.data.role) state.user.role = res.data.role;
    if (res.data.avatar !== undefined) state.user.avatar = res.data.avatar || null;
    updateSidebarUserUI();
  }

  function updateSidebarUserUI() {
    const img = $('#sidebarAvatarImg');
    if (img) img.src = userAvatarSrc(state.user);
    const nameEl = $('#sidebarUserName');
    if (nameEl) nameEl.textContent = state.user?.name || state.user?.account || 'admin';
    const roleEl = $('#sidebarUserRole');
    if (roleEl) roleEl.textContent = userRoleDesc(state.user?.role);
  }

  function handleAdminAvatarPick(file) {
    if (!file) return;
    const allowed = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'];
    if (file.type && !allowed.includes(file.type.toLowerCase())) {
      toast('仅支持 JPG / PNG / WebP 本地图片', 'error');
      return;
    }
    if (file.size > 4 * 1024 * 1024) {
      toast('图片不能超过 4MB', 'error');
      return;
    }
    const reader = new FileReader();
    reader.onload = (ev) => {
      const dataUrl = String(ev.target?.result || '');
      if (!dataUrl.startsWith('data:image/')) {
        toast('无法读取该图片文件', 'error');
        return;
      }
      const applyPreview = (finalUrl) => {
        if (state.modal?.type === 'admin-profile') {
          state.modal.pendingAvatar = finalUrl;
          const preview = $('#adminAvatarPreview');
          if (preview) preview.src = finalUrl;
        }
      };
      // 大图在浏览器端等比压缩到 256px 以内，避免落库体积过大
      if (dataUrl.length > 200_000 && typeof Image !== 'undefined') {
        const img = new Image();
        img.onload = () => {
          try {
            const maxSide = 256;
            const scale = Math.min(1, maxSide / Math.max(img.width || 1, img.height || 1));
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(img.width * scale));
            canvas.height = Math.max(1, Math.round(img.height * scale));
            const ctx = canvas.getContext('2d');
            if (ctx) {
              ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
              applyPreview(canvas.toDataURL('image/jpeg', 0.88));
              return;
            }
          } catch (_) {
            /* 降级直接使用原图 */
          }
          applyPreview(dataUrl);
        };
        img.onerror = () => applyPreview(dataUrl);
        img.src = dataUrl;
      } else {
        applyPreview(dataUrl);
      }
    };
    reader.readAsDataURL(file);
  }

  async function saveAdminProfile(event) {
    event.preventDefault();
    if (state.userSubmitting || state.modal?.type !== 'admin-profile') return;
    const displayName = String($('#adminDisplayName')?.value || '').trim();
    const newPassword = String($('#adminNewPwd')?.value || '');
    const confirmPassword = String($('#adminConfirmPwd')?.value || '');
    if (!displayName) {
      toast('管理员账号不能为空', 'error');
      $('#adminDisplayName')?.focus();
      return;
    }
    if (newPassword || confirmPassword) {
      if (newPassword !== confirmPassword) {
        toast('两次输入的新密码不一致', 'error');
        $('#adminConfirmPwd')?.focus();
        return;
      }
      if (newPassword.length < 6) {
        toast('新密码至少 6 位', 'error');
        $('#adminNewPwd')?.focus();
        return;
      }
    }

    const payload = { displayName };
    if (newPassword) payload.newPassword = newPassword;
    if (state.modal.pendingAvatar) payload.avatar = state.modal.pendingAvatar;

    state.userSubmitting = true;
    const submitBtn = $('#adminProfileForm button[type="submit"]');
    if (submitBtn) {
      submitBtn.disabled = true;
      submitBtn.innerHTML = '<span class="spinner"></span>保存中…';
    }
    const res = await apiRequest('PUT', '/api/auth/profile', payload);
    state.userSubmitting = false;

    if (!res.ok) {
      if (submitBtn) {
        submitBtn.disabled = false;
        submitBtn.textContent = '保存设置';
      }
      toast(`保存失败：${res.error}`, 'error');
      return;
    }

    const data = res.data || {};
    state.user.name = data.displayName || displayName;
    if (data.role) state.user.role = data.role;
    if (data.avatar !== undefined) state.user.avatar = data.avatar || null;
    else if (state.modal.pendingAvatar) state.user.avatar = state.modal.pendingAvatar;
    updateSidebarUserUI();

    state.modal = null;
    renderModal();
    if (state.usersLoaded) loadUsers(true, { silent: true, silentToast: true });
    toast('账号、密码与头像设置已保存');
  }

  async function loadUsers(force = false, opts = {}) {
    if (state.usersLoading) return;
    if (state.usersLoaded && !force) return;
    state.usersLoading = true;
    state.usersError = null;
    if (state.tab === 'users' && !opts.silent) renderSettingsBody();
    const res = await apiRequest('GET', '/api/users');
    state.usersLoading = false;
    if (!res.ok) {
      state.usersError = res.error || '系统用户读取失败';
      if (!state.users.length) state.usersLoaded = false;
    } else {
      state.users = Array.isArray(res.data) ? res.data : [];
      state.usersLoaded = true;
    }
    if (state.tab === 'users') renderSettingsBody();
    if (force && res.ok && !opts.silentToast) toast('用户列表已刷新');
  }

  async function submitUserForm(event) {
    event.preventDefault();
    if (state.userSubmitting || state.modal?.type !== 'user') return;
    const isEdit = state.modal.mode === 'edit';
    const target = state.modal.user;
    const username = String($('#userUsername')?.value || '').trim();
    const displayName = String($('#userDisplayName')?.value || '').trim();
    const password = String($('#userPassword')?.value || '');
    const role = String($('#userRole')?.value || 'operator');
    const isActive = !!$('#userActive')?.checked;

    if (!isEdit) {
      if (!/^[a-zA-Z0-9._@-]{2,64}$/.test(username)) {
        toast('账号需为 2-64 位字母、数字或 . _ @ -', 'error');
        $('#userUsername')?.focus();
        return;
      }
      if (password.length < 6) {
        toast('登录密码至少 6 位', 'error');
        $('#userPassword')?.focus();
        return;
      }
    } else {
      if (!displayName) {
        toast('显示名称不能为空', 'error');
        $('#userDisplayName')?.focus();
        return;
      }
      if (password && password.length < 6) {
        toast('新密码至少 6 位', 'error');
        $('#userPassword')?.focus();
        return;
      }
    }

    state.userSubmitting = true;
    renderModal();
    const res = isEdit
      ? await apiRequest('PUT', `/api/users/${encodeURIComponent(target.id)}`, {
        displayName,
        role: target.isBuiltin ? 'admin' : role,
        isActive,
        password: password || null,
      })
      : await apiRequest('POST', '/api/users', {
        username,
        displayName: displayName || username,
        password,
        role,
        isActive,
      });
    state.userSubmitting = false;

    if (!res.ok) {
      renderModal();
      toast(`${isEdit ? '更新' : '创建'}失败：${res.error}`, 'error');
      return;
    }

    if (isEdit && isSelfUser(target) && res.data?.displayName) {
      state.user.name = res.data.displayName;
      const who = $('.side-user .who b');
      if (who) who.textContent = res.data.displayName || state.user.account;
    }

    state.modal = null;
    renderModal();
    await loadUsers(true, { silent: true, silentToast: true });
    toast(isEdit ? `已更新用户 ${displayName || target.username}` : `已创建用户 ${username}`);
  }

  async function toggleUserActive(id) {
    const target = state.users.find((u) => String(u.id) === String(id));
    if (!target || state.userBusyId) return;
    if (isSelfUser(target)) {
      toast('不能停用当前登录账号', 'error');
      return;
    }
    state.userBusyId = target.id;
    renderSettingsBody();
    const res = await apiRequest('PUT', `/api/users/${encodeURIComponent(target.id)}`, {
      isActive: !target.isActive,
    });
    state.userBusyId = null;
    if (!res.ok) {
      if (state.tab === 'users') renderSettingsBody();
      toast(`${target.isActive ? '停用' : '启用'}失败：${res.error}`, 'error');
      return;
    }
    await loadUsers(true, { silent: true, silentToast: true });
    toast(`${target.displayName || target.username} 已${target.isActive ? '停用' : '启用'}`);
  }

  async function deleteUser(id) {
    const target = state.users.find((u) => String(u.id) === String(id));
    if (!target || state.userBusyId) return;
    if (target.isBuiltin) {
      toast('默认管理员账号 admin 不可删除', 'error');
      return;
    }
    if (isSelfUser(target)) {
      toast('不能删除当前登录账号', 'error');
      return;
    }
    if (!window.confirm(`确定删除用户「${target.displayName || target.username} (@${target.username})」？`)) return;
    state.userBusyId = target.id;
    renderSettingsBody();
    const res = await apiRequest('DELETE', `/api/users/${encodeURIComponent(target.id)}`);
    state.userBusyId = null;
    if (!res.ok) {
      if (state.tab === 'users') renderSettingsBody();
      toast(`删除失败：${res.error}`, 'error');
      return;
    }
    await loadUsers(true, { silent: true, silentToast: true });
    toast(`已删除用户 ${target.username}`);
  }

  async function setDefaultModel(modelId) {
    if (!modelId) return;
    const res = await apiRequest('PUT', '/api/llm/default-model', { modelId });
    if (!res.ok) {
      toast(`切换失败：${res.error}`, 'error');
      renderSettingsBody();
      return;
    }
    state.llm = res.data || state.llm;
    state.lastTest = null;
    renderSettingsBody();
    toast(`默认模型已切换：${modelId}`);
  }

  async function saveBindings() {
    const selects = $$('.binding-select');
    if (!selects.length) return;
    const bindings = {};
    selects.forEach((select) => {
      bindings[select.dataset.agent] = select.value;
    });
    const res = await apiRequest('PUT', '/api/llm/bindings', { bindings });
    if (!res.ok) {
      toast(`保存失败：${res.error}`, 'error');
      renderSettingsBody();
      return;
    }
    state.llm = res.data || state.llm;
    renderSettingsBody();
    toast('Agent 模型分派已保存');
  }

  function toggleSetting(scope, key) {
    const target = state.settings[scope];
    if (!target) return;
    target[key] = !target[key];
    if (scope === 'other' && key === 'eyeCare') document.body.classList.toggle('eye-care', target[key]);
    renderSettingsBody();
    scheduleSave();
  }

  function toast(message, kind = 'ok') {
    const root = $('#toastRoot');
    if (!root) return;
    const el = document.createElement('div');
    el.className = `toast ${kind === 'error' ? 'error' : ''}`;
    el.innerHTML = `<i class="dot ${kind === 'error' ? 'danger' : 'ok'}"></i><span>${esc(message)}</span>`;
    root.appendChild(el);
    setTimeout(() => {
      el.style.opacity = '0';
      el.style.transform = 'translateY(4px)';
      el.style.transition = 'all .2s';
      setTimeout(() => el.remove(), 220);
    }, 2800);
  }

  /* ---------------- public entry ---------------- */
  async function enter(user) {
    state.user = user || { account: 'admin', name: '管理员', role: '总指挥官权限' };
    state.chat = [];
    state.drawer = false;
    state.agentDetail = null;
    state.modal = null;
    state.lastTest = null;
    state.llm = null;
    state.llmLoading = false;
    state.llmLoaded = false;
    state.llmError = null;
    state.activeProvider = '';
    state.mcpServers = [];
    state.mcpTools = [];
    state.mcpLoading = false;
    state.mcpLoaded = false;
    state.mcpError = null;
    state.mcpActiveId = '';
    state.mcpIsNew = false;
    state.mcpSearch = '';
    state.mcpDraft = null;
    state.mcpTerminals = {};
    state.mcpBusy = null;
    state.mcpAgentsByServer = {};
    state.mcpAgentsLoading = {};
    state.users = [];
    state.usersLoading = false;
    state.usersLoaded = false;
    state.usersError = null;
    state.userSearch = '';
    state.userRoleFilter = 'all';
    state.userBusyId = null;
    state.userSubmitting = false;
    state.testLoading = false;
    state.stores = [];
    state.storesLoaded = false;
    state.studioSelectedProjectId = null;
    state.listingSelectedProjectId = null;
    state.tab = 'llm';
    try {
      state.theme = localStorage.getItem(THEME_KEY) === 'light' ? 'light' : 'dark';
    } catch (_) {
      state.theme = 'dark';
    }
    if (state.workflowTimer) {
      clearInterval(state.workflowTimer);
      state.workflowTimer = null;
    }
    const root = document.getElementById('appRoot');
    root.hidden = false;
    root.innerHTML = shellHTML(state.user);
    document.body.classList.add('app-mode');
    document.body.classList.toggle('theme-light', state.theme === 'light');
    await loadSettings();
    if (state.settings.other.theme === 'light' || state.settings.other.theme === 'dark') {
      state.theme = state.settings.other.theme;
    } else {
      state.settings.other.theme = state.theme;
    }
    document.body.classList.toggle('theme-light', state.theme === 'light');
    root.innerHTML = shellHTML(state.user);
    await loadStoreScope(true);
    renderNav();
    await new Promise((resolve) => requestAnimationFrame(resolve));
    showView(state.settings.other.startPage === 'commander' ? 'commander' : 'settings');
    syncCurrentUserProfile();
    window.AgentsUI?.loadAgents(true, { silent: true, silentToast: true });
    try {
      const version = await window.desktop?.version();
      const el = $('#appVersion');
      if (el && version) el.textContent = `v${version}-electron`;
    } catch (_) {
      // ignore
    }
  }

  function leave() {
    state.user = null;
    state.drawer = false;
    state.agentDetail = null;
    state.modal = null;
    state.chat = [];
    state.llm = null;
    state.llmLoaded = false;
    state.llmError = null;
    state.activeProvider = '';
    state.mcpServers = [];
    state.mcpTools = [];
    state.mcpLoaded = false;
    state.mcpError = null;
    state.mcpActiveId = '';
    state.mcpIsNew = false;
    state.mcpSearch = '';
    state.mcpDraft = null;
    state.mcpTerminals = {};
    state.mcpBusy = null;
    state.mcpAgentsByServer = {};
    state.mcpAgentsLoading = {};
    state.users = [];
    state.usersLoading = false;
    state.usersLoaded = false;
    state.usersError = null;
    state.userSearch = '';
    state.userRoleFilter = 'all';
    state.userBusyId = null;
    state.userSubmitting = false;
    state.stores = [];
    state.storesLoaded = false;
    state.studioSelectedProjectId = null;
    state.listingSelectedProjectId = null;
    window.AgentsUI?.reset();
    window.CommanderUI?.reset();
    window.SourcingUI?.reset?.();
    window.StoresUI?.reset?.();
    window.StudioUI?.reset?.();
    window.ListingUI?.reset?.();
    renderDrawer();
    renderModal();
    const root = document.getElementById('appRoot');
    if (root) root.innerHTML = '';
    document.body.classList.remove('app-mode');
    document.body.classList.remove('theme-light');
  }

  /* ---------------- global events ---------------- */
  const sharedModuleCtx = {
    state,
    $,
    $$,
    esc,
    fmt,
    icon,
    apiRequest,
    toast,
    showView,
    renderModal,
    renderDrawer,
    updateTopbarAgentOnline,
    loadLlmSettings,
    dispatchCommander,
    refreshStoreScope: () => loadStoreScope(true),
    openChatDrawer(agentKey, text) {
      if (window.AgentsUI?.openChatDrawer) {
        window.AgentsUI.openChatDrawer(agentKey || 'commander', text || '');
      } else {
        dispatchCommander(text, agentKey);
      }
    },
  };

  window.AgentsUI?.init(sharedModuleCtx);
  window.CommanderUI?.init(sharedModuleCtx);
  window.SourcingUI?.init(sharedModuleCtx);
  window.StoresUI?.init(sharedModuleCtx);
  window.StudioUI?.init(sharedModuleCtx);
  window.ListingUI?.init(sharedModuleCtx);

  document.addEventListener('click', (event) => {
    if (!state.user) return;
    if (window.AgentsUI?.handleClick(event)) return;
    if (window.CommanderUI?.handleClick(event)) return;
    if (window.SourcingUI?.handleClick?.(event)) return;
    if (window.StoresUI?.handleClick?.(event)) return;
    if (window.StudioUI?.handleClick?.(event)) return;
    if (window.ListingUI?.handleClick?.(event)) return;
    const navButton = event.target.closest('[data-view]');
    if (navButton) {
      event.preventDefault();
      const view = navButton.dataset.view;
      if (view) showView(view);
      return;
    }
    const providerButton = event.target.closest('[data-provider]');
    if (providerButton) {
      state.activeProvider = providerButton.dataset.provider;
      state.lastTest = null;
      renderSettingsBody();
      return;
    }
    const tabButton = event.target.closest('[data-tab]');
    if (tabButton) {
      setTab(tabButton.dataset.tab);
      return;
    }
    const actionEl = event.target.closest('[data-action]');
    if (!actionEl) return;
    const action = actionEl.dataset.action;
    if (action === 'backdrop-close') {
      if (event.target !== actionEl) return;
      if (state.modal) {
        state.modal = null;
        renderModal();
      } else if (state.drawer || state.agentDetail) {
        closeCommander();
      }
      return;
    }
    if (action === 'close-modal') {
      state.modal = null;
      renderModal();
      return;
    }
    if (action === 'close-drawer') {
      closeCommander();
      return;
    }
    if (action === 'win-close') return window.desktop?.close();
    if (action === 'win-min') return window.desktop?.minimize();
    if (action === 'win-max') return window.desktop?.maximize();
    if (action === 'logout') {
      window.dispatchEvent(new Event('desktop:logout'));
      return;
    }
    if (action === 'go-settings') {
      showView('settings');
      return;
    }
    if (action === 'open-admin-settings') {
      state.modal = { type: 'admin-profile', pendingAvatar: null };
      renderModal();
      return;
    }
    if (action === 'pick-admin-avatar') {
      $('#adminAvatarFile')?.click();
      return;
    }
    if (action === 'open-commander') {
      if (state.drawer) closeCommander();
      else openCommander();
      return;
    }
    if (action === 'dispatch') {
      dispatchCommander(actionEl.dataset.text || '');
      return;
    }
    if (action === 'toggle-sidebar') {
      $('#leftSidebar')?.classList.toggle('collapsed');
      return;
    }
    if (action === 'theme-toggle') {
      state.theme = state.theme === 'light' ? 'dark' : 'light';
      const light = state.theme === 'light';
      document.body.classList.toggle('theme-light', light);
      state.settings.other.theme = state.theme;
      try {
        localStorage.setItem(THEME_KEY, state.theme);
      } catch (_) {
        /* 本地存储不可用时由 settings.json 记忆 */
      }
      scheduleSave();
      actionEl.innerHTML = icon(light ? 'moon' : 'sun');
      actionEl.title = light ? '切换到暗色主题' : '切换到亮色主题';
      actionEl.setAttribute('aria-label', actionEl.title);
      return;
    }
    if (action === 'clear-context') {
      const chip = $('#drawerContext');
      if (chip) {
        chip.innerHTML = `<span class="drawer-context-text">当前焦点：<strong>${esc(storeScopeLabel(state.settings?.other?.storeScope))}</strong></span>`;
      }
      return;
    }
    if (action === 'add-provider') {
      state.modal = { type: 'provider' };
      renderModal();
      return;
    }
    if (action === 'test-llm') {
      testLlm();
      return;
    }
    if (action === 'reload-llm') {
      loadLlmSettings(true);
      return;
    }
    if (action === 'save-provider') {
      saveProvider();
      return;
    }
    if (action === 'toggle-provider') {
      toggleProvider();
      return;
    }
    if (action === 'delete-provider') {
      deleteProvider();
      return;
    }
    if (action === 'add-model') {
      addModel();
      return;
    }
    if (action === 'del-model') {
      removeModel(actionEl.dataset.model);
      return;
    }
    if (action === 'refresh-mcp' || action === 'reload-mcp') {
      loadMcpSettings(true);
      return;
    }
    if (action === 'reconcile-mcp') {
      reconcileMcp();
      return;
    }
    if (action === 'mcp-add') {
      mcpStartNew();
      return;
    }
    if (action === 'mcp-select') {
      mcpSelectServer(actionEl.dataset.id);
      return;
    }
    if (action === 'mcp-toggle-enable') {
      mcpToggleEnable();
      return;
    }
    if (action === 'mcp-ping') {
      mcpProbe('ping');
      return;
    }
    if (action === 'mcp-schema') {
      mcpProbe('schema');
      return;
    }
    if (action === 'mcp-add-header') {
      const draft = mcpCollectDraft();
      draft.headers.push({ key: '', value: '', existing: false });
      const box = $('#mcpHeadersContainer');
      if (box) {
        box.innerHTML = mcpHeadersHTML(draft.headers);
        const inputs = $$('[data-hdr-field="key"]', box);
        inputs[inputs.length - 1]?.focus();
      }
      return;
    }
    if (action === 'mcp-del-header') {
      const draft = mcpCollectDraft();
      const idx = Number(actionEl.dataset.idx);
      if (Number.isInteger(idx) && idx >= 0 && idx < draft.headers.length) {
        draft.headers.splice(idx, 1);
        const box = $('#mcpHeadersContainer');
        if (box) box.innerHTML = mcpHeadersHTML(draft.headers);
      }
      return;
    }
    if (action === 'mcp-delete') {
      mcpDeleteServer();
      return;
    }
    if (action === 'mcp-save-restart') {
      mcpSaveAndRestart();
      return;
    }
    if (action === 'mcp-load-agents') {
      loadMcpServerAgents(actionEl.dataset.id);
      return;
    }
    if (action === 'mcp-toggle-agent-access') {
      toggleMcpServerAgentAccess(actionEl.dataset.server, actionEl.dataset.agent, actionEl.dataset.mode);
      return;
    }
    if (action === 'reload-users') {
      loadUsers(true);
      return;
    }
    if (action === 'add-user') {
      state.modal = { type: 'user', mode: 'create', user: null };
      renderModal();
      return;
    }
    if (action === 'edit-user') {
      const target = state.users.find((u) => String(u.id) === String(actionEl.dataset.id));
      if (target) {
        state.modal = { type: 'user', mode: 'edit', user: target };
        renderModal();
      }
      return;
    }
    if (action === 'toggle-user') {
      toggleUserActive(actionEl.dataset.id);
      return;
    }
    if (action === 'delete-user') {
      deleteUser(actionEl.dataset.id);
      return;
    }
    if (action === 'toggle-setting') {
      toggleSetting(actionEl.dataset.scope, actionEl.dataset.key);
      return;
    }
    if (action === 'eye-care') {
      toggleSetting('other', 'eyeCare');
      toast(`护眼模式已${state.settings.other.eyeCare ? '开启' : '关闭'}`);
      return;
    }
    if (action === 'open-data') {
      if (state.dataDir && window.desktop?.openPath) window.desktop.openPath(state.dataDir);
      else toast('浏览器预览环境没有本机数据目录');
      return;
    }
    if (action === 'quick-prompt') {
      dispatchCommander(actionEl.dataset.text || '');
      return;
    }
  });

  document.addEventListener('change', (event) => {
    if (!state.user) return;
    if (window.AgentsUI?.handleChange(event)) return;
    if (window.CommanderUI?.handleChange?.(event)) return;
    if (window.SourcingUI?.handleChange?.(event)) return;
    if (window.StoresUI?.handleChange?.(event)) return;
    if (window.StudioUI?.handleChange?.(event)) return;
    if (window.ListingUI?.handleChange?.(event)) return;
    const target = event.target;
    if (target.id === 'storeScope') {
      state.settings.other.storeScope = target.value;
      scheduleSave();
      toast(`作用域已切换：${storeScopeLabel(target.value)}`);
    } else if (target.id === 'startPage') {
      state.settings.other.startPage = target.value;
      scheduleSave();
    } else if (target.id === 'logLevel') {
      state.settings.other.logLevel = target.value;
      scheduleSave();
    } else if (target.id === 'defaultModel') {
      setDefaultModel(target.value);
    } else if (target.classList.contains('binding-select')) {
      saveBindings();
    } else if (target.name === 'mcp-auth-mode') {
      const draft = mcpCollectDraft();
      draft.authType = target.value;
      const hint = $('#mcpAuthHint');
      if (hint) hint.textContent = mcpAuthHintText(draft.authType);
      const fields = $('#mcpAuthFields');
      if (fields) fields.innerHTML = mcpAuthFieldsHTML(draft, mcpCurrentServer());
    } else if (target.id === 'userRoleFilter') {
      state.userRoleFilter = target.value;
      const wrap = $('#usersTableWrap');
      if (wrap) wrap.innerHTML = usersTableHTML();
    } else if (target.id === 'adminAvatarFile') {
      const file = target.files && target.files[0];
      if (file) handleAdminAvatarPick(file);
    }
  });

  document.addEventListener('input', (event) => {
    if (!state.user) return;
    if (window.AgentsUI?.handleInput(event)) return;
    if (window.CommanderUI?.handleInput(event)) return;
    if (window.SourcingUI?.handleInput?.(event)) return;
    if (window.StoresUI?.handleInput?.(event)) return;
    if (window.StudioUI?.handleInput?.(event)) return;
    if (window.ListingUI?.handleInput?.(event)) return;
    const target = event.target;
    if (target.id === 'userSearchInput') {
      state.userSearch = target.value;
      const wrap = $('#usersTableWrap');
      if (wrap) wrap.innerHTML = usersTableHTML();
      return;
    }
    if (target.id === 'mcpSearchInput') {
      state.mcpSearch = target.value;
      const list = $('#mcpServerList');
      if (list) list.innerHTML = mcpServerListHTML();
      return;
    }
    if (target.id === 'mcpCfgName' && state.mcpDraft) {
      state.mcpDraft.name = target.value;
      return;
    }
    if (target.id === 'mcpCfgServerId' && state.mcpDraft && state.mcpIsNew) {
      state.mcpDraft.id = target.value;
      const badge = $('#mcpCfgIdBadge');
      if (badge) badge.textContent = target.value.trim() || 'new-server';
      return;
    }
    if (target.id === 'mcpCfgUrl' && state.mcpDraft) {
      state.mcpDraft.url = target.value;
      return;
    }
    if (target.id === 'mcpAuthKeyId' && state.mcpDraft) {
      state.mcpDraft.authKeyId = target.value;
      return;
    }
    if (target.id === 'mcpAuthSecret' && state.mcpDraft) {
      state.mcpDraft.authSecret = target.value;
      return;
    }
    if (target.classList.contains('mcp-hdr-input') && state.mcpDraft) {
      const idx = Number(target.dataset.hdrIdx);
      const field = target.dataset.hdrField;
      if (state.mcpDraft.headers?.[idx] && (field === 'key' || field === 'value')) {
        state.mcpDraft.headers[idx][field] = target.value;
      }
    }
  });

  document.addEventListener('submit', (event) => {
    if (window.AgentsUI?.handleSubmit(event)) return;
    if (window.CommanderUI?.handleSubmit(event)) return;
    if (window.SourcingUI?.handleSubmit?.(event)) return;
    if (window.StoresUI?.handleSubmit?.(event)) return;
    if (window.StudioUI?.handleSubmit?.(event)) return;
    if (window.ListingUI?.handleSubmit?.(event)) return;
    if (event.target.id === 'providerForm') {
      addProvider(event);
      return;
    }
    if (event.target.id === 'userForm') {
      submitUserForm(event);
      return;
    }
    if (event.target.id === 'adminProfileForm') {
      saveAdminProfile(event);
      return;
    }
    if (event.target.id === 'commanderForm' || event.target.id === 'heroCommanderForm') {
      event.preventDefault();
    }
  });

  document.addEventListener('paste', (event) => {
    if (!state.user) return;
    window.AgentsUI?.handlePaste?.(event);
  });

  document.addEventListener('keydown', (event) => {
    if (!state.user) return;
    if (event.key === 'Escape') {
      if (state.modal) {
        state.modal = null;
        renderModal();
      } else if (state.drawer || state.agentDetail) {
        closeCommander();
      }
    }
    if (event.key === 'Enter' && !event.shiftKey && event.target?.id === 'modelDraft') {
      event.preventDefault();
      addModel();
    }
    const inputId = event.target?.id;
    if ((inputId === 'commanderInput' || inputId === 'heroCommanderInput') && event.key === 'Enter' && !event.isComposing) {
      if (!event.shiftKey || event.ctrlKey || event.metaKey) {
        event.preventDefault();
        const form = event.target.closest('form');
        if (form) form.dispatchEvent(new Event('submit', { cancelable: true, bubbles: true }));
      }
    }
  });

  window.DesktopApp = {
    enter,
    leave,
    showSettingsTab(tab) {
      if (!state.user) return;
      showView('settings');
      setTab(tab);
    },
    openCommander,
  };
})();
