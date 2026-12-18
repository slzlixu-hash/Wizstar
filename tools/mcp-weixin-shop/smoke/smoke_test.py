#!/usr/bin/env python3
"""mcp-weixin-shop 端到端冒烟测试（对 mock 上游 + 本地服务）。

用法：
    python smoke/smoke_test.py --base http://127.0.0.1:5204 --key dev --secret change-me-mcp-weixin-shop
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import sys
import time
import urllib.error
import urllib.request
import uuid
from base64 import urlsafe_b64encode

PASS, FAIL = 0, 0
RESULTS: list[tuple[bool, str, str]] = []


def check(ok: bool, name: str, detail: str = "") -> None:
    global PASS, FAIL
    if ok:
        PASS += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}  {detail}")
    RESULTS.append((ok, name, detail))


def sign(secret: str, method: str, path: str, ts: str, nonce: str, body: bytes, key_id: str) -> str:
    body_hash = hashlib.sha256(body).hexdigest()
    payload = f"{method}\n{path}\n{ts}\n{nonce}\n{body_hash}\n{key_id}".encode()
    mac = hmac.new(secret.encode(), payload, hashlib.sha256).digest()
    return urlsafe_b64encode(mac).decode().rstrip("=")


def b64url(payload: dict) -> str:
    raw = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode()
    return urlsafe_b64encode(raw).decode().rstrip("=")


class Client:
    def __init__(self, base: str, key_id: str, secret: str, credential: dict | None = None) -> None:
        self.base = base.rstrip("/")
        self.key_id = key_id
        self.secret = secret
        self.credential = credential
        self.rpc_id = 0
        self.session: str | None = None

    def post(self, body_obj, *, bad_signature: bool = False, nonce: str | None = None,
             path: str = "/mcp", credential: dict | None = None, extra_headers: dict | None = None):
        body = json.dumps(body_obj, ensure_ascii=False).encode()
        ts = str(int(time.time()))
        nonce = nonce or str(uuid.uuid4())
        sig = sign(self.secret, "POST", path, ts, nonce, body, self.key_id)
        if bad_signature:
            sig = "A" * len(sig)
        headers = {
            "Content-Type": "application/json",
            "Authorization": f"MCP-HMAC keyId={self.key_id},ts={ts},nonce={nonce},sig={sig}",
            "MCP-Protocol-Version": "2025-06-18",
            "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        }
        if extra_headers:
            headers.update(extra_headers)
        cred = self.credential if credential is None else credential
        if cred:
            headers["X-Shop-Credential"] = b64url(cred)
        if self.session:
            headers["Mcp-Session-Id"] = self.session
        req = urllib.request.Request(f"{self.base}{path}", data=body, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=60) as resp:
                return resp.status, json.loads(resp.read() or b"{}"), dict(resp.headers)
        except urllib.error.HTTPError as exc:
            raw = exc.read()
            try:
                return exc.code, json.loads(raw or b"{}"), dict(exc.headers)
            except json.JSONDecodeError:
                return exc.code, {"raw": raw.decode(errors="replace")}, dict(exc.headers)

    def rpc(self, method: str, params: dict | None = None, credential: dict | None = None,
            extra_headers: dict | None = None):
        self.rpc_id += 1
        status, payload, headers = self.post(
            {"jsonrpc": "2.0", "id": self.rpc_id, "method": method, "params": params or {}},
            credential=credential,
            extra_headers=extra_headers,
        )
        if method == "initialize":
            self.session = headers.get("Mcp-Session-Id") or headers.get("mcp-session-id")
        return status, payload

    def call(self, tool: str, arguments: dict, credential: dict | None = None):
        status, payload = self.rpc(
            "tools/call", {"name": tool, "arguments": arguments}, credential=credential
        )
        if "result" not in payload:
            return status, payload
        return status, payload["result"].get("structuredContent") or {}

    def get(self, path: str):
        with urllib.request.urlopen(f"{self.base}{path}", timeout=30) as resp:
            return resp.status, json.loads(resp.read())


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", default="http://127.0.0.1:5204")
    ap.add_argument("--key", default="dev")
    ap.add_argument("--secret", default="change-me-mcp-weixin-shop")
    args = ap.parse_args()

    client = Client(args.base, args.key, args.secret)

    print("\n[1] /healthz")
    status, health = client.get("/healthz")
    check(status == 200, "healthz 200", f"status={status}")
    check(health.get("version") is not None, "healthz 带 version", json.dumps(health)[:200])
    check("deps" in health and "ledger" in (health.get("deps") or {}), "healthz 带 deps", json.dumps(health)[:200])

    print("\n[2] initialize")
    status, payload = client.rpc("initialize", {
        "protocolVersion": "2025-06-18",
        "capabilities": {},
        "clientInfo": {"name": "smoke", "version": "1.0"},
    })
    result = payload.get("result", {})
    check(status == 200 and result.get("protocolVersion") == "2025-06-18", "协议版本协商", json.dumps(payload)[:300])
    check(bool(client.session), "下发 Mcp-Session-Id", str(client.session))
    check(result.get("capabilities", {}).get("tools") is not None, "声明 tools 能力")

    print("\n[3] 不支持的协议版本 → 40002")
    status, payload = client.post({
        "jsonrpc": "2.0", "id": 999, "method": "initialize",
        "params": {"protocolVersion": "1999-01-01", "capabilities": {}},
    })[:2]
    check(payload.get("error", {}).get("code") == 40002, "未知协议版本返回 40002", json.dumps(payload)[:300])

    print("\n[4] tools/list")
    status, compact_payload = client.rpc("tools/list")
    compact_tools = compact_payload.get("result", {}).get("tools", [])
    check(status == 200 and 10 <= len(compact_tools) < 30,
          f"默认精简工具数量 {len(compact_tools)}", f"count={len(compact_tools)}")

    status, payload = client.rpc("tools/list", extra_headers={"X-Mcp-Include-Generic": "true"})
    tools = payload.get("result", {}).get("tools", [])
    names = {t["name"] for t in tools}
    check(status == 200 and len(tools) >= 290, f"全量工具数量 {len(tools)}", f"count={len(tools)}")
    for expected in ["meta.health", "meta.describe", "meta.list_operations",
                     "search_products", "get_product_detail", "list_drafts",
                     "upload_media", "save_product_draft", "publish_product",
                     "get_publish_status", "unpublish_product", "update_price_stock",
                     "shop.product.getproductlist", "shop.product.stock.updatestock",
                     "shop.order.getorder", "shop.aftersale.aftersale.getaftersaleorder"]:
        check(expected in names, f"工具存在 {expected}")
    sample = next((t for t in tools if t["name"] == "shop.product.getproductlist"), None)
    check(sample and sample.get("inputSchema", {}).get("properties", {}).get("body") is not None,
          "通用工具带 body schema")

    print("\n[5] meta.describe")
    status, envelope = client.call("meta.describe", {})
    data = envelope.get("data") or {}
    check(envelope.get("success") is True, "describe 成功", json.dumps(envelope)[:300])
    check(data.get("schemaVersion") == "1.0", "schemaVersion")
    check("2025-06-18" in data.get("supportedProtocolVersions", []), "supportedProtocolVersions")
    check(len(data.get("tools", [])) >= 290, "describe 返回工具清单")
    check("mmecimage.cn" in data.get("mediaHosts", []), "mediaHosts")

    print("\n[6] get_product_detail")
    status, envelope = client.call("get_product_detail", {
        "operationId": f"op-smoke-detail-{uuid.uuid4().hex[:8]}",
        "productId": "1001",
        "dataType": 3,
    })
    detail = envelope.get("data") or {}
    check(envelope.get("success") is True, "detail 成功", json.dumps(envelope)[:400])
    check(detail.get("title") == "夏季纯棉短袖T恤 男款", "标题归一化", str(detail.get("title")))
    sku_stock = sum(int(s.get("stock") or 0) for s in (detail.get("skus") or []))
    check(detail.get("totalStock") == sku_stock and sku_stock >= 0, "库存聚合与 sku 一致",
          f"totalStock={detail.get('totalStock')} sum(skus)={sku_stock}")
    check(len(detail.get("skus") or []) == 2, "skus 归一化")
    check(envelope.get("usage", {}).get("costCents") == 0, "usage.costCents=0")
    check(envelope.get("server", {}).get("name") == "mcp-weixin-shop", "server.name")
    check(envelope.get("traceId") == "4bf92f3577b34da6a3ce929d0e0e4736", "traceId 透传自 traceparent",
          str(envelope.get("traceId")))

    print("\n[7] search_products")
    status, envelope = client.call("search_products", {
        "operationId": f"op-smoke-search-{uuid.uuid4().hex[:8]}",
        "keyword": "T恤",
        "status": 5,
    })
    sdata = envelope.get("data") or {}
    items = sdata.get("items") or []
    check(envelope.get("success") is True, "search 成功", json.dumps(envelope)[:400])
    check(len(items) == 1 and items[0]["productId"] == "1001", "关键词过滤命中 1 条", json.dumps(items, ensure_ascii=False)[:300])
    check(items and items[0].get("priceYuan") == 59.0, "价格换算成元", str(items[0].get("priceYuan") if items else None))

    print("\n[8] update_price_stock + 幂等重放")
    op = f"op-smoke-price-{uuid.uuid4().hex[:8]}"
    status, first = client.call("update_price_stock", {
        "operationId": op, "productId": "1001", "skuId": "100101", "price": 4900, "stock": 30,
    })
    check(first.get("success") is True, "改价改库存成功", json.dumps(first)[:400])
    status, second = client.call("update_price_stock", {
        "operationId": op, "productId": "1001", "skuId": "100101", "price": 4900, "stock": 30,
    })
    check(second.get("replayed") is True, "同 operationId 同内容 → 回放", json.dumps(second)[:300])

    print("\n[9] 同 operationId 不同内容 → 43009")
    status, conflict = client.call("update_price_stock", {
        "operationId": op, "productId": "1001", "skuId": "100101", "price": 9900,
    })
    check(conflict.get("error", {}).get("code") == "43009", "幂等冲突 43009", json.dumps(conflict)[:300])

    print("\n[10] 写操作缺 operationId → 40005")
    status, missing = client.call("save_product_draft", {"title": "缺少幂等键"})
    check(missing.get("error", {}).get("code") == "40005", "缺 operationId 返回 40005", json.dumps(missing)[:300])

    print("\n[11] publish_product（新建 + 上架）")
    status, created = client.call("publish_product", {
        "operationId": f"op-smoke-pub-{uuid.uuid4().hex[:8]}",
        "title": "冒烟测试商品",
        "headImgs": ["https://mmecimage.cn/p/mock/x1.jpg", "https://mmecimage.cn/p/mock/x2.jpg", "https://mmecimage.cn/p/mock/x3.jpg"],
        "cats": ["1", "2", "3"],
        "skus": [{"outSkuId": "s1", "salePrice": 1990, "stock": 10}],
        "autoList": True,
    })
    pdata = created.get("data") or {}
    check(created.get("success") is True, "publish 成功", json.dumps(created)[:400])
    check(str(pdata.get("productId", "")).startswith("200"), "返回 productId", str(pdata.get("productId")))
    check(pdata.get("action") == "created" and pdata.get("listed") is True, "action/listed", json.dumps(pdata, ensure_ascii=False)[:300])

    print("\n[12] get_publish_status")
    status, pub = client.call("get_publish_status", {
        "operationId": f"op-smoke-st-{uuid.uuid4().hex[:8]}", "productId": "1001",
    })
    check(pub.get("success") is True and (pub.get("data") or {}).get("auditState") in {"online", "approved"},
          "publish status", json.dumps(pub)[:300])

    print("\n[13] unpublish_product")
    status, unpub = client.call("unpublish_product", {
        "operationId": f"op-smoke-unpub-{uuid.uuid4().hex[:8]}", "productId": "1002", "reason": "smoke",
    })
    check(unpub.get("success") is True and (unpub.get("data") or {}).get("unpublished") is True,
          "下架成功", json.dumps(unpub)[:300])

    print("\n[14] 通用工具 shop.product.stock.updatestock")
    status, generic = client.call("shop.product.stock.updatestock", {
        "operationId": f"op-smoke-gen-{uuid.uuid4().hex[:8]}",
        "body": {"product_id": "1001", "sku_id": "100102", "diff_type": 1, "num": 3},
    })
    gr = ((generic.get("data") or {}).get("result") or {})
    check(generic.get("success") is True and gr.get("errcode") == 0, "通用库存接口", json.dumps(generic)[:300])

    print("\n[15] meta.list_operations")
    status, ledger = client.call("meta.list_operations", {"operationIds": [op], "limit": 10})
    ldata = ledger.get("data") or {}
    check(ledger.get("success") is True and (ldata.get("count") or 0) >= 1, "账本可反查", json.dumps(ldata)[:300])

    print("\n[16] 鉴权失败 → 401 / 41001")
    status, payload, _ = client.post({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}, bad_signature=True)
    check(status == 401, "错误签名 401", f"status={status}")
    code = ((payload.get("error") or {}).get("data") or {}).get("contractCode")
    check(code == "41001", "错误签名 41001", json.dumps(payload)[:300])

    print("\n[17] nonce 重放 → 41009")
    fixed_nonce = str(uuid.uuid4())
    body = {"jsonrpc": "2.0", "id": 2, "method": "tools/list"}
    status1, _, _ = client.post(body, nonce=fixed_nonce)
    status2, payload2, _ = client.post(body, nonce=fixed_nonce)
    check(status1 == 200, "首包通过", f"status={status1}")
    code2 = ((payload2.get("error") or {}).get("data") or {}).get("contractCode")
    check(status2 == 401 and code2 == "41009", "重放 nonce 41009", json.dumps(payload2)[:300])

    print("\n[18] 未知工具")
    status, payload = client.rpc("tools/call", {"name": "nope.tool", "arguments": {}})
    check(payload.get("error", {}).get("code") == -32602, "未知工具 -32602", json.dumps(payload)[:300])

    print("\n[19] meta.health")
    status, envelope = client.call("meta.health", {})
    hdata = envelope.get("data") or {}
    check(envelope.get("success") is True and hdata.get("status") == "ok", "meta.health ok", json.dumps(hdata, ensure_ascii=False)[:300])

    # ---------------------------------------------------------------- 多租户
    tenant_b = {"appId": "wxmock-b", "appSecret": "secret-b", "shopId": "shop-b"}

    print("\n[20] 多租户：外部传凭证 → 本地登记 + 用该租户的 token")
    status, env_b = client.call(
        "shop.product.getproduct",
        {"operationId": f"op-tenant-a-{uuid.uuid4().hex[:8]}", "body": {"product_id": "1001", "data_type": 1}},
        credential=tenant_b,
    )
    echo_b = (((env_b.get("data") or {}).get("result") or {}).get("product") or {}).get("_echo_token")
    check(env_b.get("success") is True, "租户 B 调用成功", json.dumps(env_b)[:300])
    check(echo_b == "tok-wxmock-b", "租户 B 用的是自己的 token", str(echo_b))

    status, env_a = client.call(
        "shop.product.getproduct",
        {"operationId": f"op-tenant-a-{uuid.uuid4().hex[:8]}", "body": {"product_id": "1001", "data_type": 1}},
    )
    echo_a = (((env_a.get("data") or {}).get("result") or {}).get("product") or {}).get("_echo_token")
    check(echo_a == "tok-wxmock", "未传凭证 → 默认租户 token", str(echo_a))
    check(echo_a != echo_b, "两个租户 token 隔离")

    print("\n[21] 只传 appId → 复用本地登记的 secret")
    status, only_appid = client.call(
        "shop.product.getproduct",
        {"operationId": f"op-tenant-c-{uuid.uuid4().hex[:8]}", "body": {"product_id": "1002", "data_type": 1}},
        credential={"appId": "wxmock-b"},
    )
    echo_only = (((only_appid.get("data") or {}).get("result") or {}).get("product") or {}).get("_echo_token")
    check(only_appid.get("success") is True and echo_only == "tok-wxmock-b",
          "本地已登记 → 无需再传 secret", str(echo_only))

    print("\n[22] 未登记 appId 且不传 secret → 43011")
    status, unknown = client.call(
        "get_product_detail",
        {"operationId": f"op-tenant-d-{uuid.uuid4().hex[:8]}", "productId": "1001"},
        credential={"appId": "wx-never-seen"},
    )
    check(unknown.get("error", {}).get("code") == "43011", "未知租户 43011",
          json.dumps(unknown, ensure_ascii=False)[:300])

    print("\n[23] 同 operationId 跨租户不串")
    shared_op = f"op-shared-{uuid.uuid4().hex[:8]}"
    stock_args = {"operationId": shared_op, "body": {"product_id": "1001", "sku_id": "100101", "diff_type": 1, "num": 1}}
    status, first_tenant = client.call("shop.product.stock.updatestock", stock_args)
    status, second_tenant = client.call("shop.product.stock.updatestock", stock_args, credential=tenant_b)
    check(first_tenant.get("success") is True and second_tenant.get("success") is True,
          "两个租户各自执行成功", json.dumps(second_tenant)[:300])
    check(second_tenant.get("replayed") is not True, "租户 B 没有回放租户 A 的结果")

    print("\n[24] AppSecret 轮换 → 仍可调用（旧 token 作废后重取）")
    status, rotated = client.call(
        "get_product_detail",
        {"operationId": f"op-tenant-e-{uuid.uuid4().hex[:8]}", "productId": "1001"},
        credential={"appId": "wxmock-b", "appSecret": "secret-b-rotated"},
    )
    check(rotated.get("success") is True, "轮换后调用成功", json.dumps(rotated)[:300])

    print("\n[25] /healthz 反映租户数")
    status, health2 = client.get("/healthz")
    tenant_deps = (health2.get("deps") or {}).get("tenants") or {}
    check(tenant_deps.get("registered", 0) >= 2, "已登记租户 ≥2", json.dumps(tenant_deps)[:200])
    check(tenant_deps.get("withToken", 0) >= 2, "已缓存 token 的租户 ≥2", json.dumps(tenant_deps)[:200])

    print(f"\n===== 结果：PASS {PASS} / FAIL {FAIL} =====")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
