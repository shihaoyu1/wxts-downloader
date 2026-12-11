# -*- coding: utf-8 -*-
"""文件站深度一致性测试（CI 承重，FR-QA-03 纪律：任何断言失败 → 退出码非 0）。

覆盖：
  A. 签名直链新语义（FR-SRV-01）：exp-nonce-sig 三段式、篡改 403、换名 403
  B. 已受理会话宽限（FR-SRV-02）：过期+活跃会话 → 仍放行；过期+无会话 → 403
  C. ETag / If-Range / If-None-Match（FR-SRV-04）：304 / 匹配 206 / 不匹配 200
  D. /api/tool-version 签名清单（FR-SEC-02）：RSA-SHA256 验签 + 篡改拒绝 + key_id 配对对账
  E. zip-raw 内部门令（PR#1 语义回归）：无门令 403
  F. bench 双限速模式（FR-QA-01）：global / per-connection 可切换且 X-Limit-Mode 如实标注

用法：python tools/site_conformance_test.py [端口]
"""
import base64
import hashlib
import hmac
import json
import os
import secrets
import shutil
import signal
import subprocess
import sys
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass
import tempfile
import time
import urllib.request
import urllib.error

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
sys.path.insert(0, os.path.join(REPO, "site"))

PORT = int(sys.argv[1]) if len(sys.argv) > 1 and sys.argv[1].isdigit() else 8170
BASE = "http://127.0.0.1:%d" % PORT

FAILS = []


def ck(ok, msg):
    print(("[PASS] " if ok else "[FAIL] ") + msg)
    if not ok:
        FAILS.append(msg)


def http(method, path, headers=None, body=None):
    req = urllib.request.Request(BASE + path, data=body, method=method)
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


def dl_hmac(secret, name, nonce, exp):
    msg = json.dumps(["dl", "GET", "/dl/" + name, name, nonce, exp, "sig1"],
                     ensure_ascii=False, separators=(",", ":"))
    return hmac.new(secret.encode("utf-8"), msg.encode("utf-8"), hashlib.sha256).hexdigest()[:32]


def setup_site(workdir):
    """把 site/ 复制到临时目录运行，避免污染仓库；预置已知 dl_secret。"""
    dst = os.path.join(workdir, "site")
    os.makedirs(dst, exist_ok=True)
    for f in ("server.py", "security.py", "updatesig.py",
              "index.html", "admin.html", "app.js", "style.css", "favicon.svg"):
        shutil.copy(os.path.join(REPO, "site", f), os.path.join(dst, f))
    static = os.path.join(dst, "static")
    os.makedirs(static, exist_ok=True)
    for f in ("index.html", "admin.html", "app.js", "style.css", "favicon.svg"):
        shutil.copy(os.path.join(REPO, "site", f), os.path.join(static, f))
    tools_dir = os.path.join(static, "tools")
    os.makedirs(tools_dir, exist_ok=True)
    # 已知 dl_secret → 可以离线构造合法 token
    dl_secret = secrets.token_hex(32)
    with open(os.path.join(dst, "config.json"), "w", encoding="utf-8") as f:
        json.dump({"dl_secret": dl_secret, "admin_pass": "conformance-admin"}, f)
    # 工具版本文件 + 假 exe → /api/tool-version 可算 sha256 并签名
    with open(os.path.join(tools_dir, "多线程下载器.exe"), "wb") as f:
        f.write(os.urandom(4096))
    with open(os.path.join(tools_dir, "version.json"), "w", encoding="utf-8") as f:
        json.dump({"windows": {"version": "2.11"}, "manifest_version": 7}, f)
    # 测试数据文件（作为直链资源）
    zips = os.path.join(dst, "data", "zips")
    os.makedirs(zips, exist_ok=True)
    with open(os.path.join(zips, "conf-test.zip"), "wb") as f:
        f.write(os.urandom(256 * 1024))
    return dst, dl_secret


def main():
    work = tempfile.mkdtemp(prefix="wxts-conf-")
    site_dir, dl_secret = setup_site(work)

    # 签名私钥 → 服务端可签清单
    import updatesig
    key = updatesig.generate_keypair(2048)
    with open(os.path.join(site_dir, "update_key.json"), "w", encoding="utf-8") as f:
        json.dump({"n": key["n"], "e": key["e"], "d": key["d"]}, f)

    env = dict(os.environ)
    env["NB_PORT"] = str(PORT)
    env.pop("NB_MAX_UPLOAD_MB", None)
    proc = subprocess.Popen([sys.executable, os.path.join(site_dir, "server.py"), "--no-open"],
                            cwd=site_dir, env=env,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    bench_procs = []
    try:
        deadline = time.time() + 10
        ok = False
        while time.time() < deadline:
            try:
                st, _, _ = http("GET", "/")
                if st == 200:
                    ok = True
                    break
            except Exception:
                pass
            time.sleep(0.3)
        ck(ok, "服务启动（首页 200）")

        name = "conf-test.zip"
        # ── A. 三段式 token：合法 / 篡改 / 换名 ──
        exp = int(time.time()) + 600
        nonce = secrets.token_hex(8)
        tok = "%d-%s-%s" % (exp, nonce, dl_hmac(dl_secret, name, nonce, exp))
        st, hdr, _ = http("GET", "/dl/%s/%s" % (tok, name))
        ck(st == 200, "A1 直链 200（合法三段式 token）")
        ck(hdr.get("ETag", "").startswith('"wxts-'), "A2 响应带强 ETag")
        ck(hdr.get("Accept-Ranges") == "bytes", "A3 响应带 Accept-Ranges")
        etag = hdr.get("ETag", "")

        bad = "%d-%s-%s" % (exp, nonce, ("0" * 32 if dl_hmac(dl_secret, name, nonce, exp)[0] != "0" else "f" * 32))
        st, _, _ = http("GET", "/dl/%s/%s" % (bad, name))
        ck(st == 403, "A4 篡改签名 → 403")

        st, _, _ = http("GET", "/dl/%s/other.zip" % tok)
        ck(st in (403, 404), "A5 换文件名 → 403/404（名字绑定）")

        # ── C. ETag / If-Range / If-None-Match ──
        st, hdr, body = http("GET", "/dl/%s/%s" % (tok, name), {"Range": "bytes=0-1023"})
        ck(st == 206 and len(body) == 1024, "C1 Range 206 + 1024 字节")
        cr = hdr.get("Content-Range", "")
        ck(cr.startswith("bytes 0-1023/"), "C2 Content-Range 起点对齐")

        st, _, body = http("GET", "/dl/%s/%s" % (tok, name),
                           {"Range": "bytes=0-1023", "If-Range": etag})
        ck(st == 206 and len(body) == 1024, "C3 If-Range 匹配 → 206 续传")

        st, _, body = http("GET", "/dl/%s/%s" % (tok, name),
                           {"Range": "bytes=0-1023", "If-Range": '"wxts-dead-beef"'})
        ck(st == 200 and len(body) == 256 * 1024, "C4 If-Range 不匹配 → 200 全量（不拼新旧字节）")

        st, hdr, body = http("GET", "/dl/%s/%s" % (tok, name), {"If-None-Match": etag})
        ck(st == 304 and len(body) == 0, "C5 If-None-Match → 304（FR-UX-03 服务端支撑）")

        # ── B. 会话宽限（FR-SRV-02）──
        # B1：有效期内先访问一次 → 服务端记下会话（nonce → 活跃）
        n2 = secrets.token_hex(8)
        exp2 = int(time.time()) + 600
        tok2 = "%d-%s-%s" % (exp2, n2, dl_hmac(dl_secret, name, n2, exp2))
        st, _, _ = http("GET", "/dl/%s/%s" % (tok2, name))
        ck(st == 200, "B1 会话建立（有效期内访问 200）")
        # B2：同一 nonce、过期时间 → 宽限期内仍放行
        old_exp = int(time.time()) - 60
        tok2_old = "%d-%s-%s" % (old_exp, n2, dl_hmac(dl_secret, name, n2, old_exp))
        st, _, _ = http("GET", "/dl/%s/%s" % (tok2_old, name))
        ck(st == 200, "B2 过期但会话活跃 → 仍放行（已受理会话宽限）")
        # B3：全新 nonce、过期 → 403
        n3 = secrets.token_hex(8)
        exp3 = int(time.time()) - 60
        tok3 = "%d-%s-%s" % (exp3, n3, dl_hmac(dl_secret, name, n3, exp3))
        st, _, _ = http("GET", "/dl/%s/%s" % (tok3, name))
        ck(st == 403, "B3 过期且无会话 → 403")

        # ── E. zip-raw 内部端点 ──
        st, _, _ = http("GET", "/api/zip-raw?name=x.zip&entry=y")
        ck(st == 403, "E1 zip-raw 无门令 → 403")

        # ── D. /api/tool-version 签名清单 ──
        st, _, body = http("GET", "/api/tool-version")
        ck(st == 200, "D1 tool-version 200")
        tv = json.loads(body.decode("utf-8"))
        man = tv.get("manifest") or {}
        ck(bool(man.get("sig")), "D2 清单带签名")
        payload = base64.b64decode(man.get("payload", ""))
        ck(updatesig.rsa_verify(updatesig.pub_of(key), payload, base64.b64decode(man["sig"])),
           "D3 RSA-SHA256 验签通过")
        pj = json.loads(payload.decode("utf-8"))
        ck(pj.get("manifest_version") == 7 and pj.get("windows", {}).get("version") == "2.11",
           "D4 清单内容（manifest_version=7, windows 2.11）")
        # 篡改 payload → 验签必失败（模拟中间人替换版本号）
        fake = json.loads(payload.decode("utf-8"))
        fake["windows"]["version"] = "99.9"
        fake_bytes = json.dumps(fake, ensure_ascii=False, sort_keys=True,
                                separators=(",", ":")).encode("utf-8")
        ck(not updatesig.rsa_verify(updatesig.pub_of(key), fake_bytes, base64.b64decode(man["sig"])),
           "D5 篡改清单内容 → 验签失败（拒绝中间人替换）")
        # key_id（公钥指纹）配对对账：签名载荷里声明「用哪把钥匙签的」，
        # 客户端验签失败时拿它与自己的信任链对比（2026-12 轮换事故的教训）
        ck(pj.get("key_id") == updatesig.key_fingerprint(updatesig.pub_of(key)),
           "D6 签名载荷 key_id = 服务端私钥配对公钥的指纹")
        ck(man.get("key_id") == pj.get("key_id"),
           "D7 manifest 信封 key_id 与签名载荷一致（运维裸眼对账用）")

        # ── F. bench 双限速模式 ──
        # bench 启动要先生成 64MB 随机文件，用轮询等就绪
        for mode in ("global", "per-connection"):
            bp = PORT + 1 if mode == "global" else PORT + 2
            bench_procs.append(subprocess.Popen(
                [sys.executable, os.path.join(HERE, "bench_server.py"), str(bp), "2",
                 "--limit-mode=" + mode, "--file=" + os.path.join(work, "bench-%s.bin" % mode)],
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
            ready, last_err = False, None
            deadline = time.time() + 60
            while time.time() < deadline:
                try:
                    req = urllib.request.Request("http://127.0.0.1:%d/" % bp)
                    req.add_header("Range", "bytes=0-1023")
                    with urllib.request.urlopen(req, timeout=10) as r:
                        ck(r.status == 206 and r.headers.get("X-Limit-Mode") == mode,
                           "F-%s bench 模式 %s：206 且 X-Limit-Mode 如实标注" % (mode, mode))
                        ready = True
                        break
                except Exception as e:
                    last_err = e
                    time.sleep(1.0)
            if not ready:
                ck(False, "F-%s bench 模式 %s 未就绪（%s）" % (mode, mode, last_err))
    finally:
        for p in bench_procs:
            try:
                p.send_signal(signal.SIGTERM)
            except Exception:
                pass
        try:
            proc.terminate()
        except Exception:
            pass
        shutil.rmtree(work, ignore_errors=True)

    print()
    if FAILS:
        print("一致性测试失败 %d 项：" % len(FAILS))
        for f in FAILS:
            print("  - " + f)
        sys.exit(1)
    print("一致性测试全部通过（A/B/C/D/E/F 六组）")
    sys.exit(0)


if __name__ == "__main__":
    main()
