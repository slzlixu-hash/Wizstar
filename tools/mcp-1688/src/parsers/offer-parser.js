import iconv from 'iconv-lite';
import { parseMtop } from '../mtop.js';

export const SKU_API = /wosc\.queryofferskuselectormodel/i;
export const MMGA_API = /mtop\.1688\.mmga\.offerdetail\.service/i;
export const DESC_API = /descnew\.|itemcdn\.|offerdetail\.desc|getDetailDesc|desc\.alicdn\.com/i;

const TRACKING_IMAGE_RE = /(?:spacer|blank|pixel|1x1|avatar|favicon)\.(?:gif|png|jpe?g|webp)|\/1x1\./i;
export const NON_PRODUCT_IMAGE_RE = /\.svg(?:\?|$)|-tps-\d+-\d+\.|(?:^|[\/_-])gg_dtc\.png(?:\?|$)/i;
const WEBP_DUP_SUFFIX_RE = /(\.(?:jpe?g|png|gif))_\.webp(\?.*)?$/i;

const MUNICIPALITIES = ['北京', '上海', '天津', '重庆'];
const PROVINCES = [
  '黑龙江',
  '内蒙古',
  '河北',
  '山西',
  '辽宁',
  '吉林',
  '江苏',
  '浙江',
  '安徽',
  '福建',
  '江西',
  '山东',
  '河南',
  '湖北',
  '湖南',
  '广东',
  '海南',
  '四川',
  '贵州',
  '云南',
  '陕西',
  '甘肃',
  '青海',
  '台湾',
  '广西',
  '西藏',
  '宁夏',
  '新疆',
  '香港',
  '澳门',
];

export function normalizeUrl(u) {
  if (typeof u !== 'string') return null;
  let s = u.trim();
  if (!s) return null;
  if (s.startsWith('//')) s = `https:${s}`;
  if (!/^https?:\/\//i.test(s)) return null;
  return s;
}

export function toNum(v) {
  if (typeof v === 'number') return Number.isFinite(v) ? v : null;
  if (typeof v === 'string') {
    const cleaned = v.replace(/[¥￥,\s]/g, '');
    if (!cleaned) return null;
    const m = cleaned.match(/-?\d+(?:\.\d+)?/);
    if (!m) return null;
    const n = Number.parseFloat(m[0]);
    return Number.isFinite(n) ? n : null;
  }
  return null;
}

function toIntOrNull(v) {
  const n = toNum(v);
  if (n == null) return null;
  const r = Math.round(n);
  return Number.isFinite(r) ? r : null;
}

function parsePercentRate(text) {
  const m = String(text ?? '').match(/(\d+(?:\.\d+)?)\s*%/);
  if (!m) return null;
  const val = Number.parseFloat(m[1]);
  if (!Number.isFinite(val)) return null;
  return Math.round(val * 10000) / 1000000;
}

export function parsePriceNumbers(text) {
  if (typeof text === 'number') return Number.isFinite(text) && text > 0 ? [text] : [];
  if (typeof text !== 'string') return [];
  const cleaned = text
    .replace(/,/g, '')
    .replace(
      /\d+(?:\.\d+)?\s*(?:[-~～]\s*\d+(?:\.\d+)?\s*)?(?:件|个|双|套|条|箱|批|包|盒|袋|支|根|张)(?:起批?|及以上|以上|以内|以下|包邮)?/gi,
      ' ',
    );
  const matches = cleaned.match(/\d+(?:\.\d+)?/g) || [];
  return matches.map((s) => Number.parseFloat(s)).filter((n) => Number.isFinite(n) && n > 0);
}

export function parseShipHoursFromText(text, { allowBareSameDay = false, allowBareHours = false } = {}) {
  const s = typeof text === 'string' ? text.trim() : '';
  if (!s) return null;
  if (allowBareSameDay ? /当天|当日/.test(s) : /当天发货|当日发货/.test(s)) {
    return 12;
  }
  const hourPattern = allowBareHours
    ? /(?<!\d)(\d+)\s*(?:小时|h)(?:\s*内)?(?:发货)?/i
    : /(?<!\d)(\d+)\s*(?:小时|h)\s*内?发货/i;
  const hm = s.match(hourPattern);
  if (hm) {
    const h = Number.parseInt(hm[1], 10);
    if (Number.isFinite(h) && h > 0) return h;
  }
  const dayPattern = allowBareHours
    ? /(?<!\d)(\d+)\s*天(?:\s*内)?(?:发货)?/
    : /(?<!\d)(\d+)\s*天\s*内?发货/;
  const dm = s.match(dayPattern);
  if (dm) {
    const d = Number.parseInt(dm[1], 10);
    if (Number.isFinite(d) && d > 0) return d * 24;
  }
  return null;
}

function uniqueStrings(list) {
  const seen = new Set();
  const out = [];
  for (const item of list || []) {
    const s = typeof item === 'string' ? item.trim() : '';
    if (!s || seen.has(s)) continue;
    seen.add(s);
    out.push(s);
  }
  return out;
}

export function uniqueUrls(list) {
  const candidates = [];
  for (const item of list || []) {
    const u = normalizeUrl(item);
    if (!u || TRACKING_IMAGE_RE.test(u) || NON_PRODUCT_IMAGE_RE.test(u)) continue;
    candidates.push(u);
  }
  const stripQuery = (u) => u.replace(/\?.*$/, '');
  const baseUrlSet = new Set(candidates.map(stripQuery));
  const seen = new Set();
  const out = [];
  for (const u of candidates) {
    if (seen.has(u)) continue;
    if (WEBP_DUP_SUFFIX_RE.test(u)) {
      const base = stripQuery(u.replace(WEBP_DUP_SUFFIX_RE, '$1$2'));
      if (baseUrlSet.has(base)) continue;
    }
    seen.add(u);
    out.push(u);
  }
  return out;
}

export function decodeDescBuffer(buf, contentType = '') {
  const buffer = Buffer.isBuffer(buf) ? buf : Buffer.from(buf || '');
  const ct = String(contentType || '').toLowerCase();
  if (/gbk|gb2312|gb18030/.test(ct)) {
    return iconv.decode(buffer, 'gbk');
  }
  if (/utf-?8/.test(ct)) {
    return buffer.toString('utf8');
  }
  const headAscii = buffer.subarray(0, 1024).toString('latin1');
  if (/<meta[^>]+charset\s*=\s*["']?\s*(?:gbk|gb2312|gb18030)\b/i.test(headAscii)) {
    return iconv.decode(buffer, 'gbk');
  }
  try {
    const decoded = new TextDecoder('utf-8', { fatal: true }).decode(buffer);
    if (!decoded.includes('\uFFFD')) {
      return decoded;
    }
  } catch {
    /* invalid UTF-8 bytes -> fall back to GBK */
  }
  return iconv.decode(buffer, 'gbk');
}

export function decodeDescPayloadEntry(entry) {
  if (entry == null) return null;
  if (typeof entry === 'object' && !Array.isArray(entry)) {
    const b64 = entry.base64 ?? entry.bufferBase64;
    if (typeof b64 === 'string' && b64.length > 0) {
      const buf = Buffer.from(b64, 'base64');
      return decodeDescBuffer(buf, entry.contentType || entry.mimeType || '');
    }
  }
  return entry;
}

export async function decodeResponseText(resp) {
  if (!resp) return null;
  const headers = typeof resp.headers === 'function' ? resp.headers() : {};
  const ct = String(headers?.['content-type'] || headers?.['Content-Type'] || '').toLowerCase();
  if (typeof resp.body === 'function') {
    const buf = await resp.body();
    if (buf != null) {
      return decodeDescBuffer(buf, ct);
    }
  }
  if (typeof resp.text === 'function') {
    return await resp.text();
  }
  return null;
}

export function parseProvinceCity(text) {
  if (!text || typeof text !== 'string') return { province: null, city: null };
  const cleaned = text
    .replace(/^(发货地|产地|所在地区|地址)[:：\s]*/g, '')
    .replace(/\s+/g, ' ')
    .trim();
  if (!cleaned) return { province: null, city: null };

  for (const m of MUNICIPALITIES) {
    if (cleaned.startsWith(m)) {
      return { province: m, city: m };
    }
  }

  for (const p of PROVINCES) {
    if (cleaned.startsWith(p)) {
      const rest = cleaned.slice(p.length).replace(/^(省|壮族自治区|回族自治区|维吾尔自治区|自治区)/, '').trim();
      if (!rest) return { province: p, city: null };
      if (rest === '市') return { province: p, city: p };
      const firstToken = rest.split(/[\s,/]+/)[0];
      const cm = firstToken.match(/^(.+?)(?:市|地区|盟|自治州)/);
      const city = cm ? cm[1] : firstToken;
      return { province: p, city: city || null };
    }
  }

  const parts = cleaned.split(/[\s,/]+/).filter(Boolean);
  if (parts.length >= 2) {
    const provPart = parts[0].replace(/省$/, '');
    const cityMatch = parts[1].match(/^(.+?)(?:市|地区|盟|自治州)/);
    return {
      province: provPart || null,
      city: (cityMatch ? cityMatch[1] : parts[1]) || null,
    };
  }
  const cityNoProv = cleaned.match(/^([^\s,/]+?)(?:市|地区|盟|自治州)(?:[\s,/]|[^省]*[区县旗]|$)/);
  if (cityNoProv) {
    return { province: null, city: cityNoProv[1] || null };
  }
  return { province: cleaned.replace(/省$/, '') || null, city: null };
}

function parseRawEntry(raw) {
  if (!raw) return [];
  if (Array.isArray(raw)) return raw.flatMap(parseRawEntry);
  if (typeof raw === 'object') return [raw];
  if (typeof raw === 'string') {
    try {
      const parsed = parseMtop(raw);
      return Array.isArray(parsed) ? parsed : [parsed];
    } catch {
      return [];
    }
  }
  return [];
}

function isPlainObj(v) {
  return Boolean(v) && typeof v === 'object' && !Array.isArray(v);
}

export function parseMtopPayloads(mtopRaws = []) {
  const entries = (Array.isArray(mtopRaws) ? mtopRaws : [mtopRaws]).flatMap(parseRawEntry);
  let woscModel = null;
  const mmgaPayloads = [];

  for (const json of entries) {
    if (!isPlainObj(json)) continue;
    const bizModel = json?.data?.skuSelectorBizModel || json?.skuSelectorBizModel;
    if (isPlainObj(bizModel)) {
      if (!woscModel) woscModel = bizModel;
      continue;
    }
    const apiName = String(json.api || '');
    const lvl1 = isPlainObj(json.data) ? json.data : null;
    const lvl2 = isPlainObj(lvl1?.data) ? lvl1.data : null;
    const lvl3 = isPlainObj(lvl2?.data) ? lvl2.data : null;
    if (MMGA_API.test(apiName) || (!apiName && (lvl1 || lvl2 || lvl3))) {
      if (lvl3) mmgaPayloads.push(lvl3);
      if (lvl2) mmgaPayloads.push(lvl2);
      if (lvl1 && (lvl1.currentOffer || lvl1.deliveryLimitTimeModel || lvl1.offerDecisionAttrs || !lvl2)) {
        mmgaPayloads.push(lvl1);
      }
    }
  }

  return { woscModel, mmgaPayloads };
}

export function findSkuModel(raws) {
  return parseMtopPayloads(raws).woscModel;
}

function resolveSkuRows(m) {
  if (!m) return [];
  for (const map of [m.skuInfoMap, m.originalSkuInfoMap]) {
    if (isPlainObj(map)) {
      const entries = Object.entries(map);
      if (entries.length) {
        return entries.map(([key, info]) => ({ key, info: info || {} }));
      }
    }
  }
  const tradeSkuMap = m.skuSelectorModel?.tradeModel?.skuMap;
  if (Array.isArray(tradeSkuMap) && tradeSkuMap.length) {
    return tradeSkuMap.map((info) => ({
      key: String(info?.specAttrs || info?.skuId || ''),
      info: info || {},
    }));
  }
  if (isPlainObj(tradeSkuMap)) {
    const entries = Object.entries(tradeSkuMap);
    if (entries.length) {
      return entries.map(([key, info]) => ({ key, info: info || {} }));
    }
  }
  return [];
}

export function slimSku(m) {
  if (!m) return null;
  const rows = resolveSkuRows(m);
  const props = (m.skuProps || m.skuSelectorModel?.skuPropsList || []).map((p) => ({
    name: p.prop,
    values: (p.value || []).map((v) => v.name).slice(0, 30),
  }));
  const specKeys = rows.map(({ key, info }) => String(key || info?.specAttrs || '').replace(/&gt;/g, '>').trim());
  return {
    price: m.skuPriceScale ?? null,
    multiPrice: m.skuMultiPriceScale ?? null,
    props,
    skuCount: specKeys.length,
    skus: specKeys.slice(0, 40),
  };
}

export function extractFullSkus(m, mainImages = []) {
  if (!m) return [];
  const propImageByValue = new Map();
  for (const prop of m.skuProps || m.skuSelectorModel?.skuPropsList || []) {
    for (const val of prop?.value || []) {
      const img = normalizeUrl(val?.imageUrl);
      if (val?.name && img && !propImageByValue.has(val.name.trim())) {
        propImageByValue.set(val.name.trim(), img);
      }
    }
  }

  const tradeSkuMap = m.skuSelectorModel?.tradeModel?.skuMap || [];
  const tradeBySkuId = new Map();
  const tradeBySpec = new Map();
  for (const item of Array.isArray(tradeSkuMap) ? tradeSkuMap : Object.values(tradeSkuMap)) {
    if (item?.skuId != null) tradeBySkuId.set(String(item.skuId), item);
    if (item?.specAttrs) tradeBySpec.set(String(item.specAttrs).replace(/&gt;/g, '>'), item);
  }

  const fxPriceMap = m.skuSelectorModel?.extraInfo?.skuFxPriceUpgradeMap?.skuPriceMap || {};
  const defaultImage = normalizeUrl(mainImages?.[0]) || null;

  const rows = resolveSkuRows(m);

  return rows.map(({ key, info }) => {
    const specText = String(info.specAttrs || key || '').replace(/&gt;/g, '>').trim();
    const skuId = info.skuId != null ? String(info.skuId) : null;
    const tradeEntry = (skuId && tradeBySkuId.get(skuId)) || tradeBySpec.get(specText) || null;
    const fxEntry = skuId ? fxPriceMap[skuId] : null;

    const price =
      toNum(info.multiPrice) ??
      toNum(fxEntry?.multiPrice) ??
      toNum(tradeEntry?.discountPrice) ??
      toNum(tradeEntry?.price) ??
      toNum(info.discountPrice) ??
      toNum(info.price) ??
      toNum(fxEntry?.price);

    const stock = toIntOrNull(info.canBookCount ?? tradeEntry?.canBookCount);

    let matchedImage = normalizeUrl(info.imageUrl);
    if (!matchedImage && specText) {
      for (const seg of specText.split('>')) {
        const hit = propImageByValue.get(seg.trim());
        if (hit) {
          matchedImage = hit;
          break;
        }
      }
    }

    return {
      skuId,
      specText,
      price,
      stock,
      imageUrl: matchedImage || defaultImage,
    };
  });
}

export function extractPrice({ woscModel, mmgaPayloads = [], initData = {}, dom = {}, skus = [] }) {
  const nums = [];
  for (const s of skus) {
    if (typeof s.price === 'number' && Number.isFinite(s.price) && s.price > 0) nums.push(s.price);
  }
  const tm = woscModel?.skuSelectorModel?.tradeModel;
  if (tm) {
    for (const v of [tm.minPrice, tm.maxPrice, tm.priceDisplay]) {
      nums.push(...parsePriceNumbers(v));
    }
    for (const cp of tm.offerPriceModel?.currentPrices || []) {
      nums.push(...parsePriceNumbers(cp?.price));
    }
  }
  nums.push(...parsePriceNumbers(woscModel?.skuMultiPriceScale));
  nums.push(...parsePriceNumbers(woscModel?.skuPriceScale));

  for (const mm of mmgaPayloads) {
    for (const pi of mm?.priceInfoList || []) {
      nums.push(...parsePriceNumbers(pi?.price));
    }
  }

  for (const v of [initData?.minPrice, initData?.maxPrice, initData?.price, initData?.priceDisplay]) {
    nums.push(...parsePriceNumbers(v));
  }

  if (!nums.some((n) => Number.isFinite(n) && n > 0)) {
    nums.push(...parsePriceNumbers(dom?.priceText));
  }
  if (!nums.some((n) => Number.isFinite(n) && n > 0)) {
    for (const mm of mmgaPayloads) {
      if (mm?.currentOffer?.price != null) nums.push(...parsePriceNumbers(mm.currentOffer.price));
    }
  }

  const valid = nums.filter((n) => Number.isFinite(n) && n > 0);
  const min = valid.length ? Math.min(...valid) : null;
  const max = valid.length ? Math.max(...valid) : null;

  let text =
    woscModel?.skuMultiPriceScale ||
    woscModel?.skuPriceScale ||
    initData?.priceDisplay ||
    dom?.priceText ||
    null;

  if (!text && min != null) {
    text = max != null && max !== min ? `¥${min}~${max}` : `¥${min}`;
  }

  return {
    text: text ? String(text).trim() : '',
    min,
    max,
  };
}

export function extractPriceTiers({ woscModel, initData = {} } = {}) {
  const candidates = [
    woscModel?.skuSelectorModel?.tradeModel?.offerPriceModel?.currentPrices,
    woscModel?.offerPriceModel?.currentPrices,
    initData?.offerPriceModel?.currentPrices,
    initData?.offerData?.offerPriceModel?.currentPrices,
    initData?.offerData?.priceRanges,
    initData?.priceRanges,
    initData?.currentPrices,
  ];
  for (const list of candidates) {
    if (!Array.isArray(list) || !list.length) continue;
    const tiers = [];
    for (const item of list) {
      if (!item || typeof item !== 'object') continue;
      const price = toNum(item.price ?? item.priceValue);
      if (price == null || price <= 0) continue;
      const beginAmount = toIntOrNull(item.beginAmount ?? item.startQuantity ?? item.quantity ?? item.minAmount);
      tiers.push({
        beginAmount: beginAmount != null && beginAmount > 0 ? beginAmount : null,
        price,
      });
    }
    if (tiers.length) return tiers;
  }
  return [];
}

function decodeHtmlEntities(s) {
  return String(s || '')
    .replace(/&nbsp;/gi, ' ')
    .replace(/&amp;/gi, '&')
    .replace(/&lt;/gi, '<')
    .replace(/&gt;/gi, '>')
    .replace(/&quot;/gi, '"')
    .replace(/&#39;/g, "'");
}

export function parseDescPayload(raw) {
  const images = [];
  const texts = [];
  if (!raw) return { images, texts };

  let html = '';
  if (typeof raw === 'object') {
    const candidates = [
      raw.content,
      raw.desc,
      raw.pcDesc,
      raw.wirelessDesc,
      raw.data?.content,
      raw.data?.desc,
      raw.data?.pcDesc,
      raw.data?.wirelessDesc,
    ];
    for (const c of candidates) {
      if (typeof c === 'string' && c.trim()) html += `\n${c}`;
    }
    if (Array.isArray(raw.images)) images.push(...raw.images);
    if (Array.isArray(raw.data?.images)) images.push(...raw.data.images);
  } else if (typeof raw === 'string') {
    const trimmed = raw.trim();
    // Try JS var offer_details={"content":...}; or JSONP callback({...}); or raw JSON
    const varMatch = trimmed.match(/=\s*(\{[\s\S]*\})\s*;?$/);
    const jsonpMatch = !varMatch ? trimmed.match(/^[A-Za-z_$][\w$]*\(([\s\S]*)\)\s*;?$/) : null;
    let parsed = null;
    try {
      if (varMatch) parsed = JSON.parse(varMatch[1]);
      else if (jsonpMatch) parsed = JSON.parse(jsonpMatch[1]);
      else parsed = parseMtop(trimmed);
    } catch {
      parsed = null;
    }
    if (parsed && typeof parsed === 'object') {
      return parseDescPayload(parsed);
    }
    if (typeof parsed === 'string') {
      html = parsed;
    } else {
      const strAssign = trimmed.match(/^var\s+[A-Za-z_$][\w$]*\s*=\s*(["'])([\s\S]*)\1\s*;?$/);
      html = strAssign ? strAssign[2] : trimmed;
    }
  }

  if (html) {
    const imgTagRe = /<img\b([^>]*)>/gi;
    let tagMatch;
    while ((tagMatch = imgTagRe.exec(html)) !== null) {
      const attrs = tagMatch[1];
      const pickAttr = (attrName) => {
        const m = attrs.match(new RegExp(`(?:^|\\s)${attrName}\\s*=\\s*(?:"([^"]*)"|'([^']*)'|([^\\s>]+))`, 'i'));
        return m ? (m[1] ?? m[2] ?? m[3] ?? '').trim() : '';
      };
      const u =
        pickAttr('data-lazyload-src') ||
        pickAttr('data-src') ||
        pickAttr('data-lazy-src') ||
        pickAttr('data-original') ||
        pickAttr('data-ks-lazyload') ||
        pickAttr('src');
      if (u) images.push(u);
    }
    const stripped = decodeHtmlEntities(
      html
        .replace(/<script[\s\S]*?<\/script>/gi, ' ')
        .replace(/<style[\s\S]*?<\/style>/gi, ' ')
        .replace(/<[^>]+>/g, ' '),
    )
      .replace(/\s+/g, ' ')
      .trim();
    if (stripped) texts.push(stripped);
  }

  return { images, texts };
}

export function extractMedia({ woscModel, mmgaPayloads = [], descPayloads = [], initData = {}, dom = {} }) {
  const mainCandidates = [];
  for (const item of woscModel?.skuSelectorModel?.mainImageList || []) {
    if (item?.fullPathImageURI) mainCandidates.push(item.fullPathImageURI);
    else if (item?.imageURI) mainCandidates.push(`https://cbu01.alicdn.com/${String(item.imageURI).replace(/^\/+/, '')}`);
  }
  for (const img of initData?.mainImageList || initData?.imageList || initData?.images || []) {
    if (typeof img === 'string') mainCandidates.push(img);
    else if (img?.fullPathImageURI || img?.originalImageURI || img?.url || img?.imageURI) {
      mainCandidates.push(
        img.fullPathImageURI ||
          img.originalImageURI ||
          img.url ||
          `https://cbu01.alicdn.com/${String(img.imageURI).replace(/^\/+/, '')}`,
      );
    }
  }
  if (!mainCandidates.length && Array.isArray(dom?.mainImages)) mainCandidates.push(...dom.mainImages);
  const mainImages = uniqueUrls(mainCandidates);
  if (!mainImages.length) {
    const mmgaFallbacks = uniqueUrls(mmgaPayloads.map((mm) => mm?.currentOffer?.imageUrl));
    if (mmgaFallbacks.length) {
      mainImages.push(mmgaFallbacks[0]);
    }
  }

  const detailCandidates = [];
  const descTexts = [];
  for (const p of descPayloads || []) {
    const parsed = parseDescPayload(p);
    detailCandidates.push(...parsed.images);
    descTexts.push(...parsed.texts);
  }
  for (const img of initData?.detailImages || initData?.descImages || []) {
    if (typeof img === 'string') detailCandidates.push(img);
    else if (img?.url || img?.src) detailCandidates.push(img.url || img.src);
  }
  if (Array.isArray(dom?.detailImages)) detailCandidates.push(...dom.detailImages);
  const detailImages = uniqueUrls(detailCandidates);

  const videoUrl =
    normalizeUrl(woscModel?.skuSelectorModel?.video?.url) ||
    normalizeUrl(woscModel?.videoUrl) ||
    normalizeUrl(initData?.videoUrl) ||
    normalizeUrl(initData?.video?.videoUrl) ||
    normalizeUrl(initData?.video?.url) ||
    normalizeUrl(initData?.mainVideo?.videoUrl) ||
    normalizeUrl(dom?.videoUrl) ||
    null;

  const descParts = [];
  const attrPairs = [];
  for (const mm of mmgaPayloads) {
    if (mm?.aiIndexTitle?.sellingPointText) descParts.push(String(mm.aiIndexTitle.sellingPointText).trim());
    for (const a of mm?.offerDecisionAttrs || []) {
      if (a?.property && a?.value) attrPairs.push(`${a.property}: ${a.value}`);
    }
    for (const a of mm?.platformProductInfoMap?.PRODUCT_PARAMS?.paramList || []) {
      if (a?.property && a?.value) attrPairs.push(`${a.property}: ${a.value}`);
    }
  }
  for (const a of initData?.featureAttributes || []) {
    const prop = a?.name ?? a?.property;
    const val =
      typeof a?.value === 'string'
        ? a.value
        : Array.isArray(a?.values)
          ? a.values.filter((x) => typeof x === 'string').join(',')
          : '';
    if (prop && val) attrPairs.push(`${String(prop).trim()}: ${String(val).trim()}`);
  }
  if (attrPairs.length) descParts.push(uniqueStrings(attrPairs).join('；'));
  if (initData?.description && typeof initData.description === 'string') descParts.push(initData.description.trim());
  descParts.push(...descTexts);
  if (dom?.descriptionText && typeof dom.descriptionText === 'string') descParts.push(dom.descriptionText.trim());

  const description = uniqueStrings(descParts).join('\n').trim();

  return { mainImages, detailImages, description, videoUrl };
}

export function extractFreight({ woscModel, initData = {}, dom = {} }) {
  const freightInfo =
    woscModel?.skuSelectorModel?.freightInfo ||
    woscModel?.extraInfo?.freightInfo ||
    initData?.freightInfo ||
    null;

  const onePieceRaw =
    woscModel?.onePieceFreePostage ??
    woscModel?.skuSelectorModel?.extraInfo?.skuFxPriceUpgradeMap?.onePieceFreePostage ??
    initData?.onePieceFreePostage ??
    null;
  const onePieceFreePostage = typeof onePieceRaw === 'boolean' ? onePieceRaw : null;

  const dropshipPricing = dom?.dropshipPricing && typeof dom.dropshipPricing === 'object' ? dom.dropshipPricing : null;
  if (dropshipPricing && typeof dropshipPricing.shippingFeeCents === 'number' && Number.isFinite(dropshipPricing.shippingFeeCents)) {
    const dsShipCents = Math.max(0, Math.round(dropshipPricing.shippingFeeCents));
    const dsFree = dsShipCents === 0;
    return {
      shippingFeeCents: dsShipCents,
      onePieceFreePostage,
      freight: {
        freeShipping: dsFree,
        shippingFeeCents: dsShipCents,
        onePieceFreePostage,
        deliveryFee: freightInfo?.deliveryFee ?? null,
        templateId: freightInfo?.templateId ?? freightInfo?.subTemplateId ?? null,
        unitWeight: freightInfo?.unitWeight ?? null,
        excludeAreas: Array.isArray(freightInfo?.excludeArea4FreePostage) ? freightInfo.excludeArea4FreePostage : [],
        text: dsFree ? '包邮' : `¥${(dsShipCents / 100).toFixed(2)}`,
        source: dropshipPricing.source || 'dropship_modal',
      },
    };
  }

  const freightText = typeof dom?.freightText === 'string' ? dom.freightText.trim() : '';

  if (!freightInfo && !freightText && onePieceFreePostage == null) {
    return { shippingFeeCents: null, freight: null, onePieceFreePostage: null };
  }

  let freeShipping = Boolean(freightInfo?.freeDeliverFee || freightInfo?.marketingFreePostage);
  let shippingFeeCents = null;

  if (freeShipping) {
    shippingFeeCents = 0;
  } else if (typeof freightInfo?.totalCost === 'number' && Number.isFinite(freightInfo.totalCost) && freightInfo.totalCost >= 0) {
    shippingFeeCents = Math.round(freightInfo.totalCost * 100);
    if (shippingFeeCents === 0) freeShipping = true;
  } else if (freightText) {
    const stripped = freightText
      .replace(/满\s*\d+(?:\.\d+)?\s*(?:元|件|个|双|套|条|箱|批)?\s*(?:即|可|享)?\s*(?:包邮|免运费)/g, ' ')
      .replace(/[（(][^）)]*(?:满[^）)]*(?:包邮|免运费)|不包邮)[^）)]*[）)]/g, ' ')
      .trim();
    if (/(?:^|[^\d.])0(?:\.0+)?\s*元|(?<!不)包邮|免运费/.test(stripped)) {
      freeShipping = true;
      shippingFeeCents = 0;
    } else {
      const feeNum = toNum(stripped);
      if (feeNum != null && feeNum >= 0) {
        shippingFeeCents = Math.round(feeNum * 100);
        if (shippingFeeCents === 0) freeShipping = true;
      }
    }
  }

  const freight = {
    freeShipping,
    shippingFeeCents,
    onePieceFreePostage,
    deliveryFee: freightInfo?.deliveryFee ?? null,
    templateId: freightInfo?.templateId ?? freightInfo?.subTemplateId ?? null,
    unitWeight: freightInfo?.unitWeight ?? null,
    excludeAreas: Array.isArray(freightInfo?.excludeArea4FreePostage) ? freightInfo.excludeArea4FreePostage : [],
    text:
      freightText ||
      (freeShipping ? '包邮' : shippingFeeCents != null ? `¥${(shippingFeeCents / 100).toFixed(2)}` : null),
  };

  return { shippingFeeCents, freight, onePieceFreePostage };
}

export function extractSupplierAndLocation({ woscModel, mmgaPayloads = [], initData = {}, dom = {} }) {
  // Location: NEVER read freightInfo.recieveAddress / receiveAddress (buyer destination)
  let location = { province: null, city: null };
  const initProvince = initData?.sellerProvince || initData?.province || initData?.companyInfo?.province || null;
  const initCity = initData?.sellerCity || initData?.city || initData?.companyInfo?.city || null;
  if (initProvince || initCity) {
    location = {
      province: initProvince ? String(initProvince).replace(/省$/, '').trim() : null,
      city: initCity ? String(initCity).replace(/市$/, '').trim() : null,
    };
  } else {
    const locCandidates = [
      initData?.sendAddress,
      initData?.deliveryAddress,
      initData?.originAddress,
      initData?.location,
      dom?.locationText,
      woscModel?.skuSelectorModel?.freightInfo?.location,
    ];
    for (const c of locCandidates) {
      if (typeof c === 'string' && c.trim()) {
        const parsed = parseProvinceCity(c);
        if (parsed.province || parsed.city) {
          location = parsed;
          break;
        }
      }
    }
  }

  const tagList = [];
  const serviceTagList = [];
  const sign = woscModel?.skuSelectorModel?.extraInfo?.offerModelSign || {};
  if (sign.isSsbxsfh || sign.fx48hPickupAssr) tagList.push('48小时发货');
  if (sign.isOnePsale || sign.isConsignMarketOffer) {
    tagList.push('一件代发');
    serviceTagList.push('一件代发');
  }
  if (sign.isYjbyOffer || woscModel?.onePieceFreePostage === true) {
    tagList.push('一件代发包邮');
    serviceTagList.push('一件代发包邮');
  }
  if (sign.isBuyerProtection) tagList.push('买家保障');
  if (sign.isSupportAxg) tagList.push('安心购');
  if (sign.isToTikTok) {
    tagList.push('支持抖音密文打单');
    serviceTagList.push('支持抖音密文打单');
  }
  if (sign.isToKuaiShou) {
    tagList.push('支持快手密文打单');
    serviceTagList.push('支持快手密文打单');
  }
  if (sign.isTbDistributionOffer) {
    tagList.push('支持淘宝密文下单');
    serviceTagList.push('支持淘宝密文下单');
  }
  if (sign.isWeChatSupply) {
    tagList.push('支持微信小店密文下单');
    serviceTagList.push('支持微信小店密文下单');
  }

  for (const mm of mmgaPayloads) {
    if (typeof mm?.name === 'string' && mm.name.trim()) {
      tagList.push(mm.name.trim());
      serviceTagList.push(mm.name.trim());
    }
    const ltd = mm?.deliveryLimitTimeModel?.limitTimeDesc || mm?.limitTimeDesc;
    if (typeof ltd === 'string' && ltd.trim()) tagList.push(ltd.trim());
    for (const p of mm?.protectionInfoList || []) {
      if (p?.serviceName) {
        tagList.push(p.serviceName);
        serviceTagList.push(p.serviceName);
      }
    }
    for (const s of mm?.supportList || []) {
      if (s?.name) {
        tagList.push(s.name);
        serviceTagList.push(s.name);
      }
    }
    for (const pi of mm?.priceInfoList || []) {
      if (pi?.text && /包邮/.test(pi.text)) tagList.push(pi.text);
    }
    for (const pe of mm?.platformEndorsementList || []) {
      const label = pe?.text || pe?.name || pe?.title;
      if (typeof label === 'string' && label.trim()) tagList.push(label.trim());
    }
  }

  if (Array.isArray(initData?.tags)) tagList.push(...initData.tags);
  if (Array.isArray(dom?.tags)) tagList.push(...dom.tags);
  if (Array.isArray(dom?.badges)) tagList.push(...dom.badges);
  if (Array.isArray(dom?.serviceTags)) serviceTagList.push(...dom.serviceTags);

  const tags = uniqueStrings(tagList);
  const serviceTags = uniqueStrings(serviceTagList);
  const joined = tags.join(' ');

  const verified = {
    factory: Boolean(
      initData?.verified?.factory ||
        initData?.factoryInspection ||
        /源头工厂|生产厂家|认证工厂|实力工厂|超级工厂|深度验厂|工厂直供/.test(joined),
    ),
    business: Boolean(
      initData?.verified?.business ||
        initData?.businessInspection ||
        initData?.isStrengthMerchant ||
        /实力商家/.test(joined),
    ),
    superFactory: Boolean(
      initData?.verified?.superFactory ||
        initData?.superFactory ||
        initData?.isSuperFactory ||
        /超级工厂/.test(joined),
    ),
  };

  const name =
    (typeof dom?.company === 'string' && dom.company.trim()) ||
    (typeof initData?.companyName === 'string' && initData.companyName.trim()) ||
    (typeof initData?.sellerName === 'string' && initData.sellerName.trim()) ||
    (typeof initData?.shopName === 'string' && initData.shopName.trim()) ||
    (typeof woscModel?.skuSelectorModel?.sellerLoginId === 'string' &&
      woscModel.skuSelectorModel.sellerLoginId.trim()) ||
    (typeof woscModel?.sellerLoginId === 'string' && woscModel.sellerLoginId.trim()) ||
    null;

  const shopUrl =
    normalizeUrl(dom?.shopUrl) ||
    normalizeUrl(initData?.shopUrl) ||
    normalizeUrl(initData?.winPortUrl) ||
    null;

  const years =
    toIntOrNull(initData?.years ?? initData?.tpYear ?? initData?.memberYears) ??
    toIntOrNull(dom?.years) ??
    (typeof dom?.yearsText === 'string' ? toIntOrNull(dom.yearsText) : null);

  const supplier = {
    name,
    shopUrl,
    years,
    verified,
    tags,
  };

  return { supplier, location, verified, tags, serviceTags };
}

export function extractMetrics({ woscModel, mmgaPayloads = [], tags = [] }) {
  let shipHours = null;
  let collectionRate24h = null;
  let collectionRate48h = null;
  let orderCount = null;
  let orderCountText = null;
  let repurchaseRate = null;
  let repurchaseRateText = null;

  for (const mm of mmgaPayloads) {
    const ltd = mm?.deliveryLimitTimeModel;
    if (shipHours == null && ltd) {
      const stepHours = toNum(ltd?.attrs?.ptsOfferStepModels?.[0]?.selectedPtsOfferTagModel?.agreeDeliveryHours);
      if (stepHours != null && stepHours > 0) shipHours = stepHours;
      else if (typeof ltd.limitTimeDay === 'number' && ltd.limitTimeDay > 0) shipHours = ltd.limitTimeDay * 24;
      else if (typeof ltd.limitTimeDesc === 'string') {
        shipHours = parseShipHoursFromText(ltd.limitTimeDesc, { allowBareSameDay: true, allowBareHours: true });
      }
    }

    for (const adv of [...(mm?.adviseList || []), ...(mm?.showAdviseList || [])]) {
      if (adv?.key === 'offerDelivery24hRate' && collectionRate24h == null) {
        collectionRate24h = parsePercentRate(adv.value);
      }
      if (adv?.key === 'offerDelivery48hRate' && collectionRate48h == null) {
        collectionRate48h = parsePercentRate(adv.value);
      }
    }

    if (!orderCountText && mm?.currentOffer?.saleText) {
      orderCountText = String(mm.currentOffer.saleText);
    }
    if (Array.isArray(mm?.data)) {
      for (const rep of mm.data) {
        if (rep?.providerType === 'RebuyRateDataProvider' && rep?.text && !repurchaseRateText) {
          repurchaseRateText = String(rep.text);
          const pct = String(rep.text).match(/(\d+(?:\.\d+)?)\s*%/);
          if (pct) repurchaseRate = Number.parseFloat(pct[1]);
        }
      }
    }
  }

  if (shipHours == null) {
    const sign = woscModel?.skuSelectorModel?.extraInfo?.offerModelSign || {};
    if (sign.isSsbxsfh || sign.fx48hPickupAssr) shipHours = 48;
  }
  if (shipHours == null && tags.length) {
    shipHours = parseShipHoursFromText(tags.join(' '));
  }

  if (orderCount == null) {
    orderCount = toIntOrNull(woscModel?.skuSelectorModel?.tradeModel?.saleCount);
  }

  const demand =
    orderCount != null || orderCountText || repurchaseRate != null || repurchaseRateText
      ? {
          orderCountText: orderCountText ?? null,
          orderCount: orderCount ?? null,
          repurchaseRateText: repurchaseRateText ?? null,
          repurchaseRate: repurchaseRate ?? null,
        }
      : null;

  return { shipHours, collectionRate24h, collectionRate48h, demand };
}

function extractMoq({ woscModel, initData = {}, dom = {} }) {
  const tm = woscModel?.skuSelectorModel?.tradeModel;
  return (
    toIntOrNull(tm?.beginAmount) ??
    toIntOrNull(tm?.offerPriceModel?.currentPrices?.[0]?.beginAmount) ??
    toIntOrNull(initData?.beginAmount ?? initData?.moq ?? initData?.minOrderQuantity) ??
    toIntOrNull(dom?.moqText) ??
    null
  );
}

export function resolveInitData(dom = {}) {
  const raw = isPlainObj(dom?.initData)
    ? dom.initData
    : isPlainObj(dom?.storeData)
      ? dom.storeData
      : isPlainObj(dom?.iDetailData)
        ? dom.iDetailData
        : {};
  const ctxRaw = isPlainObj(dom?.contextData) ? dom.contextData : {};
  const ctxData = isPlainObj(ctxRaw.result?.data) ? ctxRaw.result.data : ctxRaw;
  const feGlobals = isPlainObj(dom?.feGlobals)
    ? dom.feGlobals
    : isPlainObj(ctxRaw.feGlobals)
      ? ctxRaw.feGlobals
      : {};

  const productTitleFields = isPlainObj(ctxData.productTitle?.fields)
    ? ctxData.productTitle.fields
    : isPlainObj(ctxData.productTitle)
      ? ctxData.productTitle
      : {};
  const descFields = isPlainObj(ctxData.description?.fields)
    ? ctxData.description.fields
    : isPlainObj(ctxData.description)
      ? ctxData.description
      : {};
  const galleryFields = isPlainObj(ctxData.gallery?.fields)
    ? ctxData.gallery.fields
    : isPlainObj(ctxData.gallery)
      ? ctxData.gallery
      : {};
  const packFields = isPlainObj(ctxData.productPackInfo?.fields)
    ? ctxData.productPackInfo.fields
    : isPlainObj(ctxData.productPackInfo)
      ? ctxData.productPackInfo
      : {};
  const ctxOfferDetail = isPlainObj(ctxData.globalData?.model?.offerDetail)
    ? ctxData.globalData.model.offerDetail
    : isPlainObj(ctxData.offerDetail)
      ? ctxData.offerDetail
      : {};
  const shopInfo = isPlainObj(productTitleFields.shopInfo)
    ? productTitleFields.shopInfo
    : isPlainObj(ctxData.shopInfo)
      ? ctxData.shopInfo
      : {};
  const logisticsFields = isPlainObj(ctxData.logistics?.fields)
    ? ctxData.logistics.fields
    : isPlainObj(ctxData.delivery?.fields)
      ? ctxData.delivery.fields
      : {};

  const featureAttributes = Array.isArray(ctxOfferDetail.featureAttributes)
    ? ctxOfferDetail.featureAttributes
    : Array.isArray(ctxData.featureAttributes)
      ? ctxData.featureAttributes
      : Array.isArray(raw.featureAttributes)
        ? raw.featureAttributes
        : [];

  const merged = {
    ...(isPlainObj(raw.globalData) ? raw.globalData : {}),
    ...(isPlainObj(raw.offerDetail) ? raw.offerDetail : {}),
    ...(isPlainObj(raw.sellerInfo) ? raw.sellerInfo : {}),
    ...raw,
  };

  if (!merged.productTitle && typeof productTitleFields.title === 'string' && productTitleFields.title.trim()) {
    merged.productTitle = productTitleFields.title.trim();
  }
  if (!merged.subject) {
    merged.subject =
      (typeof productTitleFields.title === 'string' && productTitleFields.title.trim()) ||
      (typeof galleryFields.subject === 'string' && galleryFields.subject.trim()) ||
      undefined;
  }
  if (!merged.title) {
    merged.title =
      (typeof productTitleFields.title === 'string' && productTitleFields.title.trim()) ||
      (typeof galleryFields.subject === 'string' && galleryFields.subject.trim()) ||
      undefined;
  }
  if (!merged.companyName) {
    merged.companyName = shopInfo.companyName || shopInfo.authCompanyName || undefined;
  }
  if (!merged.detailUrl && typeof descFields.detailUrl === 'string' && descFields.detailUrl.trim()) {
    merged.detailUrl = descFields.detailUrl.trim();
  }
  if (!merged.mainImageList && Array.isArray(galleryFields.mainImage)) {
    merged.mainImageList = galleryFields.mainImage;
  }
  if (!merged.video && galleryFields.video) {
    merged.video = galleryFields.video;
  }
  if (!merged.pieceWeightScale && packFields.pieceWeightScale) {
    merged.pieceWeightScale = packFields.pieceWeightScale;
  }
  if (featureAttributes.length) {
    merged.featureAttributes = featureAttributes;
  }
  if (!merged.sellerLoginId) {
    merged.sellerLoginId = feGlobals.offerLoginId || feGlobals.loginId || undefined;
  }
  if (!merged.sellerMemberId) {
    merged.sellerMemberId = feGlobals.memberId || undefined;
  }
  if (!merged.sellerProvince) {
    merged.sellerProvince =
      shopInfo.province || ctxOfferDetail.province || logisticsFields.sendProvince || logisticsFields.province || undefined;
  }
  if (!merged.sellerCity) {
    merged.sellerCity =
      shopInfo.city || ctxOfferDetail.city || logisticsFields.sendCity || logisticsFields.city || undefined;
  }
  if (!merged.sendAddress) {
    merged.sendAddress =
      ctxOfferDetail.sendAddress ||
      logisticsFields.sendAddress ||
      logisticsFields.deliveryAddress ||
      shopInfo.sendAddress ||
      undefined;
  }
  if (!merged.leafCategoryId && descFields.leafCategoryId != null) {
    merged.leafCategoryId = descFields.leafCategoryId;
  }

  return merged;
}

export function extractOfferDetails({ offerId, url, mtopRaws = [], descPayloads = [], descBuffers = [], dom = {} }) {
  const id = String(offerId);
  const offerUrl = url || `https://detail.1688.com/offer/${id}.html`;
  const initData = resolveInitData(dom);
  const { woscModel: parsedWosc, mmgaPayloads } = parseMtopPayloads(mtopRaws);
  const woscModel = parsedWosc || initData?.skuSelectorBizModel || initData?.skuModel || null;

  const decodedDescPayloads = [...(descPayloads || []), ...(descBuffers || [])]
    .map(decodeDescPayloadEntry)
    .filter((entry) => entry != null && (typeof entry !== 'string' || entry.trim() !== ''));

  const media = extractMedia({ woscModel, mmgaPayloads, descPayloads: decodedDescPayloads, initData, dom });
  const sku = slimSku(woscModel);
  const skus = extractFullSkus(woscModel, media.mainImages);
  const basePrice = extractPrice({ woscModel, mmgaPayloads, initData, dom, skus });
  const dropshipPricing = dom?.dropshipPricing && typeof dom.dropshipPricing === 'object' ? dom.dropshipPricing : null;
  const hasDropshipUnit = dropshipPricing && typeof dropshipPricing.unitPriceCents === 'number' && dropshipPricing.unitPriceCents > 0;
  const dropshipUnitYuan = hasDropshipUnit ? Math.round(dropshipPricing.unitPriceCents) / 100 : null;
  const price = hasDropshipUnit
    ? {
        text: `¥${dropshipUnitYuan.toFixed(2)}`,
        min: dropshipUnitYuan,
        max: Math.max(dropshipUnitYuan, basePrice?.max ?? dropshipUnitYuan),
      }
    : basePrice;
  const priceTiers = extractPriceTiers({ woscModel, initData });
  const moq = extractMoq({ woscModel, initData, dom });
  const { shippingFeeCents, freight, onePieceFreePostage } = extractFreight({ woscModel, initData, dom });
  const normalizedDropship = hasDropshipUnit
    ? {
        ...dropshipPricing,
        shippingFeeCents: shippingFeeCents ?? dropshipPricing.shippingFeeCents ?? 0,
        shippingFeeYuan:
          shippingFeeCents != null
            ? Math.round(shippingFeeCents) / 100
            : (dropshipPricing.shippingFeeYuan ?? 0),
        totalPurchaseCents:
          Math.round(dropshipPricing.unitPriceCents) + (shippingFeeCents ?? dropshipPricing.shippingFeeCents ?? 0),
        totalPurchaseYuan:
          (Math.round(dropshipPricing.unitPriceCents) + (shippingFeeCents ?? dropshipPricing.shippingFeeCents ?? 0)) / 100,
      }
    : null;
  const { supplier, location, verified, tags, serviceTags } = extractSupplierAndLocation({
    woscModel,
    mmgaPayloads,
    initData,
    dom,
  });
  const { shipHours, collectionRate24h, collectionRate48h, demand } = extractMetrics({
    woscModel,
    mmgaPayloads,
    tags,
  });

  const companyNames = new Set(
    [supplier?.name, dom?.company, initData?.companyName]
      .filter((s) => typeof s === 'string' && s.trim())
      .map((s) => s.trim()),
  );
  const domTitleRaw = typeof dom?.title === 'string' ? dom.title.trim() : '';
  const safeDomTitle = domTitleRaw && !companyNames.has(domTitleRaw) ? domTitleRaw : '';
  const docTitleRaw = String(dom?.documentTitle || '')
    .replace(/\s*[-–—]\s*阿里巴巴\s*$/, '')
    .trim();
  const safeDocTitle = docTitleRaw && !companyNames.has(docTitleRaw) ? docTitleRaw : '';
  const mmgaTitle = mmgaPayloads.find((m) => typeof m?.currentOffer?.title === 'string')?.currentOffer?.title;
  const title =
    (typeof initData?.productTitle === 'string' && initData.productTitle.trim()) ||
    (typeof initData?.subject === 'string' && initData.subject.trim()) ||
    (typeof initData?.title === 'string' && initData.title.trim()) ||
    (typeof mmgaTitle === 'string' && mmgaTitle.trim()) ||
    safeDomTitle ||
    safeDocTitle ||
    domTitleRaw;

  return {
    offerId: id,
    url: offerUrl,
    title,
    price,
    ...(normalizedDropship ? { dropshipPrice: normalizedDropship, purchasePriceCents: normalizedDropship.totalPurchaseCents } : {}),
    priceTiers,
    mainImages: media.mainImages,
    detailImages: media.detailImages,
    description: media.description,
    videoUrl: media.videoUrl,
    moq,
    freight,
    shippingFeeCents,
    location,
    supplier,
    verified,
    tags,
    serviceTags,
    demand,
    shipHours,
    collectionRate24h,
    collectionRate48h,
    onePieceFreePostage,
    sku,
    skus,
  };
}
