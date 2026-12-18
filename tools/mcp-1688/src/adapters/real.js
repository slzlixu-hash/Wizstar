'use strict';

/**
 * 真实上游适配器：复用现有的 Playwright + mtop 抓取实现（src/tools/*.js）。
 *
 * 说明：1688 没有给第三方开放「下单」API，浏览器自动化也只能读。
 * 因此写类工具落到本地草稿库（真实副作用，幂等账本保护）；
 * 下单（irreversible）在没有配置采购网关时按 43010 业务拒绝处理，绝不假装成功。
 */
import fsp from 'node:fs/promises';
import path from 'node:path';
import crypto from 'node:crypto';

import { searchProducts } from '../tools/search.js';
import { searchByImage } from '../tools/image-search.js';
import { getOffer, parsePriceNumbers, parseShipHoursFromText } from '../tools/offer.js';
import { login, checkLogin } from '../tools/login.js';
import { DATA_DIR } from '../config.js';
import { ContractError, ERROR_CODES } from '../core/errors.js';

const DRAFT_DIR = path.join(DATA_DIR, 'drafts');
const MAX_RECENT_OFFERS = 100;

function draftIdOf(shopKey, operationId) {
  return `draft-${crypto.createHash('sha256').update(`${shopKey}|${operationId}`).digest('hex').slice(0, 12)}`;
}

function safeDirName(shopKey) {
  return String(shopKey || 'anonymous').replace(/[^A-Za-z0-9_.-]/g, '_');
}

const LABEL_PLATFORMS = [
  ['抖音', 'label_douyin'],
  ['快手', 'label_kuaishou'],
  ['微信小店', 'label_wechat_shop'],
  ['淘宝', 'label_taobao'],
  ['拼多多', 'label_pinduoduo'],
  ['小红书', 'label_xiaohongshu'],
  ['京东', 'label_jd'],
];

function numOrNull(v) {
  return typeof v === 'number' && Number.isFinite(v) ? v : null;
}

function normalizePrice(rawPrice) {
  if (rawPrice && typeof rawPrice === 'object' && !Array.isArray(rawPrice)) {
    return {
      text: rawPrice.text != null ? String(rawPrice.text) : '',
      min: numOrNull(rawPrice.min),
      max: numOrNull(rawPrice.max),
    };
  }
  if (typeof rawPrice === 'string') {
    const nums = parsePriceNumbers(rawPrice);
    return {
      text: rawPrice.trim(),
      min: nums.length ? Math.min(...nums) : null,
      max: nums.length ? Math.max(...nums) : null,
    };
  }
  if (typeof rawPrice === 'number' && Number.isFinite(rawPrice)) {
    return { text: `¥${rawPrice}`, min: rawPrice, max: rawPrice };
  }
  return { text: '', min: null, max: null };
}

function normalizeSupplier(rawSupplier, fallback = {}) {
  if (rawSupplier && typeof rawSupplier === 'object' && !Array.isArray(rawSupplier)) {
    const verified = rawSupplier.verified ?? fallback.verified ?? null;
    const tags = Array.isArray(rawSupplier.tags)
      ? rawSupplier.tags
      : Array.isArray(fallback.tags)
        ? fallback.tags
        : [];
    return {
      name: typeof rawSupplier.name === 'string' ? rawSupplier.name : rawSupplier.name?.name ?? null,
      shopUrl: rawSupplier.shopUrl ?? fallback.shopUrl ?? null,
      years: numOrNull(rawSupplier.years ?? fallback.years),
      ...(verified !== null ? { verified } : {}),
      ...(tags.length ? { tags } : { tags: [] }),
    };
  }
  const verified = fallback.verified ?? null;
  const tags = Array.isArray(fallback.tags) ? fallback.tags : [];
  return {
    name: typeof rawSupplier === 'string' && rawSupplier.trim() ? rawSupplier.trim() : null,
    shopUrl: fallback.shopUrl ?? null,
    years: numOrNull(fallback.years),
    ...(verified !== null ? { verified } : {}),
    tags,
  };
}

function normalizeOfferResult(offerId, r = {}) {
  const id = String(r.offerId ?? offerId);
  const supplier = normalizeSupplier(r.supplier, { verified: r.verified, tags: r.tags });
  const verified = r.verified ?? supplier.verified ?? null;
  const tags = Array.isArray(r.tags) ? r.tags : supplier.tags || [];
  const freight = r.freight ?? null;
  const shippingFeeCents = r.shippingFeeCents ?? freight?.shippingFeeCents ?? null;

  return {
    offerId: id,
    url: r.url ?? `https://detail.1688.com/offer/${id}.html`,
    title: r.title ?? '',
    price: normalizePrice(r.price),
    ...(r.dropshipPrice ? { dropshipPrice: r.dropshipPrice } : {}),
    ...(typeof r.purchasePriceCents === 'number' ? { purchasePriceCents: r.purchasePriceCents } : {}),
    ...(Array.isArray(r.priceTiers) && r.priceTiers.length ? { priceTiers: r.priceTiers } : {}),
    mainImages: Array.isArray(r.mainImages) ? r.mainImages : [],
    detailImages: Array.isArray(r.detailImages) ? r.detailImages : [],
    description: r.description ?? '',
    videoUrl: r.videoUrl ?? null,
    moq: r.moq ?? null,
    freight,
    shippingFeeCents,
    location: r.location ?? { province: null, city: null },
    supplier,
    verified,
    tags,
    serviceTags: Array.isArray(r.serviceTags) ? r.serviceTags : [],
    demand: r.demand ?? null,
    shipHours: numOrNull(r.shipHours),
    collectionRate24h: numOrNull(r.collectionRate24h),
    collectionRate48h: numOrNull(r.collectionRate48h),
    onePieceFreePostage: typeof r.onePieceFreePostage === 'boolean' ? r.onePieceFreePostage : null,
    sku: r.sku ?? null,
    skus: Array.isArray(r.skus) ? r.skus : [],
  };
}

/**
 * 把 1688 商品/供应商数据映射成筛选候选。
 * 尽量使用 get_offer / 搜索页返回的真实指标（shipHours、collectionRate24h/48h、guarantees、valueAdded）；
 * 1688 未返回的店铺服务分（如退款率、综合体验分）保持 null，不伪造数据。
 */
export function toSupplierCandidate(offer = {}) {
  const texts = [
    ...(offer.tags || []),
    ...(offer.serviceTags || []),
    ...(offer.guarantees || []),
    ...(offer.supplier?.tags || []),
  ]
    .filter(Boolean)
    .map(String);
  const joined = texts.join(' ');
  const verified = offer.verified || offer.supplier?.verified || null;

  const explicitShipHours = numOrNull(offer.shipHours ?? offer.supplierMetrics?.shipHours);
  const shipHours = explicitShipHours ?? parseShipHoursFromText(joined);

  const guarantees = new Set(Array.isArray(offer.supplierMetrics?.guarantees) ? offer.supplierMetrics.guarantees : []);
  if (/7天|七天/.test(joined)) guarantees.add('7day_return');
  if (verified?.business || /实力商家|超级工厂/.test(joined)) guarantees.add('strength_merchant');
  if (verified?.factory || verified?.superFactory || /认证工厂|源头工厂|实力工厂|深度验厂|超级工厂/.test(joined)) {
    guarantees.add('certified_factory');
  }

  const valueAdded = new Set(Array.isArray(offer.supplierMetrics?.valueAdded) ? offer.supplierMetrics.valueAdded : []);
  const hasDropshipText = /一件代发|密文代发|支持代发/.test(joined);
  const onePieceFree = offer.onePieceFreePostage === true || offer.freight?.onePieceFreePostage === true;
  if (hasDropshipText || onePieceFree) valueAdded.add('dropship');
  if (
    /一件代发.*包邮|包邮.*一件代发|一件包邮|1件包邮/.test(joined) ||
    onePieceFree ||
    (offer.shippingFeeCents === 0 && hasDropshipText)
  ) {
    valueAdded.add('dropship_free_shipping');
  }
  if (/免费赊账|先采后付/.test(joined)) valueAdded.add('free_credit');
  for (const [label, key] of LABEL_PLATFORMS) {
    if (new RegExp(`${label}.*(?:密文|打单)`).test(joined) || (joined.includes('密文') && joined.includes(label))) {
      valueAdded.add(key);
    }
  }

  const supplier = normalizeSupplier(offer.supplier, { verified, tags: offer.tags });

  return {
    offerId: String(offer.offerId),
    title: offer.title,
    price: normalizePrice(offer.price),
    moq: offer.moq ?? null,
    supplier,
    location: offer.location ?? { province: null, city: null },
    ...(offer.freight !== undefined ? { freight: offer.freight } : {}),
    ...(offer.shippingFeeCents !== undefined ? { shippingFeeCents: offer.shippingFeeCents } : {}),
    metrics: {
      shipHours,
      collectionRate24h: numOrNull(offer.supplierMetrics?.collectionRate24h ?? offer.collectionRate24h),
      collectionRate48h: numOrNull(offer.supplierMetrics?.collectionRate48h ?? offer.collectionRate48h),
      qualityRefundRate: numOrNull(offer.supplierMetrics?.qualityRefundRate ?? offer.qualityRefundRate),
      totalRefundRate: numOrNull(offer.supplierMetrics?.totalRefundRate ?? offer.totalRefundRate),
      experienceScore: numOrNull(offer.supplierMetrics?.experienceScore ?? offer.experienceScore),
      guarantees: [...guarantees],
      valueAdded: [...valueAdded],
    },
  };
}

export function createRealAdapter(deps = {}) {
  const {
    transport = null,
    searchProductsFn = transport ? (args) => transport.searchProducts(args) : searchProducts,
    searchByImageFn = transport ? (args) => transport.searchByImage(args) : searchByImage,
    getOfferFn = transport ? (args) => transport.getOffer(args) : getOffer,
    loginFn = transport ? (args) => transport.login(args) : login,
    checkLoginFn = transport ? (args) => transport.checkLogin(args) : checkLogin,
    offerCacheTtlMs = 5 * 60_000,
  } = deps;

  function mergeCachedOffer(existing, incoming) {
    if (!existing) return incoming;
    const mergedTags = [...new Set([...(existing.tags || []), ...(incoming.tags || [])].filter(Boolean))];
    const mergedServiceTags = [
      ...new Set([...(existing.serviceTags || []), ...(incoming.serviceTags || [])].filter(Boolean)),
    ];
    const existingSupplier = typeof existing.supplier === 'object' && existing.supplier ? existing.supplier : {};
    const incomingSupplier = typeof incoming.supplier === 'object' && incoming.supplier ? incoming.supplier : {};
    const mergedSupplierTags = [
      ...new Set([...(existingSupplier.tags || []), ...(incomingSupplier.tags || []), ...mergedTags].filter(Boolean)),
    ];
    const verified =
      incoming.verified ?? incomingSupplier.verified ?? existing.verified ?? existingSupplier.verified ?? null;
    const supplierName =
      incomingSupplier.name ??
      (typeof incoming.supplier === 'string' && incoming.supplier.trim() ? incoming.supplier.trim() : null) ??
      existingSupplier.name ??
      (typeof existing.supplier === 'string' && existing.supplier.trim() ? existing.supplier.trim() : null) ??
      null;

    return {
      ...existing,
      ...incoming,
      title: incoming.title || existing.title || '',
      price: incoming.price?.min != null || incoming.price?.text ? incoming.price : existing.price,
      ...(incoming.priceTiers?.length
        ? { priceTiers: incoming.priceTiers }
        : existing.priceTiers?.length
          ? { priceTiers: existing.priceTiers }
          : {}),
      mainImages: incoming.mainImages?.length ? incoming.mainImages : existing.mainImages ?? [],
      detailImages: incoming.detailImages?.length ? incoming.detailImages : existing.detailImages ?? [],
      description: incoming.description || existing.description || '',
      videoUrl: incoming.videoUrl ?? existing.videoUrl ?? null,
      moq: incoming.moq ?? existing.moq ?? null,
      dropshipPrice: incoming.dropshipPrice ?? existing.dropshipPrice ?? null,
      purchasePriceCents: incoming.purchasePriceCents ?? existing.purchasePriceCents ?? null,
      freight: incoming.freight ?? existing.freight ?? null,
      shippingFeeCents: incoming.shippingFeeCents ?? existing.shippingFeeCents ?? null,
      location: {
        province: incoming.location?.province ?? existing.location?.province ?? null,
        city: incoming.location?.city ?? existing.location?.city ?? null,
      },
      supplier: {
        ...existingSupplier,
        ...incomingSupplier,
        name: supplierName,
        shopUrl: incomingSupplier.shopUrl ?? existingSupplier.shopUrl ?? null,
        years: incomingSupplier.years ?? existingSupplier.years ?? null,
        ...(verified !== null ? { verified } : {}),
        tags: mergedSupplierTags,
      },
      verified,
      tags: mergedTags,
      serviceTags: mergedServiceTags,
      demand: incoming.demand ?? existing.demand ?? null,
      shipHours: incoming.shipHours ?? existing.shipHours ?? null,
      collectionRate24h: incoming.collectionRate24h ?? existing.collectionRate24h ?? null,
      collectionRate48h: incoming.collectionRate48h ?? existing.collectionRate48h ?? null,
      onePieceFreePostage: incoming.onePieceFreePostage ?? existing.onePieceFreePostage ?? null,
      sku: incoming.sku ?? existing.sku ?? null,
      skus: incoming.skus?.length ? incoming.skus : existing.skus ?? [],
    };
  }

  const recentOffers = new Map();
  const offerDetailCache = new Map();
  const inFlightOffers = new Map();

  function rememberOffers(list) {
    for (const item of list || []) {
      if (!item?.offerId) continue;
      const key = String(item.offerId);
      const existing = recentOffers.get(key);
      if (existing) recentOffers.delete(key);
      else if (recentOffers.size >= MAX_RECENT_OFFERS) {
        const oldestKey = recentOffers.keys().next().value;
        recentOffers.delete(oldestKey);
      }
      recentOffers.set(key, mergeCachedOffer(existing, item));
    }
  }

  async function fetchOfferCached(offerId, { useCache = false } = {}) {
    const key = String(offerId);
    if (useCache && offerCacheTtlMs > 0) {
      const hit = offerDetailCache.get(key);
      if (hit && Date.now() < hit.expiresAt) {
        return hit.value;
      }
      if (hit) offerDetailCache.delete(key);
    }

    const pending = inFlightOffers.get(key);
    if (pending) return pending;

    const task = (async () => {
      const raw = await getOfferFn({ offerId: key });
      const normalized = normalizeOfferResult(key, raw);
      rememberOffers([normalized]);
      if (offerCacheTtlMs > 0) {
        if (offerDetailCache.size >= MAX_RECENT_OFFERS) {
          const oldestKey = offerDetailCache.keys().next().value;
          offerDetailCache.delete(oldestKey);
        }
        offerDetailCache.set(key, { value: normalized, expiresAt: Date.now() + offerCacheTtlMs });
      }
      return normalized;
    })();

    inFlightOffers.set(key, task);
    try {
      return await task;
    } finally {
      if (inFlightOffers.get(key) === task) {
        inFlightOffers.delete(key);
      }
    }
  }

  const calls = {
    searchOffers: 0,
    searchByImage: 0,
    getOffer: 0,
    getSkuModel: 0,
    getSupplierProfile: 0,
    listSupplierCandidates: 0,
    saveDraft: 0,
    submitOrder: 0,
    login: 0,
    checkLogin: 0,
  };

  return {
    mode: 'real',
    calls,
    stats: () => ({ ...calls }),
    reset() {
      for (const k of Object.keys(calls)) calls[k] = 0;
      recentOffers.clear();
      offerDetailCache.clear();
      inFlightOffers.clear();
    },

    async searchOffers({ query, max, sort }) {
      calls.searchOffers += 1;
      const r = await searchProductsFn({ query, max, sort });
      rememberOffers(r.offers);
      return { query: r.query, sort: r.sort, url: r.url, total: r.total, offers: r.offers };
    },

    async searchByImage({ image, max }) {
      calls.searchByImage += 1;
      const r = await searchByImageFn({ image, max });
      rememberOffers(r.offers);
      return { image: r.image, imageId: r.imageId, resultUrl: r.resultUrl, total: r.total, offers: r.offers };
    },

    async getOffer({ offerId, useCache = false }) {
      calls.getOffer += 1;
      return fetchOfferCached(offerId, { useCache });
    },

    async getSkuModel({ offerId }) {
      calls.getSkuModel += 1;
      const r = await fetchOfferCached(offerId);
      return {
        offerId: String(offerId),
        ...(r.sku || {}),
        skus: Array.isArray(r.skus) ? r.skus : [],
      };
    },

    async getSupplierProfile({ offerId }) {
      calls.getSupplierProfile += 1;
      const r = await fetchOfferCached(offerId);
      const supplier = normalizeSupplier(r.supplier, { verified: r.verified, tags: r.tags });
      return {
        offerId: String(offerId),
        title: r.title,
        price: normalizePrice(r.price),
        supplier,
        location: r.location ?? { province: null, city: null },
        verified: r.verified ?? supplier.verified ?? null,
        tags: r.tags ?? supplier.tags ?? [],
        serviceTags: r.serviceTags ?? [],
        moq: r.moq ?? null,
        skuProps: r.sku?.props ?? [],
        skuCount: r.sku?.skuCount ?? 0,
      };
    },

    /** 筛选候选池：按 offerIds、keywords 或会话候选缓存抓取候选，尽量派生真实服务指标（缺失项保持 null） */
    async listSupplierCandidates({ keywords, offerIds, limit } = {}) {
      calls.listSupplierCandidates += 1;

      if (Array.isArray(offerIds) && offerIds.length) {
        const offers = [];
        let firstError = null;
        for (const offerId of offerIds.slice(0, 20)) {
          try {
            calls.getOffer += 1;
            const normalized = await fetchOfferCached(offerId, { useCache: true });
            offers.push(normalized);
          } catch (e) {
            firstError = firstError || e;
          }
        }
        if (!offers.length && firstError) throw firstError;
        rememberOffers(offers);
        return offers.map(toSupplierCandidate);
      }

      if (typeof keywords === 'string' && keywords.trim()) {
        const fetchMax = Math.min(Math.max(limit ?? 10, 20), 60);
        const r = await searchProductsFn({ query: keywords.trim(), max: fetchMax });
        const offers = Array.isArray(r.offers) ? r.offers : [];
        rememberOffers(offers);
        return offers.map(toSupplierCandidate);
      }

      if (recentOffers.size > 0) {
        return [...recentOffers.values()].map(toSupplierCandidate);
      }

      throw new ContractError(
        ERROR_CODES.INVALID_PARAMS,
        'real 模式下调用 filter_suppliers 请提供 keywords 或 offerIds（当前无会话候选缓存）',
        { data: { field: 'keywords|offerIds' } },
      );
    },

    async saveDraft({ shopKey, operationId, offerId, quantity, targetPriceCents, note }) {
      calls.saveDraft += 1;
      const draftId = draftIdOf(shopKey, operationId);
      const dir = path.join(DRAFT_DIR, safeDirName(shopKey));
      await fsp.mkdir(dir, { recursive: true });
      const draft = {
        draftId,
        shopKey,
        operationId,
        offerId: String(offerId),
        quantity: quantity ?? 1,
        targetPriceCents: targetPriceCents ?? null,
        note: note ?? null,
        status: 'DRAFT',
        savedAt: new Date().toISOString(),
      };
      await fsp.writeFile(path.join(dir, `${draftId}.json`), JSON.stringify(draft, null, 2), 'utf8');
      return draft;
    },

    async submitOrder({ shopKey, operationId, offerId, quantity, priceCents, confirm }) {
      calls.submitOrder += 1;
      if (confirm !== true) {
        throw new ContractError(ERROR_CODES.BUSINESS_REJECTED, '未确认提交：irreversible 操作必须显式传 confirm=true');
      }
      const gateway = process.env.Z1688_ORDER_GATEWAY;
      if (!gateway) {
        throw new ContractError(
          ERROR_CODES.BUSINESS_REJECTED,
          '1688 采购下单网关未配置（Z1688_ORDER_GATEWAY）：当前服务只提供询价与草稿，正式下单需接入平台采购通道',
          { retryable: false, data: { offerId: String(offerId), shopKey, requiredEnv: 'Z1688_ORDER_GATEWAY' } },
        );
      }
      throw new ContractError(
        ERROR_CODES.BUSINESS_REJECTED,
        `下单网关 ${gateway} 尚未实现适配：请在 tools/mcp-1688/src/adapters/real.js 中接入真实采购接口`,
      );
    },

    async login({ timeoutSec }) {
      calls.login += 1;
      return loginFn({ timeoutSec });
    },

    async checkLogin({ probeOnline = true } = {}) {
      calls.checkLogin += 1;
      return checkLoginFn({ probeOnline });
    },
  };
}
