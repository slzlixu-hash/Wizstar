/**
 * content-isolated.js —— ISOLATED world 脚本（document_start 注入）
 *
 * 职责：
 *   1. 转发 background.js 的 PROBE_EXEC 指令与 rotating channelToken 到 MAIN world（inject-main.js）。
 *   2. 执行不依赖页面 JS 全局变量的 DOM 操作：弹窗关闭、首页搜索框输入/提交、排序点击、
 *      以图搜款 DataTransfer 文件注入、风控/登录态检测。
 *
 * 安全红线：绝不自动化或绕过任何滑块/CAPTCHA（发现 punish / baxia / x5secdata 立即返回 41001 RISK_CONTROL）。
 */
(function () {
  'use strict';

  const FLAG = '__WIZSTAR_1688_ISOLATED_INSTALLED__';
  if (window[FLAG]) return;
  window[FLAG] = true;

  const SRC_TO_MAIN = 'wizstar_1688_content';
  const SRC_FROM_MAIN = 'wizstar_1688_inject';

  const HOMEPAGE_SEARCH_INPUT_SELECTORS = [
    'header input[name="keywords"]',
    'form input[name="keywords"]',
    'input[name="keywords"]',
    'header input[name="keyword"]',
    'form input[name="keyword"]',
    'input[name="keyword"]',
    'header input[type="search"]',
    'input[type="search"]',
    'header input[placeholder*="搜索"]',
    '[class*="search"] input[placeholder*="搜索"]',
    'input[placeholder*="搜索"]',
    'header input[placeholder*="找"]',
    '[class*="search"] input[placeholder*="找"]',
    'input[placeholder*="找"]',
    'header input[type="text"]',
    '[class*="search"] input[type="text"]',
  ];

  const HOMEPAGE_SEARCH_BUTTON_SELECTORS = [
    'button[type="submit"]',
    'input[type="submit"]',
    '.search-button',
    '.search-btn',
    '[class*="search-btn"]',
    '[class*="search-button"]',
  ];

  const SORT_CONTAINER_SELECTORS = [
    '[class*="sort-bar"]',
    '[class*="sortBar"]',
    '[class*="sort-list"]',
    '[class*="sortList"]',
    '[class*="sort"]',
    '[data-spm*="sort"]',
    'nav[class*="filter"]',
    '[class*="filter-bar"]',
    '[class*="filterBar"]',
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

  const UPLOAD_INPUT_SELECTORS = [
    '#img-search-upload',
    '.search-image-upload-container input[type="file"]',
    '.image-upload-button-container input[type="file"]',
    'input[type="file"]',
  ];

  const UPLOAD_CONTAINER_SELECTORS = [
    '.search-image-upload-container',
    '.image-upload-button-container',
    '[class*="image-upload"]',
  ];

  let channelToken = null;
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

  function makeContractError(code, message, retryable = false, details = null) {
    const err = new Error(message);
    err.code = code;
    err.retryable = retryable;
    err.details = details;
    return err;
  }

  function isVisible(el) {
    if (!el || !el.isConnected) return false;
    const style = window.getComputedStyle(el);
    if (!style || style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') {
      return false;
    }
    const rect = el.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0;
  }

  function detectPageState() {
    const url = String(location.href || '');
    if (/login\.(1688|taobao)\.com/i.test(url)) return 'login';
    if (/\/punish|x5secdata=/i.test(url)) return 'blocked';
    if (/wrongpage\.html/i.test(url)) return 'wrongpage';

    const title = String(document.title || '');
    if (/验证码|滑块|安全验证/.test(title)) return 'blocked';

    const riskEls = document.querySelectorAll(
      '#baxia-dialog-content, .baxia-dialog, iframe[src*="punish"], #nc_1_n1z, .nc-container',
    );
    for (const el of riskEls) {
      if (isVisible(el)) return 'blocked';
    }
    return 'ok';
  }

  function assertPageAccessible() {
    const st = detectPageState();
    if (st === 'blocked') {
      throw makeContractError(
        41001,
        'RISK_CONTROL：命中 1688 滑块验证（punish 页），请在 ego 浏览器中手动完成验证后重试',
        false,
        { state: 'blocked', url: location.href },
      );
    }
    if (st === 'login') {
      throw makeContractError(
        41001,
        'NOT_LOGGED_IN：1688 登录态无效，请在 ego 浏览器中完成登录后重试',
        false,
        { state: 'login', url: location.href },
      );
    }
  }

  function hasMtopRiskRet(text) {
    return /FAIL_SYS_USER_VALIDATE|RGV587_ERROR/i.test(String(text || ''));
  }

  function toMain(type, payload = {}) {
    window.postMessage({ source: SRC_TO_MAIN, type, channelToken, ...payload }, '*');
  }

  function callMain(type, payload = {}, responseType, timeoutMs = 8000) {
    const requestId = `req-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
    return new Promise((resolve, reject) => {
      let settled = false;
      const cleanup = () => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        window.removeEventListener('message', onMsg);
      };
      const onMsg = (event) => {
        if (event.source !== window) return;
        const msg = event.data;
        if (!msg || msg.source !== SRC_FROM_MAIN || msg.type !== responseType) return;
        if (msg.requestId !== requestId) return;
        if (channelToken && msg.channelToken && msg.channelToken !== channelToken) return;
        cleanup();
        resolve(msg);
      };
      const timer = setTimeout(() => {
        cleanup();
        reject(new Error(`MAIN 探针响应超时（${type}）`));
      }, timeoutMs);
      window.addEventListener('message', onMsg);
      toMain(type, { ...payload, requestId });
    });
  }

  async function syncChannelToken(nextToken) {
    if (nextToken && nextToken !== channelToken) {
      channelToken = nextToken;
      toMain('SET_CHANNEL_TOKEN', { channelToken });
      await sleep(30);
    } else if (channelToken) {
      toMain('SET_CHANNEL_TOKEN', { channelToken });
    }
  }

  function readSearchMtopMeta(url) {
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

  function filterRecommendEntries(entries, { requireAppId, requireMethod, requireSortType } = {}) {
    const matched = [];
    for (const e of entries || []) {
      if (e.kind !== 'recommend') continue;
      if (hasMtopRiskRet(e.text)) {
        throw makeContractError(
          41001,
          'RISK_CONTROL：1688 接口返回滑块/风控拦截，请在 ego 浏览器中手动完成验证后重试',
          false,
          { state: 'blocked', url: location.href },
        );
      }
      if (requireAppId || requireMethod || requireSortType) {
        const meta = readSearchMtopMeta(e.url);
        if (meta) {
          if (requireAppId && meta.appId && meta.appId !== requireAppId) continue;
          if (requireMethod && meta.method && meta.method !== requireMethod) continue;
          if (requireSortType && meta.sortType !== requireSortType) continue;
        }
      }
      if (/OFFER/.test(e.text || '')) {
        matched.push(e.text);
      }
    }
    return matched;
  }

  async function dismissPopups() {
    try {
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', bubbles: true }));
      document.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape', code: 'Escape', bubbles: true }));
      for (const sel of HOMEPAGE_POPUP_CLOSE_SELECTORS) {
        for (const el of document.querySelectorAll(sel)) {
          if (isVisible(el)) {
            el.click();
            await sleep(150);
          }
        }
      }
    } catch {
      /* best effort */
    }
    return { ok: true };
  }

  function findFirstVisibleInput(selectors) {
    for (const sel of selectors) {
      for (const el of document.querySelectorAll(sel)) {
        if (isVisible(el) && !el.disabled && !el.readOnly) return el;
      }
    }
    return null;
  }

  function setNativeInputValue(input, value) {
    const proto = window.HTMLInputElement && window.HTMLInputElement.prototype;
    const desc = proto && Object.getOwnPropertyDescriptor(proto, 'value');
    if (desc && typeof desc.set === 'function') {
      desc.set.call(input, value);
    } else {
      input.value = value;
    }
    input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function findScopedSearchButton(input) {
    const container = input?.closest?.('form, [class*="search"], header');
    if (!container) return null;
    for (const sel of HOMEPAGE_SEARCH_BUTTON_SELECTORS) {
      for (const el of container.querySelectorAll(sel)) {
        if (isVisible(el) && !el.disabled) return el;
      }
    }
    for (const el of container.querySelectorAll('button, input[type="submit"], [role="button"], a')) {
      if (!isVisible(el) || el.disabled) continue;
      const text = (el.innerText || el.textContent || el.value || '').trim();
      if (text.length > 0 && text.length <= 12 && text.includes('搜索')) return el;
    }
    return null;
  }

  async function fillSearchInput(input, value) {
    const text = String(value ?? '');
    input.focus();
    if (typeof input.select === 'function') {
      try {
        input.select();
      } catch {
        /* ignore */
      }
    }
    await sleep(80);
    let inserted = false;
    if (typeof document.execCommand === 'function') {
      try {
        if (input.value) {
          document.execCommand('selectAll', false);
        }
        inserted = Boolean(document.execCommand('insertText', false, text)) && input.value === text;
      } catch {
        inserted = false;
      }
    }
    if (!inserted) {
      setNativeInputValue(input, text);
    }
    await sleep(180);
  }

  async function waitForLocationChange(beforeUrl, timeoutMs = 2600) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
      if (location.href !== beforeUrl) return true;
      await sleep(150);
    }
    return location.href !== beforeUrl;
  }

  async function submitHomepageSearch(query, { navWaitMs = 2600 } = {}) {
    assertPageAccessible();
    const input = findFirstVisibleInput(HOMEPAGE_SEARCH_INPUT_SELECTORS);
    if (!input) return { submitted: false, beforeUrl: location.href };
    const beforeUrl = location.href;
    await fillSearchInput(input, query);

    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
    input.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));

    const navigatedOnEnter = await waitForLocationChange(beforeUrl, navWaitMs);
    if (navigatedOnEnter) {
      return { submitted: true, beforeUrl, navigated: true, url: location.href, method: 'enter' };
    }

    const btn = findScopedSearchButton(input);
    if (btn) {
      btn.click();
      return {
        submitted: true,
        beforeUrl,
        navigated: location.href !== beforeUrl,
        url: location.href,
        method: 'enter+button_fallback',
      };
    }
    return { submitted: true, beforeUrl, navigated: false, url: location.href, method: 'enter_no_button' };
  }

  function findScopedSortTarget(labels) {
    const containers = [];
    const seenContainers = new Set();
    for (const sel of SORT_CONTAINER_SELECTORS) {
      for (const c of document.querySelectorAll(sel)) {
        if (!seenContainers.has(c) && isVisible(c)) {
          seenContainers.add(c);
          containers.push(c);
        }
      }
    }
    if (containers.length === 0) return null;

    const candidates = [];
    const seenEls = new Set();
    for (const container of containers) {
      const items = [
        ...container.querySelectorAll('a, button, div[role="button"], span[role="button"], li, span'),
      ];
      if (container.matches?.('a, button, div[role="button"], span[role="button"], li, span')) {
        items.push(container);
      }
      for (const el of items) {
        if (seenEls.has(el) || !isVisible(el) || el.disabled) continue;
        seenEls.add(el);
        const text = (el.innerText || el.textContent || '').trim();
        if (text.length > 0 && text.length <= 20 && labels.some((l) => text.includes(l))) {
          const isInteractive = /^(A|BUTTON)$/i.test(el.tagName || '') || el.getAttribute?.('role') === 'button';
          candidates.push({ el, textLen: text.length, isInteractive: isInteractive ? 0 : 1 });
        }
      }
    }
    if (candidates.length === 0) return null;
    candidates.sort((a, b) => a.textLen - b.textLen || a.isInteractive - b.isInteractive);
    return candidates[0].el;
  }

  async function clickSort(sort) {
    if (!sort || sort === 'relevance') return { clicked: true };
    const labels =
      sort === 'best-selling' ? ['成交额', '成交', '销量'] : sort === 'price-asc' || sort === 'price-desc' ? ['价格'] : null;
    if (!labels) return { clicked: false };
    const clicks = sort === 'price-desc' ? 2 : 1;

    for (let i = 0; i < clicks; i += 1) {
      let target = null;
      const deadline = Date.now() + 2500;
      while (Date.now() < deadline && !target) {
        target = findScopedSortTarget(labels);
        if (!target) await sleep(150);
      }
      if (!target) return { clicked: false };
      target.click();
      await sleep(550);
    }
    return { clicked: true };
  }

  function decodeBase64ToBytes(base64) {
    const bin = atob(base64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i += 1) {
      bytes[i] = bin.charCodeAt(i);
    }
    return bytes;
  }

  function findUploadFileInput() {
    for (const sel of UPLOAD_INPUT_SELECTORS) {
      const el = document.querySelector(sel);
      if (el) return el;
    }
    return null;
  }

  async function uploadImageSearch({ imageName, mimeType, imageBase64 }) {
    assertPageAccessible();
    let input = findUploadFileInput();
    if (!input) {
      const mountDeadline = Date.now() + 8000;
      while (Date.now() < mountDeadline && !input) {
        assertPageAccessible();
        await sleep(150);
        input = findUploadFileInput();
      }
    }

    if (!input) {
      return { uploaded: false, method: 'none', hasPreview: false, url: location.href };
    }

    const bytes = decodeBase64ToBytes(imageBase64);
    const file = new File([bytes], imageName || 'image.jpg', { type: mimeType || 'image/jpeg' });
    const dt = new DataTransfer();
    dt.items.add(file);

    const beforeUrl = location.href;
    input.files = dt.files;
    input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));

    let previewEl = document.querySelector('.copy-image-container');
    const hasNewImageId = () => /imageId=\d+/.test(location.href) && location.href !== beforeUrl;
    const previewDeadline = Date.now() + 4000;
    while (Date.now() < previewDeadline && !previewEl && !hasNewImageId()) {
      assertPageAccessible();
      await sleep(150);
      previewEl = document.querySelector('.copy-image-container');
    }

    return {
      uploaded: true,
      method: 'input_file',
      hasPreview: Boolean(previewEl),
      url: location.href,
    };
  }

  function isElementDisabled(el) {
    if (!el) return true;
    if (
      el.disabled ||
      (typeof el.getAttribute === 'function' &&
        (el.getAttribute('disabled') !== null ||
          String(el.getAttribute('aria-disabled') || '').trim().toLowerCase() === 'true'))
    ) {
      return true;
    }
    if (typeof el.closest === 'function' && el.closest('fieldset[disabled], [disabled], [aria-disabled="true"]')) {
      return true;
    }
    return false;
  }

  async function clickImageSearchSubmit() {
    const priorityEls = Array.from(
      document.querySelectorAll('.copy-image-container .search-btn, [data-tracker="pasteImagePreview"]'),
    );
    for (const el of priorityEls) {
      if (!isVisible(el)) continue;
      const text = (el.innerText || el.textContent || '').trim();
      if (text.includes('上传中')) {
        return { clicked: false, uploading: true };
      }
      if (isElementDisabled(el)) continue;
      if (text.includes('搜索图片')) {
        el.click();
        return { clicked: true, selector: 'copy-image-search-btn' };
      }
    }

    const fallbackSelector = 'button, a, div[role="button"], span[role="button"], [class*="search-btn"], div, span';
    const rawCandidates = Array.from(document.querySelectorAll(fallbackSelector));
    const matches = [];
    for (const el of rawCandidates) {
      if (!isVisible(el) || isElementDisabled(el)) continue;
      const text = (el.innerText || el.textContent || '').trim();
      if (!text || text.length > 16 || !text.includes('搜索图片') || text.includes('上传中')) continue;

      const hasMatchingChild = Array.from(el.querySelectorAll('*')).some((child) => {
        if (!isVisible(child)) return false;
        const childText = (child.innerText || child.textContent || '').trim();
        return childText.includes('搜索图片');
      });
      if (hasMatchingChild) continue;

      const isInteractive =
        /^(BUTTON|A)$/i.test(el.tagName || '') ||
        el.getAttribute?.('role') === 'button' ||
        String(el.className || '').includes('search-btn');
      matches.push({
        el,
        exact: text === '搜索图片' ? 0 : 1,
        textLen: text.length,
        interactiveRank: isInteractive ? 0 : 1,
      });
    }

    if (matches.length > 0) {
      matches.sort((a, b) => a.exact - b.exact || a.textLen - b.textLen || a.interactiveRank - b.interactiveRank);
      matches[0].el.click();
      return { clicked: true, selector: 'fallback-leaf' };
    }

    return { clicked: false };
  }

  async function waitCapture({ kind = 'search', requireAppId, requireMethod, requireSortType, timeoutMs = 25_000 }) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
      assertPageAccessible();
      const cap = await callMain('GET_CAPTURED', { since: 0, kinds: ['recommend'] }, 'CAPTURED_RESULT', 4000);
      const list = filterRecommendEntries(cap.entries || [], {
        requireAppId: kind === 'search' ? requireAppId : null,
        requireMethod: kind === 'search' ? requireMethod : null,
        requireSortType: kind === 'search' ? requireSortType : null,
      });
      if (list.length > 0) {
        return { url: location.href, mtopTexts: list };
      }
      await sleep(300);
    }
    assertPageAccessible();
    return { url: location.href, mtopTexts: [] };
  }

  function hasSsrOfferData(dom) {
    if (!dom || typeof dom !== 'object') return false;
    return Boolean(
      dom.contextData ||
      dom.initData ||
      dom.storeData ||
      dom.iDetailData ||
      (Array.isArray(dom.mainImages) && dom.mainImages.length > 0 && dom.title),
    );
  }

  function hasDomDetailUrl(dom) {
    if (!dom || typeof dom !== 'object') return false;
    return Boolean(
      dom.contextData?.description?.fields?.detailUrl ||
      dom.initData?.detailUrl ||
      dom.initData?.globalData?.detailUrl ||
      dom.storeData?.detailUrl ||
      dom.iDetailData?.detailUrl,
    );
  }

  function parseDropshipSummaryText(rawText) {
    const text = String(rawText || '').replace(/\s+/g, ' ').trim();
    if (!text) return null;

    const unitMatch =
      text.match(/已选\s*\d+\s*款\s*\d+\s*(?:个|件|双|套|条|包|盒|只)?[\s\S]{0,60}?[¥￥]\s*(\d+(?:\.\d+)?)/) ||
      text.match(/(?:已选|合计|商品金额|总价)[\s\S]{0,40}?[¥￥]\s*(\d+(?:\.\d+)?)/);
    if (!unitMatch) return null;

    const unitPriceYuan = Number(unitMatch[1]);
    if (!Number.isFinite(unitPriceYuan) || unitPriceYuan <= 0) return null;
    const unitPriceCents = Math.round(unitPriceYuan * 100);

    let shippingFeeCents = null;
    let shippingFeeYuan = null;
    let freeShipping = null;

    const freightClause = text.match(/(?:另需)?运费[\s\S]{0,40}/)?.[0] || '';
    const paidMatch = text.match(
      /(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:约|预估)?\s*[¥￥]\s*(\d+(?:\.\d+)?)/,
    ) || text.match(
      /(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:约|预估)?\s*(\d+(?:\.\d+)?)\s*元/,
    );
    if (paidMatch) {
      shippingFeeYuan = Number(paidMatch[1]);
      if (Number.isFinite(shippingFeeYuan) && shippingFeeYuan >= 0) {
        shippingFeeCents = Math.round(shippingFeeYuan * 100);
        freeShipping = shippingFeeCents === 0;
      }
    } else if (
      /(?:另需)?运费\s*(?:（[^）]*）|\([^)]*\))?\s*[:：]?\s*(?:包邮|免运费|免邮|0(?:\.0+)?\s*元|[¥￥]\s*0(?:\.0+)?\b)/.test(text) ||
      /(?<!不)包邮|免运费|免邮/.test(freightClause || text)
    ) {
      shippingFeeYuan = 0;
      shippingFeeCents = 0;
      freeShipping = true;
    }

    const effectiveShipCents = shippingFeeCents != null ? shippingFeeCents : 0;
    const totalPurchaseCents = unitPriceCents + effectiveShipCents;
    return {
      unitPriceYuan,
      unitPriceCents,
      shippingFeeYuan,
      shippingFeeCents,
      totalPurchaseYuan: Math.round(totalPurchaseCents) / 100,
      totalPurchaseCents,
      freeShipping,
      summaryText: text.slice(0, 240),
    };
  }

  function getAllSearchRoots(startRoot = document) {
    const roots = [];
    const seen = new Set();
    const visit = (root, depth = 0) => {
      if (!root || depth > 6 || seen.has(root)) return;
      seen.add(root);
      roots.push(root);
      const els = typeof root.querySelectorAll === 'function' ? root.querySelectorAll('*') : [];
      for (const el of els) {
        if (el.shadowRoot) visit(el.shadowRoot, depth + 1);
        if (el.tagName === 'IFRAME') {
          try {
            const doc = el.contentDocument;
            if (doc) visit(doc, depth + 1);
          } catch {
            /* cross-origin iframe */
          }
        }
      }
    };
    visit(startRoot);
    return roots;
  }

  function querySelectorAllDeep(selector, startRoot = document) {
    const out = [];
    const seen = new Set();
    for (const root of getAllSearchRoots(startRoot)) {
      if (typeof root.querySelectorAll !== 'function') continue;
      let list = [];
      try {
        list = root.querySelectorAll(selector);
      } catch {
        list = [];
      }
      for (const el of list) {
        if (!seen.has(el)) {
          seen.add(el);
          out.push(el);
        }
      }
    }
    return out;
  }

  function findVisibleLeafByText(exactText, { maxLen = 16, root = document } = {}) {
    const nodes = querySelectorAllDeep('button, a, div, span', root);
    const exactMatches = [];
    const partialMatches = [];
    for (const el of nodes) {
      if (!isVisible(el) || isElementDisabled(el)) continue;
      const text = (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
      if (!text || text.length > maxLen) continue;
      const hasSameChild = Array.from(el.querySelectorAll('*')).some((c) => {
        if (!isVisible(c)) return false;
        const ct = (c.innerText || c.textContent || '').replace(/\s+/g, ' ').trim();
        return ct.includes(exactText);
      });
      if (hasSameChild) continue;
      if (text === exactText) exactMatches.push(el);
      else if (text.includes(exactText)) partialMatches.push(el);
    }
    return exactMatches[0] || partialMatches[0] || null;
  }

  const MODAL_SELECTORS =
    '[role="dialog"], .next-dialog, .next-overlay-wrapper, .next-overlay-inner, .ant-modal, .ant-drawer, .od-fullscreen-drawer, [class*="dialog"], [class*="Dialog"], [class*="modal"], [class*="Modal"], [class*="drawer"], [class*="Drawer"], [class*="popup"], [class*="Popup"], [class*="overlay"], [class*="Overlay"]';

  function findDropshipModalContainer(beforeModals, beforeBodyChildren = new Set()) {
    const candidates = [];
    const seen = new Set();
    const consider = (el, bonus = 0) => {
      if (!el || seen.has(el) || !isVisible(el)) return;
      seen.add(el);
      const text = (el.innerText || el.textContent || '').trim();
      const hasStepper = Boolean(
        el.querySelector(
          'input[type="number"], input[type="text"], [class*="plus"], [class*="Plus"], [class*="add"], [class*="Add"], [class*="stepper"], [class*="Stepper"], [class*="number-picker"]',
        ),
      );
      if (!text && !hasStepper) return;
      if (/库存|尺码|颜色|已选|另需运费|代发/.test(text) || hasStepper) {
        const isFixedOverlay = (() => {
          try {
            const st = window.getComputedStyle(el);
            return st && (st.position === 'fixed' || Number(st.zIndex) >= 100);
          } catch {
            return false;
          }
        })();
        const isNew = !beforeModals.has(el);
        candidates.push({
          el,
          score: bonus + (isNew ? 10 : 0) + (isFixedOverlay ? 5 : 0) + (/已选|另需运费/.test(text) ? 4 : 0),
          area: text.length || 1,
        });
      }
    };

    for (const el of querySelectorAllDeep(MODAL_SELECTORS)) {
      consider(el, 2);
    }

    for (const el of Array.from(document.body?.children || [])) {
      if (!beforeBodyChildren.has(el)) {
        consider(el, 8);
      }
    }

    if (!candidates.some((c) => c.score >= 10)) {
      for (const el of querySelectorAllDeep('div, section, aside')) {
        if (beforeModals.has(el) || !isVisible(el)) continue;
        try {
          const st = window.getComputedStyle(el);
          if (!st || (st.position !== 'fixed' && !(Number(st.zIndex) >= 100))) continue;
          const t = (el.innerText || el.textContent || '').trim();
          if (t.length >= 20 && /库存|尺码|颜色|已选|另需运费/.test(t)) {
            consider(el);
          }
        } catch {
          /* ignore */
        }
      }
    }

    if (!candidates.length) return null;
    candidates.sort((a, b) => b.score - a.score || b.area - a.area);
    return candidates[0].el;
  }

  function findFirstEnabledPlusButton(modal) {
    const scope = modal || document;
    const btns = querySelectorAllDeep('button, span, div, a, i', scope);
    const matches = [];
    for (const el of btns) {
      if (!isVisible(el) || isElementDisabled(el)) continue;
      const text = (el.innerText || el.textContent || '').replace(/\s+/g, '').trim();
      const cls = String(el.className || '');
      const aria = String(el.getAttribute?.('aria-label') || '');
      const title = String(el.getAttribute?.('title') || '');
      const isPlusText = text === '+' || text === '＋';
      const isPlusClass =
        /(?:plus|increase|stepper-add|count-add|number-handler-up|handler-up|add-btn|btn-add|icon-add|icon-plus)/i.test(cls) ||
        /加|增加|add|plus/i.test(aria) ||
        /加|增加/.test(title);
      if (!isPlusText && !isPlusClass) continue;
      if (/加入|加购|加铺|收藏/.test(text)) continue;
      // 如果所在行明确标注“库存0”或“缺货/售罄”，跳过
      const row =
        el.closest?.('tr, li, [class*="sku"], [class*="Sku"], [class*="row"], [class*="Row"], [class*="item"], [class*="Item"]') ||
        el.parentElement?.parentElement;
      const rowText = String(row?.innerText || row?.textContent || '');
      if (/库存\s*0(?:[^\d]|$)|缺货|已售罄/.test(rowText)) continue;
      matches.push({ el, rank: isPlusText ? 0 : 1 });
    }
    if (matches.length) {
      matches.sort((a, b) => a.rank - b.rank);
      return matches[0].el;
    }

    // Fallback：找数字输入框右侧相邻的加号按钮
    for (const inp of querySelectorAllDeep('input', scope)) {
      if (!isVisible(inp) || inp.disabled) continue;
      const row = inp.closest?.('tr, li, [class*="sku"], [class*="Sku"], [class*="row"], [class*="Row"], [class*="item"], [class*="Item"]') || inp.parentElement?.parentElement;
      const rowText = String(row?.innerText || row?.textContent || '');
      if (/库存\s*0(?:[^\d]|$)|缺货|已售罄/.test(rowText)) continue;
      const sibling = inp.nextElementSibling || inp.parentElement?.nextElementSibling;
      if (sibling && isVisible(sibling) && !isElementDisabled(sibling)) {
        return sibling;
      }
    }
    return null;
  }

  function closeDropshipModal(modal) {
    try {
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true }));
      document.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true }));
      if (modal && typeof modal.querySelectorAll === 'function') {
        const closeSelectors = 'button[aria-label*="关闭"], button[aria-label*="close"], button[aria-label*="Close"], .next-dialog-close, .ant-modal-close, [class*="close"], [class*="Close"]';
        for (const el of querySelectorAllDeep(closeSelectors, modal)) {
          if (!isVisible(el) || isElementDisabled(el)) continue;
          const t = (el.innerText || el.textContent || '').trim();
          if (t.length <= 4) {
            el.click();
            break;
          }
        }
      }
    } catch {
      /* best effort */
    }
  }

  function safeScrollClick(el) {
    if (!el) return;
    try {
      el.scrollIntoView?.({ block: 'center', inline: 'nearest' });
    } catch {
      /* ignore */
    }
    try {
      el.dispatchEvent(new Event('pointerdown', { bubbles: true, cancelable: true }));
      el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
      el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true }));
    } catch {
      /* ignore */
    }
    el.click();
  }

  async function extractFromOpenedModal(modal, timeoutMs = 6000) {
    let plusBtn = findFirstEnabledPlusButton(modal);
    if (!plusBtn) {
      const specBtn = querySelectorAllDeep('[class*="sku"] button, [class*="spec"] button, [class*="prop"] [role="button"]', modal)
        .find((el) => isVisible(el) && !isElementDisabled(el));
      if (specBtn) {
        safeScrollClick(specBtn);
        await sleep(280);
        plusBtn = findFirstEnabledPlusButton(modal);
      }
    }
    if (!plusBtn) {
      const directParsed = parseDropshipSummaryText(modal.innerText || modal.textContent || '');
      if (directParsed && directParsed.unitPriceCents > 0) {
        return { source: 'dropship_modal', ...directParsed };
      }
      return null;
    }

    safeScrollClick(plusBtn);

    const summaryDeadline = Date.now() + Math.min(2600, timeoutMs);
    let parsed = null;
    while (Date.now() < summaryDeadline) {
      const footerSelectors = '[class*="footer"], [class*="Footer"], [class*="bottom"], [class*="Bottom"], [class*="summary"], [class*="Summary"], [class*="total"], [class*="Total"], [class*="bar"]';
      const footerTexts = querySelectorAllDeep(footerSelectors, modal)
        .filter((el) => isVisible(el))
        .map((el) => (el.innerText || el.textContent || '').trim())
        .filter((t) => /已选|另需运费|运费|[¥￥]\s*\d/.test(t));
      const rawText = footerTexts.join(' ') || (modal.innerText || modal.textContent || '');
      const candidate = parseDropshipSummaryText(rawText);
      if (candidate) {
        parsed = candidate;
        if (candidate.shippingFeeCents != null) break;
      }
      await sleep(150);
    }

    return parsed ? { source: 'dropship_modal', ...parsed } : null;
  }

  function findDropshipIframe(beforeIframes = new Set()) {
    const iframeSelectors =
      'iframe#fullscreen-drawer-iframe, iframe[src*="sku-panel"], iframe[src*="od-panel"], iframe[src*="dxOrder"], iframe[src*="consign"]';
    const matches = querySelectorAllDeep(iframeSelectors).filter((f) => {
      const src = String(f.getAttribute?.('src') || f.src || '').trim();
      return /^https:\/\//i.test(src) && (isVisible(f) || Boolean(f.closest?.('.od-fullscreen-drawer, [class*="drawer"]')));
    });
    matches.sort((a, b) => Number(!beforeIframes.has(b)) - Number(!beforeIframes.has(a)));
    return matches[0] || null;
  }

  function closeDropshipModalDrawer() {
    try {
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true }));
      document.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape', code: 'Escape', keyCode: 27, bubbles: true }));
      const drawerRoots = querySelectorAllDeep(
        '.od-fullscreen-drawer, [class*="fullscreen-drawer"], .ant-drawer, .next-dialog, [role="dialog"]',
      );
      for (const root of drawerRoots) {
        if (!isVisible(root)) continue;
        closeDropshipModal(root);
      }
    } catch {
      /* best effort */
    }
    return { closed: true };
  }

  async function openDropshipModal({ timeoutMs = 3500 } = {}) {
    if (detectPageState() !== 'ok') return { opened: false, reason: 'page_state_bad' };
    const triggerLeaf = findVisibleLeafByText('代发下单', { maxLen: 14 });
    if (!triggerLeaf) return { opened: false, reason: 'no_trigger' };
    const triggerBtn =
      triggerLeaf.closest?.('button, a, [role="button"], [class*="btn"], [class*="Btn"]') || triggerLeaf;

    const beforeModals = new Set(
      querySelectorAllDeep(MODAL_SELECTORS).filter((el) => isVisible(el) && ((el.innerText || el.textContent || '').trim().length > 0)),
    );
    const beforeBodyChildren = new Set(Array.from(document.body?.children || []));
    const beforeIframes = new Set(querySelectorAllDeep('iframe'));

    safeScrollClick(triggerBtn);
    const deadline = Date.now() + Math.min(4000, timeoutMs);
    while (Date.now() < deadline) {
      const iframe = findDropshipIframe(beforeIframes);
      if (iframe) {
        const iframeSrc = String(iframe.getAttribute?.('src') || iframe.src || '').trim();
        return { opened: true, mode: 'iframe', iframeSrc };
      }
      const modal = findDropshipModalContainer(beforeModals, beforeBodyChildren);
      if (modal) {
        let pricing = null;
        try {
          pricing = await extractFromOpenedModal(modal, timeoutMs);
        } finally {
          closeDropshipModal(modal);
        }
        return { opened: true, mode: 'inline', pricing };
      }
      await sleep(140);
    }
    return { opened: false, reason: 'timeout' };
  }

  async function extractDropshipPricing({ timeoutMs = 6000 } = {}) {
    if (detectPageState() !== 'ok') return null;
    const triggerLeaf = findVisibleLeafByText('代发下单', { maxLen: 14 });
    if (!triggerLeaf) return null;

    const triggerBtn =
      triggerLeaf.closest?.('button, a, [role="button"], [class*="btn"], [class*="Btn"]') || triggerLeaf;

    const beforeModals = new Set(
      querySelectorAllDeep(MODAL_SELECTORS).filter((el) => isVisible(el) && ((el.innerText || el.textContent || '').trim().length > 0)),
    );
    const beforeBodyChildren = new Set(Array.from(document.body?.children || []));

    let modal = null;
    try {
      safeScrollClick(triggerBtn);
      const modalDeadline = Date.now() + Math.min(3200, timeoutMs);
      while (Date.now() < modalDeadline) {
        modal = findDropshipModalContainer(beforeModals, beforeBodyChildren);
        if (modal) break;
        await sleep(140);
      }
      if (!modal) return null;
      return await extractFromOpenedModal(modal, timeoutMs);
    } catch {
      return null;
    } finally {
      closeDropshipModal(modal);
    }
  }

  async function waitOfferCapture({ waitTimeoutMs = 8_000, settleMs = 300, scrollDelayMs = 500, includeDropship = true } = {}) {
    const start = Date.now();
    let cap = { entries: [] };
    let probedDom = null;
    while (Date.now() - start < waitTimeoutMs) {
      assertPageAccessible();
      cap = await callMain('GET_CAPTURED', { since: 0, kinds: ['wosc', 'mmga', 'desc'] }, 'CAPTURED_RESULT', 4000);
      if ((cap.entries || []).some((e) => e.kind === 'wosc')) break;
      if (Date.now() - start >= 1200) {
        const probe = await callMain('EXTRACT_OFFER_PAGE', {}, 'OFFER_PAGE_RESULT', 4000).catch(() => null);
        if (probe && probe.ok !== false && hasSsrOfferData(probe.dom)) {
          probedDom = probe;
          break;
        }
      }
      await sleep(300);
    }

    if (settleMs > 0) await sleep(settleMs);
    assertPageAccessible();

    cap = await callMain('GET_CAPTURED', { since: 0, kinds: ['wosc', 'mmga', 'desc'] }, 'CAPTURED_RESULT', 4000);
    let descEntries = (cap.entries || []).filter((e) => e.kind === 'desc');

    let domResp = probedDom;
    if (!domResp) {
      domResp = await callMain('EXTRACT_OFFER_PAGE', {}, 'OFFER_PAGE_RESULT', 8000);
      if (!domResp || domResp.ok === false) {
        throw new Error(domResp?.error || '页面 DOM 提取失败');
      }
    }

    if (scrollDelayMs > 0 && descEntries.length === 0 && !hasDomDetailUrl(domResp.dom)) {
      window.scrollTo(0, Math.min(1500, document.body?.scrollHeight || 1500));
      await sleep(scrollDelayMs);
      cap = await callMain('GET_CAPTURED', { since: 0, kinds: ['wosc', 'mmga', 'desc'] }, 'CAPTURED_RESULT', 4000);
      descEntries = (cap.entries || []).filter((e) => e.kind === 'desc');
      if (descEntries.length === 0) {
        window.scrollTo(0, Math.min(3200, document.body?.scrollHeight || 3200));
        await sleep(Math.round(scrollDelayMs * 1.25));
        cap = await callMain('GET_CAPTURED', { since: 0, kinds: ['wosc', 'mmga', 'desc'] }, 'CAPTURED_RESULT', 4000);
        descEntries = (cap.entries || []).filter((e) => e.kind === 'desc');
      }
      domResp = await callMain('EXTRACT_OFFER_PAGE', {}, 'OFFER_PAGE_RESULT', 8000);
      if (!domResp || domResp.ok === false) {
        throw new Error(domResp?.error || '页面 DOM 提取失败');
      }
    }

    const entries = cap.entries || [];
    for (const e of entries) {
      if ((e.kind === 'wosc' || e.kind === 'mmga') && hasMtopRiskRet(e.text)) {
        throw makeContractError(
          41001,
          'RISK_CONTROL：1688 商品详情触发滑块/风控拦截，请在 ego 浏览器中手动完成验证后重试',
          false,
          { state: 'blocked', url: location.href },
        );
      }
    }

    const domData = domResp.dom || {};
    if (includeDropship && !domData.dropshipPricing) {
      const dropshipPricing = await extractDropshipPricing().catch(() => null);
      if (dropshipPricing) {
        domData.dropshipPricing = dropshipPricing;
      }
    }

    const mtopRaws = entries.filter((e) => e.kind === 'wosc' || e.kind === 'mmga').map((e) => e.text);
    const descPayloads = [];
    const descNeedsBinaryUrls = [];
    for (const e of entries.filter((x) => x.kind === 'desc')) {
      if (e.hasReplacementChar && e.url) {
        descNeedsBinaryUrls.push(e.url);
      } else if (e.text && e.text.trim()) {
        descPayloads.push(e.text);
      }
    }

    return {
      url: location.href,
      mtopRaws,
      descPayloads,
      descNeedsBinaryUrls,
      dom: domData,
    };
  }

  chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!message || message.type !== 'PROBE_EXEC') return false;

    (async () => {
      try {
        await syncChannelToken(message.channelToken);
        const action = String(message.action || '');
        const params = message.params || {};

        let payload;
        switch (action) {
          case 'CHECK_PAGE_STATE':
            payload = {
              url: location.href,
              title: document.title,
              state: detectPageState(),
            };
            break;
          case 'DISMISS_POPUPS':
            payload = await dismissPopups();
            break;
          case 'SUBMIT_HOMEPAGE_SEARCH':
            payload = await submitHomepageSearch(params.query, {
              ...(Number.isFinite(params.navWaitMs) ? { navWaitMs: params.navWaitMs } : {}),
            });
            break;
          case 'NAVIGATE_IN_PAGE': {
            const targetUrl = String(params.url || '');
            if (!/^https:\/\/(?:[a-z0-9-]+\.)*1688\.com\//i.test(targetUrl)) {
              throw new Error(`不允许的页面内跳转地址：${targetUrl}`);
            }
            setTimeout(() => {
              window.location.assign(targetUrl);
            }, 25);
            payload = { navigating: true, url: targetUrl };
            break;
          }
          case 'CLICK_SORT':
            payload = await clickSort(params.sort);
            break;
          case 'UPLOAD_IMAGE_SEARCH':
            payload = await uploadImageSearch(params);
            break;
          case 'CLICK_IMAGE_SEARCH_SUBMIT':
            payload = await clickImageSearchSubmit();
            break;
          case 'WAIT_CAPTURE':
            payload = await waitCapture(params);
            break;
          case 'WAIT_OFFER_CAPTURE':
            payload = await waitOfferCapture(params);
            break;
          case 'EXTRACT_DROPSHIP_PRICING':
            payload = await extractDropshipPricing(params);
            break;
          case 'OPEN_DROPSHIP_MODAL':
            payload = await openDropshipModal(params);
            break;
          case 'CLOSE_DROPSHIP_MODAL':
            payload = closeDropshipModalDrawer();
            break;
          default:
            throw new Error(`未知页面指令：${action}`);
        }
        sendResponse({ ok: true, payload });
      } catch (e) {
        sendResponse({
          ok: false,
          error: {
            code: e?.code || null,
            message: String((e && e.message) || e),
            retryable: Boolean(e?.retryable),
            details: e?.details || null,
          },
        });
      }
    })();

    return true;
  });
})();
