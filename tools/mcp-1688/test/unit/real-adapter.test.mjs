'use strict';

import assert from 'node:assert/strict';
import test from 'node:test';

import { createRealAdapter, toSupplierCandidate } from '../../src/adapters/real.js';
import { applyFilters, resolveFilters } from '../../src/domain/supplier-filters.js';
import { ERROR_CODES } from '../../src/core/errors.js';

function makeRichOffer(id, overrides = {}) {
  return {
    offerId: String(id),
    url: `https://detail.1688.com/offer/${id}.html`,
    title: `商品 ${id}`,
    price: { text: '¥3.50', min: 3.5, max: 5.0 },
    mainImages: [`https://cbu01.alicdn.com/${id}-main.jpg`],
    detailImages: [`https://cbu01.alicdn.com/${id}-detail.jpg`],
    description: `商品 ${id} 详细描述`,
    videoUrl: `https://cloud.video.taobao.com/${id}.mp4`,
    moq: 2,
    freight: { freeShipping: true, shippingFeeCents: 0, onePieceFreePostage: true, text: '包邮' },
    shippingFeeCents: 0,
    location: { province: '浙江', city: '温州' },
    supplier: {
      name: `温州工厂 ${id}`,
      shopUrl: `https://shop${id}.1688.com`,
      years: 6,
      verified: { factory: true, business: true, superFactory: false },
      tags: ['密文代发', '承诺48小时发货', '抖音', '7天无理由退换货'],
    },
    verified: { factory: true, business: true, superFactory: false },
    tags: ['密文代发', '承诺48小时发货', '抖音', '7天无理由退换货'],
    serviceTags: ['密文代发', '抖音'],
    shipHours: 48,
    collectionRate24h: 0.97,
    collectionRate48h: 1,
    onePieceFreePostage: true,
    sku: {
      price: '¥5.00',
      multiPrice: '¥3.50',
      props: [{ name: '颜色', values: ['白色'] }],
      skuCount: 1,
      skus: ['白色'],
    },
    skus: [{ skuId: `${id}01`, specText: '白色', price: 3.5, stock: 500, imageUrl: `https://cbu01.alicdn.com/${id}-main.jpg` }],
    ...overrides,
  };
}

test('toSupplierCandidate：完整映射 1688 真实标签、履约指标、freight 与对象/字符串 supplier', () => {
  const c1 = toSupplierCandidate({
    offerId: '674199987929',
    title: '艾草鞋垫',
    price: { text: '¥2.65', min: 2.65, max: 4.79 },
    moq: 1,
    supplier: {
      name: '温州双来鞋垫制造厂',
      shopUrl: 'https://shop.1688.com/1',
      years: 8,
      verified: { factory: true, business: true, superFactory: false },
      tags: ['密文代发', '承诺48小时发货', '淘宝(菜鸟)', '抖音', '7天包换'],
    },
    serviceTags: ['官方仓退货'],
    onePieceFreePostage: true,
    shippingFeeCents: 250,
    freight: { freeShipping: false, shippingFeeCents: 250, onePieceFreePostage: true },
    location: { province: '浙江', city: '温州' },
    collectionRate24h: 0.81,
    collectionRate48h: 1,
  });

  assert.equal(c1.supplier.name, '温州双来鞋垫制造厂');
  assert.equal(c1.supplier.years, 8);
  assert.equal(c1.metrics.shipHours, 48);
  assert.equal(c1.metrics.collectionRate24h, 0.81);
  assert.equal(c1.metrics.collectionRate48h, 1);
  assert.equal(c1.metrics.qualityRefundRate, null);
  assert.equal(c1.metrics.totalRefundRate, null);
  assert.equal(c1.metrics.experienceScore, null);
  assert.ok(c1.metrics.guarantees.includes('7day_return'));
  assert.ok(c1.metrics.guarantees.includes('strength_merchant'));
  assert.ok(c1.metrics.guarantees.includes('certified_factory'));
  assert.ok(c1.metrics.valueAdded.includes('dropship'));
  assert.ok(c1.metrics.valueAdded.includes('dropship_free_shipping'));
  assert.ok(c1.metrics.valueAdded.includes('label_douyin'));
  assert.ok(c1.metrics.valueAdded.includes('label_taobao'));

  // 兼容旧字符串 supplier、当天发货、免费赊账
  const c2 = toSupplierCandidate({
    offerId: '999001',
    title: '宠物棉衣',
    price: '¥19.90',
    supplier: '义乌萌宠制衣厂',
    tags: ['当天发货', '超级工厂', '免费赊账', '支持快手密文打单'],
  });
  assert.equal(c2.supplier.name, '义乌萌宠制衣厂');
  assert.equal(c2.price.min, 19.9);
  assert.equal(c2.metrics.shipHours, 12);
  assert.ok(c2.metrics.guarantees.includes('certified_factory'));
  assert.ok(c2.metrics.guarantees.includes('strength_merchant'));
  assert.ok(c2.metrics.valueAdded.includes('free_credit'));
  assert.ok(c2.metrics.valueAdded.includes('label_kuaishou'));
});

test('createRealAdapter：DI 注入下 getOffer/getSkuModel/getSupplierProfile 保留 F9 字段且不嵌套 supplier', async () => {
  const fixture = makeRichOffer('674199987929');
  const adapter = createRealAdapter({
    getOfferFn: async ({ offerId }) => ({ ...fixture, offerId }),
  });

  const detail = await adapter.getOffer({ offerId: '674199987929' });
  assert.equal(detail.mainImages.length, 1);
  assert.equal(detail.detailImages.length, 1);
  assert.equal(detail.videoUrl, 'https://cloud.video.taobao.com/674199987929.mp4');
  assert.equal(detail.shippingFeeCents, 0);
  assert.equal(detail.supplier.name, '温州工厂 674199987929');
  assert.equal(detail.skus.length, 1);

  const skuModel = await adapter.getSkuModel({ offerId: '674199987929' });
  assert.equal(skuModel.offerId, '674199987929');
  assert.equal(skuModel.skuCount, 1);
  assert.equal(skuModel.skus.length, 1);

  const profile = await adapter.getSupplierProfile({ offerId: '674199987929' });
  assert.equal(profile.supplier.name, '温州工厂 674199987929');
  assert.equal(typeof profile.supplier.name, 'string');
  assert.deepEqual(profile.location, { province: '浙江', city: '温州' });
  assert.equal(profile.verified.factory, true);
});

test('listSupplierCandidates：offerIds 预切分不截断、部分失败容错、全失败抛错', async () => {
  const fetchedIds = [];
  const adapter = createRealAdapter({
    getOfferFn: async ({ offerId }) => {
      fetchedIds.push(offerId);
      if (offerId === '100002') throw new Error('业务错误 404：offer 已下架');
      return makeRichOffer(offerId);
    },
  });

  const ids = Array.from({ length: 12 }, (_, i) => String(100001 + i));
  const candidates = await adapter.listSupplierCandidates({ offerIds: ids, limit: 3 });

  // limit=3 时依然拉取全部 12 个（上限 20）交给 applyFilters 过滤，跳过失败的 100002
  assert.equal(fetchedIds.length, 12);
  assert.equal(candidates.length, 11);
  assert.ok(!candidates.some((c) => c.offerId === '100002'));

  const allFailAdapter = createRealAdapter({
    getOfferFn: async ({ offerId }) => {
      throw new Error(`offer ${offerId} timeout`);
    },
  });
  await assert.rejects(() => allFailAdapter.listSupplierCandidates({ offerIds: ['111', '222'], limit: 5 }), /offer 111 timeout/);
});

test('listSupplierCandidates：keywords 放大抓取量；空范围优先读会话缓存，无缓存抛 40001 而非空 query', async () => {
  const searchCalls = [];
  const adapter = createRealAdapter({
    searchProductsFn: async ({ query, max }) => {
      searchCalls.push({ query, max });
      return {
        query,
        sort: 'relevance',
        url: 'https://s.1688.com',
        total: 2,
        offers: [makeRichOffer('200001'), makeRichOffer('200002')],
      };
    },
  });

  // 1) 空缓存 + 空范围 -> 直接 40001，绝不调用 searchProducts('')
  await assert.rejects(
    () => adapter.listSupplierCandidates({ limit: 5 }),
    (e) => e.code === ERROR_CODES.INVALID_PARAMS,
  );
  assert.equal(searchCalls.length, 0);

  // 2) keywords + limit=3 -> 至少抓 max=20
  const byKw = await adapter.listSupplierCandidates({ keywords: '宠物衣服', limit: 3 });
  assert.equal(searchCalls.length, 1);
  assert.equal(searchCalls[0].query, '宠物衣服');
  assert.equal(searchCalls[0].max, 20);
  assert.equal(byKw.length, 2);

  // 3) searchOffers 写入缓存后，空范围可直接命中会话缓存
  const cached = await adapter.listSupplierCandidates({ limit: 5 });
  assert.equal(cached.length, 2);
  assert.equal(searchCalls.length, 1);
});

test('回归测试：shipHours 边界（124小时发货不误判24h、72小时内发货被 default_price 淘汰）与数量词价格', () => {
  const c124 = toSupplierCandidate({
    offerId: '300001',
    title: '定制品',
    price: '100件起 ¥12.50',
    tags: ['124小时发货', '一件代发', '抖音密文'],
  });
  assert.equal(c124.metrics.shipHours, 124);
  assert.deepEqual(c124.price, { text: '100件起 ¥12.50', min: 12.5, max: 12.5 });

  const c72 = toSupplierCandidate({
    offerId: '300002',
    title: '72h发货商品',
    price: { text: '¥15.00', min: 15, max: 15 },
    tags: ['72小时内发货', '一件代发', '抖音密文'],
  });
  assert.equal(c72.metrics.shipHours, 72);

  const filtered = applyFilters([c124, c72], resolveFilters({ preset: 'default_price' }), {
    allowUnknownMetrics: true,
    limit: 10,
  });
  assert.equal(filtered.matched.length, 0);
  assert.equal(filtered.rejected.length, 2);
  assert.ok(filtered.rejected.every((r) => r.reasons.some((reason) => reason.code === 'shipping_too_slow')));
});

test('回归测试：rememberOffers 合并稀疏搜索结果时保留已缓存的 getOffer 富字段与 LRU 顺序', async () => {
  const rich = makeRichOffer('400001', {
    shipHours: 24,
    collectionRate24h: 0.99,
    collectionRate48h: 1,
    moq: 3,
    freight: { freeShipping: false, shippingFeeCents: 500, text: '¥5.00' },
    shippingFeeCents: 500,
  });
  const adapter = createRealAdapter({
    getOfferFn: async () => rich,
    searchProductsFn: async ({ query }) => ({
      query,
      sort: 'relevance',
      url: 'https://s.1688.com',
      total: 1,
      offers: [
        {
          offerId: '400001',
          title: '商品 400001',
          price: { text: '¥3.50', min: 3.5, max: 3.5 },
          supplier: { name: '温州工厂 400001', shopUrl: 'https://shop400001.1688.com', years: 6 },
          location: { province: '浙江', city: '温州' },
          tags: ['7天无理由退换货'],
        },
      ],
    }),
  });

  // 先用 getOffer 写入富字段，再用稀疏 searchOffers 刷新同一 offerId
  await adapter.getOffer({ offerId: '400001' });
  await adapter.searchOffers({ query: '宠物', max: 10 });

  const candidates = await adapter.listSupplierCandidates({ limit: 5 });
  assert.equal(candidates.length, 1);
  assert.equal(candidates[0].moq, 3);
  assert.equal(candidates[0].shippingFeeCents, 500);
  assert.equal(candidates[0].metrics.shipHours, 24);
  assert.equal(candidates[0].metrics.collectionRate24h, 0.99);
  assert.ok(candidates[0].metrics.valueAdded.includes('dropship'));
});
