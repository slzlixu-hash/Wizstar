#!/usr/bin/env python3
"""抓取微信小店官方文档的 Markdown 版本，缓存到 .doc-cache/。

文档站每个页面都有对应的纯 Markdown 版本（把 .html 换成 .md），
无侧边栏噪音，适合做结构化解析。缓存可随时删除重建。

用法:
    python Tools/mcp-weixin-shop/docgen/collect_docs.py            # 增量抓取
    python Tools/mcp-weixin-shop/docgen/collect_docs.py --force    # 全量重抓
"""

from __future__ import annotations

import argparse
import concurrent.futures as futures
import os
import re
import sys
import time
import urllib.error
import urllib.request

INDEX_URL = "https://developers.weixin.qq.com/doc/store/shop/dev_before/guide.html"
BASE = "https://developers.weixin.qq.com"
HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.normpath(os.path.join(HERE, "..", ".doc-cache"))
UA = "Mozilla/5.0 (compatible; mcp-shop-doc-collector/1.0)"


def _decompress(raw: bytes, encoding: str | None) -> bytes:
    """文档站无视 Accept-Encoding 直接返回 gzip，需自行解压。"""
    encoding = (encoding or "").lower()
    if "gzip" in encoding:
        import gzip

        return gzip.decompress(raw)
    if "deflate" in encoding:
        import zlib

        return zlib.decompress(raw)
    return raw


def fetch(url: str, timeout: int = 45, retries: int = 3) -> str:
    last = None
    for attempt in range(retries):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": UA})
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read()
                raw = _decompress(raw, resp.headers.get("Content-Encoding"))
            return raw.decode("utf-8", errors="replace")
        except (urllib.error.URLError, TimeoutError, OSError) as exc:  # noqa: PERF203
            last = exc
            time.sleep(0.4 * (attempt + 1))
    raise RuntimeError(f"fetch failed: {url}: {last}")


def api_links() -> list[str]:
    html = fetch(INDEX_URL)
    links = sorted(set(re.findall(r'href="(/doc/store/shop/API/[^"#]*?)\.html"', html)))
    return links


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--workers", type=int, default=6)
    args = ap.parse_args()

    os.makedirs(CACHE, exist_ok=True)
    links = api_links()
    print(f"API 文档页: {len(links)}")

    def one(link: str) -> tuple[str, str]:
        name = re.sub(r"^/doc/store/shop/API/", "", link).replace("/", "__")
        path = os.path.join(CACHE, name + ".md")
        if not args.force and os.path.exists(path) and os.path.getsize(path) > 200:
            return link, "cached"
        body = fetch(f"{BASE}{link}.md")
        if len(body) < 200:
            return link, "empty"
        with open(path, "w", encoding="utf-8", newline="\n") as fp:
            fp.write(body)
        return link, "ok"

    stats = {"ok": 0, "cached": 0, "empty": 0}
    failures: list[str] = []
    with futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
        for i, (link, status) in enumerate(pool.map(one, links), start=1):
            if status in stats:
                stats[status] += 1
            else:
                failures.append(link)
            if i % 25 == 0:
                print(f"  {i}/{len(links)} ok={stats['ok']} cached={stats['cached']}")

    total = sum(
        os.path.getsize(os.path.join(CACHE, f))
        for f in os.listdir(CACHE)
        if f.endswith(".md")
    )
    print(f"完成: {stats}, 失败 {len(failures)}, 缓存 {total / 1024:.1f} KB")
    for f in failures:
        print(f"  FAIL {f}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
