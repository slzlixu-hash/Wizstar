import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import vm from 'node:vm';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const REPO_ROOT = path.resolve(__dirname, '..', '..', '..');
const DESKTOP_UI_DIR = path.join(REPO_ROOT, 'DesktopUI');
const API_PROXY_PATH = path.join(DESKTOP_UI_DIR, 'electron', 'api-proxy.js');
const INDEX_HTML_PATH = path.join(DESKTOP_UI_DIR, 'renderer', 'index.html');

export function resolveDesktopMode() {
  const raw = process.env.WIZSTAR_E2E_MODE;
  if (!raw || !raw.trim()) {
    return 'live';
  }
  const normalized = raw.trim().toLowerCase();
  if (normalized === 'live' || normalized === 'harness') {
    return normalized;
  }
  throw new Error(`Unsupported WIZSTAR_E2E_MODE '${raw}'. Expected 'live' or 'harness'.`);
}

export function getDesktopUiPaths() {
  return {
    repoRoot: REPO_ROOT,
    desktopUiDir: DESKTOP_UI_DIR,
    apiProxyPath: API_PROXY_PATH,
    indexHtmlPath: INDEX_HTML_PATH,
    rendererDir: path.join(DESKTOP_UI_DIR, 'renderer'),
  };
}

export function loadApiProxyWithBase(apiBase) {
  const require = createRequire(import.meta.url);
  if (apiBase !== undefined && apiBase !== null) {
    process.env.WIZSTAR_API_BASE = apiBase;
  }
  const resolved = require.resolve(API_PROXY_PATH);
  delete require.cache[resolved];
  return require(resolved);
}

export function createIpcMainStub() {
  const handlers = new Map();
  return {
    handle(channel, fn) {
      handlers.set(channel, fn);
    },
    has(channel) {
      return handlers.has(channel);
    },
    async invoke(channel, ...args) {
      const fn = handlers.get(channel);
      if (!fn) {
        throw new Error(`No ipcMain handler registered for '${channel}'.`);
      }
      return await fn({ sender: {} }, ...args);
    },
  };
}

export async function createMockApiServer(customHandler = null) {
  const requests = [];

  const server = http.createServer(async (req, res) => {
    const chunks = [];
    for await (const chunk of req) {
      chunks.push(chunk);
    }
    const bodyText = Buffer.concat(chunks).toString('utf8');
    let bodyJson = null;
    if (bodyText) {
      try {
        bodyJson = JSON.parse(bodyText);
      } catch {
        bodyJson = null;
      }
    }

    const recorded = {
      method: req.method || 'GET',
      url: req.url || '/',
      headers: { ...req.headers },
      bodyText,
      bodyJson,
    };
    requests.push(recorded);

    const sendJson = (status, obj) => {
      res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
      res.end(JSON.stringify(obj));
    };

    if (customHandler) {
      const handled = await customHandler(recorded, { sendJson, res });
      if (handled === true) return;
    }

    const reqPath = (req.url || '/').split('?')[0];
    if (reqPath === '/api/health') {
      return sendJson(200, { success: true, data: { status: 'ok', agents: 8 }, error: null, traceId: 'mock-health' });
    }
    if (reqPath === '/api/auth/login') {
      return sendJson(200, {
        success: true,
        data: { token: 'wz1.mock.sig', user: { id: '1', username: 'admin', displayName: '管理员', role: 'admin' } },
        error: null,
        traceId: 'mock-login',
      });
    }
    if (reqPath === '/api/llm/settings') {
      return sendJson(200, { success: true, data: { providers: [], defaultModel: '', bindings: {} }, error: null, traceId: 'mock-llm' });
    }
    if (reqPath === '/api/agents') {
      return sendJson(200, { success: true, data: { agents: [] }, error: null, traceId: 'mock-agents' });
    }
    if (reqPath === '/api/commander/dashboard') {
      return sendJson(200, { success: true, data: { stats: {}, recent: [] }, error: null, traceId: 'mock-cmd' });
    }
    if (reqPath === '/api/commander/queue') {
      return sendJson(200, { success: true, data: { bootId: 'b1', paused: false, runningProjectNo: null, queuedProjectNos: [], pendingRecovery: [] }, error: null, traceId: 'mock-q' });
    }
    if (reqPath === '/api/auth/me') {
      return sendJson(200, { success: true, data: { id: '1', username: 'admin', displayName: '管理员', role: 'admin' }, error: null, traceId: 'mock-me' });
    }

    return sendJson(200, { success: true, data: {}, error: null, traceId: 'mock-default' });
  });

  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });

  const addr = server.address();
  const baseUrl = `http://127.0.0.1:${addr.port}`;

  return {
    baseUrl,
    requests,
    clearRequests() {
      requests.length = 0;
    },
    close() {
      return new Promise((resolve) => server.close(resolve));
    },
  };
}

function parseTagAttributes(attrRaw) {
  const attrs = new Map();
  const attrRe = /([a-zA-Z0-9_:-]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>/]+)))?/g;
  let am;
  while ((am = attrRe.exec(attrRaw)) !== null) {
    const val = am[2] ?? am[3] ?? am[4] ?? '';
    attrs.set(am[1].toLowerCase(), decodeHtmlEntities(val));
  }
  return attrs;
}

export function parseDesktopIndexHtml(htmlOverride = null) {
  const html = typeof htmlOverride === 'string' ? htmlOverride : fs.readFileSync(INDEX_HTML_PATH, 'utf8');
  const strippedHtml = html.replace(/<!--[\s\S]*?-->/g, '');

  let cspRaw = '';
  const metaRe = /<meta\b([^>]*?)\/?>/gi;
  let mm;
  while ((mm = metaRe.exec(strippedHtml)) !== null) {
    const attrs = parseTagAttributes(mm[1] || '');
    if ((attrs.get('http-equiv') || '').toLowerCase() === 'content-security-policy') {
      cspRaw = attrs.get('content') || '';
      break;
    }
  }

  const cspDirectives = {};
  for (const part of cspRaw.split(';').map((s) => s.trim()).filter(Boolean)) {
    const [name, ...values] = part.split(/\s+/);
    cspDirectives[name] = values;
  }

  const scripts = [];
  const scriptRe = /<script\b([^>]*)>([\s\S]*?)<\/script>/gi;
  let sm;
  while ((sm = scriptRe.exec(strippedHtml)) !== null) {
    const attrs = parseTagAttributes(sm[1] || '');
    const src = attrs.get('src');
    if (src) {
      scripts.push(src);
    }
  }

  return {
    html,
    cspRaw,
    cspDirectives,
    scripts,
    hasScript(relPath) {
      const normalized = String(relPath || '').replace(/^\.\//, '');
      return scripts.some((s) => s.replace(/^\.\//, '') === normalized);
    },
  };
}

// --- Lightweight DOM shim for renderer scripts ---

function decodeHtmlEntities(str) {
  return String(str)
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'")
    .replace(/&amp;/g, '&');
}

function toCamelAttr(attrName) {
  return attrName.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
}

const VOID_TAGS = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'param', 'source', 'track', 'wbr']);

class MockClassList {
  constructor(el) {
    this._el = el;
  }
  _tokens() {
    return String(this._el._className || '').split(/\s+/).filter(Boolean);
  }
  _save(tokens) {
    this._el._className = tokens.join(' ');
    this._el._attrs.set('class', this._el._className);
  }
  add(...names) {
    const set = new Set(this._tokens());
    for (const n of names) if (n) set.add(n);
    this._save([...set]);
  }
  remove(...names) {
    const removeSet = new Set(names);
    this._save(this._tokens().filter((t) => !removeSet.has(t)));
  }
  toggle(name, force) {
    const has = this.contains(name);
    const shouldAdd = force === undefined ? !has : Boolean(force);
    if (shouldAdd) this.add(name);
    else this.remove(name);
    return shouldAdd;
  }
  contains(name) {
    return this._tokens().includes(name);
  }
}

class MockEvent {
  constructor(type, init = {}) {
    this.type = type;
    this.bubbles = Boolean(init.bubbles);
    this.cancelable = Boolean(init.cancelable);
    this.defaultPrevented = false;
    this.target = init.target || null;
    this.currentTarget = null;
    this.key = init.key || '';
    this.shiftKey = Boolean(init.shiftKey);
    this.ctrlKey = Boolean(init.ctrlKey);
    this.metaKey = Boolean(init.metaKey);
    this.isComposing = Boolean(init.isComposing);
    this._stopped = false;
  }
  preventDefault() {
    if (this.cancelable) this.defaultPrevented = true;
  }
  stopPropagation() {
    this._stopped = true;
  }
}

class MockElement {
  constructor(tagName, ownerDocument) {
    this.tagName = tagName.toUpperCase();
    this.ownerDocument = ownerDocument;
    this.children = [];
    this.parentNode = null;
    this._attrs = new Map();
    this._className = '';
    this.classList = new MockClassList(this);
    this.dataset = {};
    this._textContent = '';
    this._value = '';
    this._selectedIndex = -1;
    this._checked = false;
    this.hidden = false;
    this.disabled = false;
    this.style = {};
    this.scrollTop = 0;
    this.files = [];
    this._listeners = new Map();
  }

  get id() {
    return this._attrs.get('id') || '';
  }
  set id(val) {
    this._attrs.set('id', String(val));
  }

  get className() {
    return this._className;
  }
  set className(val) {
    this._className = String(val || '');
    this._attrs.set('class', this._className);
  }

  get value() {
    if (this.tagName === 'SELECT') {
      const options = this.children.filter((c) => c.tagName === 'OPTION');
      if (!this._value && options.length > 0) {
        if (this._selectedIndex >= 0 && this._selectedIndex < options.length) {
          const opt = options[this._selectedIndex];
          return opt.getAttribute('value') ?? opt.textContent;
        }
        const selected = options.find((c) => c.hasAttribute('selected')) || options[0];
        return selected.getAttribute('value') ?? selected.textContent;
      }
    }
    return this._value;
  }
  set value(v) {
    this._value = String(v ?? '');
    if (this.tagName === 'SELECT') {
      const options = this.children.filter((c) => c.tagName === 'OPTION');
      this._selectedIndex = options.findIndex((c) => (c.getAttribute('value') ?? c.textContent) === this._value);
    }
  }

  get selectedIndex() {
    if (this.tagName !== 'SELECT') return -1;
    const options = this.children.filter((c) => c.tagName === 'OPTION');
    if (options.length === 0) return -1;
    if (this._value) {
      const idx = options.findIndex((c) => (c.getAttribute('value') ?? c.textContent) === this._value);
      if (idx >= 0) return idx;
    }
    if (this._selectedIndex >= 0 && this._selectedIndex < options.length) {
      return this._selectedIndex;
    }
    const attrIdx = options.findIndex((c) => c.hasAttribute('selected'));
    return attrIdx >= 0 ? attrIdx : 0;
  }
  set selectedIndex(idx) {
    if (this.tagName !== 'SELECT') return;
    const options = this.children.filter((c) => c.tagName === 'OPTION');
    const n = Number(idx);
    if (Number.isInteger(n) && n >= 0 && n < options.length) {
      this._selectedIndex = n;
      this._value = options[n].getAttribute('value') ?? options[n].textContent;
    } else {
      this._selectedIndex = -1;
      this._value = '';
    }
  }

  get checked() {
    return this._checked;
  }
  set checked(v) {
    this._checked = Boolean(v);
  }

  get name() {
    return this._attrs.get('name') || '';
  }
  set name(v) {
    this._attrs.set('name', String(v ?? ''));
  }

  setAttribute(name, value) {
    const key = name.toLowerCase();
    const val = String(value ?? '');
    this._attrs.set(key, val);
    if (key === 'class') this._className = val;
    else if (key === 'hidden') this.hidden = true;
    else if (key === 'disabled') this.disabled = true;
    else if (key === 'checked') this._checked = true;
    else if (key === 'value') this._value = val;
    else if (key.startsWith('data-')) this.dataset[toCamelAttr(key)] = val;
  }

  getAttribute(name) {
    const key = name.toLowerCase();
    return this._attrs.has(key) ? this._attrs.get(key) : null;
  }

  hasAttribute(name) {
    return this._attrs.has(name.toLowerCase());
  }

  removeAttribute(name) {
    const key = name.toLowerCase();
    this._attrs.delete(key);
    if (key === 'hidden') this.hidden = false;
    if (key === 'disabled') this.disabled = false;
  }

  appendChild(child) {
    if (child.parentNode) child.parentNode.removeChild(child);
    child.parentNode = this;
    this.children.push(child);
    return child;
  }

  removeChild(child) {
    const idx = this.children.indexOf(child);
    if (idx >= 0) {
      this.children.splice(idx, 1);
      child.parentNode = null;
    }
  }

  remove() {
    if (this.parentNode) this.parentNode.removeChild(this);
  }

  get textContent() {
    if (this.children.length === 0) return this._textContent;
    return this._textContent + this.children.map((c) => c.textContent).join('');
  }
  set textContent(val) {
    this.children = [];
    this._textContent = String(val ?? '');
    if (this.tagName === 'SELECT') {
      this._value = '';
      this._selectedIndex = -1;
    }
  }

  get innerHTML() {
    if (this.children.length === 0) return this._textContent;
    return this.children.map((c) => c.outerHTML).join('');
  }
  set innerHTML(html) {
    this.children = [];
    this._textContent = '';
    if (this.tagName === 'SELECT') {
      this._value = '';
      this._selectedIndex = -1;
    }
    const nodes = parseHtmlNodes(String(html ?? ''), this.ownerDocument);
    for (const node of nodes) {
      if (typeof node === 'string') {
        this._textContent += node;
      } else {
        this.appendChild(node);
      }
    }
    if (this.tagName === 'SELECT') {
      const options = this.children.filter((c) => c.tagName === 'OPTION');
      const idx = options.findIndex((c) => c.hasAttribute('selected'));
      this._selectedIndex = idx >= 0 ? idx : (options.length > 0 ? 0 : -1);
    }
  }

  get outerHTML() {
    const tag = this.tagName.toLowerCase();
    const attrs = [];
    for (const [k, v] of this._attrs.entries()) {
      attrs.push(v === '' ? k : `${k}="${v}"`);
    }
    const open = attrs.length ? `<${tag} ${attrs.join(' ')}>` : `<${tag}>`;
    if (VOID_TAGS.has(tag)) return open;
    return `${open}${this.innerHTML}</${tag}>`;
  }

  querySelector(selector) {
    return this.querySelectorAll(selector)[0] || null;
  }

  querySelectorAll(selector) {
    const parts = String(selector).split(',').map((s) => s.trim()).filter(Boolean);
    const results = [];
    const seen = new Set();

    const walk = (node) => {
      for (const child of node.children) {
        for (const part of parts) {
          if (matchesSelectorChain(child, part, this) && !seen.has(child)) {
            seen.add(child);
            results.push(child);
          }
        }
        walk(child);
      }
    };
    walk(this);
    return results;
  }

  closest(selector) {
    let cur = this;
    while (cur && cur instanceof MockElement) {
      if (matchesSimpleSelectorList(cur, selector)) return cur;
      cur = cur.parentNode;
    }
    return null;
  }

  addEventListener(type, fn) {
    if (!this._listeners.has(type)) this._listeners.set(type, []);
    this._listeners.get(type).push(fn);
  }

  dispatchEvent(event) {
    if (!event.target) event.target = this;
    let cur = this;
    while (cur) {
      const list = cur._listeners?.get(event.type) || [];
      event.currentTarget = cur;
      for (const fn of list) {
        fn.call(cur, event);
      }
      if (!event.bubbles || event._stopped) break;
      cur = cur.parentNode || (cur !== this.ownerDocument ? this.ownerDocument : null);
    }
    return !event.defaultPrevented;
  }

  focus() {}
  click() {
    this.dispatchEvent(new MockEvent('click', { bubbles: true, cancelable: true, target: this }));
  }
  setSelectionRange() {}
}

function matchesSimpleSelectorList(el, selector) {
  return selector.split(',').map((s) => s.trim()).filter(Boolean).some((s) => matchesCompound(el, s));
}

function matchesSelectorChain(el, chain, rootBoundary) {
  const tokens = chain.trim().split(/\s+/);
  if (!matchesCompound(el, tokens[tokens.length - 1])) return false;
  if (tokens.length === 1) return true;
  let cur = el.parentNode;
  for (let i = tokens.length - 2; i >= 0; i--) {
    while (cur && cur !== rootBoundary && !matchesCompound(cur, tokens[i])) {
      cur = cur.parentNode;
    }
    if (!cur || cur === rootBoundary) return false;
    cur = cur.parentNode;
  }
  return true;
}

function matchesCompound(el, compound) {
  let rest = compound.trim();
  if (!rest) return false;

  const attrMatches = [];
  rest = rest.replace(/\[([^\]]+)\]/g, (_, inner) => {
    attrMatches.push(inner);
    return '';
  });

  const idMatches = [];
  rest = rest.replace(/#([A-Za-z0-9_-]+)/g, (_, id) => {
    idMatches.push(id);
    return '';
  });

  const classMatches = [];
  rest = rest.replace(/\.([A-Za-z0-9_-]+)/g, (_, cls) => {
    classMatches.push(cls);
    return '';
  });

  const tag = rest.trim();
  if (tag && tag !== '*' && el.tagName !== tag.toUpperCase()) return false;
  for (const id of idMatches) if (el.id !== id) return false;
  for (const cls of classMatches) if (!el.classList.contains(cls)) return false;

  for (const attrExpr of attrMatches) {
    const eq = attrExpr.indexOf('=');
    if (eq < 0) {
      if (!el.hasAttribute(attrExpr.trim())) return false;
    } else {
      const k = attrExpr.slice(0, eq).trim();
      const v = attrExpr.slice(eq + 1).trim().replace(/^["']|["']$/g, '');
      if (el.getAttribute(k) !== v) return false;
    }
  }
  return true;
}

function parseHtmlNodes(html, doc) {
  const stack = [{ children: [], text: '' }];
  const tokenRe = /<!--[\s\S]*?-->|<\/([a-zA-Z0-9-]+)\s*>|<([a-zA-Z0-9-]+)([^>]*?)\s*(\/?)>|([^<]+)/g;
  let match;
  while ((match = tokenRe.exec(html)) !== null) {
    if (match[1]) {
      const closeTag = match[1].toUpperCase();
      if (stack.length > 1) {
        const top = stack.pop();
        if (top.el && top.el.tagName === closeTag) {
          if (top.text && top.el.children.length === 0) {
            top.el._textContent = decodeHtmlEntities(top.text);
          }
        }
      }
    } else if (match[2]) {
      const tag = match[2].toLowerCase();
      const attrRaw = match[3] || '';
      const selfClose = Boolean(match[4]) || VOID_TAGS.has(tag);
      const el = new MockElement(tag, doc);
      const attrRe = /([a-zA-Z0-9_:-]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+)))?/g;
      let am;
      while ((am = attrRe.exec(attrRaw)) !== null) {
        const val = am[2] ?? am[3] ?? am[4] ?? '';
        el.setAttribute(am[1], decodeHtmlEntities(val));
      }

      const parentFrame = stack[stack.length - 1];
      if (parentFrame.el) parentFrame.el.appendChild(el);
      else parentFrame.children.push(el);

      if (!selfClose) {
        stack.push({ el, children: el.children, text: '' });
      }
    } else if (match[5]) {
      const top = stack[stack.length - 1];
      top.text += match[5];
      if (!top.el) top.children.push(decodeHtmlEntities(match[5]));
    }
  }
  return stack[0].children;
}

export function createRendererSandbox(options = {}) {
  const { scripts: indexScripts } = parseDesktopIndexHtml();
  const initialSettings = options.initialSettings || {
    mcp: { autoStart: true },
    other: { startPage: 'commander', autoUpdate: true, logLevel: 'info', eyeCare: false, storeScope: '全部店铺 (4)', theme: 'dark' },
  };
  const apiRequestHandler = options.apiRequestHandler || (async () => ({ ok: true, status: 200, body: { success: true, data: {} } }));

  const storageMap = new Map();
  const doc = {
    _listeners: new Map(),
    body: null,
    createElement(tag) {
      return new MockElement(tag, doc);
    },
    getElementById(id) {
      return this.body.querySelector(`#${id}`);
    },
    querySelector(sel) {
      return this.body.querySelector(sel);
    },
    querySelectorAll(sel) {
      return this.body.querySelectorAll(sel);
    },
    addEventListener(type, fn) {
      if (!this._listeners.has(type)) this._listeners.set(type, []);
      this._listeners.get(type).push(fn);
    },
    dispatchEvent(event) {
      if (!event.target) event.target = this.body;
      event.currentTarget = this;
      const list = this._listeners.get(event.type) || [];
      for (const fn of list) fn.call(this, event);
      return !event.defaultPrevented;
    },
  };

  doc.body = new MockElement('body', doc);
  for (const id of ['loginScene', 'appRoot', 'drawerRoot', 'modalRoot', 'toastRoot']) {
    const el = new MockElement(id === 'loginScene' ? 'main' : 'div', doc);
    el.id = id;
    if (id === 'appRoot') el.hidden = true;
    doc.body.appendChild(el);
  }

  const windowListeners = new Map();
  const timers = new Set();

  class MockCustomEvent extends MockEvent {
    constructor(type, init = {}) {
      super(type, init);
      this.detail = init.detail !== undefined ? init.detail : null;
    }
  }

  const windowObj = {
    document: doc,
    Event: MockEvent,
    CustomEvent: MockCustomEvent,
    localStorage: {
      getItem: (k) => (storageMap.has(k) ? storageMap.get(k) : null),
      setItem: (k, v) => storageMap.set(k, String(v)),
      removeItem: (k) => storageMap.delete(k),
    },
    confirm: () => true,
    alert: () => {},
    requestAnimationFrame: (fn) => {
      const id = setTimeout(() => fn(Date.now()), 0);
      timers.add(id);
      return id;
    },
    addEventListener(type, fn) {
      if (!windowListeners.has(type)) windowListeners.set(type, []);
      windowListeners.get(type).push(fn);
    },
    dispatchEvent(event) {
      const list = windowListeners.get(event.type) || [];
      for (const fn of list) fn.call(windowObj, event);
      return true;
    },
    desktop: {
      apiGet: (apiPath) => apiRequestHandler('GET', apiPath, null),
      apiRequest: (method, apiPath, body) => apiRequestHandler(method, apiPath, body),
      settingsLoad: async () => structuredClone(initialSettings),
      settingsSave: async (next) => ({ ok: true, settings: next }),
      dataDir: async () => '',
      version: async () => '2.6.0',
      setWindowMode: async () => {},
      minimize: async () => {},
      maximize: async () => {},
      close: async () => {},
      openPath: async () => {},
      onAuthExpired: () => () => {},
    },
  };

  const sandbox = {
    window: windowObj,
    document: doc,
    localStorage: windowObj.localStorage,
    Event: MockEvent,
    CustomEvent: MockCustomEvent,
    console,
    setTimeout: (fn, ms, ...args) => {
      const id = setTimeout(fn, ms, ...args);
      timers.add(id);
      return id;
    },
    clearTimeout: (id) => {
      timers.delete(id);
      clearTimeout(id);
    },
    setInterval: (fn, ms, ...args) => {
      const id = setInterval(fn, ms, ...args);
      timers.add(id);
      return id;
    },
    clearInterval: (id) => {
      timers.delete(id);
      clearInterval(id);
    },
    requestAnimationFrame: windowObj.requestAnimationFrame,
    URL,
    URLSearchParams,
    Date,
    Math,
    JSON,
    Set,
    Map,
    Array,
    Object,
    String,
    Number,
    Boolean,
    Promise,
  };
  windowObj.window = windowObj;
  sandbox.self = windowObj;

  const context = vm.createContext(sandbox);
  const rendererDir = path.join(DESKTOP_UI_DIR, 'renderer');

  // Execute all renderer view scripts in index.html order except app.js (which drives the login form)
  const scriptsToRun = indexScripts.filter((s) => !s.endsWith('app.js'));
  for (const rel of scriptsToRun) {
    const filePath = path.resolve(rendererDir, rel);
    const code = fs.readFileSync(filePath, 'utf8');
    vm.runInContext(code, context, { filename: filePath });
  }

  return {
    window: windowObj,
    document: doc,
    loadedScripts: scriptsToRun,
    async enterApp(user = { account: 'admin', name: '管理员', role: 'admin' }) {
      await windowObj.DesktopApp.enter(user);
      await new Promise((r) => setTimeout(r, 20));
    },
    click(selector) {
      const el = doc.querySelector(selector);
      if (!el) throw new Error(`Element not found for selector '${selector}'.`);
      el.click();
      return el;
    },
    navigateTo(viewKey) {
      return this.click(`[data-view="${viewKey}"]`);
    },
    changeValue(selector, value) {
      const el = doc.querySelector(selector);
      if (!el) throw new Error(`Element not found for selector '${selector}'.`);
      el.value = value;
      el.dispatchEvent(new MockEvent('change', { bubbles: true, target: el }));
      return el;
    },
    inputText(selector, value) {
      const el = doc.querySelector(selector);
      if (!el) throw new Error(`Element not found for selector '${selector}'.`);
      el.value = value;
      el.dispatchEvent(new MockEvent('input', { bubbles: true, target: el }));
      el.dispatchEvent(new MockEvent('change', { bubbles: true, target: el }));
      return el;
    },
    submitForm(selector) {
      const el = doc.querySelector(selector);
      if (!el) throw new Error(`Form not found for selector '${selector}'.`);
      el.dispatchEvent(new MockEvent('submit', { bubbles: true, cancelable: true, target: el }));
      return el;
    },
    getToastTexts() {
      const root = doc.getElementById('toastRoot');
      if (!root) return [];
      if (root.children.length === 0) {
        const t = root.textContent.trim();
        return t ? [t] : [];
      }
      return root.children.map((c) => c.textContent.trim()).filter(Boolean);
    },
    getCrumbText() {
      return doc.getElementById('crumb')?.textContent || '';
    },
    getAppMainHtml() {
      return doc.getElementById('appMain')?.innerHTML || '';
    },
    getStoreScopeOptions() {
      const sel = doc.getElementById('storeScope');
      if (!sel) return [];
      return sel.children.filter((c) => c.tagName === 'OPTION').map((c) => c.textContent);
    },
    dispose() {
      try {
        windowObj.DesktopApp?.leave?.();
      } catch {
        // ignore
      }
      for (const id of timers) {
        clearTimeout(id);
        clearInterval(id);
      }
      timers.clear();
    },
  };
}
