'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { test } from 'node:test';
import vm from 'node:vm';

const CONTENT_ISOLATED_PATH = path.resolve(import.meta.dirname, '../../extension/content-isolated.js');

function matchesSimpleSelector(el, sel) {
  const s = sel.trim();
  if (!el || !s) return false;
  if (s === '*') return true;

  // Handle descendant selector: "A B"
  const parts = s.split(/\s+/);
  if (parts.length > 1) {
    const tail = parts[parts.length - 1];
    if (!matchesSimpleSelector(el, tail)) return false;
    let cur = el.parentElement;
    for (let i = parts.length - 2; i >= 0; i -= 1) {
      while (cur && !matchesSimpleSelector(cur, parts[i])) {
        cur = cur.parentElement;
      }
      if (!cur) return false;
      cur = cur.parentElement;
    }
    return true;
  }

  let rest = s;
  const tagMatch = rest.match(/^[a-zA-Z0-9_-]+/);
  if (tagMatch) {
    if (String(el.tagName || '').toLowerCase() !== tagMatch[0].toLowerCase()) return false;
    rest = rest.slice(tagMatch[0].length);
  }
  const idMatch = rest.match(/#([a-zA-Z0-9_-]+)/g);
  if (idMatch) {
    for (const m of idMatch) {
      if (el.id !== m.slice(1)) return false;
      rest = rest.replace(m, '');
    }
  }
  const classMatches = rest.match(/\.[a-zA-Z0-9_-]+/g);
  if (classMatches) {
    const classes = String(el.className || '').split(/\s+/).filter(Boolean);
    for (const m of classMatches) {
      if (!classes.includes(m.slice(1))) return false;
      rest = rest.replace(m, '');
    }
  }
  const attrRe = /\[([^\]=*~^$|]+)(?:([*~^$|]?=)"([^"]*)")?\]/g;
  let attrM;
  while ((attrM = attrRe.exec(rest)) !== null) {
    const [, attr, op, val] = attrM;
    const actual = el.getAttribute(attr);
    if (actual == null) return false;
    if (op === '=' && actual !== val) return false;
    if (op === '*=' && !actual.includes(val)) return false;
  }
  return true;
}

function makeEl(tagName, attrs = {}, children = []) {
  const el = {
    tagName: tagName.toUpperCase(),
    id: attrs.id || '',
    className: attrs.className || attrs.class || '',
    type: attrs.type || '',
    name: attrs.name || '',
    value: attrs.value || '',
    innerText: attrs.innerText ?? '',
    textContent: attrs.textContent ?? attrs.innerText ?? '',
    disabled: Boolean(attrs.disabled),
    readOnly: Boolean(attrs.readOnly),
    visible: attrs.visible !== false,
    isConnected: true,
    parentElement: null,
    children: [],
    attrs: { ...attrs },
    events: [],
    clicks: 0,
    focusCount: 0,
    requestSubmitCount: 0,
    getAttribute(k) {
      if (k === 'class') return this.className;
      if (k === 'id') return this.id;
      if (k === 'type') return this.type || null;
      if (k === 'name') return this.name || null;
      return this.attrs[k] ?? null;
    },
    matches(selList) {
      return String(selList)
        .split(',')
        .some((s) => matchesSimpleSelector(this, s));
    },
    closest(selList) {
      let cur = this;
      while (cur) {
        if (cur.matches(selList)) return cur;
        cur = cur.parentElement;
      }
      return null;
    },
    querySelectorAll(selList) {
      const out = [];
      const visit = (node) => {
        for (const child of node.children) {
          if (child.matches(selList)) out.push(child);
          visit(child);
        }
      };
      visit(this);
      return out;
    },
    querySelector(selList) {
      return this.querySelectorAll(selList)[0] || null;
    },
    focus() {
      this.focusCount += 1;
    },
    select() {},
    click() {
      this.clicks += 1;
      this.onClick?.(this);
    },
    requestSubmit() {
      this.requestSubmitCount += 1;
    },
    dispatchEvent(ev) {
      this.events.push({
        type: ev.type,
        key: ev.key,
        value: this.value,
      });
      this.onDispatch?.(ev, this);
      return true;
    },
    appendChild(child) {
      child.parentElement = this;
      this.children.push(child);
      return child;
    },
    getBoundingClientRect() {
      return this.visible ? { width: 100, height: 32 } : { width: 0, height: 0 };
    },
  };
  for (const child of children) {
    child.parentElement = el;
    el.children.push(child);
  }
  return el;
}

async function loadContentHarness({ url = 'https://www.1688.com/', title = '1688', rootChildren = [], useFakeClock = false } = {}) {
  const code = await fs.readFile(CONTENT_ISOLATED_PATH, 'utf8');
  const root = makeEl('body', {}, rootChildren);
  const assignCalls = [];
  let currentUrl = url;
  let listener = null;

  let virtualNow = 1_700_000_000_000;
  let timerSeq = 0;
  const scheduled = [];

  const FakeDate = useFakeClock
    ? class extends Date {
        static now() {
          return virtualNow;
        }
      }
    : Date;

  const fakeSetTimeout = useFakeClock
    ? (fn, ms = 0) => {
        const id = ++timerSeq;
        scheduled.push({ id, at: virtualNow + Number(ms || 0), fn });
        scheduled.sort((a, b) => a.at - b.at);
        return id;
      }
    : setTimeout;

  const fakeClearTimeout = useFakeClock
    ? (id) => {
        const idx = scheduled.findIndex((t) => t.id === id);
        if (idx >= 0) scheduled.splice(idx, 1);
      }
    : clearTimeout;

  async function flushFakeClock(maxSteps = 500) {
    let steps = 0;
    for (;;) {
      for (let i = 0; i < 10; i += 1) {
        await Promise.resolve();
      }
      if (scheduled.length === 0 || steps >= maxSteps) break;
      steps += 1;
      const next = scheduled.shift();
      if (next.at > virtualNow) virtualNow = next.at;
      next.fn();
    }
  }

  function FakeEvent(type, init = {}) {
    this.type = type;
    Object.assign(this, init);
  }

  class FakeHTMLInputElement {}

  class FakeFile {
    constructor(parts, name, opts = {}) {
      this.parts = parts;
      this.name = name;
      this.type = opts.type || '';
    }
  }

  class FakeDataTransfer {
    constructor() {
      const list = [];
      this.files = list;
      this.items = {
        add(file) {
          list.push(file);
        },
      };
    }
  }

  const windowObj = {
    HTMLInputElement: FakeHTMLInputElement,
    getComputedStyle: (el) =>
      el.visible ? { display: 'block', visibility: 'visible', opacity: '1' } : { display: 'none', visibility: 'hidden', opacity: '0' },
    addEventListener() {},
    removeEventListener() {},
    postMessage() {},
    scrollTo() {},
    location: {
      get href() {
        return currentUrl;
      },
      assign(nextUrl) {
        assignCalls.push(nextUrl);
        currentUrl = nextUrl;
      },
    },
  };

  const documentObj = {
    title,
    body: root,
    querySelectorAll: (sel) => root.querySelectorAll(sel),
    querySelector: (sel) => root.querySelector(sel),
    dispatchEvent() {
      return true;
    },
  };

  const sandbox = {
    window: windowObj,
    document: documentObj,
    location: windowObj.location,
    Event: FakeEvent,
    KeyboardEvent: FakeEvent,
    DragEvent: FakeEvent,
    File: FakeFile,
    DataTransfer: FakeDataTransfer,
    atob: (b64) => Buffer.from(b64, 'base64').toString('binary'),
    Date: FakeDate,
    setTimeout: fakeSetTimeout,
    clearTimeout: fakeClearTimeout,
    Promise,
    URL,
    URLSearchParams,
    chrome: {
      runtime: {
        onMessage: {
          addListener(fn) {
            listener = fn;
          },
        },
      },
    },
  };

  vm.createContext(sandbox);
  vm.runInContext(code, sandbox, { filename: CONTENT_ISOLATED_PATH });

  async function exec(action, params = {}) {
    return await new Promise((resolve, reject) => {
      const ret = listener({ type: 'PROBE_EXEC', action, params, channelToken: 'tok-1' }, {}, (resp) => {
        if (!resp?.ok) {
          const err = new Error(resp?.error?.message || 'exec failed');
          err.code = resp?.error?.code;
          err.details = resp?.error?.details;
          reject(err);
        } else {
          resolve(resp.payload);
        }
      });
      if (ret !== true) reject(new Error('listener did not return true'));
    });
  }

  return {
    exec,
    flushFakeClock,
    getVirtualNow: () => virtualNow,
    setUrl: (u) => {
      currentUrl = u;
    },
    root,
    assignCalls,
    windowObj,
  };
}

test('content-isolated.js：CHECK_PAGE_STATE 检测 //selloffer/.../_____tmd_____/punish 为 blocked', async () => {
  const punishUrl =
    'https://s.1688.com//selloffer/offer_search.htm/_____tmd_____/punish?x5secdata=abc__bx__s.1688.com%2fselloffer%2foffer_search.htm&x5step=1';
  const h = await loadContentHarness({ url: punishUrl, title: '验证码拦截' });
  const res = await h.exec('CHECK_PAGE_STATE');
  assert.equal(res.state, 'blocked');
  assert.equal(res.url, punishUrl);
});

test('content-isolated.js：submitHomepageSearch 不触发 Enter+requestSubmit+click 三连爆且仅在等待 >=2500ms 后才点击容器内搜索按钮', async () => {
  // 1) Enter 成功触发跳转：0 次 requestSubmit，0 次 keypress，0 次按钮点击，不匹配页面外裸 input[type="text"]
  const unrelatedTextInput = makeEl('input', { type: 'text', name: 'coupon' });
  const searchBtn = makeEl('button', { type: 'submit', innerText: '搜索' });
  const decoyLink = makeEl('a', { innerText: '搜索热词榜' });
  let hEnter;
  const searchInput = makeEl('input', {
    name: 'keywords',
    type: 'text',
    placeholder: '搜索商品',
  });
  searchInput.onDispatch = (ev) => {
    if (ev.type === 'keydown' && ev.key === 'Enter') {
      hEnter.setUrl('https://s.1688.com/selloffer/offer_search.htm?keywords=test');
    }
  };
  const form = makeEl('form', { className: 'search-form' }, [searchInput, searchBtn]);
  const header = makeEl('header', {}, [form]);
  hEnter = await loadContentHarness({
    url: 'https://www.1688.com/',
    rootChildren: [unrelatedTextInput, decoyLink, header],
    useFakeClock: true,
  });

  const p1 = hEnter.exec('SUBMIT_HOMEPAGE_SEARCH', { query: '宠物衣服' });
  await hEnter.flushFakeClock();
  const r1 = await p1;
  assert.equal(r1.submitted, true);
  assert.equal(r1.navigated, true);
  assert.equal(r1.method, 'enter');
  assert.equal(searchInput.value, '宠物衣服');
  assert.equal(unrelatedTextInput.focusCount, 0);
  assert.equal(form.requestSubmitCount, 0, '绝不能调用 form.requestSubmit()');
  assert.equal(
    searchInput.events.filter((e) => e.type === 'keypress').length,
    0,
    '不应重复派发 keypress',
  );
  assert.equal(searchBtn.clicks, 0, 'Enter 已导航时绝不能再点搜索按钮');
  assert.equal(decoyLink.clicks, 0, '绝不能点击搜索容器外的任意搜索链接');

  // 2) Enter 未跳转：必须等待 >=2500ms 才回退点击容器内搜索按钮，仍不调用 requestSubmit，也不点容器外 <a>
  const btn2 = makeEl('button', { type: 'submit', innerText: '搜索' });
  let btnClickTime = null;
  let enterTime = null;
  const input2 = makeEl('input', { name: 'keywords', type: 'text' });
  const form2 = makeEl('form', { className: 'search-form' }, [input2, btn2]);
  const outsideSearchLink = makeEl('a', { innerText: '大家都在搜索' });
  const hFallback = await loadContentHarness({
    url: 'https://www.1688.com/',
    rootChildren: [outsideSearchLink, form2],
    useFakeClock: true,
  });
  input2.onDispatch = (ev) => {
    if (ev.type === 'keydown' && ev.key === 'Enter') enterTime = hFallback.getVirtualNow();
  };
  btn2.onClick = () => {
    btnClickTime = hFallback.getVirtualNow();
  };

  const p2 = hFallback.exec('SUBMIT_HOMEPAGE_SEARCH', { query: '猫抓板' });
  await hFallback.flushFakeClock();
  const r2 = await p2;
  assert.equal(r2.submitted, true);
  assert.equal(r2.method, 'enter+button_fallback');
  assert.equal(form2.requestSubmitCount, 0);
  assert.equal(outsideSearchLink.clicks, 0);
  assert.equal(btn2.clicks, 1);
  assert.ok(btnClickTime - enterTime >= 2500, `回退按钮等待间隔必须 >=2500ms，实际 ${btnClickTime - enterTime}ms`);

  // 3) 页面仅有容器外裸 input[type="text"]（无 header/search 容器）-> 不应误命中
  const bareInput = makeEl('input', { type: 'text' });
  const hNoMatch = await loadContentHarness({
    url: 'https://www.1688.com/',
    rootChildren: [bareInput],
    useFakeClock: true,
  });
  const p3 = hNoMatch.exec('SUBMIT_HOMEPAGE_SEARCH', { query: '宠物衣服' });
  await hNoMatch.flushFakeClock();
  const r3 = await p3;
  assert.equal(r3.submitted, false);
  assert.equal(bareInput.focusCount, 0);
});

test('content-isolated.js：CLICK_SORT 严格限定在 sort 容器内，不误点商品卡片中的“价格”文本', async () => {
  const productSpan = makeEl('span', { innerText: '价格优惠' });
  const productCard = makeEl('div', { className: 'product-card' }, [productSpan]);
  const sortLink = makeEl('a', { innerText: '价格' });
  const sortBar = makeEl('div', { className: 'sort-bar' }, [sortLink]);

  const h = await loadContentHarness({
    url: 'https://s.1688.com/selloffer/offer_search.htm?keywords=test',
    rootChildren: [productCard, sortBar],
    useFakeClock: true,
  });
  const p1 = h.exec('CLICK_SORT', { sort: 'price-asc' });
  await h.flushFakeClock();
  const r1 = await p1;
  assert.equal(r1.clicked, true);
  assert.equal(sortLink.clicks, 1);
  assert.equal(productSpan.clicks, 0);

  // 无 sort 容器时返回 clicked=false，绝不点击商品卡中的“价格”
  const onlyProductSpan = makeEl('span', { innerText: '价格' });
  const onlyProductCard = makeEl('div', { className: 'offer-card' }, [onlyProductSpan]);
  const hNoSort = await loadContentHarness({
    url: 'https://s.1688.com/selloffer/offer_search.htm?keywords=test',
    rootChildren: [onlyProductCard],
    useFakeClock: true,
  });
  const p2 = hNoSort.exec('CLICK_SORT', { sort: 'price-asc' });
  await hNoSort.flushFakeClock();
  const r2 = await p2;
  assert.equal(r2.clicked, false);
  assert.equal(onlyProductSpan.clicks, 0);
});

test('content-isolated.js：NAVIGATE_IN_PAGE 校验 1688 域名并调用 window.location.assign', async () => {
  const h = await loadContentHarness({ url: 'https://www.1688.com/', useFakeClock: true });
  const target = 'https://s.1688.com/selloffer/offer_search.htm?keywords=%B3%E8%CE%EF';
  const p = h.exec('NAVIGATE_IN_PAGE', { url: target });
  await h.flushFakeClock();
  const res = await p;
  assert.equal(res.navigating, true);
  assert.deepEqual(h.assignCalls, [target]);

  const pBad = h.exec('NAVIGATE_IN_PAGE', { url: 'https://evil.example.com/' });
  await h.flushFakeClock();
  await assert.rejects(() => pBad, /不允许的页面内跳转地址/);
});

test('content-isolated.js：UPLOAD_IMAGE_SEARCH 优先匹配 #img-search-upload、不误点弹窗触发文件选择器、等待 .copy-image-container', async () => {
  const leftMainArea = makeEl('div', { id: 'tianda-image-search-main-area' }, [
    makeEl('img', { id: 'search-img' }),
  ]);
  const headerInput = makeEl('input', {
    id: 'img-search-upload',
    type: 'file',
    className: 'image-file-reader-wrapper',
  });
  const btnContainer = makeEl('div', { className: 'image-upload-button-container' }, [headerInput]);
  const uploadContainer = makeEl('div', { className: 'search-image-upload-container' }, [btnContainer]);

  const h = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [leftMainArea, uploadContainer],
    useFakeClock: true,
  });

  headerInput.onDispatch = (ev) => {
    if (ev.type === 'change') {
      const preview = makeEl('div', { className: 'copy-image-container' }, [
        makeEl('div', { className: 'desc', innerText: '已上传1张图片' }),
        makeEl('div', { className: 'search-btn', 'data-tracker': 'pasteImagePreview', innerText: '搜索图片' }),
      ]);
      h.root.appendChild(preview);
    }
  };

  const p = h.exec('UPLOAD_IMAGE_SEARCH', {
    imageName: 'pet.png',
    mimeType: 'image/png',
    imageBase64: Buffer.from('fake-png-bytes').toString('base64'),
  });
  await h.flushFakeClock();
  const res = await p;

  assert.equal(res.uploaded, true);
  assert.equal(res.method, 'input_file');
  assert.equal(res.hasPreview, true);
  assert.equal(btnContainer.clicks, 0, '已有 #img-search-upload 时绝不能点击上传容器弹出原生文件选择器');
  assert.equal(headerInput.files.length, 1);
  assert.equal(headerInput.files[0].name, 'pet.png');
  assert.deepEqual(
    headerInput.events.map((e) => e.type),
    ['input', 'change'],
  );

  // 无任何 input[type="file"] 时等待 8000ms 后干净返回 uploaded=false
  const hEmpty = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [makeEl('div', { className: 'image-upload-button-container' })],
    useFakeClock: true,
  });
  const pEmpty = hEmpty.exec('UPLOAD_IMAGE_SEARCH', {
    imageName: 'pet.png',
    mimeType: 'image/png',
    imageBase64: Buffer.from('abc').toString('base64'),
  });
  await hEmpty.flushFakeClock();
  const resEmpty = await pEmpty;
  assert.equal(resEmpty.uploaded, false);
  assert.equal(resEmpty.method, 'none');
});

test('content-isolated.js：CLICK_IMAGE_SEARCH_SUBMIT 支持 .copy-image-container .search-btn（无 role=button）、上传中保护与最窄叶节点回退', async () => {
  // 1) "上传中..." 状态：不点击，返回 uploading: true
  const uploadingBtn = makeEl('div', {
    className: 'search-btn',
    'data-tracker': 'pasteImagePreview',
    innerText: '上传中...',
  });
  const popupUploading = makeEl('div', { className: 'copy-image-container' }, [uploadingBtn]);
  const hUploading = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [popupUploading],
  });
  const rUploading = await hUploading.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(rUploading.clicked, false);
  assert.equal(rUploading.uploading, true);
  assert.equal(uploadingBtn.clicks, 0);

  // 2) 就绪后的 <div class="search-btn" data-tracker="pasteImagePreview">搜索图片</div>（普通 div，无 role="button"）
  const readyBtn = makeEl('div', {
    className: 'search-btn',
    'data-tracker': 'pasteImagePreview',
    innerText: '搜索图片',
  });
  const popupReady = makeEl('div', { className: 'copy-image-container' }, [readyBtn]);
  const hReady = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [popupReady],
  });
  const rReady = await hReady.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(rReady.clicked, true);
  assert.equal(rReady.selector, 'copy-image-search-btn');
  assert.equal(readyBtn.clicks, 1);

  // 3) 通用回退：存在外层包装 div 与内层叶节点 <span>搜索图片</span> 时仅点击最窄叶节点
  const leafSpan = makeEl('span', { innerText: '搜索图片' });
  const innerDiv = makeEl('div', { className: 'btn-inner', innerText: '搜索图片' }, [leafSpan]);
  const outerDiv = makeEl('div', { className: 'btn-outer', innerText: '搜索图片' }, [innerDiv]);
  const hLeaf = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [outerDiv],
  });
  const rLeaf = await hLeaf.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(rLeaf.clicked, true);
  assert.equal(rLeaf.selector, 'fallback-leaf');
  assert.equal(leafSpan.clicks, 1);
  assert.equal(innerDiv.clicks, 0);
  assert.equal(outerDiv.clicks, 0);

  // 4) aria-disabled="true" 或 disabled 的 .search-btn 不得被点击；"上传中..." 即使带 aria-disabled="true" 仍返回 uploading: true
  const ariaDisabledBtn = makeEl('div', {
    className: 'search-btn',
    'data-tracker': 'pasteImagePreview',
    'aria-disabled': 'true',
    innerText: '搜索图片',
  });
  const nativeDisabledBtn = makeEl('button', {
    className: 'search-btn',
    disabled: true,
    innerText: '搜索图片',
  });
  const popupDisabled = makeEl('div', { className: 'copy-image-container' }, [ariaDisabledBtn, nativeDisabledBtn]);
  const hDisabled = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [popupDisabled],
  });
  const rDisabled = await hDisabled.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(rDisabled.clicked, false);
  assert.equal(ariaDisabledBtn.clicks, 0);
  assert.equal(nativeDisabledBtn.clicks, 0);

  const uploadingAriaDisabledBtn = makeEl('div', {
    className: 'search-btn',
    'data-tracker': 'pasteImagePreview',
    'aria-disabled': 'true',
    innerText: '上传中...',
  });
  const hUpDisabled = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [makeEl('div', { className: 'copy-image-container' }, [uploadingAriaDisabledBtn])],
  });
  const rUpDisabled = await hUpDisabled.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(rUpDisabled.clicked, false);
  assert.equal(rUpDisabled.uploading, true);
  assert.equal(uploadingAriaDisabledBtn.clicks, 0);
});

test('T5-16: content-isolated.js isElementDisabled 识别 <fieldset disabled> 与祖先 [aria-disabled="true"] 容器', async () => {
  const btnInFieldset = makeEl('button', {
    className: 'search-btn',
    innerText: '搜索图片',
  });
  const disabledFieldset = makeEl('fieldset', { disabled: true }, [btnInFieldset]);

  const btnInAriaWrapper = makeEl('div', {
    className: 'search-btn',
    innerText: '搜索图片',
  });
  const ariaWrapper = makeEl('div', { 'aria-disabled': 'true' }, [btnInAriaWrapper]);

  const h = await loadContentHarness({
    url: 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch',
    rootChildren: [disabledFieldset, ariaWrapper],
  });

  const res = await h.exec('CLICK_IMAGE_SEARCH_SUBMIT');
  assert.equal(res.clicked, false);
  assert.equal(btnInFieldset.clicks, 0);
  assert.equal(btnInAriaWrapper.clicks, 0);
});

test('content-isolated.js EXTRACT_DROPSHIP_PRICING：点击代发下单、选第一个有库存 SKU 的 +、提取「货价 + 运费」并自动关闭弹框', async () => {
  const summaryFooter = makeEl('div', { className: 'dropship-footer', innerText: '已选0款0个 ¥0.00' });
  const plusBtn = makeEl('button', { className: 'stepper-add', innerText: '+' });
  plusBtn.onClick = () => {
    summaryFooter.innerText = '已选1款1个 ¥9.90 另需运费（预估）¥3';
  };
  const skuRow = makeEl('div', { className: 'sku-item-row', innerText: 'XS 库存1371个 ¥9.9' }, [plusBtn]);
  const outOfStockPlus = makeEl('button', { className: 'stepper-add', innerText: '+' });
  const emptyRow = makeEl('div', { className: 'sku-item-row', innerText: 'XXS 库存0个 ¥9.9' }, [outOfStockPlus]);
  const closeBtn = makeEl('button', { 'aria-label': '关闭', innerText: '×' });
  const modal = makeEl('div', { className: 'ant-modal', role: 'dialog', visible: false }, [
    closeBtn,
    emptyRow,
    skuRow,
    summaryFooter,
  ]);
  const dropshipTrigger = makeEl('button', { innerText: '代发下单' });
  dropshipTrigger.onClick = () => {
    modal.visible = true;
  };
  closeBtn.onClick = () => {
    modal.visible = false;
  };

  const h = await loadContentHarness({
    url: 'https://detail.1688.com/offer/1094876770391.html',
    rootChildren: [dropshipTrigger, modal],
  });
  const res = await h.exec('EXTRACT_DROPSHIP_PRICING');
  assert.equal(outOfStockPlus.clicks, 0);
  assert.equal(plusBtn.clicks, 1);
  assert.equal(closeBtn.clicks, 1);
  assert.equal(res.unitPriceCents, 990);
  assert.equal(res.shippingFeeCents, 300);
  assert.equal(res.totalPurchaseCents, 1290);
  assert.equal(res.freeShipping, false);
});
