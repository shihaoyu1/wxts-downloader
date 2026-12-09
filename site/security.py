# -*- coding: utf-8 -*-
"""公网文件站 · 安全与访问控制

三件事，全都落在一个本地 SQLite（data/security.db）里：

1. 访问日志   access_log   每条请求的 IP / UA / 时间 / 路径 / 状态
2. IP 黑名单  blacklist    可按 IP 或 CIDR 网段封禁，可设置到期时间
3. 系统配置   system_config  维护模式开关、维护提示文案、IP 白名单

设计要点：
- 真实 IP：只有在「直连方是回环/内网」时才相信 X-Forwarded-For / X-Real-IP
  （本站走 SakuraFrp 隧道，frpc 在本机，所以 peer 是 127.0.0.1，XFF 才是真客户端）。
  直连方是公网 IP 时不采信 XFF，防止伪造头绕过黑名单。
  注意：SakuraFrp 是 L4 隧道，frpc 本身不追加任何 HTTP 头 —— 头里的值仍然可能
  是客户端自己带进来的。所以 real_ip() 会额外返回「这个 IP 是否来自头」
  （forwarded），凡是从头里拿到的 IP 一律不享受「本机」特权（见 is_whitelisted）。
  要做到头完全可信，需要在隧道前面再加一层会追加 XFF 的 HTTP 反代，或启用
  proxy protocol —— 应用层只能防「伪造头提权」，防不了「轮换头绕过频控」。
- 维护模式默认始终放行**直连**的 127.0.0.1 / ::1（没有携带任何转发头），避免把自己锁在门外；
  通过头声称为回环/内网的地址不放行。
- 所有读写都过一把锁，SQLite 用 WAL，多个 Handler 线程并发没问题。
"""

import contextlib
import ipaddress
import json
import os
import sqlite3
import threading
import time

_DB = {"path": ""}
_LOCK = threading.RLock()

CONF_DEFAULTS = {
    "maintenance_mode": "0",
    "maintenance_message": "站点正在维护，稍后回来看看。",
    "maintenance_whitelist": json.dumps(["127.0.0.1", "::1"]),
}

_CONF_CACHE = {"data": None, "at": 0.0}
_CONF_TTL = 2.0
_BL_CACHE = {"rows": None, "at": 0.0}
_BL_TTL = 3.0


def init_db(data_dir):
    """建库建表；重复调用是安全的"""
    path = os.path.join(data_dir, "security.db")
    os.makedirs(data_dir, exist_ok=True)
    _DB["path"] = path
    with _db() as c:
        c.executescript(
            """
            CREATE TABLE IF NOT EXISTS access_log (
                id      INTEGER PRIMARY KEY AUTOINCREMENT,
                ts      REAL    NOT NULL,
                ip      TEXT    NOT NULL,
                ua      TEXT,
                method  TEXT,
                path    TEXT,
                status  INTEGER,
                ip_chain TEXT,
                blocked TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_log_ts  ON access_log(ts);
            CREATE INDEX IF NOT EXISTS idx_log_ip  ON access_log(ip);

            CREATE TABLE IF NOT EXISTS blacklist (
                id      INTEGER PRIMARY KEY AUTOINCREMENT,
                ip      TEXT NOT NULL UNIQUE,
                reason  TEXT,
                created REAL NOT NULL,
                expires REAL
            );

            CREATE TABLE IF NOT EXISTS system_config (
                key     TEXT PRIMARY KEY,
                value   TEXT,
                updated REAL
            );
            """
        )
        for k, v in CONF_DEFAULTS.items():
            c.execute(
                "INSERT INTO system_config(key, value, updated) VALUES(?, ?, ?)"
                " ON CONFLICT(key) DO NOTHING",
                (k, v, time.time()),
            )
    _CONF_CACHE["data"] = None
    _BL_CACHE["rows"] = None
    return path


def _connect():
    if not _DB["path"]:
        raise RuntimeError("security db 还没初始化")
    c = sqlite3.connect(_DB["path"], timeout=10, check_same_thread=False)
    c.row_factory = sqlite3.Row
    try:
        c.execute("PRAGMA journal_mode=WAL")
        c.execute("PRAGMA synchronous=NORMAL")
    except sqlite3.DatabaseError:
        pass
    return c


@contextlib.contextmanager
def _db():
    """带关闭的连接：with sqlite3.connect(...) 只负责提交/回滚，不负责 close()，
    连接句柄要等 GC 才释放；这里显式关掉。"""
    c = _connect()
    try:
        with c:
            yield c
    finally:
        c.close()


# ---------------------------------------------------------------- 系统配置
def conf():
    now = time.time()
    with _LOCK:
        if _CONF_CACHE["data"] is None or now - _CONF_CACHE["at"] > _CONF_TTL:
            data = dict(CONF_DEFAULTS)
            try:
                with _db() as c:
                    for row in c.execute("SELECT key, value FROM system_config"):
                        data[row["key"]] = row["value"]
            except sqlite3.DatabaseError:
                pass
            _CONF_CACHE["data"] = data
            _CONF_CACHE["at"] = now
        return dict(_CONF_CACHE["data"])


def set_conf(key, value):
    with _LOCK:
        with _db() as c:
            c.execute(
                "INSERT INTO system_config(key, value, updated) VALUES(?, ?, ?)"
                " ON CONFLICT(key) DO UPDATE SET value=excluded.value, updated=excluded.updated",
                (key, str(value), time.time()),
            )
        _CONF_CACHE["data"] = None
    return conf()


def whitelist():
    raw = conf().get("maintenance_whitelist") or "[]"
    try:
        items = json.loads(raw)
    except ValueError:
        items = []
    return [str(x).strip() for x in items if str(x).strip()]


def set_whitelist(items):
    cleaned = []
    for it in items:
        s = str(it).strip()
        if not s:
            continue
        n = normalize_ip(s)
        if n is None:
            raise ValueError("白名单里有不合法的 IP / 网段：%s" % s)
        if n not in cleaned:
            cleaned.append(n)
    set_conf("maintenance_whitelist", json.dumps(cleaned, ensure_ascii=False))
    return cleaned


def maintenance_state():
    c = conf()
    on = str(c.get("maintenance_mode", "0")).strip().lower() in ("1", "true", "on", "yes")
    return on, str(c.get("maintenance_message") or ""), whitelist()


def set_maintenance(on, message=None):
    set_conf("maintenance_mode", "1" if on else "0")
    if message is not None:
        set_conf("maintenance_message", str(message)[:2000])
    return dict(zip(("mode", "message", "whitelist"), maintenance_state()))


# ---------------------------------------------------------------- IP 工具
def normalize_ip(spec):
    """把 "1.2.3.4" / "1.2.3.0/24" / IPv6 规范化；非法返回 None"""
    s = (spec or "").strip()
    if not s:
        return None
    try:
        if "/" in s:
            return str(ipaddress.ip_network(s, strict=False))
        return str(ipaddress.ip_address(s))
    except ValueError:
        return None


def _obj(s):
    try:
        return ipaddress.ip_address((s or "").strip())
    except ValueError:
        return None


def _is_local_addr(o):
    return o is not None and (o.is_loopback or o.is_private or o.is_link_local)


def real_ip(peer, headers):
    """返回 (真实客户端 IP, 原始链路字符串, 是否来自转发头)

    只有直连方是回环/内网（本站的隧道客户端、或本机 Nginx）时才信 X-Forwarded-For，
    否则以 TCP 对端为准，避免别人伪造 XFF 绕过黑名单。

    forwarded=True 表示 IP 取自请求头 —— L4 隧道（如 SakuraFrp 的 frpc）不会自己
    追加任何头，头里的值可能是客户端伪造的。调用方不得给这种 IP 「本机」特权
    （is_whitelisted 的回环自动放行只在 forwarded=False 时生效）。
    """
    peer_ip = (peer or "").strip()
    xff = (headers.get("X-Forwarded-For", "") or "").strip() if headers else ""
    xri = (headers.get("X-Real-IP", "") or "").strip() if headers else ""
    chain = xff or xri
    if not chain:
        return peer_ip, "", False
    if not _is_local_addr(_obj(peer_ip)):
        return peer_ip, chain, False
    cands = [x.strip() for x in chain.split(",") if x.strip()]
    for cand in cands:                       # 从左往右第一个公网地址就是客户端
        o = _obj(cand)
        if o is not None and not _is_local_addr(o):
            return str(o), chain, True
    for cand in reversed(cands):             # 全是内网就取最右边
        o = _obj(cand)
        if o is not None:
            return str(o), chain, True
    return peer_ip, chain, True


def match_ip(ip, spec):
    """ip 是否命中 spec（单 IP 或 CIDR）"""
    o = _obj(ip)
    if o is None or not spec:
        return False
    try:
        if "/" in spec:
            return o in ipaddress.ip_network(spec, strict=False)
        return str(o) == spec
    except ValueError:
        return False


def _spec_is_local(spec):
    """白名单条目本身是不是内网/回环网段（这类地址可以被转发头伪造声明）"""
    try:
        net = ipaddress.ip_network((spec or "").strip(), strict=False)
    except (ValueError, TypeError):
        return False
    return net.is_loopback or net.is_private or net.is_link_local


def is_whitelisted(ip, items=None, forwarded=False):
    o = _obj(ip)
    if o is None:
        return False
    if o.is_loopback and not forwarded:     # 只有真·直连本机才自动放行（防止把自己锁死）；
        return True                          # 通过转发头声明的回环地址不享受该特权
    for spec in (items if items is not None else whitelist()):
        if forwarded and _spec_is_local(spec):
            continue                          # 头里声明的内网/回环地址同样不可信，白名单里的这类条目对它无效
        if match_ip(ip, spec):
            return True
    return False


# ---------------------------------------------------------------- 黑名单
def _bl_rows():
    now = time.time()
    with _LOCK:
        if _BL_CACHE["rows"] is not None and now - _BL_CACHE["at"] <= _BL_TTL:
            return _BL_CACHE["rows"]
    rows = []
    try:
        with _db() as c:
            for r in c.execute("SELECT ip, reason, created, expires FROM blacklist ORDER BY created DESC"):
                rows.append(dict(r))
    except sqlite3.DatabaseError:
        rows = []
    with _LOCK:
        _BL_CACHE["rows"] = rows
        _BL_CACHE["at"] = now
    return rows


def blacklist_all(include_expired=False):
    now = time.time()
    out = []
    for r in _bl_rows():
        expired = bool(r["expires"]) and r["expires"] < now
        if expired and not include_expired:
            continue
        r2 = dict(r)                        # 返回副本，别改共享缓存里的行对象
        r2["expired"] = expired
        out.append(r2)
    return out


def blacklist_check(ip):
    now = time.time()
    for r in _bl_rows():
        if r["expires"] and r["expires"] < now:
            continue
        if match_ip(ip, r["ip"]):
            return r
    return None


def blacklist_add(spec, reason="", hours=0):
    n = normalize_ip(spec)
    if n is None:
        raise ValueError("IP / 网段格式不正确")
    exp = time.time() + float(hours) * 3600 if hours and float(hours) > 0 else None
    with _LOCK:
        with _db() as c:
            c.execute(
                "INSERT INTO blacklist(ip, reason, created, expires) VALUES(?, ?, ?, ?)"
                " ON CONFLICT(ip) DO UPDATE SET reason=excluded.reason,"
                " created=excluded.created, expires=excluded.expires",
                (n, str(reason)[:300], time.time(), exp),
            )
        _BL_CACHE["rows"] = None
    return {"ip": n, "reason": str(reason)[:300], "expires": exp}


def blacklist_remove(spec):
    n = normalize_ip(spec) or str(spec)
    with _LOCK:
        with _db() as c:
            cur = c.execute("DELETE FROM blacklist WHERE ip = ?", (n,))
            removed = cur.rowcount
        _BL_CACHE["rows"] = None
    return removed > 0


# ---------------------------------------------------------------- 访问日志
def log_access(ip, ua, method, path, status, chain="", blocked=""):
    try:
        with _LOCK:
            with _db() as c:
                c.execute(
                    "INSERT INTO access_log(ts, ip, ua, method, path, status, ip_chain, blocked)"
                    " VALUES(?, ?, ?, ?, ?, ?, ?, ?)",
                    (time.time(), str(ip)[:64], str(ua or "")[:300], str(method or "")[:10],
                     str(path or "")[:500], int(status or 0), str(chain or "")[:300],
                     str(blocked or "")[:20]),
                )
    except (sqlite3.DatabaseError, OSError, ValueError):
        pass


def query_logs(limit=100, ip="", status="", blocked_only=False):
    limit = max(1, min(int(limit or 100), 500))
    sql = "SELECT ts, ip, ua, method, path, status, ip_chain, blocked FROM access_log WHERE 1=1"
    args = []
    if ip:
        esc = str(ip).replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")
        sql += " AND ip LIKE ? ESCAPE '\\'"
        args.append("%" + esc + "%")
    if status:
        try:
            status_i = int(status)
        except (TypeError, ValueError):
            status_i = None                 # 非数字的 status 过滤直接忽略，别 500
        if status_i is not None:
            sql += " AND status = ?"
            args.append(status_i)
    if blocked_only:
        sql += " AND blocked <> ''"
    sql += " ORDER BY id DESC LIMIT ?"
    args.append(limit)
    rows = []
    with _LOCK:
        with _db() as c:
            for r in c.execute(sql, args):
                d = dict(r)
                d["time_str"] = time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(d["ts"]))
                rows.append(d)
    return rows


def log_stats():
    now = time.time()
    day = now - 86400
    out = {"total": 0, "last24h": 0, "blocked": 0, "unique_ips": 0}
    try:
        with _LOCK:
            with _db() as c:
                out["total"] = c.execute("SELECT COUNT(*) FROM access_log").fetchone()[0]
                out["last24h"] = c.execute(
                    "SELECT COUNT(*) FROM access_log WHERE ts >= ?", (day,)).fetchone()[0]
                out["blocked"] = c.execute(
                    "SELECT COUNT(*) FROM access_log WHERE blocked <> ''").fetchone()[0]
                out["unique_ips"] = c.execute(
                    "SELECT COUNT(DISTINCT ip) FROM access_log WHERE ts >= ?", (day,)).fetchone()[0]
    except sqlite3.DatabaseError:
        pass
    return out


def prune_logs(max_rows=20000, days=30):
    """日志别无限长：超过 max_rows 或 older than days 的删掉"""
    removed = 0
    try:
        with _LOCK:
            with _db() as c:
                if days and days > 0:
                    cur = c.execute("DELETE FROM access_log WHERE ts < ?", (time.time() - days * 86400,))
                    removed += cur.rowcount
                keep_from = c.execute(
                    "SELECT ts FROM access_log ORDER BY id DESC LIMIT 1 OFFSET ?",
                    (max(0, int(max_rows) - 1),)).fetchone()
                if keep_from is not None:
                    cur = c.execute("DELETE FROM access_log WHERE ts < ?", (keep_from[0],))
                    removed += cur.rowcount
    except sqlite3.DatabaseError:
        pass
    return removed


# ---------------------------------------------------------------- 维护页
MAINTENANCE_PAGE = """<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>站点维护中 · 妄想天使文件保管所</title>
<style>
  :root{--bg:#140d1e;--card:#221733;--line:rgba(160,120,220,.28);--txt:#f3e6ff;--dim:#a791c8;--pink:#d65cbe;--violet:#7c4cc8}
  *{box-sizing:border-box}
  body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;
    background:radial-gradient(1200px 600px at 50% -10%,#2b1544 0%,var(--bg) 60%);
    color:var(--txt);font:16px/1.8 "Microsoft YaHei UI","PingFang SC",system-ui,sans-serif;padding:24px}
  .card{width:min(560px,100%);padding:34px 30px;border-radius:22px;text-align:center;
    background:linear-gradient(180deg,rgba(38,24,58,.92),rgba(21,14,34,.96));
    border:1px solid var(--line);box-shadow:0 30px 80px -40px rgba(0,0,0,.95)}
  .badge{display:inline-block;font-size:12px;letter-spacing:2px;color:#ffd9f4;
    border:1px solid rgba(214,92,190,.5);border-radius:999px;padding:4px 14px;
    background:linear-gradient(135deg,rgba(124,76,200,.5),rgba(214,92,190,.5))}
  h1{margin:18px 0 10px;font-size:26px;
    background:linear-gradient(90deg,#f0dcff,#d65cbe 50%,#7c4cc8);
    -webkit-background-clip:text;background-clip:text;color:transparent}
  p{margin:0;color:var(--dim);font-size:14.5px;white-space:pre-wrap;word-break:break-word}
  .tip{margin-top:22px;font-size:12px;color:#7c6a96}
</style></head>
<body><div class="card">
  <div class="badge">MAINTENANCE</div>
  <h1>站点正在维护</h1>
  <p>__MESSAGE__</p>
  <div class="tip">HTTP 503 · 稍后刷新即可；管理员 IP 不受影响</div>
</div></body></html>"""


def maintenance_html(message):
    import html as _html
    msg = message or CONF_DEFAULTS["maintenance_message"]
    return MAINTENANCE_PAGE.replace("__MESSAGE__", _html.escape(msg))


DENIED_PAGE = """<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>403 · 访问受限</title>
<style>
  body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;
    background:#140d1e;color:#f3e6ff;font:16px/1.8 "Microsoft YaHei UI",system-ui,sans-serif;padding:24px}
  .card{width:min(520px,100%);padding:30px;border-radius:20px;text-align:center;
    background:linear-gradient(180deg,rgba(38,24,58,.92),rgba(21,14,34,.96));
    border:1px solid rgba(214,92,190,.35)}
  h1{margin:0 0 8px;font-size:24px;color:#ffb4b4}
  p{margin:0;color:#a791c8;font-size:14px}
</style></head>
<body><div class="card"><h1>403 · 访问受限</h1>
<p>__REASON__</p></div></body></html>"""


def denied_html(reason):
    import html as _html
    return DENIED_PAGE.replace("__REASON__", _html.escape(reason or "你的 IP 已被管理员封禁。"))
