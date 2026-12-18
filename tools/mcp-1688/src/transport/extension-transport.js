'use strict';

import fsp from 'node:fs/promises';
import { EXTENSION, TRANSPORT, UPLOAD_DIRS } from '../config.js';
import { ContractError, ERROR_CODES } from '../core/errors.js';
import { offersFromMtopText } from '../mtop.js';
import { extractOfferDetails } from '../parsers/offer-parser.js';
import { fetchSafeRemoteImage, MAX_IMAGE_BYTES, readSafeLocalImage } from '../security/image-guard.js';
import { MY_ALIBABA_CHECK_URL } from '../tools/login.js';
import { buildSearchUrl, SEARCH_WARMUP_URL, SORT_TYPE } from '../tools/search.js';

export const EXTENSION_CMD_TIMEOUTS = Object.freeze({
  searchProducts: 100_000,
  searchByImage: 110_000,
  getOffer: 90_000,
});

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function pickBestMtopOffers(mtopTexts = []) {
  let best = [];
  for (const raw of mtopTexts || []) {
    try {
      const list = typeof raw === 'string' ? offersFromMtopText(raw) : Array.isArray(raw?.offers) ? raw.offers : [];
      if (list.length >= best.length) best = list;
    } catch {
      /* ignore malformed non-offer mtop response */
    }
  }
  return best;
}

function sanitizeLoginCheckResult(res = {}, probeOnline = true) {
  const cookiePresent =
    res.cookiePresent && typeof res.cookiePresent === 'object'
      ? {
          cookie2: Boolean(res.cookiePresent.cookie2),
          unb: Boolean(res.cookiePresent.unb),
          _tb_token_: Boolean(res.cookiePresent._tb_token_),
          __cn_logon__: Boolean(res.cookiePresent.__cn_logon__),
        }
      : undefined;

  return {
    ok: res.ok !== false,
    loggedIn: Boolean(res.loggedIn),
    state: res.state || (res.loggedIn ? 'ok' : 'not_logged_in'),
    transport: 'extension',
    extensionConnected: true,
    probeOnline: Boolean(probeOnline),
    probeUrl: res.probeUrl || MY_ALIBABA_CHECK_URL,
    finalUrl: res.finalUrl ? String(res.finalUrl).slice(0, 200) : null,
    status: res.status ?? null,
    profileExists: true,
    cookieCount: typeof res.cookieCount === 'number' ? res.cookieCount : null,
    ...(cookiePresent ? { cookiePresent } : {}),
    ...(res.hint ? { hint: String(res.hint) } : {}),
  };
}

export function createExtensionTransport({
  bridge,
  pageCooldownMs = TRANSPORT.pageCooldownMs,
  detailCooldownMs = Math.min(pageCooldownMs, 1500),
  fetchFn = fetch,
  fsObj = fsp,
  sleepFn = sleep,
  dnsLookup,
  allowedImageDirs = UPLOAD_DIRS,
  allowLocalhost = false,
  imageFetchTimeoutMs = 15_000,
} = {}) {
  let queue = Promise.resolve();
  let lastActionFinishedAt = 0;

  function serializeWithCooldown(fn, { kind = 'search' } = {}) {
    const exec = async () => {
      const cooldownMs = kind === 'search' ? pageCooldownMs : detailCooldownMs;
      if (cooldownMs > 0 && lastActionFinishedAt > 0) {
        const waitMs = cooldownMs - (Date.now() - lastActionFinishedAt);
        if (waitMs > 0) await sleepFn(waitMs);
      }
      try {
        return await fn();
      } finally {
        lastActionFinishedAt = Date.now();
      }
    };
    const run = queue.then(exec, exec);
    queue = run.then(
      () => {},
      () => {},
    );
    return run;
  }

  function assertConnected() {
    if (bridge?.state?.().connected) return;
    throw new ContractError(
      ERROR_CODES.UPSTREAM_NETWORK,
      `1688 ego 浏览器探针未连接：请在 ego://extensions 加载 ${EXTENSION.extensionDir} 并保持已登录的 1688 标签页打开`,
      {
        retryable: true,
        data: {
          transport: 'extension',
          extensionConnected: false,
          extensionPath: EXTENSION.extensionDir,
        },
      },
    );
  }

  async function resolveImagePayload(image) {
    if (!image || typeof image !== 'string' || !image.trim()) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, 'image 不能为空');
    }
    const target = image.trim();
    if (/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(target) && !/^[a-zA-Z]:[\\/]/.test(target)) {
      if (!/^https?:\/\//i.test(target)) {
        throw new ContractError(ERROR_CODES.INVALID_PARAMS, `不支持的图片 URL 协议：${target.split(':')[0]}`);
      }
      const remote = await fetchSafeRemoteImage(target, {
        fetchFn,
        dnsLookup,
        maxBytes: MAX_IMAGE_BYTES,
        timeoutMs: imageFetchTimeoutMs,
        allowLocalhost,
      });
      return {
        imageBase64: remote.buffer.toString('base64'),
        mimeType: remote.mimeType,
        imageName: remote.imageName,
      };
    }

    const local = await readSafeLocalImage(target, {
      allowedDirs: allowedImageDirs,
      fsObj,
      maxBytes: MAX_IMAGE_BYTES,
    });
    return {
      imageBase64: local.buffer.toString('base64'),
      mimeType: local.mimeType,
      imageName: local.fileName,
    };
  }

  return {
    mode: 'extension',
    effectiveMode: () => 'extension',

    async searchProducts({ query, max = 20, sort = 'relevance' } = {}) {
      if (!query || !String(query).trim()) throw new Error('query 不能为空');
      assertConnected();
      const searchUrl = buildSearchUrl(query, sort);
      const sortType = SORT_TYPE[sort] ?? '';

      return serializeWithCooldown(async () => {
        assertConnected();
        const res = await bridge.call(
          'search_products',
          {
            query: String(query),
            max,
            sort,
            searchUrl,
            warmupUrl: SEARCH_WARMUP_URL,
            sortType,
          },
          { timeoutMs: EXTENSION_CMD_TIMEOUTS.searchProducts },
        );
        const offers = Array.isArray(res?.offers)
          ? res.offers
          : pickBestMtopOffers(res?.mtopTexts || []);
        return {
          query,
          sort,
          url: res?.url || searchUrl,
          total: offers.length,
          offers: offers.slice(0, max),
        };
      });
    },

    async searchByImage({ image, max = 20 } = {}) {
      assertConnected();
      const payload = await resolveImagePayload(image);

      return serializeWithCooldown(async () => {
        assertConnected();
        const res = await bridge.call(
          'search_by_image',
          {
            image,
            imageName: payload.imageName,
            mimeType: payload.mimeType,
            imageBase64: payload.imageBase64,
            max,
          },
          { timeoutMs: EXTENSION_CMD_TIMEOUTS.searchByImage },
        );
        const offers = Array.isArray(res?.offers)
          ? res.offers
          : pickBestMtopOffers(res?.mtopTexts || []);
        return {
          image,
          imageId: res?.imageId ?? null,
          resultUrl: res?.resultUrl || res?.url || '',
          total: offers.length,
          offers: offers.slice(0, max),
        };
      });
    },

    async getOffer({ offerId } = {}) {
      if (!/^\d+$/.test(String(offerId))) throw new Error('offerId 必须是数字');
      assertConnected();
      const id = String(offerId);
      const url = `https://detail.1688.com/offer/${id}.html`;

      return serializeWithCooldown(async () => {
        assertConnected();
        const res = await bridge.call(
          'get_offer',
          { offerId: id, url },
          { timeoutMs: EXTENSION_CMD_TIMEOUTS.getOffer },
        );
        return extractOfferDetails({
          offerId: id,
          url: res?.url || url,
          mtopRaws: res?.mtopRaws || [],
          descPayloads: res?.descPayloads || [],
          descBuffers: res?.descBuffers || [],
          dom: res?.dom || {},
        });
      }, { kind: 'detail' });
    },

    async checkLogin({ probeOnline = true } = {}) {
      if (!bridge?.state?.().connected) {
        return {
          ok: true,
          loggedIn: false,
          state: 'extension_disconnected',
          transport: 'extension',
          extensionConnected: false,
          probeOnline: Boolean(probeOnline),
          profileExists: true,
          hint: `ego 扩展未连接：请在 ego://extensions 加载 ${EXTENSION.extensionDir} 并打开已登录的 1688 页面`,
        };
      }

      return serializeWithCooldown(async () => {
        if (!bridge?.state?.().connected) {
          return {
            ok: true,
            loggedIn: false,
            state: 'extension_disconnected',
            transport: 'extension',
            extensionConnected: false,
            probeOnline: Boolean(probeOnline),
            profileExists: true,
          };
        }
        const res = await bridge.call(
          'check_login',
          { probeOnline: Boolean(probeOnline), probeUrl: MY_ALIBABA_CHECK_URL },
          { timeoutMs: 25_000 },
        );
        return sanitizeLoginCheckResult(res || {}, probeOnline);
      }, { kind: 'detail' });
    },

    async login({ timeoutSec = 300 } = {}) {
      assertConnected();
      return serializeWithCooldown(async () => {
        assertConnected();
        const res = await bridge.call(
          'ensure_login',
          {
            signinUrl: 'https://login.1688.com/member/signin.htm',
            checkUrl: MY_ALIBABA_CHECK_URL,
            timeoutSec,
          },
          { timeoutMs: 35_000 },
        );
        return {
          ok: Boolean(res?.ok),
          loggedIn: Boolean(res?.loggedIn),
          state: res?.state || (res?.loggedIn ? 'ok' : 'login'),
          transport: 'extension',
          extensionConnected: true,
          url: res?.url || null,
          hint: res?.hint || (res?.loggedIn ? '已复用 ego 浏览器登录态' : '请在 ego 浏览器中手动完成 1688 登录或滑块验证'),
        };
      }, { kind: 'detail' });
    },

    async close() {
      /* extension transport does not own Playwright browser process */
    },
  };
}
