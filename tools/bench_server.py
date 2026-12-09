# -*- coding: utf-8 -*-
"""限速测试服务器（FR-QA-01：双限速模型，报告必须标注用的是哪一种）。

两种**独立**模式：
  --limit-mode=global          全局令牌桶：模拟「按 IP / 单出口整体限速」——
                               多线程只能在这个总闸门里抢，开再多连接都不会更快。
  --limit-mode=per-connection  每连接独立限速：模拟「单连接被限速 / 多链路」——
                               这才是做多源/多连接加速对比实验的唯一合法模式。

用法：
  python tools/bench_server.py [port] [total_MBps] [--limit-mode=global|per-connection] [--file=bench.bin]
默认 global。启动行与每个响应的 X-Limit-Mode 头都会标注模式。
"""
import os
import sys
import time
import threading
import random
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler

FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "bench.bin")
SIZE = 64 * 1024 * 1024
CHUNK = 32 * 1024

_lock = threading.Lock()
_bucket = {"t": time.time(), "avail": 0.0}


def take_global(n, total_bps):
    """全局令牌桶：整个服务器每秒最多发 total_bps。"""
    while True:
        with _lock:
            now = time.time()
            _bucket["avail"] += (now - _bucket["t"]) * total_bps
            _bucket["t"] = now
            cap = total_bps * 0.20
            if _bucket["avail"] > cap:
                _bucket["avail"] = cap
            if _bucket["avail"] >= n:
                _bucket["avail"] -= n
                return
            need = n - _bucket["avail"]
        time.sleep(max(0.005, need / total_bps))


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    limit_mode = "global"
    total_bps = 1.5 * 1024 * 1024
    data_file = None   # main() 里设置（不能用 global FILE：模块顶层已引用）

    def log_message(self, *a):
        pass

    def do_GET(self):
        rng = self.headers.get("Range")
        start, end = 0, SIZE - 1
        partial = False
        if rng and rng.startswith("bytes="):
            a, _, b = rng[6:].partition("-")
            start = int(a) if a else 0
            end = int(b) if b else SIZE - 1
            end = min(end, SIZE - 1)
            partial = True
        length = end - start + 1
        self.send_response(206 if partial else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(length))
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("ETag", '"bench-v1"')
        self.send_header("X-Limit-Mode", self.limit_mode)
        if partial:
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, SIZE))
        self.end_headers()

        rate = random.uniform(80 * 1024, 360 * 1024)   # 每条连接自己的速度
        sent = 0
        t0 = time.time()
        with open(self.data_file or FILE, "rb") as f:
            f.seek(start)
            left = length
            while left > 0:
                n = min(CHUNK, left)
                data = f.read(n)
                if not data:
                    break
                if self.limit_mode == "global":
                    take_global(len(data), self.total_bps)   # global：先抢全局配额
                try:
                    self.wfile.write(data)
                except Exception:
                    break
                left -= len(data)
                sent += len(data)
                # 每条连接各自的速度上限（两种模式都保留：
                # global = 全局闸门 + 连接抖动；per-connection = 只有连接级限速）
                target = sent / rate
                delay = target - (time.time() - t0)
                if delay > 0:
                    time.sleep(delay)


def main():
    args = sys.argv[1:]
    port, total_bps, mode, file = 8077, 1.5 * 1024 * 1024, "global", FILE
    pos = []
    for a in args:
        if a.startswith("--limit-mode="):
            v = a.split("=", 1)[1].strip().lower()
            mode = v if v in ("global", "per-connection") else "global"
        elif a.startswith("--file="):
            file = a.split("=", 1)[1]
        else:
            pos.append(a)
    if len(pos) > 0:
        try:
            port = int(pos[0])
        except ValueError:
            pass
    if len(pos) > 1:
        try:
            total_bps = float(pos[1]) * 1024 * 1024
        except ValueError:
            pass

    if not os.path.exists(file) or os.path.getsize(file) != SIZE:
        with open(file, "wb") as f:
            f.write(os.urandom(SIZE))

    H.limit_mode = mode
    H.total_bps = total_bps
    H.data_file = file
    srv = ThreadingHTTPServer(("127.0.0.1", port), H)
    print("bench server :%d  mode=%s  total=%.2f MB/s  file=%s"
          % (port, mode, total_bps / 1048576.0, file))
    srv.serve_forever()


if __name__ == "__main__":
    main()
