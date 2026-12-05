using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;

// 对比：老的「固定 N 段、每段一次请求」 vs 新的「小块队列 + 断点续传」
class Bench
{
    static string url;
    static long total;
    static long got;
    static int threads;
    static long chunkSize;
    static long nextChunk;
    static volatile bool stop;

    static void Main(string[] args)
    {
        url = args[0];
        threads = int.Parse(args[1]);
        string mode = args[2];          // old | new
        int limit = args.Length > 3 ? int.Parse(args[3]) : threads + 16;

        ServicePointManager.DefaultConnectionLimit = Math.Max(64, limit);
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.UseNagleAlgorithm = false;

        total = Probe();
        Console.WriteLine("size=" + total + " threads=" + threads + " mode=" + mode);
        string path = Path.Combine(Path.GetTempPath(), "bench-out.bin");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            fs.SetLength(total);

        StartPolling();
        var sw = Stopwatch.StartNew();
        if (mode == "old") RunOld(path); else RunNew(path);
        sw.Stop();

        double secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        Console.WriteLine(string.Format("{0}: {1:N1}s  {2:N2} MB/s  got={3}",
            mode, secs, total / 1048576.0 / secs, Interlocked.Read(ref got)));
        try { File.Delete(path); } catch { }
    }

    static void StartPolling()
    {
        var t = new Thread(() => { while (!stop) { Thread.Sleep(1000); } });
        t.IsBackground = true;
    }

    // ── 老算法：一次性切成 threads 段，每段一条连接从头下到尾 ──
    static void RunOld(string path)
    {
        Thread[] ts = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            long s = total * i / threads;
            long e = total * (i + 1) / threads - 1;
            ts[i] = new Thread(() => { DownloadRangeOld(path, s, e); });
            ts[i].Start();
        }
        foreach (var t in ts) t.Join();
    }

    static void DownloadRangeOld(string path, long start, long end)
    {
        int attempt = 0;
        while (attempt < 4)
        {
            attempt++;
            try
            {
                var req = Make(url, start, end);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var s = resp.GetResponseStream())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buf = new byte[128 * 1024];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        Interlocked.Add(ref got, n);
                    }
                }
                return;
            }
            catch (Exception)
            {
                if (attempt >= 4) throw;
                Thread.Sleep(500 * attempt);
            }
        }
    }

    // ── 新算法：固定大小小块、共享队列、断点续传 ──
    static void RunNew(string path)
    {
        chunkSize = Math.Max(256 * 1024, Math.Min(8L * 1024 * 1024, total / (threads * 8L)));
        nextChunk = 0;
        Thread[] ts = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            ts[i] = new Thread(() =>
            {
                while (!stop)
                {
                    long idx = Interlocked.Increment(ref nextChunk) - 1;
                    long start = idx * chunkSize;
                    if (start >= total) break;
                    long end = Math.Min(total - 1, start + chunkSize - 1);
                    DownloadChunk(path, start, end);
                }
            });
            ts[i].Start();
        }
        foreach (var t in ts) t.Join();
    }

    static void DownloadChunk(string path, long start, long end)
    {
        long pos = start;
        int attempt = 0;
        while (pos <= end)
        {
            try
            {
                var req = Make(url, pos, end);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var s = resp.GetResponseStream())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 16, FileOptions.RandomAccess))
                {
                    fs.Seek(pos, SeekOrigin.Begin);
                    byte[] buf = new byte[256 * 1024];
                    int n;
                    while (pos <= end && (n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        pos += n;
                        Interlocked.Add(ref got, n);
                    }
                }
            }
            catch (Exception)
            {
                if (++attempt > 6) throw;
                Thread.Sleep(300 * attempt);
            }
        }
    }

    static HttpWebRequest Make(string u, long s, long e)
    {
        var req = (HttpWebRequest)WebRequest.Create(u);
        req.Timeout = 20000;
        req.ReadWriteTimeout = 60000;
        req.KeepAlive = true;
        req.AddRange(s, e);
        try { req.ServicePoint.ConnectionLimit = Math.Max(64, threads + 16); } catch { }
        return req;
    }

    static long Probe()
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Timeout = 10000;
        req.AddRange(0, 0);
        using (var resp = (HttpWebResponse)req.GetResponse())
        {
            string cr = resp.Headers["Content-Range"];
            if (!string.IsNullOrEmpty(cr) && cr.Contains("/"))
                return long.Parse(cr.Substring(cr.LastIndexOf('/') + 1).Trim());
            return resp.ContentLength;
        }
    }
}
