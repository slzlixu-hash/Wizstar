/**
 * 浏览器 MAIN world 可直接执行的产品详情页 DOM / SSR 数据采集器。
 * 供 Playwright page.evaluate(collectOfferDomData) 与 ego MV3 扩展共同复用。
 * 必须保持完全自包含（不依赖任何 Node 模块或外部闭包变量）。
 */
export function collectOfferDomData() {
  const isShopHeader = (el) =>
    Boolean(
      el?.closest?.(
        '[class*="shop-info"], [class*="shop-header"], [class*="company"], header, [data-spm*="shop"], [data-spm*="company"]',
      ),
    );
  const isRecommendOrHeader = (el) =>
    Boolean(
      el?.closest?.(
        '[class*="shop-info"], [class*="shop-header"], [class*="recommend"], [class*="similar"], [class*="related"], [data-spm*="recommend"], [data-spm*="shop"], header, nav',
      ),
    );
  const txt = (sels, { excludeShopHeader = false } = {}) => {
    for (const s of sels) {
      for (const el of document.querySelectorAll(s)) {
        if (excludeShopHeader && isShopHeader(el)) continue;
        const t = el?.innerText?.trim();
        if (t) return t;
      }
    }
    return null;
  };
  const listTexts = (sels) => {
    const out = [];
    for (const s of sels) {
      for (const el of document.querySelectorAll(s)) {
        const t = el?.innerText?.trim();
        if (t) out.push(t);
      }
    }
    return out;
  };
  const imgUrls = (sels, { excludeHeaderAndRecommend = false } = {}) => {
    const out = [];
    for (const s of sels) {
      for (const el of document.querySelectorAll(s)) {
        if (excludeHeaderAndRecommend && isRecommendOrHeader(el)) continue;
        const u =
          el.getAttribute?.('data-lazyload-src') ||
          el.getAttribute?.('data-src') ||
          el.getAttribute?.('data-lazy-src') ||
          el.getAttribute?.('data-original') ||
          el.getAttribute?.('src') ||
          el.src;
        if (u) out.push(u);
      }
    }
    return out;
  };
  const safeJson = (val) => {
    if (!val || typeof val !== 'object') return null;
    try {
      return JSON.parse(JSON.stringify(val));
    } catch {
      return null;
    }
  };

  const extractLocationText = () => {
    const direct = txt([
      '[class*="send-address"]',
      '[class*="delivery-address"]',
      '[class*="offer-location"]',
      '[class*="logistics"] [class*="address"]',
      '[class*="send-city"]',
      '[class*="freight"] [class*="from"]',
      '[class*="delivery"] [class*="from"]',
    ]);
    if (direct) return direct;
    const containers = document.querySelectorAll(
      '[class*="logistics"], [class*="delivery"], [class*="freight"], [class*="shipping"], [class*="send"]',
    );
    for (const el of containers) {
      const text = (el.innerText || '').trim();
      if (!text) continue;
      const sendMatch = text.match(/发货地[:：\s]*([^\n|；;至到]{2,20})/);
      if (sendMatch) return sendMatch[1].trim();
      const fromMatch = text.match(/从\s*([^\s至到\n]{2,12})\s*(?:发货|寄出)/);
      if (fromMatch) return fromMatch[1].trim();
    }
    return null;
  };

  const collectDescSubtrees = () => {
    const detailImgs = [];
    const detailTexts = [];
    const visitedRoots = new Set();
    const collectRoot = (root, depth = 0) => {
      if (!root || depth > 8 || visitedRoots.has(root)) return;
      visitedRoots.add(root);
      const imgs = root.querySelectorAll ? root.querySelectorAll('img') : [];
      for (const el of imgs) {
        const u =
          el.getAttribute?.('data-lazyload-src') ||
          el.getAttribute?.('data-src') ||
          el.getAttribute?.('data-lazy-src') ||
          el.getAttribute?.('data-original') ||
          el.getAttribute?.('src') ||
          el.src;
        if (u) detailImgs.push(u);
      }
      if (typeof root.innerText === 'string' && root.innerText.trim()) {
        detailTexts.push(root.innerText.trim());
      } else if (root.children) {
        const childText = Array.from(root.children)
          .filter((c) => !/^(STYLE|SCRIPT|NOSCRIPT)$/i.test(c.tagName))
          .map((c) => (c.innerText || c.textContent || '').trim())
          .filter(Boolean)
          .join(' ');
        if (childText) detailTexts.push(childText);
      }
      const els = root.querySelectorAll ? root.querySelectorAll('*') : [];
      for (const el of els) {
        if (el.shadowRoot) collectRoot(el.shadowRoot, depth + 1);
        if (el.tagName === 'IFRAME') {
          try {
            const doc = el.contentDocument;
            if (doc && (doc.body || doc.documentElement)) {
              collectRoot(doc.body || doc.documentElement, depth + 1);
            }
          } catch {
            /* cross-origin iframe */
          }
        }
      }
    };

    const descSelectors = [
      '#detail',
      '.content-detail',
      '[class*="detail-desc"]',
      '[class*="offer-desc"]',
      '[id*="offer-desc"]',
      '[class*="desc-container"]',
    ];
    for (const sel of descSelectors) {
      for (const el of document.querySelectorAll(sel)) {
        collectRoot(el);
        if (el.shadowRoot) collectRoot(el.shadowRoot, 1);
      }
    }
    for (const el of document.querySelectorAll('*')) {
      if (el.shadowRoot && /detail|desc/i.test(`${el.tagName} ${el.id || ''} ${el.className || ''}`)) {
        collectRoot(el.shadowRoot, 1);
      }
    }
    return {
      detailImages: detailImgs,
      descriptionText: detailTexts.join('\n').trim() || null,
    };
  };

  const extractContextData = () => {
    const d = window.context?.result?.data;
    if (!d || typeof d !== 'object') return null;

    const attributes = [];
    const seen = new Set();
    const root = window.context || d;
    const stack = [{ v: root, depth: 0 }];
    while (stack.length && attributes.length === 0) {
      const { v, depth } = stack.shift();
      if (depth > 12 || !v || typeof v !== 'object' || seen.has(v)) continue;
      seen.add(v);
      if (Array.isArray(v)) {
        if (v.length > 0 && v[0] && typeof v[0] === 'object') {
          const first = v[0];
          if ((typeof first.name === 'string' || typeof first.property === 'string') && ('value' in first || 'values' in first)) {
            for (const item of v) {
              if (!item || typeof item !== 'object') continue;
              const name =
                typeof item.name === 'string'
                  ? item.name.trim()
                  : typeof item.property === 'string'
                    ? item.property.trim()
                    : '';
              let value = '';
              if (typeof item.value === 'string') value = item.value.trim();
              else if (Array.isArray(item.values)) value = item.values.filter((x) => typeof x === 'string').join(',');
              if (name && value) attributes.push({ name, value });
            }
          }
        }
        for (const item of v) stack.push({ v: item, depth: depth + 1 });
      } else {
        const direct = v.featureAttributes ?? v.productAttributes ?? v.attributes;
        if (Array.isArray(direct)) stack.unshift({ v: direct, depth: depth + 1 });
        for (const k of Object.keys(v)) {
          stack.push({ v: v[k], depth: depth + 1 });
        }
      }
    }

    return {
      productTitle: { fields: safeJson(d.productTitle?.fields) },
      description: { fields: safeJson(d.description?.fields) },
      gallery: { fields: safeJson(d.gallery?.fields) },
      productPackInfo: { fields: safeJson(d.productPackInfo?.fields) },
      logistics: { fields: safeJson(d.logistics?.fields) },
      delivery: { fields: safeJson(d.delivery?.fields) },
      featureAttributes: attributes,
    };
  };

  const extractFeGlobals = () => {
    const feg = window.FE_GLOBALS;
    if (!feg || typeof feg !== 'object') return null;
    return {
      offerLoginId: feg.offerLoginId ?? null,
      loginId: feg.loginId ?? null,
      memberId: feg.memberId ?? null,
    };
  };

  const shopLink = document.querySelector(
    'a[class*="company-name"], a[class*="shop-name"], .shop-info a[href*="1688.com"], a[href*=".1688.com/page/"]',
  );
  const videoEl = document.querySelector('video source[src], video[src]');
  const descSubtree = collectDescSubtrees();

  return {
    documentTitle: document.title,
    title: txt(
      ['[class*="title-text"]', '.title-content h1', '[data-spm="title"]', '[class*="offer-title"]', '[class*="product-title"]'],
      { excludeShopHeader: true },
    ),
    company: txt([
      '[class*="company-name"]',
      '[class*="shop-name"]',
      '.company-name',
      '.shop-company-name',
      '[data-spm*="company"]',
    ]),
    shopUrl: shopLink?.href || null,
    yearsText: txt(['[class*="shop-year"]', '[class*="tp-year"]', '[class*="year-badge"]', '.tp-logo']),
    locationText: extractLocationText(),
    priceText: txt(['[class*="price-text"]', '[class*="price"] .value', '.price-text']),
    moqText: txt(['[class*="moq"]', '[class*="begin-amount"]', '[class*="start-amount"]']),
    freightText: txt(['[class*="freight"] [class*="price"]', '[class*="freight-text"]', '[class*="logistics-cost"]']),
    mainImages: imgUrls(['[class*="gallery"] img', '#dt-tab img', '[class*="img-list"] img'], {
      excludeHeaderAndRecommend: true,
    }),
    detailImages: descSubtree.detailImages,
    descriptionText: descSubtree.descriptionText,
    videoUrl: videoEl?.getAttribute?.('src') || videoEl?.src || null,
    tags: listTexts(['[class*="service-tag"]', '[class*="guarantee"]', '[class*="tag-item"]']),
    badges: listTexts(['[class*="factory-tag"]', '[class*="strength-badge"]', '[class*="super-factory"]']),
    initData: safeJson(window.__INIT_DATA),
    storeData: safeJson(window.__STORE_DATA),
    iDetailData: safeJson(window.iDetailData),
    contextData: extractContextData(),
    feGlobals: extractFeGlobals(),
  };
}
