# -*- coding: utf-8 -*-
"""生成一份**测试用**的已签名更新清单（给 CI 验证客户端 --check-manifest 用）。

用法：
  python tools/make_test_manifest.py <private_key.json> <out.json> <manifest_version> [--tamper]

  --tamper：签完名后把 payload 里的版本号改掉（模拟中间人篡改），
            客户端验签应当失败、退出码 2。
"""
import base64
import json
import os
import sys
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "site"))
import updatesig  # noqa: E402


def main():
    args = [a for a in sys.argv[1:]]
    tamper = "--tamper" in args
    args = [a for a in args if not a.startswith("--")]
    if len(args) < 3:
        print(__doc__)
        sys.exit(2)
    key_path, out_path, mv = args[0], args[1], args[2]
    key = updatesig.load_key(key_path)
    if not key or "d" not in key:
        print("私钥不可读: %s" % key_path)
        sys.exit(2)

    payload_obj = {
        "manifest_version": int(mv),
        "expires": int(time.time()) + 3600,
        "windows": {"version": "9.9.9", "size": 12345, "sha256": "ab" * 32, "url": "/static/tools/x.exe"},
        "android": {"version": "9.9.9", "size": 12345, "sha256": "cd" * 32, "url": "/static/tools/y.apk"},
        # 与 site/server.py 的 v2.18 契约一致：签名载荷带 key_id（签名公钥指纹），
        # 客户端验签失败时用来对账「服务端用的钥匙 vs 客户端信任的钥匙」
        "key_id": updatesig.key_fingerprint(updatesig.pub_of(key)),
    }
    payload = json.dumps(payload_obj, ensure_ascii=False, sort_keys=True,
                         separators=(",", ":")).encode("utf-8")
    sig = updatesig.sign_manifest(key, payload)
    out = {"payload": base64.b64encode(payload).decode("ascii"),
           "sig": sig, "alg": "rsasha256-pkcs1v1_5", "key_id": payload_obj["key_id"], "ok": True}

    if tamper:
        # 篡改：换 payload 内容但保留旧签名 → 客户端必须拒绝
        bad = dict(payload_obj)
        bad["windows"] = dict(payload_obj["windows"])
        bad["windows"]["version"] = "0.0.1"
        out["payload"] = base64.b64encode(
            json.dumps(bad, ensure_ascii=False, sort_keys=True,
                       separators=(",", ":")).encode("utf-8")).decode("ascii")
        out["tampered"] = True

    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(out, f, ensure_ascii=False, indent=2)
    print(("tampered " if tamper else "signed ") + "manifest → %s (manifest_version=%s)" % (out_path, mv))


if __name__ == "__main__":
    main()
