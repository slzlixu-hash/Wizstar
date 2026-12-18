# DesktopUI

MAF Commerce OS 的新桌面工作台（Electron，原生 HTML/CSS/JS，零构建）。
当前完成：**真实登录 + Wizstar.Api 大模型 / MCP 对接 + 指挥官控制台 + Agent 矩阵 + 系统设置**。

## 运行

要求 Node.js ≥ 22；Electron 45；本机 Wizstar.Api（默认 `http://127.0.0.1:5301`）。

```powershell
# 1) 先起后端（另开终端）
cd D:\WorkCode\Wizstar\src\Wizstar.Api
dotnet run --no-launch-profile --urls http://127.0.0.1:5301

# 2) 再起桌面端
cd D:\WorkCode\Wizstar\DesktopUI
npm start
```

- API 地址可用 `WIZSTAR_API_BASE` 覆盖。
- 未安装 Electron 时会复用 `../WorkBenchUI/node_modules/electron` 的二进制。
- 独立安装：`npm install`。
- 指定二进制：`ELECTRON_BIN=/path/to/electron npm start`。

默认管理员（Wizstar.Api 首次启动种子，可在数据库修改）：

```text
admin / admin123
```

启动失败排查：

- `Cannot read properties of undefined (reading 'requestSingleInstanceLock')`：Electron 退化成了纯 Node，多为环境里带 `ELECTRON_RUN_AS_NODE=1`，或直接 `node electron/main.js` 启动。`npm start` 会自动清掉该变量；也可先执行 `Remove-Item Env:ELECTRON_RUN_AS_NODE` 再启动。
- Windows PowerShell 5.1 不支持 `&&`，请分行执行，或用 `;` 连接。

## 已完成界面

### 1. 登录工作台

- 1048×538 无边框窗口，960×428 居中登录卡。
- 真实调用 Wizstar.Api `POST /api/auth/login`；令牌只保存在主进程内存，渲染层拿不到。
- 登录失败原样显示服务端文案；本地服务未启动时提示检查 5301 端口。
- 401 会话过期自动清令牌并回到登录页；退出登录调用 `POST /api/auth/logout`。
- 「记住账号密码」通过主进程 `safeStorage` 加密写入 `userData/credentials.json`，不写 localStorage。

### 2. 指挥官控制台（默认页）

- 顶部标题栏 40px：窗口控制点、MAF 品牌、面包屑、`MAF 7-Agent 在线`、亮/暗主题、`唤起指挥官`。
- 左侧 224px 导航：店铺作用域、四组导航（含 `Agent矩阵`）、订单角标、底部用户区。
- 主区 1024px 居中：
  - **MAF 指挥官总控台**：运行全链路工作流、自然语言指令输入、4 个快捷单品任务。
  - **自动化工作流**：选品分析 → 1688 找货 → 图文/视频制作 → 多平台合规上架；点击运行后逐段推进并标记状态。
  - **专职 Agent 矩阵**：7 位 Agent（选品洞察 / 1688 找货 / 内容制作 / 多平台上架 / 订单履约 / 运营分析 / 售后客服），显示 MCP×n、Skill×n、记忆体。
- **指挥官抽屉**：当前焦点 SKU、真实示例调价 diff 卡、快捷指令、消息流与输入框。指令会走演示编排回复。
- **亮/暗主题**：右上角 sun/moon 按钮切换主壳、指挥官页、Agent 页、抽屉、弹窗与设置页；选择写入 localStorage 并随本地偏好落 `settings.json`，下次登录恢复。登录页保持原深色设计。
- **Agent 配置弹窗**：点击 Agent 卡片打开 512px 弹窗，查看职责定位、MCP 工具挂载、Skills 技能集与专属长期记忆体。

### 3. Agent 矩阵页

- 3 列 Agent 卡片，展示状态、职责、MCP、Skills 与记忆体摘要。
- `同步 Agent 状态` 与 Agent 详情弹窗。

### 4. 系统设置

#### 大模型

全部走 Wizstar.Api 真实接口，不读本地演示配置：

- `GET /api/llm/settings`：默认内置 DeepSeek、阿里千问（Qwen）、火山引擎（Volcengine）三大供应商（含品牌图标）及其默认模型。
- 供应商新增 / 编辑 / 启停 / 删除：`POST /api/llm/providers`、`PUT/DELETE /api/llm/providers/{code}`。
- API Key 只显示后端掩码；输入新 Key 并保存才覆盖，明文不落本地。
- 模型增删：`POST/DELETE /api/llm/providers/{code}/models`。
- `测试连通性` 调用 `POST /api/llm/test`，由后端探测默认模型的 `/models`，不会伪造在线。

#### MCP

按 `maf_commerce_os_agent.html` 还原为左「全局 MCP 服务」+ 右「全局 MCP 配置」双栏网关视图，全部走 Wizstar.Api 真实接口：

- 左栏服务列表：`GET /api/mcp/servers` + `GET /api/mcp/tools` 实时展示服务名、内置标识、运行状态、工具数与 Endpoint，支持实时关键词搜索、`+ 接入新服务` 与重新对账（`POST /api/mcp/reconcile`）。
- 基本配置与启停：支持编辑服务名称、Endpoint（新建态可填/自动推导 Server ID）、停用/启用服务（`POST /api/mcp/servers/{id}/disconnect` / `/handshake`）。
- 鉴权方式与自定义 Header：支持免鉴权 None / Bearer Token / HMAC 签名（Key ID + Secret，已配置凭证留空沿用）与多行自定义请求头增删。
- 在线调试终端：`探活 & 连接` 与 `探活 & 抓取 Schema` 均真实调用 `POST /api/mcp/probe`（不写清单），在终端输出延迟、协议版本及 `initialize` / `tools/list` 原始 JSON。
- 持久化与删除：`保存配置 & 重启服务` 走 `POST /api/mcp/servers` 或 `PUT /api/mcp/servers/{id}` 写入清单并立即握手；自定义服务支持 `DELETE /api/mcp/servers/{id}` 删除，内置服务锁定不可删。

#### 系统用户

全部走 Wizstar.Api `sys_user` 真实接口（写操作校验管理员角色）：

- 用户列表：`GET /api/users` 展示账号、显示名称、角色（管理员 / 操作员 / 只读）、启用状态、最近登录与创建时间，支持按账号/姓名搜索与角色筛选。
- 新增 / 编辑 / 重置密码：`POST /api/users`、`PUT /api/users/{id}`（编辑时密码留空保持原密码不变）。
- 启停与删除：`PUT /api/users/{id}` 切换启停、`DELETE /api/users/{id}` 删除账号（内置 `admin` 不可删、当前登录账号不可停用或删除、系统至少保留一位启用中的管理员）。

#### 其他

- 默认模型（`PUT /api/llm/default-model`）与 Agent 模型分派（`PUT /api/llm/bindings`）。
- 登录后打开页（默认指挥官控制台）、护眼模式、自动检查更新、日志级别、数据目录与版本。

## 数据与安全

- 大模型供应商、API Key、模型与 Agent 分派全部由 Wizstar.Api 管理；API Key 在服务端加密落库，桌面端只显示头尾掩码。
- `userData/settings.json` 只保存桌面端偏好（起始页、护眼、日志级别、店铺作用域），不再写任何模型密钥。
- 登录令牌只存在主进程内存，所有 `/api/*` 请求由主进程注入 `Authorization: Bearer`；渲染层拿不到令牌。
- 登录凭证使用 `safeStorage` 加密；渲染层不持久化密码。
- `contextIsolation: true`、`sandbox: true`、`nodeIntegration: false`。
- 401 统一清令牌并回登录页；登录、LLM、MCP 请求全部走主进程代理。

## 真实与演示

- **真实**：登录/退出/会话过期、LLM 供应商与模型 CRUD、默认模型与 Agent 分派、LLM 连通性测试、MCP 服务清单/工具/握手/断开/对账、亮/暗主题切换与记忆、窗口模式切换、本地偏好保存。
- **演示**：指挥官工作流推进、Agent 矩阵状态、指挥官对话与调价 diff；其余业务模块（选品 / 内容 / 上架 / 商品 / 订单 / 分析 / 客服 / 店铺）先保留占位页。
- 无演示 API Key、无离线假数据；接口失败时显示真实错误并提供重试。

## 目录

```
DesktopUI/
├── electron/
│   ├── main.js        # 窗口模式、登录、safeStorage、本地偏好
│   ├── api-proxy.js   # Wizstar.Api 代理（令牌注入、回环绕过、401）
│   └── preload.js     # contextBridge 最小暴露
├── renderer/
│   ├── index.html
│   ├── styles.css     # 登录页
│   ├── app.css        # 主壳层、指挥官控制台、Agent 矩阵、设置页
│   ├── app.js         # 登录流程与窗口切换
│   └── main-ui.js     # 主壳层、工作流、Agent 矩阵、指挥官抽屉、设置
└── scripts/start.js
```

## 参考

主界面按 `C:/Users/Administrator/Downloads/maf_commerce_os_agent.html` 一比一对齐：

- 40px 标题栏、224px 侧栏（可折叠为 64px 图标栏）、1024px 指挥官舞台。
- 图标全部替换为参考文件使用的 lucide 0.460 原始路径（12/14/16px 按上下文），窗口控制点、主题按钮、折叠按钮、设置/退出按钮均按参考实现。
- 侧栏 32px 导航项、10px 分组标题、14px 图标；主区 12px 正文、11px 辅助文字。
- 工作流卡片、7 位 Agent 矩阵、Agent 页、512px Agent 弹窗、384px 指挥官抽屉均按参考的间距、圆角与色阶还原。
- 主壳与指挥官控制台使用参考的 indigo-600 `#4382ef`；登录页保留你先前指定的 `#4f7fe8`。
- 默认管理员账号为 `admin / admin123`（Wizstar.Api 种子账号）；Agent 状态、工作流推进、对话与调价 diff 为演示数据。

## 下一步

继续实现参考文件中的其余业务视图：选品 & 1688 找货、内容制作工坊、多平台上架、商品管理、订单管理、运营分析、售后客服、店铺管理。
