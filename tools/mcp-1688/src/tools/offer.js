import { withPage, pageState, stateError, sleep } from '../browser.js';
import { T } from '../config.js';
import {
  SKU_API,
  MMGA_API,
  DESC_API,
  NON_PRODUCT_IMAGE_RE,
  normalizeUrl,
  toNum,
  parsePriceNumbers,
  parseShipHoursFromText,
  uniqueUrls,
  decodeDescBuffer,
  decodeDescPayloadEntry,
  decodeResponseText,
  parseProvinceCity,
  parseMtopPayloads,
  findSkuModel,
  slimSku,
  extractFullSkus,
  extractPrice,
  extractPriceTiers,
  parseDescPayload,
  extractMedia,
  extractFreight,
  extractSupplierAndLocation,
  extractMetrics,
  resolveInitData,
  extractOfferDetails,
} from '../parsers/offer-parser.js';
import { collectOfferDomData } from '../shared/offer-dom-collector.js';

export {
  SKU_API,
  MMGA_API,
  DESC_API,
  NON_PRODUCT_IMAGE_RE,
  normalizeUrl,
  toNum,
  parsePriceNumbers,
  parseShipHoursFromText,
  uniqueUrls,
  decodeDescBuffer,
  decodeDescPayloadEntry,
  decodeResponseText,
  parseProvinceCity,
  parseMtopPayloads,
  findSkuModel,
  slimSku,
  extractFullSkus,
  extractPrice,
  extractPriceTiers,
  parseDescPayload,
  extractMedia,
  extractFreight,
  extractSupplierAndLocation,
  extractMetrics,
  resolveInitData,
  extractOfferDetails,
};

/**
 * 商品详情。
 * 页面数据由 wosc（SKU/价格/主图/运费）、mmga（卖点/属性/履约指标）、
 * desc（详情图文）、SSR 数据与 DOM 共同组成。
 */
export async function getOffer(
  { offerId },
  { runInPage = withPage, waitTimeoutMs = 15000, settleMs = 800, scrollDelayMs = 800 } = {},
) {
  if (!/^\d+$/.test(String(offerId))) throw new Error('offerId 必须是数字');

  return runInPage(async (page) => {
    const mtopRaws = [];
    const descPayloads = [];
    let hasWosc = false;

    const onResponse = async (resp) => {
      const respUrl = typeof resp.url === 'function' ? resp.url() : '';
      const isSku = SKU_API.test(respUrl);
      const isMmga = MMGA_API.test(respUrl);
      const isDesc = DESC_API.test(respUrl);
      if (!isSku && !isMmga && !isDesc) return;
      try {
        const text = isDesc ? await decodeResponseText(resp) : await resp.text();
        if (isDesc) {
          if (typeof text === 'string' && text.trim()) descPayloads.push(text);
        } else {
          mtopRaws.push(text);
          if (isSku) hasWosc = true;
        }
      } catch {
        /* ignore */
      }
    };
    page.on('response', onResponse);

    try {
      const url = `https://detail.1688.com/offer/${offerId}.html`;
      await page.goto(url, { waitUntil: 'domcontentloaded', timeout: T.nav, referer: 'https://www.1688.com/' });
      const bad = stateError(pageState(page));
      if (bad) throw bad;

      const start = Date.now();
      while (Date.now() - start < waitTimeoutMs && !hasWosc) {
        await sleep(400);
      }
      if (settleMs > 0) await sleep(settleMs);
      if (!mtopRaws.length) {
        const postWaitBad = stateError(pageState(page));
        if (postWaitBad) throw postWaitBad;
      }

      if (scrollDelayMs > 0 && !descPayloads.length) {
        await page
          .evaluate(() => {
            window.scrollTo?.(0, Math.min(1500, document.body?.scrollHeight || 1500));
          })
          .catch(() => {});
        await sleep(scrollDelayMs);
        if (!descPayloads.length) {
          await page
            .evaluate(() => {
              window.scrollTo?.(0, Math.min(3200, document.body?.scrollHeight || 3200));
            })
            .catch(() => {});
          await sleep(Math.round(scrollDelayMs * 1.25));
        }
      }

      const dom = await page.evaluate(collectOfferDomData);

      if (!descPayloads.length) {
        const initResolved = resolveInitData(dom);
        const detailUrl = normalizeUrl(initResolved?.detailUrl);
        if (detailUrl) {
          let fetchedDesc = null;
          if (typeof page.request?.get === 'function') {
            try {
              const resp = await page.request.get(detailUrl, {
                headers: { referer: url },
                timeout: 10_000,
              });
              if (typeof resp?.ok === 'function' ? resp.ok() : true) {
                fetchedDesc = await decodeResponseText(resp);
              }
            } catch {
              fetchedDesc = null;
            }
          }
          if ((!fetchedDesc || !String(fetchedDesc).trim()) && typeof page.evaluate === 'function') {
            try {
              const inPageText = await page.evaluate(async (u) => {
                try {
                  const r = await fetch(u, { credentials: 'include' });
                  return r.ok ? await r.text() : null;
                } catch {
                  return null;
                }
              }, detailUrl);
              if (typeof inPageText === 'string' && inPageText.trim()) {
                fetchedDesc = inPageText;
              }
            } catch {
              /* ignore */
            }
          }
          if (typeof fetchedDesc === 'string' && fetchedDesc.trim()) {
            descPayloads.push(fetchedDesc);
          }
        }
      }

      return extractOfferDetails({ offerId, url, mtopRaws, descPayloads, dom });
    } finally {
      page.off('response', onResponse);
    }
  });
}
