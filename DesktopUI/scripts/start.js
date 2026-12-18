#!/usr/bin/env node
'use strict';

/**
 * 启动器：优先本目录 Electron；未安装时复用同仓库 WorkBenchUI 已下载的二进制。
 * 也支持 ELECTRON_BIN 显式指定。
 */
const { spawn } = require('child_process');
const fs = require('fs');
const path = require('path');

const root = path.resolve(__dirname, '..');
const candidates = [
  process.env.ELECTRON_BIN,
  ...(process.platform === 'win32'
    ? [
        path.join(root, 'node_modules', 'electron', 'dist', 'electron.exe'),
        path.join(root, '..', 'WorkBenchUI', 'node_modules', 'electron', 'dist', 'electron.exe'),
      ]
    : [
        path.join(root, 'node_modules', 'electron', 'dist', 'electron'),
        path.join(root, '..', 'WorkBenchUI', 'node_modules', 'electron', 'dist', 'electron'),
      ]),
].filter(Boolean);

const exe = candidates.find((file) => fs.existsSync(file));
if (!exe) {
  console.error(
    [
      '未找到 Electron。请任选其一：',
      '  1) 在 DesktopUI 目录执行 npm install；',
      '  2) 让 WorkBenchUI/node_modules/electron 可用；',
      '  3) 设置 ELECTRON_BIN 指向 electron 可执行文件。',
    ].join('\n'),
  );
  process.exit(1);
}

// 从 VS Code 终端、部分进程管理器继承 ELECTRON_RUN_AS_NODE=1 时，
// electron.exe 会退化成纯 Node，主进程拿不到 app 对象（requestSingleInstanceLock 报 undefined）。
// 启动器统一清掉，确保真正以桌面窗口运行。
const env = { ...process.env, ELECTRON_DISABLE_SECURITY_WARNINGS: 'true' };
delete env.ELECTRON_RUN_AS_NODE;

const child = spawn(exe, [root, ...process.argv.slice(2)], {
  stdio: 'inherit',
  env,
});
child.on('exit', (code) => process.exit(code ?? 0));
child.on('error', (error) => {
  console.error(`启动 Electron 失败：${error.message}`);
  process.exit(1);
});
