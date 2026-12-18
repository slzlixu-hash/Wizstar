'use strict';

import dns from 'node:dns';
import fsSync from 'node:fs';
import fsp from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { ContractError, ERROR_CODES } from '../core/errors.js';

export const MAX_IMAGE_BYTES = 10 * 1024 * 1024;
const DEFAULT_FETCH_TIMEOUT_MS = 15_000;
const REDIRECT_STATUSES = new Set([301, 302, 303, 307, 308]);

export const IMAGE_EXT_TO_MIME = Object.freeze({
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.png': 'image/png',
  '.webp': 'image/webp',
  '.bmp': 'image/bmp',
  '.gif': 'image/gif',
});

function stripIpv6Brackets(hostname) {
  const h = String(hostname || '').trim();
  if (h.startsWith('[') && h.endsWith(']')) return h.slice(1, -1);
  return h;
}

function parseIpv6Words(ip) {
  let clean = stripIpv6Brackets(ip).toLowerCase();
  if (!clean || clean.includes('%')) return null;

  const lastColon = clean.lastIndexOf(':');
  if (lastColon >= 0 && clean.slice(lastColon + 1).includes('.')) {
    const ipv4Part = clean.slice(lastColon + 1);
    if (!net.isIPv4(ipv4Part)) return null;
    const octets = ipv4Part.split('.').map(Number);
    const hi = ((octets[0] << 8) | octets[1]).toString(16);
    const lo = ((octets[2] << 8) | octets[3]).toString(16);
    clean = `${clean.slice(0, lastColon + 1)}${hi}:${lo}`;
  }

  const dblIdx = clean.indexOf('::');
  if (dblIdx >= 0) {
    if (clean.indexOf('::', dblIdx + 2) >= 0) return null;
    const leftStr = clean.slice(0, dblIdx);
    const rightStr = clean.slice(dblIdx + 2);
    const left = leftStr ? leftStr.split(':') : [];
    const right = rightStr ? rightStr.split(':') : [];
    const missing = 8 - (left.length + right.length);
    if (missing < 0) return null;
    const parts = [...left, ...Array(missing).fill('0'), ...right];
    if (parts.length !== 8) return null;
    const words = parts.map((p) => (/^[0-9a-f]{1,4}$/.test(p) ? Number.parseInt(p, 16) : -1));
    return words.every((n) => n >= 0) ? words : null;
  }

  const parts = clean.split(':');
  if (parts.length !== 8) return null;
  const words = parts.map((p) => (/^[0-9a-f]{1,4}$/.test(p) ? Number.parseInt(p, 16) : -1));
  return words.every((n) => n >= 0) ? words : null;
}

export function isBlockedIp(address, { allowLocalhost = false } = {}) {
  const clean = stripIpv6Brackets(address);
  if (!clean || clean.includes('%')) return true;
  const family = net.isIP(clean);
  if (family === 4) {
    const [a, b] = clean.split('.').map(Number);
    if (a === 127) return !(allowLocalhost && clean === '127.0.0.1');
    if (a === 0 || a === 10) return true;
    if (a === 100 && b >= 64 && b <= 127) return true;
    if (a === 169 && b === 254) return true;
    if (a === 172 && b >= 16 && b <= 31) return true;
    if (a === 192 && b === 168) return true;
    if (a >= 224) return true;
    return false;
  }
  if (family === 6) {
    const words = parseIpv6Words(clean);
    if (!words) return true;
    const zeroPrefix6 =
      words[0] === 0 && words[1] === 0 && words[2] === 0 && words[3] === 0 && words[4] === 0 && words[5] === 0;
    if (zeroPrefix6 && words[6] === 0 && words[7] === 0) return true; // ::
    if (zeroPrefix6 && words[6] === 0 && words[7] === 1) return !allowLocalhost; // ::1
    if (words[0] === 0 && words[1] === 0 && words[2] === 0 && words[3] === 0 && words[4] === 0 && words[5] === 0xffff) {
      const mapped = `${words[6] >> 8}.${words[6] & 0xff}.${words[7] >> 8}.${words[7] & 0xff}`;
      return isBlockedIp(mapped, { allowLocalhost: false });
    }
    if (zeroPrefix6 && (words[6] !== 0 || words[7] > 1)) {
      const compat = `${words[6] >> 8}.${words[6] & 0xff}.${words[7] >> 8}.${words[7] & 0xff}`;
      return isBlockedIp(compat, { allowLocalhost: false });
    }
    // NAT64 well-known prefix 64:ff9b::/96
    if (words[0] === 0x0064 && words[1] === 0xff9b && words[2] === 0 && words[3] === 0 && words[4] === 0 && words[5] === 0) {
      const nat64 = `${words[6] >> 8}.${words[6] & 0xff}.${words[7] >> 8}.${words[7] & 0xff}`;
      return isBlockedIp(nat64, { allowLocalhost: false });
    }
    if ((words[0] & 0xffc0) === 0xfe80) return true; // fe80::/10
    if ((words[0] & 0xfe00) === 0xfc00) return true; // fc00::/7
    if ((words[0] & 0xff00) === 0xff00) return true; // ff00::/8
    return false;
  }
  return true;
}

export function detectImageMagic(buf) {
  if (!Buffer.isBuffer(buf) || buf.length < 2) return null;
  if (
    buf.length >= 8 &&
    buf[0] === 0x89 &&
    buf[1] === 0x50 &&
    buf[2] === 0x4e &&
    buf[3] === 0x47 &&
    buf[4] === 0x0d &&
    buf[5] === 0x0a &&
    buf[6] === 0x1a &&
    buf[7] === 0x0a
  ) {
    return { ext: '.png', mimeType: 'image/png' };
  }
  if (buf.length >= 3 && buf[0] === 0xff && buf[1] === 0xd8 && buf[2] === 0xff) {
    return { ext: '.jpg', mimeType: 'image/jpeg' };
  }
  if (
    buf.length >= 12 &&
    buf.subarray(0, 4).toString('ascii') === 'RIFF' &&
    buf.subarray(8, 12).toString('ascii') === 'WEBP'
  ) {
    return { ext: '.webp', mimeType: 'image/webp' };
  }
  if (buf[0] === 0x42 && buf[1] === 0x4d) {
    return { ext: '.bmp', mimeType: 'image/bmp' };
  }
  if (buf.length >= 6) {
    const sig = buf.subarray(0, 6).toString('ascii');
    if (sig === 'GIF87a' || sig === 'GIF89a') {
      return { ext: '.gif', mimeType: 'image/gif' };
    }
  }
  return null;
}

export function isBadImageContentType(value) {
  const mime = String(value || '').split(';')[0].trim().toLowerCase();
  if (!mime) return false;
  if (mime.startsWith('text/') || mime.startsWith('video/') || mime.startsWith('audio/')) return true;
  if (
    mime === 'application/json' ||
    mime === 'application/xml' ||
    mime === 'application/xhtml+xml' ||
    mime === 'application/javascript' ||
    mime === 'text/javascript' ||
    mime === 'image/svg+xml'
  ) {
    return true;
  }
  if (mime.includes('+xml') || mime.includes('+json')) return true;
  if (mime.startsWith('image/') || mime === 'application/octet-stream' || mime === 'binary/octet-stream') return false;
  return true;
}

export async function validateRemoteImageUrl(rawUrl, { dnsLookup, allowLocalhost = false } = {}) {
  const input = String(rawUrl || '').trim();
  if (!input) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, 'image URL 不能为空');
  }
  let url;
  try {
    url = new URL(input);
  } catch {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `image 不是合法 URL：${input.slice(0, 120)}`);
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `不支持的图片 URL 协议（仅支持 http/https）：${url.protocol}`);
  }
  if (url.username || url.password) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '图片 URL 不允许携带用户名或密码（userinfo）');
  }

  const host = stripIpv6Brackets(url.hostname).toLowerCase().replace(/\.+$/, '');
  if (!host || host.includes('%')) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片 URL 主机名非法：${url.hostname}`);
  }
  if (host.endsWith('.local') || host.endsWith('.internal')) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `拒绝访问内网域名：${host}`);
  }
  if ((host === 'localhost' || host.endsWith('.localhost')) && (!allowLocalhost || host !== 'localhost')) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `拒绝访问本机地址：${host}`);
  }

  if (net.isIP(host) !== 0) {
    if (isBlockedIp(host, { allowLocalhost })) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `拒绝访问受限/内网 IP：${host}`);
    }
    return url;
  }

  const lookupFn = dnsLookup || ((h, o) => dns.promises.lookup(h, o));
  let addresses;
  try {
    addresses = await lookupFn(host, { all: true });
  } catch (e) {
    throw new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `图片域名解析失败：${host}（${e?.message || e}）`, {
      retryable: true,
    });
  }
  if (!Array.isArray(addresses) || addresses.length === 0) {
    throw new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `图片域名无解析结果：${host}`, { retryable: true });
  }
  for (const item of addresses) {
    const addr = item && item.address;
    if (!addr || isBlockedIp(addr, { allowLocalhost })) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片域名解析到受限地址：${host} -> ${addr}`);
    }
  }
  return url;
}

export async function fetchSafeRemoteImage(
  rawUrl,
  {
    fetchFn = fetch,
    dnsLookup,
    maxBytes = MAX_IMAGE_BYTES,
    timeoutMs = DEFAULT_FETCH_TIMEOUT_MS,
    maxRedirects = 5,
    allowLocalhost = false,
  } = {},
) {
  let currentUrl = (await validateRemoteImageUrl(rawUrl, { dnsLookup, allowLocalhost })).toString();
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(new Error(`图片下载超时（${timeoutMs}ms）`)), timeoutMs);
  timer.unref?.();

  try {
    let resp = null;
    for (let hop = 0; hop <= maxRedirects; hop += 1) {
      if (hop > 0) {
        currentUrl = (await validateRemoteImageUrl(currentUrl, { dnsLookup, allowLocalhost })).toString();
      }
      resp = await fetchFn(currentUrl, {
        method: 'GET',
        redirect: 'manual',
        signal: controller.signal,
      });
      if (REDIRECT_STATUSES.has(Number(resp.status))) {
        try {
          await resp.body?.cancel?.();
        } catch {
          /* ignore */
        }
        if (hop >= maxRedirects) {
          throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片下载重定向超过上限（${maxRedirects}）`);
        }
        const location = resp.headers?.get?.('location');
        if (!location) {
          throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片重定向缺少 Location 头（HTTP ${resp.status}）`);
        }
        let nextUrl;
        try {
          nextUrl = new URL(String(location), currentUrl).toString();
        } catch {
          throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片重定向目标不是合法 URL：${String(location).slice(0, 120)}`);
        }
        currentUrl = (await validateRemoteImageUrl(nextUrl, { dnsLookup, allowLocalhost })).toString();
        continue;
      }
      break;
    }

    if (!resp.ok) {
      throw new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `下载图片失败：HTTP ${resp.status}`, {
        retryable: true,
      });
    }

    const ct = typeof resp.headers?.get === 'function' ? resp.headers.get('content-type') : '';
    if (isBadImageContentType(ct)) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `不支持的图片 Content-Type：${ct}`);
    }

    const declaredLen = Number(resp.headers?.get?.('content-length') || 0);
    if (Number.isFinite(declaredLen) && declaredLen > maxBytes) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片大小超过上限 ${maxBytes} 字节`);
    }

    const buf = Buffer.from(await resp.arrayBuffer());
    if (buf.length === 0) throw new ContractError(ERROR_CODES.INVALID_PARAMS, '图片内容为空');
    if (buf.length > maxBytes) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片大小超过上限 ${maxBytes} 字节`);
    }

    const magic = detectImageMagic(buf);
    if (!magic) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, '远程响应不是有效图片格式（魔数校验失败）');
    }

    const cleanPath = String(currentUrl).split(/[?#]/)[0];
    const base = path.basename(cleanPath);
    const imageName = base && IMAGE_EXT_TO_MIME[path.extname(base).toLowerCase()] ? base : `image-search${magic.ext}`;

    return {
      buffer: buf,
      mimeType: magic.mimeType,
      ext: magic.ext,
      finalUrl: currentUrl,
      imageName,
    };
  } catch (err) {
    if (err instanceof ContractError) throw err;
    if (err && (err.name === 'AbortError' || /aborted|timeout/i.test(String(err.message)))) {
      throw new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `图片下载超时（${timeoutMs}ms）`, { retryable: true });
    }
    throw new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `下载图片失败：${err?.message || String(err)}`, {
      retryable: true,
    });
  } finally {
    clearTimeout(timer);
  }
}

function isUncPath(value) {
  return /^(\\\\|\/\/)/.test(String(value || ''));
}

function safeRealpathSync(targetPath) {
  const realpathFn = fsSync.realpathSync.native || fsSync.realpathSync;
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

export function isPathWithinDir(realFilePath, dir) {
  if (isUncPath(realFilePath) || isUncPath(dir)) return false;
  const resolvedFile = safeRealpathSync(realFilePath);
  return expandTrustedDirVariants(dir).some((variant) => isLexicalWithinDir(resolvedFile, variant));
}

export async function readSafeLocalImage(
  rawPath,
  { allowedDirs = [], fsObj = fsp, maxBytes = MAX_IMAGE_BYTES } = {},
) {
  const target = String(rawPath || '').trim();
  if (!target) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片路径不能为空');
  }
  if (target.includes('\0')) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '非法本地图片路径');
  }
  if (isUncPath(target)) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片路径不在允许目录范围（Z1688_UPLOAD_DIRS）内');
  }
  if (!path.isAbsolute(target)) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片路径必须是绝对路径');
  }
  if (!Array.isArray(allowedDirs) || allowedDirs.length === 0) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '未配置允许的本地图片目录（Z1688_UPLOAD_DIRS）');
  }

  const abs = path.resolve(target);
  if (isUncPath(abs) || !isWithinAllowedDirsLexical(abs, allowedDirs)) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片路径不在允许目录范围（Z1688_UPLOAD_DIRS）内');
  }

  let realPath = abs;
  if (typeof fsObj.realpath === 'function') {
    try {
      realPath = await fsObj.realpath(abs);
    } catch (err) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `本地图片文件不存在或不可访问：${target}`, {
        cause: err,
      });
    }
  }

  if (isUncPath(realPath) || !isWithinAllowedDirsLexical(realPath, allowedDirs)) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片路径不在允许目录范围（Z1688_UPLOAD_DIRS）内');
  }

  const ext = path.extname(realPath).toLowerCase();
  const expectedMime = IMAGE_EXT_TO_MIME[ext];
  if (!expectedMime) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `不支持的本地图片扩展名：${ext || '(无)'}`);
  }

  if (typeof fsObj.stat === 'function') {
    let stat;
    try {
      stat = await fsObj.stat(realPath);
    } catch (err) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `无法读取本地图片信息：${target}`, { cause: err });
    }
    if (!stat.isFile()) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, '目标路径不是常规文件');
    }
    if (stat.size <= 0) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片文件为空');
    }
    if (stat.size > maxBytes) {
      throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片大小超过上限 ${maxBytes} 字节`);
    }
  }

  const buf = await fsObj.readFile(realPath);
  if (buf.length === 0) throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地图片文件为空');
  if (buf.length > maxBytes) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, `图片大小超过上限 ${maxBytes} 字节`);
  }

  const magic = detectImageMagic(buf);
  if (!magic) {
    throw new ContractError(ERROR_CODES.INVALID_PARAMS, '本地文件不是有效的图片格式（魔数校验失败）');
  }
  if (magic.mimeType !== expectedMime) {
    throw new ContractError(
      ERROR_CODES.INVALID_PARAMS,
      `本地图片扩展名 ${ext} 与文件内容格式 ${magic.mimeType} 不一致`,
    );
  }

  return {
    buffer: buf,
    mimeType: magic.mimeType,
    ext,
    realPath,
    fileName: path.basename(realPath),
  };
}
