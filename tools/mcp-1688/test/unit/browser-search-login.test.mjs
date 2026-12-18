'use strict';

import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import test from 'node:test';

import { stealthPlugin, getLaunchOptions, applyStealthInitScripts } from '../../src/browser.js';
import { createOfferCapture, readSearchMtopRequestMeta, SEARCH_APP_ID } from '../../src/capture.js';
import { searchProducts, SEARCH_WARMUP_URL, buildSearchUrl } from '../../src/tools/search.js';
import { login, checkLogin, MY_ALIBABA_CHECK_URL, YOUYUAN_CHECK_URL, OFFER_SEARCH_CHECK_URL } from '../../src/tools/login.js';

function createMockPage({
  initialUrl = 'about:blank',
  hasSearchInput = true,
  navigateOnEnter = true,
  navigateOnButton = false,
  hasPopupClose = false,
  hasSortControl = true,
  gotoUrlTransform,
} = {}) {
  const emitter = new EventEmitter();
  let currentUrl = initialUrl;
  const events = [];
  const typedCalls = [];

  const makeLocator = (selector) => ({
    first() {
      const isInput = selector.includes('keywords') || selector.includes('placeholder');
      const isButton = selector.includes('搜索') || selector.includes('submit');
      const isPopup = selector.includes('close') || selector.includes('dialog');
      const visible =
        (isPopup && hasPopupClose) ||
        (!isPopup && isInput && hasSearchInput) ||
        (!isPopup && isButton && !isInput);
      return {
        async isVisible() {
          return visible;
        },
        async isEnabled() {
          return visible;
        },
        async click() {
          events.push(`click:${selector}`);
          if (isButton && !isInput && navigateOnButton) {
            currentUrl = 'https://s.1688.com/selloffer/offer_search.htm?keywords=btn';
          }
        },
      };
    },
  });

  const page = {
    url: () => currentUrl,
    isClosed: () => false,
    on: (ev, fn) => emitter.on(ev, fn),
    off: (ev, fn) => emitter.off(ev, fn),
    emit: (ev, payload) => emitter.emit(ev, payload),
    async goto(url) {
      events.push(`goto:${url}`);
      currentUrl = gotoUrlTransform ? gotoUrlTransform(url) : url;
    },
    locator: (selector) => makeLocator(selector),
    getByText: (label) => ({
      first() {
        return {
          async isVisible() {
            return hasSortControl;
          },
          async isEnabled() {
            return hasSortControl;
          },
          async click() {
            events.push(`sortClick:${label}`);
          },
        };
      },
    }),
    keyboard: {
      async press(key) {
        events.push(`key:${key}`);
        if (key === 'Enter' && navigateOnEnter) {
          currentUrl = 'https://s.1688.com/selloffer/offer_search.htm?keywords=enter';
        }
      },
      async type(text, opts) {
        typedCalls.push({ text, opts });
        events.push(`type:${text}`);
      },
    },
  };

  return { page, events, typedCalls, setUrl: (u) => (currentUrl = u) };
}

test('browser.js：stealth 禁用 iframe.contentWindow 与 media.codecs、无重复 AutomationControlled 参数且注入中文 navigator.languages', async () => {
  assert.equal(stealthPlugin.enabledEvasions.has('iframe.contentWindow'), false);
  assert.equal(stealthPlugin.enabledEvasions.has('media.codecs'), false);
  assert.equal(stealthPlugin.enabledEvasions.has('navigator.webdriver'), true);

  const launchOpts = getLaunchOptions({ headless: true, channel: 'chrome' });
  assert.equal(launchOpts.headless, true);
  assert.equal(launchOpts.channel, 'chrome');
  assert.equal(launchOpts.locale, 'zh-CN');
  assert.equal(launchOpts.timezoneId, 'Asia/Shanghai');
  assert.equal(launchOpts.args, undefined);

  const scripts = [];
  const fakeCtx = {
    async addInitScript(fn) {
      scripts.push(fn);
    },
  };
  await applyStealthInitScripts(fakeCtx);
  assert.equal(scripts.length, 1);

  const originalNavigator = globalThis.navigator;
  const fakeNav = {};
  Object.defineProperty(globalThis, 'navigator', { value: fakeNav, configurable: true });
  try {
    scripts[0]();
    assert.deepEqual(fakeNav.languages, ['zh-CN', 'zh', 'en']);
  } finally {
    Object.defineProperty(globalThis, 'navigator', { value: originalNavigator, configurable: true });
  }
});

test('search.js：先预热 www.1688.com 与关闭弹窗，再挂载 capture 并从首页搜索框键入提交（不冷跳 offer_search）', async () => {
  const { page, events, typedCalls } = createMockPage({
    hasSearchInput: true,
    navigateOnEnter: true,
    hasPopupClose: true,
  });

  const captureCalls = [];
  const sleepCalls = [];
  const fakeOffers = [{ offerId: '900001', title: '宠物卫衣' }];

  const result = await searchProducts(
    { query: '宠物衣服', max: 5, sort: 'relevance' },
    {
      withPageFn: (fn) => fn(page),
      sleepFn: async (ms) => {
        sleepCalls.push(ms);
        events.push(`sleep:${ms}`);
      },
      randomFn: () => 0.5,
      createOfferCaptureFn: (p, opts) => {
        events.push('attachCapture');
        captureCalls.push({ page: p, opts });
        return {
          async wait() {
            return fakeOffers;
          },
          dispose() {
            events.push('disposeCapture');
          },
        };
      },
    },
  );

  // 1) 必须先访问 www.1688.com 并睡眠 1500ms、处理弹窗，然后才挂载 capture
  assert.equal(events[0], `goto:${SEARCH_WARMUP_URL}`);
  assert.ok(sleepCalls.includes(1500));
  const warmupIdx = events.indexOf(`goto:${SEARCH_WARMUP_URL}`);
  const escIdx = events.indexOf('key:Escape');
  const attachIdx = events.indexOf('attachCapture');
  const typeIdx = events.indexOf('type:宠物衣服');
  assert.ok(warmupIdx >= 0 && escIdx > warmupIdx);
  assert.ok(attachIdx > escIdx, 'capture 必须在预热与关弹窗之后挂载');
  assert.ok(typeIdx > attachIdx, '键入提交必须在 capture 挂载之后');

  // 2) 打字延迟在 50 + [0, 40) 区间（random=0.5 -> 70ms）
  assert.equal(typedCalls.length, 1);
  assert.equal(typedCalls[0].text, '宠物衣服');
  assert.equal(typedCalls[0].opts.delay, 70);

  // 3) 首页提交成功时不得冷跳 offer_search.htm
  const offerGotoCalls = events.filter((e) => e.startsWith('goto:https://s.1688.com/selloffer/offer_search.htm'));
  assert.equal(offerGotoCalls.length, 0);

  assert.equal(captureCalls[0].opts.requireAppId, SEARCH_APP_ID);
  assert.equal(captureCalls[0].opts.requireMethod, 'getOfferList');
  assert.equal(captureCalls[0].opts.requireSortType, undefined);
  assert.equal(result.total, 1);
  assert.equal(result.offers[0].offerId, '900001');
});

test('search.js：首页找不到搜索框时回退到 GBK offer_search.htm；sort 传入时点击排序并校验 sortType', async () => {
  // 1) 首页无搜索框 -> 回退直达 offer_search.htm
  const fallbackMock = createMockPage({ hasSearchInput: false });
  const fallbackRes = await searchProducts(
    { query: '宠物衣服', max: 3, sort: 'relevance' },
    {
      withPageFn: (fn) => fn(fallbackMock.page),
      sleepFn: async () => {},
      createOfferCaptureFn: () => ({
        async wait() {
          return [{ offerId: '900002', title: '回退结果' }];
        },
        dispose() {},
      }),
    },
  );
  assert.equal(fallbackMock.events[0], `goto:${SEARCH_WARMUP_URL}`);
  assert.ok(fallbackMock.events.includes(`goto:${buildSearchUrl('宠物衣服', 'relevance')}`));
  assert.equal(fallbackRes.offers[0].offerId, '900002');

  // 2) price-asc 排序 -> 首页提交后点击“价格”排序，并要求 va_price_asc
  const sortMock = createMockPage({ hasSearchInput: true, navigateOnEnter: true, hasSortControl: true });
  let seenCaptureOpts = null;
  await searchProducts(
    { query: '宠物衣服', max: 3, sort: 'price-asc' },
    {
      withPageFn: (fn) => fn(sortMock.page),
      sleepFn: async () => {},
      randomFn: () => 0,
      createOfferCaptureFn: (_p, opts) => {
        seenCaptureOpts = opts;
        return {
          async wait() {
            return [{ offerId: '900003', title: '排序结果' }];
          },
          dispose() {},
        };
      },
    },
  );
  assert.ok(sortMock.events.includes('sortClick:价格'));
  assert.equal(seenCaptureOpts.requireSortType, 'va_price_asc');
  assert.equal(
    sortMock.events.filter((e) => e.startsWith('goto:https://s.1688.com/selloffer/offer_search.htm')).length,
    0,
  );
});

test('capture.js：带 requireSortType 时忽略未排序响应并只捕获目标 sortType 的 mtop 结果', async () => {
  const { page } = createMockPage();
  const cap = createOfferCapture(page, {
    requireAppId: SEARCH_APP_ID,
    requireMethod: 'getOfferList',
    requireSortType: 'va_price_asc',
  });

  const makeUrl = (paramsObj, appId = SEARCH_APP_ID) => {
    const data = encodeURIComponent(JSON.stringify({ appId, params: JSON.stringify(paramsObj) }));
    return `https://h5api.m.1688.com/h5/mtop.relationrecommend.wirelessrecommend.recommend/2.0/?data=${data}`;
  };
  const makeResp = (url, offerId) => ({
    url: () => url,
    async text() {
      return `mtopjsonp1(${JSON.stringify({
        data: { data: { OFFER: { items: [{ data: { offerId, title: `商品${offerId}` } }] } } },
      })})`;
    },
  });

  const meta = readSearchMtopRequestMeta(makeUrl({ method: 'getOfferList', sortType: 'va_price_asc' }));
  assert.deepEqual(meta, { appId: SEARCH_APP_ID, method: 'getOfferList', sortType: 'va_price_asc' });

  // 首页提交触发的默认排序响应应被忽略
  page.emit('response', makeResp(makeUrl({ method: 'getOfferList' }), '111111'));
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(cap.offers().length, 0);

  // 点击价格排序后的响应应被捕获
  page.emit('response', makeResp(makeUrl({ method: 'getOfferList', sortType: 'va_price_asc' }), '222222'));
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(cap.offers().length, 1);
  assert.equal(cap.offers()[0].offerId, '222222');
  cap.dispose();
});

test('login.js：先调用 closeBrowser() 释放 PROFILE_DIR 锁再开有头浏览器，并检查 youyuan 与 offer_search.htm', async () => {
  const trace = [];
  const makeLoginDeps = (punishOnSearch = false) => {
    let url = 'about:blank';
    let loginPoll = 0;
    const mockPage = {
      url: () => url,
      isClosed: () => false,
      async goto(target) {
        trace.push(`goto:${target}`);
        if (target.includes('login.1688.com')) {
          url = target;
        } else if (target === YOUYUAN_CHECK_URL) {
          url = 'https://air.1688.com/kapp/1688-search/pc-image-search/index.html';
        } else if (target === OFFER_SEARCH_CHECK_URL) {
          url = punishOnSearch
            ? 'https://s.1688.com/selloffer/offer_search.htm/_____tmd_____/punish?x5secdata=abc'
            : target;
        }
      },
    };
    const mockCtx = {
      pages: () => [mockPage],
      async close() {
        trace.push('ctx.close');
      },
    };
    return {
      serializeFn: (fn) => {
        trace.push('serialize');
        return fn();
      },
      closeBrowserFn: async () => {
        trace.push('closeBrowser');
      },
      chromiumObj: {
        async launchPersistentContext(dir, opts) {
          trace.push(`launch:headless=${opts.headless}:dir=${dir}`);
          return mockCtx;
        },
      },
      applyStealthInitScriptsFn: async (ctx) => {
        trace.push('applyStealth');
        return ctx;
      },
      sleepFn: async () => {
        loginPoll += 1;
        if (loginPoll === 1 && url.includes('login.1688.com')) {
          url = 'https://www.1688.com/';
        }
      },
      profileDir: 'C:\\fake-profile',
      channel: 'chrome',
      challengeTimeoutMs: 10,
    };
  };

  // 1) 两者都通过
  const okRes = await login({ timeoutSec: 10 }, makeLoginDeps(false));
  assert.equal(okRes.ok, true);
  assert.equal(okRes.loggedIn, true);
  assert.equal(okRes.imageSearchReady, true);
  assert.equal(okRes.searchReady, true);

  const closeIdx = trace.indexOf('closeBrowser');
  const launchIdx = trace.findIndex((t) => t.startsWith('launch:headless=false:'));
  assert.ok(closeIdx >= 0 && launchIdx > closeIdx, 'closeBrowser 必须在 launchPersistentContext(headless:false) 之前调用');
  assert.ok(trace.includes(`goto:${YOUYUAN_CHECK_URL}`));
  assert.ok(trace.includes(`goto:${OFFER_SEARCH_CHECK_URL}`));

  // 2) offer_search.htm 仍在 punish -> searchReady=false
  trace.length = 0;
  const blockedRes = await login({ timeoutSec: 10 }, makeLoginDeps(true));
  assert.equal(blockedRes.ok, true);
  assert.equal(blockedRes.imageSearchReady, true);
  assert.equal(blockedRes.searchReady, false);
  assert.match(blockedRes.hint, /关键词搜索页/);
});

test('checkLogin：只读探活 www.1688.com 且不泄露 Cookie 值', async () => {
  const fakeSecretCookieValue = 'SECRET_COOKIE_VALUE_DO_NOT_LEAK';
  const makeDeps = (finalUrl) => ({
    profileDir: 'C:\\fake-profile',
    statePath: 'C:\\fake-state.json',
    fsObj: {
      existsSync: (p) => p === 'C:\\fake-profile' || p === 'C:\\fake-state.json',
      readFileSync: () => JSON.stringify({ memberId: '811957542', nick: '测试卖家', loggedInAt: '2026-10-30T10:00:00Z' }),
    },
    withPageFn: (fn) =>
      fn({
        goto: async () => ({ status: () => 200 }),
        url: () => finalUrl,
        context: () => ({
          cookies: async () => [
            { name: 'cookie2', value: fakeSecretCookieValue },
            { name: 'unb', value: '811957542' },
          ],
        }),
      }),
  });

  const ok = await checkLogin({ probeOnline: true }, makeDeps(MY_ALIBABA_CHECK_URL));
  assert.equal(ok.ok, true);
  assert.equal(ok.loggedIn, true);
  assert.equal(ok.state, 'ok');
  assert.equal(ok.account.nick, '测试卖家');
  assert.equal(ok.cookieCount, 2);
  assert.equal(ok.cookiePresent.cookie2, true);
  assert.equal(ok.cookiePresent.unb, true);
  assert.equal(ok.cookiePresent._tb_token_, false);
  assert.ok(!JSON.stringify(ok).includes(fakeSecretCookieValue), '返回值绝不能包含 Cookie 明文');

  const expired = await checkLogin({ probeOnline: true }, makeDeps('https://login.1688.com/member/signin.htm'));
  assert.equal(expired.ok, true);
  assert.equal(expired.loggedIn, false);
  assert.equal(expired.state, 'login');
});
