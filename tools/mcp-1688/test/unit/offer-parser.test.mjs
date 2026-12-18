'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import iconv from 'iconv-lite';

import {
  extractOfferDetails,
  extractFullSkus,
  slimSku,
  parseProvinceCity,
  uniqueUrls,
  decodeDescBuffer,
  getOffer,
} from '../../src/tools/offer.js';

const DEBUG_RAW = JSON.parse(
  fs.readFileSync(new URL('../../.debug/offer-674199987929.json', import.meta.url), 'utf8'),
);

test('extractOfferDetails：解析真实抓包 .debug/offer-674199987929.json + 合成 DOM', () => {
  const result = extractOfferDetails({
    offerId: '674199987929',
    url: 'https://detail.1688.com/offer/674199987929.html',
    mtopRaws: DEBUG_RAW,
    descPayloads: [
      'var offer_details={"content":"<p>艾草鞋垫详情说明</p><img src=\\"//cbu01.alicdn.com/img/ibank/detail1.jpg\\"/><img data-lazyload-src=\\"https://cbu01.alicdn.com/img/ibank/detail2.jpg\\"/>"};',
    ],
    dom: {
      documentTitle: '艾草踩屎感柔软鞋垫 - 阿里巴巴',
      title: '艾草踩屎感柔软鞋垫夏季PU乳胶减震吸汗透气舒适运动鞋垫批发',
      company: '温州双来鞋垫制造厂',
      shopUrl: 'https://winport.1688.com/page/index.htm?memberId=2208351973251',
      yearsText: '诚信通8年',
      locationText: '浙江省温州市',
      videoUrl: '//cloud.video.taobao.com/play/u/123/p/1/e/6/t/1/demo.mp4',
    },
  });

  assert.equal(result.offerId, '674199987929');
  assert.equal(result.url, 'https://detail.1688.com/offer/674199987929.html');
  assert.equal(result.title, '艾草踩屎感柔软鞋垫夏季PU乳胶减震吸汗透气舒适运动鞋垫批发');

  // 价格区间（非字符串）
  assert.equal(typeof result.price, 'object');
  assert.equal(result.price.text, '￥2.65');
  assert.equal(result.price.min, 2.65);
  assert.equal(result.price.max, 4.79);

  // 媒体与描述
  assert.equal(result.mainImages.length, 5);
  assert.ok(result.mainImages.every((u) => u.startsWith('https://')));
  assert.deepEqual(result.detailImages, [
    'https://cbu01.alicdn.com/img/ibank/detail1.jpg',
    'https://cbu01.alicdn.com/img/ibank/detail2.jpg',
  ]);
  assert.equal(result.videoUrl, 'https://cloud.video.taobao.com/play/u/123/p/1/e/6/t/1/demo.mp4');
  assert.ok(result.description.includes('艾草除臭防脚臭更清新'));
  assert.ok(result.description.includes('材质: PU'));
  assert.ok(result.description.includes('艾草鞋垫详情说明'));

  // MOQ 与运费
  assert.equal(result.moq, 1);
  assert.equal(result.shippingFeeCents, 250);
  assert.equal(result.onePieceFreePostage, true);
  assert.equal(result.freight.freeShipping, false);
  assert.equal(result.freight.shippingFeeCents, 250);
  assert.equal(result.freight.onePieceFreePostage, true);
  assert.equal(result.freight.templateId, 14116986);
  assert.ok(result.freight.excludeAreas.includes('新疆'));

  // 产地（不能误用 freightInfo.recieveAddress 浙江省金华市）
  assert.deepEqual(result.location, { province: '浙江', city: '温州' });

  // 供应商与标签
  assert.equal(result.supplier.name, '温州双来鞋垫制造厂');
  assert.equal(result.supplier.years, 8);
  assert.equal(result.supplier.shopUrl, 'https://winport.1688.com/page/index.htm?memberId=2208351973251');
  assert.ok(result.supplier.tags.includes('密文代发'));
  assert.ok(result.supplier.tags.includes('承诺48小时发货'));
  assert.ok(result.supplier.tags.includes('官方仓退货'));
  assert.ok(result.supplier.tags.includes('抖音'));
  assert.deepEqual(result.tags, result.supplier.tags);
  assert.deepEqual(result.verified, result.supplier.verified);

  // mmga 履约指标
  assert.equal(result.shipHours, 48);
  assert.equal(result.collectionRate24h, 0.81);
  assert.equal(result.collectionRate48h, 1);
  assert.equal(result.demand.orderCount, 5614);
  assert.equal(result.demand.repurchaseRate, 26.14);

  // 向后兼容的 slimSku
  assert.equal(result.sku.price, '￥4.79');
  assert.equal(result.sku.multiPrice, '￥2.65');
  assert.equal(result.sku.skuCount, 6);
  assert.equal(result.sku.skus.length, 6);
  assert.ok(result.sku.skus.every((s) => s.includes('>') && !s.includes('&gt;')));

  // 完整 skus[]
  assert.equal(result.skus.length, 6);
  for (const s of result.skus) {
    assert.ok(/^\d+$/.test(s.skuId));
    assert.ok(s.specText.startsWith('绿底黑面>'));
    assert.equal(s.price, 2.65);
    assert.ok(typeof s.stock === 'number' && s.stock > 0);
    assert.equal(
      s.imageUrl,
      'https://cbu01.alicdn.com/img/ibank/O1CN018Vxsvm1Zt0MbGUmF3_!!2208351973251-0-cib.jpg',
    );
  }
});

test('extractFullSkus + slimSku：超过 40 个 SKU 时 sku 保持 40 上限而 skus[] 返回全量', () => {
  const skuInfoMap = {};
  for (let i = 1; i <= 55; i += 1) {
    skuInfoMap[`黑色&gt;码${i}`] = {
      skuId: 10000 + i,
      price: '12.50',
      multiPrice: '9.80',
      canBookCount: 100 + i,
    };
  }
  const woscModel = {
    skuPriceScale: '￥12.50',
    skuMultiPriceScale: '￥9.80',
    skuProps: [{ prop: '颜色', value: [{ name: '黑色', imageUrl: '//cbu01.alicdn.com/black.jpg' }] }],
    skuInfoMap,
  };

  const slim = slimSku(woscModel);
  assert.equal(slim.skuCount, 55);
  assert.equal(slim.skus.length, 40);

  const full = extractFullSkus(woscModel, ['https://cbu01.alicdn.com/main.jpg']);
  assert.equal(full.length, 55);
  assert.equal(full[54].skuId, '10055');
  assert.equal(full[54].specText, '黑色>码55');
  assert.equal(full[54].price, 9.8);
  assert.equal(full[54].stock, 155);
  assert.equal(full[54].imageUrl, 'https://cbu01.alicdn.com/black.jpg');
});

test('边界校验：h1 不污染 supplier.name；freightInfo.recieveAddress 不误作发货地；无 mtop 走 SSR/DOM 兜底', () => {
  // 1) recieveAddress 存在但无卖家发货地时，location 必须保持 null
  const withOnlyBuyerAddr = extractOfferDetails({
    offerId: '123456',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            sellerLoginId: '测试源头工厂',
            skuSelectorModel: {
              freightInfo: {
                recieveAddress: '浙江省金华市',
                receiveAddress: '浙江省金华市',
                totalCost: 0,
                freeDeliverFee: true,
              },
            },
          },
        },
      },
    ],
    dom: {
      documentTitle: '新款宠物衣服 - 阿里巴巴',
      title: '新款宠物衣服秋冬保暖卫衣',
      company: null,
    },
  });

  assert.equal(withOnlyBuyerAddr.title, '新款宠物衣服秋冬保暖卫衣');
  assert.equal(withOnlyBuyerAddr.supplier.name, '测试源头工厂');
  assert.deepEqual(withOnlyBuyerAddr.location, { province: null, city: null });
  assert.equal(withOnlyBuyerAddr.shippingFeeCents, 0);
  assert.equal(withOnlyBuyerAddr.freight.freeShipping, true);

  // 2) 纯 SSR + DOM 兜底
  const domFallback = extractOfferDetails({
    offerId: '888888',
    mtopRaws: [],
    descPayloads: ['<div class="desc"><p>纯棉透气面料</p><img src="//img.alicdn.com/d.jpg"/><img src="https://img.alicdn.com/spacer.gif"/></div>'],
    dom: {
      documentTitle: '纯棉宠物背心 - 阿里巴巴',
      company: '广州萌宠服饰有限公司',
      shopUrl: '//shop888.1688.com',
      yearsText: '5年',
      locationText: '广东 深圳',
      priceText: '¥15.50 - ¥18.00',
      moqText: '3件起批',
      freightText: '全国包邮',
      mainImages: ['//cbu01.alicdn.com/m1.jpg', 'https://cbu01.alicdn.com/m1.jpg'],
      videoUrl: '//cloud.video.taobao.com/v1.mp4',
      tags: ['7天无理由退换货', '实力商家'],
      initData: {
        globalData: {
          subject: '纯棉宠物背心夏季薄款',
        },
      },
    },
  });

  assert.equal(domFallback.title, '纯棉宠物背心夏季薄款');
  assert.equal(domFallback.supplier.name, '广州萌宠服饰有限公司');
  assert.equal(domFallback.supplier.shopUrl, 'https://shop888.1688.com');
  assert.equal(domFallback.supplier.years, 5);
  assert.equal(domFallback.supplier.verified.business, true);
  assert.deepEqual(domFallback.location, { province: '广东', city: '深圳' });
  assert.deepEqual(domFallback.price, { text: '¥15.50 - ¥18.00', min: 15.5, max: 18 });
  assert.equal(domFallback.moq, 3);
  assert.equal(domFallback.shippingFeeCents, 0);
  assert.equal(domFallback.freight.freeShipping, true);
  assert.deepEqual(domFallback.mainImages, ['https://cbu01.alicdn.com/m1.jpg']);
  assert.deepEqual(domFallback.detailImages, ['https://img.alicdn.com/d.jpg']);
  assert.equal(domFallback.videoUrl, 'https://cloud.video.taobao.com/v1.mp4');
  assert.ok(domFallback.description.includes('纯棉透气面料'));
});

test('parseProvinceCity：解析常见省市及直辖市格式', () => {
  assert.deepEqual(parseProvinceCity('浙江省温州市'), { province: '浙江', city: '温州' });
  assert.deepEqual(parseProvinceCity('上海市'), { province: '上海', city: '上海' });
  assert.deepEqual(parseProvinceCity('发货地：广东省 东莞市'), { province: '广东', city: '东莞' });
  assert.deepEqual(parseProvinceCity(''), { province: null, city: null });
});

test('getOffer：通过 runInPage 注入假页面，拦截 wosc/mmga/desc 并处理异常状态', async () => {
  const runInPageOk = async (fn) => {
    const handlers = new Map();
    const fakePage = {
      on(ev, h) {
        handlers.set(ev, h);
      },
      off(ev) {
        handlers.delete(ev);
      },
      url() {
        return 'https://detail.1688.com/offer/674199987929.html';
      },
      async goto() {
        const h = handlers.get('response');
        if (!h) return;
        for (const item of DEBUG_RAW) {
          const api = item.api || '';
          await h({
            url: () => `https://h5api.m.1688.com/h5/${api}/1.0/`,
            text: async () => `mtopjsonp1(${JSON.stringify(item)})`,
          });
        }
        await h({
          url: () => 'https://desc.alicdn.com/getDetailDesc.htm',
          text: async () => '<p>详情描述</p><img src="https://cbu01.alicdn.com/detail-x.jpg"/>',
        });
      },
      async evaluate() {
        return {
          documentTitle: '艾草鞋垫 - 阿里巴巴',
          title: '艾草鞋垫',
          company: '温州双来鞋垫制造厂',
          locationText: '浙江 温州',
        };
      },
    };
    return fn(fakePage);
  };

  const offer = await getOffer(
    { offerId: '674199987929' },
    { runInPage: runInPageOk, waitTimeoutMs: 100, settleMs: 0, scrollDelayMs: 0 },
  );
  assert.equal(offer.offerId, '674199987929');
  assert.equal(offer.mainImages.length, 5);
  assert.deepEqual(offer.detailImages, ['https://cbu01.alicdn.com/detail-x.jpg']);
  assert.equal(offer.skus.length, 6);
  assert.equal(offer.shippingFeeCents, 250);

  await assert.rejects(() => getOffer({ offerId: 'not-a-number' }, { runInPage: runInPageOk }), /offerId 必须是数字/);

  const runInPageLogin = async (fn) =>
    fn({
      on() {},
      off() {},
      url: () => 'https://login.1688.com/member/signin.htm',
      async goto() {},
    });
  await assert.rejects(
    () => getOffer({ offerId: '674199987929' }, { runInPage: runInPageLogin, waitTimeoutMs: 0, settleMs: 0, scrollDelayMs: 0 }),
    /NOT_LOGGED_IN/,
  );

  const runInPageBlocked = async (fn) =>
    fn({
      on() {},
      off() {},
      url: () => 'https://detail.1688.com/punish?x5secdata=abc',
      async goto() {},
    });
  await assert.rejects(
    () => getOffer({ offerId: '674199987929' }, { runInPage: runInPageBlocked, waitTimeoutMs: 0, settleMs: 0, scrollDelayMs: 0 }),
    /RISK_CONTROL/,
  );

  // 客户端在 domcontentloaded 后 JS 跳转到 punish 且无 mtopPayload 时，wait 后复检应抛出 RISK_CONTROL
  const runInPageLateRedirect = async (fn) => {
    let currentUrl = 'https://detail.1688.com/offer/674199987929.html';
    return fn({
      on() {},
      off() {},
      url: () => currentUrl,
      async goto() {
        setTimeout(() => {
          currentUrl = 'https://detail.1688.com/punish?x5secdata=late';
        }, 10);
      },
    });
  };
  await assert.rejects(
    () => getOffer({ offerId: '674199987929' }, { runInPage: runInPageLateRedirect, waitTimeoutMs: 80, settleMs: 30, scrollDelayMs: 0 }),
    /RISK_CONTROL/,
  );
});

test('回归测试：empty skuInfoMap 回退 originalSkuInfoMap/tradeModel.skuMap 且 sku 与 skus[] 同步', () => {
  const originalSkuInfoMap = {};
  for (let i = 1; i <= 50; i += 1) {
    originalSkuInfoMap[`白色&gt;${i}码`] = {
      skuId: 20000 + i,
      price: '15.00',
      canBookCount: 50,
    };
  }
  const fromOrig = extractOfferDetails({
    offerId: '500001',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuInfoMap: {},
            originalSkuInfoMap,
          },
        },
      },
    ],
  });
  assert.equal(fromOrig.skus.length, 50);
  assert.equal(fromOrig.sku.skuCount, 50);
  assert.equal(fromOrig.sku.skus.length, 40);
  assert.equal(fromOrig.sku.skus[0], '白色>1码');

  const fromTradeMap = extractOfferDetails({
    offerId: '500002',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuInfoMap: {},
            originalSkuInfoMap: {},
            skuSelectorModel: {
              tradeModel: {
                skuMap: [
                  { skuId: 30001, specAttrs: '蓝色&gt;L', price: '18.50', canBookCount: 20 },
                  { skuId: 30002, specAttrs: '蓝色&gt;XL', price: '19.50', canBookCount: 15 },
                ],
              },
            },
          },
        },
      },
    ],
  });
  assert.equal(fromTradeMap.skus.length, 2);
  assert.equal(fromTradeMap.sku.skuCount, 2);
  assert.deepEqual(fromTradeMap.sku.skus, ['蓝色>L', '蓝色>XL']);
  assert.equal(fromTradeMap.skus[0].price, 18.5);
});

test('回归测试：零价 SKU 不阻塞 priceText 兜底且数量词不污染 price.max', () => {
  const zeroSkuWithDom = extractOfferDetails({
    offerId: '500003',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuInfoMap: {
              默认: { skuId: 1, price: 0 },
            },
          },
        },
      },
    ],
    dom: { priceText: '100件起 ¥12.50' },
  });
  assert.deepEqual(zeroSkuWithDom.price, { text: '100件起 ¥12.50', min: 12.5, max: 12.5 });

  const zeroSkuWithMmga = extractOfferDetails({
    offerId: '500004',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuInfoMap: { 默认: { skuId: 1, price: 0 } },
          },
        },
      },
      {
        api: 'mtop.1688.mmga.offerdetail.service',
        data: {
          currentOffer: { price: '2-10件 ¥16.80' },
        },
      },
    ],
  });
  assert.equal(zeroSkuWithMmga.price.min, 16.8);
  assert.equal(zeroSkuWithMmga.price.max, 16.8);
});

test('回归测试：负 totalCost 哨兵与满额条件包邮不误判为 0 元包邮', () => {
  const negCostNoDom = extractOfferDetails({
    offerId: '500005',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuSelectorModel: {
              freightInfo: { totalCost: -1, freeDeliverFee: false },
            },
          },
        },
      },
    ],
  });
  assert.equal(negCostNoDom.shippingFeeCents, null);
  assert.equal(negCostNoDom.freight.freeShipping, false);

  const negCostWithConditionalText = extractOfferDetails({
    offerId: '500006',
    mtopRaws: [
      {
        data: {
          skuSelectorBizModel: {
            skuSelectorModel: {
              freightInfo: { totalCost: -1, freeDeliverFee: false },
            },
          },
        },
      },
    ],
    dom: { freightText: '快递 ¥10.00（满200元包邮）' },
  });
  assert.equal(negCostWithConditionalText.shippingFeeCents, 1000);
  assert.equal(negCostWithConditionalText.freight.freeShipping, false);

  const onlyConditionalFree = extractOfferDetails({
    offerId: '500007',
    dom: { freightText: '满200元包邮' },
  });
  assert.equal(onlyConditionalFree.shippingFeeCents, null);
  assert.equal(onlyConditionalFree.freight.freeShipping, false);
});

test('回归测试：shipHours 边界（124小时发货/72小时内发货/3天内发货/24小时揽收率）与非 gif 像素过滤', () => {
  const offer124 = extractOfferDetails({
    offerId: '500008',
    dom: { tags: ['24小时揽收率≥95%', '124小时发货'] },
  });
  assert.equal(offer124.shipHours, 124);

  const offer72 = extractOfferDetails({
    offerId: '500009',
    mtopRaws: [
      {
        api: 'mtop.1688.mmga.offerdetail.service',
        data: {
          deliveryLimitTimeModel: { limitTimeDesc: '72小时内发货' },
          currentOffer: { imageUrl: 'https://img.alicdn.com/pixel.png' },
        },
      },
    ],
  });
  assert.equal(offer72.shipHours, 72);
  assert.deepEqual(offer72.mainImages, []);

  const offerDays = extractOfferDetails({
    offerId: '500010',
    mtopRaws: [
      {
        api: 'mtop.1688.mmga.offerdetail.service',
        data: {
          currentOffer: { imageUrl: 'https://img.alicdn.com/spacer.gif' },
        },
      },
      {
        api: 'mtop.1688.mmga.offerdetail.service',
        data: {
          currentOffer: { imageUrl: '//img.alicdn.com/valid-offer.jpg' },
        },
      },
    ],
    dom: { tags: ['3天内发货'] },
  });
  assert.equal(offerDays.shipHours, 72);
  assert.deepEqual(offerDays.mainImages, ['https://img.alicdn.com/valid-offer.jpg']);

  // parseProvinceCity：省市区无空格与无省份城市区县
  assert.deepEqual(parseProvinceCity('浙江省温州市鹿城区'), { province: '浙江', city: '温州' });
  assert.deepEqual(parseProvinceCity('温州市鹿城区'), { province: null, city: '温州' });
});

test('回归测试：company-h1 不覆盖真实商品标题，且 工厂直供 正确识别为 verified.factory', () => {
  // 1) dom.title 误抓成公司名时，优先取 mmgaTitle / context productTitle / documentTitle
  const withMmga = extractOfferDetails({
    offerId: '827368505495',
    mtopRaws: [
      {
        api: 'mtop.1688.mmga.offerdetail.service',
        data: {
          currentOffer: { title: '跨境圣诞宠物卫衣秋冬加绒猫咪狗狗衣服' },
        },
      },
    ],
    dom: {
      documentTitle: '跨境圣诞宠物卫衣 - 阿里巴巴',
      title: '义乌市赫比宠物用品有限公司',
      company: '义乌市赫比宠物用品有限公司',
      tags: ['工厂直供', '支持一件代发'],
    },
  });
  assert.equal(withMmga.title, '跨境圣诞宠物卫衣秋冬加绒猫咪狗狗衣服');
  assert.equal(withMmga.supplier.name, '义乌市赫比宠物用品有限公司');
  assert.equal(withMmga.verified.factory, true);
  assert.equal(withMmga.supplier.verified.factory, true);

  // 2) 无 mtop 时，dom.title === company 必须退让给 documentTitle
  const docFallback = extractOfferDetails({
    offerId: '827368505496',
    dom: {
      documentTitle: '冬季宠物保暖连帽衫 - 阿里巴巴',
      title: '义乌市赫比宠物用品有限公司',
      company: '义乌市赫比宠物用品有限公司',
    },
  });
  assert.equal(docFallback.title, '冬季宠物保暖连帽衫');
});

test('window.context + detailUrl 解析：productTitle/gallery/featureAttributes/offer_details JSONP 与 lazyload 属性顺序', () => {
  const result = extractOfferDetails({
    offerId: '967805699034',
    descPayloads: [
      'var offer_details={"content":"<div><p>加绒保暖宠物蜜蜂卫衣</p><img src=\\"https://img.alicdn.com/spacer.gif\\" data-lazyload-src=\\"//cbu01.alicdn.com/img/d1.jpg\\"/><img data-src=\\"//cbu01.alicdn.com/img/d2.png\\"/></div>"};',
    ],
    dom: {
      title: '义乌市亿卡宠物用品商行',
      company: '义乌市亿卡宠物用品商行',
      contextData: {
        result: {
          data: {
            productTitle: {
              fields: {
                title: '小蜜蜂宠物衣服秋冬加绒狗衣服泰迪比熊卫衣',
                shopInfo: { companyName: '义乌市亿卡宠物用品商行', province: '江苏省', city: '徐州市' },
              },
            },
            description: {
              fields: {
                detailUrl: '//descnew.taobao.com/i8/967805699034.desc',
                leafCategoryId: 12345,
              },
            },
            gallery: {
              fields: {
                mainImage: [
                  { fullPathImageURI: 'https://cbu01.alicdn.com/img/m1.jpg' },
                  { imageURI: 'img/ibank/m2.jpg' },
                ],
                video: { url: '//cloud.video.taobao.com/v967.mp4' },
              },
            },
            globalData: {
              model: {
                offerDetail: {
                  featureAttributes: [
                    { name: '材质', value: '抓绒' },
                    { name: '适用季节', values: ['秋', '冬'] },
                  ],
                },
              },
            },
          },
        },
      },
      feGlobals: { offerLoginId: 'yika_pet', memberId: '2218802724588' },
    },
  });

  assert.equal(result.title, '小蜜蜂宠物衣服秋冬加绒狗衣服泰迪比熊卫衣');
  assert.deepEqual(result.mainImages, [
    'https://cbu01.alicdn.com/img/m1.jpg',
    'https://cbu01.alicdn.com/img/ibank/m2.jpg',
  ]);
  assert.deepEqual(result.detailImages, [
    'https://cbu01.alicdn.com/img/d1.jpg',
    'https://cbu01.alicdn.com/img/d2.png',
  ]);
  assert.equal(result.videoUrl, 'https://cloud.video.taobao.com/v967.mp4');
  assert.deepEqual(result.location, { province: '江苏', city: '徐州' });
  assert.ok(result.description.includes('材质: 抓绒'));
  assert.ok(result.description.includes('适用季节: 秋,冬'));
  assert.ok(result.description.includes('加绒保暖宠物蜜蜂卫衣'));
});

test('mainImages / detailImages URL 过滤：剔除 .svg、tps-*-*、gg_dtc.png 并按 base 去重 _.webp', () => {
  const result = extractOfferDetails({
    offerId: '900100',
    descPayloads: [
      '<img src="https://img.alicdn.com/icon-tps-15-8.png"/><img src="https://cbu01.alicdn.com/d1.jpg_.webp"/><img src="https://cbu01.alicdn.com/d1.jpg"/><img src="https://cbu01.alicdn.com/only-webp.png_.webp"/>',
    ],
    dom: {
      documentTitle: '测试商品 - 阿里巴巴',
      mainImages: [
        'https://gw.alicdn.com/tfs/O1CN01-tps-127-22.svg',
        'https://cbu01.alicdn.com/gg_dtc.png',
        'https://img.alicdn.com/badge-tps-32-16.png',
        'https://cbu01.alicdn.com/main1.jpg_.webp',
        'https://cbu01.alicdn.com/main1.jpg',
        'https://cbu01.alicdn.com/main2.png_.webp',
      ],
    },
  });

  assert.deepEqual(result.mainImages, [
    'https://cbu01.alicdn.com/main1.jpg',
    'https://cbu01.alicdn.com/main2.png_.webp',
  ]);
  assert.deepEqual(result.detailImages, [
    'https://cbu01.alicdn.com/d1.jpg',
    'https://cbu01.alicdn.com/only-webp.png_.webp',
  ]);
});

test('getOffer：网络未捕获 desc 时渐进滚动并主动抓取 detailUrl（支持 // 协议与 Shadow/iframe 兜底）', async () => {
  const scrollOffsets = [];
  const requestedUrls = [];

  const runInPageDetailFetch = async (fn) => {
    const handlers = new Map();
    const fakePage = {
      on(ev, h) {
        handlers.set(ev, h);
      },
      off(ev) {
        handlers.delete(ev);
      },
      url: () => 'https://detail.1688.com/offer/827368505495.html',
      async goto() {
        const h = handlers.get('response');
        if (h) {
          for (const item of DEBUG_RAW) {
            const api = item.api || '';
            await h({
              url: () => `https://h5api.m.1688.com/h5/${api}/1.0/`,
              text: async () => `mtopjsonp1(${JSON.stringify(item)})`,
            });
          }
        }
      },
      request: {
        async get(u) {
          requestedUrls.push(u);
          return {
            ok: () => true,
            headers: () => ({ 'content-type': 'text/html; charset=utf-8' }),
            text: async () =>
              'var offer_details={"content":"<p>主动抓取的详情文本</p><img data-lazyload-src=\\"//itemcdn.1688.com/detail-fetched.jpg\\"/>"};',
          };
        },
      },
      async evaluate(fnOrArg) {
        const src = String(fnOrArg);
        if (src.includes('scrollTo')) {
          const m = src.match(/1500|3200/);
          scrollOffsets.push(m ? Number(m[0]) : 0);
          return;
        }
        return {
          documentTitle: '宠物卫衣 - 阿里巴巴',
          title: '温州双来服饰有限公司',
          company: '温州双来服饰有限公司',
          contextData: {
            productTitle: { fields: { title: '真实产品标题：宠物加绒卫衣' } },
            description: { fields: { detailUrl: '//itemcdn.1688.com/desc/827368505495.html' } },
          },
          detailImages: ['//cbu01.alicdn.com/shadow-iframe-fallback.jpg'],
          descriptionText: '来自ShadowDOM详情文本',
        };
      },
    };
    return fn(fakePage);
  };

  const offer = await getOffer(
    { offerId: '827368505495' },
    { runInPage: runInPageDetailFetch, waitTimeoutMs: 100, settleMs: 0, scrollDelayMs: 10 },
  );

  assert.deepEqual(scrollOffsets, [1500, 3200]);
  assert.deepEqual(requestedUrls, ['https://itemcdn.1688.com/desc/827368505495.html']);
  assert.equal(offer.title, '真实产品标题：宠物加绒卫衣');
  assert.deepEqual(offer.detailImages, [
    'https://itemcdn.1688.com/detail-fetched.jpg',
    'https://cbu01.alicdn.com/shadow-iframe-fallback.jpg',
  ]);
  assert.ok(offer.description.includes('主动抓取的详情文本'));
  assert.ok(offer.description.includes('来自ShadowDOM详情文本'));
});

test('回归测试：uniqueUrls 过滤 *-gg_dtc.png 徽章并忽略 query string 去重 _.webp', () => {
  const urls = uniqueUrls([
    'https://img.alicdn.com/imgextra/i2/O1CN01_!!600-2-gg_dtc.png',
    'https://img.alicdn.com/imgextra/i2/O1CN01_!!600_gg_dtc.png?v=1',
    'https://cbu01.alicdn.com/img/ibank/b.jpg_.webp?x=1',
    'https://cbu01.alicdn.com/img/ibank/b.jpg',
    'https://cbu01.alicdn.com/img/ibank/c.png_.webp?x=2',
    'https://cbu01.alicdn.com/img/ibank/c.png?y=3',
    'https://cbu01.alicdn.com/img/ibank/only.gif_.webp?x=1',
  ]);

  assert.deepEqual(urls, [
    'https://cbu01.alicdn.com/img/ibank/b.jpg',
    'https://cbu01.alicdn.com/img/ibank/c.png?y=3',
    'https://cbu01.alicdn.com/img/ibank/only.gif_.webp?x=1',
  ]);
});

test('回归测试：GBK 编码 detailUrl 响应缺少 charset=gbk 请求头时不产生 \\uFFFD 乱码', async () => {
  const gbkPayload = 'var offer_details={"content":"<p>纯棉透气宠物衣服</p><img src=\\"//cbu01.alicdn.com/img/ibank/detail_gbk_1.jpg\\"/>"};';
  const gbkBuf = iconv.encode(gbkPayload, 'gbk');

  assert.equal(decodeDescBuffer(gbkBuf, 'application/javascript'), gbkPayload);
  assert.ok(!decodeDescBuffer(gbkBuf, 'application/javascript').includes('\uFFFD'));

  const utf8Payload = 'var offer_details={"content":"<p>UTF8宠物服饰详情</p>"};';
  assert.equal(decodeDescBuffer(Buffer.from(utf8Payload, 'utf8'), 'application/javascript'), utf8Payload);

  const runInPageGbkNoCharset = async (fn) => {
    const handlers = new Map();
    const fakePage = {
      on(ev, h) {
        handlers.set(ev, h);
      },
      off(ev) {
        handlers.delete(ev);
      },
      url: () => 'https://detail.1688.com/offer/967805699034.html',
      async goto() {
        const h = handlers.get('response');
        if (h) {
          for (const item of DEBUG_RAW) {
            const api = item.api || '';
            await h({
              url: () => `https://h5api.m.1688.com/h5/${api}/1.0/`,
              text: async () => `mtopjsonp1(${JSON.stringify(item)})`,
            });
          }
        }
      },
      request: {
        async get() {
          return {
            ok: () => true,
            headers: () => ({ 'content-type': 'application/javascript' }),
            body: async () => gbkBuf,
            text: async () => gbkBuf.toString('utf8'),
          };
        },
      },
      async evaluate() {
        return {
          documentTitle: '宠物衣服 - 阿里巴巴',
          title: '纯棉透气宠物衣服秋冬款',
          company: '义乌市测试服饰厂',
          contextData: {
            productTitle: { fields: { title: '纯棉透气宠物衣服秋冬款' } },
            description: { fields: { detailUrl: '//descnew.taobao.com/i8/967805699034.desc' } },
          },
        };
      },
    };
    return fn(fakePage);
  };

  const offer = await getOffer(
    { offerId: '967805699034' },
    { runInPage: runInPageGbkNoCharset, waitTimeoutMs: 100, settleMs: 0, scrollDelayMs: 0 },
  );

  assert.ok(offer.description.includes('纯棉透气宠物衣服'));
  assert.ok(!offer.description.includes('\uFFFD'));
  assert.deepEqual(offer.detailImages, ['https://cbu01.alicdn.com/img/ibank/detail_gbk_1.jpg']);
});

test('extractOfferDetails：dom.dropshipPricing 优先覆盖货价+运费并计算 purchasePriceCents（9.9+3=12.9）', () => {
  const details = extractOfferDetails({
    offerId: '1094876770391',
    url: 'https://detail.1688.com/offer/1094876770391.html',
    dom: {
      title: '冬季保暖宠物衣服马甲',
      dropshipPricing: {
        source: 'dropship_modal',
        unitPriceYuan: 9.9,
        unitPriceCents: 990,
        shippingFeeYuan: 3,
        shippingFeeCents: 300,
        totalPurchaseYuan: 12.9,
        totalPurchaseCents: 1290,
        freeShipping: false,
      },
    },
  });

  assert.equal(details.price.min, 9.9);
  assert.equal(details.price.text, '¥9.90');
  assert.equal(details.shippingFeeCents, 300);
  assert.equal(details.freight.freeShipping, false);
  assert.equal(details.freight.text, '¥3.00');
  assert.equal(details.purchasePriceCents, 1290);
  assert.equal(details.dropshipPrice.totalPurchaseCents, 1290);
});
