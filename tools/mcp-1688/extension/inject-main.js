/**
 * inject-main.js —— MAIN world 探针（document_start 注入）
 *
 * 职责：
 *   1. 三路只读被动网络捕获：
 *      - 原型级链式 hook XMLHttpRequest.prototype.open / send（含 800ms 守护，不锁 window.XMLHttpRequest，保留 baxia/x5sec 签名链）
 *      - window.fetch 包装（普通赋值）
 *      - <script src="...&callback=mtopjsonpN"> JSONP 回调拦截
 *   2. 在 MAIN world 执行与 Node 侧共享同源逻辑的 DOM/SSR 数据采集（collectOfferDomData）：
 *      Shadow DOM + 同源 iframe + window.context.result.data + __INIT_DATA/__STORE_DATA/iDetailData/FE_GLOBALS。
 *   3. 严格 channelToken 校验：仅在收到 content-isolated.js 转发的合法 token 后才响应采集读取指令。
 *
 * 安全红线：绝不读取或回传 document.cookie，绝不绕过或自动化滑块验证。
 */
(function () {
  'use strict';

  const FLAG = '__WIZSTAR_1688_MAIN_INSTALLED__';
  if (window[FLAG]) return;
  window[FLAG] = true;

  const SRC_IN = 'wizstar_1688_content';
  const SRC_OUT = 'wizstar_1688_inject';

  const RECOMMEND_RE = /mtop\.relationrecommend\.wirelessrecommend\.recommend/i;
  const SKU_RE = /wosc\.queryofferskuselectormodel/i;
  const MMGA_RE = /mtop\.1688\.mmga\.offerdetail\.service/i;
  const DESC_RE = /descnew\.|itemcdn\.|offerdetail\.desc|getDetailDesc|desc\.alicdn\.com/i;
  const HOOK_TAG = '__wz1688Hooked';
  const MAX_CAPTURED = 150;
  const MAX_ENTRY_CHARS = 8 * 1024 * 1024;

  let channelToken = null;
  const captured = [];

  function toHref(raw) {
    try {
      return new URL(String(raw || ''), location.href).href;
    } catch {
      return String(raw || '');
    }
  }

  function classifyUrl(url) {
    if (!url) return null;
    if (SKU_RE.test(url)) return 'wosc';
    if (MMGA_RE.test(url)) return 'mmga';
    if (RECOMMEND_RE.test(url)) return 'recommend';
    if (DESC_RE.test(url)) return 'desc';
    return null;
  }

  function pushCapture(kind, url, text, status = 200) {
    if (!kind || typeof text !== 'string') return;
    const clipped = text.length > MAX_ENTRY_CHARS ? text.slice(0, MAX_ENTRY_CHARS) : text;
    if (captured.length >= MAX_CAPTURED) {
      captured.shift();
    }
    captured.push({
      kind,
      url: toHref(url),
      text: clipped,
      hasReplacementChar: clipped.includes('\uFFFD'),
      status: Number(status) || 200,
      ts: Date.now(),
    });
  }

  function postOut(type, payload = {}) {
    window.postMessage({ source: SRC_OUT, type, channelToken, ...payload }, '*');
  }

  // ------------------------------------------------------------- 1) XHR 原型链式 Hook
  const XHRProto = window.XMLHttpRequest && window.XMLHttpRequest.prototype;

  function installXhrHook() {
    if (!XHRProto) return false;
    const baseOpen = XHRProto.open;
    const baseSend = XHRProto.send;
    if (typeof baseOpen !== 'function' || typeof baseSend !== 'function') return false;
    if (baseOpen[HOOK_TAG] && baseSend[HOOK_TAG]) return true;

    const wrappedOpen = function (method, url, ...rest) {
      try {
        this.__wz1688Url = toHref(url);
        this.__wz1688Kind = classifyUrl(this.__wz1688Url);
      } catch {
        /* ignore */
      }
      return baseOpen.call(this, method, url, ...rest);
    };

    const wrappedSend = function (body) {
      try {
        if (this.__wz1688Kind) {
          this.addEventListener('loadend', () => {
            try {
              const kind = this.__wz1688Kind;
              const u = this.__wz1688Url || '';
              let text = '';
              if (!this.responseType || this.responseType === 'text') {
                text = String(this.responseText || '');
              } else if (this.responseType === 'arraybuffer' && this.response instanceof ArrayBuffer) {
                text = new TextDecoder('utf-8').decode(this.response);
              } else if (this.responseType === 'json' && this.response && typeof this.response === 'object') {
                text = JSON.stringify(this.response);
              }
              if (text.trim()) {
                pushCapture(kind, u, text, this.status);
              }
            } catch {
              /* ignore capture error */
            }
          });
        }
      } catch {
        /* ignore */
      }
      return baseSend.call(this, body);
    };

    wrappedOpen[HOOK_TAG] = true;
    wrappedSend[HOOK_TAG] = true;
    try {
      XHRProto.open = wrappedOpen;
      XHRProto.send = wrappedSend;
      return true;
    } catch {
      return false;
    }
  }

  installXhrHook();
  if (XHRProto) {
    const guardTimer = setInterval(() => {
      try {
        if (!XHRProto.open[HOOK_TAG] || !XHRProto.send[HOOK_TAG]) {
          installXhrHook();
        }
      } catch {
        /* ignore */
      }
    }, 800);
    window.addEventListener('pagehide', () => clearInterval(guardTimer), { once: true });
  }

  // ------------------------------------------------------------- 2) fetch Hook
  const nativeFetch = typeof window.fetch === 'function' ? window.fetch.bind(window) : null;
  if (nativeFetch) {
    const patchedFetch = async function (input, init) {
      const rawUrl = typeof input === 'string' ? input : (input && input.url) || '';
      const fullUrl = toHref(rawUrl);
      const kind = classifyUrl(fullUrl);
      const resp = await nativeFetch(input, init);
      if (kind && resp && typeof resp.clone === 'function') {
        try {
          const clone = resp.clone();
          const text = await clone.text();
          if (text && text.trim()) {
            pushCapture(kind, fullUrl, text, resp.status);
          }
        } catch {
          /* ignore */
        }
      }
      return resp;
    };
    try {
      window.fetch = patchedFetch;
    } catch {
      /* ignore */
    }
  }

  // ------------------------------------------------------------- 3) JSONP <script> Hook
  function hookJsonpScriptUrl(rawUrl) {
    const fullUrl = toHref(rawUrl);
    const kind = classifyUrl(fullUrl);
    if (!kind || kind === 'desc') return;
    try {
      const parsed = new URL(fullUrl);
      const cbName = parsed.searchParams.get('callback') || parsed.searchParams.get('jsonpCallback');
      if (!cbName || !/^[A-Za-z_$][\w$]*$/.test(cbName)) return;
      const existing = window[cbName];
      if (typeof existing === 'function' && !existing.__wz1688JsonpWrapped) {
        const wrapped = function (data) {
          try {
            pushCapture(kind, fullUrl, `${cbName}(${JSON.stringify(data)})`, 200);
          } catch {
            /* ignore */
          }
          return existing.apply(this, arguments);
        };
        wrapped.__wz1688JsonpWrapped = true;
        window[cbName] = wrapped;
      }
    } catch {
      /* ignore */
    }
  }

  try {
    const scriptProto = window.HTMLScriptElement && window.HTMLScriptElement.prototype;
    const srcDesc = scriptProto && Object.getOwnPropertyDescriptor(scriptProto, 'src');
    if (srcDesc && typeof srcDesc.set === 'function') {
      Object.defineProperty(scriptProto, 'src', {
        configurable: true,
        enumerable: srcDesc.enumerable,
        get: srcDesc.get,
        set(val) {
          hookJsonpScriptUrl(val);
          return srcDesc.set.call(this, val);
        },
      });
    }
    const origSetAttr = scriptProto && scriptProto.setAttribute;
    if (typeof origSetAttr === 'function') {
      scriptProto.setAttribute = function (name, value) {
        if (String(name).toLowerCase() === 'src') {
          hookJsonpScriptUrl(value);
        }
        return origSetAttr.call(this, name, value);
      };
    }
    const origAppend = Node.prototype.appendChild;
    const origInsert = Node.prototype.insertBefore;
    Node.prototype.appendChild = function (child) {
      if (child && child.tagName === 'SCRIPT' && child.src) hookJsonpScriptUrl(child.src);
      return origAppend.call(this, child);
    };
    Node.prototype.insertBefore = function (child, ref) {
      if (child && child.tagName === 'SCRIPT' && child.src) hookJsonpScriptUrl(child.src);
      return origInsert.call(this, child, ref);
    };
  } catch {
    /* ignore */
  }

  // ------------------------------------------------------------- DOM / SSR 提取器（与 src/shared/offer-dom-collector.js 保持一致）
  function collectOfferDomData() {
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

  // ------------------------------------------------------------- Token 校验消息入口
  window.addEventListener('message', (event) => {
    if (event.source !== window) return;
    const msg = event.data;
    if (!msg || msg.source !== SRC_IN) return;

    if (msg.type === 'SET_CHANNEL_TOKEN') {
      channelToken = typeof msg.channelToken === 'string' && msg.channelToken ? msg.channelToken : null;
      postOut('CHANNEL_READY', { ready: Boolean(channelToken) });
      return;
    }

    if (msg.type === 'CLEAR_CHANNEL_TOKEN') {
      channelToken = null;
      return;
    }

    if (!channelToken || msg.channelToken !== channelToken) {
      return;
    }

    if (msg.type === 'GET_CAPTURED') {
      const since = Math.max(0, Number(msg.since) || 0);
      const kinds = Array.isArray(msg.kinds) ? new Set(msg.kinds) : null;
      const entries = captured
        .slice(since)
        .filter((e) => !kinds || kinds.has(e.kind));
      postOut('CAPTURED_RESULT', {
        requestId: msg.requestId,
        entries,
        nextIndex: captured.length,
      });
      return;
    }

    if (msg.type === 'EXTRACT_OFFER_PAGE') {
      try {
        const dom = collectOfferDomData();
        postOut('OFFER_PAGE_RESULT', { requestId: msg.requestId, ok: true, dom });
      } catch (e) {
        postOut('OFFER_PAGE_RESULT', {
          requestId: msg.requestId,
          ok: false,
          error: String((e && e.message) || e),
        });
      }
    }
  });

  window.postMessage({ source: SRC_OUT, type: 'INJECT_READY', channelToken: null }, '*');
})();
