'use strict';

/**
 * 通用 Agent 操作界面引导（agent-ops.html?agent=scout）。
 *
 * 复用指挥官管理界面的布局与能力，但所有 Agent 身份、模型绑定、Chat、记忆、Skill、
 * MCP 工具切片均按 URL 中的 agent key 走真实接口；选品 Agent 只是第一个实例。
 */
(function () {
  const WB = window.WB;
  const bridge = window.workbench || null;
  const root = document.getElementById('commander-root');
  if (!root || !WB || !WB.agentOpsPage || !WB.ui) return;

  const agentKey = String(window.__WB_AGENT_KEY__ || 'commander').trim().toLowerCase() || 'commander';
  const names = { commander: '指挥官', scout: '选品专家', sourcing: '供应链专家', creative: '内容创作', publisher: '上架专家', analyst: '数据分析师' };

  WB.commanderBack = function () {
    if (bridge && typeof bridge.close === 'function') bridge.close();
  };

  const ctx = { data: WB.data, toast: WB.ui.toast };
  try {
    root.innerHTML = WB.agentOpsPage.render(ctx);
    WB.agentOpsPage.mount(root, ctx);
    document.title = 'AgentWorkBench · ' + (names[agentKey] || agentKey) + ' 操作界面';
  } catch (error) {
    root.innerHTML = `<div class="empty"><div class="empty-icon">${WB.ui.icon('alert', 26)}</div>
      <div class="empty-title">Agent 操作界面渲染失败</div>
      <div class="empty-desc">${WB.ui.esc(error && error.message ? error.message : '未知错误')}</div></div>`;
  }
})();
