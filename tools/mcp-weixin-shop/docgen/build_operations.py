#!/usr/bin/env python3
"""把 .doc-cache/ 里的官方 Markdown 解析成操作目录 Catalog/operations.json。

设计取舍：
- 官方文档的「请求体」是**扁平参数表**，嵌套结构只写在「说明」文字里，无法可靠还原。
  因此生成的 inputSchema 只声明顶层字段类型，并且**不强制 required**——真正的
  必填校验交给微信服务端（返回 1002xxxx 业务码），本服务再把错误归一化。
- 接口路径、参数名、类型、枚举、错误码、权限集全部来自文档，不手写，避免人工抄错；
  文档变更后重跑本脚本即可。
"""

from __future__ import annotations

import json
import os
import re
import sys
import datetime

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.normpath(os.path.join(HERE, "..", ".doc-cache"))
OUT = os.path.normpath(os.path.join(HERE, "..", "Catalog", "operations.json"))
DOC_BASE = "https://developers.weixin.qq.com"

MODULE_CN = {
    "apimgnt": "通用",
    "channels-shop-product": "商品管理",
    "channels-shop-order": "订单管理",
    "channels-shop-aftersale": "售后管理",
    "channels-shop-category": "类目管理",
    "category-rule": "类目规则",
    "channels-shop-delivery": "物流发货",
    "funds": "资金结算",
    "coupon": "营销管理",
    "brand": "品牌资质",
    "homepage": "主页管理",
    "storemanage": "店铺管理",
    "kf": "商家客服",
    "qic": "质检管理",
    "warehouse": "区域仓库",
    "league": "优选联盟",
    "supplier": "代发管理",
    "supply": "供货管理",
    "wecom": "企业微信",
    "miniandstore": "连接小程序",
    "compass": "罗盘商家版",
    "vip": "会员营销",
    "wxamember": "小程序会员",
    "subsidy": "国补管理",
    "platformkf": "客诉工单",
    "favorite": "收藏管理",
}

MUTATING_VERBS = (
    "add", "update", "delete", "remove", "create", "set", "change", "modify",
    "submit", "apply", "accept", "reject", "cancel", "close", "listing",
    "delisting", "upload", "print", "bind", "assign", "distribute", "send",
    "withdraw", "reorder", "hide", "top", "clear", "reset", "push", "sync",
    "auditfree", "approve", "refuse", "operate", "stop", "finish",
)

SLOW_OPS = {
    "addproduct": 120000,
    "updateproduct": 120000,
    "updateproductauditfree": 120000,
    "listingproduct": 60000,
    "delistingproduct": 60000,
    "deleteproduct": 60000,
    "img_upload": 90000,
    "img_uploadv2": 90000,
    "qualificationupload": 90000,
    "cosupload": 90000,
}

FENCE_RE = re.compile(r"```(?:json|bash|text)?\s*\n(.*?)```", re.S)
HEAD_RE = re.compile(r"^(#{2,3})\s+(.*)$", re.M)


def slug(text: str) -> str:
    s = re.sub(r"[^A-Za-z0-9_]+", "_", text).strip("_").lower()
    return s or "op"


def load_blocks(md: str):
    """返回 [(heading_path, block_text, block_index)]，按小节归属。"""
    sections: list[tuple[str, str]] = []
    matches = list(HEAD_RE.finditer(md))
    if not matches:
        return [("", md, i) for i, b in enumerate(FENCE_RE.findall(md))]
    for idx, m in enumerate(matches):
        start = m.end()
        end = matches[idx + 1].start() if idx + 1 < len(matches) else len(md)
        sections.append((m.group(2).strip(), md[start:end]))
    out = []
    for heading, body in sections:
        for block in FENCE_RE.findall(body):
            out.append((heading, block))
    return out


def parse_json_block(block: str):
    text = block.strip()
    if not text.startswith(("[", "{")):
        return None
    try:
        return json.loads(text)
    except json.JSONDecodeError:
        # 文档里偶有行尾注释 / 尾逗号
        cleaned = re.sub(r"//[^\n]*", "", text)
        cleaned = re.sub(r",(\s*[}\]])", r"\1", cleaned)
        try:
            return json.loads(cleaned)
        except json.JSONDecodeError:
            return None


def as_param_list(obj) -> list[dict]:
    if isinstance(obj, dict):
        obj = [obj]
    if not isinstance(obj, list):
        return []
    out = []
    for item in obj:
        if not isinstance(item, dict) or "参数名" not in item:
            continue
        out.append(
            {
                "name": str(item.get("参数名", "")).strip(),
                "type": str(item.get("类型", "")).strip() or "object",
                "required": str(item.get("必填", "")).strip() == "是",
                "description": str(item.get("说明", "")).strip(),
                "example": item.get("示例"),
                "enum": item.get("枚举") if isinstance(item.get("枚举"), list) else None,
            }
        )
    return [p for p in out if p["name"]]


def parse_enum_section(heading: str, block: str) -> tuple[str, list[str]] | None:
    """`### Body.status \\`Enum\\`` + [{枚举值, 描述}] → (status, ["0=初始值", ...])"""
    m = re.search(r"(?:Body|Query|Path)\.([A-Za-z0-9_\.\[\]]+)", heading)
    if not m:
        return None
    values = parse_json_block(block)
    if isinstance(values, list):
        rendered = []
        for v in values:
            if not isinstance(v, dict):
                continue
            code = str(v.get("枚举值", "")).strip()
            desc = str(v.get("描述", "")).strip()
            if code:
                rendered.append(f"{code}={desc}" if desc else code)
        if rendered:
            return m.group(1), rendered
    return None


def parse_errors(block: str) -> list[dict]:
    data = parse_json_block(block)
    if not isinstance(data, list):
        return []
    out = []
    for item in data:
        if not isinstance(item, dict) or "错误码" not in item:
            continue
        out.append(
            {
                "code": str(item.get("错误码", "")).strip(),
                "message": str(item.get("错误描述", "")).strip(),
                "solution": str(item.get("解决方案", "")).strip(),
            }
        )
    return out


def parse_scope(block: str) -> list[str]:
    data = parse_json_block(block)
    if isinstance(data, dict):
        data = [data]
    if not isinstance(data, list):
        return []
    out = []
    for item in data:
        if isinstance(item, dict):
            out.extend(k for k, v in item.items() if str(v).strip() == "✔")
    return sorted(set(out))


def parse_one(path: str) -> dict | None:
    with open(path, "r", encoding="utf-8") as fp:
        md = fp.read()

    fname = os.path.basename(path)[: -len(".md")]
    parts = fname.split("__")
    prefix = parts[0]
    sub = parts[1] if len(parts) > 2 else ""
    doc_path = "/doc/store/shop/API/" + "/".join(parts) + ".html"

    m_name = re.search(r"接口英文名：\s*([A-Za-z0-9_]+)", md)
    if not m_name:
        return None
    english = m_name.group(1)

    m_title = re.search(r"^#\s+(.+)$", md, re.M)
    cn_name = m_title.group(1).strip() if m_title else english

    m_call = re.search(r"^(POST|GET)\s+(https://api\.weixin\.qq\.com[^\s`]+)", md, re.M)
    if not m_call:
        return None
    method = m_call.group(1).upper()
    full_url = m_call.group(2).split("?")[0]
    api_path = full_url.replace("https://api.weixin.qq.com", "")

    query: list[dict] = []
    body: list[dict] = []
    response: list[dict] = []
    errors: list[dict] = []
    scope: list[str] = []
    enums: dict[str, list[str]] = {}
    multipart = "multipart/form-data" in md

    for heading, block in load_blocks(md):
        h = heading
        if "枚举" in h or "Enum" in h or re.match(r"^(Body|Query|Path)\.", h):
            parsed = parse_enum_section(h, block)
            if parsed:
                enums[parsed[0]] = parsed[1]
            continue
        data = parse_json_block(block)
        if data is None:
            continue
        if "错误码" in h:
            errors.extend(parse_errors(block))
        elif "适用范围" in h:
            scope = parse_scope(block)
        elif "返回体" in h or "返回参数" in h:
            response.extend(as_param_list(data))
        elif "请求参数" in h or h.startswith(("查询参数", "请求体")):
            params = as_param_list(data)
            if not params:
                continue
            if "查询参数" in h:
                query.extend(params)
            else:
                body.extend(params)

    for p in query + body:
        key = p["name"]
        if key in enums:
            p["enum"] = enums[key]

    # access_token 由客户端注入，不暴露给工具调用方
    query = [p for p in query if p["name"] != "access_token"]

    permission = re.search(r"该接口所属的权限集\s*id\s*为：([0-9、,\s]+)", md)
    permission_sets = (
        [x.strip() for x in re.split(r"[、,]", permission.group(1)) if x.strip()]
        if permission
        else []
    )

    notes = ""
    m_note = re.search(r"##\s*\d*\.?\s*注意事项\s*\n(.*?)(?=\n##\s|\Z)", md, re.S)
    if m_note:
        notes = re.sub(r"\n{2,}", "\n", m_note.group(1)).strip()[:1200]

    module_key = prefix.replace("channels-shop-", "")
    if sub and sub not in ("shop",):
        module_key = f"{module_key}.{sub}"
    if prefix == "apimgnt" and sub:
        module_key = f"apimgnt.{sub}"

    name_lower = api_path.lower()
    mutating = any(f"/{v}" in name_lower for v in MUTATING_VERBS) or api_path.endswith(
        tuple(f"/{v}" for v in MUTATING_VERBS)
    )
    if method == "GET" or (
        english.lower().startswith("get") and name_lower.endswith(("/get", "/list"))
    ):
        mutating = False
    if api_path.startswith("/shop/ec/basics/img/upload"):
        mutating = True

    return {
        "id": f"{module_key}.{english}",
        "englishName": english,
        "cnName": cn_name,
        "module": module_key,
        "moduleCn": MODULE_CN.get(prefix, prefix),
        "method": method,
        "path": api_path,
        "docUrl": DOC_BASE + doc_path,
        "multipart": multipart,
        "mutating": bool(mutating),
        "timeoutMs": SLOW_OPS.get(english, 15000),
        "permissionSets": permission_sets,
        "scope": scope,
        "query": query,
        "body": body,
        "response": response,
        "errors": errors,
        "notes": notes,
    }


def main() -> int:
    if not os.path.isdir(CACHE):
        print("缺少 .doc-cache/，先跑 docgen/collect_docs.py", file=sys.stderr)
        return 2
    files = sorted(
        os.path.join(CACHE, f) for f in os.listdir(CACHE) if f.endswith(".md")
    )
    ops, skipped, failures = [], [], []
    seen_ids: dict[str, int] = {}
    for f in files:
        try:
            op = parse_one(f)
        except Exception as exc:  # noqa: BLE001
            failures.append((os.path.basename(f), repr(exc)))
            continue
        if op is None:
            skipped.append(os.path.basename(f))
            continue
        if op["id"] in seen_ids:
            seen_ids[op["id"]] += 1
            op["id"] = f"{op['id']}_{seen_ids[op['id']]}"
        else:
            seen_ids[op["id"]] = 1
        ops.append(op)

    ops.sort(key=lambda o: (o["module"], o["englishName"]))
    payload = {
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"),
        "source": "https://developers.weixin.qq.com/doc/store/shop/API/",
        "count": len(ops),
        "operations": ops,
    }
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8", newline="\n") as fp:
        json.dump(payload, fp, ensure_ascii=False, indent=1)

    print(f"解析 {len(files)} 篇 → 操作 {len(ops)} 个；跳过 {len(skipped)}；异常 {len(failures)}")
    for name, err in failures:
        print(f"  ERR {name}: {err}", file=sys.stderr)
    if skipped:
        print("  跳过（无英文名/调用方式）:", ", ".join(skipped[:10]))
    no_body = sum(1 for o in ops if not o["body"])
    print(f"  带请求体: {len(ops) - no_body}；无请求体: {no_body}；多部分表单: {sum(1 for o in ops if o['multipart'])}")
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
