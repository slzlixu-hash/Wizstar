# mcp-weixin-shop

微信小店（商家自研模式）的独立 MCP 服务。**只负责微信小店这一个渠道**，其他渠道（抖音/淘宝等）按同样的契约另起服务。

Node.js 实现（`node:http` + `node:sqlite` + `node:crypto`），**零运行时依赖**，不需要 `npm install`。

**多租户**：一个进程可服务任意多个店铺。AppID/AppSecret 由调用方随请求传入，本服务按 AppID 本地登记并各自缓存 token；
账本按 `(AppID, operationId)` 隔离，跨店铺不会串回放。

> 边界判据（`docs/电商智能体平台技术方案-v3增量.md` A.2）：**外部服务 = 无状态副作用执行器 + 幂等账本**。
> 本服务不持有平台任何业务状态：不连平台 MySQL、不写平台表、不生成 `operationId`、不判定审核/违禁词。

## 1. 能力范围

| 维度 | 数量 | 说明 |
|---|---|---|
| 微信小店 OpenAPI | **288** | 由官方文档自动生成，覆盖商品/订单/售后/物流/资金/营销/联盟/罗盘等 26 个模块 |
| 语义工具 | 6 | `search_products` `get_product_detail` `publish_product` `get_publish_status` `unpublish_product` `update_price_stock` |
| 元工具 | 3 | `meta.health` `meta.describe` `meta.list_operations` |
| 合计 | **297** | `tools/list` 一次全量返回（约 570KB，平台侧应落 `mcp_tool_catalog` 后缓存） |

接口模块分布（自动统计，`Catalog/operations.json`）：

| 模块 | 目录键 | 接口数 |
|---|---|---|
| 商品管理 | `product` | 43 |
| 物流发货 | `delivery` | 28 |
| 售后管理 | `aftersale` | 27 |
| 订单管理 | `order` | 27 |
| 通用 | `apimgnt` | 18 |
| 资金结算 | `funds` | 16 |
| 主页管理 | `homepage` | 14 |
| 代发管理 | `supplier` | 13 |
| 优选联盟 | `league` | 11 |
| 区域仓库 | `warehouse` | 11 |
| 罗盘商家版 | `compass` | 10 |
| 连接小程序 | `miniandstore` | 10 |
| 品牌资质 | `brand` | 8 |
| 类目管理 | `category` | 8 |
| 营销管理 | `coupon` | 7 |
| 小程序会员 | `wxamember` | 7 |
| 质检管理 | `qic` | 5 |
| 客诉工单 | `platformkf` | 4 |
| 店铺管理 | `storemanage` | 4 |
| 会员营销 | `vip` | 4 |
| 类目规则 | `category-rule` | 3 |
| 国补管理 | `subsidy` | 3 |
| 供货管理 | `supply` | 3 |
| 商家客服 | `kf` | 2 |
| 收藏管理 | `favorite` | 1 |
| 企业微信 | `wecom` | 1 |

其中 **118** 个是写操作（`mutating=true`），强制要求 `operationId` 并受幂等账本保护。

## 2. 目录结构

```
Tools/mcp-weixin-shop/
├─ package.json                   # 零依赖，只有 scripts（start/dev/test/smoke）
├─ src/
│  ├─ index.js                    # 组装：配置 → 目录 → 账本 → 工具 → HTTP
│  ├─ config.js                   # 环境变量 → 配置（只有一层扁平映射）
│  ├─ catalog.js                  # 载入 Catalog/operations.json
│  ├─ ledger.js                   # 幂等账本（node:sqlite，WAL，30 天保留）
│  ├─ envelope.js / errors.js     # 统一信封 + 契约错误码
│  ├─ security/hmac.js            # MCP-HMAC 验签 + nonce 防重放 + IP 白名单
│  ├─ wechat/
│  │  ├─ token.js                 # stable_token 单飞刷新
│  │  ├─ client.js                # 微信 API 客户端（重试 / token 刷新 / 错误归一）
│  │  ├─ errors.js                # 微信 errcode → 契约码
│  │  └─ ssrf.js                  # fileUrl 的 SSRF 校验
│  ├─ tools/
│  │  ├─ registry.js              # 297 个工具装配
│  │  ├─ executor.js              # 幂等 + 超时 + 并发闸门 + 信封
│  │  ├─ meta.js                  # meta.health / describe / list_operations
│  │  ├─ semantic.js              # 6 个语义工具
│  │  └─ generic.js               # 288 个通用操作工具
│  ├─ mcp/handler.js              # JSON-RPC：initialize/tools.list/tools.call/ping
│  └─ http/server.js              # POST/GET/DELETE /mcp + /healthz
├─ Catalog/operations.json        # 生成物：288 个接口元数据（提交进仓库）
├─ docgen/                        # 文档抓取 + 目录生成脚本（Python，离线可重跑）
├─ smoke/                         # mock 微信上游 + 端到端冒烟（Python）
└─ test/unit.test.js              # 纯逻辑单测（node --test）
```

## 3. 快速开始

### 3.1 多租户与凭证

**凭证由调用方（平台）随请求传入，本服务不预置店铺列表。** 传输走 HTTP 头，不放进 JSON-RPC 参数（避免 secret 出现在工具入参/账本/日志）：

```
X-Shop-Credential: base64url(JSON.stringify({ appId, appSecret?, shopId? }))
```

```bash
CRED=$(printf '{"appId":"wx123","appSecret":"SECRET","shopId":"shop-1"}' | base64 -w0 | tr '+/' '-_' | tr -d '=')
curl -s http://127.0.0.1:5204/mcp \
  -H 'Content-Type: application/json' \
  -H "Authorization: MCP-HMAC keyId=shop-1,ts=...,nonce=...,sig=..." \
  -H "X-Shop-Credential: $CRED" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_product_detail","arguments":{"operationId":"op-1-1-abc","productId":"1001"}}}'
```

解析规则（`src/tenants.js`）：

| 传入 | 行为 |
|---|---|
| `appId` + `appSecret`，本地无该 appId | **本地登记**（写 `tenant_shop` 表），之后可只传 appId |
| `appId` + `appSecret`，本地已有且一致 | 直接复用本地记录，刷新 `last_seen_at` |
| `appId` + `appSecret`，secret 不一致 | 视为**轮换**：更新本地、作废该租户旧 token、重新取 |
| 只传 `appId` | 用本地已登记的 secret |
| 只传 `appId` 但本地没有 | `43011`，提示首次必须带 secret |
| 完全不传 | 回落到环境变量默认租户（`WXSHOP_APP_ID` / `WXSHOP_APP_SECRET`，兼容单店部署） |

落盘与安全：

- 租户表 `tenant_shop` 在 `MCP_SHOP_DATA_DIR/ledger.db`，字段 `app_id / shop_id / app_secret / secret_enc / source / 时间`。
- 配了 `WXSHOP_TENANT_KEY` → AppSecret 用 **AES-256-GCM**（scrypt 派生 32B 密钥）加密存储；没配则明文并在启动时告警。
- token 只存内存、按 appId 分桶，不落盘、不进日志、不回传。
- `meta.health` / `/healthz` 只暴露**脱敏**的 appId 尾号和 token 有效期，不暴露 secret。

### 3.2 运行

```bash
export WXSHOP_HMAC_KEYS=shop-1:<与平台 mcp_server 对齐的 secret>
export WXSHOP_TENANT_KEY=<加密口令，生产必填>
node src/index.js            # 或 npm start

# 单店模式还可以顺手给个默认租户，省得每次传头
export WXSHOP_APP_ID=wx........
export WXSHOP_APP_SECRET=........
```

完整变量见 [.env.example](.env.example)。

### 3.3 自测

```bash
curl -s http://127.0.0.1:5204/healthz

npm test                     # 9 个纯逻辑单测（签名/哈希/账本隔离/租户库/SSRF）
python smoke/smoke_test.py   # 端到端 65 项（含多租户登记、token 隔离、跨租户不串、secret 轮换）
```

端到端流程（两个终端）：

```bash
python smoke/mock_wechat.py --port 5299
WXSHOP_APP_ID=wxmock WXSHOP_APP_SECRET=secretmock \
WXSHOP_API_BASE=http://127.0.0.1:5299 MCP_SHOP_DATA_DIR=.smoke-data node src/index.js
```

> mock 上游按 appid 发不同 token（`tok-{appid}`），并在 `product/get` 里回显 token，
> 所以冒烟能断言"每个租户确实用自己的 token"。

## 4. 契约实现对照

| 契约项 | 出处 | 本服务实现 |
|---|---|---|
| 传输 | B.1 | `POST /mcp` JSON-RPC；`GET /mcp` SSE 保活；`DELETE /mcp` 结束会话 |
| 协议版本 | B.1 | 支持 `2025-06-18` / `2025-03-26`，协商失败返回 `40002` |
| 会话 | B.1 | `initialize` 下发 `Mcp-Session-Id`，但**任何工具都能无会话完成** |
| 鉴权 | B.1 / D.1 | `Authorization: MCP-HMAC keyId=..,ts=..,nonce=..,sig=..`，见 §5 |
| 追踪 | B.1 / E.1 | 读 `traceparent` 取 trace-id，回写 `X-Trace-Id`，向下游透传 `traceparent` |
| 健康 | B.1 | `GET /healthz` → `{status,version,buildSha,uptimeSec,deps{}}` |
| 自述 | B.1 | `meta.describe` → `serviceVersion/supportedProtocolVersions/schemaVersion/tools[]/limits/mediaHosts` |
| 入参 | B.2.1 | 所有业务工具要求 `operationId`；`traceId`/`schemaVersion`/`taskRef` 可选透传 |
| 出参 | B.2.2 | 统一信封 `{success,data,usage,error,server,traceId}`，见 §6 |
| 错误码 | B.2.3 | 40x/41x/42x/43x/5xx，微信错误码归一化见 §7 |
| 成本回传 | A.2 | `usage{costCents:0,unit:"call",quantity:<上游请求数>}` |
| 多租户 | B.3 注 | 凭证随请求传入（`X-Shop-Credential`），按 appId 本地登记 + 分桶 token；账本按 `(shop_key, operationId)` 隔离 |
| 幂等 | B.2.1 | 同 `operationId` 同内容回放（`replayed:true`），不同内容 `43009` |
| 对账 | C.4 / B.3 | `meta.list_operations(operationIds[]\|since, limit)`，账本保留 ≥30 天 |
| 禁止直连 | A.2 | 无任何平台库连接串；配置里根本没有平台 MySQL 项 |

## 5. 鉴权：MCP-HMAC

```
Authorization: MCP-HMAC keyId=<id>,ts=<unix-seconds>,nonce=<uuid>,sig=<base64url>
```

签名串（`\n` 为分隔，**必须是原始 body 字节**）：

```
{method}\n{path}\n{ts}\n{nonce}\n{sha256hex(rawBody)}\n{keyId}
sig = Base64Url(HMAC-SHA256(secret, 签名串))
```

Node 侧对应实现（`src/security/hmac.js`）：

```js
const bodyHash = createHash('sha256').update(body).digest('hex');
const sig = createHmac('sha256', secret)
  .update(`${method}\n${path}\n${ts}\n${nonce}\n${bodyHash}\n${keyId}`)
  .digest('base64url');
```

校验顺序与失败码：

| 检查 | 失败码 | HTTP |
|---|---|---|
| 来源 IP 在 `WXSHOP_ALLOWED_IPS`（为空则不校验） | `41004` | 401 |
| 头格式 / 缺字段 | `41001` | 401 |
| `keyId` 存在 | `41003` | 401 |
| `|now-ts| ≤ WXSHOP_CLOCK_SKEW`（默认 300s） | `41002` | 401 |
| 签名常量时间比对 | `41001` | 401 |
| `nonce` 未用过（TTL 600s） | `41009` | 401 |

失败响应体（HTTP 401）：

```json
{"jsonrpc":"2.0","id":null,"error":{"code":-32001,
 "message":"[41001] 签名不匹配",
 "data":{"contractCode":"41001","retryable":false,"hint":"校验签名串顺序与 body 原始字节..."}}}
```

`keyId` 可并存多个（轮换期双活）：`WXSHOP_HMAC_KEYS=k1:secret1,k2:secret2`。

## 6. 出参信封

```json
{
  "success": true,
  "data": { },
  "usage": { "costCents": 0, "unit": "call", "quantity": 2 },
  "error": null,
  "server": { "name": "mcp-weixin-shop", "version": "1.0.0", "toolVersion": "1.0", "elapsedMs": 421 },
  "traceId": "4bf92f3577b34da6a3ce929d0e0e4736"
}
```

失败时 `success=false, data=null`，`error={code,retryable,message,hint?,details?}`。
幂等回放额外带 `"replayed": true`。

MCP `tools/call` 同时提供两份：`structuredContent`（上述信封）与 `content[0].text`（同一信封的 JSON 字符串），`isError` 与 `success` 取反。

## 7. 错误码映射

| 微信 errcode | 契约码 | retryable | 处置 |
|---|---|---|---|
| `45011` 频率超限 | `42001` | ✅ | 平台退避重排队（30s/2m/10m） |
| `45009` 日配额耗尽 | `42002` | ✅ | 可 `clear_quota` 重置 |
| `40001`/`42001`/`41001` token 失效 | 先刷新 token 重试一次 | — | 仍失败 → `43011` |
| `40164`/`45035`/`61004` IP 未加白 | `43011` | ❌ | 运维加白名单 |
| `40013`/`40125` 凭证错 | `43011` | ❌ | 核对 AppID/AppSecret |
| `48001`/`48004`/`61007` 无权限 | `43002` | ❌ | 申请类目/权限集 |
| 参数类（`40003`/`40097`/`47001`…） | `40001` | ❌ | 按文档改参数 |
| `-1` 系统繁忙 | `50003` | ✅ | 退避重试 |
| 其余 `1002xxxx` 业务码 | `43010` | ❌ | `details.errcode/errmsg` + 文档给的处理建议 |

> `43010` / `43011` 是本服务对契约 43x 段的扩展：微信业务错误码数百个且随官方改动，
> 逐个映射既无意义也无法穷举，因此只把"平台能据此决策"的几类（限流/配额/凭证/权限/参数）单独提出。

## 8. 幂等与对账

- 账本落在**本机 SQLite**（`MCP_SHOP_DATA_DIR/ledger.db`，WAL 模式），用 Node 内置 `node:sqlite`，不依赖任何外部组件，也不碰平台库。
- 租户隔离：主键 `(shop_key, operation_id)`，`shop_key = AppID`。即使平台在两个店铺用了同一个 `operationId`，也不会串回放。
- 键为 `operationId`（平台生成：`op-{taskId}-{stepCode}-{contentHash16}`），本服务**只接收不生成**。
- 写操作的三种情况：同 ID 同内容 → 回放上次信封；同 ID 不同内容 → `43009`；同 ID 执行中 → `42001`（可重试）。
- 读操作不参与回放，但同样落账，便于平台按 `meta.list_operations(since=now-2h)` 做 R4 孤儿对账。
- 过期清理：进程内每 6 小时扫一次，保留期 `max(30, WXSHOP_IDEMPOTENCY_DAYS)` 天。

## 9. 工具命名与用法

### 9.1 通用操作工具：`shop.{module}.{接口英文名}`

例：`shop.product.addproduct`、`shop.order.getorder`、`shop.aftersale.aftersale.acceptapply`。
一个工具 = 一个官方接口，入参固定为：

```json
{
  "operationId": "op-123-4-abcd1234abcd1234",
  "body": { },              // 微信请求体（Request Payload）
  "query": { },             // 可选：额外 query 参数（access_token 由服务端注入）
  "fileUrl": "https://..."  // 仅 multipart 接口需要
}
```

`inputSchema.body.properties` 由文档自动生成，字段说明与枚举值（如 `可选值：5=上架，11=下架`）都带在 `description` 里。
嵌套结构（如 `skus[]`、`cats_v2[]`）在官方文档里只有文字说明，因此 `body` 是"宽松对象"：
`additionalProperties: true`，必填校验交给微信服务端（返回 `1002xxxx` → `43010`）。
需要精确结构时直接查 `meta.describe.tools[].docUrl`。

### 9.2 语义工具（平台强类型 Facade 用）

| 工具 | 关键入参 | 出参 | 幂等 |
|---|---|---|---|
| `search_products` | `keyword,status,page,pageSize,maxScan,sort` | `items[],total,scanned,hasMore` | 只读 |
| `get_product_detail` | `productId,dataType(1/2/3),includeRaw` | 归一化 `skus[]/cats/auditState` | 只读 |
| `publish_product` | `productId?,payload?,\|title,headImgs,cats,skus…,autoList` | `productId,action,listed,note` | ✅ |
| `get_publish_status` | `productId` | `status,editStatus,auditState,rejectReason` | 只读 |
| `unpublish_product` | `productId,reason` | `unpublished,canceledAudit` | ✅ |
| `update_price_stock` | `productId,skuId(s),price,stock,stockMode` | `priceUpdated,stockUpdated,requests` | ✅ |

语义工具解决的是"微信语义 ≠ 平台语义"的三处落差：

1. **发布是异步多步**：`addproduct` 只写草稿，审核通过还要 `listing`。`publish_product` 用 `listing=1` 一次提交，
   并在更新场景下容忍审核中（`10020047/10020049/10020067`）不上架，返回 `listed=false` 让平台决定后续。
2. **改价与改库存是两个接口**：改价走 `product/auditfree`（免审、立即生效、仅限已上架），改库存走 `product/stock/update`。
3. **搜索没有关键词接口**：`product/list/get` 只返回 `product_id` 列表，标题/价格/库存必须逐个 `product/get`。
   因此 `search_products` 有 `maxScan`（默认 90）上限，`scanned/hasMore` 会如实回显扫描成本。

### 9.3 元工具

| 工具 | 用途 |
|---|---|
| `meta.health` | 版本、uptime、token 状态、账本条数、目录条数 |
| `meta.describe` | 平台建 `mcp_tool_catalog` 的唯一来源（含 `tools[].version`、`limits`、`mediaHosts`） |
| `meta.list_operations` | 对账：按 `operationIds[]` 或 `since` 反查历史结果 |

## 10. 操作目录的生成（文档驱动）

288 个接口不手写，全部来自官方文档：

```bash
python Tools/mcp-weixin-shop/docgen/collect_docs.py     # 抓 288 篇 *.md 到 .doc-cache/（约 2MB）
python Tools/mcp-weixin-shop/docgen/build_operations.py # 解析生成 Catalog/operations.json
```

文档站每个页面都有 `.md` 版本（把 `.html` 换成 `.md`），无导航噪音。
生成器会解析：接口英文名、`POST` 路径、查询/请求体参数（含必填、类型、枚举）、返回参数、错误码、权限集、注意事项。

> 升级流程：官方文档变更 → 重跑上面两条命令 → `git diff Catalog/operations.json` → `npm test` + 冒烟 → 发版。
> `.doc-cache/` 与 `smoke/__pycache__/` 是缓存，不提交。

## 11. 部署

```bash
docker build -t mcp-weixin-shop:1.0.0 Tools/mcp-weixin-shop   # 上下文就是服务目录，无需 npm install

docker run -d --name mcp-weixin-shop \
  -p 5204:5204 \
  -e WXSHOP_APP_ID=wx.... -e WXSHOP_APP_SECRET=.... \
  -e WXSHOP_HMAC_KEYS=shop-1:<secret> \
  -v /data/mcp-weixin-shop:/app/data \
  mcp-weixin-shop:1.0.0
```

| 环境变量 | 必填 | 说明 |
|---|---|---|
| `WXSHOP_HMAC_KEYS` | ✅ | `keyId:secret[,keyId:secret]`，与平台 `mcp_server.auth_secret` 对齐 |
| `WXSHOP_TENANT_KEY` | 生产必填 | 租户 AppSecret 落盘加密口令；不配则明文落盘并告警 |
| `WXSHOP_PORT` | — | 默认 5204 |
| `MCP_SHOP_DATA_DIR` | — | 账本 + 租户库目录，默认 `data`（务必挂持久卷） |
| `WXSHOP_APP_ID` / `WXSHOP_APP_SECRET` | — | **可选**默认租户：请求不带 `X-Shop-Credential` 时兜底（单店部署用） |
| `WXSHOP_API_BASE` | — | 默认 `https://api.weixin.qq.com`，本地联调指向 mock |
| `WXSHOP_AUTH_DISABLED` | — | `true` 关闭鉴权，**仅限本地** |
| `WXSHOP_BUILD_SHA` | — | 写进 `/healthz.buildSha` |

### 平台侧注册（`mcp_server`）

```sql
INSERT INTO mcp_server (id, server_name, transport, url, enabled_tools, timeout_ms, max_concurrency,
                        rate_limit_rpm, media_host, owner_team, status, protocol_version, schema_version, auth_type, key_id)
VALUES (104, 'mcp-weixin-shop', 'http', 'http://mcp-weixin-shop:5204',
        '["search_products","get_product_detail","publish_product","get_publish_status","unpublish_product","update_price_stock"]',
        120000, 6, 300, NULL, '平台组', 1, '2025-06-18', '1.0', 'hmac', 'shop-1');
```

平台侧每次调用都要带 `X-Shop-Credential`（建议在 `IMcpToolInvoker` 里按 `task.shopId` 从 `shop` 表解密 AppSecret 后拼头），
这样同一台 mcp-shop 可以服务所有店铺，不需要按店铺扩副本。

`enabled_tools` 建议先只放 6 个语义工具（模型不可见，由 Facade 调用）；需要用通用能力时再按需加
`shop.product.*` 之类，避免一次性把 288 个工具暴露给编排层。

### 本地调试（VS Code）

`.vscode/launch.json` 里加一个 `node` 配置指向 `src/index.js`，把 `WXSHOP_*` 放 `env` 即可；
或直接 `WXSHOP_AUTH_DISABLED=true node --watch src/index.js`，用 curl 打 `/mcp` 调。

## 12. 已知限制

1. **`tools/list` 体积约 570KB**：297 个工具一次返回。平台侧必须落 `mcp_tool_catalog` 并缓存，不要每次任务都拉。
2. **视频分块上传不支持**：`video_uploadpart` 需要二进制分块，本服务只支持 `fileUrl` 形式的整文件 multipart 上传
   （`qualificationupload`、`uploadec` 两个接口）；视频请用 `video_initupload` + 官方直传方案。
3. **嵌套请求体是宽松 schema**：见 §9.1，必填由微信侧校验。
4. **搜索是 N+1**：微信没有关键词检索，`search_products` 的成本随 `maxScan` 线性增长。
5. **多租户的运维边界**：租户数不设上限，但每个租户一个 token 桶 + 一条账本分区。店铺过千时建议按
   `shopId % N` 拆到多个 mcp-shop 副本（账本是本地 SQLite，不共享）。`meta.list_operations` 支持按 `shopId` 过滤。
6. **secret 落盘不等于安全**：`WXSHOP_TENANT_KEY` 只是把"库被拷走"的风险降一级；口令在环境变量里，
   生产仍应配合 Docker secrets / KMS + 独立卷权限。没有配 `WXSHOP_TENANT_KEY` 时启动会明确告警。
7. **需要 Node ≥22.5**：账本用了 `node:sqlite`。更低的 Node 会把 `import 'node:sqlite'` 直接报错，
   启动即失败（比运行中途出问题好排查）。
