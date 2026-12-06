# -*- coding: utf-8 -*-
"""验证 /dz/ 单文件直链真的支持多线程分段：并发 4 段 Range 下载后拼起来，
和整份下载、和 zip 里的原始条目三方比对（字节数与 CRC32 都要一致）。"""
import hashlib
import io
import json
import sys
import threading
import urllib.parse
import urllib.request
import zipfile

BASE = "http://127.0.0.1:8000"
TOKEN = sys.argv[1]
ZIP = sys.argv[2]
ENTRY = sys.argv[3]
ZIP_PATH = sys.argv[4]

url = BASE + "/api/zip-entry-link?name=%s&entry=%s" % (
    urllib.parse.quote(ZIP, safe=""), urllib.parse.quote(ENTRY, safe=""))
req = urllib.request.Request(url, headers={"X-Access-Token": TOKEN})
info = json.loads(urllib.request.urlopen(req, timeout=60).read().decode("utf-8"))
if not info.get("ok"):
    raise SystemExit("拿不到直链: %s" % info)
link = BASE + info["url"]
size = info["size"]
print("直链:", link[:70], "…")
print("声明大小:", size)

# 1) 整份下载
one = urllib.request.urlopen(link, timeout=600).read()
print("整份下载:", len(one), "字节")

# 2) 并发 4 段
n = 4
parts = [b""] * n
errors = []


def grab(i):
    a = size * i // n
    b = size * (i + 1) // n - 1
    r = urllib.request.Request(link, headers={"Range": "bytes=%d-%d" % (a, b)})
    try:
        resp = urllib.request.urlopen(r, timeout=600)
        if resp.status != 206:
            errors.append("段%d 状态 %d" % (i, resp.status))
            return
        parts[i] = resp.read()
    except Exception as exc:
        errors.append("段%d 失败: %s" % (i, exc))


ths = [threading.Thread(target=grab, args=(i,)) for i in range(n)]
[t.start() for t in ths]
[t.join() for t in ths]
if errors:
    raise SystemExit("; ".join(errors))
joined = b"".join(parts)
print("四段拼起来:", len(joined), "字节", "各段:", [len(p) for p in parts])

# 3) zip 里的原始条目
with zipfile.ZipFile(ZIP_PATH) as zf:
    raw = zf.read(zf.getinfo(ENTRY))
print("zip 内原始:", len(raw), "字节")


def h(b):
    return hashlib.sha256(b).hexdigest()


ok = True
if len(one) != size or len(joined) != size or len(raw) != size:
    print("✗ 长度不一致"); ok = False
if h(one) != h(raw):
    print("✗ 整份下载与 zip 内容不一致"); ok = False
if h(joined) != h(raw):
    print("✗ 分段拼接与 zip 内容不一致"); ok = False
print("sha256(整份) =", h(one)[:32])
print("sha256(分段) =", h(joined)[:32])
print("sha256(zip)  =", h(raw)[:32])
print("✓ 多线程分段下载结果与原始文件完全一致" if ok else "✗ 校验失败")
