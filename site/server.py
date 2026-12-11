# -*- coding: utf-8 -*-
"""
NB 文件站 · 局域网 ZIP 上传下载
------------------------------------------------
纯 Python 标准库，无需安装任何第三方依赖。

功能：
  * 上传单个 / 多个文件，或整个文件夹
  * 上传前为重命名，服务器自动打包成 ZIP
  * 下载列表、下载 ZIP、删除 ZIP
  * 动态壁纸背景（视频，边缘羽化由前端 CSS 完成）

运行：
  py server.py
"""

import hashlib
import hmac
import io
import base64
import csv
import json
import mimetypes
import os
import re
import shutil
import secrets
import socket
import subprocess
import sys
import threading
import time
import traceback
import uuid
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, quote, unquote, urlsplit

import xml.etree.ElementTree as ET

import security
import updatesig

# AES 加密的 zip（WinZip AES / 7-Zip 的 AES-256）标准库读不了，
# 装了 pyzipper 就能读；没装也不影响普通 zip 和 ZipCrypto 加密的包。
try:
    import pyzipper  # type: ignore
except Exception:  # pragma: no cover
    pyzipper = None

# multipart/form-data 的解析由本文件自带的 _parse_multipart() 完成（流式、限量）；
# 标准库 cgi 在 3.11 起废弃、3.13 已移除，不再依赖它。


APP_VERSION = "1.0.0"
BASE_DIR = os.path.dirname(os.path.abspath(__file__))

# 补几个 Windows 注册表里常缺的 MIME，否则安卓/手机会当成未知文件，甚至不给下载
mimetypes.add_type("application/vnd.android.package-archive", ".apk")
mimetypes.add_type("application/vnd.microsoft.portable-executable", ".exe")
mimetypes.add_type("application/zip", ".zip")
mimetypes.add_type("video/mp4", ".mp4")
STATIC_DIR = os.path.join(BASE_DIR, "static")
TOOLS_DIR = os.path.join(STATIC_DIR, "tools")
DATA_DIR = os.path.join(BASE_DIR, "data")
ZIP_DIR = os.path.join(DATA_DIR, "zips")
TMP_DIR = os.path.join(DATA_DIR, "tmp")

for _d in (STATIC_DIR, DATA_DIR, ZIP_DIR, TMP_DIR):
    os.makedirs(_d, exist_ok=True)

try:
    MAX_UPLOAD = int(os.environ.get("NB_MAX_UPLOAD_MB", "10240")) * 1024 * 1024
except ValueError:
    MAX_UPLOAD = 10240 * 1024 * 1024
try:
    DEFAULT_PORT = int(os.environ.get("NB_PORT", "8000"))
except ValueError:
    DEFAULT_PORT = 8000

# 已经压缩过的格式直接存储，节省 CPU；其余使用 deflate
# 上传的文件本身已经是压缩包时，原样保存（不再套一层 zip）
# 否则「加密的 foo.zip」会变成「foo.zip.zip」，既不能预览也不能解密
ARCHIVE_EXTS = {".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz",
                ".iso", ".cab", ".zipx", ".001"}
STORE_EXTS = {
    ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
    ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".wav", ".opus",
    ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".ico", ".heic",
    ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz",
    ".docx", ".xlsx", ".pptx", ".apk", ".jar", ".pdf",
}
INVALID_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f]')
RESERVED_NAMES = {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
}

STATUS_LOCK = threading.Lock()
UPLOAD_STATUS = {}
ZIP_LOCK = threading.Lock()

# --------------------------------------------------------------------------
# 删除密钥 / 管理端
# --------------------------------------------------------------------------
CONFIG_PATH = os.path.join(BASE_DIR, "config.json")
CONFIG_LOCK = threading.Lock()          # 每一处「读 config → 改 → 写回」都过这把锁，防止并发写至丢字段
DELETE_KEY_TTL = 60            # 密钥有效期（秒）
ADMIN_TOKEN_TTL = 2 * 3600     # 管理端登录有效期


def read_config():
    """读 config.json；文件缺失或损坏时返回空字典，绝不抛。"""
    try:
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            cfg = json.load(f)
        return cfg if isinstance(cfg, dict) else {}
    except (OSError, ValueError):
        return {}


def write_config(cfg):
    """原子写回 config.json（先写临时文件再替换，避免写一半断电把配置弄坏）。"""
    tmp = CONFIG_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    os.replace(tmp, CONFIG_PATH)
    try:
        os.chmod(CONFIG_PATH, 0o600)      # 里面是管理员口令/访问密钥/签名密钥，别让同机其他用户读到
    except OSError:
        pass                              # Windows/个别文件系统上 chmod 能力有限，失败就算了

KEY_LOCK = threading.Lock()
_KEY_STATE = {"key": "", "window": 0}

_ADMIN_LOCK = threading.Lock()
_ADMIN_TOKENS = {}


def load_admin_password():
    """管理端口令：环境变量 NB_ADMIN_PASSWORD 优先，否则读写 config.json"""
    env = os.environ.get("NB_ADMIN_PASSWORD", "").strip()
    if env:
        return env
    cfg = {}
    try:
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            cfg = json.load(f)
        pwd = str(cfg.get("admin_password", "")).strip()
        if pwd:
            return pwd
    except (OSError, ValueError):
        cfg = {}
    pwd = secrets.token_urlsafe(9)
    if not isinstance(cfg, dict):
        cfg = {}
    cfg["admin_password"] = pwd
    try:
        with open(CONFIG_PATH, "w", encoding="utf-8") as f:
            json.dump(cfg, f, ensure_ascii=False, indent=2)
    except OSError:
        pass
    return pwd


ADMIN_PASSWORD = load_admin_password()


def load_flag(name, default=False):
    """从 config.json 读一个布尔开关；文件缺失/损坏时用默认值。"""
    try:
        with open(CONFIG_PATH, "r", encoding="utf-8") as f:
            cfg = json.load(f)
        if isinstance(cfg, dict) and name in cfg:
            return bool(cfg[name])
    except (OSError, ValueError):
        pass
    return default


# 诊断页会把验证码的**正确字符**直接打在页面上，等于绕过人机验证。
# 开着它就不该对公网开放，所以默认关闭；本地排障时在 config.json 里写
# "enable_diag": true 再重启。
DIAG_ENABLED = load_flag("enable_diag", False)


def current_window():
    return int(time.time() // DELETE_KEY_TTL)


def refresh_key():
    """返回 (密钥, 窗口号, 剩余秒数)；到点自动轮换"""
    with KEY_LOCK:
        w = current_window()
        if _KEY_STATE["window"] != w or not _KEY_STATE["key"]:
            _KEY_STATE["key"] = "%06d" % secrets.randbelow(1000000)
            _KEY_STATE["window"] = w
        left = DELETE_KEY_TTL - int(time.time() % DELETE_KEY_TTL)
        return _KEY_STATE["key"], _KEY_STATE["window"], left


def expected_key_hash(key, window):
    """前端计算：sha256(key + ':' + window)"""
    return hashlib.sha256(("%s:%s" % (key, window)).encode("utf-8")).hexdigest()


def key_rotator():
    while True:
        try:
            refresh_key()
        except Exception:
            pass
        time.sleep(2)


def issue_admin_token():
    token = secrets.token_urlsafe(24)
    now = time.time()
    with _ADMIN_LOCK:
        for k in [k for k, exp in _ADMIN_TOKENS.items() if exp < now]:
            _ADMIN_TOKENS.pop(k, None)
        _ADMIN_TOKENS[token] = now + ADMIN_TOKEN_TTL
    return token


def check_admin_token(token):
    if not token:
        return False
    with _ADMIN_LOCK:
        exp = _ADMIN_TOKENS.get(token)
        if not exp:
            return False
        if exp < time.time():
            _ADMIN_TOKENS.pop(token, None)
            return False
        return True


# --------------------------------------------------------------------------
# 访问密钥（站点入口门禁）
#   现在改为**固定密钥**：存在 config.json 的 access_key 里，重启不变，
#   管理员可在管理端随时修改。旧版是每天随机生成、只存在内存，重启/过零点
#   都会变，所有人都得重新输一遍，非常反人类。
# --------------------------------------------------------------------------
ACCESS_KEY_TTL = 86400          # 24 小时（登录会话有效期）
ACCESS_WINDOW_FIXED = 0         # 固定窗口号：前端仍按 sha256(key:window) 校验
ACCESS_LOCK = threading.Lock()
_ACCESS_KEY = {"value": ""}

_ACCESS_TOKENS = {}
_ACCESS_TOKENS_LOCK = threading.Lock()
TOKENS_PATH = os.path.join(DATA_DIR, "access-tokens.json")


def load_access_key():
    """读取固定访问密钥；没有或格式不对就生成一个并存盘。"""
    cfg = read_config()
    key = str(cfg.get("access_key", "")).strip()
    if re.fullmatch(r"\d{6}", key):
        return key
    key = "%06d" % secrets.randbelow(1000000)
    cfg["access_key"] = key
    try:
        write_config(cfg)
    except OSError:
        pass
    return key


def get_access_key():
    with ACCESS_LOCK:
        if not _ACCESS_KEY["value"]:
            _ACCESS_KEY["value"] = load_access_key()
        return _ACCESS_KEY["value"]


def set_access_key(new_key):
    """改访问密钥：必须 6 位数字。

    同时清空所有已登录令牌 —— 换密钥的场景通常是“旧密钥泄露了”，
    如果不把人踢下线，换了等于没换。
    """
    new_key = str(new_key or "").strip()
    if not re.fullmatch(r"\d{6}", new_key):
        raise ValueError("访问密钥必须是 6 位数字")
    with ACCESS_LOCK:
        cfg = read_config()
        cfg["access_key"] = new_key
        write_config(cfg)
        _ACCESS_KEY["value"] = new_key
    with _ACCESS_TOKENS_LOCK:
        _ACCESS_TOKENS.clear()
        _save_access_tokens_locked()
    return new_key


def access_window():
    """固定窗口号（保留函数以兼容旧调用）。"""
    return ACCESS_WINDOW_FIXED


def refresh_access_key():
    """返回 (密钥, 窗口号, 剩余秒数)。密钥固定，不再按天轮换。"""
    return get_access_key(), ACCESS_WINDOW_FIXED, ACCESS_KEY_TTL


def expected_access_hash(key, window):
    return hashlib.sha256(("%s:%s" % (key, window)).encode("utf-8")).hexdigest()


# --------------------------------------------------------------------------
# 下载直链签名
#   用途：给「多线程下载器」用。下载器跑在别人电脑上，没有浏览器的 nb_access
#   Cookie，所以给它一条带时效签名的直链：/dl/<exp-nonce-sig>/<文件名>。
#   链接 30 分钟有效，拿到链接的人只能下这一个文件，不会因此获得站内访问权。
#
#   FR-SRV-01（规格 §4.C）：待签字段补齐 method / 规范 path / nonce / sig_version。
#   nonce 在签发时随机生成、绑定进签名：同一条链接的多次 Range 请求属同一
#   「已受理会话」；不同链接之间不能互相挪用签名（跨链接重放会因 nonce 不匹配而 403）。
#
#   FR-SRV-02（规格 §4.C）：区分「签发有效期」与「已受理会话」：
#     * 有效期内首次请求 → 记录会话（nonce → 最近活跃时间）；
#     * 有效期过后，若该链接的会话最近仍在活跃（宽限期内）→ 仍放行，续接断点；
#     * 过期且无活跃会话 → 403。大文件拖到一半不会突然断。宽度 = TTL 的一半。
# --------------------------------------------------------------------------
DL_LINK_TTL = 1800
DL_SESSION_GRACE = 900          # 已受理会话的过期后宽限（秒）
_DL_SECRET_CACHE = {"v": ""}
_DL_SESSIONS = {}                # nonce -> 最近活跃时间戳（已受理会话表）
_DL_SESSIONS_LOCK = threading.Lock()


def _dl_session_touch(nonce):
    """记录/刷新一个已受理会话；顺手清理过期项，防无限增长。"""
    now = time.time()
    with _DL_SESSIONS_LOCK:
        _DL_SESSIONS[nonce] = now
        if len(_DL_SESSIONS) > 4096:
            stale = [k for k, v in _DL_SESSIONS.items()
                     if now - v > DL_SESSION_GRACE + DL_LINK_TTL]
            for k in stale:
                _DL_SESSIONS.pop(k, None)


def _dl_session_recent(nonce):
    """宽限期内是否仍是被受理过的活跃会话。"""
    now = time.time()
    with _DL_SESSIONS_LOCK:
        last = _DL_SESSIONS.get(nonce)
        return last is not None and now - last <= DL_SESSION_GRACE


def _hmac_sig(msg):
    return hmac.new(dl_secret().encode("utf-8"), msg.encode("utf-8"),
                    hashlib.sha256).hexdigest()[:32]


def make_dl_token(name, ttl=DL_LINK_TTL):
    # 用 JSON 数组当签名载荷：名称里可以有 "|"，旧式 "name|exp" 拼接存在歧义碰撞的可能。
    # v2：载荷补 method / 规范 path / nonce / sig_version（FR-SRV-01）。
    exp = int(time.time()) + max(60, int(ttl))
    nonce = secrets.token_hex(8)
    msg = json.dumps(["dl", "GET", "/dl/" + name, name, nonce, exp, "sig1"],
                      ensure_ascii=False, separators=(",", ":"))
    return "%d-%s-%s" % (exp, nonce, _hmac_sig(msg))


def check_dl_token(token, name):
    # 三段式（exp-nonce-sig）走新校验；两段式（exp-sig）是旧客户端链接，兼容校验
    try:
        parts = str(token).split("-")
        if len(parts) == 3:
            exp_s, nonce, sig = parts
        elif len(parts) == 2:
            exp_s, sig = parts
            nonce = None
        else:
            return False
        exp = int(exp_s)
    except (ValueError, AttributeError):
        return False
    if exp >= time.time():
        ok = _check_dl_hmac(name, exp, nonce, sig)
    elif nonce is not None and _dl_session_recent(nonce):
        # FR-SRV-02：已受理会话宽限 —— 有效期内开过的传输，过期后仍可续接
        ok = _check_dl_hmac(name, exp, nonce, sig)
    else:
        return False
    if ok and nonce is not None:
        _dl_session_touch(nonce)
    return ok


def _check_dl_hmac(name, exp, nonce, sig):
    msg = json.dumps(["dl", "GET", "/dl/" + name, name, nonce, exp, "sig1"]
                     if nonce is not None else
                     ["dl", name, exp],
                     ensure_ascii=False, separators=(",", ":"))
    return secrets.compare_digest(_hmac_sig(msg), sig)


def dl_secret():
    with CONFIG_LOCK:
        if _DL_SECRET_CACHE["v"]:
            return _DL_SECRET_CACHE["v"]
        cfg = read_config()
        secret = str(cfg.get("dl_secret", "")).strip()
        if len(secret) < 32:
            secret = secrets.token_hex(32)
            cfg["dl_secret"] = secret
            try:
                write_config(cfg)
            except OSError:
                pass
        _DL_SECRET_CACHE["v"] = secret
        return secret


# 压缩包内单个文件的下载直链：把「包名 + 条目名」一起签进 token，
# 这样链接既不能换包也不能换文件，过期时间同整包直链。
# 载荷用 JSON 数组 —— zip 内条目名可以包含 "|"，旧式 "e|zip|entry|exp" 字符串拼接存在歧义碰撞。
# v2：同样补 method / 规范 path / nonce / sig_version（FR-SRV-01），
#     并纳入会话宽限（FR-SRV-02），与整包直链共用 _dl_session_* 语义。
def make_entry_token(zip_name, entry, ttl=DL_LINK_TTL):
    exp = int(time.time()) + max(60, int(ttl))
    nonce = secrets.token_hex(8)
    msg = json.dumps(["e", "GET", "/dz/" + zip_name + "#" + entry, zip_name, entry,
                      nonce, exp, "sig1"],
                      ensure_ascii=False, separators=(",", ":"))
    return "%d-%s-%s" % (exp, nonce, _hmac_sig(msg))


def check_entry_token(token, zip_name, entry):
    try:
        parts = str(token).split("-")
        if len(parts) == 3:
            exp_s, nonce, sig = parts
        elif len(parts) == 2:
            exp_s, sig = parts
            nonce = None
        else:
            return False
        exp = int(exp_s)
    except (ValueError, AttributeError):
        return False
    if exp < time.time() and not (nonce is not None and _dl_session_recent(nonce)):
        return False
    msg = json.dumps(["e", "GET", "/dz/" + zip_name + "#" + entry, zip_name, entry,
                      nonce, exp, "sig1"]
                     if nonce is not None else
                     ["e", zip_name, entry, exp],
                     ensure_ascii=False, separators=(",", ":"))
    ok = secrets.compare_digest(_hmac_sig(msg), sig)
    if ok and nonce is not None:
        _dl_session_touch(nonce)
    return ok


# /api/zip-raw 只给本机 ffmpeg/ffprobe 内部使用。老版只拦「非 127.0.0.1」，
# 但走 frp 隧道时公网用户的对端也是 127.0.0.1，等于敞开；现在额外要求
# 每次启动随机生成的内部门令：服务端自己拼的 URL 会带上，外部请求拿不到。
INTERNAL_TOKEN = secrets.token_urlsafe(24)


# --------------------------------------------------------------------------
# 客户端版本信息（EXE / APK 自动更新用）
#   版本号写在 state 里的 tools/version.json，大小与 sha256 每次现场算，
#   保证客户端拿到的一定是当前磁盘上的真实文件。
#
#   FR-SEC-02（规格 §4.E）：v2 起 /api/tool-version 同时返回一份**签名清单**：
#     manifest = { payload_b64, sig_b64 } —— payload 是规范 JSON 的 base64，
#     包含 windows/android 的 version/size/sha256/url + manifest_version + expires；
#     sig 是服务端私钥（site/update_key.json，gitignore 已排除）对 payload 的
#     RSA-SHA256 签名。客户端内嵌公钥验签（windows/UpdatePubkey.cs），
#     拿不到可信签名就不应用更新 —— 先验签 → 再落盘 → 再应用。
#     manifest_version 单调递增（版本发布时人工递增，防回滚）；expires 防冻结。
# --------------------------------------------------------------------------
TOOL_VERSION_FILE = os.path.join(TOOLS_DIR, "version.json")
UPDATE_KEY_PATH = os.path.join(BASE_DIR, "update_key.json")   # 私钥，不入库不外发
UPDATE_MANIFEST_TTL = 24 * 3600                                # 清单有效期（防冻结）
_TOOL_VERSION_CACHE = {"at": 0, "data": {}}
_UPDATE_KEY_CACHE = {"at": 0.0, "key": None}


def _update_key():
    """加载签名私钥；缓存 30 秒，不存在/损坏 → None（无签名模式，旧客户端照旧可用）。"""
    now = time.time()
    if now - _UPDATE_KEY_CACHE["at"] < 30:
        return _UPDATE_KEY_CACHE["key"]
    key = None
    if os.path.exists(UPDATE_KEY_PATH):
        key = updatesig.load_key(UPDATE_KEY_PATH)
        if key is None or "d" not in (key or {}):
            key = None
    _UPDATE_KEY_CACHE["at"] = now
    _UPDATE_KEY_CACHE["key"] = key
    return key


def _sha256_of(path):
    h = hashlib.sha256()
    try:
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(1 << 20), b""):
                h.update(chunk)
    except OSError:
        return ""
    return h.hexdigest()


def tool_version_info():
    now = time.time()
    if now - _TOOL_VERSION_CACHE["at"] < 5 and _TOOL_VERSION_CACHE["data"]:
        return _TOOL_VERSION_CACHE["data"]
    declared = {}
    try:
        with open(TOOL_VERSION_FILE, "r", encoding="utf-8") as f:
            declared = json.load(f)
        if not isinstance(declared, dict):
            declared = {}
    except (OSError, ValueError):
        declared = {}
    out = {"ok": True}
    for key, fname in (("windows", "多线程下载器.exe"), ("android", "妄想天使下载器.apk")):
        path = os.path.join(TOOLS_DIR, fname)
        meta = dict(declared.get(key) or {}) if isinstance(declared.get(key), dict) else {}
        try:
            st = os.stat(path)
            meta["size"] = st.st_size
            meta["mtime"] = int(st.st_mtime)
            meta["sha256"] = _sha256_of(path)
        except OSError:
            meta["size"] = 0
            meta["sha256"] = ""
        meta["url"] = "/static/tools/" + quote(fname)
        meta.setdefault("version", "0.0")
        out[key] = meta

    # ── 签名清单（FR-SEC-02）：payload 与 sig 都在此拼装 ──
    try:
        manifest_version = int(declared.get("manifest_version", 0))
    except (TypeError, ValueError):
        manifest_version = 0
    payload_obj = {
        "manifest_version": manifest_version,
        "expires": int(time.time()) + UPDATE_MANIFEST_TTL,
        "windows": {k: out["windows"].get(k) for k in ("version", "size", "sha256", "url")},
        "android": {k: out["android"].get(k) for k in ("version", "size", "sha256", "url")},
    }
    key = _update_key()
    if key:
        # key_id（签名公钥指纹）进**被签名的载荷**里：客户端验签失败时能对出
        # 「服务端用的钥匙」vs「自己信任的钥匙」差在哪（2026-12 轮换事故的教训，
        # 老日志里只剩一句「签名验证失败」，谁也说不清是哪边换了钥匙）。
        payload_obj["key_id"] = updatesig.key_fingerprint(updatesig.pub_of(key))
    payload_bytes = json.dumps(payload_obj, ensure_ascii=False,
                               sort_keys=True, separators=(",", ":")).encode("utf-8")
    if key:
        out["manifest"] = {
            "payload": base64.b64encode(payload_bytes).decode("ascii"),
            "sig": updatesig.sign_manifest(key, payload_bytes),
            "alg": "rsasha256-pkcs1v1_5",
            "key_id": payload_obj["key_id"],   # 信封里再裸放一份，纯运维对账 hint（不参与验签）
        }
    else:
        # 无私钥（默认部署）时不给 manifest 字段：老客户端不受影响，
        # 新客户端看到无签名 → 报「清单未签名」且不自动更新（NFR-2 安全默认）
        out["manifest"] = {"payload": base64.b64encode(payload_bytes).decode("ascii"),
                            "sig": None, "alg": "rsasha256-pkcs1v1_5"}

    _TOOL_VERSION_CACHE["at"] = now
    _TOOL_VERSION_CACHE["data"] = out
    return out


# --------------------------------------------------------------------------
# 压缩包内预览
#   只读打开 zip，列条目 / 流式读取单个条目，全程不落盘。
#   过大的条目拒绝预览，提示直接下载。
# --------------------------------------------------------------------------
PREVIEW_MAX_BYTES = 100 * 1024 * 1024

_PREVIEW_KINDS = {
    ".mp4": "video", ".webm": "video", ".mkv": "video", ".mov": "video", ".avi": "video",
    ".mp3": "audio", ".wav": "audio", ".flac": "audio", ".m4a": "audio", ".ogg": "audio",
    ".png": "image", ".jpg": "image", ".jpeg": "image", ".gif": "image", ".webp": "image",
    ".bmp": "image", ".svg": "image",
    ".txt": "text", ".md": "text", ".log": "text", ".json": "text", ".csv": "text",
    ".ini": "text", ".py": "text", ".js": "text", ".css": "text", ".html": "text",
    ".xml": "text", ".yml": "text", ".yaml": "text",
    ".pdf": "pdf",
    ".doc": "office", ".docx": "office", ".xls": "office", ".xlsx": "office",
    ".ppt": "office", ".pptx": "office",
}

_PREVIEW_MIME = {
    "video": "video/mp4",
    "audio": "audio/mpeg",
    "text": "text/plain; charset=utf-8",
    "pdf": "application/pdf",
}


def preview_kind(filename):
    return _PREVIEW_KINDS.get(os.path.splitext(filename)[1].lower(), "other")


def safe_zip_path(name):
    """校验压缩包文件名并返回真实路径；不合法返回 None。"""
    if not name or "/" in name or "\\" in name or not name.lower().endswith(".zip"):
        return None
    full = os.path.realpath(os.path.join(ZIP_DIR, name))
    if os.path.dirname(full) != os.path.realpath(ZIP_DIR) or not os.path.isfile(full):
        return None
    return full


# ── 加密 zip：密码只放在服务端内存里，前端拿到的是一个 pid ──
#   pid 跟「哪个压缩包」绑定、1 小时过期；前端每次请求都带 pid，
#   所以密码本身不会出现在 URL / 日志里。
_ZIP_PWD = {}
_ZIP_PWD_LOCK = threading.Lock()
ZIP_PWD_TTL = 3600


def _zip_pwd_cleanup():
    now = time.time()
    with _ZIP_PWD_LOCK:
        for k in [k for k, v in _ZIP_PWD.items() if v["exp"] < now]:
            _ZIP_PWD.pop(k, None)


def make_zip_pid(zip_name, password):
    _zip_pwd_cleanup()
    pid = secrets.token_urlsafe(18)
    raw = password.encode("utf-8") if isinstance(password, str) else password
    with _ZIP_PWD_LOCK:
        _ZIP_PWD[pid] = {"zip": zip_name, "pwd": raw, "exp": time.time() + ZIP_PWD_TTL}
    return pid


def zip_pwd_of(pid, zip_name):
    if not pid:
        return None
    with _ZIP_PWD_LOCK:
        rec = _ZIP_PWD.get(pid)
        if not rec:
            return None
        if rec["exp"] < time.time() or rec["zip"] != zip_name:
            return None
        return rec["pwd"]


def _fix_zip_name(info):
    """Windows 上 7-Zip / 资源管理器打的 zip 经常不打 UTF-8 标记，
    文件名其实是 GBK；zipfile 会按 cp437 解出一堆乱码。这里把原始字节拿回来重新解。"""
    name = info.filename
    if info.flag_bits & 0x800:          # 打了 UTF-8 标记，本来就是对的
        return name
    try:
        raw = name.encode("cp437")
    except UnicodeEncodeError:
        return name
    for enc in ("utf-8", "gbk"):
        try:
            dec = raw.decode(enc)
        except UnicodeDecodeError:
            continue
        if dec != name:
            return dec
    return name


def _repair_zip_names(zf):
    """把条目名修正成正常中文，并重建 ZipFile 内部的名字索引，让 getinfo(名字) 还能用"""
    try:
        changed = False
        for i in zf.filelist:
            fixed = _fix_zip_name(i)
            if fixed != i.filename:
                i.filename = fixed
                changed = True
        if changed:
            zf.NameToInfo = {i.filename: i for i in zf.filelist}
    except Exception:
        pass


def open_zip(path):
    """优先用 pyzipper（能读 AES 加密的包），没装就退回标准库；顺便修正乱码的文件名"""
    zf = None
    if pyzipper is not None:
        try:
            zf = pyzipper.AESZipFile(path)
        except Exception:
            zf = None
    if zf is None:
        zf = zipfile.ZipFile(path)
    _repair_zip_names(zf)
    return zf


def zip_is_encrypted(infos):
    return any(i.flag_bits & 0x1 for i in infos)


def zip_open_member(zf, info, pwd):
    """打开压缩包里的一个条目；加密条目要用密码（AES 需要 pyzipper）"""
    if info.flag_bits & 0x1:
        if not pwd:
            raise ValueError("这个文件是加密的，需要先输入密码")
        return zf.open(info, pwd=pwd)
    return zf.open(info)


def _zip_raise_encrypted():
    raise ValueError("这个文件是加密的，需要先输入密码")


def build_zip_tree(infos):
    """把扁平的条目列表变成目录树，前端按「文件夹 → 里面有什么」显示"""
    root = {"name": "", "type": "dir", "path": "", "children": [], "count": 0, "size": 0}
    dirs = {"": root}
    for i in infos:
        parts = [p for p in i.filename.split("/") if p]
        if not parts:
            continue
        cur = root
        curpath = ""
        for p in parts[:-1]:
            curpath = (curpath + "/" + p).lstrip("/")
            node = dirs.get(curpath)
            if node is None:
                node = {"name": p, "type": "dir", "path": curpath,
                        "children": [], "count": 0, "size": 0}
                dirs[curpath] = node
                cur["children"].append(node)
            cur = node
        cur["children"].append({
            "name": parts[-1], "type": "file", "path": i.filename,
            "size": i.file_size, "kind": preview_kind(i.filename),
            "enc": bool(i.flag_bits & 0x1),
        })

    def tally(node):
        # 迭代后序遍历：恶意 zip 可以埋上千层目录把递归打爆成 RecursionError
        stack = [(node, False)]
        while stack:
            cur, ready = stack.pop()
            if not ready:
                stack.append((cur, True))
                for c in cur["children"]:
                    if c["type"] == "dir":
                        stack.append((c, False))
                continue
            n, s = 0, 0
            for c in cur["children"]:
                if c["type"] == "dir":
                    n += c.get("count", 0)
                    s += c.get("size", 0)
                else:
                    n += 1
                    s += c.get("size", 0)
            cur["count"], cur["size"] = n, s
            cur["children"].sort(key=lambda c: (0 if c["type"] == "dir" else 1, c["name"].lower()))

    tally(root)
    return root


def zip_entry_list(name, limit=300):
    """列出压缩包里的文件（跳过目录和 __MACOSX），同时给出目录树和是否加密"""
    full = safe_zip_path(name)
    if not full:
        return None
    try:
        with open_zip(full) as zf:
            infos = [i for i in zf.infolist()
                     if not i.is_dir() and not i.filename.startswith("__MACOSX/")]
            total = len(infos)
            enc = zip_is_encrypted(infos)
            # 树用全部条目（树本身很轻）；扁平列表仍按「能预览的排前面、同类按体积」裁到 limit
            tree = build_zip_tree(infos)
            ordered = sorted(infos, key=lambda i: (preview_kind(i.filename) == "other", -i.file_size))
            items = [{"name": i.filename, "size": i.file_size,
                      "kind": preview_kind(i.filename),
                      "enc": bool(i.flag_bits & 0x1)} for i in ordered[:limit]]
    except (OSError, zipfile.BadZipFile):
        return None
    return {"entries": items, "total": total, "truncated": total > limit,
            "encrypted": enc, "tree": tree}


# ── Office / HTML 预览：直接解析 OOXML（xlsx/docx/pptx 本身就是 zip+XML），不依赖第三方库 ──
_NS_MAIN = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"
_NS_W = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
_NS_A = "{http://schemas.openxmlformats.org/drawingml/2006/main}"


def _read_member_bytes(zf, info, pwd, cap=40 * 1024 * 1024):
    with zip_open_member(zf, info, pwd) as src:
        return src.read(cap)


def _col_index(ref):
    """A1 -> 0, AA1 -> 26"""
    n = 0
    for ch in ref:
        if "A" <= ch <= "Z":
            n = n * 26 + (ord(ch) - 64)
        elif "a" <= ch <= "z":
            n = n * 26 + (ord(ch) - 96)
        else:
            break
    return max(0, n - 1)


def _sheet_rows(xml_bytes, shared, max_rows=300, max_cols=40):
    try:
        root = ET.fromstring(xml_bytes)
    except ET.ParseError:
        return []
    rows = []
    for r in root.iter(_NS_MAIN + "row"):
        cells = {}
        for c in r.iter(_NS_MAIN + "c"):
            ci = _col_index(c.get("r") or "")
            if ci >= max_cols:
                continue
            t = c.get("t")
            v = c.find(_NS_MAIN + "v")
            if t == "s" and v is not None and (v.text or "").strip().isdigit():
                idx = int(v.text)
                val = shared[idx] if 0 <= idx < len(shared) else ""
            elif t == "inlineStr":
                val = "".join(x.text or "" for x in c.iter(_NS_MAIN + "t"))
            else:
                val = v.text if v is not None else ""
            cells[ci] = (val or "").strip()
        rows.append([cells.get(i, "") for i in range(max(cells.keys()) + 1)] if cells else [])
        if len(rows) >= max_rows:
            break
    return rows


def office_preview(zf, info, pwd):
    """把 xlsx / docx / pptx / csv 解析成结构化 JSON，前端自己画（不塞 HTML，避免文件里的脚本跑起来）"""
    ext = os.path.splitext(info.filename)[1].lower()
    if ext in (".csv", ".tsv"):
        raw = _read_member_bytes(zf, info, pwd).decode("utf-8-sig", "replace")
        rows = []
        for i, row in enumerate(csv.reader(io.StringIO(raw), dialect=("excel-tab" if ext == ".tsv" else "excel"))):
            if i >= 500:
                break
            rows.append(row[:40])
        return {"type": "table", "rows": rows, "name": info.filename}

    data = _read_member_bytes(zf, info, pwd)
    if not data:
        raise ValueError("文件是空的")
    try:
        inner = zipfile.ZipFile(io.BytesIO(data))
    except zipfile.BadZipFile:
        raise ValueError("这个 Office 文件结构不认识（可能不是标准的 docx/xlsx/pptx）")

    if ext == ".xlsx":
        shared = []
        if "xl/sharedStrings.xml" in inner.namelist():
            try:
                sroot = ET.fromstring(inner.read("xl/sharedStrings.xml"))
                for si in sroot.iter(_NS_MAIN + "si"):
                    shared.append("".join(t.text or "" for t in si.iter(_NS_MAIN + "t")))
            except ET.ParseError:
                shared = []
        names = []
        if "xl/workbook.xml" in inner.namelist():
            try:
                wroot = ET.fromstring(inner.read("xl/workbook.xml"))
                for sh in wroot.iter(_NS_MAIN + "sheet"):
                    names.append(sh.get("name") or "Sheet")
            except ET.ParseError:
                pass
        sheets = []
        files = sorted(n for n in inner.namelist() if re.match(r"xl/worksheets/sheet\d+\.xml$", n))
        for idx, sf in enumerate(files[:12]):
            sheets.append({"name": names[idx] if idx < len(names) else "Sheet%d" % (idx + 1),
                           "rows": _sheet_rows(inner.read(sf), shared)})
        return {"type": "sheet", "sheets": sheets, "name": info.filename}

    if ext == ".docx":
        try:
            droot = ET.fromstring(inner.read("word/document.xml"))
        except (KeyError, ET.ParseError):
            raise ValueError("docx 里没找到正文")
        paras = []
        for p in droot.iter(_NS_W + "p"):
            txt = "".join(t.text or "" for t in p.iter(_NS_W + "t"))
            if txt.strip():
                paras.append(txt)
        return {"type": "doc", "paragraphs": paras, "name": info.filename}

    if ext == ".pptx":
        files = [n for n in inner.namelist() if re.match(r"ppt/slides/slide\d+\.xml$", n)]
        files.sort(key=lambda n: int(re.search(r"(\d+)", n).group(1)))
        slides = []
        for sf in files[:60]:
            texts = []
            try:
                sroot = ET.fromstring(inner.read(sf))
            except ET.ParseError:
                continue
            for t in sroot.iter(_NS_A + "t"):
                if (t.text or "").strip():
                    texts.append(t.text.strip())
            slides.append({"texts": texts})
        return {"type": "slides", "slides": slides, "name": info.filename}

    raise ValueError("这个格式还不支持在线预览（只支持 docx / xlsx / pptx / csv）")


# --------------------------------------------------------------------------
# 预览用的「降质缓存」
#   隧道带宽只有几百 KB/s，直接播原视频必然卡。第一次预览时用 ffmpeg/Pillow
#   在本机生成一份小文件（视频 480p / 图片最长边 1600 / 音频 96k），之后直接发缓存。
#   缓存按 (压缩包 + 条目 + 包大小 + 包修改时间) 做 key，包换了就自动失效。
# --------------------------------------------------------------------------
PREVIEW_CACHE_DIR = os.path.join(DATA_DIR, "preview-cache")
PREVIEW_SRC_MAX = 300 * 1024 * 1024      # 超过这个体积只转前 N 秒
PREVIEW_CLIP_SECONDS = 60                # 大视频只预览前 60 秒
DECRYPT_MAX = 4 * 1024 * 1024 * 1024    # 单个加密条目解密缓存的上限（防止伪造 file_size 把磁盘塞满）
_PREVIEW_BUILDING = {}
_PREVIEW_BUILD_LOCK = threading.Lock()

# 资源上限：并发连接数、并发 ffmpeg 数（转码是重活，3 个同时够多了）
_CONN_SEM = threading.Semaphore(64)
_FF_SEM = threading.Semaphore(3)


def _ffmpeg_path():
    cfg = read_config()
    cand = str(cfg.get("ffmpeg", "")).strip()
    if cand and os.path.isfile(cand):
        return cand
    for c in (os.environ.get("FFMPEG_PATH", ""),
              os.path.join(BASE_DIR, "tools", "ffmpeg.exe")):
        if c and os.path.isfile(c):
            return c
    return "ffmpeg"


PREVIEW_ENCODER_VERSION = 3        # 改了转码参数就 +1，旧缓存自动作废


def _preview_key(zip_name, entry, kind):
    full = safe_zip_path(zip_name)
    if not full:
        return None
    st = os.stat(full)
    raw = "%s|%s|%d|%d|%s|v%d" % (zip_name, entry, st.st_size, int(st.st_mtime), kind,
                                  PREVIEW_ENCODER_VERSION)
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:20]


def preview_cache_file(zip_name, entry, kind):
    key = _preview_key(zip_name, entry, kind)
    if not key:
        return None
    ext = ".mp4" if kind == "video" else (".mp3" if kind == "audio" else ".jpg")
    return os.path.join(PREVIEW_CACHE_DIR, key + ext)


DECRYPT_CACHE_DIR = os.path.join(PREVIEW_CACHE_DIR, "decrypted")
_DECRYPT_LOCKS = {}
_DECRYPT_LOCK = threading.Lock()


def _seven_zip_path():
    """找 7z.exe：解密快的唯一办法（Python 的 ZipCrypto 是逐字节解，慢一个数量级）"""
    cands = [os.environ.get("NB_7Z", "").strip(),
             r"C:\Program Files\7-Zip\7z.exe",
             r"C:\Program Files (x86)\7-Zip\7z.exe"]
    for c in cands:
        if c and os.path.isfile(c):
            return c
    try:
        w = shutil.which("7z")
        if w:
            return w
    except Exception:
        pass
    return None


def _decrypt_with_7z(zfull, entry, pwd, tmp, limit):
    """用 7z 原生解密（快）；密码只能走 -p 参数，单用户机器上可以接受。
    只读 limit 个字节：zip 元数据是可伪造的，防止声明 1MB 实际解出 10GB 的炸弹。"""
    seven = _seven_zip_path()
    if not seven:
        return False
    pwd_s = pwd.decode("utf-8", "replace") if isinstance(pwd, (bytes, bytearray)) else str(pwd)
    try:
        with open(tmp, "wb") as fh:
            proc = subprocess.Popen([seven, "e", "-so", "-y", "-p" + pwd_s, zfull, entry],
                                     stdout=fh, stderr=subprocess.PIPE)
            try:
                err = proc.communicate(timeout=1800)[1]
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)
                return False
        if proc.returncode != 0:
            return False
        # 7z 输出量超出声明大小 → 元数据在撒谎，拒绝这份缓存
        if os.path.isfile(tmp) and os.path.getsize(tmp) > limit:
            return False
        return os.path.isfile(tmp) and os.path.getsize(tmp) > 0
    except (OSError, subprocess.SubprocessError):
        return False

def decrypted_entry_path(zip_name, entry, pwd):
    """把加密条目解密成一份本地缓存文件，返回路径（非加密条目返回 None）。

    加密的音视频没法让 ffmpeg 直接读 zip（它不会解密），所以先落一份到
    preview-cache/decrypted/，之后转码、拖动、下载都读这份文件。
    """
    zfull = safe_zip_path(zip_name)
    if not zfull or not entry:
        return None
    with open_zip(zfull) as zf:
        info = zf.getinfo(entry)
        if not (info.flag_bits & 0x1):
            return None
        size = info.file_size
    if not pwd:
        raise ValueError("这个文件是加密的，需要先输入密码")
    if size > DECRYPT_MAX:
        raise ValueError("这个加密文件太大（超过 %s），暂不支持在线解密预览，请直接下载" % human_size(DECRYPT_MAX))
    st = os.stat(zfull)
    raw = "dec|%s|%s|%d|%d|%d" % (zip_name, entry, size, int(st.st_mtime), int(st.st_size))
    key = hashlib.sha1(raw.encode("utf-8")).hexdigest()[:24]
    ext = os.path.splitext(entry)[1].lower()[:8]
    os.makedirs(DECRYPT_CACHE_DIR, exist_ok=True)
    out = os.path.join(DECRYPT_CACHE_DIR, key + ext)
    if os.path.isfile(out) and os.path.getsize(out) == size:
        return out
    with _DECRYPT_LOCK:
        lock = _DECRYPT_LOCKS.setdefault(key, threading.Lock())
    with lock:
        if os.path.isfile(out) and os.path.getsize(out) == size:
            return out
        tmp = out + ".part-%s" % uuid.uuid4().hex[:8]
        try:
            used_7z = _decrypt_with_7z(zfull, entry, pwd, tmp, size)
            if used_7z and os.path.getsize(tmp) == size:
                os.replace(tmp, out)
                print("  解密缓存：%s（7z，%s）" % (entry, human_size(size)))
                return out
            if os.path.isfile(tmp):
                try:
                    os.remove(tmp)
                except OSError:
                    pass
            print("  解密缓存：%s（Python 逐字节解，%s，会慢一些）" % (entry, human_size(size)))
            with open_zip(zfull) as zf:
                info = zf.getinfo(entry)
                with zip_open_member(zf, info, pwd) as src, open(tmp, "wb") as dst:
                    written = 0
                    while True:
                        chunk = src.read(1 << 20)
                        if not chunk:
                            break
                        written += len(chunk)
                        if written > size:      # 声明的大小和真实数据不一致：伪造元数据，拒收
                            raise ValueError("解密后的数据量与压缩包记录不符，已停止")
                        dst.write(chunk)
            if os.path.getsize(tmp) != size:
                raise ValueError("解密后的文件和压缩包里记录的大小不一致")
            os.replace(tmp, out)
        finally:
            if os.path.isfile(tmp):
                try:
                    os.remove(tmp)
                except OSError:
                    pass
    return out


def prune_decrypted(max_age_hours=24, max_gb=8):
    """解密缓存别无限长：超龄或超量的删掉"""
    removed = 0
    try:
        if not os.path.isdir(DECRYPT_CACHE_DIR):
            return 0
        now = time.time()
        files = [os.path.join(DECRYPT_CACHE_DIR, n) for n in os.listdir(DECRYPT_CACHE_DIR)]
        files = [p for p in files if os.path.isfile(p)]
        for p in files:
            try:
                if now - os.path.getmtime(p) > max_age_hours * 3600:
                    os.remove(p)
                    removed += 1
            except OSError:
                pass
        files = [p for p in files if os.path.isfile(p)]
        total = sum(os.path.getsize(p) for p in files if os.path.isfile(p))
        limit = max_gb * 1024 * 1024 * 1024
        if total > limit:
            for p in sorted(files, key=os.path.getmtime):
                if total <= limit * 0.8:
                    break
                try:
                    sz = os.path.getsize(p)
                    os.remove(p)
                    total -= sz
                    removed += 1
                except OSError:
                    pass
    except OSError:
        pass
    return removed


def build_preview(zip_name, entry, kind, pwd=None, src_path=None):
    """生成（或复用）降质预览文件，返回本地路径；失败抛异常。"""
    out = preview_cache_file(zip_name, entry, kind)
    if not out:
        raise ValueError("压缩包不存在或已损坏")
    if os.path.isfile(out) and os.path.getsize(out) > 0:
        return out

    # 同一个条目只让一个线程去转码，其余等待
    with _PREVIEW_BUILD_LOCK:
        busy = _PREVIEW_BUILDING.get(out)
        if busy is None:
            _PREVIEW_BUILDING[out] = threading.Event()
            owner = True
        else:
            owner = False
    if not owner:
        busy.wait(240)
        if os.path.isfile(out) and os.path.getsize(out) > 0:
            return out
        raise ValueError("预览生成失败或超时")

    tmp = None
    tmp_out = None
    try:
        os.makedirs(PREVIEW_CACHE_DIR, exist_ok=True)
        full = safe_zip_path(zip_name)
        key = os.path.splitext(os.path.basename(out))[0]

        if kind == "image":
            # 图片必须先落地才方便 Pillow 处理
            tmp = os.path.join(TMP_DIR, "pv_%s.bin" % key)
            if src_path and os.path.isfile(src_path):
                shutil.copyfile(src_path, tmp)
            else:
                with open_zip(full) as zf:
                    info = zf.getinfo(entry)
                    if info.file_size > PREVIEW_SRC_MAX:
                        raise ValueError("图片太大，请直接下载")
                    with zip_open_member(zf, info, pwd) as src, open(tmp, "wb") as dst:
                        shutil.copyfileobj(src, dst, 1 << 20)
            from PIL import Image
            with Image.open(tmp) as im:
                im = im.convert("RGB")
                im.thumbnail((1600, 1600))
                tmp_out = out + ".part"          # 先写临时文件再替换，中途失败不会留下半截缓存被当成成品
                im.save(tmp_out, "JPEG", quality=82, optimize=True)
                os.replace(tmp_out, out)
            return out

        if kind not in ("video", "audio"):
            raise ValueError("这个类型不需要转码")

        # 视频/音频：直接把压缩包里的流喂给 ffmpeg（管道），不落盘。
        # 超大文件（比如 2.4GB 的 mp4）只转前 CLIP_SECONDS 秒，否则既慢又占地方。
        if src_path and os.path.isfile(src_path):
            src_size = os.path.getsize(src_path)
            input_args = ["-i", src_path]
        else:
            with open_zip(full) as zf:
                info = zf.getinfo(entry)
                src_size = info.file_size
            input_args = ["-i", "pipe:0"]
        clipped = src_size > PREVIEW_SRC_MAX
        ff = _ffmpeg_path()
        tmp_out = out + ".part"                  # 同上：写 .part，成功才 replace 成正式缓存
        if kind == "video":
            cmd = [ff, "-y", "-hide_banner", "-loglevel", "error"] + input_args
            if clipped:
                cmd += ["-t", str(PREVIEW_CLIP_SECONDS)]
            cmd += ["-vf", "scale=-2:480,fps=24",
                    "-pix_fmt", "yuv420p",           # 手机/浏览器兼容性关键
                    "-profile:v", "main", "-level", "4.0",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "34",
                    "-c:a", "aac", "-b:a", "48k", "-ac", "1",
                    "-movflags", "+faststart", tmp_out]
            timeout = 420
        else:
            cmd = [ff, "-y", "-hide_banner", "-loglevel", "error"] + input_args + [
                   "-c:a", "libmp3lame", "-b:a", "96k"]
            if clipped:
                cmd += ["-t", str(PREVIEW_CLIP_SECONDS)]
            cmd += [tmp_out]
            timeout = 240

        if not _FF_SEM.acquire(timeout=10):
            raise ValueError("转码任务太多，请稍后再试")
        try:
            if src_path and os.path.isfile(src_path):
                proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL,
                                        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            else:
                proc = subprocess.Popen(cmd, stdin=subprocess.PIPE,
                                        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
                try:
                    with open_zip(full) as zf:
                        with zip_open_member(zf, zf.getinfo(entry), pwd) as src:
                            while True:
                                chunk = src.read(1 << 20)
                                if not chunk:
                                    break
                                proc.stdin.write(chunk)
                except (BrokenPipeError, OSError):
                    pass          # ffmpeg 达到 -t 时限会提前关管道，正常
                finally:
                    try:
                        proc.stdin.close()
                    except Exception:
                        pass
            try:
                err = proc.communicate(timeout=timeout)[1]
            except subprocess.TimeoutExpired:
                proc.kill()
                try:
                    proc.wait(timeout=5)
                except Exception:
                    pass
                raise ValueError("转码超时，这个文件可能太大")
            if proc.returncode != 0 or not os.path.isfile(tmp_out) or os.path.getsize(tmp_out) == 0:
                msg = (err or b"").decode("utf-8", "replace")[:160]
                if msg:
                    print("  [转码失败] %s" % msg)   # 细节进服务端日志，不透给客户端
                raise ValueError("转码失败（ffmpeg 返回错误）")
            os.replace(tmp_out, out)
            return out
        finally:
            _FF_SEM.release()
    finally:
        for junk in (tmp, tmp_out):
            if junk and os.path.isfile(junk):
                try:
                    os.remove(junk)
                except OSError:
                    pass
        with _PREVIEW_BUILD_LOCK:
            ev = _PREVIEW_BUILDING.pop(out, None)
        if ev:
            ev.set()



# --------------------------------------------------------------------------
# 整片预览：大视频先给前 60 秒，同时后台把**全片**转成 480p 小文件
#   隧道只有一两百 KB/s，480p/crf34 大约 40~60 KB/s，转完就能边下边看、随意拖
#   进度条用「已喂进去多少字节」估算（顺序读 zip，足够线性）
# --------------------------------------------------------------------------
FULL_CACHE_DIR = os.path.join(PREVIEW_CACHE_DIR, "full")
FULL_ENCODER_VERSION = 1
_FULL_JOBS = {}
_FULL_LOCK = threading.Lock()


def _full_key(zip_name, entry):
    full = safe_zip_path(zip_name)
    if not full:
        return None
    st = os.stat(full)
    raw = "full|%s|%s|%d|%d|v%d" % (zip_name, entry, st.st_size, int(st.st_mtime),
                                    FULL_ENCODER_VERSION)
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:20]


def full_preview_path(zip_name, entry):
    key = _full_key(zip_name, entry)
    if not key:
        return None
    os.makedirs(FULL_CACHE_DIR, exist_ok=True)
    return os.path.join(FULL_CACHE_DIR, key + ".mp4")


def full_status(zip_name, entry):
    out = full_preview_path(zip_name, entry)
    if not out:
        return {"state": "error", "percent": 0, "error": "压缩包不存在"}
    if os.path.isfile(out) and os.path.getsize(out) > 0:
        return {"state": "ready", "percent": 100, "size": os.path.getsize(out)}
    with _FULL_LOCK:
        job = _FULL_JOBS.get(out)
    if job:
        return {"state": job["state"], "percent": job["percent"], "error": job.get("error", "")}
    return {"state": "idle", "percent": 0}


def start_full_preview(zip_name, entry):
    out = full_preview_path(zip_name, entry)
    if not out:
        return {"state": "error", "percent": 0, "error": "压缩包不存在"}
    if os.path.isfile(out):
        return {"state": "ready", "percent": 100, "size": os.path.getsize(out)}
    with _FULL_LOCK:
        job = _FULL_JOBS.get(out)
        if job and job.get("state") == "building":
            return {"state": "building", "percent": job.get("percent", 0)}
        job = {"state": "building", "percent": 0, "error": ""}
        _FULL_JOBS[out] = job
    threading.Thread(target=_run_full_preview, args=(zip_name, entry, out, job),
                     daemon=True).start()
    return {"state": "building", "percent": 0}


def _run_full_preview(zip_name, entry, out, job):
    tmp = out + ".part"
    ff = _ffmpeg_path()
    full = safe_zip_path(zip_name)
    ff_held = False
    try:
        with open_zip(full) as zf:
            info = zf.getinfo(entry)
            total = max(1, info.file_size)
            cmd = [ff, "-y", "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
                   "-vf", "scale=-2:480,fps=24",
                   "-pix_fmt", "yuv420p",
                   "-profile:v", "main", "-level", "4.0",
                   "-c:v", "libx264", "-preset", "veryfast", "-crf", "34",
                   "-c:a", "aac", "-b:a", "48k", "-ac", "1",
                   "-movflags", "+faststart", tmp]
            if not _FF_SEM.acquire(timeout=30):
                raise ValueError("转码任务太多，整片预览稍后再试")
            ff_held = True
            proc = subprocess.Popen(cmd, stdin=subprocess.PIPE,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            fed = 0
            try:
                with zf.open(info) as src:
                    while True:
                        chunk = src.read(1 << 20)
                        if not chunk:
                            break
                        proc.stdin.write(chunk)
                        fed += len(chunk)
                        job["percent"] = min(99, int(fed * 100 / total))
            finally:
                try:
                    proc.stdin.close()
                except Exception:
                    pass
            try:
                err = proc.communicate(timeout=900)[1]      # 卡死的 ffmpeg 不能把线程永远挂着
            except subprocess.TimeoutExpired:
                proc.kill()
                try:
                    proc.wait(timeout=5)
                except Exception:
                    pass
                raise ValueError("整片转码超时")
        if proc.returncode != 0 or not os.path.isfile(tmp) or os.path.getsize(tmp) == 0:
            msg = (err or b"").decode("utf-8", "replace")[:200]
            if msg:
                print("  [整片转码失败] %s" % msg)
            raise ValueError("整片转码失败（ffmpeg 返回错误）")
        os.replace(tmp, out)
        job["state"] = "ready"
        job["percent"] = 100
    except Exception as exc:
        job["state"] = "error"
        job["error"] = str(exc)
        try:
            if os.path.isfile(tmp):
                os.remove(tmp)
        except OSError:
            pass
    finally:
        if ff_held:
            _FF_SEM.release()


_DURATION_CACHE = {}
_DURATION_CACHE_MAX = 256               # 有界：不同视频的数量有限，但别给恶意包无限涨


def probe_video_duration(zip_name, entry, port, src_path=None):
    """整片时长（秒）：用 ffprobe 读本机 /api/zip-raw，结果按缓存 key 记住。"""
    key = _full_key(zip_name, entry) or ""
    if key and key in _DURATION_CACHE:
        return _DURATION_CACHE[key]
    ff = _ffmpeg_path()
    probe = os.path.join(os.path.dirname(ff), "ffprobe.exe")
    if not os.path.isfile(probe):
        probe = "ffprobe"
    url = "http://127.0.0.1:%d/api/zip-raw?name=%s&entry=%s&it=%s" % (
        port, quote(zip_name, safe=""), quote(entry, safe=""), INTERNAL_TOKEN)
    dur = 0.0
    target = src_path or url
    try:
        out = subprocess.run([probe, "-v", "error", "-show_entries", "format=duration",
                              "-of", "default=nw=1:nk=1", target],
                             capture_output=True, timeout=40).stdout.decode("utf-8", "replace")
        dur = float(out.strip().splitlines()[0])
    except Exception:
        dur = 0.0
    if dur > 0 and key:
        if len(_DURATION_CACHE) >= _DURATION_CACHE_MAX:
            _DURATION_CACHE.pop(next(iter(_DURATION_CACHE)))
        _DURATION_CACHE[key] = dur
    return dur

def _token_key(token):
    """令牌在内存/磁盘上只以 sha256 摘要出现：data 目录泄露时不会直接交出有效会话"""
    return hashlib.sha256(str(token).encode("utf-8")).hexdigest()


def load_access_tokens():
    """启动时把登录令牌读回来，避免重启后所有人都被踢下线。
    兼容旧版明文格式（首次加载时顺手哈希化）。"""
    try:
        with open(TOKENS_PATH, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError):
        return
    if not isinstance(data, dict):
        return
    now = time.time()
    with _ACCESS_TOKENS_LOCK:
        for k, exp in data.items():
            try:
                exp = float(exp)
            except (TypeError, ValueError):
                continue
            if exp > now:
                key = _token_key(k)
                _ACCESS_TOKENS[key] = exp


def save_access_tokens():
    """把未过期的登录令牌落盘（调用方已持有锁时请用 _save_access_tokens_locked）。"""
    with _ACCESS_TOKENS_LOCK:
        _save_access_tokens_locked()


def _save_access_tokens_locked():
    now = time.time()
    data = {k: exp for k, exp in _ACCESS_TOKENS.items() if exp > now}
    try:
        tmp = TOKENS_PATH + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f)
        os.replace(tmp, TOKENS_PATH)
    except OSError:
        pass


def issue_access_token():
    token = secrets.token_urlsafe(24)
    now = time.time()
    with _ACCESS_TOKENS_LOCK:
        for k in [k for k, exp in _ACCESS_TOKENS.items() if exp < now]:
            _ACCESS_TOKENS.pop(k, None)
        _ACCESS_TOKENS[_token_key(token)] = now + ACCESS_KEY_TTL
        _save_access_tokens_locked()
    return token


def check_access_token(token):
    if not token:
        return False
    key = _token_key(token)
    with _ACCESS_TOKENS_LOCK:
        exp = _ACCESS_TOKENS.get(key)
        if not exp:
            return False
        if exp < time.time():
            _ACCESS_TOKENS.pop(key, None)
            return False
        return True


def access_token_from_headers(headers):
    raw = headers.get("Cookie", "") or ""
    for part in raw.split(";"):
        part = part.strip()
        if part.startswith("nb_access="):
            return part[len("nb_access="):].strip()
    return (headers.get("X-Access-Token", "") or "").strip()


# --------------------------------------------------------------------------
# 工具函数
# --------------------------------------------------------------------------
def json_response(handler, obj, status=200):
    body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
    handler.send_response(status)
    handler.send_header("Content-Type", "application/json; charset=utf-8")
    handler.send_header("Content-Length", str(len(body)))
    handler.send_header("Cache-Control", "no-store")
    handler.send_header("X-Content-Type-Options", "nosniff")
    handler.end_headers()
    if handler.command != "HEAD":
        try:
            handler.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError, OSError):
            pass


# ---------------------------- Range 解析（send_file / zip 条目 / zip-raw 共用） ----------------------------
class _RangeInvalid(Exception):
    """Range 头语法不合法 —— 惯例是当作没有 Range（跟 nginx 一样回 200 全量）"""


class _RangeUnsat(Exception):
    """语法合法但无法满足（start 越界 / 倒挂 / -0）—— RFC 7233 要求回 416"""


def parse_range(rh, size):
    """解析单区间 Range 头，返回 (start, end, partial)。
    多区间（含逗号）降级为全量；语法错误抛 _RangeInvalid（调用方忽略，回 200）；
    无法满足抛 _RangeUnsat（调用方回 416 + Content-Range: bytes */size）。"""
    rh = (rh or "").strip()
    if not rh.startswith("bytes=") or "," in rh:
        return 0, max(0, size - 1), False
    spec = rh[6:].strip()
    try:
        if spec.startswith("-"):
            suffix = int(spec[1:])
            if suffix <= 0:                     # bytes=-0 是无效区间
                raise _RangeUnsat()
            return max(0, size - suffix), size - 1, True
        if "-" not in spec:
            raise _RangeInvalid()
        a, b = spec.split("-", 1)
        start = int(a)
        if start >= size:
            raise _RangeUnsat()
        end = int(b) if b else size - 1
        if end < start:
            raise _RangeUnsat()
        return start, min(end, size - 1), True
    except (_RangeInvalid, _RangeUnsat):
        raise
    except (ValueError, IndexError):
        raise _RangeInvalid()


def clean_component(name, max_len=140):
    """清洗 ZIP 内单个路径组件，保留中文与常见字符。"""
    name = (name or "").strip()
    name = name.rstrip(". ")
    name = INVALID_CHARS.sub("_", name)
    name = name.replace("\r", "").replace("\n", "")
    if not name or name in (".", ".."):
        name = "未命名"
    if name.split(".")[0].upper() in RESERVED_NAMES:
        name = "_" + name
    if len(name) > max_len:
        stem, ext = os.path.splitext(name)
        keep = max(1, max_len - len(ext))
        name = stem[:keep] + ext
    return name


def clean_zip_stem(name):
    """清洗用户输入的重命名（压缩包名称主体）。"""
    name = (name or "").strip()
    if name.lower().endswith(".zip"):
        name = name[:-4]
    name = INVALID_CHARS.sub("_", name)
    name = name.replace("\r", "").replace("\n", "").strip().rstrip(". ")
    if not name or name in (".", ".."):
        name = "未命名压缩包"
    if name.split(".")[0].upper() in RESERVED_NAMES:
        name = "_" + name
    return name[:120]


def sanitize_relative_path(path):
    """把浏览器给的相对路径变成安全的 POSIX 相对路径，非法则抛错。"""
    path = (path or "").replace("\\", "/").strip()
    if not path:
        raise ValueError("空路径")
    if path.startswith("/") or re.match(r"^[A-Za-z]:", path):
        raise ValueError("不允许绝对路径")
    raw_parts = path.split("/")
    if any(p == ".." for p in raw_parts):
        raise ValueError("不允许 .. 路径")
    parts = [clean_component(p) for p in raw_parts if p not in ("", ".")]
    if not parts:
        raise ValueError("空路径")
    return "/".join(parts)


def unique_path(path, used):
    """在同一个 ZIP 内避免重名（大小写不敏感）。"""
    key = path.lower()
    if key not in used:
        used.add(key)
        return path
    dirname, filename = os.path.split(path)
    stem, ext = os.path.splitext(filename)
    n = 2
    while True:
        candidate = "%s (%d)%s" % (stem, n, ext)
        full = (dirname + "/" + candidate) if dirname else candidate
        if full.lower() not in used:
            used.add(full.lower())
            return full
        n += 1


def safe_record_path(name):
    """下载 / 删除用的路径校验：允许 zip 以外的常见压缩包格式"""
    if not name or "/" in name or "\\" in name or name.startswith("."):
        return None
    if os.path.splitext(name)[1].lower() not in ARCHIVE_EXTS:
        return None
    full = os.path.realpath(os.path.join(ZIP_DIR, name))
    if os.path.dirname(full) != os.path.realpath(ZIP_DIR) or not os.path.isfile(full):
        return None
    return full


def unique_record_name(stem, ext):
    """原样保存压缩包时找不冲突的文件名（保留原扩展名）"""
    candidate = stem
    n = 2
    while True:
        filename = candidate + ext
        path = os.path.join(ZIP_DIR, filename)
        if not os.path.exists(path) and not os.path.exists(path + ".meta.json"):
            return filename, path
        candidate = "%s (%d)" % (stem, n)
        n += 1

def unique_zip_name(stem):
    """给压缩包找一个不冲突的文件名，返回 (文件名, 完整路径)。"""
    candidate = stem
    n = 2
    while True:
        filename = candidate + ".zip"
        path = os.path.join(ZIP_DIR, filename)
        if not os.path.exists(path):
            return filename, path
        candidate = "%s (%d)" % (stem, n)
        n += 1


def read_meta(zip_name):
    meta_path = os.path.join(ZIP_DIR, zip_name + ".meta.json")
    try:
        with open(meta_path, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def write_meta(zip_name, meta):
    meta_path = os.path.join(ZIP_DIR, zip_name + ".meta.json")
    tmp = meta_path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(meta, f, ensure_ascii=False, indent=2)
    os.replace(tmp, meta_path)


def list_zips():
    items = []
    try:
        entries = list(os.scandir(ZIP_DIR))
    except OSError:
        entries = []
    for entry in entries:
        if not entry.is_file() or entry.name.startswith("."):
            continue
        low = entry.name.lower()
        ext = os.path.splitext(low)[1]
        if ext not in ARCHIVE_EXTS:      # 普通 .zip 和原样保存的 .rar/.7z 都算记录
            continue
        try:
            st = entry.stat()
        except OSError:
            continue
        meta = read_meta(entry.name)
        items.append({
            "name": entry.name,
            "size": st.st_size,
            "mtime": int(st.st_mtime),
            "kind": meta.get("kind", "files"),
            "ext": ext,
            "previewable": ext == ".zip",
            "file_count": meta.get("file_count"),
            "total_bytes": meta.get("total_bytes"),
            "created": meta.get("created", st.st_mtime),
        })
    items.sort(key=lambda x: x["mtime"], reverse=True)
    return items


def set_status(token, **fields):
    now = time.time()
    with STATUS_LOCK:
        item = UPLOAD_STATUS.get(token) or {}
        item.update(fields)
        item["ts"] = now
        UPLOAD_STATUS[token] = item
        if len(UPLOAD_STATUS) > 300:
            for key in [k for k, v in UPLOAD_STATUS.items() if now - v.get("ts", 0) > 3600]:
                UPLOAD_STATUS.pop(key, None)


def get_status(token):
    with STATUS_LOCK:
        item = UPLOAD_STATUS.get(token)
        return dict(item) if item else None


def get_lan_ips():
    ips = set()
    # UDP connect 不会真的发包，但能取到默认出口网卡地址
    for target in ("8.8.8.8", "223.5.5.5"):
        s = None
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.settimeout(0.4)
            s.connect((target, 80))
            ip = s.getsockname()[0]
            if ip and not ip.startswith("127."):
                ips.add(ip)
        except OSError:
            pass
        finally:
            if s is not None:                  # 网络抖动时别把 fd 留着漏
                try:
                    s.close()
                except OSError:
                    pass
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            ip = info[4][0]
            if ip and not ip.startswith("127.") and not ip.startswith("169.254."):
                ips.add(ip)
    except OSError:
        pass
    return sorted(ips)


def human_size(num):
    if num is None:
        return "-"
    num = float(num)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if num < 1024 or unit == "TB":
            return ("%.0f %s" if unit == "B" else "%.1f %s") % (num, unit)
        num /= 1024.0
    return "-"


# --------------------------------------------------------------------------
# HTTP Handler
# --------------------------------------------------------------------------
# ---------------------------- multipart/form-data 解析 ----------------------------
# 标准库 cgi 在 3.11 弃用、3.13 移除；这里自带一个流式解析器：
#   * 文件部件写临时文件（可 seek），普通字段留内存（每字段上限 1MB）
#   * 部件数有上限（MAX_PARTS），防止百万小部件把 zip/内存打爆
# 参考实现思路：RFC 7578 + Python 旧 cgi 模块的流式行为。
MAX_PARTS = 2000
_MP_FIELD_MAX = 1024 * 1024


def _mp_header(head_bytes):
    """从部件头里拿 Content-Disposition 的 name / filename"""
    name, filename = "", None
    text = head_bytes.decode("utf-8", "replace")
    for line in text.split("\r\n"):
        if not line.lower().startswith("content-disposition:"):
            continue
        m_star = re.search(r"filename\*\s*=\s*(?:utf-8|UTF-8)''([^;\r\n]+)", line)
        if m_star:                            # RFC 5987 风格的 UTF-8 文件名
            filename = unquote(m_star.group(1))
        else:
            m = re.search(r'filename\s*=\s*"((?:[^"\\]|\\.)*)"', line)
            if m:
                filename = re.sub(r"\\(.)", r"\1", m.group(1))
        m2 = re.search(r'\bname\s*=\s*"((?:[^"\\]|\\.)*)"', line)
        if m2:
            name = re.sub(r"\\(.)", r"\1", m2.group(1))
        break
    return name, filename


class _MultipartReader:
    """流式 multipart 读取器：boundary 可以跨读取块，数据不落内存。"""

    def __init__(self, fp, boundary, length):
        self.fp = fp
        self.remaining = length             # 还没收的 body 字节数
        self.buf = b""
        self.boundary = b"--" + boundary
        self.delim = b"\r\n--" + boundary   # 部件数据的真正终止符

    def _read_more(self):
        if self.remaining <= 0:
            return False
        chunk = self.fp.read(min(1 << 20, self.remaining))
        if not chunk:
            self.remaining = 0
            return False
        self.remaining -= len(chunk)
        self.buf += chunk
        return True

    def _read_at_least(self, n):
        while len(self.buf) < n:
            if not self._read_more():
                return False
        return True

    def _take_until(self, token, emit):
        """把 token 之前的所有数据交给 emit；找得到返回 True，流提前结束返回 False。"""
        tail = len(token) - 1
        while True:
            idx = self.buf.find(token)
            if idx >= 0:
                emit(self.buf[:idx])
                self.buf = self.buf[idx + len(token):]
                return True
            if len(self.buf) > tail:
                keep = self.buf[len(self.buf) - tail:] if tail else b""
                emit(self.buf[:len(self.buf) - tail])
                self.buf = keep
            if not self._read_more():
                return False


def parse_multipart(fp, ctype, length, max_parts=MAX_PARTS, field_max=_MP_FIELD_MAX):
    """解析 multipart/form-data 请求体。
    返回 (fields: {name: [value, ...]}, files: [{name, filename, path}, ...])。
    文件部件已写盘（path，未占用句柄，调用方用完自行 os.remove）。
    格式错误抛 ValueError（临时文件已清理）。"""
    m = re.search(r'boundary="?([^";,]+)"?', ctype or "", re.I)
    if not m:
        raise ValueError("缺少 boundary")
    try:
        boundary = m.group(1).encode("latin-1")
    except UnicodeEncodeError:
        raise ValueError("boundary 编码异常")
    rd = _MultipartReader(fp, boundary, length)
    if not rd._take_until(rd.boundary, lambda b: None):
        raise ValueError("找不到 boundary")
    fields = {}
    files = []
    tmp_paths = []
    try:
        while True:
            if not rd._read_at_least(2):
                break                        # 流结束（宽容：没有终结 boundary 也算完）
            if rd.buf[:2] == b"--":
                break                        # --boundary-- 正常收尾
            if rd.buf[:2] != b"\r\n":
                raise ValueError("boundary 后的格式不对")
            rd.buf = rd.buf[2:]
            head = bytearray()
            if not rd._take_until(b"\r\n\r\n", head.extend):
                raise ValueError("部件头不完整")
            name, filename = _mp_header(bytes(head))
            if filename is not None:
                if len(files) + 1 > max_parts:
                    raise ValueError("部件数超过上限（%d）" % max_parts)
                tmp_path = os.path.join(TMP_DIR, "up_%s.part" % uuid.uuid4().hex)
                tmp_paths.append(tmp_path)
                # 写完就关句柄：几千个小文件同时打开会把 fd 打爆
                with open(tmp_path, "wb") as tf:
                    if not rd._take_until(rd.delim, tf.write):
                        raise ValueError("上传被截断")
                files.append({"name": name, "filename": filename, "path": tmp_path})
            else:
                vals = bytearray()
                if not rd._take_until(rd.delim, vals.extend):
                    raise ValueError("字段不完整")
                if len(vals) > field_max:
                    raise ValueError("字段值过大")
                fields.setdefault(name or "", []).append(vals.decode("utf-8", "replace"))
    except Exception:
        for p in tmp_paths:                  # 半途失败：把已落盘的临时文件清干净
            try:
                os.remove(p)
            except OSError:
                pass
        raise
    return fields, files


class FailGuard:
    """按 IP 记录失败次数，超限锁定；成功后清零"""

    def __init__(self, max_fails=5, lock_seconds=900, window=3600):
        self.max_fails = max_fails
        self.lock_seconds = lock_seconds
        self.window = window
        self.lock = threading.Lock()
        self.records = {}   # ip -> {"count": n, "first": ts, "until": ts}

    def _ip(self, handler):
        # 与 security.real_ip 同一套信任规则：直连方是公网时不信任何转发头，
        # 防止直连用户伪造 X-Forwarded-For 轮换着绕过失败锁定。
        try:
            return security.real_ip(handler.client_address[0], handler.headers)[0]
        except Exception:
            return handler.client_address[0]

    def locked_for(self, ip):
        now = time.time()
        with self.lock:
            rec = self.records.get(ip)
            if not rec:
                return 0
            if rec.get("until", 0) > now:
                return int(rec["until"] - now)
            if now - rec.get("first", 0) > self.window:
                self.records.pop(ip, None)
            return 0

    def add_fail(self, ip):
        now = time.time()
        with self.lock:
            rec = self.records.get(ip)
            if not rec or now - rec.get("first", 0) > self.window:
                rec = {"count": 0, "first": now, "until": 0}
            rec["count"] += 1
            if rec["count"] >= self.max_fails:
                rec["until"] = now + self.lock_seconds
                rec["count"] = 0
                rec["first"] = now
                print("  [安全] %s 连续失败，锁定 %d 秒" % (ip, self.lock_seconds))
            self.records[ip] = rec
            return rec["count"]

    def clear(self, ip):
        with self.lock:
            self.records.pop(ip, None)


BLACKLIST_PATH = os.path.join(BASE_DIR, "blacklist.json")
BLACKLIST_LOCK = threading.Lock()
_BLACKLIST = {}
try:
    with open(BLACKLIST_PATH, "r", encoding="utf-8") as _f:
        _BLACKLIST = json.load(_f) or {}
    if not isinstance(_BLACKLIST, dict):
        _BLACKLIST = {}
except (OSError, ValueError):
    _BLACKLIST = {}


def _save_blacklist():
    try:
        with open(BLACKLIST_PATH, "w", encoding="utf-8") as f:
            json.dump(_BLACKLIST, f, ensure_ascii=False, indent=2)
    except OSError:
        pass


def blacklist_check(device, ip):
    """返回命中的条目或 None"""
    with BLACKLIST_LOCK:
        for key in (device, "ip:" + ip):
            if not key:
                continue
            rec = _BLACKLIST.get(key)
            if rec:
                return rec
    return None


def blacklist_add(device, ip, reason, fails=0):
    now = time.time()
    entry = {
        "device": device or "",
        "ip": ip or "",
        "reason": reason,
        "fails": fails,
        "time": now,
        "time_str": time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(now)),
    }
    with BLACKLIST_LOCK:
        if device:
            _BLACKLIST[device] = entry
        if ip:
            _BLACKLIST["ip:" + ip] = entry
        _save_blacklist()
    print("  [安全] 已封禁设备 %s / IP %s（%s）" % (device or "-", ip or "-", reason))


def blacklist_remove(device):
    with BLACKLIST_LOCK:
        removed = []
        for k in list(_BLACKLIST.keys()):
            rec = _BLACKLIST[k]
            if k == device or rec.get("device") == device or rec.get("ip") == device:
                _BLACKLIST.pop(k, None)
                removed.append(k)
        _save_blacklist()
    return removed


DEVICE_FAIL_WINDOW = 600      # 10 分钟内的失败算“连续”
DEVICE_FAIL_LIMIT = 5         # 连续 5 次 → 永久黑名单
_DEVICE_FAILS = {}
_DEVICE_LOCK = threading.Lock()


def device_fail(device, ip):
    """记录一次失败；达到阈值则拉黑，返回是否已拉黑"""
    if not device:
        device = "ip:" + ip
    now = time.time()
    with _DEVICE_LOCK:
        rec = _DEVICE_FAILS.get(device)
        if not rec or now - rec.get("last", 0) > DEVICE_FAIL_WINDOW:
            rec = {"count": 0, "last": now}
        rec["count"] += 1
        rec["last"] = now
        _DEVICE_FAILS[device] = rec
        count = rec["count"]
    if count >= DEVICE_FAIL_LIMIT:
        if device.startswith("ip:"):
            blacklist_add("", ip, "连续 %d 次密钥错误（无设备标识）" % count, count)
        else:
            blacklist_add(device, "", "连续 %d 次密钥错误" % count, count)
        with _DEVICE_LOCK:
            _DEVICE_FAILS.pop(device, None)
        return True
    return False


def device_clear(device, ip=None):
    if not device:
        device = "ip:" + (ip or "")
    with _DEVICE_LOCK:
        _DEVICE_FAILS.pop(device, None)


ACCESS_GUARD = FailGuard(max_fails=15, lock_seconds=3600)

# --------------------------------------------------------------------------
# 人机验证（SVG 图形验证码，纯标准库）
# --------------------------------------------------------------------------
CAPTCHA_TTL = 180          # 验证码有效期 180 秒

try:
    from PIL import Image as _PILImage, ImageDraw as _PILDraw, ImageFont as _PILFont, ImageFilter as _PILFilter
    _HAS_PIL = True
except Exception:
    _HAS_PIL = False

_CAPTCHA_FONT_PATH = None
for _fp in ("/system/fonts/DroidSans-Bold.ttf", "/system/fonts/DroidSans.ttf",
            "/system/fonts/Roboto-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"):
    if os.path.exists(_fp):
        _CAPTCHA_FONT_PATH = _fp
        break
CAPTCHA_LEN = 5
CAPTCHA_CHARS = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ"   # 去掉 0O1Il 等易混字符

_CAPTCHA_LOCK = threading.Lock()
_CAPTCHA = {}              # token -> (code, expires)


def make_captcha():
    code = "".join(secrets.choice(CAPTCHA_CHARS) for _ in range(CAPTCHA_LEN))
    token = secrets.token_urlsafe(18)
    now = time.time()
    with _CAPTCHA_LOCK:
        for k in [k for k, v in _CAPTCHA.items() if v[1] < now]:
            _CAPTCHA.pop(k, None)
        _CAPTCHA[token] = (code, now + CAPTCHA_TTL)
    return token, code


def captcha_svg(code):
    W, H = 190, 62
    rnd = secrets.SystemRandom()
    p = ['<svg xmlns="http://www.w3.org/2000/svg" width="%d" height="%d" viewBox="0 0 %d %d">' % (W, H, W, H)]
    p.append('<rect width="%d" height="%d" rx="12" fill="#0f1219"/>' % (W, H))
    # 干扰线
    for _ in range(4):
        x1, y1 = rnd.randint(4, W - 4), rnd.randint(4, H - 4)
        x2, y2 = rnd.randint(4, W - 4), rnd.randint(4, H - 4)
        p.append('<line x1="%d" y1="%d" x2="%d" y2="%d" stroke="rgb(%d,%d,%d)" stroke-width="1.4" opacity="0.55"/>'
                 % (x1, y1, x2, y2, rnd.randint(60, 140), rnd.randint(90, 170), rnd.randint(140, 220)))
    # 噪点
    for _ in range(26):
        p.append('<circle cx="%d" cy="%d" r="%.1f" fill="rgb(%d,%d,%d)" opacity="0.5"/>'
                 % (rnd.randint(2, W - 2), rnd.randint(2, H - 2), rnd.uniform(0.6, 1.8),
                    rnd.randint(80, 200), rnd.randint(80, 200), rnd.randint(120, 255)))
    # 字符
    step = (W - 40) / CAPTCHA_LEN
    for i, ch in enumerate(code):
        x = 22 + i * step + rnd.uniform(-4, 4)
        y = H * 0.68 + rnd.uniform(-6, 6)
        size = rnd.randint(27, 36)
        rot = rnd.uniform(-24, 24)
        color = "rgb(%d,%d,%d)" % (rnd.randint(150, 255), rnd.randint(170, 255), rnd.randint(200, 255))
        p.append('<text x="%.1f" y="%.1f" font-size="%d" font-family="ui-monospace,Menlo,Consolas,monospace" '
                 'font-weight="700" fill="%s" transform="rotate(%.1f %.1f %.1f)" opacity="0.94">%s</text>'
                 % (x, y, size, color, rot, x, y, ch))
    p.append('</svg>')
    return "".join(p)


def captcha_png(code):
    """用 Pillow 生成位图验证码；没有 Pillow 时返回 None"""
    if not _HAS_PIL:
        return None
    import io as _io
    W, H = 200, 66
    img = _PILImage.new("RGB", (W, H), (16, 19, 27))
    d = _PILDraw.Draw(img)
    rnd = secrets.SystemRandom()

    # 干扰线
    for _ in range(5):
        d.line([(rnd.randint(2, W - 2), rnd.randint(2, H - 2)),
                (rnd.randint(2, W - 2), rnd.randint(2, H - 2))],
               fill=(rnd.randint(50, 120), rnd.randint(70, 150), rnd.randint(110, 200)), width=1)
    # 噪点
    for _ in range(140):
        d.point((rnd.randint(0, W - 1), rnd.randint(0, H - 1)),
                fill=(rnd.randint(80, 210), rnd.randint(80, 210), rnd.randint(110, 255)))

    # 字体
    font = None
    if _CAPTCHA_FONT_PATH:
        try:
            font = _PILFont.truetype(_CAPTCHA_FONT_PATH, rnd.randint(34, 42))
        except Exception:
            font = None
    if font is None:
        try:
            font = _PILFont.load_default()
        except Exception:
            return None

    step = (W - 34) / max(1, len(code))
    for i, ch in enumerate(code):
        size = rnd.randint(48, 60)
        layer = _PILImage.new("RGBA", (size, size), (0, 0, 0, 0))
        ld = _PILDraw.Draw(layer)
        color = (rnd.randint(170, 255), rnd.randint(180, 255), rnd.randint(200, 255), 255)
        try:
            ld.text((size // 2, size // 2), ch, font=font, fill=color, anchor="mm")
        except TypeError:
            ld.text((size // 4, size // 4), ch, font=font, fill=color)
        layer = layer.rotate(rnd.uniform(-26, 26), resample=_PILImage.BICUBIC)
        px = int(14 + i * step + rnd.uniform(-3, 3))
        py = int((H - size) / 2 + rnd.uniform(-5, 5))
        img.paste(layer, (px, py), layer)

    # 边缘羽化：四周渐变透明，融入容器背景
    img = img.convert("RGBA")
    feather = 14
    alpha = _PILImage.new("L", (W, H), 0)
    ad = _PILDraw.Draw(alpha)
    ad.rounded_rectangle([feather // 2, feather // 2, W - feather // 2 - 1, H - feather // 2 - 1],
                         radius=12, fill=255)
    alpha = alpha.filter(_PILFilter.GaussianBlur(feather / 2.0))
    img.putalpha(alpha)

    buf = _io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


def verify_captcha(token, answer):
    if not token:
        return False
    with _CAPTCHA_LOCK:
        rec = _CAPTCHA.pop(token, None)   # 一次性使用
    if not rec:
        return False
    code, exp = rec
    if time.time() > exp:
        return False
    return secrets.compare_digest(code.upper(), (answer or "").strip().upper())

ADMIN_GUARD = FailGuard(max_fails=15, lock_seconds=3600)
DELETE_GUARD = FailGuard(max_fails=15, lock_seconds=3600)

ACCESS_PUBLIC_EXACT = {"/", "/index.html", "/favicon.ico", "/admin", "/admin.html", "/diag", "/api/zip-raw"}
# 注：/api/zip-raw 在集合里只表示「不需要访问密钥 Cookie」—— 它真正的门禁是
# INTERNAL_TOKEN（见上方定义）；/access-login 只接受 POST 表单，GET 侧不该存在。
ACCESS_PUBLIC_PREFIX = ("/static/", "/api/access/", "/api/admin/", "/dl/", "/dz/")


def device_id_of(handler):
    return (handler.headers.get("X-Device-Id", "") or "").strip()[:64]


def client_ip_of(handler):
    return ACCESS_GUARD._ip(handler)


def reject_if_blacklisted(handler, path):
    """被拉黑的设备/ IP 拦截；管理端接口放行，保证能解封"""
    if path.startswith("/api/admin/"):
        return False
    rec = blacklist_check(device_id_of(handler), client_ip_of(handler))
    if not rec:
        return False
    handler._close_if_body_pending()     # 提前回包前先标记断连（POST 时请求体还挂着）
    json_response(handler, {
        "ok": False,
        "error": "此设备因多次异常尝试已被封禁，如需恢复访问请联系管理员",
        "code": "blacklisted",
        "since": rec.get("time_str", ""),
    }, 403)
    return True


def needs_access(path):
    if path in ACCESS_PUBLIC_EXACT:
        return False
    for pre in ACCESS_PUBLIC_PREFIX:
        if path.startswith(pre):
            return False
    return True


# --------------------------------------------------------------------------
# 活跃设备统计
#   “活跃”= 最近 ACTIVE_WINDOW_SEC 秒内向本站发过请求的设备。
#   设备优先用前端带来的 X-Device-Id 区分，没带就退回用 IP。
#   只存内存，不落盘；重启后从零开始。
# --------------------------------------------------------------------------
ACTIVE_WINDOW_SEC = 300
_ACTIVE_LOCK = threading.Lock()
_ACTIVE = {}  # key -> {"ts": 最后活跃时间, "ip": IP, "ua": UA 摘要}


def touch_active(handler):
    """每个请求调用一次，把该设备/该 IP 的最后活跃时间刷成现在。"""
    try:
        dev = device_id_of(handler)
        ip = client_ip_of(handler)
        key = dev or ip or "-"
        ua = (handler.headers.get("User-Agent", "") or "")[:90]
        now = time.time()
        with _ACTIVE_LOCK:
            _ACTIVE[key] = {"ts": now, "ip": ip, "ua": ua}
            # 有界：超过 400 个就顺手把过期的清掉，防止长期运行无限增长
            if len(_ACTIVE) > 400:
                for k in [k for k, v in _ACTIVE.items() if now - v["ts"] > ACTIVE_WINDOW_SEC]:
                    _ACTIVE.pop(k, None)
    except Exception:
        pass


def active_snapshot(include_devices=False):
    """当前活跃设备快照；include_devices=True 时才带明细（含 IP/UA）。"""
    now = time.time()
    with _ACTIVE_LOCK:
        for k in [k for k, v in _ACTIVE.items() if now - v["ts"] > ACTIVE_WINDOW_SEC]:
            _ACTIVE.pop(k, None)
        items = sorted(_ACTIVE.items(), key=lambda kv: kv[1]["ts"], reverse=True)
        data = {"ok": True, "count": len(items), "window_sec": ACTIVE_WINDOW_SEC}
        if include_devices:
            data["devices"] = [
                {"id": k, "ip": v["ip"], "ua": v["ua"], "idle_sec": int(now - v["ts"])}
                for k, v in items
            ]
    return data


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "NBFileStation/" + APP_VERSION
    timeout = 60            # 空闲 keep-alive 的读超时：300 秒太宽（slowloris 式占线程），60 够用

    def setup(self):
        super().setup()
        # 每条连接单独放宽发送缓冲：隧道那侧延迟高，缓冲太小会让 TCP 频繁等 ACK。
        try:
            self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 1024 * 1024)
        except OSError:
            pass

    def handle(self):
        # 并发连接上限（防线程/内存被打爆）：超量直接 503 并断连
        if not _CONN_SEM.acquire(blocking=False):
            try:
                self.send_response(503)
                self.send_header("Retry-After", "5")
                self.send_header("Content-Length", "0")
                self.send_header("Connection", "close")
                self.end_headers()
                self.close_connection = True
            except Exception:
                pass
            return
        try:
            super().handle()
        finally:
            _CONN_SEM.release()

    # ---------------------------- 基础响应 ----------------------------
    def log_message(self, fmt, *args):
        try:
            path = urlsplit(self.path).path
        except Exception:
            path = ""
        # 访问日志（IP / UA / 时间 / 路径 / 状态 / 是否被拦）写进 security.db
        # 静态资源（css/js/图标）不记，否则一条页面打开就刷十几条，把真正的访问淹了
        if not path.startswith("/static/") and path != "/api/upload/status":
            try:
                security.log_access(
                    getattr(self, "_sec_ip", self.client_address[0]),
                    self.headers.get("User-Agent", ""),
                    getattr(self, "command", ""),
                    path,
                    getattr(self, "_sec_status", 0),
                    getattr(self, "_sec_chain", ""),
                    getattr(self, "_sec_blocked", ""),
                )
            except Exception:
                pass
        if path.startswith("/static/"):
            return
        if path == "/api/upload/status":
            return
        # 控制台行不打印查询串（里面有验证码 token / pid / 内部门令）
        if args and isinstance(args[0], str) and " " in args[0]:
            try:
                req_line = args[0]
                method, rest = req_line.split(" ", 1)
                url_part = rest.split(" ", 1)[0]
                if "?" in url_part:
                    url_part = url_part.split("?", 1)[0]
                args = tuple([method + " " + url_part] + list(args[1:]))
            except Exception:
                pass
        print("[%s] %s %s" % (time.strftime("%H:%M:%S"), getattr(self, "_sec_ip", self.client_address[0]), fmt % args))

    def send_response(self, code, message=None):
        self._sec_status = int(code)
        super().send_response(code, message)
        # 全局安全响应头（nginx/Caddy 同款基线）：所有响应统一带
        try:
            self.send_header("X-Content-Type-Options", "nosniff")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("X-Frame-Options", "SAMEORIGIN")
            if self.close_connection:
                # 请求体没消费就要断连的响应，把意图告诉客户端，别让对方误以为还能复用
                self.send_header("Connection", "close")
        except Exception:
            pass

    # ---------------------------- 安全与访问控制 ----------------------------
    # 管理端（/admin、/api/admin/*）和静态资源永远不受维护模式/IP 黑名单影响，
    # 否则一开维护就可能把自己关在门外
    def _is_admin_path(self, path):
        return path in ("/admin", "/admin.html") or path.startswith("/api/admin/")

    def _send_security_page(self, code, html_text):
        body = html_text.encode("utf-8")
        try:
            self.send_response(code)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError, OSError):
            pass

    def security_guard(self, path):
        """拦截判断：返回 True 表示已经响应过了，调用方直接 return"""
        try:
            ip, chain, fwd = security.real_ip(self.client_address[0], self.headers)
        except Exception:
            ip, chain, fwd = self.client_address[0], "", False
        self._sec_ip = ip
        self._sec_chain = chain
        if self._is_admin_path(path) or path.startswith("/static/") or path == "/favicon.ico":
            return False
        on, msg, wl = security.maintenance_state()
        # forwarded=True 表示 IP 来自请求头（可被客户端伪造），不享受回环白名单特权
        if on and not security.is_whitelisted(ip, wl, forwarded=fwd):
            self._sec_blocked = "maintenance"
            self._send_security_page(503, security.maintenance_html(msg))
            return True
        hit = security.blacklist_check(ip)
        if hit:
            reason = (hit.get("reason") or "").strip()
            self._sec_blocked = "blacklist"
            self._send_security_page(403, security.denied_html(
                ("原因：" + reason) if reason else "你的 IP 已被管理员封禁。"))
            return True
        return False

    def _etag_of(self, size, mtime_or_crc):
        """强 ETag：下载文件用 (mtime,size)，zip 条目用 (crc,size)。
        RFC 7232/7233：If-None-Match 匹配 → 304；If-Range 不匹配 → 忽略 Range 回全量。"""
        return '"wxts-%x-%x"' % (int(mtime_or_crc) & 0xFFFFFFFF, int(size))

    def _cond304(self, etag):
        inm = self.headers.get("If-None-Match", "")
        if not inm:
            return False
        for cand in inm.split(","):
            v = cand.strip()
            if v.startswith("W/"):
                v = v[2:]
            if v == etag or v == "*":
                return True
        return False

    def _if_range_ok(self, etag):
        ir = self.headers.get("If-Range", "").strip()
        if not ir:
            return True
        if ir.startswith('"') or ir.startswith("W/"):
            v = ir[2:] if ir.startswith("W/") else ir
            return v.strip() == etag
        # HTTP-date 形式：拿不准就不忽略 Range（保守，交给客户端的 If-Range 语义自己判）
        return True

    def send_file(self, path, download_name=None):
        try:
            size = os.path.getsize(path)
            mtime = int(os.path.getmtime(path))
            fp = open(path, "rb")
        except OSError:
            self.send_error(404, "File not found")
            return

        content_type = mimetypes.guess_type(path)[0] or "application/octet-stream"
        if path.endswith((".html", ".css", ".js", ".svg", ".json")):
            content_type += "; charset=utf-8"
        if path.endswith(".mp4"):
            content_type = "video/mp4"

        etag = self._etag_of(size, mtime)
        if self._cond304(etag):
            # FR-SRV-04 / FR-UX-03：资源未变 → 304，客户端可据此跳过重复下载
            fp.close()
            self.send_response(304)
            self.send_header("ETag", etag)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return

        range_header = self.headers.get("Range", "")
        try:
            start, end, partial = parse_range(range_header, size)
        except _RangeUnsat:
            self.send_response(416)
            self.send_header("Content-Range", "bytes */%d" % size)
            self.send_header("Content-Length", "0")
            self.end_headers()
            fp.close()
            return
        except _RangeInvalid:
            start, end, partial = 0, size - 1, False
        if partial and not self._if_range_ok(etag):
            # FR-SRV-04：If-Range 基线不匹配 → 忽略 Range，整份重发（不拼接新旧字节）
            start, end, partial = 0, size - 1, False
        length = max(0, end - start + 1)

        self.send_response(206 if partial else 200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(length))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("ETag", etag)
        if partial:
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, size))
        if download_name:
            ascii_fallback = download_name.encode("ascii", "replace").decode("ascii")
            ascii_fallback = ascii_fallback.replace('"', "_").replace("?", "_").replace("\r", "").replace("\n", "")
            self.send_header(
                "Content-Disposition",
                'attachment; filename="%s"; filename*=UTF-8\'\'%s'
                % (ascii_fallback, quote(download_name, safe="")),
            )
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
        elif path.startswith(os.path.join(STATIC_DIR, "media")):
            self.send_header("Cache-Control", "public, max-age=86400")
        else:
            # HTML / JS / CSS 一律不缓存，避免改版后浏览器拿旧文件
            self.send_header("Cache-Control", "no-store, no-cache, must-revalidate, max-age=0")
            self.send_header("Pragma", "no-cache")
            self.send_header("Expires", "0")
        self.end_headers()

        if self.command == "HEAD":
            fp.close()
            return
        try:
            fp.seek(start)
            remaining = length
            while remaining > 0:
                chunk = fp.read(min(1048576, remaining))
                if not chunk:
                    break
                self.wfile.write(chunk)
                remaining -= len(chunk)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError, OSError):
            pass
        finally:
            fp.close()

    def stream_zip_entry(self, zname, entry, attachment=False, pwd=None):
        """把压缩包里的单个条目当文件发出去：支持 Range，可断点续传/多线程。

        attachment=True 时带 Content-Disposition: attachment，
        浏览器会当成下载（文件名用文件名* 传 UTF-8，兼容中文）。
        """
        zfull = safe_zip_path(zname)
        if not zfull or not entry:
            self.send_error(404)
            return
        try:
            zf = open_zip(zfull)
        except (OSError, zipfile.BadZipFile):
            self.send_error(404)
            return
        try:
            info = zf.getinfo(entry)
        except KeyError:
            try:
                zf.close()               # 404 路径也要把句柄关掉，扫一遍文件名就能把 fd 耗光
            except Exception:
                pass
            self.send_error(404)
            return
        except (ValueError, RuntimeError, NotImplementedError) as exc:
            # 加密条目没密码 / 解密失败：干净的 403，而不是未接住的 500 断连
            try:
                zf.close()
            except Exception:
                pass
            json_response(self, {"ok": False, "error": str(exc) or "这个文件需要密码",
                                 "code": "need_password"}, 403)
            return

        size = info.file_size
        # FR-SRV-04：zip 条目用 (CRC32, size) 做强 ETag —— 不需要读盘，条目内容变则 CRC 变
        etag = self._etag_of(size, info.CRC)
        if self._cond304(etag):
            try:
                zf.close()
            except Exception:
                pass
            self.send_response(304)
            self.send_header("ETag", etag)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return

        try:
            start, end, partial = parse_range(self.headers.get("Range", ""), size)
        except _RangeUnsat:
            try:
                zf.close()
            except Exception:
                pass
            self.send_response(416)
            self.send_header("Content-Range", "bytes */%d" % size)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        except _RangeInvalid:
            start, end, partial = 0, size - 1, False
        if partial and not self._if_range_ok(etag):
            # FR-SRV-04：If-Range 不匹配 → 整条目重发，不拼接新旧字节
            start, end, partial = 0, size - 1, False
        length = max(0, end - start + 1)

        kind = preview_kind(entry)
        ctype = _PREVIEW_MIME.get(kind)
        if not ctype:
            ext = os.path.splitext(entry)[1].lower()
            ctype = mimetypes.guess_type("x" + ext)[0] or "application/octet-stream"

        self.send_response(206 if partial else 200)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(length))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("ETag", etag)
        if partial:
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, size))
        if attachment:
            fname = entry.rsplit("/", 1)[-1] or "download"
            fname = fname.replace('"', "").replace("\r", "").replace("\n", "")
            ext = os.path.splitext(fname)[1] or ""
            ascii_fallback = "download%s" % re.sub(r"[^A-Za-z0-9._-]", "", ext)
            self.send_header(
                "Content-Disposition",
                'attachment; filename="%s"; filename*=UTF-8\'\'%s'
                % (ascii_fallback, quote(fname, safe="")),
            )
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()

        if self.command == "HEAD":
            try:
                zf.close()
            except Exception:
                pass
            return

        try:
            src = zip_open_member(zf, info, pwd)
            if start > 0:
                src.seek(start)
            remaining = length
            while remaining > 0:
                chunk = src.read(min(1048576, remaining))
                if not chunk:
                    break
                self.wfile.write(chunk)
                remaining -= len(chunk)
            src.close()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError,
                OSError, ValueError, RuntimeError):   # 密码错/中途解密失败：停止推送即可，别让 500 断连
            pass
        finally:
            try:
                zf.close()
            except Exception:
                pass

    def _close_if_body_pending(self):
        """在请求体还没消费掉的情况下就要提前回包：必须断连，
        否则剩下的 body 会被当成下一条请求行（keep-alive 错位）。"""
        try:
            if int(self.headers.get("Content-Length", "0") or 0) > 0:
                self.close_connection = True
        except ValueError:
            self.close_connection = True

    # ---------------------------- GET ----------------------------
    def do_GET(self):
        parsed = urlsplit(self.path)
        path = unquote(parsed.path)

        if self.security_guard(path):
            return
        if reject_if_blacklisted(self, path):
            self._close_if_body_pending()
            return
        touch_active(self)
        if path == "/diag":
            if not DIAG_ENABLED:
                # 诊断页会露出验证码答案，公网下必须当它不存在。
                self.send_error(404, "Not Found")
                return
            token, code = make_captcha()
            html = """<!DOCTYPE html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>诊断页</title></head>
<body style="background:#0f1219;color:#cfe;font-family:monospace;padding:16px">
<h3>验证码诊断</h3>
<p>token: <code>%s</code></p>
<p>正确字符: <code style="color:#7f7">%s</code>（仅诊断用）</p>
<hr>
<p>1) 直接 img 标签：</p>
<img id="i1" src="/api/captcha.png?token=%s" style="border:1px solid #333;background:#000;width:200px;height:66px">
<p id="s1">加载状态：等待中…</p>
<hr>
<p>2) 单独打开图片地址：</p>
<a style="color:#7cf" href="/api/captcha.png?token=%s">/api/captcha.png?token=%s</a>
<hr>
<p id="ua" style="font-size:12px;color:#789"></p>
<script>
var i1=document.getElementById('i1'), s1=document.getElementById('s1');
i1.onload=function(){ s1.textContent='加载状态：成功 ('+i1.naturalWidth+'x'+i1.naturalHeight+')'; s1.style.color='#7f7'; };
i1.onerror=function(){ s1.textContent='加载状态：失败'; s1.style.color='#f77'; };
setTimeout(function(){ if(s1.textContent.indexOf('等待')>=0){ s1.textContent='加载状态：超时（10 秒无响应）'; s1.style.color='#fa0'; } }, 10000);
document.getElementById('ua').textContent = 'UA: ' + navigator.userAgent;
</script>
</body></html>""" % (token, code, token, token, token)
            data = html.encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(data)
            return
        if path == "/api/captcha":
            token, code = make_captcha()
            body = json.dumps({"ok": True, "token": token}, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)
            return
        if path == "/api/captcha.png":
            qs = parse_qs(parsed.query)
            token = (qs.get("token") or [""])[0]
            code = None
            with _CAPTCHA_LOCK:
                rec = _CAPTCHA.get(token)
                if rec and rec[1] > time.time():
                    code = rec[0]
            data_png = captcha_png(code) if code else None
            if not data_png:
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(data_png)))
            self.send_header("Cache-Control", "no-store, no-cache, must-revalidate")
            self.end_headers()
            self.wfile.write(data_png)
            return
        if path == "/api/captcha.svg":
            qs = parse_qs(parsed.query)
            token = (qs.get("token") or [""])[0]
            code = None
            with _CAPTCHA_LOCK:
                rec = _CAPTCHA.get(token)
                if rec and rec[1] > time.time():
                    code = rec[0]
            if not code:
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            svg = captcha_svg(code).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "image/svg+xml; charset=utf-8")
            self.send_header("Content-Length", str(len(svg)))
            self.send_header("Cache-Control", "no-store, no-cache, must-revalidate")
            self.end_headers()
            self.wfile.write(svg)
            return
        if path == "/api/access/state":
            _k, win, left = refresh_access_key()
            json_response(self, {"ok": True, "window": win, "expires_in": left})
            return
        if path == "/api/access/status":
            ok = check_access_token(access_token_from_headers(self.headers))
            json_response(self, {"ok": True, "authorized": ok})
            return
        if path == "/api/tool-version":
            # 公开接口：客户端启动时用来检查有没有新版本
            json_response(self, tool_version_info())
            return
        if path == "/api/active":            # 公开只返回数量（谁都能看到“几个人在线”）；带有效访问令牌才给设备明细，
            # 否则等于把别人的 IP 和 UA 挂在公网上。
            authorized = check_access_token(access_token_from_headers(self.headers))
            json_response(self, active_snapshot(include_devices=authorized))
            return
        if needs_access(path) and not check_access_token(access_token_from_headers(self.headers)):
            self._close_if_body_pending()
            json_response(self, {"ok": False, "error": "需要访问密钥", "code": "need_access"}, 401)
            return

        if path == "/" or path == "/index.html":
            # 服务端直接注入验证码 token 与图片，不依赖前端 JS
            cap_token, cap_code = make_captcha()
            try:
                with open(os.path.join(STATIC_DIR, "index.html"), "r", encoding="utf-8") as f:
                    html = f.read()
                html = html.replace("__CAPTCHA_TOKEN__", cap_token)
                html = html.replace("__CAPTCHA_URL__", "%s&t=%d" % (cap_token, int(time.time())))
                qs0 = parse_qs(parsed.query)
                err = (qs0.get("e") or [""])[0]
                err_map = {"captcha": "人机验证未通过，请重新输入图中字符",
                           "key": "访问密钥不正确，请核对管理端显示的当天密钥"}
                html = html.replace("__GATE_ERROR__", err_map.get(err, ""))
            except OSError:
                self.send_error(500)
                return
            data = html.encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store, no-cache, must-revalidate, max-age=0")
            self.end_headers()
            self.wfile.write(data)
            return
        if path == "/favicon.ico":
            self.send_response(204)
            self.end_headers()           # RFC 9110：204 不得携带 Content-Length
            return
        if path == "/admin" or path == "/admin.html":
            self.send_file(os.path.join(STATIC_DIR, "admin.html"))
            return
        if path == "/api/admin/state":
            _k, win, left = refresh_key()
            json_response(self, {"ok": True, "window": win, "expires_in": left})
            return
        if path == "/api/admin/security":
            if not self._admin_authed():
                json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
                return
            ip, chain, _fwd = security.real_ip(self.client_address[0], self.headers)
            on, msg, wl = security.maintenance_state()
            json_response(self, {
                "ok": True,
                "current_ip": ip,
                "ip_chain": chain,
                "maintenance": {"on": on, "message": msg, "whitelist": wl},
                "blacklist": security.blacklist_all(include_expired=True),
                "stats": security.log_stats(),
            })
            return
        if path == "/api/admin/security/logs":
            if not self._admin_authed():
                json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
                return
            qsl = parse_qs(parsed.query)
            try:
                limit = int((qsl.get("limit") or ["100"])[0])
            except ValueError:
                limit = 100
            rows = security.query_logs(
                limit=limit,
                ip=(qsl.get("ip") or [""])[0].strip(),
                status=(qsl.get("status") or [""])[0].strip(),
                blocked_only=(qsl.get("blocked") or [""])[0] == "1",
            )
            json_response(self, {"ok": True, "items": rows, "count": len(rows),
                                 "stats": security.log_stats()})
            return
        if path == "/api/admin/key":
            if not self._admin_authed():
                json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
                return
            _k, win, left = refresh_key()
            ak, awin, aleft = refresh_access_key()
            json_response(self, {
                "ok": True,
                "key": _k, "window": win, "expires_in": left,
                "access_key": ak, "access_window": awin, "access_expires_in": aleft,
            })
            return
        if path == "/api/admin/access-key":
            if not self._admin_authed():
                json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
                return
            json_response(self, {"ok": True, "access_key": get_access_key(), "fixed": True})
            return
        if path == "/api/admin/blacklist":
            if not self._admin_authed():
                json_response(self, {"ok": False, "error": "未登录"}, 401)
                return
            with BLACKLIST_LOCK:
                items = [dict(k=k, **v) for k, v in _BLACKLIST.items()]
            items.sort(key=lambda x: x.get("time", 0), reverse=True)
            json_response(self, {"ok": True, "items": items, "count": len(items)})
            return
        if path == "/api/dl-link":
            # 生成 30 分钟有效的下载直链（需要站内登录；链接本身可脱离 Cookie 使用）
            qs1 = parse_qs(parsed.query)
            want = (qs1.get("name") or [""])[0]
            if not want or "/" in want or "\\" in want:
                json_response(self, {"ok": False, "error": "文件名不合法"}, 400)
                return
            if not safe_record_path(want):
                json_response(self, {"ok": False, "error": "文件不存在或格式不支持"}, 404)
                return
            tok = make_dl_token(want)
            json_response(self, {
                "ok": True,
                "url": "/dl/%s/%s" % (tok, quote(want)),
                "name": want,
                "expires_in": DL_LINK_TTL,
            })
            return
        if path == "/api/zip-entry-link":
            # 压缩包里单个文件的下载直链（30 分钟有效，可脱离 Cookie 用，支持 Range）
            qse = parse_qs(parsed.query)
            zname = (qse.get("name") or [""])[0]
            entry = (qse.get("entry") or [""])[0]
            pid = (qse.get("pid") or [""])[0]
            zfull = safe_zip_path(zname)
            if not zfull or not entry:
                json_response(self, {"ok": False, "error": "参数不全"}, 400)
                return
            try:
                with open_zip(zfull) as _zf:
                    _info = _zf.getinfo(entry)
            except (KeyError, OSError, zipfile.BadZipFile):
                json_response(self, {"ok": False, "error": "压缩包里没有这个文件"}, 404)
                return
            if (_info.flag_bits & 0x1) and not zip_pwd_of(pid, zname):
                json_response(self, {"ok": False, "error": "这个文件是加密的，先在上面输入密码",
                                     "code": "need_password"}, 403)
                return
            tok = make_entry_token(zname, entry)
            url = "/dz/%s?name=%s&entry=%s" % (
                tok, quote(zname, safe=""), quote(entry, safe=""))
            if pid and zip_pwd_of(pid, zname):
                url += "&pid=" + quote(pid, safe="")
            json_response(self, {
                "ok": True,
                "url": url,
                "name": entry.rsplit("/", 1)[-1],
                "size": _info.file_size,
                "expires_in": DL_LINK_TTL,
            })
            return
        if path == "/api/zip-list":
            qsz = parse_qs(parsed.query)
            zname = (qsz.get("name") or [""])[0]
            if os.path.splitext(zname)[1].lower() != ".zip":
                json_response(self, {"ok": False,
                                     "error": "这个格式不能在线预览，下载后本地解压即可（.zip 才能列目录/预览）"}, 400)
                return
            data = zip_entry_list(zname)
            if data is None:
                json_response(self, {"ok": False, "error": "压缩包不存在或已损坏"}, 404)
            else:
                data["ok"] = True
                json_response(self, data)
            return
        if path == "/api/zip-office":
            # 表格 / Word / PPT / CSV：解析成结构化 JSON，前端自己画
            qso = parse_qs(parsed.query)
            zname = (qso.get("name") or [""])[0]
            entry = (qso.get("entry") or [""])[0]
            pid = (qso.get("pid") or [""])[0]
            pwd = zip_pwd_of(pid, zname)
            zfull = safe_zip_path(zname)
            if not zfull or not entry:
                json_response(self, {"ok": False, "error": "参数不全"}, 400)
                return
            try:
                with open_zip(zfull) as zf:
                    info = zf.getinfo(entry)
                    if info.file_size > PREVIEW_MAX_BYTES:
                        json_response(self, {"ok": False, "error": "文件太大，请直接下载"}, 413)
                        return
                    data = office_preview(zf, info, pwd)
            except KeyError:
                json_response(self, {"ok": False, "error": "压缩包里没有这个文件"}, 404)
                return
            except ValueError as exc:
                json_response(self, {"ok": False, "error": str(exc)}, 400)
                return
            except (RuntimeError, NotImplementedError) as exc:
                json_response(self, {"ok": False, "error": "解密失败：%s" % exc}, 400)
                return
            except (OSError, zipfile.BadZipFile):
                json_response(self, {"ok": False, "error": "压缩包读取失败"}, 500)
                return
            data["ok"] = True
            json_response(self, data)
            return
        if path == "/api/zip-media":
            # 预览用的降质文件（视频 480p / 图片缩到 1600 / 音频 96k），走缓存
            qsm = parse_qs(parsed.query)
            zname = (qsm.get("name") or [""])[0]
            entry = (qsm.get("entry") or [""])[0]
            kind = preview_kind(entry)
            if kind not in ("video", "audio", "image"):
                json_response(self, {"ok": False, "error": "这个类型不支持降质预览"}, 400)
                return
            pid = (qsm.get("pid") or [""])[0]
            pwd = zip_pwd_of(pid, zname)
            src_path = None
            try:
                src_path = decrypted_entry_path(zname, entry, pwd)
            except ValueError as exc:
                json_response(self, {"ok": False, "error": str(exc)}, 400)
                return
            except (KeyError, OSError, zipfile.BadZipFile):
                src_path = None
            try:
                fp = build_preview(zname, entry, kind, pwd=pwd, src_path=src_path)
            except Exception as exc:
                json_response(self, {"ok": False, "error": str(exc)}, 500)
                return
            self.send_file(fp)
            return
        if path == "/api/zip-raw":
            # 只给本机 ffmpeg/ffprobe 用的原始条目服务（支持 Range，便于 -ss 快速跳转）。
            # 门禁有两道：本机对端 + 每次启动随机的 INTERNAL_TOKEN（走 frp 隧道时公网用户
            # 的对端也是 127.0.0.1，光靠 IP 判断等于敞开）。
            if self.client_address[0] not in ("127.0.0.1", "::1"):
                self.send_error(403)
                return
            qsr = parse_qs(parsed.query)
            if not hmac.compare_digest((qsr.get("it") or [""])[0], INTERNAL_TOKEN):
                self.send_error(403)
                return
            zname = (qsr.get("name") or [""])[0]
            entry = (qsr.get("entry") or [""])[0]
            zfull = safe_zip_path(zname)
            if not zfull or not entry:
                self.send_error(404)
                return
            zf = None
            try:
                zf = open_zip(zfull)
                info = zf.getinfo(entry)
            except (KeyError, OSError, zipfile.BadZipFile):
                if zf is not None:
                    try:
                        zf.close()      # 404 路径同样要关句柄，别把 fd 漏掉
                    except Exception:
                        pass
                self.send_error(404)
                return
            size = info.file_size
            try:
                start, end, partial = parse_range(self.headers.get("Range", ""), size)
            except _RangeUnsat:
                try:
                    zf.close()
                except Exception:
                    pass
                self.send_response(416)
                self.send_header("Content-Range", "bytes */%d" % size)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            except _RangeInvalid:
                start, end, partial = 0, size - 1, False
            length = max(0, end - start + 1)
            # 先把流打开：加密条目会在这里报错，赶在发响应头之前处理成干净的 403
            try:
                src = zf.open(info) if not (info.flag_bits & 0x1) else _zip_raise_encrypted()
            except (RuntimeError, ValueError):
                try:
                    zf.close()
                except Exception:
                    pass
                self.send_error(403, "Encrypted entry")
                return
            self.send_response(206 if partial else 200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(length))
            self.send_header("Accept-Ranges", "bytes")
            if partial:
                self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, size))
            self.end_headers()
            if self.command == "HEAD":
                try:
                    src.close()
                except Exception:
                    pass
                try:
                    zf.close()
                except Exception:
                    pass
                return
            try:
                if start > 0:
                    src.seek(start)
                remaining = length
                while remaining > 0:
                    chunk = src.read(min(1 << 20, remaining))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    remaining -= len(chunk)
                src.close()
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError):
                pass
            finally:
                try:
                    src.close()
                except Exception:
                    pass
                try:
                    zf.close()
                except Exception:
                    pass
            return
        if path == "/api/zip-duration":
            qsd = parse_qs(parsed.query)
            zname = (qsd.get("name") or [""])[0]
            entry = (qsd.get("entry") or [""])[0]
            pid = (qsd.get("pid") or [""])[0]
            pwd = zip_pwd_of(pid, zname)
            src_path = None
            try:
                src_path = decrypted_entry_path(zname, entry, pwd)
            except Exception:
                src_path = None
            dur = probe_video_duration(zname, entry, self.server.server_address[1], src_path=src_path)
            json_response(self, {"ok": dur > 0, "duration": round(dur, 3)})
            return
        if path == "/api/zip-stream":
            # 边转边播：t>0 时从那一秒开始转（输入侧 seek，走本机 /api/zip-raw 的 Range），
            # 输出 fragmented MP4 直接 chunked 推给浏览器。适合慢隧道从头看到尾。
            qsv = parse_qs(parsed.query)
            zname = (qsv.get("name") or [""])[0]
            entry = (qsv.get("entry") or [""])[0]
            if preview_kind(entry) != "video":
                json_response(self, {"ok": False, "error": "只有视频支持边转边播"}, 400)
                return
            zfull = safe_zip_path(zname)
            if not zfull:
                json_response(self, {"ok": False, "error": "压缩包不存在"}, 404)
                return
            try:
                with open_zip(zfull) as _zf:
                    _zf.getinfo(entry)
            except (KeyError, OSError, zipfile.BadZipFile):
                json_response(self, {"ok": False, "error": "压缩包里的条目不存在"}, 404)
                return
            try:
                start_at = max(0.0, float((qsv.get("t") or ["0"])[0] or 0))
            except ValueError:
                start_at = 0.0
            pid = (qsv.get("pid") or [""])[0]
            pwd = zip_pwd_of(pid, zname)
            dec_path = None
            try:
                with open_zip(zfull) as _zf:
                    if _zf.getinfo(entry).flag_bits & 0x1:
                        if not pwd:
                            json_response(self, {"ok": False, "error": "这个视频在加密包里，先在上面输入密码",
                                                 "code": "need_password"}, 403)
                            return
                        dec_path = decrypted_entry_path(zname, entry, pwd)
            except (KeyError, OSError, zipfile.BadZipFile):
                json_response(self, {"ok": False, "error": "压缩包里的条目不存在"}, 404)
                return
            except ValueError as exc:
                json_response(self, {"ok": False, "error": str(exc)}, 400)
                return
            ff = _ffmpeg_path()
            if self.command == "HEAD":
                # HEAD 不需要真的转码（转了也是扔掉，白烧 CPU）：验证过条目存在后直接给无体的 200
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                return
            if not _FF_SEM.acquire(timeout=10):
                json_response(self, {"ok": False, "error": "并发转码已达上限，请稍后再试"}, 503)
                return
            try:
                tail = [ "-vf", "scale=-2:480,fps=24",
                         "-pix_fmt", "yuv420p",
                         "-profile:v", "main", "-level", "4.0",
                         "-c:v", "libx264", "-preset", "veryfast", "-crf", "34",
                         "-c:a", "aac", "-b:a", "48k", "-ac", "1",
                         "-movflags", "frag_keyframe+empty_moov+default_base_moof",
                         "-f", "mp4", "pipe:1"]
                stop = {"v": False}
                try:
                    if dec_path:
                        # 解密后的本地文件：直接用它当输入，seek 又快又准
                        cmd = [ff, "-hide_banner", "-loglevel", "error"]
                        if start_at > 0:
                            cmd += ["-ss", "%.3f" % start_at]
                        cmd += ["-i", dec_path] + tail
                        proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL,
                                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                                bufsize=0)
                    elif start_at > 0:
                        port = self.server.server_address[1]
                        raw_url = "http://127.0.0.1:%d/api/zip-raw?name=%s&entry=%s&it=%s" % (
                            port, quote(zname, safe=""), quote(entry, safe=""), INTERNAL_TOKEN)
                        cmd = [ff, "-hide_banner", "-loglevel", "error",
                               "-ss", "%.3f" % start_at, "-i", raw_url] + tail
                        proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL,
                                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                                bufsize=0)
                    else:
                        cmd = [ff, "-hide_banner", "-loglevel", "error", "-i", "pipe:0"] + tail
                        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE,
                                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                                bufsize=0)

                        def _feed():
                            try:
                                with open_zip(zfull) as zf2:
                                    with zf2.open(zf2.getinfo(entry)) as src2:
                                        while not stop["v"]:
                                            buf = src2.read(1 << 20)
                                            if not buf:
                                                break
                                            proc.stdin.write(buf)
                            except (BrokenPipeError, OSError):
                                pass
                            finally:
                                try:
                                    proc.stdin.close()
                                except Exception:
                                    pass
                            stop["v"] = True

                        threading.Thread(target=_feed, daemon=True).start()
                except FileNotFoundError:
                    json_response(self, {"ok": False, "error": "服务器没装 ffmpeg，无法转码播放，请直接下载"}, 500)
                    return
                except OSError:
                    json_response(self, {"ok": False, "error": "转码进程启动失败，请直接下载"}, 500)
                    return
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Transfer-Encoding", "chunked")
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                if self.command == "HEAD":
                    return
                try:
                    while True:
                        chunk = proc.stdout.read(65536)
                        if not chunk:
                            break
                        self.wfile.write(b"%X\r\n" % len(chunk) + chunk + b"\r\n")
                        self.wfile.flush()
                    self.wfile.write(b"0\r\n\r\n")
                except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError):
                    pass
                finally:
                    stop["v"] = True
                    try:
                        proc.kill()
                    except Exception:
                        pass
                    try:
                        proc.wait(timeout=5)      # 杀完要收尸，不然僵尸进程会堆着
                    except Exception:
                        pass
                return
            finally:
                _FF_SEM.release()
        if path == "/api/zip-file":
            qsz = parse_qs(parsed.query)
            zname = (qsz.get("name") or [""])[0]
            entry = (qsz.get("entry") or [""])[0]
            pid = (qsz.get("pid") or [""])[0]
            want_html = (qsz.get("as") or [""])[0] == "html"
            pwd = zip_pwd_of(pid, zname)
            zfull = safe_zip_path(zname)
            if not zfull or not entry:
                self.send_error(404)
                return
            zf = None
            try:
                zf = open_zip(zfull)
                info = zf.getinfo(entry)
            except (KeyError, OSError, zipfile.BadZipFile):
                if zf is not None:
                    try:
                        zf.close()
                    except Exception:
                        pass
                self.send_error(404)
                return
            except (ValueError, RuntimeError, NotImplementedError):
                self.send_error(403, "Need password")
                return
            if (info.flag_bits & 0x1) and not pwd:
                try:
                    zf.close()
                except Exception:
                    pass
                json_response(self, {"ok": False, "error": "这个文件是加密的，需要先输入密码",
                                     "code": "need_password"}, 403)
                return
            try:
                _probe = zip_open_member(zf, info, pwd)
                _probe.close()
            except (RuntimeError, NotImplementedError, ValueError) as exc:
                try:
                    zf.close()
                except Exception:
                    pass
                json_response(self, {"ok": False, "error": "解密失败：%s" % exc, "code": "need_password"}, 400)
                return
            if info.flag_bits & 0x1:
                # 加密条目：解密成缓存文件再发，Range 直接走文件，比在 zip 流里 seek 快得多
                try:
                    zf.close()
                except Exception:
                    pass
                try:
                    dec = decrypted_entry_path(zname, entry, pwd)
                except ValueError as exc:
                    json_response(self, {"ok": False, "error": str(exc)}, 400)
                    return
                self.send_file(dec, download_name=entry.rsplit("/", 1)[-1])
                return
            size = info.file_size
            if size > PREVIEW_MAX_BYTES:
                try:
                    zf.close()
                except Exception:
                    pass
                json_response(self, {"ok": False, "error": "这个文件太大，请直接下载"}, 413)
                return
            kind = preview_kind(entry)
            ctype = _PREVIEW_MIME.get(kind)
            if not ctype:
                ext = os.path.splitext(entry)[1].lower()
                ctype = mimetypes.guess_type("x" + ext)[0] or "application/octet-stream"
            # 源站 XSS 防线：HTML / SVG 都是可带脚本的主动内容，直接打开会在站点源下执行；
            # 给响应加 CSP sandbox（直接导航时无脚本、无同源权限；沙箱 iframe 里本就无脚本）。
            sandbox_csp = want_html or ctype.startswith("image/svg+xml")
            if want_html:
                ctype = "text/html; charset=utf-8"
            try:
                start, end, partial = parse_range(self.headers.get("Range", ""), size)
            except _RangeUnsat:
                try:
                    zf.close()
                except Exception:
                    pass
                self.send_response(416)
                self.send_header("Content-Range", "bytes */%d" % size)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            except _RangeInvalid:
                start, end, partial = 0, size - 1, False
            length = max(0, end - start + 1)
            self.send_response(206 if partial else 200)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(length))
            self.send_header("Accept-Ranges", "bytes")
            if partial:
                self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, size))
            if sandbox_csp:
                self.send_header("Content-Security-Policy", "sandbox")
                self.send_header("Content-Disposition", "inline")
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            if self.command == "HEAD":
                try:
                    zf.close()
                except Exception:
                    pass
                return
            try:
                src = zip_open_member(zf, info, pwd)
                if start > 0:
                    src.seek(start)
                remaining = length
                while remaining > 0:
                    chunk = src.read(min(262144, remaining))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    remaining -= len(chunk)
                src.close()
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError,
                    OSError, ValueError, RuntimeError):
                pass
            finally:
                try:
                    zf.close()
                except Exception:
                    pass
            return
        if path == "/api/list":
            items = list_zips()
            json_response(self, {
                "ok": True,
                "items": items,
                "count": len(items),
                "total_size": sum(i["size"] for i in items),
            })
            return
        if path == "/api/info":
            port = self.server.server_address[1]
            urls = ["http://%s:%d" % (ip, port) for ip in get_lan_ips()]
            json_response(self, {
                "ok": True,
                "version": APP_VERSION,
                "hostname": socket.gethostname(),
                "port": port,
                "lan_urls": urls,
                "max_upload": MAX_UPLOAD,
                "count": len(list_zips()),
                "data_dir": ZIP_DIR,
            })
            return
        if path == "/api/upload/status":
            qs = parse_qs(parsed.query)
            token = (qs.get("token") or [""])[0]
            status = get_status(token) if re.match(r"^[A-Za-z0-9_-]{8,64}$", token) else None
            if not status:
                json_response(self, {"ok": False, "error": "任务不存在或已过期"}, 404)
                return
            json_response(self, {"ok": True, **status})
            return
        if path.startswith("/dz/"):
            # 压缩包内单文件下载直链：token 里已经签了「包名 + 条目名 + 过期时间」，
            # 所以不需要 Cookie，也不能被改成别的包/别的文件。
            tok = path[len("/dz/"):]
            qsd2 = parse_qs(parsed.query)
            zname2 = (qsd2.get("name") or [""])[0]
            entry2 = (qsd2.get("entry") or [""])[0]
            if not zname2 or not entry2 or not check_entry_token(tok, zname2, entry2):
                # 状态行只能是 latin-1，中文放这里会断连
                self.send_error(403, "Link expired or invalid")
                return
            pid2 = (qsd2.get("pid") or [""])[0]
            self.stream_zip_entry(zname2, entry2, attachment=True, pwd=zip_pwd_of(pid2, zname2))
            return
        if path.startswith("/dl/"):
            # 带签名的下载直链：给多线程下载器用，不需要 Cookie
            rest = path[len("/dl/"):]
            tok, sep, name = rest.partition("/")
            if not sep or not name:
                self.send_error(404)
                return
            full_dl = safe_record_path(name)
            if not full_dl:
                self.send_error(404)
                return
            if not check_dl_token(tok, name):
                # 注意：状态行只能是 latin-1，中文放这里会抛 UnicodeEncodeError 并直接断连
                self.send_error(403, "Link expired or invalid")
                return
            self.send_file(full_dl, download_name=name)
            return
        if path.startswith("/download/"):
            name = path[len("/download/"):]
            full_dl2 = safe_record_path(name)
            if not full_dl2:
                self.send_error(404)
                return
            self.send_file(full_dl2, download_name=name)
            return
        if path.startswith("/static/"):
            rel = path[len("/static/"):]
            full = os.path.realpath(os.path.join(STATIC_DIR, rel))
            root = os.path.realpath(STATIC_DIR)
            if full != root and not full.startswith(root + os.sep):
                self.send_error(403)
                return
            if not os.path.isfile(full):
                self.send_error(404)
                return
            self.send_file(full)
            return

        self.send_error(404, "Not found")

    def do_HEAD(self):
        self.do_GET()

    # ---------------------------- POST ----------------------------
    def do_POST(self):
        parsed = urlsplit(self.path)
        path = parsed.path
        if self.security_guard(path):
            return
        if reject_if_blacklisted(self, path):
            self._close_if_body_pending()
            return
        touch_active(self)
        if path == "/access-login":
            self.handle_login_form()
            return
        if path == "/api/access/verify":
            self.handle_access_verify()
            return
        if needs_access(path) and not check_access_token(access_token_from_headers(self.headers)):
            self._close_if_body_pending()
            json_response(self, {"ok": False, "error": "需要访问密钥", "code": "need_access"}, 401)
            return
        if path == "/api/upload":
            self.handle_upload()
        elif path == "/api/zip-unlock":
            self.handle_zip_unlock()
        elif path == "/api/delete":
            self.handle_delete()
        elif path == "/api/admin/login":
            self.handle_admin_login()
        elif path == "/api/admin/blacklist/remove":
            self.handle_blacklist_remove()
        elif path == "/api/admin/security/maintenance":
            self.handle_admin_maintenance()
        elif path == "/api/admin/security/blacklist":
            self.handle_admin_blacklist_add()
        elif path == "/api/admin/security/blacklist/remove":
            self.handle_admin_blacklist_remove()
        elif path == "/api/admin/access-key":
            self.handle_set_access_key()
        else:
            self.send_error(404, "Not found")

    def read_json_body(self, limit=1024 * 1024):
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            length = 0
        if length <= 0 or length > limit:
            self.close_connection = True      # 请求体没读掉就回包，必须断连，否则下一条请求会错位
            raise ValueError("请求体无效")
        raw = self.rfile.read(length)
        return json.loads(raw.decode("utf-8"))

    def handle_login_form(self):
        """纯表单登录：验证码 + 访问密钥，不依赖前端 JS"""
        try:
            length = int(self.headers.get("Content-Length", "0") or 0)
        except ValueError:
            length = 0
        raw = self.rfile.read(min(length, 65536)) if length else b""
        if length > 65536:
            self.close_connection = True      # 只读了前 64KB，剩余没消费，直接断连，否则 keep-alive 会错位
        form = parse_qs(raw.decode("utf-8", "replace"))
        token = (form.get("captcha_token") or [""])[0]
        answer = (form.get("captcha_answer") or [""])[0]
        key = (form.get("access_key") or [""])[0].strip()

        if not verify_captcha(token, answer):
            self.redirect_with_error("captcha")
            return
        cur_key, _win, _left = refresh_access_key()
        if not key or not secrets.compare_digest(key, cur_key):
            device_fail(device_id_of(self), client_ip_of(self))
            self.redirect_with_error("key")
            return
        tok = issue_access_token()
        self.send_response(302)
        self.send_header("Location", "/")
        self.send_header("Set-Cookie", "nb_access=%s; Path=/; Max-Age=%d; SameSite=Lax; HttpOnly" % (tok, ACCESS_KEY_TTL))
        self.send_header("Content-Length", "0")
        self.end_headers()

    def redirect_with_error(self, code):
        self.send_response(302)
        self.send_header("Location", "/?e=" + code)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def handle_access_verify(self):
        try:
            data = self.read_json_body()
            key_hash = str(data.get("key_hash", "")).strip().lower()
            window = data.get("window", None)
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        ip = ACCESS_GUARD._ip(self)
        locked = ACCESS_GUARD.locked_for(ip)
        if locked > 0:
            json_response(self, {"ok": False, "error": "尝试次数过多，请 %d 分钟后再试" % max(1, locked // 60),
                                 "code": "locked", "retry_after": locked}, 429)
            return
        cap_token = str(data.get("captcha_token", "")).strip()
        cap_answer = str(data.get("captcha_answer", "")).strip()
        if not verify_captcha(cap_token, cap_answer):
            json_response(self, {"ok": False, "error": "人机验证未通过，请重新输入图片中的字符",
                                 "code": "bad_captcha"}, 400)
            return
        key, cur_win, left = refresh_access_key()
        ok = False
        try:
            win = int(window)
        except (TypeError, ValueError):
            win = -1
        if key_hash and win == cur_win:
            ok = secrets.compare_digest(key_hash, expected_access_hash(key, win))
        if not ok:
            n = ACCESS_GUARD.add_fail(ip)
            blocked = device_fail(device_id_of(self), ip)
            time.sleep(min(2.0, 0.4 * (n + 1)))
            if blocked:
                json_response(self, {"ok": False, "code": "blacklisted",
                                     "error": "此设备因多次异常尝试已被封禁，如需恢复访问请联系管理员"}, 403)
                return
            json_response(self, {"ok": False, "error": "访问密钥错误或已过期", "code": "bad_access"}, 401)
            return
        ACCESS_GUARD.clear(ip)
        device_clear(device_id_of(self), ip)
        token = issue_access_token()
        body = json.dumps({"ok": True, "ttl": ACCESS_KEY_TTL}, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Set-Cookie",
                         "nb_access=%s; Path=/; Max-Age=%d; SameSite=Lax; HttpOnly" % (token, ACCESS_KEY_TTL))
        self.end_headers()
        self.wfile.write(body)

    def handle_blacklist_remove(self):
        auth = self.headers.get("Authorization", "")
        token = auth[7:].strip() if auth.startswith("Bearer ") else ""
        if not check_admin_token(token):
            json_response(self, {"ok": False, "error": "未登录"}, 401)
            return
        try:
            data = self.read_json_body()
            target = str(data.get("device", "")).strip()
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        if not target:
            json_response(self, {"ok": False, "error": "缺少设备标识"}, 400)
            return
        removed = blacklist_remove(target)
        print("  [安全] 管理员解封 %s（移除 %d 条）" % (target, len(removed)))
        json_response(self, {"ok": True, "removed": removed, "count": len(removed)})

    # ---------------------------- 安全与访问控制（管理端） ----------------------------
    def _admin_authed(self):
        auth = self.headers.get("Authorization", "") or ""
        token = auth[7:].strip() if auth.startswith("Bearer ") else ""
        return bool(token) and check_admin_token(token)

    def handle_admin_maintenance(self):
        if not self._admin_authed():
            json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
            return
        try:
            data = self.read_json_body()
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        on = bool(data.get("on"))
        message = data.get("message")
        try:
            if isinstance(data.get("whitelist"), list):
                security.set_whitelist(data["whitelist"])
            security.set_maintenance(on, message)
        except ValueError as exc:
            json_response(self, {"ok": False, "error": str(exc)}, 400)
            return
        on2, msg2, wl2 = security.maintenance_state()
        print("  安全：维护模式 %s%s" % ("开启" if on2 else "关闭",
                                        ("（白名单 %s）" % ", ".join(wl2)) if wl2 else ""))
        json_response(self, {"ok": True, "maintenance": {"on": on2, "message": msg2, "whitelist": wl2}})

    def handle_admin_blacklist_add(self):
        if not self._admin_authed():
            json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
            return
        try:
            data = self.read_json_body()
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        ip = str(data.get("ip", "")).strip()
        reason = str(data.get("reason", "") or "").strip()
        try:
            hours = float(data.get("hours") or 0)
        except (TypeError, ValueError):
            hours = 0
        if not ip:
            json_response(self, {"ok": False, "error": "要填 IP 或网段"}, 400)
            return
        try:
            item = security.blacklist_add(ip, reason, hours)
        except ValueError as exc:
            json_response(self, {"ok": False, "error": str(exc)}, 400)
            return
        print("  安全：拉黑 %s（%s）" % (item["ip"], reason or "无原因"))
        json_response(self, {"ok": True, "item": item,
                             "blacklist": security.blacklist_all(include_expired=True)})

    def handle_admin_blacklist_remove(self):
        if not self._admin_authed():
            json_response(self, {"ok": False, "error": "未登录或登录已过期"}, 401)
            return
        try:
            data = self.read_json_body()
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        ip = str(data.get("ip", "")).strip()
        if not ip:
            json_response(self, {"ok": False, "error": "要填 IP 或网段"}, 400)
            return
        removed = security.blacklist_remove(ip)
        print("  安全：解除封禁 %s（%s）" % (ip, "成功" if removed else "本来就不在名单里"))
        json_response(self, {"ok": True, "removed": removed,
                             "blacklist": security.blacklist_all(include_expired=True)})
    def handle_set_access_key(self):
        """管理端修改访问密钥（6 位数字）。改完旧密钥立即失效。"""
        auth = self.headers.get("Authorization", "")
        token = auth[7:].strip() if auth.startswith("Bearer ") else ""
        if not check_admin_token(token):
            json_response(self, {"ok": False, "error": "未登录"}, 401)
            return
        try:
            data = self.read_json_body()
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        try:
            new_key = set_access_key(data.get("access_key", ""))
        except ValueError as exc:
            json_response(self, {"ok": False, "error": str(exc)}, 400)
            return
        except OSError as exc:
            json_response(self, {"ok": False, "error": "写入 config.json 失败：%s" % exc}, 500)
            return
        print("  [安全] 管理员修改了访问密钥")
        json_response(self, {"ok": True, "access_key": new_key, "fixed": True})

    def handle_admin_login(self):
        try:
            data = self.read_json_body()
            pwd = str(data.get("password", ""))
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        ip = ADMIN_GUARD._ip(self)
        locked = ADMIN_GUARD.locked_for(ip)
        if locked > 0:
            json_response(self, {"ok": False, "error": "尝试次数过多，请 %d 分钟后再试" % max(1, locked // 60),
                                 "code": "locked", "retry_after": locked}, 429)
            return
        if not ADMIN_PASSWORD or not secrets.compare_digest(pwd, ADMIN_PASSWORD):
            ADMIN_GUARD.add_fail(ip)
            device_fail(device_id_of(self), ip)
            time.sleep(0.6)
            json_response(self, {"ok": False, "error": "口令错误"}, 403)
            return
        ADMIN_GUARD.clear(ip)
        token = issue_admin_token()
        json_response(self, {"ok": True, "token": token, "ttl": ADMIN_TOKEN_TTL})

    def handle_zip_unlock(self):
        """输入加密 zip 的密码：验证通过后返回一个 pid，之后的预览/下载都带着它"""
        try:
            data = self.read_json_body()
            zname = str(data.get("name", ""))
            password = str(data.get("password", ""))
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return
        zfull = safe_zip_path(zname)
        if not zfull:
            json_response(self, {"ok": False, "error": "压缩包不存在"}, 404)
            return
        try:
            with open_zip(zfull) as zf:
                infos = [i for i in zf.infolist() if (i.flag_bits & 0x1) and not i.is_dir()]
                if not infos:
                    json_response(self, {"ok": True, "pid": "", "note": "这个包没有加密"})
                    return
                # 拿第一个加密条目试开，能读出字节就算密码对
                info = infos[0]
                raw = password.encode("utf-8")
                with zf.open(info, pwd=raw) as fh:
                    fh.read(1)
        except NotImplementedError as exc:
            json_response(self, {"ok": False, "error": "这个包是 AES 加密的，服务器缺 pyzipper，暂时解不了：%s" % exc}, 400)
            return
        except RuntimeError as exc:
            msg = str(exc)
            low = msg.lower()
            if "password" in low or "bad" in low or "encrypt" in low:
                json_response(self, {"ok": False, "error": "密码不对"}, 403)
            else:
                json_response(self, {"ok": False, "error": "解密失败：%s" % msg}, 400)
            return
        except (KeyError, OSError, zipfile.BadZipFile) as exc:
            json_response(self, {"ok": False, "error": "密码不对或压缩包损坏"}, 403)
            return
        except Exception:
            json_response(self, {"ok": False, "error": "密码不对"}, 403)
            return
        pid = make_zip_pid(zname, password)
        json_response(self, {"ok": True, "pid": pid, "ttl": ZIP_PWD_TTL})
    def handle_delete(self):
        try:
            data = self.read_json_body()
            name = str(data.get("name", ""))
            key_hash = str(data.get("key_hash", "")).strip().lower()
            window = data.get("window", None)
        except (ValueError, json.JSONDecodeError):
            json_response(self, {"ok": False, "error": "请求格式不正确"}, 400)
            return

        # 先验证删除密钥（前端传的是 sha256(key:window)）
        key, cur_window, left = refresh_key()
        ok_key = False
        try:
            win = int(window)
        except (TypeError, ValueError):
            win = -1
        if key_hash and win == cur_window:
            ok_key = secrets.compare_digest(key_hash, expected_key_hash(key, win))
        if not ok_key:
            dip = DELETE_GUARD._ip(self)
            if DELETE_GUARD.locked_for(dip) > 0:
                json_response(self, {"ok": False, "error": "尝试次数过多，请稍后再试", "code": "locked"}, 429)
                return
            DELETE_GUARD.add_fail(dip)
            json_response(self, {
                "ok": False,
                "error": "删除密钥无效或已过期，请向管理员索取当前密钥",
                "code": "bad_key",
                "expires_in": left,
            }, 403)
            return
        DELETE_GUARD.clear(DELETE_GUARD._ip(self))
        full = safe_record_path(name)
        if not name or "/" in name or "\\" in name:
            json_response(self, {"ok": False, "error": "文件名不合法"}, 400)
            return
        if not full:
            json_response(self, {"ok": False, "error": "文件不存在"}, 404)
            return
        with ZIP_LOCK:
            try:
                os.remove(full)
                meta = full + ".meta.json"
                if os.path.isfile(meta):
                    os.remove(meta)
            except OSError as exc:
                json_response(self, {"ok": False, "error": "删除失败：%s" % exc}, 500)
                return
        print("  已删除：%s" % name)
        json_response(self, {"ok": True, "name": name})

    def handle_upload(self):
        started = time.time()
        try:
            length = int(self.headers.get("Content-Length", "-1"))
        except ValueError:
            length = -1
        if length < 0:
            self.close_connection = True       # chunked 上传不支持：请求体没消费，直接断连
            self.send_response(411)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if length > MAX_UPLOAD:
            self.close_connection = True
            json_response(self, {
                "ok": False,
                "error": "文件太大，单次最多 %s" % human_size(MAX_UPLOAD),
            }, 413)
            return
        ctype = self.headers.get("Content-Type", "")
        if "multipart/form-data" not in ctype:
            self.close_connection = True       # 请求体没读就回包 → 断连，避免 keep-alive 错位
            json_response(self, {"ok": False, "error": "必须使用 multipart/form-data 上传"}, 400)
            return

        token = ""
        fields = {}
        file_parts = []
        tmp_zip = None
        try:
            try:
                fields, file_parts = parse_multipart(self.rfile, ctype, length)
            except ValueError as exc:
                self.close_connection = True   # 解析中断：读位不确定，直接断连
                set_status(token or uuid.uuid4().hex, phase="error", percent=0,
                           error="上传数据解析失败：%s" % exc)
                json_response(self, {"ok": False, "error": "上传数据解析失败：%s" % exc}, 400)
                return

            def field(name, default=""):
                vals = fields.get(name)
                if not vals:
                    return default
                return vals[0]

            token = (field("token") or "").strip()
            if not re.match(r"^[A-Za-z0-9_-]{8,64}$", token):
                token = uuid.uuid4().hex
            set_status(token, phase="receiving", percent=-1, started=started, name="")

            requested_name = field("name") or ""
            kind = field("kind") or "files"
            if kind not in ("files", "folder"):
                kind = "files"
            try:
                manifest = json.loads(field("manifest") or "[]")
                if not isinstance(manifest, list):
                    manifest = []
            except json.JSONDecodeError:
                manifest = []
            try:
                dirs_in = json.loads(field("dirs") or "[]")
                if not isinstance(dirs_in, list):
                    dirs_in = []
            except json.JSONDecodeError:
                dirs_in = []

            if not file_parts:
                set_status(token, phase="error", percent=0, error="没有收到文件")
                json_response(self, {"ok": False, "error": "没有收到文件"}, 400)
                return

            # 浏览器给出的相对路径清单（与文件部件顺序一致）
            raw_paths = []
            if len(manifest) == len(file_parts):
                for item in manifest:
                    raw_paths.append(str(item.get("path", "")) if isinstance(item, dict) else "")
            if not raw_paths or not all(raw_paths):
                raw_paths = [
                    (p.get("filename") or "") or ("file_%d" % (i + 1))
                    for i, p in enumerate(file_parts)
                ]

            safe_paths = []
            for raw_path in raw_paths:
                try:
                    safe_paths.append(sanitize_relative_path(raw_path))
                except ValueError as exc:
                    set_status(token, phase="error", percent=0, error=str(exc))
                    json_response(self, {"ok": False, "error": "文件名不合法：%s" % raw_path}, 400)
                    return

            # ── 上传的本身已经是压缩包（.zip/.rar/.7z…）：原样保存，不套第二层 ──
            #   以前「加密的 foo.zip」会被打成 foo.zip.zip，结果既不能预览也不能解密。
            if kind != "folder" and len(file_parts) == 1:
                orig_full = safe_paths[0].split("/")[-1]
                orig_ext = os.path.splitext(orig_full)[1].lower()
                if orig_ext in ARCHIVE_EXTS:
                    stem_only = clean_zip_stem(os.path.splitext(orig_full)[0]) or "archive"
                    set_status(token, phase="packing", percent=-1, name=stem_only)
                    with ZIP_LOCK:
                        final_name, final_path = unique_record_name(stem_only, orig_ext)
                    tmp_raw = os.path.join(TMP_DIR, "build_%s.raw" % uuid.uuid4().hex)
                    written = 0
                    try:
                        part = file_parts[0]
                        with open(part["path"], "rb") as pf, open(tmp_raw, "wb") as out_f:
                            while True:
                                chunk = pf.read(1024 * 1024)
                                if not chunk:
                                    break
                                out_f.write(chunk)
                                written += len(chunk)
                                set_status(token, phase="packing", percent=-1)
                        if written <= 0:
                            set_status(token, phase="error", percent=0, error="文件是空的")
                            json_response(self, {"ok": False, "error": "文件是空的"}, 400)
                            return
                        with ZIP_LOCK:
                            os.replace(tmp_raw, final_path)
                        tmp_raw = None
                    finally:
                        if tmp_raw and os.path.isfile(tmp_raw):
                            try:
                                os.remove(tmp_raw)
                            except OSError:
                                pass
                    meta = {
                        "name": final_name,
                        "kind": "archive" if orig_ext != ".zip" else "files",
                        "file_count": 1,
                        "dir_count": 0,
                        "total_bytes": written,
                        "created": time.time(),
                        "requested_name": stem_only,
                        "saved_as_is": True,
                        "ext": orig_ext,
                    }
                    write_meta(final_name, meta)
                    set_status(token, phase="done", percent=100, name=final_name, size=written)
                    print("  原样保存（不再二次压缩）：%s (%s)" % (final_name, human_size(written)))
                    json_response(self, {"ok": True, "name": final_name, "size": written,
                                         "kind": meta["kind"], "file_count": 1,
                                         "saved_as_is": True})
                    return
            zip_stem = clean_zip_stem(requested_name)
            if not zip_stem:
                zip_stem = clean_zip_stem(os.path.splitext(os.path.basename(safe_paths[0]))[0])
            set_status(token, phase="packing", percent=0, name=zip_stem)
            sizes = []
            for i, part in enumerate(file_parts):
                try:
                    manifest_size = int(manifest[i].get("size", 0)) if len(manifest) == len(file_parts) else 0
                except (ValueError, TypeError, AttributeError):
                    manifest_size = 0
                sizes.append(max(0, manifest_size))
            total_bytes = sum(sizes)

            used = set()
            entries = []  # (arcname, part)
            root_dirs = []

            if kind == "folder":
                roots = {p.split("/", 1)[0] for p in safe_paths}
                single_root = len(roots) == 1

                def map_folder(path):
                    parts = path.split("/")
                    if single_root and len(parts) >= 1:
                        return "/".join([zip_stem] + parts[1:])
                    return "/".join([zip_stem] + parts)

                for path, part in zip(safe_paths, file_parts):
                    arc = map_folder(path)
                    entries.append((unique_path(arc, used), part))
                if single_root:
                    root_dirs.append(zip_stem + "/")
                else:
                    root_dirs.append(zip_stem + "/")
                for d in dirs_in:
                    if not isinstance(d, str):
                        continue
                    try:
                        safe_d = sanitize_relative_path(d)
                    except ValueError:
                        continue
                    root_dirs.append(unique_path(map_folder(safe_d) + "/", used))
            else:
                if len(safe_paths) == 1:
                    original = safe_paths[0].split("/")[-1]
                    ext = os.path.splitext(original)[1]
                    if ext and zip_stem.lower().endswith(ext.lower()):
                        inner = zip_stem
                        zip_stem = zip_stem[: -len(ext)] or zip_stem
                    else:
                        inner = zip_stem + ext
                    entries.append((unique_path(inner, used), file_parts[0]))
                else:
                    for path, part in zip(safe_paths, file_parts):
                        arc = path.split("/")[-1]
                        entries.append((unique_path(arc, used), part))

            zip_stem = clean_zip_stem(zip_stem)
            tmp_zip = os.path.join(TMP_DIR, "build_%s.zip" % uuid.uuid4().hex)

            written = 0
            now_date = time.localtime()[:6]
            with zipfile.ZipFile(tmp_zip, "w", allowZip64=True) as zf:
                for dir_name in root_dirs:
                    dir_name = dir_name.rstrip("/") + "/"
                    zi = zipfile.ZipInfo(dir_name, date_time=now_date)
                    zi.external_attr = (0o40775 << 16) | 0x10
                    zi.compress_type = zipfile.ZIP_STORED
                    zf.writestr(zi, b"")
                for index, (arcname, part) in enumerate(entries):
                    ext = os.path.splitext(arcname)[1].lower()
                    zi = zipfile.ZipInfo(arcname, date_time=now_date)
                    zi.external_attr = (0o100644 << 16)
                    zi.compress_type = zipfile.ZIP_STORED if ext in STORE_EXTS else zipfile.ZIP_DEFLATED
                    with open(part["path"], "rb") as pf:
                        with zf.open(zi, "w", force_zip64=True) as dest:
                            while True:
                                chunk = pf.read(1024 * 1024)
                                if not chunk:
                                    break
                                dest.write(chunk)
                                written += len(chunk)
                                if total_bytes > 0 and index % 3 == 0:
                                    set_status(token, phase="packing",
                                               percent=min(99, int(written * 100 / total_bytes)))
                    if total_bytes <= 0:
                        set_status(token, phase="packing", percent=-1)

            if not os.path.isfile(tmp_zip) or os.path.getsize(tmp_zip) == 0:
                raise OSError("ZIP 文件创建失败")

            with ZIP_LOCK:
                final_name, final_path = unique_zip_name(zip_stem)
                os.replace(tmp_zip, final_path)
                tmp_zip = None
                meta = {
                    "name": final_name,
                    "kind": kind,
                    "file_count": len(entries),
                    "dir_count": len(root_dirs),
                    "total_bytes": total_bytes,
                    "created": time.time(),
                    "requested_name": requested_name,
                }
                write_meta(final_name, meta)

            size = os.path.getsize(final_path)
            set_status(token, phase="done", percent=100, name=final_name, size=size,
                       file_count=len(entries))
            print("  已上传：%s  (%d 个文件, %s, 用时 %.1fs)"
                  % (final_name, len(entries), human_size(size), time.time() - started))
            json_response(self, {
                "ok": True,
                "name": final_name,
                "size": size,
                "file_count": len(entries),
                "kind": kind,
                "elapsed": round(time.time() - started, 1),
            })
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError, OSError):
            set_status(token, phase="error", percent=0, error="连接已断开")
        except Exception as exc:  # noqa: BLE001
            traceback.print_exc()
            set_status(token, phase="error", percent=0, error="服务器处理失败")
            try:
                json_response(self, {"ok": False, "error": "上传失败：服务器内部错误"}, 500)
            except Exception:
                pass
        finally:
            if tmp_zip and os.path.isfile(tmp_zip):
                try:
                    os.remove(tmp_zip)
                except OSError:
                    pass
            for part in file_parts:
                p = part.get("path")
                if p:
                    try:
                        os.remove(p)          # 解析器落盘的临时文件，处理完必删
                    except OSError:
                        pass

    # 兼容 100-continue
    def handle_expect_100(self):
        self.send_response_only(100)
        self.end_headers()
        return True


class Server(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    block_on_close = False
    # 默认 backlog 只有 5：走隧道时多线程下载器会一口气建立十几条连接，
    # 握手排队就会被丢掉，表现为「莫名其妙很慢/失败」。抬高到 128。
    request_queue_size = 128

    def server_bind(self):
        # 接收缓冲加大，减少高延迟链路（隧道）下的拥塞退让
        try:
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024 * 1024)
        except OSError:
            pass
        super().server_bind()

    def handle_error(self, request, client_address):
        """客户端中途断开（取消下载、关页面、网络抖动）不是服务端故障。

        默认实现会打印整段 traceback，公网访问下只要有人中途取消一个大文件，
        stderr 就被刷屏，真正的问题反而被淹没。这类异常直接吞掉。
        """
        exc = sys.exc_info()[1]
        if isinstance(exc, (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError)):
            return
        super().handle_error(request, client_address)


class _TeeStream:
    """把输出同时写到控制台和文件，控制台编码出错也不影响文件。"""

    def __init__(self, stream, path):
        self._stream = stream
        self._file = open(path, "a", encoding="utf-8", buffering=1, errors="replace")

    def write(self, text):
        try:
            self._stream.write(text)
        except Exception:
            pass
        try:
            self._file.write(text)
        except Exception:
            pass
        return len(text)

    def flush(self):
        for f in (self._stream, self._file):
            try:
                f.flush()
            except Exception:
                pass

    def isatty(self):
        try:
            return self._stream.isatty()
        except Exception:
            return False

    def fileno(self):
        return self._stream.fileno()


def setup_file_log():
    """启动时把标准输出/错误同时落盘，BAT 窗口关了也还能看日志。"""
    path = os.path.join(DATA_DIR, "server.out.log")
    try:
        os.makedirs(DATA_DIR, exist_ok=True)
        if os.path.isfile(path) and os.path.getsize(path) > 8 * 1024 * 1024:
            try:
                os.replace(path, path + ".1")
            except OSError:
                pass
        sys.stdout = _TeeStream(sys.stdout, path)
        sys.stderr = _TeeStream(sys.stderr, path)
    except OSError:
        pass


def main():
    setup_file_log()
    import argparse
    parser = argparse.ArgumentParser(description="NB 文件站 - 局域网 ZIP 上传下载")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="监听端口（默认 8000）")
    parser.add_argument("--no-open", action="store_true", help="启动后不自动打开浏览器")
    args = parser.parse_args()

    httpd = None
    port = args.port
    for candidate in range(args.port, args.port + 30):
        try:
            httpd = Server(("0.0.0.0", candidate), Handler)
            port = candidate
            break
        except OSError:
            continue
    if httpd is None:
        print("端口 %d - %d 都被占用，无法启动。" % (args.port, args.port + 29))
        sys.exit(1)

    security.init_db(DATA_DIR)
    threading.Thread(target=key_rotator, daemon=True).start()

    def _security_pruner():
        while True:
            try:
                security.prune_logs(max_rows=20000, days=30)
                prune_decrypted(max_age_hours=24, max_gb=8)
            except Exception:
                pass
            time.sleep(6 * 3600)

    threading.Thread(target=_security_pruner, daemon=True).start()
    load_access_tokens()   # 恢复重启前的登录状态，别让所有人重新输密钥
    key, win, left = refresh_key()
    akey, awin, aleft = refresh_access_key()

    lan_urls = ["http://%s:%d" % (ip, port) for ip in get_lan_ips()]
    local_url = "http://127.0.0.1:%d" % port
    print("")
    print("  ============================================")
    print("   公网文件站 已启动")
    print("  ============================================")
    print("   本机访问 : %s" % local_url)
    for url in lan_urls:
        print("   内网地址 : %s" % url)
    if not lan_urls:
        print("   内网地址 : 未检测到内网 IP")
    print("   管理端   : %s/admin" % local_url)
    # 口令/密钥只在交互式终端上显示：后台运行（重定向到日志文件）时打出来等于把秘密落盘
    try:
        show_secrets = sys.stdout.isatty()
    except Exception:
        show_secrets = False
    if show_secrets:
        print("   管理员口令: %s" % ADMIN_PASSWORD)
        print("   删除密钥 : %s（每 %d 秒自动更换）" % (key, DELETE_KEY_TTL))
        print("   访问密钥 : %s（固定，可在管理端修改）" % akey)
    else:
        print("   管理员口令 / 访问密钥: 见 config.json（非终端运行，不在日志里显示）")
    print("   人机验证 : 已开启（5 位字符，180 秒有效，%s）" % ("PNG 位图" if _HAS_PIL else "SVG 矢量"))
    try:
        sys.stdout.flush()
    except Exception:
        pass
    print("   保存位置 : %s" % ZIP_DIR)
    print("   单次上限 : %s" % human_size(MAX_UPLOAD))
    print("   关闭服务 : 按 Ctrl+C")
    print("")
    if not args.no_open:
        import webbrowser
        threading.Timer(0.8, lambda: webbrowser.open(local_url)).start()

    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        print("\n正在关闭服务…")
    finally:
        httpd.server_close()


if __name__ == "__main__":
    # Windows 控制台兼容 UTF-8，避免中文乱码
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    main()
