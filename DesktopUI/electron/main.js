'use strict';

const electron = require('electron');
if (!electron.app) {
  console.error(
    [
      'Electron 主进程未拿到 app 对象：当前是以纯 Node 方式运行。',
      '常见原因：环境里设置了 ELECTRON_RUN_AS_NODE=1，或直接用 node 执行了 electron/main.js。',
      '请改用 npm start（scripts/start.js 会清掉该变量并拉起 Electron）。',
    ].join('\n'),
  );
  process.exit(1);
}
const { app, BrowserWindow, ipcMain, safeStorage, shell, screen } = electron;
const fs = require('fs');
const path = require('path');
const {
  callApi,
  registerApiProxy,
  setAuthToken,
  clearAuthToken,
  getAuthToken,
} = require('./api-proxy');

const ROOT = path.join(__dirname, '..');
const captureArg = process.argv.find((arg) => arg.startsWith('--capture='));
const capturePath = captureArg ? captureArg.slice('--capture='.length) : null;
const captureAppArg = process.argv.find((arg) => arg.startsWith('--capture-app='));
const captureAppPath = captureAppArg ? captureAppArg.slice('--capture-app='.length) : null;
const captureTab = (process.argv.find((arg) => arg.startsWith('--app-tab=')) || '').split('=')[1] || null;

const DEFAULT_SETTINGS = {
  mcp: { autoStart: true },
  other: { startPage: 'commander', autoUpdate: true, logLevel: 'info', eyeCare: false, storeScope: '__all__', theme: 'dark' },
};

let win = null;
/** 当前登录用户（含令牌只留在 api-proxy 内存里，渲染层只拿用户信息）。 */
let currentUser = null;

function settingsPath() {
  return path.join(app.getPath('userData'), 'settings.json');
}
function credentialsPath() {
  return path.join(app.getPath('userData'), 'credentials.json');
}
function readJson(file, fallback) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch (_) {
    return fallback;
  }
}
function mergeSettings(stored) {
  if (!stored || typeof stored !== 'object') return null;
  return {
    mcp: { ...DEFAULT_SETTINGS.mcp, ...(stored.mcp || {}) },
    other: { ...DEFAULT_SETTINGS.other, ...(stored.other || {}) },
  };
}
function loadSettings() {
  const stored = readJson(settingsPath(), null);
  if (!stored) return structuredClone(DEFAULT_SETTINGS);
  return mergeSettings(stored) || structuredClone(DEFAULT_SETTINGS);
}
function saveSettings(input) {
  if (!input || typeof input !== 'object') return { ok: false, error: '无效设置' };
  // 大模型配置与 API Key 由 Wizstar.Api 管理；这里只落桌面端本地偏好。
  const payload = {
    mcp: { ...DEFAULT_SETTINGS.mcp, ...(input.mcp || {}) },
    other: { ...DEFAULT_SETTINGS.other, ...(input.other || {}) },
    updatedAt: new Date().toISOString(),
  };
  try {
    fs.mkdirSync(path.dirname(settingsPath()), { recursive: true });
    fs.writeFileSync(settingsPath(), JSON.stringify(payload, null, 2), 'utf8');
    return { ok: true, updatedAt: payload.updatedAt };
  } catch (error) {
    return { ok: false, error: error.message || '写入失败' };
  }
}

function loadCredentials() {
  if (!safeStorage.isEncryptionAvailable()) return null;
  try {
    const payload = JSON.parse(fs.readFileSync(credentialsPath(), 'utf8'));
    if (!payload?.blob) return null;
    const parsed = JSON.parse(safeStorage.decryptString(Buffer.from(payload.blob, 'base64')));
    if (!parsed || typeof parsed.account !== 'string') return null;
    return { account: parsed.account, password: String(parsed.password || '') };
  } catch (_) {
    return null;
  }
}
function saveCredentials(account, password) {
  if (!safeStorage.isEncryptionAvailable()) return false;
  try {
    const blob = safeStorage.encryptString(JSON.stringify({ account, password })).toString('base64');
    fs.mkdirSync(path.dirname(credentialsPath()), { recursive: true });
    fs.writeFileSync(credentialsPath(), JSON.stringify({ blob, savedAt: new Date().toISOString() }), 'utf8');
    return true;
  } catch (_) {
    return false;
  }
}
function clearCredentials() {
  try {
    fs.rmSync(credentialsPath(), { force: true });
    return true;
  } catch (_) {
    return false;
  }
}

function createWindow() {
  win = new BrowserWindow({
    width: 1048,
    height: 538,
    minWidth: 980,
    minHeight: 520,
    show: false,
    frame: false,
    backgroundColor: '#07080b',
    title: 'MAF Commerce OS',
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: false,
    },
  });

  win.setMenuBarVisibility(false);
  win.loadFile(path.join(ROOT, 'renderer', 'index.html'));
  win.once('ready-to-show', () => {
    if (!capturePath) win.maximize();
    win.show();

    if (capturePath) {
      setTimeout(async () => {
        try {
          const image = await win.webContents.capturePage();
          fs.mkdirSync(path.dirname(path.resolve(capturePath)), { recursive: true });
          fs.writeFileSync(path.resolve(capturePath), image.toPNG());
        } catch (error) {
          console.error('capture failed', error);
        } finally {
          app.quit();
        }
      }, 1200);
    }

    if (captureAppPath) {
      setTimeout(async () => {
        try {
          await win.webContents.executeJavaScript(`enterApp({ account: 'admin', name: '管理员' })`);
          await new Promise((resolve) => setTimeout(resolve, 1600));
          if (captureTab) {
            await win.webContents.executeJavaScript(`window.DesktopApp?.showSettingsTab(${JSON.stringify(captureTab)})`);
            await new Promise((resolve) => setTimeout(resolve, 700));
          }
          const image = await win.webContents.capturePage();
          fs.mkdirSync(path.dirname(path.resolve(captureAppPath)), { recursive: true });
          fs.writeFileSync(path.resolve(captureAppPath), image.toPNG());
        } catch (error) {
          console.error('capture app failed', error);
        } finally {
          app.quit();
        }
      }, 1200);
    }
  });

  win.on('closed', () => {
    win = null;
  });
  win.webContents.setWindowOpenHandler(({ url }) => {
    const safeUrl = parseSafeExternalHttpUrl(url);
    if (safeUrl) {
      shell.openExternal(safeUrl).catch((err) => console.error('openExternal failed', err));
    }
    return { action: 'deny' };
  });
  win.webContents.on('will-navigate', (event, url) => {
    if (!url.startsWith('file://')) {
      event.preventDefault();
      const safeUrl = parseSafeExternalHttpUrl(url);
      if (safeUrl) {
        shell.openExternal(safeUrl).catch((err) => console.error('openExternal failed', err));
      }
    }
  });
}

function parseSafeExternalHttpUrl(rawUrl) {
  const text = String(rawUrl || '').trim();
  if (!text) return null;
  try {
    const parsed = new URL(text);
    return parsed.protocol === 'http:' || parsed.protocol === 'https:' ? parsed.href : null;
  } catch {
    return null;
  }
}

function setupIpc() {
  registerApiProxy(ipcMain, {
    onUnauthorized: () => {
      clearAuthToken();
      currentUser = null;
      if (win && !win.isDestroyed()) win.webContents.send('auth:expired');
    },
  });

  ipcMain.handle('auth:login', async (_event, account, password) => {
    const username = String(account || '').trim();
    const secret = String(password || '');
    if (!username || !secret) {
      return { ok: false, error: '请输入账号和密码' };
    }

    const response = await callApi('POST', '/api/auth/login', { username, password: secret });
    const body = response?.body;
    if (!response?.ok || !body || body.success !== true) {
      const message =
        body?.error?.message ||
        response?.error ||
        (response?.status === 401 ? '账号或密码错误' : '登录失败，请检查本地服务是否已启动');
      return { ok: false, status: response?.status || 0, error: message };
    }

    const data = body.data || {};
    if (!data.token) {
      return { ok: false, error: '登录响应缺少令牌，请检查 Wizstar.Api 版本' };
    }

    setAuthToken(data.token);
    currentUser = data.user || { username };
    return {
      ok: true,
      user: {
        id: data.user?.id || null,
        account: data.user?.username || username,
        name: data.user?.displayName || username,
        role: data.user?.role || '',
        avatar: data.user?.avatar || null,
        expiresAt: data.expiresAt || null,
      },
    };
  });

  ipcMain.handle('auth:logout', async () => {
    const hadToken = !!getAuthToken();
    // 令牌无状态：先本地清掉，保证离线也能立即退出；服务端注销异步补发。
    clearAuthToken();
    currentUser = null;
    if (hadToken) {
      callApi('POST', '/api/auth/logout', {}).catch(() => {
        /* 服务端不可达不影响本地退出 */
      });
    }
    return { ok: true };
  });

  ipcMain.handle('auth:me', () => ({ ok: !!currentUser, user: currentUser }));

  ipcMain.handle('auth:load-credentials', () => loadCredentials());
  ipcMain.handle('auth:save-credentials', (_event, account, password) => saveCredentials(String(account || ''), String(password || '')));
  ipcMain.handle('auth:clear-credentials', () => clearCredentials());

  ipcMain.handle('settings:load', () => loadSettings());
  ipcMain.handle('settings:save', (_event, settings) => saveSettings(settings));
  ipcMain.handle('settings:data-dir', () => app.getPath('userData'));

  ipcMain.handle('win:mode', (_event, mode) => {
    if (!win) return false;
    if (mode === 'app') {
      win.setMinimumSize(1180, 700);
      if (!win.isMaximized()) {
        const area = screen.getPrimaryDisplay().workAreaSize;
        win.setSize(Math.min(1440, area.width - 80), Math.min(900, area.height - 80));
        win.center();
      }
    } else {
      win.setMinimumSize(980, 520);
    }
    if (!win.isMaximized()) win.maximize();
    return true;
  });
  ipcMain.handle('win:minimize', () => win?.minimize());
  ipcMain.handle('win:maximize', () => {
    if (!win) return;
    if (win.isMaximized()) win.unmaximize();
    else win.maximize();
  });
  ipcMain.handle('win:close', () => win?.close());
  ipcMain.handle('app:version', () => app.getVersion());
  ipcMain.handle('shell:open-path', async (_event, target) => {
    if (!target) return { ok: false, error: '缺少路径' };
    const result = await shell.openPath(path.resolve(String(target)));
    return result ? { ok: false, error: result } : { ok: true };
  });
  ipcMain.handle('shell:open-external', async (_event, rawUrl) => {
    const safeUrl = parseSafeExternalHttpUrl(rawUrl);
    if (!safeUrl) return { ok: false, error: '仅允许打开 http/https 外链' };
    await shell.openExternal(safeUrl);
    return { ok: true };
  });
}

const gotLock = app.requestSingleInstanceLock();
if (!gotLock) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (win) {
      if (win.isMinimized()) win.restore();
      win.focus();
    }
  });

  app.whenReady().then(() => {
    setupIpc();
    createWindow();
    app.on('activate', () => {
      if (BrowserWindow.getAllWindows().length === 0) createWindow();
    });
  });

  app.on('window-all-closed', () => {
    if (process.platform !== 'darwin') app.quit();
  });
}
