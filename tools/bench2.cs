using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;

// 多源对比：同一个文件放在两个「每个整体限速 1.5MB/s」的镜像上
// 用法: bench2.exe <threads> <url1> <url2或->
class Bench2
{
    static string[] urls;
    static int[] fails;
    static long total, got, chunkSize, nextChunk;
    static int cursor;
    static int threads;

    static void Main(string[] a)
    {
        threads = int.Parse(a[0]);
        string u2 = a.Length > 2 ? a[2] : "-";
        urls = u2 == "-" ? new string[] { a[1] } : new string[] { a[1], u2 };
        fails = new int[urls.Length];

        ServicePointManager.DefaultConnectionLimit = 256;
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.UseNagleAlgorithm = false;

        total = Probe(urls[0]);
        chunkSize = Math.Max(256 * 1024, Math.Min(8L * 1024 * 1024, total / (threads * 8L)));
        Console.WriteLine("sources=" + urls.Length + " size=" + total + " threads=" + threads + " chunk=" + chunkSize);

        string path = Path.Combine(Path.GetTempPath(), "bench2-out.bin");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            fs.SetLength(total);

        var sw = Stopwatch.StartNew();
        var ts = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            ts[i] = new Thread(() =>
            {
                while (true)
                {
                    long idx = Interlocked.Increment(ref nextChunk) - 1;
                    long s = idx * chunkSize;
                    if (s >= total) break;
                    long e = Math.Min(total - 1, s + chunkSize - 1);
                    Chunk(path, s, e);
                }
            });
            ts[i].Start();
        }
        foreach (var t in ts) t.Join();
        sw.Stop();

        double secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        Console.WriteLine(string.Format("{0:N1}s  {1:N2} MB/s", secs, total / 1048576.0 / secs));
        try { File.Delete(path); } catch { }
    }

    static string Pick()
    {
        for (int k = 0; k < urls.Length * 2; k++)
        {
            int i = (int)((uint)Interlocked.Increment(ref cursor) % (uint)urls.Length);
            if (fails[i] < 3) return urls[i];
        }
        for (int i = 0; i < fails.Length; i++) fails[i] = 0;
        return urls[0];
    }

    static void Chunk(string path, long start, long end)
    {
        long pos = start;
        int attempt = 0;
        while (pos <= end)
        {
            string u = Pick();
            int idx = Array.IndexOf(urls, u);
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(u);
                req.Timeout = 20000;
                req.ReadWriteTimeout = 60000;
                req.KeepAlive = true;
                req.AddRange(pos, end);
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
                if (idx >= 0) Interlocked.Increment(ref fails[idx]);
                if (++attempt > 8) throw;
                Thread.Sleep(250);
            }
        }
    }

    static long Probe(string u)
    {
        var req = (HttpWebRequest)WebRequest.Create(u);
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
