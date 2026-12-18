'use strict';

const $ = (selector) => document.querySelector(selector);

const loginScene = $('#loginScene');
const loginCard = $('#loginCard');
const formPanel = $('.form-panel');
const form = $('#loginForm');
const accountInput = $('#account');
const passwordInput = $('#password');
const rememberInput = $('#remember');
const submitBtn = $('#submitBtn');
const formError = $('#formError');
const toggleEye = $('#toggleEye');
const versionLabel = $('#versionLabel');
const eyeOpen = $('.eye-open');
const eyeOff = $('.eye-off');
let submitting = false;

function setError(message) {
  formError.textContent = message || '';
  formPanel.classList.toggle('has-error', Boolean(message));
}

function setLoading(loading) {
  submitting = loading;
  submitBtn.disabled = loading;
  if (loading) {
    submitBtn.innerHTML = '<span class="spinner"></span><span>登录中…</span>';
  } else {
    submitBtn.innerHTML = '<span class="submit-label">登录</span><svg class="arrow" viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12h13M13 6.5l5.5 5.5-5.5 5.5"/></svg>';
  }
}

function setPasswordVisible(visible) {
  passwordInput.type = visible ? 'text' : 'password';
  eyeOpen.hidden = visible;
  eyeOff.hidden = !visible;
  toggleEye.setAttribute('aria-label', visible ? '隐藏密码' : '显示密码');
  toggleEye.setAttribute('aria-pressed', String(visible));
  passwordInput.focus();
  const end = passwordInput.value.length;
  try { passwordInput.setSelectionRange(end, end); } catch (_) { /* ignore */ }
}

async function restoreCredentials() {
  try {
    const saved = await window.desktop?.loadCredentials();
    if (saved && saved.account) {
      accountInput.value = saved.account;
      passwordInput.value = saved.password || '';
      rememberInput.checked = true;
    }
  } catch (_) {
    // 读取失败时保留演示默认值
  }
}

async function enterApp(user) {
  loginScene.hidden = true;
  document.getElementById('appRoot').hidden = false;
  document.body.classList.add('app-mode');
  setError('');
  try { await window.desktop?.setWindowMode('app'); } catch (_) { /* ignore */ }
  window.DesktopApp?.enter(user);
}

async function leaveApp() {
  window.DesktopApp?.leave();
  document.getElementById('appRoot').hidden = true;
  document.body.classList.remove('app-mode');
  try { await window.desktop?.setWindowMode('login'); } catch (_) { /* ignore */ }
  loginScene.hidden = false;
  passwordInput.focus();
  const end = passwordInput.value.length;
  try { passwordInput.setSelectionRange(end, end); } catch (_) { /* ignore */ }
}

async function handleSubmit(event) {
  event.preventDefault();
  if (submitting) return;
  setError('');
  const account = accountInput.value.trim();
  const password = passwordInput.value;
  if (!account) {
    setError('请输入账号');
    accountInput.focus();
    return;
  }
  if (!password) {
    setError('请输入密码');
    passwordInput.focus();
    return;
  }

  setLoading(true);
  try {
    if (!window.desktop?.login) {
      setError('请在 Electron 中启动，以便连接本机 Wizstar.Api');
      return;
    }
    const result = await window.desktop.login(account, password);
    if (!result?.ok) {
      setError(result?.error || '登录失败，请检查本地服务是否已启动');
      passwordInput.focus();
      passwordInput.select();
      return;
    }
    if (rememberInput.checked) {
      await window.desktop?.saveCredentials(account, password);
    } else {
      await window.desktop?.clearCredentials();
    }
    await enterApp(result.user || { account, name: account });
  } catch (error) {
    setError(error?.message || '登录服务不可用，请稍后重试');
  } finally {
    setLoading(false);
  }
}

async function boot() {
  restoreCredentials();
  try {
    const version = await window.desktop?.version();
    if (version) versionLabel.textContent = `v${version}-electron`;
  } catch (_) {
    // 保持静态版本号
  }
}

toggleEye.addEventListener('click', () => {
  setPasswordVisible(passwordInput.type === 'password');
});

form.addEventListener('submit', handleSubmit);
$('#winMin').addEventListener('click', () => window.desktop?.minimize());
$('#winClose').addEventListener('click', () => window.desktop?.close());

[accountInput, passwordInput].forEach((input) => {
  input.addEventListener('input', () => {
    if (formPanel.classList.contains('has-error')) setError('');
  });
});

window.addEventListener('desktop:logout', async () => {
  try {
    await window.desktop?.logout();
  } catch (_) {
    /* 本地退出不依赖服务端可达 */
  }
  leaveApp();
});

window.desktop?.onAuthExpired?.(() => {
  setError('登录已过期，请重新登录');
  leaveApp();
});

document.addEventListener('click', (event) => {
  const link = event.target?.closest?.('a[target="_blank"][href]');
  if (!link) return;
  const raw = String(link.getAttribute('href') || '').trim();
  const normalized = raw.startsWith('//') ? `https:${raw}` : raw;
  if (!/^https?:\/\//i.test(normalized)) return;
  if (typeof window.desktop?.openExternal === 'function') {
    event.preventDefault();
    window.desktop.openExternal(normalized).catch(() => {});
  }
});

window.enterApp = enterApp;
window.leaveApp = leaveApp;

boot();
