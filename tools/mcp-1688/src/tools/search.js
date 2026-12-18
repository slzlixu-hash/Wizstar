import iconv from 'iconv-lite';
import { withPage, pageState, stateError, sleep } from '../browser.js';
import { createOfferCapture, SEARCH_APP_ID } from '../capture.js';
import { T } from '../config.js';

export const SEARCH_WARMUP_URL = 'https://www.1688.com/';

const HOMEPAGE_SEARCH_INPUT_SELECTORS = [
  'input[name="keywords"]',
  'input[name="keyword"]',
  'input[type="search"]',
  'input[placeholder*="搜索"]',
  'input[placeholder*="找"]',
  'input[type="text"]',
];

const HOMEPAGE_SEARCH_BUTTON_SELECTORS = [
  'button:has-text("搜索")',
  'a:has-text("搜索")',
  'input[type="submit"]',
  'button[type="submit"]',
  '.search-button',
  '.search-btn',
];

const HOMEPAGE_POPUP_CLOSE_SELECTORS = [
  '[role="dialog"] button[aria-label*="关闭"]',
  '[role="dialog"] button[aria-label*="close" i]',
  '[role="dialog"] [class*="close"]',
  '.next-dialog-close',
  '.ant-modal-close',
  '[class*="modal"] [class*="close"]',
  '[class*="popup"] [class*="close"]',
  '[class*="dialog"] [class*="close"]',
];

const SEARCH_SORT_TEXT = {
  'best-selling': ['成交额', '成交', '销量'],
  'price-asc': ['价格'],
  'price-desc': ['价格'],
};

/**
 * s.1688.com 的 keywords 参数是 GBK 编码的，UTF-8 百分号编码会被当成乱码。
 * 这是 1688-cli 里踩过的坑，这里照搬同样的处理。
 */
function gbkPercent(str) {
  const buf = iconv.encode(str, 'gbk');
  let out = '';
  for (const b of buf) out += '%' + b.toString(16).toUpperCase().padStart(2, '0');
  return out;
}

export const SORT_TYPE = {
  relevance: '',
  'best-selling': 'va_rmdarkgmv30',
  'price-asc': 'va_price_asc',
  'price-desc': 'va_price_desc',
};

export function buildSearchUrl(query, sort = 'relevance') {
  const st = SORT_TYPE[sort] ?? '';
  return `https://s.1688.com/selloffer/offer_search.htm?keywords=${gbkPercent(query)}${
    st ? `&sortType=${encodeURIComponent(st)}` : ''
  }`;
}

function locatorProbeTimeout(deadline) {
  return Math.max(0, Math.min(300, deadline - Date.now()));
}

async function findFirstUsableLocator(page, selectors, timeoutMs, sleepFn = sleep) {
  if (typeof page?.locator !== 'function') return null;
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    for (const selector of selectors) {
      const locator = page.locator(selector)?.first?.();
      if (!locator) continue;
      const probeTimeout = locatorProbeTimeout(deadline);
      if (probeTimeout <= 0) return null;
      const visible = await locator.isVisible({ timeout: probeTimeout }).catch(() => false);
      if (!visible) continue;
      const enabled = await locator.isEnabled({ timeout: locatorProbeTimeout(deadline) }).catch(() => false);
      if (visible && enabled) return locator;
    }
    await sleepFn(150);
  }
  return null;
}

async function findFirstUsableTextLocator(page, labels, timeoutMs, sleepFn = sleep) {
  if (typeof page?.getByText !== 'function') return null;
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    for (const label of labels) {
      const locator = page.getByText(label, { exact: false })?.first?.();
      if (!locator) continue;
      const probeTimeout = locatorProbeTimeout(deadline);
      if (probeTimeout <= 0) return null;
      const visible = await locator.isVisible({ timeout: probeTimeout }).catch(() => false);
      if (!visible) continue;
      const enabled = await locator.isEnabled({ timeout: locatorProbeTimeout(deadline) }).catch(() => false);
      if (visible && enabled) return locator;
    }
    await sleepFn(150);
  }
  return null;
}

async function waitForLikelySearchNavigation(page, beforeUrl, timeoutMs, sleepFn = sleep) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const current = page.url();
    if (current !== beforeUrl && /s\.1688\.com|offer_search|keywords=/.test(current)) {
      return true;
    }
    await sleepFn(150);
  }
  return false;
}

export async function dismissHomepagePopups(page, { sleepFn = sleep } = {}) {
  try {
    await page.keyboard?.press?.('Escape')?.catch?.(() => {});
    if (typeof page?.locator !== 'function') return;
    for (const selector of HOMEPAGE_POPUP_CLOSE_SELECTORS) {
      const locator = page.locator(selector)?.first?.();
      if (!locator) continue;
      const visible = await locator.isVisible({ timeout: 150 }).catch(() => false);
      if (!visible) continue;
      const enabled = await locator.isEnabled({ timeout: 150 }).catch(() => false);
      if (visible && enabled) {
        await locator.click({ timeout: 500 }).catch(() => {});
        await sleepFn(150);
      }
    }
  } catch {
    /* best-effort popup dismissal */
  }
}

export async function trySubmitSearchFromHomepage(page, keyword, { sleepFn = sleep, randomFn = Math.random } = {}) {
  const input = await findFirstUsableLocator(page, HOMEPAGE_SEARCH_INPUT_SELECTORS, 2500, sleepFn);
  if (!input) return false;
  const beforeUrl = page.url();
  try {
    await input.click({ timeout: 2000 });
    const selectAll = process.platform === 'darwin' ? 'Meta+A' : 'Control+A';
    await page.keyboard.press(selectAll).catch(() => {});
    await page.keyboard.type(keyword, { delay: 50 + randomFn() * 40 });
    await page.keyboard.press('Enter').catch(() => {});
    if (await waitForLikelySearchNavigation(page, beforeUrl, 2500, sleepFn)) {
      return true;
    }
    const button = await findFirstUsableLocator(page, HOMEPAGE_SEARCH_BUTTON_SELECTORS, 1500, sleepFn);
    if (!button) return false;
    await button.click({ timeout: 2000 });
    return await waitForLikelySearchNavigation(page, beforeUrl, 2500, sleepFn);
  } catch {
    return false;
  }
}

export async function tryClickSearchSort(page, sort, { sleepFn = sleep, randomFn = Math.random } = {}) {
  if (sort === 'relevance') return true;
  const labels = SEARCH_SORT_TEXT[sort];
  if (!labels) return false;
  const clicks = sort === 'price-desc' ? 2 : 1;
  try {
    for (let i = 0; i < clicks; i++) {
      const sortControl = await findFirstUsableTextLocator(page, labels, 2500, sleepFn);
      if (!sortControl) return false;
      await sortControl.click({ timeout: 2000 });
      await sleepFn(500 + randomFn() * 300);
    }
    return true;
  } catch {
    return false;
  }
}

export async function searchProducts({ query, max = 20, sort = 'relevance' }, deps = {}) {
  if (!query || !query.trim()) throw new Error('query 不能为空');

  const {
    withPageFn = withPage,
    createOfferCaptureFn = createOfferCapture,
    sleepFn = sleep,
    warmupUrl = SEARCH_WARMUP_URL,
    warmupMs = 1500,
    randomFn = Math.random,
    captureTimeoutMs = T.capture,
  } = deps;

  const baseUrl = buildSearchUrl(query, sort);
  const sortType = SORT_TYPE[sort] ?? '';

  return withPageFn(async (page) => {
    // 1) 先在 www.1688.com 预热并关闭可能遮挡输入框的弹窗，避免从 about:blank 冷跳 s.1688.com 触发 punish
    //    注意：capture 必须在预热之后挂载，防止首页推荐流 mtop 响应污染搜索结果
    try {
      await page.goto(warmupUrl, { waitUntil: 'domcontentloaded', timeout: T.nav });
      await sleepFn(warmupMs);
      await dismissHomepagePopups(page, { sleepFn });
    } catch {
      /* best-effort warmup */
    }

    const cap = createOfferCaptureFn(
      page,
      sortType
        ? { requireAppId: SEARCH_APP_ID, requireMethod: 'getOfferList', requireSortType: sortType }
        : { requireAppId: SEARCH_APP_ID, requireMethod: 'getOfferList' },
    );

    try {
      const submitted = await trySubmitSearchFromHomepage(page, query, { sleepFn, randomFn });
      if (submitted) {
        const badAfterSubmit = stateError(pageState(page));
        if (badAfterSubmit) throw badAfterSubmit;

        if (sortType) {
          await sleepFn(1200);
          const badBeforeSort = stateError(pageState(page));
          if (badBeforeSort) throw badBeforeSort;
          const sorted = await tryClickSearchSort(page, sort, { sleepFn, randomFn });
          if (!sorted) {
            await page.goto(baseUrl, { waitUntil: 'domcontentloaded', timeout: T.nav });
          }
        }
      } else {
        await page.goto(baseUrl, { waitUntil: 'domcontentloaded', timeout: T.nav });
      }

      const bad = stateError(pageState(page));
      if (bad) throw bad;

      let offers = await cap.wait(captureTimeoutMs, { isBlocked: () => pageState(page) !== 'ok' });
      const badAfterWait = stateError(pageState(page));
      if (badAfterWait) throw badAfterWait;

      // 首屏没抓到就再等一轮（首屏有时先渲染骨架，mtop 后到）
      if (!offers.length) {
        await sleepFn(2500);
        offers = await cap.wait(5000, { isBlocked: () => pageState(page) !== 'ok' });
        const badAfterRetry = stateError(pageState(page));
        if (badAfterRetry) throw badAfterRetry;
      }

      return {
        query,
        sort,
        url: page.url(),
        total: offers.length,
        offers: offers.slice(0, max),
      };
    } finally {
      cap.dispose();
    }
  });
}
