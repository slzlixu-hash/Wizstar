'use strict';

/**
 * 主窗口内嵌的 Agent 操作界面（#/agent-ops?agent=scout）。
 *
 * 设计口径：点 Agent 不再弹出独立 BrowserWindow，操作界面直接显示在主窗口内容区；
 * 左侧全局菜单由主窗口那套图标轨道承担，本页只渲染「草稿顶栏 + 主区 + 右栏」。
 *
 * 为什么不用 iframe：Electron 在 sandbox + contextIsolation 下，preload 的
 * contextBridge 不会注入到子 frame，iframe 内拿不到 window.workbench，整页会掉成离线态。
 * 因此改为同文档挂载，复用主窗口的 API 桥、WB.data 与登录态。
 *
 * 为什么要重新执行 commander.js：该模块把 AGENT_KEY / IS_SCOUT / AGENT_BASE 作为
 * 模块级常量（共 70+ 处引用），切换 Agent 时必须重新执行 IIFE 才能换身份与布局。
 * 它没有 document/window 级全局监听，事件只绑在自己的 .cmd-page 节点上，
 * 旧 DOM 被替换后监听随之销毁，重复执行是安全的。
 */
(function () {
  const WB = window.WB;
  const pages = (WB.pages = WB.pages || {});

  const SCRIPT_ID = 'wb-commander-script';
  const SCRIPT_SRC = 'js/pages/commander.js';

  const AGENT_NAMES = {
    commander: '指挥官',
    scout: '选品专家',
    sourcing: '供应链专家',
    creative: '内容创作',
    publisher: '上架专家',
    analyst: '数据分析师',
  };

  function agentKeyFromHash() {
    const raw = (location.hash || '').replace(/^#\/?/, '');
    const pos = raw.indexOf('?');
    const query = pos >= 0 ? raw.slice(pos + 1) : '';
    let key = 'commander';
    try {
      key = new URLSearchParams(query).get('agent') || 'commander';
    } catch (_) {
      key = 'commander';
    }
    return String(key).trim().toLowerCase() || 'commander';
  }

  /** 重新执行 commander.js，让模块常量按新 agent key 重新计算，并拿到全新的 state。 */
  function reloadCommander(onReady) {
    const old = document.getElementById(SCRIPT_ID);
    if (old) old.remove();

    const script = document.createElement('script');
    script.id = SCRIPT_ID;
    script.src = SCRIPT_SRC;
    script.async = false;

    let settled = false;
    const finish = (err) => {
      if (settled) return;
      settled = true;
      onReady(err || null);
    };

    script.onload = () => finish(null);
    script.onerror = () => finish(new Error('Agent 操作界面脚本加载失败'));
    // file:// 下极端情况的兜底：脚本已执行但 onload 未回时不要留白屏
    window.setTimeout(() => {
      if (!settled && (WB.commanderPage || WB.agentOpsPage)) finish(null);
    }, 1200);

    document.head.appendChild(script);
  }

  function showError(host, message) {
    if (!host) return;
    host.innerHTML = `<div class="empty">
      <div class="empty-icon">${WB.ui.icon('alert', 26)}</div>
      <div class="empty-title">Agent 操作界面未就绪</div>
      <div class="empty-desc">${WB.ui.esc(message)}</div>
      <div style="margin-top:16px">${WB.ui.btn({
        label: '返回 Agent 名册', tone: 'primary', attrs: 'data-embed-back',
      })}</div>
    </div>`;
    const back = host.querySelector('[data-embed-back]');
    if (back) back.addEventListener('click', () => WB.go('agents'));
  }

  function mountInto(root, ctx) {
    const host = root.querySelector('#agent-ops-root');
    if (!host || !host.isConnected) return;
    const page = WB.commanderPage || WB.agentOpsPage;
    if (!page) {
      showError(host, 'commander.js 未注册页面对象');
      return;
    }

    // 内嵌模式：☰ 的「返回」回名册，而不是关闭窗口
    WB.commanderBack = function () {
      if (typeof WB.go === 'function') WB.go('agents');
    };

    try {
      host.innerHTML = page.render(ctx);
      page.mount(host, ctx);
    } catch (err) {
      showError(host, (err && err.message) || '未知错误');
    }
  }

  pages.agentOps = {
    title: 'Agent 操作界面',
    subtitle: '',
    /** 全幅：隐藏主窗口 page-header，草稿顶栏即本页头部 */
    fullBleed: true,
    /** 左侧菜单高亮归到「Agent」 */
    navId: 'agents',

    render() {
      return '<div class="cmd-standalone cmd-embedded" id="agent-ops-root"></div>';
    },

    mount(root, ctx) {
      const key = agentKeyFromHash();
      window.__WB_AGENT_KEY__ = key;
      window.__WB_AGENT_EMBEDDED__ = true;
      document.title = 'AgentWorkBench · ' + (AGENT_NAMES[key] || key) + ' 操作界面';

      reloadCommander((err) => {
        // 页面可能已被切走（用户快速连点），此时不要再往旧容器里写
        if (!root.querySelector('#agent-ops-root')) return;
        if (err) {
          showError(root.querySelector('#agent-ops-root'), err.message);
          return;
        }
        mountInto(root, ctx);
      });
    },
  };

  // 路由 hash 用的是连字符（#/agent-ops?agent=xxx），WB.go / currentId / api-client.refresh
  // 都按这个 key 查 WB.pages；这里再注册同一个页面对象，避免「页面已注册但点不开」。
  // pages.agentOps 保留为兼容别名（agents.js 的就绪判断、既有回归断言仍引用它）。
  pages['agent-ops'] = pages.agentOps;
})();
