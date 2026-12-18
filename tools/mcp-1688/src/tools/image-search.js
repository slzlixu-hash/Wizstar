import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { withPage, pageState, stateError } from '../browser.js';
import { createOfferCapture } from '../capture.js';
import { T, UPLOAD_DIRS } from '../config.js';
import { ContractError, ERROR_CODES } from '../core/errors.js';
import { fetchSafeRemoteImage, MAX_IMAGE_BYTES, readSafeLocalImage } from '../security/image-guard.js';

export const UPLOAD_PAGE = 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch';

const UPLOAD_SELECTORS = [
  '#img-search-upload',
  '.image-upload-button-container',
  '[class*="image-upload"]',
  'input[type=file]',
];

const SUBMIT_SELECTORS = [
  '.copy-image-container .search-btn',
  '[data-tracker="pasteImagePreview"]',
  'button:has-text("搜索图片")',
  'text=搜索图片',
];

async function clickAny(page, selectors) {
  for (const sel of selectors) {
    const el = page.locator(sel).first();
    try {
      if (await el.count()) {
        await el.click({ timeout: 4000 });
        return sel;
      }
    } catch {
      /* try next */
    }
  }
  return null;
}

export async function resolveImage(
  image,
  { fetchFn = fetch, dnsLookup, fsObj = fs, allowedImageDirs = UPLOAD_DIRS, allowLocalhost = false, timeoutMs = 15_000 } = {},
) {
  if (!image || typeof image !== 'string' || !image.trim()) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, 'image 不能为空');
  }
  const target = image.trim();
  if (/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(target) && !/^[a-zA-Z]:[\\/]/.test(target)) {
    if (!/^https?:\/\//i.test(target)) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `不支持的图片 URL 协议：${target.split(':')[0]}`);
    }
    const remote = await fetchSafeRemoteImage(target, {
      fetchFn,
      dnsLookup,
      maxBytes: MAX_IMAGE_BYTES,
      timeoutMs,
      allowLocalhost,
    });
    const tmp = path.join(os.tmpdir(), `z1688-${Date.now()}-${crypto.randomBytes(4).toString('hex')}${remote.ext}`);
    await fsObj.writeFile(tmp, remote.buffer);
    return { path: tmp, isTemp: true };
  }

  const local = await readSafeLocalImage(target, {
    allowedDirs: allowedImageDirs,
    fsObj,
    maxBytes: MAX_IMAGE_BYTES,
  });
  return { path: local.realPath, isTemp: false };
}

/**
 * 以图搜款（Playwright 回退路径）。
 *
 * 已对齐新版 `air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch`，
 * 并在 resolveImage 中强制 SSRF 与本地图片白名单校验，且在 finally 中清理临时文件。
 */
export async function searchByImage(
  { image, max = 20 },
  { withPageFn = withPage, fetchFn = fetch, dnsLookup, fsObj = fs, allowedImageDirs = UPLOAD_DIRS, allowLocalhost = false } = {},
) {
  const resolved = await resolveImage(image, { fetchFn, dnsLookup, fsObj, allowedImageDirs, allowLocalhost });
  const local = resolved.path;

  try {
    return await withPageFn(async (page) => {
      const cap = createOfferCapture(page);
      page.on('filechooser', (chooser) => chooser.setFiles(local).catch(() => {}));
      try {
        await page.goto(UPLOAD_PAGE, { waitUntil: 'domcontentloaded', timeout: T.nav });
        const bad = stateError(pageState(page));
        if (bad) throw bad;

        await clickAny(page, UPLOAD_SELECTORS);
        // 选择文件后，页面通常会自己跳转到 imageId=... 的结果页
        await page.waitForURL(/imageId=\d+/, { timeout: T.upload }).catch(() => {});

        // 有的版本停在预览态，需要点一下“搜索图片”
        await clickAny(page, SUBMIT_SELECTORS);
        await page.waitForURL(/imageId=\d+/, { timeout: T.upload }).catch(() => {});

        const imageId = page.url().match(/imageId=(\d+)/)?.[1] ?? null;
        let offers = await cap.wait(T.capture);

        if (!offers.length && imageId) {
          await page.goto(
            `https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch&imageId=${imageId}`,
            {
              waitUntil: 'domcontentloaded',
              timeout: T.nav,
            },
          );
          offers = await cap.wait(T.capture);
        }

        return {
          image,
          imageId,
          resultUrl: page.url(),
          total: offers.length,
          offers: offers.slice(0, max),
        };
      } finally {
        cap.dispose();
      }
    });
  } finally {
    if (resolved.isTemp) {
      await fsObj.unlink(local).catch(() => {});
    }
  }
}
