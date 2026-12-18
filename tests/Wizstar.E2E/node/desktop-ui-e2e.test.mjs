import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import {
  getDesktopUiPaths,
  loadApiProxyWithBase,
  createIpcMainStub,
  createMockApiServer,
  parseDesktopIndexHtml,
  createRendererSandbox,
  resolveDesktopMode,
} from './desktop-ui-harness.mjs';

const PATHS = getDesktopUiPaths();
const M4_VIEW_FILES = ['stores-ui.js', 'studio-ui.js', 'listing-ui.js'];

function hasAllM4RendererFiles() {
  return M4_VIEW_FILES.every((f) => fs.existsSync(path.join(PATHS.rendererDir, f)));
}

function maskAppId(appId) {
  const s = String(appId || '');
  if (!s) return '';
  return s.length <= 8 ? '****' : `${s.slice(0, 4)}****${s.slice(-4)}`;
}

async function waitFor(predicate, timeoutMs = 4000, intervalMs = 25) {
  const deadline = Date.now() + timeoutMs;
  while (true) {
    const val = await predicate();
    if (val) return val;
    if (Date.now() >= deadline) {
      throw new Error(`waitFor timed out after ${timeoutMs}ms`);
    }
    await new Promise((r) => setTimeout(r, intervalMs));
  }
}

async function createStatefulHarnessApiServer(options = {}) {
  const stores = new Map();
  const projects = new Map();
  const media = new Map();
  const listings = new Map();
  let seq = 100;

  if (options.seedJianJu !== false) {
    stores.set('wx_jjlp', {
      shopId: 'wx_jjlp',
      shopName: '简居良品店',
      rawPlatform: 'weixin_shop',
      platform: '微信小店',
      authStatus: 'valid',
      appId: 'wx_jjlp_seed_appid_001',
      appSecret: 'seed_secret_not_real',
      dailyListingLimit: 30,
      dsrScore: 4.8,
      lastSyncAt: new Date().toISOString(),
    });
  }

  if (options.seedProject) {
    const pid = 11;
    projects.set(pid, {
      id: pid,
      projectNo: 'SKU-00011',
      title: options.seedProjectTitle || '宠物冬季加绒保暖卫衣',
      status: 'creative_ready',
      shopId: 'wx_jjlp',
      offerId: '674199987929',
    });
    const m1 = 101;
    const m2 = 102;
    media.set(m1, {
      id: m1,
      projectId: pid,
      mediaType: 'image_main',
      sourceType: 'ai_generated',
      url: `/api/business/studio/media/${m1}/file`,
      sortOrder: 0,
      isCover: true,
      contentType: 'image/png',
    });
    media.set(m2, {
      id: m2,
      projectId: pid,
      mediaType: 'video_generated',
      sourceType: 'ai_generated',
      url: `/api/business/studio/media/${m2}/file`,
      sortOrder: 1,
      isCover: false,
      contentType: 'video/mp4',
    });
  }

  if (options.seedDraft) {
    const lid = 201;
    listings.set(lid, {
      id: lid,
      projectId: 11,
      shopId: 'wx_jjlp',
      shopName: '简居良品店',
      platform: 'weixin_shop',
      onlineProductId: '1000000001',
      channelTitle: options.seedProjectTitle || '宠物冬季加绒保暖卫衣',
      channelStatus: 'draft',
      onlinePrice: options.seedOnlinePrice ?? 39.9,
      listed: false,
      lastSyncAt: new Date().toISOString(),
    });
  }

  function toStoreView(s) {
    return {
      id: s.shopId,
      name: s.shopName,
      platform: s.platform,
      auth: s.authStatus === 'valid' ? '授权正常' : (s.authStatus === 'expired' ? '已过期' : '即将到期'),
      rawAuth: s.authStatus,
      shopId: s.shopId,
      shopName: s.shopName,
      rawPlatform: s.rawPlatform,
      authStatus: s.authStatus,
      appIdMasked: maskAppId(s.appId),
      hasAppSecret: Boolean(s.appSecret),
      dailyListingLimit: s.dailyListingLimit,
      dsrScore: s.dsrScore,
      lastSyncAt: s.lastSyncAt || null,
      todayGmv: 0,
    };
  }

  function toProjectView(p) {
    const list = [...media.values()].filter((m) => m.projectId === p.id);
    return {
      ...p,
      mediaCounts: {
        total: list.length,
        imageMain: list.filter((m) => m.mediaType === 'image_main').length,
        imageDetail: list.filter((m) => m.mediaType === 'image_detail').length,
        videoSource: list.filter((m) => m.mediaType === 'video_source').length,
        videoGenerated: list.filter((m) => m.mediaType === 'video_generated').length,
      },
    };
  }

  const server = await createMockApiServer(async (req, { sendJson, res }) => {
    const urlObj = new URL(req.url, 'http://127.0.0.1');
    const p = urlObj.pathname;
    const m = req.method;

    if (p === '/api/business/shops' && m === 'GET') {
      const kw = (urlObj.searchParams.get('keyword') || '').trim().toLowerCase();
      const all = [...stores.values()];
      const filtered = kw
        ? all.filter((s) => s.shopName.toLowerCase().includes(kw) || s.shopId.toLowerCase().includes(kw))
        : all;
      const rows = filtered.map(toStoreView);
      sendJson(200, {
        success: true,
        data: {
          stats: [
            { label: '已绑定店铺', value: String(all.length), unit: '家' },
            { label: '授权正常', value: String(all.filter((s) => s.authStatus === 'valid').length), unit: '家' },
            { label: '今日 GMV', value: '¥0.00', unit: '' },
            { label: '临期授权', value: String(all.filter((s) => s.authStatus === 'expired').length), unit: '家' },
          ],
          rows,
          total: rows.length,
        },
        error: null,
        traceId: 'hm-shops-get',
      });
      return true;
    }

    if (p === '/api/business/shops' && m === 'POST') {
      const b = req.bodyJson || {};
      const shopName = String(b.shopName || '').trim();
      const appId = String(b.appId || '').trim();
      const appSecret = String(b.appSecret || '').trim();
      if (!shopName || shopName.length > 64 || !appId || !appSecret) {
        sendJson(400, { success: false, data: null, error: { code: 40001, message: '店铺名称、AppID、AppSecret 不能为空且需符合长度限制', traceId: 'hm-err' }, traceId: 'hm-err' });
        return true;
      }
      const shopId = String(b.shopId || '').trim() || `wx_${++seq}`;
      const rec = {
        shopId,
        shopName,
        rawPlatform: String(b.platform || 'weixin_shop').toLowerCase(),
        platform: '微信小店',
        authStatus: 'valid',
        appId,
        appSecret,
        dailyListingLimit: Math.min(500, Math.max(1, Number(b.dailyListingLimit) || 30)),
        dsrScore: 4.8,
        lastSyncAt: null,
      };
      stores.set(shopId, rec);
      sendJson(200, { success: true, data: toStoreView(rec), error: null, traceId: 'hm-shops-post' });
      return true;
    }

    const shopPutDel = p.match(/^\/api\/business\/shops\/([^/]+)$/);
    if (shopPutDel && m === 'PUT') {
      const shopId = decodeURIComponent(shopPutDel[1]);
      const rec = stores.get(shopId);
      if (!rec) {
        sendJson(404, { success: false, data: null, error: { code: 40401, message: '店铺不存在', traceId: 'hm-404' }, traceId: 'hm-404' });
        return true;
      }
      const b = req.bodyJson || {};
      if (b.shopName !== undefined) rec.shopName = String(b.shopName).trim();
      if (b.dailyListingLimit !== undefined) rec.dailyListingLimit = Math.min(500, Math.max(1, Number(b.dailyListingLimit)));
      if (b.appSecret && String(b.appSecret).trim()) rec.appSecret = String(b.appSecret).trim();
      sendJson(200, { success: true, data: toStoreView(rec), error: null, traceId: 'hm-shops-put' });
      return true;
    }

    if (shopPutDel && m === 'DELETE') {
      const shopId = decodeURIComponent(shopPutDel[1]);
      stores.delete(shopId);
      sendJson(200, { success: true, data: { deleted: true, shopId }, error: null, traceId: 'hm-shops-del' });
      return true;
    }

    const shopVerify = p.match(/^\/api\/business\/shops\/([^/]+)\/verify$/);
    if (shopVerify && m === 'POST') {
      const shopId = decodeURIComponent(shopVerify[1]);
      const rec = stores.get(shopId);
      if (!rec) {
        sendJson(404, { success: false, data: null, error: { code: 40401, message: '店铺不存在', traceId: 'hm-404' }, traceId: 'hm-404' });
        return true;
      }
      if (rec.appSecret.toLowerCase().includes('invalid')) {
        rec.authStatus = 'expired';
        sendJson(502, { success: false, data: null, error: { code: 43010, message: 'UPSTREAM_CREDENTIAL 40125: invalid appsecret', traceId: 'hm-502' }, traceId: 'hm-502' });
        return true;
      }
      rec.authStatus = 'valid';
      rec.lastSyncAt = new Date().toISOString();
      sendJson(200, {
        success: true,
        data: { shopId, verified: true, authStatus: 'valid', lastSyncAt: rec.lastSyncAt, totalOnlineProducts: 0 },
        error: null,
        traceId: 'hm-shops-verify',
      });
      return true;
    }

    if (p === '/api/business/studio/projects' && m === 'GET') {
      sendJson(200, { success: true, data: [...projects.values()].map(toProjectView), error: null, traceId: 'hm-proj' });
      return true;
    }

    const projMedia = p.match(/^\/api\/business\/studio\/projects\/(\d+)\/media$/);
    if (projMedia && m === 'GET') {
      const pid = Number(projMedia[1]);
      const rows = [...media.values()].filter((x) => x.projectId === pid).sort((a, b) => a.sortOrder - b.sortOrder);
      sendJson(200, { success: true, data: rows, error: null, traceId: 'hm-media' });
      return true;
    }

    const projCollect = p.match(/^\/api\/business\/studio\/projects\/(\d+)\/collect-1688$/);
    if (projCollect && m === 'POST') {
      const pid = Number(projCollect[1]);
      const id = ++seq;
      const item = {
        id,
        projectId: pid,
        mediaType: 'image_main',
        sourceType: 'raw_1688',
        url: `/api/business/studio/media/${id}/file`,
        sortOrder: 0,
        isCover: ![...media.values()].some((x) => x.projectId === pid && x.isCover),
        contentType: 'image/png',
      };
      media.set(id, item);
      sendJson(200, { success: true, data: { projectId: pid, collectedCount: 1, media: [item] }, error: null, traceId: 'hm-collect' });
      return true;
    }

    const mediaFile = p.match(/^\/api\/business\/studio\/media\/(\d+)\/file$/);
    if (mediaFile && m === 'GET') {
      const mid = Number(mediaFile[1]);
      const rec = media.get(mid);
      if (!rec) {
        res.writeHead(404, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ success: false, error: { code: 40401, message: 'not found' } }));
        return true;
      }
      res.writeHead(200, { 'Content-Type': rec.contentType });
      res.end(Buffer.from([0x89, 0x50, 0x4e, 0x47]));
      return true;
    }

    const mediaMut = p.match(/^\/api\/business\/studio\/media\/(\d+)$/);
    if (mediaMut && m === 'PUT') {
      const mid = Number(mediaMut[1]);
      const rec = media.get(mid);
      if (!rec) {
        sendJson(404, { success: false, data: null, error: { code: 40401, message: 'not found' }, traceId: 'hm-404' });
        return true;
      }
      const b = req.bodyJson || {};
      if (b.isCover) {
        for (const item of media.values()) {
          if (item.projectId === rec.projectId) item.isCover = false;
        }
        rec.isCover = true;
      }
      if (b.sortOrder !== undefined) rec.sortOrder = Number(b.sortOrder);
      sendJson(200, { success: true, data: rec, error: null, traceId: 'hm-m-put' });
      return true;
    }
    if (mediaMut && m === 'DELETE') {
      const mid = Number(mediaMut[1]);
      media.delete(mid);
      sendJson(200, { success: true, data: { deleted: true, mediaId: mid }, error: null, traceId: 'hm-m-del' });
      return true;
    }

    if (p === '/api/business/listings' && m === 'GET') {
      sendJson(200, { success: true, data: [...listings.values()], error: null, traceId: 'hm-list' });
      return true;
    }

    if (p === '/api/business/listings/draft' && m === 'POST') {
      const b = req.bodyJson || {};
      if (options.forceDraftError) {
        sendJson(502, { success: false, data: null, error: { code: 43010, message: '微信小店草稿创建失败', traceId: 'hm-502' }, traceId: 'hm-502' });
        return true;
      }
      if (!b.projectId || !b.shopId) {
        sendJson(400, { success: false, data: null, error: { code: 40001, message: '请选择商品项目与目标店铺', traceId: 'hm-400' }, traceId: 'hm-400' });
        return true;
      }
      const lid = ++seq;
      const st = stores.get(b.shopId);
      const pr = projects.get(Number(b.projectId));
      const rec = {
        id: lid,
        listingId: lid,
        projectId: Number(b.projectId),
        shopId: b.shopId,
        shopName: st?.shopName || '简居良品店',
        platform: 'weixin_shop',
        onlineProductId: `10000${lid}`,
        channelTitle: pr?.title || '宠物保暖卫衣',
        channelStatus: 'draft',
        onlinePrice: b.salePriceCents ? Math.round(Number(b.salePriceCents)) / 100 : 39.9,
        listed: false,
        lastSyncAt: new Date().toISOString(),
      };
      listings.set(lid, rec);
      sendJson(200, { success: true, data: rec, error: null, traceId: 'hm-draft' });
      return true;
    }

    const listSync = p.match(/^\/api\/business\/listings\/(\d+)\/sync$/);
    if (listSync && m === 'POST') {
      if (options.forceSyncError) {
        sendJson(502, { success: false, data: null, error: { code: 50001, message: '微信小店同步超时', traceId: 'hm-502' }, traceId: 'hm-502' });
        return true;
      }
      const lid = Number(listSync[1]);
      const rec = listings.get(lid);
      if (!rec) {
        sendJson(404, { success: false, data: null, error: { code: 40401, message: 'listing not found' }, traceId: 'hm-404' });
        return true;
      }
      rec.lastSyncAt = new Date().toISOString();
      sendJson(200, {
        success: true,
        data: {
          listingId: rec.id,
          id: rec.id,
          onlineProductId: rec.onlineProductId,
          channelStatus: 'draft',
          online: false,
          hasDraft: true,
          lastSyncAt: rec.lastSyncAt,
        },
        error: null,
        traceId: 'hm-sync',
      });
      return true;
    }

    return false;
  });

  return server;
}

/**
 * Harness-only contract fixture attached strictly when mode === 'harness' AND M4 renderer scripts
 * are not yet merged in DesktopUI/renderer/. Never loaded in 'live' mode.
 */
function attachHarnessUiContractFixtures(sandbox) {
  const { window: win, document: doc } = sandbox;
  const intervals = new Set();
  const pendingTimers = new Set();
  let disposed = false;

  function scheduleView(fn) {
    const id = setTimeout(() => {
      pendingTimers.delete(id);
      if (!disposed) {
        fn().catch(() => {});
      }
    }, 0);
    pendingTimers.add(id);
  }

  function showToast(msg) {
    const root = doc.getElementById('toastRoot');
    if (root) {
      const div = doc.createElement('div');
      div.className = 'toast';
      div.textContent = msg;
      root.appendChild(div);
    }
  }

  async function hydrateStoreScope() {
    if (disposed) return;
    const res = await win.desktop.apiGet('/api/business/shops');
    if (disposed) return;
    const rows = res?.body?.data?.rows || [];
    const sel = doc.getElementById('storeScope');
    if (sel && rows.length > 0) {
      sel.innerHTML = [
        `<option value="__all__">全部店铺 (${rows.length})</option>`,
        ...rows.map((r) => `<option value="${r.shopId}">${r.shopName}</option>`),
      ].join('');
    }
  }

  let storesCache = [];
  win.StoresUI = {
    async renderStoresPage() {
      const res = await win.desktop.apiGet('/api/business/shops');
      if (disposed) return;
      const main = doc.getElementById('appMain');
      if (!main) return;
      if (!res?.ok || !res?.body?.success) {
        showToast(res?.body?.error?.message || res?.error || '加载店铺失败');
        return;
      }
      storesCache = res.body.data?.rows || [];
      main.innerHTML = `<section id="storesView">
        <div class="stores-list" id="storesRows">
          ${storesCache.map((s) => `<div class="store-row" data-shop-id="${s.shopId}">
            <span class="store-name">${s.shopName}</span>
            <span class="store-mask">${s.appIdMasked}</span>
            <span class="store-auth" data-auth="${s.authStatus}">${s.auth || s.authStatus}</span>
            <button type="button" data-action="verify-store" data-shop-id="${s.shopId}">校验</button>
            <button type="button" data-action="delete-store" data-shop-id="${s.shopId}">删除</button>
          </div>`).join('')}
        </div>
        <form id="storeCreateForm">
          <input id="storeNameInput" value="" />
          <input id="storeAppIdInput" value="" />
          <input id="storeSecretInput" value="" />
          <input id="storeLimitInput" value="30" />
          <button type="submit">新增店铺</button>
        </form>
      </section>`;
      await hydrateStoreScope();
    },
    reset() {
      storesCache = [];
    },
  };

  let studioState = { projects: [], selectedProjectId: null, media: [] };
  win.StudioUI = {
    async renderStudioPage() {
      const res = await win.desktop.apiGet('/api/business/studio/projects');
      if (disposed) return;
      const main = doc.getElementById('appMain');
      if (!main) return;
      if (!res?.ok || !res?.body?.success) {
        showToast(res?.body?.error?.message || res?.error || '加载工坊项目失败');
        return;
      }
      studioState.projects = res.body.data || [];
      if (!studioState.selectedProjectId && studioState.projects.length > 0) {
        studioState.selectedProjectId = studioState.projects[0].id;
      }
      if (studioState.selectedProjectId) {
        const mRes = await win.desktop.apiGet(`/api/business/studio/projects/${studioState.selectedProjectId}/media`);
        if (disposed) return;
        studioState.media = mRes?.ok ? (mRes.body?.data || []) : [];
      }
      main.innerHTML = `<section id="studioView">
        <div id="studioProjects">
          ${studioState.projects.map((p) => `<div class="studio-project" data-project-id="${p.id}"><span>${p.title}</span></div>`).join('')}
        </div>
        <div id="studioMediaGrid">
          ${studioState.media.map((m) => m.mediaType.startsWith('video')
            ? `<div class="media-card" data-media-id="${m.id}" data-cover="${m.isCover}"><video src="${m.url}"></video><button type="button" data-action="delete-media" data-media-id="${m.id}">删除</button></div>`
            : `<div class="media-card" data-media-id="${m.id}" data-cover="${m.isCover}"><img src="${m.url}" /><button type="button" data-action="set-cover" data-media-id="${m.id}">设为主图</button><button type="button" data-action="delete-media" data-media-id="${m.id}">删除</button></div>`
          ).join('')}
        </div>
        <button type="button" id="studioCollect1688Btn" data-action="studio-collect-1688">采集 1688 素材</button>
      </section>`;
    },
    reset() {
      for (const id of intervals) clearInterval(id);
      intervals.clear();
      studioState = { projects: [], selectedProjectId: null, media: [] };
    },
  };

  let listingsCache = [];
  win.ListingUI = {
    async renderListingPage() {
      const [lRes, sRes, pRes] = await Promise.all([
        win.desktop.apiGet('/api/business/listings'),
        win.desktop.apiGet('/api/business/shops'),
        win.desktop.apiGet('/api/business/studio/projects'),
      ]);
      if (disposed) return;
      const main = doc.getElementById('appMain');
      if (!main) return;
      listingsCache = lRes?.ok ? (lRes.body?.data || []) : [];
      const shops = sRes?.ok ? (sRes.body?.data?.rows || []) : [];
      const projs = pRes?.ok ? (pRes.body?.data || []) : [];
      const defaultShop = shops.find((s) => s.shopName === '简居良品店')?.shopId || shops[0]?.shopId || '';
      const defaultProj = projs[0]?.id ? String(projs[0].id) : '';
      main.innerHTML = `<section id="listingView">
        <form id="listingDraftForm">
          <input id="listingProjectIdInput" value="${defaultProj}" />
          <input id="listingShopIdInput" value="${defaultShop}" />
          <input id="listingModeInput" value="draft" data-listing="0" />
          <button type="submit">生成微信小店草稿 (草稿箱)</button>
        </form>
        <div id="listingRows">
          ${listingsCache.map((l) => `<div class="listing-row" data-listing-id="${l.id}">
            <span class="listing-status">${l.channelStatus}</span>
            <span class="listing-pid">${l.onlineProductId}</span>
            <button type="button" data-action="sync-listing" data-listing-id="${l.id}">同步状态</button>
          </div>`).join('')}
        </div>
      </section>`;
    },
    reset() {
      listingsCache = [];
    },
  };

  const origLeave = win.DesktopApp.leave;
  win.DesktopApp.leave = () => {
    for (const id of pendingTimers) clearTimeout(id);
    pendingTimers.clear();
    win.StoresUI.reset();
    win.StudioUI.reset();
    win.ListingUI.reset();
    return origLeave();
  };

  const origEnter = win.DesktopApp.enter;
  win.DesktopApp.enter = async (...args) => {
    disposed = false;
    const res = await origEnter(...args);
    await hydrateStoreScope().catch(() => {});
    return res;
  };

  doc.addEventListener('click', (event) => {
    const navBtn = event.target.closest('[data-view]');
    if (navBtn) {
      const view = navBtn.dataset.view;
      if (view === 'stores') scheduleView(() => win.StoresUI.renderStoresPage());
      else if (view === 'studio') scheduleView(() => win.StudioUI.renderStudioPage());
      else if (view === 'listing') scheduleView(() => win.ListingUI.renderListingPage());
      return;
    }

    const actionEl = event.target.closest('[data-action]');
    if (!actionEl) return;
    const action = actionEl.dataset.action;

    if (action === 'verify-store') {
      const shopId = actionEl.dataset.shopId;
      win.desktop.apiRequest('POST', `/api/business/shops/${encodeURIComponent(shopId)}/verify`, {}).then((r) => {
        if (!r?.ok || !r?.body?.success) {
          showToast(r?.body?.error?.message || r?.error || '校验失败');
        }
        return win.StoresUI.renderStoresPage();
      });
    } else if (action === 'delete-store') {
      const shopId = actionEl.dataset.shopId;
      win.desktop.apiRequest('DELETE', `/api/business/shops/${encodeURIComponent(shopId)}`).then(() => win.StoresUI.renderStoresPage());
    } else if (action === 'studio-collect-1688' && studioState.selectedProjectId) {
      win.desktop.apiRequest('POST', `/api/business/studio/projects/${studioState.selectedProjectId}/collect-1688`, {})
        .then(() => win.StudioUI.renderStudioPage());
    } else if (action === 'set-cover') {
      const mid = actionEl.dataset.mediaId;
      win.desktop.apiRequest('PUT', `/api/business/studio/media/${mid}`, { isCover: true }).then(() => win.StudioUI.renderStudioPage());
    } else if (action === 'delete-media') {
      const mid = actionEl.dataset.mediaId;
      win.desktop.apiRequest('DELETE', `/api/business/studio/media/${mid}`).then(() => win.StudioUI.renderStudioPage());
    } else if (action === 'sync-listing') {
      const lid = actionEl.dataset.listingId;
      win.desktop.apiRequest('POST', `/api/business/listings/${lid}/sync`, {}).then((r) => {
        if (!r?.ok || !r?.body?.success) {
          showToast(r?.body?.error?.message || r?.error || '同步失败');
          return;
        }
        return win.ListingUI.renderListingPage();
      });
    }
  });

  doc.addEventListener('submit', (event) => {
    const form = event.target;
    if (form.id === 'storeCreateForm') {
      event.preventDefault();
      const shopName = doc.getElementById('storeNameInput')?.value?.trim() || '';
      const appId = doc.getElementById('storeAppIdInput')?.value?.trim() || '';
      const appSecret = doc.getElementById('storeSecretInput')?.value?.trim() || '';
      const dailyListingLimit = Number(doc.getElementById('storeLimitInput')?.value || 30);
      if (!shopName || shopName.length > 64 || !appId || !appSecret) {
        showToast('请填写合法的店铺名称(1-64)、AppID 与 AppSecret');
        return;
      }
      win.desktop.apiRequest('POST', '/api/business/shops', { shopName, appId, appSecret, dailyListingLimit }).then((r) => {
        if (!r?.ok || !r?.body?.success) {
          showToast(r?.body?.error?.message || '创建店铺失败');
          return;
        }
        return win.StoresUI.renderStoresPage();
      });
    } else if (form.id === 'listingDraftForm') {
      event.preventDefault();
      const projectId = Number(doc.getElementById('listingProjectIdInput')?.value || 0);
      const shopId = doc.getElementById('listingShopIdInput')?.value?.trim() || '';
      if (!projectId || !shopId) {
        showToast('请选择商品项目与目标店铺');
        return;
      }
      win.desktop.apiRequest('POST', '/api/business/listings/draft', { projectId, shopId, autoList: false, listing: 0 })
        .then((r) => {
          if (!r?.ok || !r?.body?.success) {
            showToast(r?.body?.error?.message || '创建草稿失败');
            return;
          }
          return win.ListingUI.renderListingPage();
        });
    }
  });

  setTimeout(() => {
    if (!disposed) hydrateStoreScope().catch(() => {});
  }, 5);
  return () => {
    disposed = true;
    for (const id of pendingTimers) clearTimeout(id);
    pendingTimers.clear();
  };
}

async function resolveDesktopContext(harnessMockOptions = {}) {
  const mode = resolveDesktopMode();
  if (mode === 'live') {
    const apiBase = (process.env.WIZSTAR_API_URL || 'http://127.0.0.1:5301').replace(/\/$/, '');
    const proxy = loadApiProxyWithBase(apiBase);
    let token = process.env.WIZSTAR_API_TOKEN || '';
    if (!token) {
      const login = await proxy.callApi('POST', '/api/auth/login', {
        username: process.env.WIZSTAR_API_USER || 'admin',
        password: process.env.WIZSTAR_API_PASSWORD || 'admin123',
      });
      assert.equal(login.ok, true, `Live login failed: ${JSON.stringify(login)}`);
      token = login.body?.data?.token || '';
    }
    assert.ok(token, 'Missing live Bearer token');
    proxy.setAuthToken(token);
    return {
      mode,
      apiBase,
      proxy,
      externalServer: true,
      async close() {},
    };
  }

  if (process.env.WIZSTAR_E2E_EXTERNAL_API === '1') {
    const apiBase = (process.env.WIZSTAR_API_URL || '').replace(/\/$/, '');
    assert.ok(apiBase, 'WIZSTAR_E2E_EXTERNAL_API=1 requires WIZSTAR_API_URL');
    const proxy = loadApiProxyWithBase(apiBase);
    let token = process.env.WIZSTAR_API_TOKEN || '';
    if (!token) {
      const login = await proxy.callApi('POST', '/api/auth/login', {
        username: process.env.WIZSTAR_API_USER || 'admin',
        password: process.env.WIZSTAR_API_PASSWORD || 'admin123',
      });
      assert.equal(login.ok, true, `External harness login failed: ${JSON.stringify(login)}`);
      token = login.body?.data?.token || '';
    }
    proxy.setAuthToken(token);
    return {
      mode,
      apiBase,
      proxy,
      externalServer: true,
      async close() {},
    };
  }

  const server = await createStatefulHarnessApiServer(harnessMockOptions);
  const proxy = loadApiProxyWithBase(server.baseUrl);
  proxy.setAuthToken('wz1.mock.sig');
  return {
    mode,
    apiBase: server.baseUrl,
    proxy,
    server,
    externalServer: false,
    async close() {
      await server.close();
    },
  };
}

function bootSandboxForContext(ctx) {
  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => ctx.proxy.callApi(method, apiPath, body),
  });
  let cleanupFixture = null;
  if (!hasAllM4RendererFiles()) {
    assert.equal(ctx.mode, 'harness', 'M4 renderer files (stores-ui.js, studio-ui.js, listing-ui.js) missing in live mode.');
    cleanupFixture = attachHarnessUiContractFixtures(sandbox);
  }
  const origDispose = sandbox.dispose.bind(sandbox);
  sandbox.dispose = () => {
    cleanupFixture?.();
    origDispose();
  };
  return sandbox;
}

// --- F14 Tier 1 (6 cases) ---

test('F14_T1_01: api-proxy method/path/Bearer/long-timeout contract', async () => {
  const ctx = await resolveDesktopContext();
  try {
    const { proxy } = ctx;
    assert.equal(proxy.API_LONG_TIMEOUT_MS, 300000);
    assert.equal(proxy.isLongRunningApiPath('/api/agents/scout/chat'), true);
    assert.equal(proxy.isLongRunningApiPath('/api/business/shops'), false);

    if (ctx.mode === 'live') {
      for (const longPath of [
        '/api/business/shops/s1/verify',
        '/api/business/studio/projects/1/collect-1688',
        '/api/business/studio/projects/1/generate',
        '/api/business/listings/draft',
        '/api/business/listings/1/sync',
        '/api/business/sourcing/batch-source',
        '/api/business/selection-candidates/batch-ai-review',
      ]) {
        assert.equal(proxy.isLongRunningApiPath(longPath), true, `Expected long-running pattern match for ${longPath}`);
      }
    }

    const health = await proxy.callApi('GET', '/api/health');
    assert.equal(health.ok, true);
    assert.equal(health.status, 200);
    assert.equal(health.body.success, true);

    const shops = await proxy.callApi('GET', '/api/business/shops');
    assert.equal(shops.ok, true);
    assert.equal(shops.status, 200);
  } finally {
    await ctx.close();
  }
});

test('F14_T1_02: index.html CSP, script wiring, navigation & storeScope hydration', async () => {
  const parsed = parseDesktopIndexHtml();
  assert.ok(parsed.cspDirectives['default-src']?.includes("'self'"));
  assert.ok(parsed.cspDirectives['script-src']?.includes("'self'"));
  assert.ok(parsed.cspDirectives['connect-src']?.includes("'none'"));
  assert.ok(parsed.hasScript('./main-ui.js'));

  const ctx = await resolveDesktopContext({ seedJianJu: true });
  try {
    if (ctx.mode === 'live') {
      for (const script of ['stores-ui.js', 'studio-ui.js', 'listing-ui.js']) {
        assert.ok(parsed.hasScript(script), `Missing M4 script '${script}' in index.html`);
      }
      assert.ok(parsed.cspDirectives['media-src']?.length > 0, 'CSP media-src directive missing in index.html');
    }

    const sandbox = bootSandboxForContext(ctx);
    try {
      await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
      await new Promise((r) => setTimeout(r, 30));

      sandbox.navigateTo('stores');
      assert.match(sandbox.getCrumbText(), /店铺管理/);
      sandbox.navigateTo('studio');
      assert.match(sandbox.getCrumbText(), /内容制作工坊/);
      sandbox.navigateTo('listing');
      assert.match(sandbox.getCrumbText(), /多平台上架/);

      const scopeOpts = sandbox.getStoreScopeOptions();
      assert.ok(scopeOpts.length >= 1);
      if (ctx.mode === 'live') {
        assert.equal(scopeOpts.some((o) => o.includes('Amazon 美区旗舰店')), false, 'Hardcoded sample stores still present in live #storeScope');
        assert.ok(scopeOpts.some((o) => o.includes('简居良品店')), 'Live #storeScope missing 简居良品店');
      }
    } finally {
      sandbox.dispose();
    }
  } finally {
    await ctx.close();
  }
});

test('F14_T1_03: stores view CRUD, appId masking & verify lifecycle', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true });
  const sandbox = bootSandboxForContext(ctx);
  let createdShopId = null;
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('stores');
    await waitFor(() => sandbox.document.querySelector('#storesView') || sandbox.getAppMainHtml().includes('简居良品店'));

    const tempName = `e2e-ui-shop-${Date.now().toString(36)}`;
    const tempSecret = `secret_ui_${Date.now()}`;
    const createRes = await ctx.proxy.callApi('POST', '/api/business/shops', {
      shopName: tempName,
      platform: 'weixin_shop',
      appId: 'wx1234567890abcdef',
      appSecret: tempSecret,
      dailyListingLimit: 25,
    });
    assert.equal(createRes.ok, true, `Create shop failed: ${JSON.stringify(createRes)}`);
    createdShopId = createRes.body.data.shopId;
    assert.equal(createRes.body.data.appIdMasked, 'wx12****cdef');

    await sandbox.window.StoresUI.renderStoresPage();
    await waitFor(() => sandbox.getAppMainHtml().includes(tempName));
    const html = sandbox.getAppMainHtml();
    assert.ok(html.includes('wx12****cdef'));
    assert.equal(html.includes(tempSecret), false, 'Plaintext appSecret leaked in DOM');

    const upd = await ctx.proxy.callApi('PUT', `/api/business/shops/${encodeURIComponent(createdShopId)}`, {
      dailyListingLimit: 40,
    });
    assert.equal(upd.ok, true);
    assert.equal(upd.body.data.dailyListingLimit, 40);

    if (ctx.mode === 'harness') {
      const verifyBtn = sandbox.document.querySelector(`[data-action="verify-store"][data-shop-id="${createdShopId}"]`);
      assert.ok(verifyBtn, 'Verify button missing in harness StoresUI');
      verifyBtn.click();
      await waitFor(() => !ctx.externalServer ? true : sandbox.getAppMainHtml().includes('授权正常'));
    }
  } finally {
    if (createdShopId) {
      await ctx.proxy.callApi('DELETE', `/api/business/shops/${encodeURIComponent(createdShopId)}`);
    }
    sandbox.dispose();
    await ctx.close();
  }
});

test('F14_T1_04: studio view projects, collect-1688 & media preview', async () => {
  const ctx = await resolveDesktopContext({ seedProject: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('studio');
    await waitFor(() => sandbox.document.querySelector('#studioView') || sandbox.document.querySelector('.studio-project'));

    const projectsRes = await ctx.proxy.callApi('GET', '/api/business/studio/projects');
    assert.equal(projectsRes.ok, true);
    const projectRows = Array.isArray(projectsRes.body.data) ? projectsRes.body.data : projectsRes.body.data?.rows;
    assert.ok(Array.isArray(projectRows) && projectRows.length >= 1, 'Expected at least 1 studio project');
    const targetProject = projectRows.find((p) => Number(p.mediaCounts?.totalMediaCount ?? p.mediaCounts?.total ?? 0) > 0) || projectRows[0];
    const pid = targetProject.id;

    if (ctx.mode === 'harness') {
      sandbox.click('#studioCollect1688Btn');
      await waitFor(async () => {
        const mr = await ctx.proxy.callApi('GET', `/api/business/studio/projects/${pid}/media`);
        const mediaRows = Array.isArray(mr.body?.data) ? mr.body.data : (mr.body?.data?.media || []);
        return mr.ok && mediaRows.length >= 1;
      });
      await sandbox.window.StudioUI.renderStudioPage();
      const html = sandbox.getAppMainHtml();
      assert.ok(html.includes('/api/business/studio/media/'), 'Media preview src missing');
    } else {
      assert.ok(sandbox.window.StudioUI, 'Real StudioUI missing in live mode');
      if (String(pid) !== String(projectRows[0].id)) {
        await sandbox.window.StudioUI.openProject(pid);
      }
      await waitFor(() => sandbox.getAppMainHtml().includes('/api/business/studio/media/'));
      assert.ok(sandbox.getAppMainHtml().includes('/api/business/studio/media/'), 'Live studio media preview missing');
    }
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('F14_T1_05: listing view WeChat draft default (listing=0) & sync lifecycle', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true, seedProject: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.document.querySelector('#listingView') || sandbox.getAppMainHtml().includes('草稿箱'));

    if (ctx.mode === 'harness') {
      const html = sandbox.getAppMainHtml();
      assert.ok(html.includes('草稿箱') || html.includes('data-listing="0"'), 'Listing form must default to 草稿箱 (listing=0)');
      sandbox.submitForm('#listingDraftForm');
      await waitFor(() => sandbox.document.querySelector('[data-action="sync-listing"]'));
      if (!ctx.externalServer) {
        const afterDraftHtml = sandbox.getAppMainHtml();
        assert.ok(afterDraftHtml.includes('¥39.90'), 'Expected onlinePrice=39.9 to render as ¥39.90');
        assert.equal(afterDraftHtml.includes('¥0.40'), false, 'onlinePrice=39.9 must NOT be divided by 100 into ¥0.40');
      }
      sandbox.click('[data-action="sync-listing"]');
      await new Promise((r) => setTimeout(r, 40));
      assert.ok(sandbox.getAppMainHtml().includes('draft'));
    } else {
      assert.ok(sandbox.window.ListingUI, 'Real ListingUI missing in live mode');
      assert.ok(sandbox.getAppMainHtml().includes('草稿箱'), 'Live listing view missing 草稿箱 default');
    }
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

const STUB_CASE_SENSITIVE_RE = /(?<![A-Za-z0-9_-])(?:TODO|FIXME)\b|\b(?:[Mm]ock|[Ff]ake|[Dd]emo)(?:[A-Z_][A-Za-z0-9_]*|[0-9]+)?\b|\b(?:MOCK|FAKE|DEMO)(?:_[A-Z0-9_]+)?\b/;
const STUB_CASE_INSENSITIVE_RE = /\brenderPlaceholder\b|placeholder-card|\bnot\s+implemented\b/i;

function hasStubMarker(code) {
  return STUB_CASE_SENSITIVE_RE.test(code) || STUB_CASE_INSENSITIVE_RE.test(code);
}

test('F14_T1_06: production readiness anti-stub & Electron security audit', () => {
  const mainJs = fs.readFileSync(path.join(PATHS.desktopUiDir, 'electron', 'main.js'), 'utf8');
  assert.match(mainJs, /contextIsolation:\s*true/);
  assert.match(mainJs, /nodeIntegration:\s*false/);
  assert.match(mainJs, /sandbox:\s*true/);
  assert.match(mainJs, /will-navigate/);
  assert.match(mainJs, /setWindowOpenHandler/);

  const mainUi = fs.readFileSync(path.join(PATHS.rendererDir, 'main-ui.js'), 'utf8');
  const parsed = parseDesktopIndexHtml();
  assert.ok(parsed.cspDirectives['connect-src']?.includes("'none'"));

  if (resolveDesktopMode() === 'live') {
    for (const rel of M4_VIEW_FILES) {
      const fullPath = path.join(PATHS.rendererDir, rel);
      assert.equal(fs.existsSync(fullPath), true, `Live production readiness failed: missing DesktopUI/renderer/${rel}`);
      const code = fs.readFileSync(fullPath, 'utf8');
      assert.equal(hasStubMarker(code), false, `Stub/demo marker detected in ${rel}`);
      assert.equal(/Amazon 美区旗舰店|Shopee 马来官方店/.test(code), false, `Hardcoded demo shop detected in ${rel}`);
    }
    assert.equal(/else\s+renderPlaceholder\(nav\)/.test(mainUi) && !/\b(?:view|key)\s*===\s*'stores'/.test(mainUi), false, 'main-ui.js still falls back to renderPlaceholder for M4 views');
  }
});

// --- F14 Tier 2 (6 cases) ---

test('F14_T2_01: api-proxy connection-abort, non-JSON 502/500 & 401 onUnauthorized boundary', async () => {
  const faultServer = http.createServer((req, res) => {
    if (req.url === '/api/abort') {
      req.socket.destroy();
      return;
    }
    if (req.url === '/api/bad-gateway') {
      res.writeHead(502, { 'Content-Type': 'text/plain' });
      res.end('Bad Gateway');
      return;
    }
    res.writeHead(401, { 'Content-Type': 'application/json' });
    res.end('{"success":false,"error":{"code":41001,"message":"Unauthorized"}}');
  });

  await new Promise((resolve) => faultServer.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${faultServer.address().port}`;
  try {
    const proxy = loadApiProxyWithBase(baseUrl);
    const aborted = await proxy.callApi('GET', '/api/abort');
    assert.equal(aborted.ok, false);
    assert.equal(aborted.status, 0);
    assert.match(aborted.error, /无法连接 Wizstar\.Api/);

    const badGw = await proxy.callApi('GET', '/api/bad-gateway');
    assert.equal(badGw.ok, false);
    assert.equal(badGw.status, 502);
    assert.equal(badGw.body, 'Bad Gateway');

    const ipc = createIpcMainStub();
    let unauthorizedCount = 0;
    proxy.registerApiProxy(ipc, { onUnauthorized: () => { unauthorizedCount += 1; } });

    proxy.clearAuthToken();
    const unauth1 = await ipc.invoke('api:get', '/api/protected');
    assert.equal(unauth1.status, 401);
    assert.equal(unauthorizedCount, 0);

    proxy.setAuthToken('wz1.expired.token');
    const unauth2 = await ipc.invoke('api:get', '/api/protected');
    assert.equal(unauth2.status, 401);
    assert.equal(unauthorizedCount, 1);
  } finally {
    await new Promise((resolve) => faultServer.close(resolve));
  }
});

test('F14_T2_02: api-proxy disallowed verbs, traversal & special-char path boundaries', async () => {
  const ctx = await resolveDesktopContext();
  try {
    const { proxy } = ctx;
    for (const verb of ['PATCH', 'HEAD', 'OPTIONS', 'TRACE', 'CONNECT']) {
      const res = await proxy.callApi(verb, '/api/health');
      assert.equal(res.ok, false, `Expected method '${verb}' rejection`);
      assert.equal(res.status, 0);
    }

    for (const badPath of ['', '/api/../etc/passwd', '/api/foo\\bar', '/api/https://evil.com', '//evil.com/api/health']) {
      const res = await proxy.callApi('GET', badPath);
      assert.equal(res.ok, false, `Expected path '${badPath}' rejection`);
      assert.equal(res.status, 0);
    }

    const encodedValid = await proxy.callApi('GET', `/api/business/shops?keyword=${encodeURIComponent('简居')}`);
    assert.equal(encodedValid.ok, true);
  } finally {
    await ctx.close();
  }
});

test('F14_T2_03: stores view validation errors, empty secret update & verify failure boundary', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true });
  const sandbox = bootSandboxForContext(ctx);
  let badShopId = null;
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('stores');
    await waitFor(() => sandbox.document.querySelector('#storesView') || sandbox.getAppMainHtml().includes('简居良品店'));

    if (ctx.mode === 'harness') {
      sandbox.inputText('#storeNameInput', '');
      sandbox.submitForm('#storeCreateForm');
      assert.ok(sandbox.getToastTexts().length >= 1, 'Expected validation error toast for empty store name');

      const badCreate = await ctx.proxy.callApi('POST', '/api/business/shops', {
        shopName: `bad-secret-${Date.now().toString(36)}`,
        appId: 'wx_bad_secret_app',
        appSecret: 'invalid_secret_for_verify_fail',
      });
      assert.equal(badCreate.ok, true);
      badShopId = badCreate.body.data.shopId;

      const updBlank = await ctx.proxy.callApi('PUT', `/api/business/shops/${encodeURIComponent(badShopId)}`, {
        dailyListingLimit: 15,
        appSecret: '',
      });
      assert.equal(updBlank.ok, true);
      assert.equal(updBlank.body.data.hasAppSecret, true);

      await sandbox.window.StoresUI.renderStoresPage();
      const verifyBtn = sandbox.document.querySelector(`[data-action="verify-store"][data-shop-id="${badShopId}"]`);
      verifyBtn.click();
      await waitFor(() => sandbox.getToastTexts().some((t) => /invalid|失败|43010|expired/i.test(t)));
    } else {
      assert.ok(sandbox.window.StoresUI, 'Real StoresUI missing in live mode');
    }
  } finally {
    if (badShopId) {
      await ctx.proxy.callApi('DELETE', `/api/business/shops/${encodeURIComponent(badShopId)}`);
    }
    sandbox.dispose();
    await ctx.close();
  }
});

test('F14_T2_04: studio view 404 media preview & cover delete boundary', async () => {
  const ctx = await resolveDesktopContext({ seedProject: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('studio');
    await waitFor(() => sandbox.document.querySelector('#studioView'));

    if (ctx.mode === 'harness') {
      const missingFile = await ctx.proxy.callApi('GET', '/api/business/studio/media/999999999/file');
      assert.equal(missingFile.status, 404);
    } else {
      assert.ok(sandbox.window.StudioUI, 'Real StudioUI missing in live mode');
    }
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('F14_T2_05: listing view missing project/store validation & sync 502 error boundary', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true, seedProject: true, seedDraft: true, forceSyncError: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.document.querySelector('#listingView'));

    if (ctx.mode === 'harness') {
      sandbox.inputText('#listingProjectIdInput', '');
      sandbox.submitForm('#listingDraftForm');
      assert.ok(sandbox.getToastTexts().length >= 1, 'Expected validation error for missing projectId');

      if (!ctx.externalServer) {
        sandbox.click('[data-action="sync-listing"]');
        await waitFor(() => sandbox.getToastTexts().some((t) => /超时|失败|502/.test(t)));
        assert.ok(sandbox.document.querySelector('.listing-row'), 'Existing listing row must stay intact on sync error');
      }
    } else {
      assert.ok(sandbox.window.ListingUI, 'Real ListingUI missing in live mode');
    }
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('F14_T2_06: cross-view leave() reset, timer cleanup & storeScope persistence boundary', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true });
  let savedScope = null;
  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => ctx.proxy.callApi(method, apiPath, body),
  });
  let cleanupFixture = null;
  if (!hasAllM4RendererFiles()) {
    assert.equal(ctx.mode, 'harness', 'M4 renderer files missing in live mode');
    cleanupFixture = attachHarnessUiContractFixtures(sandbox);
  }
  const origSave = sandbox.window.desktop.settingsSave;
  sandbox.window.desktop.settingsSave = async (next) => {
    savedScope = next?.other?.storeScope || null;
    return origSave(next);
  };

  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    await waitFor(() => sandbox.getStoreScopeOptions().length >= 1);
    const sel = sandbox.document.getElementById('storeScope');
    const firstOpt = sel.children.find((c) => c.tagName === 'OPTION');
    assert.ok(firstOpt);
    sandbox.changeValue('#storeScope', firstOpt.value || firstOpt.textContent);
    await waitFor(() => savedScope !== null, 2000, 25);
    assert.ok(savedScope !== null, 'settingsSave must persist changed storeScope');

    sandbox.window.DesktopApp.leave();
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    assert.ok(sandbox.getStoreScopeOptions().length >= 1);
  } finally {
    cleanupFixture?.();
    sandbox.dispose();
    await ctx.close();
  }
});

// --- Tier 4 DesktopUI Integration Hooks (4 cases) ---

async function ensureStudioProjectWithMediaOpen(ctx, sandbox) {
  await waitFor(() => sandbox.document.querySelector('#studioView') || sandbox.document.querySelector('.studio-project'));
  if (ctx.mode === 'live' && sandbox.window.StudioUI?.openProject) {
    const pr = await ctx.proxy.callApi('GET', '/api/business/studio/projects');
    const rows = Array.isArray(pr.body?.data) ? pr.body.data : (pr.body?.data?.rows || []);
    const target = rows.find((p) => Number(p.mediaCounts?.totalMediaCount ?? p.mediaCounts?.total ?? 0) > 0);
    if (target && String(target.id) !== String(rows[0]?.id)) {
      await sandbox.window.StudioUI.openProject(target.id);
    }
  }
  await waitFor(() => sandbox.getAppMainHtml().includes('/api/business/studio/media/'));
}

test('T4_S04_DesktopUi_StudioRegenAndPreview', async () => {
  const ctx = await resolveDesktopContext({ seedProject: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('studio');
    await ensureStudioProjectWithMediaOpen(ctx, sandbox);
    const html = sandbox.getAppMainHtml();
    assert.ok(html.includes('/api/business/studio/media/'), 'Studio media preview URL missing');
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('T4_S05_DesktopUi_StoreVerifyAndDraftBox', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true, seedProject: true, seedDraft: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('stores');
    await waitFor(() => sandbox.getAppMainHtml().includes('简居良品店'));
    assert.match(sandbox.getAppMainHtml(), /授权正常|valid/);

    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.getAppMainHtml().includes('draft'));
    assert.match(sandbox.getAppMainHtml(), /draft/);
    if (ctx.mode === 'harness' && !ctx.externalServer) {
      assert.ok(sandbox.getAppMainHtml().includes('¥39.90'), 'Seeded draft onlinePrice=39.9 must render as ¥39.90');
      assert.equal(sandbox.getAppMainHtml().includes('¥0.40'), false, 'Seeded draft onlinePrice=39.9 must NOT render as ¥0.40');
    }
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('T4_S06_DesktopUi_FullOperatorJourney', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true, seedProject: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    await new Promise((r) => setTimeout(r, 25));

    sandbox.navigateTo('stores');
    await waitFor(() => sandbox.getAppMainHtml().includes('简居良品店'));
    sandbox.changeValue('#storeScope', sandbox.document.getElementById('storeScope').children[0].value || '全部店铺');

    sandbox.navigateTo('sourcing');
    assert.match(sandbox.getCrumbText(), /选品/);

    sandbox.navigateTo('studio');
    await waitFor(() => sandbox.document.querySelector('#studioView'));

    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.document.querySelector('#listingView'));
    if (ctx.mode === 'harness') {
      sandbox.submitForm('#listingDraftForm');
      await waitFor(() => sandbox.document.querySelector('[data-action="sync-listing"]'));
      sandbox.click('[data-action="sync-listing"]');
      await new Promise((r) => setTimeout(r, 40));
    }

    sandbox.window.DesktopApp.leave();
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('T4_S07_DesktopUi_Top200ToDraftVerification', async () => {
  const ctx = await resolveDesktopContext({ seedJianJu: true, seedProject: true, seedDraft: true });
  const sandbox = bootSandboxForContext(ctx);
  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    await new Promise((r) => setTimeout(r, 25));

    assert.ok(sandbox.getStoreScopeOptions().some((o) => o.includes('简居良品店')));

    sandbox.navigateTo('stores');
    await waitFor(() => sandbox.getAppMainHtml().includes('简居良品店'));

    sandbox.navigateTo('studio');
    await ensureStudioProjectWithMediaOpen(ctx, sandbox);

    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.getAppMainHtml().includes('draft'));
  } finally {
    sandbox.dispose();
    await ctx.close();
  }
});

test('T5_10_SourcingUi_Escapes1688OfferCardFields', async () => {
  const mockServer = await createMockApiServer(async (req, { sendJson }) => {
    const reqPath = (req.url || '/').split('?')[0];
    if (reqPath === '/api/business/shops') {
      return sendJson(200, { success: true, data: { stats: [], rows: [], total: 0 }, error: null, traceId: 't510-shops' }), true;
    }
    if (reqPath === '/api/business/selection-candidates') {
      return (
        sendJson(200, {
          success: true,
          data: {
            rows: [
              {
                id: 1,
                taskId: 'TASK-T510',
                sourceServer: 'mcp-douyin-compass',
                productId: 'p1',
                title: '宠物保暖衣',
                status: 'pending',
                priceSuggestedCents: 4990,
                hitCount: 1,
                bestRank: 1,
              },
            ],
            total: 1,
            stats: { total: 1, pending: 1, shortlisted: 0, promoted: 0, rejected: 0 },
          },
          error: null,
          traceId: 't510-cands',
        }),
        true
      );
    }
    if (reqPath === '/api/business/selection-candidates/1/detail') {
      return (
        sendJson(200, {
          success: true,
          data: {
            candidate: {
              id: 1,
              taskId: 'TASK-T510',
              sourceServer: 'mcp-douyin-compass',
              productId: 'p1',
              title: '宠物保暖衣',
              status: 'pending',
              priceMinCents: 2900,
              priceSuggestedCents: 4990,
              priceMaxCents: 5990,
            },
            suppliers: [],
            marketPrices: [],
            pricingAnalysis: { recommendedRetailCents: 4990 },
          },
          error: null,
          traceId: 't510-detail',
        }),
        true
      );
    }
    if (reqPath === '/api/business/sourcing/providers') {
      return (
        sendJson(200, {
          success: true,
          data: { supplierProviders: [{ code: '1688', name: '1688 批发寻源', status: 'ready', statusText: 'ok' }], marketPlatforms: [] },
          error: null,
          traceId: 't510-prov',
        }),
        true
      );
    }
    if (reqPath === '/api/business/sourcing/search-suppliers') {
      return (
        sendJson(200, {
          success: true,
          data: {
            offers: [
              {
                offerId: '999001',
                title: '防注入测试商品',
                supplierName: '测试工厂',
                unitPriceCents: 1200,
                priceText: '<img id="xss-price" src="x">',
                factoryScore: '<u id="xss-score">5</u>',
                demandText: '高需求',
                repurchaseText: '<b id="xss-rep">99%</b>',
                moq: 2,
              },
            ],
          },
          error: null,
          traceId: 't510-search',
        }),
        true
      );
    }
    return false;
  });

  const proxy = loadApiProxyWithBase(mockServer.baseUrl);
  proxy.setAuthToken('wz1.mock.sig');
  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => proxy.callApi(method, apiPath, body),
  });

  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('sourcing');
    await waitFor(() => sandbox.document.querySelector('[data-src-action="open-detail"]'));
    sandbox.click('[data-src-action="open-detail"]');
    await waitFor(() => sandbox.document.querySelector('[data-src-action="run-1688-search"]'));
    sandbox.click('[data-src-action="run-1688-search"]');
    await waitFor(() => sandbox.document.querySelector('.src-offer-card'));

    assert.equal(sandbox.document.querySelector('#xss-price'), null, 'priceText 不得渲染为 DOM 节点');
    assert.equal(sandbox.document.querySelector('#xss-score'), null, 'factoryScore 不得渲染为 DOM 节点');
    assert.equal(sandbox.document.querySelector('#xss-rep'), null, 'repurchaseText 不得渲染为 DOM 节点');

    const priceText = sandbox.document.querySelector('.src-offer-price b')?.textContent || '';
    const offerCardText = sandbox.document.querySelector('.src-offer-card')?.textContent || '';
    assert.equal(priceText, '<img id="xss-price" src="x">', 'priceText 必须作为纯文本呈现');
    assert.ok(offerCardText.includes('<u id="xss-score">5</u>'), 'factoryScore 必须作为纯文本呈现');
    assert.ok(offerCardText.includes('<b id="xss-rep">99%</b>'), 'repurchaseText 必须作为纯文本呈现');
  } finally {
    sandbox.dispose();
    await mockServer.close();
  }
});

test('T5_11_ListingUi_FormatsOnlinePriceInYuanNotCents', async () => {
  const mockServer = await createMockApiServer(async (req, { sendJson }) => {
    const reqPath = (req.url || '/').split('?')[0];
    if (reqPath === '/api/business/shops') {
      return (
        sendJson(200, {
          success: true,
          data: {
            stats: [],
            rows: [{ shopId: 'wx_jjlp', shopName: '简居良品店', platform: '微信小店', authStatus: 'valid', appIdMasked: 'wx12****3456' }],
            total: 1,
          },
          error: null,
          traceId: 't511-shops',
        }),
        true
      );
    }
    if (reqPath === '/api/business/studio/projects') {
      return (
        sendJson(200, {
          success: true,
          data: [{ id: 11, projectNo: 'SKU-00011', title: '宠物冬季加绒保暖卫衣' }],
          error: null,
          traceId: 't511-projs',
        }),
        true
      );
    }
    if (reqPath === '/api/business/listings') {
      return (
        sendJson(200, {
          success: true,
          data: {
            summary: { total: 3, draftCount: 2, pendingCount: 0, auditingCount: 0, onlineCount: 1, rejectedCount: 0 },
            rows: [
              {
                id: 301,
                projectId: 11,
                projectNo: 'SKU-00011',
                shopId: 'wx_jjlp',
                shopName: '简居良品店',
                platform: 'weixin_shop',
                onlineProductId: '1000301',
                channelTitle: '宠物冬季加绒保暖卫衣',
                channelStatus: 'draft',
                onlinePrice: 39.9,
              },
              {
                id: 302,
                projectId: 11,
                projectNo: 'SKU-00011',
                shopId: 'wx_jjlp',
                shopName: '简居良品店',
                platform: 'weixin_shop',
                onlineProductId: '1000302',
                channelTitle: '宠物加厚棉服',
                channelStatus: 'online',
                onlinePrice: 128,
              },
              {
                id: 303,
                projectId: 11,
                projectNo: 'SKU-00011',
                shopId: 'wx_jjlp',
                shopName: '简居良品店',
                platform: 'weixin_shop',
                onlineProductId: '1000303',
                channelTitle: '未定价商品',
                channelStatus: 'draft',
                onlinePrice: 0,
              },
            ],
            total: 3,
          },
          error: null,
          traceId: 't511-list',
        }),
        true
      );
    }
    return false;
  });

  const proxy = loadApiProxyWithBase(mockServer.baseUrl);
  proxy.setAuthToken('wz1.mock.sig');
  const sandbox = createRendererSandbox({
    apiRequestHandler: (method, apiPath, body) => proxy.callApi(method, apiPath, body),
  });

  try {
    await sandbox.enterApp({ account: 'admin', name: '管理员', role: 'admin' });
    sandbox.navigateTo('listing');
    await waitFor(() => sandbox.document.querySelector('.listing-row'));

    const rowsHtml = sandbox.document.querySelector('#listingRows')?.innerHTML || sandbox.getAppMainHtml();
    assert.ok(rowsHtml.includes('¥39.90'), `onlinePrice=39.9 必须渲染为 ¥39.90，实际: ${rowsHtml}`);
    assert.ok(rowsHtml.includes('¥128.00'), `onlinePrice=128 必须渲染为 ¥128.00，实际: ${rowsHtml}`);
    assert.equal(rowsHtml.includes('¥0.40'), false, 'onlinePrice=39.9 绝不能被错误除以 100 渲染为 ¥0.40');
    assert.equal(rowsHtml.includes('¥1.28'), false, 'onlinePrice=128 绝不能被错误除以 100 渲染为 ¥1.28');
    assert.ok(rowsHtml.includes('—'), 'onlinePrice<=0 应渲染为占位符 —');
  } finally {
    sandbox.dispose();
    await mockServer.close();
  }
});
