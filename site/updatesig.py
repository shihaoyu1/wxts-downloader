# -*- coding: utf-8 -*-
"""工具版本清单的 RSA-SHA256 签名（PKCS#1 v1.5，纯标准库实现）。

用途（FR-SEC-02，规格 §4.E）：
  * 服务端持有私钥（state 目录旁的 update_key.json，gitignore 已排除），
    对 /api/tool-version 的规范载荷签名；
  * 客户端内嵌公钥（windows/UpdatePubkey.cs 由 tools/make_update_key.py 生成），
    用 RSACryptoServiceProvider.VerifyData 验签。
  * 先验签 → 再落盘 → 再应用（顺序铁律）。

实现说明：RSA-PKCS#1v1.5 的签名就是「EMSA-PKCS1-v1_5 填充 + 模乘」，
2048 位密钥在 CPython 上做 pow(m, d, n) 是毫秒级，不需要第三方库。
"""
import base64
import hashlib
import json
import secrets

# DigestInfo 前缀（DER）：sha256WithRSAEncryption 的标准编码
_SHA256_DIGEST_INFO = bytes.fromhex("3031300d060960864801650304020105000420")


def _i2osp(x, length):
    return x.to_bytes(length, "big")


def _os2ip(b):
    return int.from_bytes(b, "big")


def rsa_sign(priv, payload: bytes) -> bytes:
    """priv: {"n": int, "d": int}；返回 256 字节签名（按密钥长度）。"""
    n = int(priv["n"])
    k = (n.bit_length() + 7) // 8
    digest = hashlib.sha256(payload).digest()
    # EMSA-PKCS1-v1_5：00 01 FF..FF 00 || DigestInfo(前缀 + digest)
    pad_len = k - len(_SHA256_DIGEST_INFO) - len(digest) - 3
    if pad_len < 8:
        raise ValueError("key too small")
    em = b"\x00\x01" + b"\xff" * pad_len + b"\x00" + _SHA256_DIGEST_INFO + digest
    m = _os2ip(em)
    s = pow(m, int(priv["d"]), n)
    return _i2osp(s, k)


def rsa_verify(pub, payload: bytes, sig: bytes) -> bool:
    """pub: {"n": int, "e": int}；常数时间比较填充结果。"""
    n = int(pub["n"])
    e = int(pub["e"])
    k = (n.bit_length() + 7) // 8
    if len(sig) != k:
        return False
    digest = hashlib.sha256(payload).digest()
    pad_len = k - len(_SHA256_DIGEST_INFO) - len(digest) - 3
    if pad_len < 8:
        return False
    em = b"\x00\x01" + b"\xff" * pad_len + b"\x00" + _SHA256_DIGEST_INFO + digest
    want = _i2osp(_os2ip(em), k)
    m = pow(_os2ip(sig), e, n)
    got = _i2osp(m, k)
    # 常数时间比较
    if len(got) != len(want):
        return False
    diff = 0
    for a, b in zip(got, want):
        diff |= a ^ b
    return diff == 0


def load_key(path):
    """读 {"n":..., "e":..., "d":...}（十进制字符串或整数均可）；失败返回 None。"""
    try:
        with open(path, "r", encoding="utf-8") as f:
            raw = json.load(f)
        return {k: int(v) for k, v in raw.items() if k in ("n", "e", "d")}
    except (OSError, ValueError, TypeError):
        return None


def pub_of(key):
    return {"n": int(key["n"]), "e": int(key["e"])}


def key_fingerprint(pub) -> str:
    """公钥指纹：模数 sha256 的前 8 位十六进制。

    不是安全边界，是**运维对账**用的 hint：服务端把它写进签名载荷的 key_id
    （/api/tool-version 的 manifest 里），客户端验签失败时把自己的信任链指纹
    和它摆在一起 —— 「服务签名错了」从一句空话变成一眼能看出差在哪把钥匙
    （2026-12 轮换事故的教训：公钥/私钥不配对，日志里却只剩「验证失败」）。
    """
    n = int(pub["n"])
    nb = n.to_bytes((n.bit_length() + 7) // 8, "big")
    return hashlib.sha256(nb).hexdigest()[:8]


def sign_manifest(key, payload: bytes) -> str:
    """返回 base64 签名（manifest JSON 里传输用）。"""
    return base64.b64encode(rsa_sign(key, payload)).decode("ascii")


# ---------------------------------------------------------------------------
# 密钥生成（tools/make_update_key.py 直接 import 这里）
# ---------------------------------------------------------------------------

def _is_probable_prime(n, rounds=40):
    """Miller-Rabin 素性检测（随机基）。"""
    if n < 2:
        return False
    for p in (2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37):
        if n % p == 0:
            return n == p
    d = n - 1
    r = 0
    while d % 2 == 0:
        d //= 2
        r += 1
    for _ in range(rounds):
        a = secrets.randbelow(n - 3) + 2
        x = pow(a, d, n)
        if x in (1, n - 1):
            continue
        for _ in range(r - 1):
            x = pow(x, 2, n)
            if x == n - 1:
                break
        else:
            return False
    return True


def _gen_prime(bits):
    while True:
        c = secrets.randbits(bits) | (1 << (bits - 1)) | 1
        if _is_probable_prime(c):
            return c


def generate_keypair(bits=2048):
    """返回 {"n","e","d","p","q"}；p/q 也存（keytool 无关，自己算 CRT 不必要，仅存档）。"""
    e = 65537
    while True:
        p = _gen_prime(bits // 2)
        q = _gen_prime(bits // 2)
        if p == q:
            continue
        n = p * q
        if n.bit_length() != bits:
            continue
        phi = (p - 1) * (q - 1)
        if phi % e == 0:
            continue
        d = pow(e, -1, phi)
        if d.bit_length() < bits // 2:
            continue
        return {"n": n, "e": e, "d": d, "p": p, "q": q}
