# -*- coding: utf-8 -*-
"""把历史上被「二次压缩」的记录解包。

背景：2026-12-09 之前，上传接口会把单文件一律套一层 zip。所以有人传了
「加密的 xxx.zip」之后，磁盘上变成 xxx.zip（里面又装着一个 xxx.zip），
预览只看到外层那一个不认识的条目，输密码的流程根本触发不到。

这个脚本找的正是这种记录：**记录本身是一个 zip，里面只有一个文件，
而这个文件的扩展名也是压缩包**（.zip/.rar/.7z/...）。
把里层原样取出来当成新的记录，删掉外层壳。

用法：
  python tools/unwrap_uploads.py                # 只列清单，不动任何文件（默认）
  python tools/unwrap_uploads.py --apply        # 真的解包
  python tools/unwrap_uploads.py --apply --keep-shell   # 解包但保留外层（调试用）
"""
import argparse
import json
import os
import shutil
import sys
import tempfile
import time
import uuid
import zipfile

BASE_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ZIP_DIR = os.path.join(BASE_DIR, "data", "zips")

ARCHIVE_EXTS = {".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz",
                ".iso", ".cab", ".zipx", ".001"}


def human(n):
    n = float(n or 0)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if n < 1024 or unit == "TB":
            return ("%.1f %s" % (n, unit)) if unit != "B" else ("%d B" % n)
        n /= 1024


def read_meta(name):
    p = os.path.join(ZIP_DIR, name + ".meta.json")
    try:
        with open(p, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def write_meta(name, meta):
    p = os.path.join(ZIP_DIR, name + ".meta.json")
    tmp = p + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(meta, f, ensure_ascii=False, indent=2)
    os.replace(tmp, p)


def inspect(record):
    """返回里层文件信息；不是「套娃」就返回 None"""
    full = os.path.join(ZIP_DIR, record)
    try:
        with zipfile.ZipFile(full) as zf:
            infos = [i for i in zf.infolist() if not i.is_dir()]
            if len(infos) != 1:
                return None
            info = infos[0]
            if info.flag_bits & 0x1:      # 外层自己加密了，读不动，跳过
                return {"skip": "外层 zip 加密了，解不开"}
            inner = info.filename
            ext = os.path.splitext(inner)[1].lower()
            if ext not in ARCHIVE_EXTS:
                return None
            return {"inner": inner, "inner_ext": ext, "size": info.file_size}
    except (OSError, zipfile.BadZipFile):
        return {"skip": "不是完整的 zip"}
    return None


def unique_name(stem, ext, busy):
    cand = stem
    n = 2
    while True:
        name = cand + ext
        if (not os.path.exists(os.path.join(ZIP_DIR, name))
                and (name + ".meta.json") not in busy
                and name not in busy):
            return name
        cand = "%s (%d)" % (stem, n)
        n += 1


def main():
    global ZIP_DIR
    ap = argparse.ArgumentParser()
    ap.add_argument("--apply", action="store_true", help="真的执行（默认只列清单）")
    ap.add_argument("--keep-shell", action="store_true", help="解包后保留外层 zip")
    ap.add_argument("--dir", default=ZIP_DIR)
    args = ap.parse_args()

    ZIP_DIR = os.path.abspath(args.dir)
    if not os.path.isdir(ZIP_DIR):
        print("目录不存在：%s" % ZIP_DIR)
        return 2

    records = sorted(n for n in os.listdir(ZIP_DIR)
                     if n.lower().endswith(".zip") and not n.startswith("."))
    busy = set(os.listdir(ZIP_DIR))
    found = []
    for rec in records:
        r = inspect(rec)
        if not r:
            continue
        if "skip" in r:
            print("  跳过 %s：%s" % (rec, r["skip"]))
            continue
        found.append((rec, r))

    if not found:
        print("没有发现被二次压缩的记录，什么都不用做。")
        return 0

    print("发现 %d 条被套娃的记录：" % len(found))
    for rec, r in found:
        print("  %-40s  里面是 %s（%s）" % (rec, r["inner"], human(r["size"])))

    if not args.apply:
        print("\n这是预演，没有改动任何文件。确认没问题后加 --apply 再跑一次。")
        return 0

    ok = 0
    for rec, r in found:
        src = os.path.join(ZIP_DIR, rec)
        stem = os.path.splitext(r["inner"].split("/")[-1])[0]
        ext = r["inner_ext"]
        new_name = unique_name(stem, ext, busy)
        new_path = os.path.join(ZIP_DIR, new_name)
        tmp = os.path.join(tempfile.gettempdir(), "unwrap_%s%s" % (uuid.uuid4().hex, ext))
        try:
            # 1) 先把里层原样抽到临时文件
            with zipfile.ZipFile(src) as zf:
                info = zf.getinfo(r["inner"])
                with zf.open(info) as fsrc, open(tmp, "wb") as fdst:
                    shutil.copyfileobj(fsrc, fdst, 1024 * 1024)
            got = os.path.getsize(tmp)
            if got != r["size"]:
                raise ValueError("抽出来的大小不对：%d ≠ %d" % (got, r["size"]))
            # 2) 放到正式名字（此时外层还在，所以先写临时名再替换）
            staging = new_path + ".unwrap_tmp"
            shutil.move(tmp, staging)
            tmp = None
            old_meta = read_meta(rec)
            # 3) 写新记录
            os.replace(staging, new_path)
            write_meta(new_name, {
                "name": new_name,
                "kind": "archive" if ext != ".zip" else "files",
                "file_count": 1,
                "dir_count": 0,
                "total_bytes": got,
                "created": old_meta.get("created") or time.time(),
                "requested_name": stem,
                "saved_as_is": True,
                "ext": ext,
                "unwrapped_from": rec,
            })
            # 4) 删外层
            if not args.keep_shell:
                os.remove(src)
                meta_old = src + ".meta.json"
                if os.path.isfile(meta_old):
                    os.remove(meta_old)
            busy.add(new_name)
            ok += 1
            print("  ✓ %s  →  %s（%s）" % (rec, new_name, human(got)))
        except Exception as exc:
            print("  ✗ %s 失败：%s" % (rec, exc))
            if tmp and os.path.isfile(tmp):
                os.remove(tmp)
            staging = new_path + ".unwrap_tmp"
            if os.path.isfile(staging):
                os.remove(staging)

    print("\n完成：解包 %d 条。" % ok)
    return 0


if __name__ == "__main__":
    sys.exit(main())
