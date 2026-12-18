/**
 * 微信小店媒体处理与上传管线：
 *  - 本地文件安全校验（绝对路径 / realpath / 常规文件 / 大小 / WXSHOP_UPLOAD_DIRS 白名单 / 扩展名+魔数）
 *  - 纯 Node 解析图片宽高（PNG / JPEG / WEBP / BMP，兜底 800x800）
 *  - 微信 CDN URL 透传（mmecimage.cn/p/ 与视频 CDN）
 *  - 图片上传：本地走 upload_type=0 multipart，远程 HTTPS 先试 upload_type=1 并在 10020193/10020331 时回退下载+multipart
 *  - 视频上传：4 步分片上传（video_initupload → video_uploadpart(1MB) → video_finishupload → GET video_getplayinfo 轮询 10020347）
 */

import { readFileSync, realpathSync, statSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { CODES, McpError, validation } from '../errors.js';
import { validateSourceUrl } from './ssrf.js';

const IMAGE_EXT_TO_MIME = new Map([
  ['.png', 'image/png'],
  ['.jpg', 'image/jpeg'],
  ['.jpeg', 'image/jpeg'],
  ['.webp', 'image/webp'],
  ['.bmp', 'image/bmp'],
]);

const VIDEO_EXT_TO_MIME = new Map([
  ['.mp4', 'video/mp4'],
  ['.m4v', 'video/mp4'],
  ['.mov', 'video/quicktime'],
]);

const VIDEO_CDN_HOSTS = [
  'mmecimage.cn',
  'wxapp.tc.qq.com',
  'channels.weixin.qq.com',
  'res.wx.qq.com',
];

const VIDEO_CHUNK_SIZE = 1024 * 1024; // 1MB（微信要求除最后一块外 1MB~2MB）

export function isWeChatImageCdn(source) {
  if (typeof source !== 'string') return false;
  return /^https:\/\/mmecimage\.cn\/p\//i.test(source.trim());
}

export function isWeChatVideoCdn(source) {
  if (typeof source !== 'string') return false;
  let url;
  try {
    url = new URL(source.trim());
  } catch {
    return false;
  }
  if (url.protocol !== 'https:') return false;
  const host = url.hostname.toLowerCase();
  return VIDEO_CDN_HOSTS.some((allowed) => host === allowed || host.endsWith(`.${allowed}`));
}

export function inferMediaType(source, requestedType = 'auto') {
  const mode = String(requestedType || 'auto').trim().toLowerCase();
  if (mode === 'image' || mode === 'video') return mode;
  if (typeof source !== 'string') return 'image';
  const trimmed = source.trim();
  if (isWeChatVideoCdn(trimmed) && !isWeChatImageCdn(trimmed)) return 'video';
  let pathname = trimmed;
  try {
    if (/^https?:\/\//i.test(trimmed)) pathname = new URL(trimmed).pathname;
  } catch {
    /* ignore */
  }
  const ext = path.extname(pathname).toLowerCase();
  if (VIDEO_EXT_TO_MIME.has(ext)) return 'video';
  return 'image';
}

export function readValidatedLocalFile(
  filePath,
  { maxBytes = 10 * 1024 * 1024, allowedDirs = [], allowedKinds = ['image', 'video'], fsOps } = {},
) {
  if (typeof filePath !== 'string' || !filePath.trim()) {
    throw validation('缺少本地文件路径');
  }
  const rawPath = filePath.trim();
  if (rawPath.includes('\0')) {
    throw validation('非法本地文件路径', { details: { filePath: rawPath } });
  }
  if (isUncPath(rawPath)) {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, '本地文件路径不在允许目录范围（WXSHOP_UPLOAD_DIRS）内', {
      details: { filePath: rawPath },
    });
  }
  if (!path.isAbsolute(rawPath)) {
    throw validation('本地文件路径必须是绝对路径', { details: { filePath: rawPath } });
  }
  if (!Array.isArray(allowedDirs) || allowedDirs.length === 0) {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, '未配置允许的本地媒体目录（WXSHOP_UPLOAD_DIRS）', {
      details: { filePath: rawPath },
    });
  }

  const absPath = path.resolve(rawPath);
  if (isUncPath(absPath) || !isWithinAllowedDirsLexical(absPath, allowedDirs)) {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, '本地文件路径不在允许目录范围（WXSHOP_UPLOAD_DIRS）内', {
      details: { filePath: rawPath },
    });
  }

  const realpathFn = (fsOps && fsOps.realpathSync) || realpathSync.native || realpathSync;
  const statFn = (fsOps && fsOps.statSync) || statSync;
  const readFileFn = (fsOps && fsOps.readFileSync) || readFileSync;

  let realPath;
  try {
    realPath = realpathFn(absPath);
  } catch (error) {
    throw new McpError(CODES.SOURCE_UNREACHABLE, false, `本地文件不存在或不可访问：${rawPath}`, {
      cause: error,
    });
  }

  if (isUncPath(realPath) || !isWithinAllowedDirsLexical(realPath, allowedDirs)) {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, '本地文件路径不在允许目录范围（WXSHOP_UPLOAD_DIRS）内', {
      details: { filePath: rawPath },
    });
  }

  let stat;
  try {
    stat = statFn(realPath);
  } catch (error) {
    throw new McpError(CODES.SOURCE_UNREACHABLE, false, `无法读取文件信息：${rawPath}`, {
      cause: error,
    });
  }

  if (!stat.isFile()) {
    throw validation('目标路径不是常规文件', { details: { filePath: rawPath } });
  }
  if (stat.size <= 0) {
    throw validation('待上传文件为空', { details: { filePath: rawPath } });
  }
  if (maxBytes && stat.size > maxBytes) {
    throw new McpError(CODES.PAYLOAD_TOO_LARGE, false, `文件超过上限 ${maxBytes} 字节`, {
      details: { size: stat.size, maxBytes, filePath: rawPath },
    });
  }

  const buffer = readFileFn(realPath);
  const ext = path.extname(realPath).toLowerCase();
  const fileName = path.basename(realPath);
  const detected = validateMediaPayload(buffer, { ext, allowedKinds, requireKnownExt: true });

  return {
    realPath,
    fileName,
    ext,
    kind: detected.kind,
    contentType: detected.contentType,
    buffer,
  };
}

export function validateRemoteMediaBuffer(
  buffer,
  { fileName = 'upload.bin', contentType = '', allowedKinds = ['image', 'video'] } = {},
) {
  const ext = path.extname(fileName || '').toLowerCase();
  const detected = validateMediaPayload(buffer, {
    ext,
    contentType,
    allowedKinds,
    requireKnownExt: false,
  });
  const finalName =
    ext || (detected.kind === 'video' ? 'video.mp4' : `image${mimeToExt(detected.contentType)}`);
  return {
    fileName: finalName,
    ext: path.extname(finalName).toLowerCase(),
    kind: detected.kind,
    contentType: detected.contentType,
    buffer,
  };
}

export function parseImageDimensions(buffer) {
  if (!Buffer.isBuffer(buffer) || buffer.length < 10) {
    return { width: 800, height: 800 };
  }

  // PNG: 8-byte signature + IHDR width(16..19) height(20..23)
  if (
    buffer.length >= 24 &&
    buffer[0] === 0x89 &&
    buffer[1] === 0x50 &&
    buffer[2] === 0x4e &&
    buffer[3] === 0x47 &&
    buffer.subarray(12, 16).toString('ascii') === 'IHDR'
  ) {
    const width = buffer.readUInt32BE(16);
    const height = buffer.readUInt32BE(20);
    if (width > 0 && height > 0) return { width, height };
  }

  // BMP: 'BM' + DIB header
  if (buffer.length >= 26 && buffer[0] === 0x42 && buffer[1] === 0x4d) {
    const dibSize = buffer.readUInt32LE(14);
    if (dibSize === 12 && buffer.length >= 22) {
      const width = buffer.readUInt16LE(18);
      const height = buffer.readUInt16LE(20);
      if (width > 0 && height > 0) return { width, height };
    } else if (dibSize >= 40) {
      const width = Math.abs(buffer.readInt32LE(18));
      const height = Math.abs(buffer.readInt32LE(22));
      if (width > 0 && height > 0) return { width, height };
    }
  }

  // WEBP: RIFF....WEBP
  if (
    buffer.length >= 30 &&
    buffer.subarray(0, 4).toString('ascii') === 'RIFF' &&
    buffer.subarray(8, 12).toString('ascii') === 'WEBP'
  ) {
    const chunk = buffer.subarray(12, 16).toString('ascii');
    if (chunk === 'VP8X' && buffer.length >= 30) {
      const width = 1 + buffer.readUIntLE(24, 3);
      const height = 1 + buffer.readUIntLE(27, 3);
      if (width > 0 && height > 0) return { width, height };
    } else if (chunk === 'VP8L' && buffer.length >= 25 && buffer[20] === 0x2f) {
      const bits = buffer.readUInt32LE(21);
      const width = (bits & 0x3fff) + 1;
      const height = ((bits >> 14) & 0x3fff) + 1;
      if (width > 0 && height > 0) return { width, height };
    } else if (chunk === 'VP8 ' && buffer.length >= 30) {
      const width = buffer.readUInt16LE(26) & 0x3fff;
      const height = buffer.readUInt16LE(28) & 0x3fff;
      if (width > 0 && height > 0) return { width, height };
    }
  }

  // JPEG: SOI (FF D8) + SOF0..SOF3/SOF5..SOF11/SOF13..SOF15
  if (buffer.length >= 4 && buffer[0] === 0xff && buffer[1] === 0xd8) {
    let offset = 2;
    while (offset + 4 < buffer.length) {
      if (buffer[offset] !== 0xff) {
        offset += 1;
        continue;
      }
      while (offset < buffer.length && buffer[offset] === 0xff) offset += 1;
      if (offset >= buffer.length) break;
      const marker = buffer[offset];
      offset += 1;
      if (marker === 0xd8 || marker === 0xd9 || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) {
        continue;
      }
      if (offset + 2 > buffer.length) break;
      const segLen = buffer.readUInt16BE(offset);
      if (segLen < 2 || offset + segLen > buffer.length) break;
      const isSof =
        (marker >= 0xc0 && marker <= 0xc3) ||
        (marker >= 0xc5 && marker <= 0xc7) ||
        (marker >= 0xc9 && marker <= 0xcb) ||
        (marker >= 0xcd && marker <= 0xcf);
      if (isSof && segLen >= 7 && offset + 7 <= buffer.length) {
        const height = buffer.readUInt16BE(offset + 3);
        const width = buffer.readUInt16BE(offset + 5);
        if (width > 0 && height > 0) return { width, height };
      }
      offset += segLen;
    }
  }

  return { width: 800, height: 800 };
}

export async function resolveImageMedia(
  source,
  { client, catalog, config = {}, width, height } = {},
  ctx,
) {
  if (typeof source !== 'string' || !source.trim()) {
    throw validation('图片地址或本地路径不能为空');
  }
  const trimmed = source.trim();
  if (isWeChatImageCdn(trimmed)) {
    return {
      url: trimmed,
      mediaType: 'image',
      uploaded: false,
      mode: 'cdn_passthrough',
      requests: 0,
    };
  }

  const imgOp = catalog.require('img_upload');
  const maxImageBytes = config.maxImageBytes ?? 10 * 1024 * 1024;

  if (/^https?:\/\//i.test(trimmed)) {
    await validateSourceUrl(trimmed, { allowedHosts: config.uploadSourceHosts ?? [] });
    let requests = 0;

    try {
      const res = await client.call(
        imgOp,
        { img_url: trimmed },
        { upload_type: 1, resp_type: 1 },
        ctx,
      );
      requests += res.requests;
      const imgUrl = extractImgUrl(res.payload);
      if (!imgUrl) {
        throw new McpError(CODES.UPSTREAM_BUSINESS, false, '微信 img_upload 未返回 pic_file.img_url');
      }
      return {
        url: imgUrl,
        mediaType: 'image',
        uploaded: true,
        mode: 'remote_url',
        requests,
      };
    } catch (error) {
      const code = Number(error?.details?.errcode);
      const errmsg = String(error?.details?.errmsg || error?.message || '');
      const shouldFallbackMultipart =
        error instanceof McpError &&
        ([10020193, 10020330, 10020331, 10020332, 40005].includes(code) ||
          errmsg.includes('图片格式不合法'));
      if (!shouldFallbackMultipart) {
        throw error;
      }

      // 远程 URL 存在跳转或缺失扩展名时，先经 SSRF 校验下载字节流，再以 upload_type=0 上传
      const downloaded = await client.downloadRemote(trimmed, { maxBytes: maxImageBytes }, ctx);
      const media = validateRemoteMediaBuffer(downloaded.buffer, {
        fileName: downloaded.fileName,
        contentType: downloaded.contentType,
        allowedKinds: ['image'],
      });
      const dims = parseImageDimensions(media.buffer);
      const finalW = positiveInt(width) ?? dims.width;
      const finalH = positiveInt(height) ?? dims.height;

      const uploaded = await client.uploadBuffer(
        imgOp,
        {
          buffer: media.buffer,
          contentType: media.contentType,
          fileName: media.fileName,
          fileField: 'media',
          extraQuery: { upload_type: 0, resp_type: 1, width: finalW, height: finalH },
        },
        ctx,
      );
      requests += uploaded.requests + 1;
      const imgUrl = extractImgUrl(uploaded.payload);
      if (!imgUrl) {
        throw new McpError(CODES.UPSTREAM_BUSINESS, false, '微信 img_upload 未返回 pic_file.img_url');
      }
      return {
        url: imgUrl,
        width: finalW,
        height: finalH,
        mediaType: 'image',
        uploaded: true,
        mode: 'remote_multipart_fallback',
        requests,
      };
    }
  }

  const local = readValidatedLocalFile(trimmed, {
    maxBytes: maxImageBytes,
    allowedDirs: config.uploadDirs ?? [],
    allowedKinds: ['image'],
  });
  const dims = parseImageDimensions(local.buffer);
  const finalW = positiveInt(width) ?? dims.width;
  const finalH = positiveInt(height) ?? dims.height;

  const uploaded = await client.uploadBuffer(
    imgOp,
    {
      buffer: local.buffer,
      contentType: local.contentType,
      fileName: local.fileName,
      fileField: 'media',
      extraQuery: { upload_type: 0, resp_type: 1, width: finalW, height: finalH },
    },
    ctx,
  );
  const imgUrl = extractImgUrl(uploaded.payload);
  if (!imgUrl) {
    throw new McpError(CODES.UPSTREAM_BUSINESS, false, '微信 img_upload 未返回 pic_file.img_url');
  }
  return {
    url: imgUrl,
    width: finalW,
    height: finalH,
    mediaType: 'image',
    uploaded: true,
    mode: 'local_multipart',
    requests: uploaded.requests,
  };
}

export async function resolveVideoMedia(source, { client, catalog, config = {} } = {}, ctx) {
  if (typeof source !== 'string' || !source.trim()) {
    throw validation('视频地址或本地路径不能为空');
  }
  const trimmed = source.trim();
  if (isWeChatVideoCdn(trimmed)) {
    return {
      url: trimmed,
      mediaType: 'video',
      uploaded: false,
      mode: 'cdn_passthrough',
      requests: 0,
    };
  }

  const maxVideoBytes = config.maxVideoBytes ?? 500 * 1024 * 1024;
  let media;
  let requests = 0;

  if (/^https?:\/\//i.test(trimmed)) {
    const downloaded = await client.downloadRemote(trimmed, { maxBytes: maxVideoBytes }, ctx);
    media = validateRemoteMediaBuffer(downloaded.buffer, {
      fileName: downloaded.fileName,
      contentType: downloaded.contentType,
      allowedKinds: ['video'],
    });
  } else {
    media = readValidatedLocalFile(trimmed, {
      maxBytes: maxVideoBytes,
      allowedDirs: config.uploadDirs ?? [],
      allowedKinds: ['video'],
    });
  }

  const initOp = catalog.require('video_initupload');
  const partOp = catalog.require('video_uploadpart');
  const finishOp = catalog.require('video_finishupload');
  const playInfoOp = catalog.require('video_getplayinfo');

  // 1) 初始化视频上传（scene_type=162：商品视频）
  const initRes = await client.call(
    initOp,
    { scene_type: 162, file_type: 'mp4', file_size: media.buffer.byteLength },
    undefined,
    ctx,
  );
  requests += initRes.requests;
  const videoUploadKey = initRes.payload?.data?.video_upload_key ?? initRes.payload?.video_upload_key;
  if (!videoUploadKey) {
    throw new McpError(CODES.UPSTREAM_BUSINESS, false, 'video_initupload 未返回 video_upload_key');
  }

  // 2) 分片上传（每片 1MB，除最后一片外不小于 1MB）
  const finishParts = [];
  let partnum = 1;
  for (let offset = 0; offset < media.buffer.byteLength; offset += VIDEO_CHUNK_SIZE) {
    const end = Math.min(offset + VIDEO_CHUNK_SIZE, media.buffer.byteLength);
    const chunk = media.buffer.subarray(offset, end);
    const partRes = await client.uploadBuffer(
      partOp,
      {
        buffer: chunk,
        contentType: 'application/octet-stream',
        fileName: `part_${partnum}.mp4`,
        fileField: 'media',
        extraQuery: { video_upload_key: videoUploadKey, partnum },
      },
      ctx,
    );
    requests += partRes.requests;
    const partSha = partRes.payload?.data?.part_sha ?? partRes.payload?.part_sha;
    if (!partSha) {
      throw new McpError(CODES.UPSTREAM_BUSINESS, false, `video_uploadpart 分片 ${partnum} 未返回 part_sha`);
    }
    finishParts.push({ partnum, part_sha: partSha });
    partnum += 1;
  }

  // 3) 完成上传
  const finishRes = await client.call(
    finishOp,
    { video_upload_key: videoUploadKey, finish_parts: finishParts },
    undefined,
    ctx,
  );
  requests += finishRes.requests;

  // 4) 轮询播放链接（errcode 10020347 表示转码中）
  const maxAttempts = Math.max(1, Number(config.videoPollMaxAttempts ?? 20));
  const pollIntervalMs = Math.max(0, Number(config.videoPollIntervalMs ?? 1500));

  for (let attempt = 1; attempt <= maxAttempts; attempt += 1) {
    try {
      const playRes = await client.call(
        playInfoOp,
        undefined,
        { video_upload_key: videoUploadKey },
        ctx,
      );
      requests += playRes.requests;
      const playUrl = playRes.payload?.data?.url ?? playRes.payload?.url;
      if (playUrl) {
        return {
          url: playUrl,
          mediaType: 'video',
          videoUploadKey,
          parts: finishParts.length,
          uploaded: true,
          mode: /^https?:\/\//i.test(trimmed) ? 'remote_chunked' : 'local_chunked',
          requests,
        };
      }
      if (attempt >= maxAttempts) break;
    } catch (error) {
      const code = Number(error?.details?.errcode);
      if (error instanceof McpError && code === 10020347) {
        if (attempt < maxAttempts) {
          await sleepWithSignal(pollIntervalMs, ctx?.signal);
          continue;
        }
        break;
      }
      throw error;
    }
    await sleepWithSignal(pollIntervalMs, ctx?.signal);
  }

  throw new McpError(CODES.UPSTREAM_TIMEOUT, true, '视频上传后转码轮询超时（video_getplayinfo）', {
    details: { videoUploadKey, attempts: maxAttempts },
  });
}

function validateMediaPayload(buffer, { ext = '', contentType = '', allowedKinds = ['image', 'video'], requireKnownExt = false } = {}) {
  const magic = detectMagic(buffer);
  if (!magic) {
    throw new McpError(CODES.MEDIA_TYPE_UNSUPPORTED, false, `不支持的媒体文件格式或文件头无效（${ext || contentType || 'unknown'}）`, {
      details: { ext, contentType },
    });
  }
  if (!allowedKinds.includes(magic.kind)) {
    throw new McpError(CODES.MEDIA_TYPE_UNSUPPORTED, false, `媒体类型不匹配：期望 ${allowedKinds.join('/')}，实际为 ${magic.kind}`, {
      details: { ext, detected: magic.kind },
    });
  }
  if (requireKnownExt) {
    const extAllowed =
      magic.kind === 'image' ? IMAGE_EXT_TO_MIME.has(ext) : VIDEO_EXT_TO_MIME.has(ext);
    if (!extAllowed) {
      throw new McpError(CODES.MEDIA_TYPE_UNSUPPORTED, false, `不支持的文件扩展名：${ext || '(无)'}`, {
        details: { ext, expectedKind: magic.kind },
      });
    }
    if (magic.kind === 'image' && IMAGE_EXT_TO_MIME.get(ext) !== magic.contentType) {
      throw new McpError(CODES.MEDIA_TYPE_UNSUPPORTED, false, `文件扩展名 ${ext} 与文件魔数 ${magic.contentType} 不一致`, {
        details: { ext, magic: magic.contentType },
      });
    }
  }
  return magic;
}

function detectMagic(buffer) {
  if (!Buffer.isBuffer(buffer) || buffer.length < 2) return null;
  if (
    buffer.length >= 8 &&
    buffer[0] === 0x89 &&
    buffer[1] === 0x50 &&
    buffer[2] === 0x4e &&
    buffer[3] === 0x47 &&
    buffer[4] === 0x0d &&
    buffer[5] === 0x0a &&
    buffer[6] === 0x1a &&
    buffer[7] === 0x0a
  ) {
    return { kind: 'image', contentType: 'image/png' };
  }
  if (buffer.length >= 3 && buffer[0] === 0xff && buffer[1] === 0xd8 && buffer[2] === 0xff) {
    return { kind: 'image', contentType: 'image/jpeg' };
  }
  if (
    buffer.length >= 12 &&
    buffer.subarray(0, 4).toString('ascii') === 'RIFF' &&
    buffer.subarray(8, 12).toString('ascii') === 'WEBP'
  ) {
    return { kind: 'image', contentType: 'image/webp' };
  }
  if (buffer[0] === 0x42 && buffer[1] === 0x4d) {
    return { kind: 'image', contentType: 'image/bmp' };
  }
  if (buffer.length >= 12 && buffer.subarray(4, 8).toString('ascii') === 'ftyp') {
    return { kind: 'video', contentType: 'video/mp4' };
  }
  return null;
}

function mimeToExt(contentType) {
  switch (contentType) {
    case 'image/png':
      return '.png';
    case 'image/jpeg':
      return '.jpg';
    case 'image/webp':
      return '.webp';
    case 'image/bmp':
      return '.bmp';
    default:
      return '.bin';
  }
}

function extractImgUrl(payload) {
  return payload?.pic_file?.img_url ?? payload?.img_url ?? payload?.data?.pic_file?.img_url ?? null;
}

function positiveInt(value) {
  const num = Number(value);
  return Number.isInteger(num) && num > 0 ? num : null;
}

function isUncPath(value) {
  return /^(\\\\|\/\/)/.test(String(value || ''));
}

function safeRealpathSync(targetPath) {
  const realpathFn = realpathSync.native || realpathSync;
  try {
    return realpathFn(targetPath);
  } catch {
    return path.resolve(targetPath);
  }
}

function expandTrustedDirVariants(dir) {
  const resolved = path.resolve(String(dir || ''));
  const variants = new Set([resolved, safeRealpathSync(resolved)]);
  if (process.platform === 'win32') {
    const shortTmp = path.resolve(os.tmpdir());
    const realTmp = safeRealpathSync(shortTmp);
    const shortLower = shortTmp.toLowerCase();
    const realLower = realTmp.toLowerCase();
    if (shortLower !== realLower) {
      for (const candidate of [...variants]) {
        const candLower = candidate.toLowerCase();
        if (candLower === shortLower || candLower.startsWith(`${shortLower}${path.sep}`)) {
          variants.add(realTmp + candidate.slice(shortTmp.length));
        } else if (candLower === realLower || candLower.startsWith(`${realLower}${path.sep}`)) {
          variants.add(shortTmp + candidate.slice(realTmp.length));
        }
      }
    }
  }
  return [...variants].filter((v) => v && !isUncPath(v));
}

function isLexicalWithinDir(absFilePath, candidateDir) {
  const resolvedFile = path.resolve(absFilePath);
  const resolvedDir = path.resolve(candidateDir);
  const normFile = process.platform === 'win32' ? resolvedFile.toLowerCase() : resolvedFile;
  const normDir = process.platform === 'win32' ? resolvedDir.toLowerCase() : resolvedDir;
  const rel = path.relative(normDir, normFile);
  return Boolean(rel) && !rel.startsWith('..') && !path.isAbsolute(rel);
}

function isWithinAllowedDirsLexical(absFilePath, allowedDirs) {
  if (isUncPath(absFilePath)) return false;
  return allowedDirs.some((dir) =>
    expandTrustedDirVariants(dir).some((variant) => isLexicalWithinDir(absFilePath, variant)),
  );
}

function sleepWithSignal(ms, signal) {
  if (ms <= 0) return Promise.resolve();
  return new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(signal.reason || new DOMException('Aborted', 'AbortError'));
      return;
    }
    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    const onAbort = () => {
      clearTimeout(timer);
      reject(signal.reason || new DOMException('Aborted', 'AbortError'));
    };
    signal?.addEventListener('abort', onAbort, { once: true });
  });
}
