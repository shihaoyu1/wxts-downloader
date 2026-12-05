# -*- coding: utf-8 -*-
"""限速测试服务器：单连接随机 80~360KB/s，整个进程每秒只放 TOTAL_BPS（模拟镜像站按 IP 限速）。"""
import os, sys, time, threading, random
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler

FILE = r"E:\公网文件站\data\tmp\bench.bin"
SIZE = 64 * 1024 * 1024
TOTAL_BPS = 1.5 * 1024 * 1024
CHUNK = 32 * 1024
_lock = threading.Lock()
_bucket = {"t": time.time(), "avail": TOTAL_BPS}


def take(n):
    """全局令牌桶：整个服务器每秒最多发 TOTAL_BPS"""
    while True:
        with _lock:
            now = time.time()
            _bucket["avail"] += (now - _bucket["t"]) * TOTAL_BPS
            _bucket["t"] = now
            cap = TOTAL_BPS * 0.20
            if _bucket["avail"] > cap:
                _bucket["avail"] = cap
            if _bucket["avail"] >= n:
                _bucket["avail"] -= n
                return
            need = n - _bucket["avail"]
        time.sleep(max(0.005, need / TOTAL_BPS))


if not os.path.exists(FILE) or os.path.getsize(FILE) != SIZE:
    with open(FILE, "wb") as f:
        f.write(os.urandom(SIZE))


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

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
        if partial:
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, SIZE))
        self.end_headers()

        rate = random.uniform(80 * 1024, 360 * 1024)   # 每条连接自己的速度
        sent = 0
        t0 = time.time()
        with open(FILE, "rb") as f:
            f.seek(start)
            left = length
            while left > 0:
                n = min(CHUNK, left)
                data = f.read(n)
                if not data:
                    break
                take(len(data))          # 先抢全局配额
                try:
                    self.wfile.write(data)
                except Exception:
                    break
                left -= len(data)
                sent += len(data)
                # 再按本条连接的速度走
                target = sent / rate
                delay = target - (time.time() - t0)
                if delay > 0:
                    time.sleep(delay)


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8077
    if len(sys.argv) > 2:
        TOTAL_BPS = float(sys.argv[2])
    srv = ThreadingHTTPServer(("127.0.0.1", port), H)
    print("bench server :%d  total=%.2f MB/s" % (port, TOTAL_BPS / 1048576.0))
    srv.serve_forever()
