import { offersFromMtopText } from './mtop.js';
import { sleep } from './browser.js';

export const SEARCH_APP_ID = '32517';

export function readSearchMtopRequestMeta(url) {
  if (!/mtop\.relationrecommend\.wirelessrecommend\.recommend/i.test(url)) return null;
  try {
    const dataParam = new URLSearchParams(new URL(url).search).get('data') ?? '';
    if (!dataParam) return null;
    const dataObj = JSON.parse(dataParam);
    const params = typeof dataObj.params === 'string' ? JSON.parse(dataObj.params) : (dataObj.params ?? {});
    return {
      appId: dataObj.appId != null ? String(dataObj.appId) : null,
      method: params?.method ?? null,
      sortType: params?.sortType ?? null,
    };
  } catch {
    return null;
  }
}

/**
 * 在页面上挂一个响应监听器，抓「商品列表」那条 mtop 响应。
 * 1688 的商品搜索结果来自：
 *   mtop.relationrecommend.wirelessrecommend.recommend
 * 响应体是 JSONP，真实数据在 data.data.OFFER.items。
 */
export function createOfferCapture(page, opts = {}) {
  let offers = [];
  let source = null;
  const errors = [];

  const onResponse = async (resp) => {
    const url = resp.url();
    if (!/mtop\.relationrecommend\.wirelessrecommend\.recommend/i.test(url)) return;
    if (opts.requireAppId || opts.requireMethod || opts.requireSortType) {
      const meta = readSearchMtopRequestMeta(url);
      if (meta) {
        if (opts.requireAppId && meta.appId && meta.appId !== opts.requireAppId) return;
        if (opts.requireMethod && meta.method && meta.method !== opts.requireMethod) return;
        if (opts.requireSortType && meta.sortType !== opts.requireSortType) return;
      }
    }
    try {
      const text = await resp.text();
      const list = offersFromMtopText(text);
      // 保留“最长”的一次（首页 + 后续分页补充）
      if (list.length >= offers.length) {
        offers = list;
        source = url;
      }
    } catch (e) {
      errors.push(`${url}: ${e.message}`);
    }
  };

  page.on('response', onResponse);

  return {
    offers: () => offers,
    source: () => source,
    errors: () => errors,
    /** 轮询等待，直到拿到结果或超时；返回已抓到的列表 */
    async wait(timeoutMs, { isBlocked } = {}) {
      const start = Date.now();
      while (Date.now() - start < timeoutMs) {
        if (offers.length > 0) return offers;
        if (isBlocked && (await isBlocked())) return offers;
        await sleep(300);
      }
      return offers;
    },
    dispose() {
      page.off('response', onResponse);
    },
  };
}
