#!/usr/bin/env python3
"""本地 mock 微信小店 OpenAPI，用于 mcp-weixin-shop 的离线冒烟测试。

覆盖冒烟测试用到的接口：
  POST /cgi-bin/stable_token
  POST /channels/ec/product/list/get
  POST /channels/ec/product/get
  POST /channels/ec/product/add
  POST /channels/ec/product/update
  POST /channels/ec/product/auditfree
  POST /channels/ec/product/listing
  POST /channels/ec/product/delisting
  POST /channels/ec/product/audit/cancel
  POST /channels/ec/product/stock/update
  POST /channels/ec/product/stock/get
  POST /shop/ec/category/all
"""

from __future__ import annotations

import argparse
import json
import re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

PRODUCTS = {
    "1001": {
        "product_id": "1001",
        "title": "夏季纯棉短袖T恤 男款",
        "short_title": "纯棉T恤",
        "status": 5,
        "min_price": 5900,
        "total_sold_num": 128,
        "head_imgs": ["https://mmecimage.cn/p/mock/1001-1.jpg"],
        "cats": [{"cat_id": "1"}, {"cat_id": "2"}, {"cat_id": "3"}],
        "skus": [
            {"sku_id": "100101", "sale_price": 5900, "stock_num": 20, "status": 5},
            {"sku_id": "100102", "sale_price": 6900, "stock_num": 5, "status": 5},
        ],
        "edit_time": "2026-10-20 10:00:00",
    },
    "1002": {
        "product_id": "1002",
        "title": "防紫外线遮阳帽",
        "status": 5,
        "min_price": 2900,
        "total_sold_num": 42,
        "head_imgs": ["https://mmecimage.cn/p/mock/1002-1.jpg"],
        "skus": [{"sku_id": "100201", "sale_price": 2900, "stock_num": 8, "status": 5}],
    },
    "1003": {
        "product_id": "1003",
        "title": "儿童运动水杯 500ml",
        "status": 11,
        "min_price": 3900,
        "total_sold_num": 7,
        "head_imgs": ["https://mmecimage.cn/p/mock/1003-1.jpg"],
        "skus": [{"sku_id": "100301", "sale_price": 3900, "stock_num": 0, "status": 11}],
    },
}

CALLS: list[str] = []


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt: str, *args) -> None:  # noqa: A003
        print(f"[mock] {self.command} {self.path} -> {fmt % args}")

    def do_POST(self) -> None:  # noqa: N802
        parsed = urlparse(self.path)
        path = parsed.path
        access_token = parse_qs(parsed.query).get("access_token", [""])[0]
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length) if length else b""
        try:
            body = json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            body = {}

        CALLS.append(path)
        print(f"[mock] {path} body={json.dumps(body, ensure_ascii=False)[:200]}")

        if path == "/cgi-bin/stable_token":
            # 每个 appid 发不同 token，便于验证多租户 token 隔离
            appid = str(body.get("appid", "unknown"))
            return self._json({"access_token": f"tok-{appid}", "expires_in": 7200})

        if path == "/channels/ec/product/list/get":
            status = body.get("status")
            ids = [pid for pid, p in PRODUCTS.items() if status in (None, 0) or p["status"] == status]
            return self._json(
                {
                    "errcode": 0,
                    "errmsg": "ok",
                    "product_ids": ids,
                    "next_key": "",
                    "total_num": len(ids),
                }
            )

        if path == "/channels/ec/product/get":
            pid = str(body.get("product_id"))
            product = PRODUCTS.get(pid)
            if product is None:
                return self._json({"errcode": 10020052, "errmsg": "商品不存在"})
            payload = {"errcode": 0, "errmsg": "ok"}
            data_type = body.get("data_type", 1)
            # 回显本次调用使用的 token，供多租户隔离断言
            echoed = {**product, "_echo_token": access_token}
            if data_type in (1, 3):
                payload["product"] = echoed
            if data_type in (2, 3):
                payload["edit_product"] = {**echoed, "edit_status": 4}
            if data_type == 2:
                payload["audit_info"] = {"user_strategy_flag_list": []}
            return self._json(payload)

        if path == "/channels/ec/product/add":
            new_id = str(2000 + len(PRODUCTS))
            PRODUCTS[new_id] = {
                "product_id": new_id,
                "title": body.get("title", "mock"),
                "status": 5 if body.get("listing") == 1 else 0,
                "min_price": 1000,
                "skus": [],
            }
            return self._json(
                {"errcode": 0, "errmsg": "ok", "data": {"product_id": new_id, "create_time": "2026-10-27 22:00:00"}}
            )

        if path == "/channels/ec/product/update":
            return self._json({"errcode": 0, "errmsg": "ok", "data": {"product_id": body.get("product_id")}})

        if path == "/channels/ec/product/listing":
            pid = str(body.get("product_id"))
            if pid in PRODUCTS:
                PRODUCTS[pid]["status"] = 5
            return self._json({"errcode": 0, "errmsg": "ok"})

        if path == "/channels/ec/product/delisting":
            pid = str(body.get("product_id"))
            if pid not in PRODUCTS:
                return self._json({"errcode": 10020052, "errmsg": "商品不存在"})
            PRODUCTS[pid]["status"] = 11
            return self._json({"errcode": 0, "errmsg": "ok"})

        if path == "/channels/ec/product/audit/cancel":
            return self._json({"errcode": 0, "errmsg": "ok"})

        if path == "/channels/ec/product/auditfree":
            return self._json({"errcode": 0, "errmsg": "ok"})

        if path == "/channels/ec/product/stock/update":
            pid = str(body.get("product_id"))
            sku_id = str(body.get("sku_id"))
            product = PRODUCTS.get(pid)
            if product is None:
                return self._json({"errcode": 10020052, "errmsg": "商品不存在"})
            for sku in product.get("skus", []):
                if str(sku["sku_id"]) == sku_id:
                    diff_type = body.get("diff_type")
                    num = body.get("num", 0)
                    if diff_type == 1:
                        sku["stock_num"] += num
                    elif diff_type == 2:
                        if sku["stock_num"] < num:
                            return self._json({"errcode": 10020219, "errmsg": "库存不足以减扣"})
                        sku["stock_num"] -= num
                    else:
                        sku["stock_num"] = num
                    return self._json({"errcode": 0, "errmsg": "ok"})
            return self._json({"errcode": 10020052, "errmsg": "sku 不存在"})

        if path == "/channels/ec/product/stock/get":
            pid = str(body.get("product_id"))
            sku_id = str(body.get("sku_id"))
            product = PRODUCTS.get(pid) or {}
            for sku in product.get("skus", []):
                if str(sku["sku_id"]) == sku_id:
                    return self._json({"errcode": 0, "errmsg": "ok", "data": {"sku_id": sku_id, "stock_num": sku["stock_num"]}})
            return self._json({"errcode": 10020052, "errmsg": "商品不存在"})

        if path == "/shop/ec/category/all":
            return self._json({"errcode": 0, "errmsg": "ok", "cats": [{"cat_id": "1", "name": "服饰"}]})

        return self._json({"errcode": 10020051, "errmsg": f"mock 未实现该接口：{path}"})

    def do_GET(self) -> None:  # noqa: N802
        if self.path.split("?")[0] == "/__calls":
            return self._json({"calls": CALLS})
        self.send_response(404)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def _json(self, payload: dict) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=5299)
    args = ap.parse_args()
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"mock wechat shop api on http://127.0.0.1:{args.port}")
    server.serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
