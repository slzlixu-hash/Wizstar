import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
  chromiumExtra as chromium,
  closeBrowser,
  serialize,
  withPage,
  pageState,
  applyStealthInitScripts,
  getLaunchOptions,
  sleep,
} from '../browser.js';
import { PROFILE_DIR, CHANNEL } from '../config.js';

export const MY_ALIBABA_CHECK_URL = 'https://www.1688.com/';
export const YOUYUAN_CHECK_URL = 'https://s.1688.com/youyuan/index.htm';
export const OFFER_SEARCH_CHECK_URL =
  'https://s.1688.com/selloffer/offer_search.htm?keywords=%E5%AE%A0%E7%89%A9%E8%A1%A3%E6%9C%8D';

async function waitForChallengeClear(page, url, challengeTimeoutMs, sleepFn) {
  await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 30_000 }).catch(() => {});
  const challengeDeadline = Date.now() + challengeTimeoutMs;
  while (Date.now() < challengeDeadline) {
    if (page.isClosed()) return false;
    if (!/punish|x5secdata=/.test(page.url())) {
      return true;
    }
    await sleepFn(2000);
  }
  return false;
}

/**
 * 打开有头浏览器：先释放后台无头浏览器对 PROFILE_DIR 的锁，再扫码登录，
 * 并依次访问以图搜货页与关键词搜索页，给用户机会把 s.1688.com 的滑块一次清掉。
 */
export async function login({ timeoutSec = 300 } = {}, deps = {}) {
  const {
    chromiumObj = chromium,
    closeBrowserFn = closeBrowser,
    serializeFn = serialize,
    applyStealthInitScriptsFn = applyStealthInitScripts,
    sleepFn = sleep,
    profileDir = PROFILE_DIR,
    channel = CHANNEL,
    challengeTimeoutMs = 90_000,
  } = deps;

  return serializeFn(async () => {
    // 必须先关掉后台无头共享上下文，否则有头模式会撞上 Chrome PROFILE_DIR 单例锁
    await closeBrowserFn();

    const ctx = await chromiumObj.launchPersistentContext(
      profileDir,
      getLaunchOptions({
        headless: false,
        channel,
        viewport: { width: 1280, height: 900 },
      }),
    );
    await applyStealthInitScriptsFn(ctx);
    const page = ctx.pages()[0] ?? (await ctx.newPage());

    try {
      await page.goto('https://login.1688.com/member/signin.htm', {
        waitUntil: 'domcontentloaded',
        timeout: 30_000,
      });

      const deadline = Date.now() + timeoutSec * 1000;
      let loggedIn = false;
      while (Date.now() < deadline) {
        await sleepFn(2000);
        if (page.isClosed()) return { ok: false, reason: '窗口被关闭' };
        if (!/login\.(1688|taobao)\.com/.test(page.url())) {
          loggedIn = true;
          break;
        }
      }
      if (!loggedIn) return { ok: false, reason: `等待超时（${timeoutSec}s），未检测到登录` };

      // 登录完成后依次检查以图搜货页与关键词搜索页，确保 s.1688.com 的滑块门禁都能被清理
      const imageSearchReady = await waitForChallengeClear(page, YOUYUAN_CHECK_URL, challengeTimeoutMs, sleepFn);
      const searchReady = await waitForChallengeClear(page, OFFER_SEARCH_CHECK_URL, challengeTimeoutMs, sleepFn);

      let hint = '登录完成，以图搜货与关键词搜索页均可直接使用';
      if (!imageSearchReady && !searchReady) {
        hint = '登录完成，但以图搜货与关键词搜索页仍在滑块验证中：在刚打开的窗口里拖一下滑块即可';
      } else if (!imageSearchReady) {
        hint = '登录完成，但以图搜货页仍在滑块验证中：在刚打开的窗口里拖一下滑块即可';
      } else if (!searchReady) {
        hint = '登录完成，但关键词搜索页仍在滑块验证中：在刚打开的窗口里拖一下滑块即可';
      }

      return {
        ok: true,
        loggedIn,
        imageSearchReady,
        searchReady,
        url: page.url().slice(0, 200),
        hint,
      };
    } finally {
      await ctx.close().catch(() => {});
    }
  });
}

const KEY_SESSION_COOKIES = ['cookie2', 'unb', '_tb_token_', '__cn_logon__'];

function readSessionMeta(statePath, fsObj) {
  try {
    if (!statePath || !fsObj.existsSync(statePath)) return null;
    const raw = JSON.parse(fsObj.readFileSync(statePath, 'utf8'));
    if (!raw || typeof raw !== 'object') return null;
    return {
      memberId: raw.memberId ? String(raw.memberId) : null,
      nick: raw.nick ? String(raw.nick) : null,
      loggedInAt: raw.loggedInAt ?? null,
      lastVerifiedAt: raw.lastVerifiedAt ?? null,
    };
  } catch {
    return null;
  }
}

/**
 * 只读登录态探活：检查 PROFILE_DIR / ~/.1688/state.json 元数据，并（默认）用现有共享上下文访问
 * https://www.1688.com/ 验证是否跳转到 login/punish 及核心会话 Cookie 是否存在（不访问 s.1688.com，不泄露任何 Cookie 值）。
 */
export async function checkLogin({ probeOnline = true } = {}, deps = {}) {
  const {
    withPageFn = withPage,
    fsObj = fs,
    profileDir = PROFILE_DIR,
    statePath = path.join(os.homedir(), '.1688', 'state.json'),
    probeUrl = MY_ALIBABA_CHECK_URL,
    timeoutMs = 15_000,
  } = deps;

  const profileExists = fsObj.existsSync(profileDir);
  const account = readSessionMeta(statePath, fsObj);

  if (!probeOnline) {
    return {
      ok: true,
      loggedIn: Boolean(profileExists && account?.memberId),
      state: profileExists ? 'offline_cached' : 'no_profile',
      probeOnline: false,
      profileExists,
      account,
    };
  }

  if (!profileExists) {
    return {
      ok: true,
      loggedIn: false,
      state: 'no_profile',
      probeOnline: true,
      profileExists: false,
      account,
    };
  }

  return withPageFn(async (page) => {
    const resp = await page
      .goto(probeUrl, { waitUntil: 'domcontentloaded', timeout: timeoutMs })
      .catch(() => null);
    const state = pageState(page);
    const finalUrl = typeof page.url === 'function' ? page.url() : '';
    const status = typeof resp?.status === 'function' ? resp.status() : null;
    const wrongPage = /wrongpage\.html/i.test(finalUrl);

    const cookiePresent = {};
    let cookieCount = null;
    try {
      const cookies = await page.context?.()?.cookies?.('https://www.1688.com');
      if (Array.isArray(cookies)) {
        cookieCount = cookies.length;
        const names = new Set(cookies.map((c) => c?.name).filter(Boolean));
        for (const key of KEY_SESSION_COOKIES) {
          cookiePresent[key] = names.has(key);
        }
      }
    } catch {
      /* ignore */
    }

    const hasCoreCookies =
      cookieCount == null ? true : Boolean(cookiePresent.cookie2 && (cookiePresent.unb || cookiePresent.__cn_logon__));
    const loggedIn = state === 'ok' && !wrongPage && (status == null || status < 400) && hasCoreCookies;
    return {
      ok: true,
      loggedIn,
      state: wrongPage ? 'wrongpage' : state,
      probeOnline: true,
      probeUrl,
      finalUrl: finalUrl.slice(0, 200),
      status,
      profileExists,
      account,
      cookieCount,
      cookiePresent,
    };
  });
}
