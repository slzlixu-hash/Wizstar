/**
 * SSRF 防护（契约 B.6 / D.4）：只允许 https、禁止 userinfo、禁止私网/环回/链路本地地址。
 * 命中的域名若在 wechat.uploadSourceHosts 白名单内（精确匹配，非后缀匹配）则跳过 IP 校验。
 */

import dns from 'node:dns/promises';
import net from 'node:net';
import { CODES, McpError } from '../errors.js';

export async function validateSourceUrl(rawUrl, { allowedHosts = [] } = {}) {
  let url;
  try {
    url = new URL(rawUrl);
  } catch {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, 'URL 不合法', { hint: '只接受绝对 https URL' });
  }

  if (url.protocol !== 'https:') {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, '只允许 https URL', {
      details: { scheme: url.protocol.replace(':', '') },
    });
  }
  if (url.username || url.password) {
    throw new McpError(CODES.URL_NOT_ALLOWED, false, 'URL 不允许携带 userinfo');
  }

  const host = url.hostname.toLowerCase();
  if (allowedHosts.some((item) => item.toLowerCase() === host)) return url;

  const bareHost = host.startsWith('[') && host.endsWith(']') ? host.slice(1, -1) : host;
  if (net.isIP(bareHost)) {
    if (isBlockedAddress(bareHost)) {
      throw new McpError(CODES.URL_NOT_ALLOWED, false, `URL 解析到受限地址：${bareHost}`, {
        hint: '外部服务只允许拉取公网 https 资源；内网地址需显式加入 WXSHOP_UPLOAD_HOSTS',
      });
    }
    return url;
  }

  let addresses;
  try {
    addresses = await dns.lookup(host, { all: true });
  } catch (error) {
    throw new McpError(CODES.SOURCE_UNREACHABLE, true, `URL 域名解析失败：${host}`, { cause: error });
  }

  if (!addresses.length) {
    throw new McpError(CODES.SOURCE_UNREACHABLE, true, `URL 域名无解析结果：${host}`);
  }

  for (const { address } of addresses) {
    if (isBlockedAddress(address)) {
      throw new McpError(CODES.URL_NOT_ALLOWED, false, `URL 解析到受限地址：${address}`, {
        hint: '外部服务只允许拉取公网 https 资源；内网地址需显式加入 WXSHOP_UPLOAD_HOSTS',
      });
    }
  }

  return url;
}

export function isBlockedAddress(address) {
  const family = net.isIP(address);
  if (family === 4) {
    const [a, b] = address.split('.').map(Number);
    if (a === 0 || a === 10 || a === 127) return true;
    if (a === 172 && b >= 16 && b <= 31) return true;
    if (a === 192 && b === 168) return true;
    if (a === 169 && b === 254) return true;
    if (a === 100 && b >= 64 && b <= 127) return true;
    if (a >= 224) return true;
    return false;
  }

  if (family === 6) {
    const bytes = parseIpv6Bytes(address);
    if (!bytes) return true;

    const allZeroPrefix = (endIndex) => {
      for (let i = 0; i < endIndex; i += 1) {
        if (bytes[i] !== 0) return false;
      }
      return true;
    };
    const ipv4At = (offset) =>
      `${bytes[offset]}.${bytes[offset + 1]}.${bytes[offset + 2]}.${bytes[offset + 3]}`;

    // ::/128 (未指定) 与 ::1/128 (环回)
    if (allZeroPrefix(15) && (bytes[15] === 0 || bytes[15] === 1)) return true;

    // fe80::/10 链路本地
    if (bytes[0] === 0xfe && (bytes[1] & 0xc0) === 0x80) return true;

    // fc00::/7 唯一本地地址 (ULA)
    if ((bytes[0] & 0xfe) === 0xfc) return true;

    // ff00::/8 组播
    if (bytes[0] === 0xff) return true;

    // ::ffff:0:0/96 IPv4 映射地址 (含 ::ffff:7f00:1 / 0:0:0:0:0:ffff:7f00:1 / ::ffff:127.0.0.1)
    if (allZeroPrefix(10) && bytes[10] === 0xff && bytes[11] === 0xff) {
      return isBlockedAddress(ipv4At(12));
    }

    // ::ffff:0:0:0/96 IPv4 转换地址
    if (allZeroPrefix(8) && bytes[8] === 0xff && bytes[9] === 0xff && bytes[10] === 0 && bytes[11] === 0) {
      return isBlockedAddress(ipv4At(12));
    }

    // ::/96 IPv4 兼容地址 (含 ::127.0.0.1 / ::7f00:1)
    if (allZeroPrefix(12)) {
      return isBlockedAddress(ipv4At(12));
    }

    // 64:ff9b::/96 NAT64 熟知前缀 (含 64:ff9b::7f00:1)
    if (
      bytes[0] === 0x00 &&
      bytes[1] === 0x64 &&
      bytes[2] === 0xff &&
      bytes[3] === 0x9b &&
      bytes[4] === 0 &&
      bytes[5] === 0 &&
      bytes[6] === 0 &&
      bytes[7] === 0 &&
      bytes[8] === 0 &&
      bytes[9] === 0 &&
      bytes[10] === 0 &&
      bytes[11] === 0
    ) {
      return isBlockedAddress(ipv4At(12));
    }

    // 64:ff9b:1::/48 NAT64 本地使用前缀
    if (
      bytes[0] === 0x00 &&
      bytes[1] === 0x64 &&
      bytes[2] === 0xff &&
      bytes[3] === 0x9b &&
      bytes[4] === 0 &&
      bytes[5] === 0x01
    ) {
      return true;
    }

    return false;
  }

  return true;
}

function parseIpv6Bytes(address) {
  const withoutZone = String(address).split('%')[0];
  const lower = withoutZone.toLowerCase();
  const doubleColonParts = lower.split('::');
  if (doubleColonParts.length > 2) return null;

  const parseSegmentList = (part) => {
    if (!part) return [];
    const tokens = part.split(':');
    const hextets = [];
    for (let i = 0; i < tokens.length; i += 1) {
      const token = tokens[i];
      if (!token) return null;
      if (token.includes('.')) {
        if (i !== tokens.length - 1 || net.isIP(token) !== 4) return null;
        const octets = token.split('.').map(Number);
        hextets.push((octets[0] << 8) | octets[1], (octets[2] << 8) | octets[3]);
      } else {
        if (!/^[0-9a-f]{1,4}$/.test(token)) return null;
        hextets.push(Number.parseInt(token, 16));
      }
    }
    return hextets;
  };

  let allHextets;
  if (doubleColonParts.length === 2) {
    if (doubleColonParts[1] && doubleColonParts[0].includes('.')) return null;
    const left = parseSegmentList(doubleColonParts[0]);
    const right = parseSegmentList(doubleColonParts[1]);
    if (!left || !right) return null;
    const missing = 8 - left.length - right.length;
    if (missing < 1) return null;
    allHextets = [...left, ...new Array(missing).fill(0), ...right];
  } else {
    const left = parseSegmentList(doubleColonParts[0]);
    if (!left || left.length !== 8) return null;
    allHextets = left;
  }

  const bytes = new Uint8Array(16);
  for (let i = 0; i < 8; i += 1) {
    bytes[i * 2] = (allHextets[i] >> 8) & 0xff;
    bytes[i * 2 + 1] = allHextets[i] & 0xff;
  }
  return bytes;
}
