'use strict';

const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('desktop', {
  // 登录 / 退出：主进程持有 Wizstar.Api 令牌，渲染层只拿用户信息
  login: (account, password) => ipcRenderer.invoke('auth:login', account, password),
  logout: () => ipcRenderer.invoke('auth:logout'),
  me: () => ipcRenderer.invoke('auth:me'),
  onAuthExpired: (callback) => {
    if (typeof callback !== 'function') return;
    ipcRenderer.on('auth:expired', () => callback());
  },

  loadCredentials: () => ipcRenderer.invoke('auth:load-credentials'),
  saveCredentials: (account, password) => ipcRenderer.invoke('auth:save-credentials', account, password),
  clearCredentials: () => ipcRenderer.invoke('auth:clear-credentials'),

  // 真实业务接口代理：主进程校验 /api/ 路径并注入 Bearer 令牌
  apiGet: (path) => ipcRenderer.invoke('api:get', path),
  apiRequest: (method, path, body) => ipcRenderer.invoke('api:request', { method, path, body: body === undefined ? null : body }),
  apiMedia: (path) => ipcRenderer.invoke('api:media', path),

  settingsLoad: () => ipcRenderer.invoke('settings:load'),
  settingsSave: (settings) => ipcRenderer.invoke('settings:save', settings),
  dataDir: () => ipcRenderer.invoke('settings:data-dir'),
  openPath: (target) => ipcRenderer.invoke('shell:open-path', target),
  openExternal: (url) => ipcRenderer.invoke('shell:open-external', url),

  setWindowMode: (mode) => ipcRenderer.invoke('win:mode', mode),
  minimize: () => ipcRenderer.invoke('win:minimize'),
  maximize: () => ipcRenderer.invoke('win:maximize'),
  close: () => ipcRenderer.invoke('win:close'),
  version: () => ipcRenderer.invoke('app:version'),
});
