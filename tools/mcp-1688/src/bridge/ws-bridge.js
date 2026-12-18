'use strict';

import crypto from 'node:crypto';
import { EXTENSION } from '../config.js';
import { SERVER_INFO } from '../core/envelope.js';
import { ContractError, ERROR_CODES, normalizeUpstreamError } from '../core/errors.js';
import { isLoopbackAddress } from '../http/auth.js';

const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11';

export const ALLOWED_HOSTS = Object.freeze(['1688.com', 'alicdn.com', 'taobao.com']);
const ALLOWED_HOST_RE = /^(?:[a-z0-9-]+\.)*(?:1688\.com|alicdn\.com|taobao\.com)$/i;
const COOLDOWN_BYPASS_ACTIONS = new Set(['reload_extension', 'RELOAD_EXTENSION', 'ping', 'PING', 'check_status']);

export function isAllowedHost(rawUrl) {
  if (!rawUrl || typeof rawUrl !== 'string') return false;
  try {
    const u = new URL(rawUrl);
    if (u.protocol !== 'https:') return false;
    return ALLOWED_HOST_RE.test(u.hostname);
  } catch {
    return false;
  }
}

function isAllowedOrigin(origin) {
  const value = String(origin || '').trim();
  if (value === '') return true;
  if (/^chrome-extension:\/\//i.test(value)) return true;
  if (/^http:\/\/(?:127\.0\.0\.1|localhost)(?::\d+)?$/i.test(value)) return true;
  return false;
}

export function encodeFrame(opcode, payload) {
  const body = Buffer.isBuffer(payload) ? payload : Buffer.from(String(payload ?? ''), 'utf8');
  const len = body.length;
  let header;
  if (len < 126) {
    header = Buffer.alloc(2);
    header[1] = len;
  } else if (len < 65536) {
    header = Buffer.alloc(4);
    header[1] = 126;
    header.writeUInt16BE(len, 2);
  } else {
    header = Buffer.alloc(10);
    header[1] = 127;
    header.writeBigUInt64BE(BigInt(len), 2);
  }
  header[0] = 0x80 | (opcode & 0x0f);
  return Buffer.concat([header, body]);
}

export function encodeText(obj) {
  return encodeFrame(0x1, JSON.stringify(obj));
}

export class FrameDecoder {
  constructor(maxFrameBytes = EXTENSION.maxFrameBytes) {
    this.maxFrameBytes = maxFrameBytes;
    this.buffer = Buffer.alloc(0);
    this.fragments = [];
    this.fragmentBytes = 0;
    this.fragmentOpcode = 0;
  }

  push(chunk) {
    if (!chunk || chunk.length === 0) return [];
    this.buffer = this.buffer.length ? Buffer.concat([this.buffer, chunk]) : Buffer.from(chunk);
    const messages = [];
    for (;;) {
      const frame = this.readOne();
      if (!frame) break;
      const result = this.consume(frame);
      if (result) messages.push(result);
    }
    return messages;
  }

  readOne() {
    const buf = this.buffer;
    if (buf.length < 2) return null;
    const b0 = buf[0];
    const b1 = buf[1];
    const fin = (b0 & 0x80) !== 0;
    const opcode = b0 & 0x0f;
    const masked = (b1 & 0x80) !== 0;
    let len = b1 & 0x7f;
    let offset = 2;

    if (len === 126) {
      if (buf.length < offset + 2) return null;
      len = buf.readUInt16BE(offset);
      offset += 2;
    } else if (len === 127) {
      if (buf.length < offset + 8) return null;
      const big = buf.readBigUInt64BE(offset);
      if (big > BigInt(this.maxFrameBytes)) throw new Error('WS 帧超过大小上限');
      len = Number(big);
      offset += 8;
    }
    if (len > this.maxFrameBytes) throw new Error('WS 帧超过大小上限');

    let maskKey = null;
    if (masked) {
      if (buf.length < offset + 4) return null;
      maskKey = buf.subarray(offset, offset + 4);
      offset += 4;
    }
    if (buf.length < offset + len) return null;

    const payload = Buffer.from(buf.subarray(offset, offset + len));
    if (masked) {
      for (let i = 0; i < payload.length; i += 1) {
        payload[i] ^= maskKey[i % 4];
      }
    }
    this.buffer = buf.subarray(offset + len);
    return { fin, opcode, payload, masked };
  }

  consume(frame) {
    const { opcode, fin, payload } = frame;
    if (opcode === 0x8) return { control: 'close', payload };
    if (opcode === 0x9) return { control: 'ping', payload };
    if (opcode === 0xa) return { control: 'pong', payload };

    if (opcode === 0x0) {
      if (!this.fragments.length) {
        throw new Error('收到孤立的 WS 续传帧');
      }
      this.fragmentBytes += payload.length;
      if (this.fragmentBytes > this.maxFrameBytes) {
        this.fragments = [];
        this.fragmentBytes = 0;
        this.fragmentOpcode = 0;
        throw new Error('WS 消息超过大小上限');
      }
      this.fragments.push(payload);
      if (!fin) return null;
      const full = Buffer.concat(this.fragments, this.fragmentBytes);
      this.fragments = [];
      this.fragmentBytes = 0;
      const msgOpcode = this.fragmentOpcode;
      this.fragmentOpcode = 0;
      return this.decodeMessage(msgOpcode, full);
    }

    if (opcode === 0x1 || opcode === 0x2) {
      if (!fin) {
        if (payload.length > this.maxFrameBytes) {
          this.fragments = [];
          this.fragmentBytes = 0;
          this.fragmentOpcode = 0;
          throw new Error('WS 消息超过大小上限');
        }
        this.fragmentOpcode = opcode;
        this.fragments = [payload];
        this.fragmentBytes = payload.length;
        return null;
      }
      return this.decodeMessage(opcode, payload);
    }
    return null;
  }

  decodeMessage(opcode, payload) {
    if (opcode !== 0x1) return { binary: payload };
    const text = payload.toString('utf8');
    try {
      return { json: JSON.parse(text) };
    } catch {
      return { text };
    }
  }
}

const URL_PARAM_KEYS = ['url', 'searchUrl', 'warmupUrl', 'probeUrl', 'signinUrl', 'checkUrl', 'detailUrl', 'endpoint'];

function assertAllowedParams(params) {
  if (!params || typeof params !== 'object') return;
  for (const key of URL_PARAM_KEYS) {
    const val = params[key];
    if (typeof val === 'string' && val.trim()) {
      if (!isAllowedHost(val.trim())) {
        throw new ContractError(
          ERROR_CODES.PERMISSION_DENIED,
          `扩展桥接域名白名单拒绝（${key}）：仅允许 1688.com / alicdn.com / taobao.com HTTPS 地址`,
          { retryable: false, data: { field: key, url: val.slice(0, 200) } },
        );
      }
    }
  }
}

function toBridgeContractError(rawErr) {
  if (rawErr instanceof ContractError) return rawErr;
  if (rawErr && typeof rawErr === 'object' && !(rawErr instanceof Error)) {
    const code = Number(rawErr.code);
    const msg = String(rawErr.message || '扩展执行失败');
    const details = rawErr.details ?? rawErr.data ?? null;
    if (code === ERROR_CODES.AUTH_FAILED || /risk_control|punish|滑块|x5secdata|not_logged_in/i.test(msg)) {
      return new ContractError(ERROR_CODES.AUTH_FAILED, msg, { retryable: false, data: details });
    }
    if (code === ERROR_CODES.INVALID_PARAMS) {
      return new ContractError(ERROR_CODES.INVALID_PARAMS, msg, { retryable: false, data: details });
    }
    if (code === ERROR_CODES.PERMISSION_DENIED) {
      return new ContractError(ERROR_CODES.PERMISSION_DENIED, msg, { retryable: false, data: details });
    }
    if (code === ERROR_CODES.BUSINESS_REJECTED) {
      return new ContractError(ERROR_CODES.BUSINESS_REJECTED, msg, { retryable: false, data: details });
    }
    if (code === ERROR_CODES.UPSTREAM_NETWORK) {
      return new ContractError(ERROR_CODES.UPSTREAM_NETWORK, msg, {
        retryable: rawErr.retryable !== false,
        data: details,
      });
    }
    return normalizeUpstreamError(new Error(msg));
  }
  return normalizeUpstreamError(rawErr);
}

export function createBridge(options = {}) {
  const wsPath = options.wsPath || EXTENSION.wsPath;
  const helloTimeoutMs = options.helloTimeoutMs ?? EXTENSION.helloTimeoutMs;
  const heartbeatMs = options.heartbeatMs ?? EXTENSION.heartbeatMs;
  const idleTimeoutMs = options.idleTimeoutMs ?? EXTENSION.idleTimeoutMs;
  const maxFrameBytes = options.maxFrameBytes ?? EXTENSION.maxFrameBytes;
  const defaultTimeoutMs = options.defaultTimeoutMs ?? EXTENSION.defaultTimeoutMs;
  const pageCooldownMs = options.pageCooldownMs ?? 0;
  const logger = options.logger || console;
  const onEvent = typeof options.onEvent === 'function' ? options.onEvent : null;
  const stateListeners = new Set();
  if (typeof options.onStateChange === 'function') {
    stateListeners.add(options.onStateChange);
  }

  let socket = null;
  let decoder = new FrameDecoder(maxFrameBytes);
  let generation = 0;
  let channelToken = null;
  let helloed = false;
  let helloTimer = null;
  let heartbeatTimer = null;
  let watchdogTimer = null;
  let lastSeenAt = 0;
  let connectedAt = 0;
  let lastCmdFinishedAt = 0;
  let clientInfo = null;
  let running = null;
  let queue = [];
  let closed = false;
  let draining = false;
  const pending = new Map();

  function state() {
    const connected = Boolean(socket && !socket.destroyed && helloed);
    return {
      connected,
      clientCount: connected ? 1 : 0,
      clientId: connected && clientInfo ? clientInfo.clientId : null,
      extensionVersion: connected && clientInfo ? clientInfo.extensionVersion : null,
      lastSeenAt: lastSeenAt ? new Date(lastSeenAt).toISOString() : null,
      connectedAt: connected && connectedAt ? new Date(connectedAt).toISOString() : null,
      reason: connected
        ? null
        : socket && !socket.destroyed
          ? '等待扩展 HELLO 握手'
          : '扩展未连接（请在 ego://extensions 加载 tools/mcp-1688/extension）',
      wsPath,
      tabs: connected && clientInfo ? clientInfo.tabs : [],
      pending: pending.size,
      queued: queue.length,
      running: running ? running.action : null,
      generation,
    };
  }

  function notifyStateChange() {
    const snapshot = state();
    for (const fn of stateListeners) {
      try {
        fn(snapshot);
      } catch {
        /* ignore listener errors */
      }
    }
  }

  function onStateChange(fn) {
    if (typeof fn !== 'function') return () => {};
    stateListeners.add(fn);
    return () => stateListeners.delete(fn);
  }

  function rawSend(frame) {
    if (!socket || socket.destroyed) return false;
    try {
      socket.write(frame);
      return true;
    } catch {
      return false;
    }
  }

  function sendJson(obj) {
    return rawSend(encodeText(obj));
  }

  function rejectItem(item, err) {
    if (item.timer) clearTimeout(item.timer);
    pending.delete(item.commandId);
    item.reject(err);
  }

  function teardown(reason = '连接断开') {
    const wasConnectedOrActive = Boolean(socket || helloed || pending.size || queue.length);
    generation += 1;
    if (helloTimer) {
      clearTimeout(helloTimer);
      helloTimer = null;
    }
    if (heartbeatTimer) {
      clearInterval(heartbeatTimer);
      heartbeatTimer = null;
    }
    if (watchdogTimer) {
      clearInterval(watchdogTimer);
      watchdogTimer = null;
    }
    helloed = false;
    channelToken = null;
    clientInfo = null;
    connectedAt = 0;
    lastSeenAt = 0;
    decoder = new FrameDecoder(maxFrameBytes);

    const err = new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `扩展探针连接断开：${reason}`, {
      retryable: true,
      data: { reason, generation },
    });
    for (const item of [...pending.values()]) {
      rejectItem(item, err);
    }
    for (const item of queue) {
      rejectItem(item, err);
    }
    queue = [];
    running = null;

    const oldSocket = socket;
    socket = null;
    if (oldSocket && !oldSocket.destroyed) {
      try {
        oldSocket.end();
      } catch {
        /* ignore */
      }
    }
    if (wasConnectedOrActive) notifyStateChange();
  }

  async function drain() {
    if (draining || running || !helloed || queue.length === 0) return;
    draining = true;
    try {
      while (!running && helloed && queue.length > 0) {
        const item = queue.shift();
        const bypassCooldown = item.bypassCooldown || COOLDOWN_BYPASS_ACTIONS.has(item.action);
        if (!bypassCooldown && pageCooldownMs > 0 && lastCmdFinishedAt > 0) {
          const waitMs = pageCooldownMs - (Date.now() - lastCmdFinishedAt);
          if (waitMs > 0) {
            await new Promise((r) => setTimeout(r, waitMs));
          }
          if (!helloed || item.generationSnapshot !== generation) {
            if (pending.has(item.commandId)) {
              rejectItem(
                item,
                new ContractError(ERROR_CODES.UPSTREAM_NETWORK, '扩展探针连接已重置，指令作废', {
                  retryable: true,
                }),
              );
            }
            continue;
          }
        }

        const cmdGen = generation;
        running = { commandId: item.commandId, action: item.action, generation: cmdGen, bypassCooldown };

        item.timer = setTimeout(() => {
          const activeItem = pending.get(item.commandId);
          if (running && running.commandId === item.commandId) {
            running = null;
          }
          if (activeItem) {
            sendJson({ type: 'ABORT', commandId: item.commandId, generation: cmdGen, reason: 'timeout' });
            rejectItem(
              activeItem,
              new ContractError(ERROR_CODES.UPSTREAM_NETWORK, `扩展指令超时（${item.timeoutMs}ms）：${item.action}`, {
                retryable: true,
                data: { action: item.action, commandId: item.commandId },
              }),
            );
          }
          drain();
        }, item.timeoutMs);
        item.timer.unref?.();

        const sent = sendJson({
          type: 'CMD',
          commandId: item.commandId,
          generation: cmdGen,
          action: item.action,
          params: item.params || {},
          timeoutMs: item.timeoutMs,
        });
        if (!sent) {
          running = null;
          rejectItem(
            item,
            new ContractError(ERROR_CODES.UPSTREAM_NETWORK, '指令发送失败：扩展探针连接不可写', { retryable: true }),
          );
          continue;
        }
        break;
      }
    } finally {
      draining = false;
    }
  }

  function onFrame(msg) {
    lastSeenAt = Date.now();
    if (msg.control === 'ping') {
      rawSend(encodeFrame(0xa, msg.payload));
      return;
    }
    if (msg.control === 'pong') return;
    if (msg.control === 'close') {
      rawSend(encodeFrame(0x8, msg.payload && msg.payload.length ? msg.payload.subarray(0, 2) : Buffer.alloc(0)));
      teardown('探针主动关闭连接');
      return;
    }
    if (!msg.json || typeof msg.json !== 'object') return;

    const m = msg.json;
    const type = String(m.type || '');

    if (!helloed) {
      if (
        type !== 'HELLO' ||
        !channelToken ||
        m.channelToken !== channelToken ||
        (m.generation !== undefined && Number(m.generation) !== generation)
      ) {
        teardown('channelToken 握手失败');
        return;
      }
      helloed = true;
      if (helloTimer) {
        clearTimeout(helloTimer);
        helloTimer = null;
      }
      connectedAt = Date.now();
      clientInfo = {
        clientId: m.clientId ? String(m.clientId) : 'unknown',
        extensionVersion: m.extensionVersion ? String(m.extensionVersion) : m.version ? String(m.version) : null,
        tabs: Array.isArray(m.tabs) ? m.tabs.slice(0, 20) : [],
        url: m.url ? String(m.url) : null,
        loggedIn: Boolean(m.loggedIn),
      };
      sendJson({
        type: 'HELLO_ACK',
        generation,
        heartbeatMs,
        config: {
          cooldownMs: pageCooldownMs,
          allowedHosts: [...ALLOWED_HOSTS],
        },
      });
      logger.info?.(`[mcp-1688] 扩展探针已连接 clientId=${clientInfo.clientId} version=${clientInfo.extensionVersion || '-'}`);
      notifyStateChange();
      drain();
      return;
    }

    if (m.generation !== undefined && Number(m.generation) !== generation) {
      return;
    }

    if (type === 'PING') {
      sendJson({ type: 'PONG', generation, ts: m.ts ?? Date.now() });
      return;
    }
    if (type === 'PONG') return;

    if (type === 'RESULT' || type === 'ERROR') {
      const commandId = String(m.commandId || '');
      const item = pending.get(commandId);
      if (!item || item.generation !== generation) return;
      clearTimeout(item.timer);
      pending.delete(commandId);
      const bypass = item.bypassCooldown || COOLDOWN_BYPASS_ACTIONS.has(item.action);
      if (!bypass) lastCmdFinishedAt = Date.now();
      if (running && running.commandId === commandId) running = null;

      if (type === 'ERROR') {
        item.reject(toBridgeContractError(m.error));
      } else {
        item.resolve(m.payload !== undefined ? m.payload : m.data !== undefined ? m.data : null);
      }
      drain();
      return;
    }

    if (type === 'EVENT') {
      let changed = false;
      if (clientInfo) {
        if (m.event === 'tabs_updated' && Array.isArray(m.data?.tabs)) {
          clientInfo.tabs = m.data.tabs.slice(0, 20);
          changed = true;
        } else if (m.event === 'login' && m.data && typeof m.data.loggedIn === 'boolean') {
          clientInfo.loggedIn = m.data.loggedIn;
          changed = true;
        }
      }
      if (changed) notifyStateChange();
      if (onEvent) {
        try {
          onEvent(m);
        } catch (e) {
          logger.warn?.('[mcp-1688] bridge onEvent 异常：', e?.message || e);
        }
      }
    }
  }

  function handleUpgrade(req, sock, head) {
    const pathname = (() => {
      try {
        return new URL(req.url || '/', 'http://127.0.0.1').pathname;
      } catch {
        return null;
      }
    })();

    if (pathname !== wsPath) {
      sock.write('HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n');
      sock.destroy();
      return;
    }

    if (!isLoopbackAddress(req.socket?.remoteAddress)) {
      sock.write('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
      sock.destroy();
      return;
    }

    if (!isAllowedOrigin(req.headers?.origin)) {
      sock.write('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
      sock.destroy();
      return;
    }

    const key = req.headers?.['sec-websocket-key'];
    const upgrade = String(req.headers?.upgrade || '').toLowerCase();
    const version = String(req.headers?.['sec-websocket-version'] || '');
    if (!key || upgrade !== 'websocket' || version !== '13') {
      sock.write('HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n');
      sock.destroy();
      return;
    }

    if (socket) {
      teardown('探针重连，旧代际作废');
    }

    const accept = crypto.createHash('sha1').update(String(key) + WS_GUID).digest('base64');
    sock.write(
      'HTTP/1.1 101 Switching Protocols\r\n' +
        'Upgrade: websocket\r\n' +
        'Connection: Upgrade\r\n' +
        `Sec-WebSocket-Accept: ${accept}\r\n\r\n`,
    );

    sock.setNoDelay?.(true);
    socket = sock;
    decoder = new FrameDecoder(maxFrameBytes);
    helloed = false;
    generation += 1;
    channelToken = crypto.randomBytes(24).toString('base64url');
    lastSeenAt = Date.now();
    const sockGen = generation;

    sock.on('data', (chunk) => {
      if (socket !== sock) return;
      try {
        const messages = decoder.push(chunk);
        for (const msg of messages) onFrame(msg);
      } catch (e) {
        logger.warn?.('[mcp-1688] WS 帧解码失败：', e?.message || e);
        teardown(`帧解析异常：${e?.message || e}`);
      }
    });
    sock.on('error', (e) => {
      if (socket !== sock) return;
      logger.warn?.('[mcp-1688] WS 连接异常：', e?.message || e);
      teardown('探针连接异常');
    });
    sock.on('close', () => {
      if (socket !== sock) return;
      teardown('探针连接关闭');
    });

    sendJson({
      type: 'CHALLENGE',
      channelToken,
      generation: sockGen,
      helloTimeoutMs,
      server: SERVER_INFO,
    });

    if (head && head.length) {
      try {
        const messages = decoder.push(head);
        for (const msg of messages) onFrame(msg);
      } catch (e) {
        logger.warn?.('[mcp-1688] WS head 帧解析失败：', e?.message || e);
        teardown(`帧解析异常：${e?.message || e}`);
        return;
      }
    }

    helloTimer = setTimeout(() => {
      if (socket === sock && !helloed) teardown('HELLO 握手超时');
    }, helloTimeoutMs);
    helloTimer.unref?.();

    heartbeatTimer = setInterval(() => {
      if (socket !== sock || sock.destroyed) return;
      sendJson({ type: 'PING', generation: sockGen, ts: Date.now() });
    }, heartbeatMs);
    heartbeatTimer.unref?.();

    watchdogTimer = setInterval(() => {
      if (socket === sock && lastSeenAt && Date.now() - lastSeenAt > idleTimeoutMs) {
        teardown('探针心跳超时（MV3 SW 可能已挂起）');
      }
    }, Math.min(5_000, Math.max(20, Math.floor(idleTimeoutMs / 3))));
    watchdogTimer.unref?.();

    notifyStateChange();
  }

  function call(action, params = {}, opts = {}) {
    if (closed) {
      return Promise.reject(new ContractError(ERROR_CODES.UPSTREAM_NETWORK, '扩展桥接已关闭', { retryable: true }));
    }
    try {
      assertAllowedParams(params);
    } catch (e) {
      return Promise.reject(e);
    }
    if (!socket || socket.destroyed || !helloed) {
      return Promise.reject(
        new ContractError(
          ERROR_CODES.UPSTREAM_NETWORK,
          '1688 ego 浏览器探针未连接：请在 ego://extensions 加载 d:\\WorkCode\\Wizstar\\tools\\mcp-1688\\extension 并打开已登录的 1688 页面',
          { retryable: true, data: { transport: 'extension', extensionConnected: false } },
        ),
      );
    }

    const commandId = `cmd-${crypto.randomBytes(10).toString('hex')}`;
    const timeoutMs = Number.isFinite(opts.timeoutMs) && opts.timeoutMs > 0 ? opts.timeoutMs : defaultTimeoutMs;
    const bypassCooldown = Boolean(opts.bypassCooldown) || COOLDOWN_BYPASS_ACTIONS.has(action);

    return new Promise((resolve, reject) => {
      const item = {
        commandId,
        action: String(action),
        params,
        timeoutMs,
        bypassCooldown,
        generation: generation,
        generationSnapshot: generation,
        resolve,
        reject,
        timer: null,
      };
      pending.set(commandId, item);
      queue.push(item);
      drain();
    });
  }

  function close() {
    closed = true;
    teardown('服务关闭');
  }

  return {
    wsPath,
    handleUpgrade,
    call,
    send: (action, params, timeoutMs) => call(action, params, typeof timeoutMs === 'number' ? { timeoutMs } : timeoutMs),
    state,
    onStateChange,
    close,
    get generation() {
      return generation;
    },
  };
}
