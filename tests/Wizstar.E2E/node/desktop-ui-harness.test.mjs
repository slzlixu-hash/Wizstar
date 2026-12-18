import test from 'node:test';
import assert from 'node:assert/strict';
import {
  loadApiProxyWithBase,
  createIpcMainStub,
  createMockApiServer,
  parseDesktopIndexHtml,
  createRendererSandbox,
} from './desktop-ui-harness.mjs';

test('api-proxy strips proxy env vars for loopback API_BASE and injects Bearer token', async () => {
  const prevHttpProxy = process.env.HTTP_PROXY;
  const prevHttpsProxy = process.env.HTTPS_PROXY;
  process.env.HTTP_PROXY = 'http://127.0.0.1:9999';
  process.env.HTTPS_PROXY = 'http://127.0.0.1:9999';

  const mockApi = await createMockApiServer();
  try {
    const proxy = loadApiProxyWithBase(mockApi.baseUrl);
    assert.equal(proxy.API_BASE, mockApi.baseUrl);
    assert.equal(process.env.HTTP_PROXY, undefined);
    assert.equal(process.env.HTTPS_PROXY, undefined);
    assert.match(process.env.NO_PROXY || '', /127\.0\.0\.1/);

    proxy.setAuthToken('wz1.test.token');
    assert.equal(proxy.getAuthToken(), 'wz1.test.token');

    const health = await proxy.callApi('GET', '/api/health');
    assert.equal(health.ok, true);
    assert.equal(health.status, 200);
    assert.equal(health.body.success, true);
    assert.equal(mockApi.requests[0].headers.authorization, 'Bearer wz1.test.token');

    proxy.clearAuthToken();
    assert.equal(proxy.getAuthToken(), '');
  } finally {
    await mockApi.close();
    if (prevHttpProxy === undefined) delete process.env.HTTP_PROXY;
    else process.env.HTTP_PROXY = prevHttpProxy;
    if (prevHttpsProxy === undefined) delete process.env.HTTPS_PROXY;
    else process.env.HTTPS_PROXY = prevHttpsProxy;
  }
});

test('api-proxy rejects path traversal, non-/api/ paths, and disallowed HTTP methods', async () => {
  const proxy = loadApiProxyWithBase('http://127.0.0.1:59999');

  const badMethod = await proxy.callApi('PATCH', '/api/health');
  assert.equal(badMethod.ok, false);
  assert.equal(badMethod.status, 0);

  for (const badPath of ['/healthz', '/api/../etc/passwd', '/api/foo\\bar', '/api/http://evil.com', 'http://127.0.0.1:5301/api/health']) {
    const res = await proxy.callApi('GET', badPath);
    assert.equal(res.ok, false, `Expected rejection for path: ${badPath}`);
    assert.equal(res.status, 0);
  }
});

test('api-proxy isLongRunningApiPath matches long-timeout POST endpoints and registerApiProxy fires onUnauthorized on 401', async () => {
  const mockApi = await createMockApiServer((req, { sendJson }) => {
    if (req.url === '/api/business/shops') {
      sendJson(401, { success: false, data: null, error: { code: 41001, message: 'Unauthorized', traceId: 't1' }, traceId: 't1' });
      return true;
    }
    return false;
  });

  try {
    const proxy = loadApiProxyWithBase(mockApi.baseUrl);
    assert.equal(proxy.isLongRunningApiPath('/api/agents/scout/chat'), true);
    assert.equal(proxy.isLongRunningApiPath('/api/mcp/servers/wxshop/probe'), true);
    assert.equal(proxy.isLongRunningApiPath('/api/business/shops'), false);

    // GAP-10 regression: Sourcing & Compass long-running POST endpoints must match long-timeout patterns
    const sourcingCompassRoutes = [
      '/api/agents/scout/selection-candidates/fetch',
      '/api/agents/scout/selection-candidates/fetch?taskId=1',
      '/api/business/sourcing/search-suppliers',
      '/api/business/sourcing/search-suppliers?mode=image',
      '/api/business/sourcing/compass/search-words',
      '/api/business/sourcing/compass/word-products',
    ];
    for (const route of sourcingCompassRoutes) {
      assert.equal(proxy.isLongRunningApiPath(route), true, `Expected isLongRunningApiPath('${route}') === true`);
    }

    const ipc = createIpcMainStub();
    let unauthorizedCount = 0;
    proxy.registerApiProxy(ipc, {
      onUnauthorized() {
        unauthorizedCount += 1;
      },
    });

    assert.equal(ipc.has('api:get'), true);
    assert.equal(ipc.has('api:request'), true);

    // Without authToken, 401 should NOT trigger onUnauthorized
    const unauthRes = await ipc.invoke('api:get', '/api/business/shops');
    assert.equal(unauthRes.status, 401);
    assert.equal(unauthorizedCount, 0);

    // With authToken, 401 MUST trigger onUnauthorized
    proxy.setAuthToken('wz1.expired.sig');
    const expiredRes = await ipc.invoke('api:request', { method: 'GET', path: '/api/business/shops' });
    assert.equal(expiredRes.status, 401);
    assert.equal(unauthorizedCount, 1);
  } finally {
    await mockApi.close();
  }
});

test('DesktopUI index.html CSP and renderer scripts boot in sandbox and route navigation views', async () => {
  const { cspDirectives, scripts } = parseDesktopIndexHtml();
  assert.ok(cspDirectives['default-src']?.includes("'self'"));
  assert.ok(cspDirectives['script-src']?.includes("'self'"));
  assert.ok(scripts.includes('./main-ui.js'));

  const mockApi = await createMockApiServer();
  const proxy = loadApiProxyWithBase(mockApi.baseUrl);
  proxy.setAuthToken('wz1.sandbox.token');

  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => proxy.callApi(method, apiPath, body),
  });

  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    assert.ok(sandbox.getStoreScopeOptions().length >= 1);

    sandbox.navigateTo('sourcing');
    assert.match(sandbox.getCrumbText(), /选品/);

    sandbox.navigateTo('stores');
    assert.match(sandbox.getCrumbText(), /店铺管理/);
    assert.ok(sandbox.getAppMainHtml().length > 0);

    sandbox.navigateTo('studio');
    assert.match(sandbox.getCrumbText(), /内容制作工坊/);

    sandbox.navigateTo('listing');
    assert.match(sandbox.getCrumbText(), /多平台上架/);

    sandbox.changeValue('#storeScope', '全部店铺 (4)');
    assert.equal(sandbox.document.getElementById('storeScope').value, '全部店铺 (4)');
  } finally {
    sandbox.dispose();
    await mockApi.close();
  }
});

test('parseDesktopIndexHtml handles arbitrary attribute orders (defer/async/reversed meta) and MockElement resets select state on innerHTML replace', () => {
  const syntheticHtml = `<!doctype html>
  <html>
    <head>
      <meta content="default-src 'self'; script-src 'self' https://example.com" http-equiv="Content-Security-Policy" />
    </head>
    <body>
      <!-- <script src="./commented-out.js"></script> -->
      <script defer src="./first-defer.js"></script>
      <script type="module" async src='./second-async.js'></script>
    </body>
  </html>`;

  const parsed = parseDesktopIndexHtml(syntheticHtml);
  assert.deepEqual(parsed.cspDirectives['default-src'], ["'self'"]);
  assert.deepEqual(parsed.cspDirectives['script-src'], ["'self'", 'https://example.com']);
  assert.deepEqual(parsed.scripts, ['./first-defer.js', './second-async.js']);

  const sandbox = createRendererSandbox();
  try {
    const sel = sandbox.document.createElement('select');
    sel.innerHTML = '<option value="a">A</option><option value="b" selected>B</option>';
    assert.equal(sel.value, 'b');
    assert.equal(sel.selectedIndex, 1);

    sel.value = 'b';
    sel.innerHTML = '<option value="x">X</option><option value="y">Y</option>';
    assert.equal(sel.value, 'x');
    assert.equal(sel.selectedIndex, 0);

    sel.innerHTML = '<option value="m">M</option><option value="n" selected>N</option>';
    assert.equal(sel.value, 'n');
    assert.equal(sel.selectedIndex, 1);
  } finally {
    sandbox.dispose();
  }
});

test('GAP-10: api-proxy callApi assigns >=300s AbortSignal.timeout for Sourcing/Compass POST routes and >=720s for 9-rank fetch', async () => {
  const mockApi = await createMockApiServer((req, { sendJson }) => {
    sendJson(200, { success: true, data: { path: req.url }, error: null, traceId: 'gap10' });
    return true;
  });

  const originalTimeout = AbortSignal.timeout;
  const capturedTimeouts = [];
  AbortSignal.timeout = (ms) => {
    capturedTimeouts.push(ms);
    return originalTimeout.call(AbortSignal, ms);
  };

  try {
    const proxy = loadApiProxyWithBase(mockApi.baseUrl);
    proxy.setAuthToken('wz1.gap10.token');

    const cases = [
      { method: 'POST', path: '/api/agents/scout/selection-candidates/fetch', minMs: 720_000 },
      { method: 'POST', path: '/api/agents/scout/selection-candidates/fetch?force=1', minMs: 720_000 },
      { method: 'POST', path: '/api/business/sourcing/search-suppliers', minMs: 300_000 },
      { method: 'POST', path: '/api/business/sourcing/compass/search-words', minMs: 300_000 },
      { method: 'POST', path: '/api/business/sourcing/compass/word-products', minMs: 300_000 },
      { method: 'POST', path: '/api/business/sourcing/batch-source', minMs: 300_000 },
      { method: 'POST', path: '/api/business/shops', exactMs: 30_000 },
      { method: 'GET', path: '/api/business/selection-candidates', exactMs: 15_000 },
    ];

    for (const c of cases) {
      if (c.method === 'POST') {
        assert.equal(
          proxy.isLongRunningApiPath(c.path),
          Boolean(c.minMs),
          `isLongRunningApiPath('${c.path}') mismatch`,
        );
      }
      capturedTimeouts.length = 0;
      const res = await proxy.callApi(c.method, c.path, c.method === 'POST' ? {} : null);
      assert.equal(res.ok, true);
      assert.equal(capturedTimeouts.length, 1);
      if (c.minMs !== undefined) {
        assert.ok(
          capturedTimeouts[0] >= c.minMs,
          `Expected ${c.method} ${c.path} timeout >= ${c.minMs}ms, got ${capturedTimeouts[0]}ms`,
        );
      }
      if (c.exactMs !== undefined) {
        assert.equal(
          capturedTimeouts[0],
          c.exactMs,
          `Expected ${c.method} ${c.path} timeout === ${c.exactMs}ms, got ${capturedTimeouts[0]}ms`,
        );
      }
    }
  } finally {
    AbortSignal.timeout = originalTimeout;
    await mockApi.close();
  }
});

test('DesktopUI renders Accio-style Expert Hub, 4-Tab Settings Modal, Dual-Mode Creator, and long architect timeout', async () => {
  const { scripts } = parseDesktopIndexHtml();
  assert.ok(scripts.includes('./expert-ui.js'));

  const mockAgents = [
    {
      key: 'commander',
      name: 'commander',
      displayName: '指挥官',
      description: '团队统筹调度中心',
      category: '团队调度',
      style: '专业',
      tone: 'violet',
      enabled: true,
      builtin: true,
      allowedTools: ['*'],
      maxSteps: 10,
      quickPrompts: ['协调全链路选品'],
    },
    {
      key: 'sourcing',
      name: 'sourcing',
      displayName: '1688 采购专家',
      description: '寻找源头工厂与起批比价',
      category: '供应链采购',
      style: '专业',
      tone: 'green',
      enabled: true,
      builtin: true,
      allowedTools: ['mcp-1688.*'],
      maxSteps: 8,
    },
  ];

  const mockApi = await createMockApiServer((req, { sendJson }) => {
    const pathname = req.url.split('?')[0];
    if (pathname === '/api/agents' && req.method === 'GET') {
      sendJson(200, { success: true, data: mockAgents, error: null, traceId: 'exp-1' });
      return true;
    }
    if (pathname === '/api/agents/templates') {
      sendJson(200, {
        success: true,
        data: [
          {
            key: 'tpl-1688',
            displayName: '跨境比价专员',
            category: '供应链采购',
            style: '精准',
            tone: 'green',
            description: '一键对比 1688 源头工厂',
            recommendedPlugins: [{ id: 'mcp-1688', name: '1688 采购' }],
            recommendedSkills: ['price-sop'],
          },
        ],
        error: null,
        traceId: 'exp-2',
      });
      return true;
    }
    if (pathname === '/api/agents/sourcing' && req.method === 'GET') {
      sendJson(200, { success: true, data: { ...mockAgents[1], systemPrompt: '你是采购专家。' }, error: null, traceId: 'exp-3' });
      return true;
    }
    if (pathname.endsWith('/plugins')) {
      sendJson(200, {
        success: true,
        data: {
          plugins: [
            { id: 'mcp-1688', name: '1688 采购', kind: 'mcp', description: '搜索商品与工厂', status: 'connected', toolCount: 6, enabled: true },
          ],
        },
        error: null,
        traceId: 'exp-4',
      });
      return true;
    }
    if (pathname === '/api/skills') {
      sendJson(200, {
        success: true,
        data: {
          skills: [],
          directory: [{ code: 'price-sop', name: '比价谈判 SOP', category: '供应链采购', description: '对比至少3家工厂报价' }],
        },
        error: null,
        traceId: 'exp-5',
      });
      return true;
    }
    return false;
  });

  const proxy = loadApiProxyWithBase(mockApi.baseUrl);
  assert.equal(proxy.isLongRunningApiPath('/api/agents/architect/chat'), true);
  proxy.setAuthToken('wz1.expert.token');

  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => proxy.callApi(method, apiPath, body),
  });

  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('agents');
    await new Promise((r) => setTimeout(r, 30));

    const hubHtml = sandbox.getAppMainHtml();
    assert.match(hubHtml, /exp-hub-shell/);
    assert.match(hubHtml, /1688 采购专家/);
    assert.match(hubHtml, /对话创建/);
    assert.match(hubHtml, /引导创建/);
    assert.match(hubHtml, /高级运维视图/);

    await sandbox.window.ExpertUI.openSettingsModal('sourcing', 'identity');
    await new Promise((r) => setTimeout(r, 30));
    const modalHtml = sandbox.document.getElementById('modalRoot').innerHTML;
    assert.match(modalHtml, /exp-modal-xl/);
    assert.match(modalHtml, /身份/);
    assert.match(modalHtml, /插件/);
    assert.match(modalHtml, /技能/);
    assert.match(modalHtml, /核心文件/);
    assert.match(modalHtml, /1688 采购专家/);

    await sandbox.window.ExpertUI.openCreatorModal('chat');
    await new Promise((r) => setTimeout(r, 30));
    const creatorHtml = sandbox.document.getElementById('modalRoot').innerHTML;
    assert.match(creatorHtml, /exp-creator-chat-grid/);
    assert.match(creatorHtml, /引导页创建/);
  } finally {
    sandbox.dispose();
    await mockApi.close();
  }
});
