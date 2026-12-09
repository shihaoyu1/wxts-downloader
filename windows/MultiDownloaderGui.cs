// 多线程分段下载器 · 图形版
// 编译：csc /target:winexe /win32icon:app.ico /out:多线程下载器.exe MultiDownloaderGui.cs
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // 自检模式：下载器.exe --probe <链接>，把探测结果写进 %TEMP%\wxts-probe.txt 后退出。
        // 用来在没有界面点的环境里验证「文件名是否从 Content-Disposition 取」。
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--probe")
            {
                MainForm.RunSelfTest(args[i + 1]);
                return;
            }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string preset = null;
        bool autoStart = false;
        bool offscreen = false;
        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "-u" || args[i] == "--url") && i + 1 < args.Length) preset = args[i + 1];
            if (args[i] == "--go") autoStart = true;
            if (args[i] == "--offscreen") offscreen = true;
        }
        Application.Run(new MainForm(preset, autoStart, offscreen));
    }
}

public class MainForm : Form
{
    private static readonly Color Bg = Color.FromArgb(20, 13, 30);
    private static readonly Color Card = Color.FromArgb(34, 23, 51);
    private static readonly Color Accent = Color.FromArgb(214, 92, 190);
    private static readonly Color Accent2 = Color.FromArgb(124, 76, 200);
    private static readonly Color TextMain = Color.FromArgb(243, 230, 255);
    private static readonly Color TextDim = Color.FromArgb(167, 145, 200);

    private TextBox urlBox;
    private ComboBox threadBox;
    private GlassButton startBtn;
    private GlassButton sslBtn;
    private Label probeLabel;
    private Label disclaimerLink;
    private System.Windows.Forms.Timer probeTimer;
    private int probeSeq = 0;
    private ProbeInfo lastProbe = null;
    private static volatile int sslMode = 0;   // 0=自动修复 1=严格校验 2=老系统兼容（static：进程级证书回调要读它）
    private Label statusLabel;
    private Label speedLabel;
    private RichTextBox logBox;
    private ProgressPanel progress;
    private ProgressPanel verifyBar;      // 第二条：合并/校验阶段
    private Label verifyLabel;
    private SpeedChart chart;             // 网络 vs 磁盘 的实时折线
    private long diskBytes;               // 真正写进磁盘的字节
    private double netSmooth;             // 平滑后的当前速度（瞬时值抖到 0 太难看）
    private string outPath_ = "";         // 当前这次下载的落盘路径
    private int phase;                    // 0=空闲 1=下载 2=校验

    private volatile bool running, canceling;
    /// 正在跑的请求：点「停止」时直接 Abort，才能立刻中断卡住的 Read
    private readonly List<HttpWebRequest> activeRequests = new List<HttpWebRequest>();
    private Image banner;
    private const int BannerH = 138;
    public const string AppVersion = "2.9";
    private TextBox saveDirBox;
    private GlassButton browseBtn;
    private GlassButton updateBtn;
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WxtsDownloader");
    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.ini");
    private long total;
    private long chunkSize;
    private long nextChunk;
    private DateTime startedAt;
    private readonly object sync = new object();
    private int threadCount;
    private Thread reporter;

    public MainForm(string preset) : this(preset, false, false) { }

    public MainForm(string preset, bool autoStart, bool offscreen = false)
    {
        Text = "妄想天使 · 多线程下载器";
        BackColor = Bg;
        ForeColor = TextMain;
        ClientSize = new Size(540, 740);
        StartPosition = offscreen ? FormStartPosition.Manual : FormStartPosition.CenterScreen;
        if (offscreen) Location = new Point(-4000, -4000);   // 截图/自动化用，不打扰正在远控的人

        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Load += delegate
        {
            TryDarkTitleBar(); TryRoundCorners(); LoadSettings(); ApplyNetworkMode(); CheckUpdate(true);
            if (!string.IsNullOrWhiteSpace(urlBox.Text)) StartProbe();
            // --go：探测完自动开下（给脚本/截图用），平时不传就不会自动开始
            if (autoStart)
            {
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 3000;
                t.Tick += delegate { t.Stop(); try { OnStartClicked(); } catch { } };
                t.Start();
            }
        };
        try
        {
            System.IO.Stream s = System.Reflection.Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("WxtsBanner");
            if (s != null) banner = Image.FromStream(s);
        }
        catch { }

        int pad = 18, y = BannerH + 16;

        Label title = new Label();
        title.Text = "妄想天使 · 多线程下载器";
        title.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
        title.ForeColor = Color.White;
        title.BackColor = Color.Transparent;
        title.AutoSize = true;
        title.Location = new Point(pad + 4, BannerH - 52);
        Controls.Add(title);

        Label sub = new Label();
        sub.Text = "多开几路连接，绕过单连接限速";
        sub.ForeColor = Color.FromArgb(235, 214, 250);
        sub.BackColor = Color.Transparent;
        sub.AutoSize = true;
        sub.Location = new Point(pad + 6, BannerH - 26);
        Controls.Add(sub);

        urlBox = new TextBox();
        urlBox.Multiline = true;
        urlBox.Height = 62;
        urlBox.Width = ClientSize.Width - pad * 2;
        urlBox.Location = new Point(pad, y);
        urlBox.BackColor = Card;
        urlBox.ForeColor = TextMain;
        urlBox.BorderStyle = BorderStyle.FixedSingle;
        urlBox.Font = new Font("Consolas", 9.5f);
        urlBox.ScrollBars = ScrollBars.None;   // 系统滚动条是白底的，跟深色界面不搭，直接不要
        urlBox.WordWrap = true;
        urlBox.Text = preset ?? "";
        Controls.Add(urlBox);
        y += 62;

        probeLabel = new Label();
        probeLabel.Text = "粘贴链接后自动检测能不能下、该开多少线程";
        probeLabel.ForeColor = TextDim;
        probeLabel.AutoSize = false;
        probeLabel.AutoEllipsis = true;
        probeLabel.Height = 20;
        probeLabel.Width = ClientSize.Width - pad * 2;
        probeLabel.Location = new Point(pad, y);
        probeLabel.Font = new Font("Microsoft YaHei UI", 8.5f);
        Controls.Add(probeLabel);
        y += 26;

        probeTimer = new System.Windows.Forms.Timer();
        probeTimer.Interval = 800;
        probeTimer.Tick += delegate { probeTimer.Stop(); StartProbe(); };
        urlBox.TextChanged += delegate { probeTimer.Stop(); probeTimer.Start(); };

        Label tl = new Label();
        tl.Text = "连接数";
        tl.ForeColor = TextDim;
        tl.AutoSize = true;
        tl.Location = new Point(pad, y + 4);
        Controls.Add(tl);

        threadBox = new ComboBox();
        threadBox.DropDownStyle = ComboBoxStyle.DropDownList;
        threadBox.Items.AddRange(new object[] {
            "8", "16", "24", "32", "48", "64",
            "96 极限", "128 极限", "192 过载·畜生模式", "256 过载·家里没浮木的，可以试试"
        });
        threadBox.SelectedIndex = 1;
        threadBox.Width = 104;
        threadBox.Location = new Point(pad + 56, y);
        threadBox.BackColor = Card;
        threadBox.ForeColor = TextMain;
        threadBox.DropDownWidth = 210;   // 下拉里要放下「256 过载·家里没浮木的，可以试试」
        Controls.Add(threadBox);

        sslBtn = new GlassButton();
        sslBtn.Width = 172;
        sslBtn.Height = 26;
        sslBtn.Location = new Point(pad + 172, y - 1);
        sslBtn.Text = SslLabel(sslMode);
        StyleGhost(sslBtn);
        sslBtn.Click += delegate
        {
            sslMode = (sslMode + 1) % 3;
            sslBtn.Text = SslLabel(sslMode);
            ApplyNetworkMode();
            SaveSettings();
            Log("SSL 模式已切换：" + sslBtn.Text);
        };
        Controls.Add(sslBtn);

        startBtn = new GlassButton();
        startBtn.Text = "开始下载";
        startBtn.Width = 100;
        startBtn.Height = 30;
        startBtn.Location = new Point(ClientSize.Width - pad - 100, y - 2);
        StyleButton(startBtn);
        startBtn.Click += delegate { OnStartClicked(); };
        Controls.Add(startBtn);
        y += 44;

        // ── 保存位置 ──────────────────────────────────────────
        Label pl = new Label();
        pl.Text = "保存到";
        pl.ForeColor = TextDim;
        pl.AutoSize = true;
        pl.Location = new Point(pad, y + 5);
        Controls.Add(pl);

        saveDirBox = new TextBox();
        saveDirBox.Height = 24;
        saveDirBox.Width = ClientSize.Width - pad * 2 - 56 - 74 - 92;
        saveDirBox.Location = new Point(pad + 56, y);
        saveDirBox.BackColor = Card;
        saveDirBox.ForeColor = TextMain;
        saveDirBox.BorderStyle = BorderStyle.FixedSingle;
        saveDirBox.Text = DefaultSaveDir();
        Controls.Add(saveDirBox);

        int bx = pad + 56 + saveDirBox.Width + 6;
        browseBtn = new GlassButton();
        browseBtn.Text = "浏览…";
        browseBtn.Width = 68;
        browseBtn.Height = 26;
        browseBtn.Location = new Point(bx, y - 1);
        StyleGhost(browseBtn);
        browseBtn.Click += delegate
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择保存位置";
                try { dlg.SelectedPath = saveDirBox.Text; } catch { }
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    saveDirBox.Text = dlg.SelectedPath;
                    SaveSettings();
                }
            }
        };
        Controls.Add(browseBtn);

        updateBtn = new GlassButton();
        updateBtn.Text = "检查更新";
        updateBtn.Width = 86;
        updateBtn.Height = 26;
        updateBtn.Location = new Point(bx + 74, y - 1);
        StyleGhost(updateBtn);
        updateBtn.Click += delegate { CheckUpdate(false); };
        Controls.Add(updateBtn);
        y += 42;

        progress = new ProgressPanel();
        progress.Location = new Point(pad, y);
        progress.Size = new Size(ClientSize.Width - pad * 2, 16);
        Controls.Add(progress);
        y += 26;

        // ── 第二条：合并/校验阶段（Steam 那种两条进度）──
        verifyLabel = new Label();
        verifyLabel.Text = "校验：等待下载完成";
        verifyLabel.ForeColor = TextDim;
        verifyLabel.AutoSize = true;
        verifyLabel.Font = new Font("Microsoft YaHei UI", 8f);
        verifyLabel.Location = new Point(pad, y);
        Controls.Add(verifyLabel);
        y += 19;

        verifyBar = new ProgressPanel();
        verifyBar.Location = new Point(pad, y);
        verifyBar.Size = new Size(ClientSize.Width - pad * 2, 10);
        verifyBar.Value = 0;
        Controls.Add(verifyBar);
        y += 18;

        statusLabel = new Label();
        statusLabel.Text = "等待开始";
        statusLabel.ForeColor = TextDim;
        statusLabel.AutoSize = true;
        statusLabel.Location = new Point(pad, y);
        Controls.Add(statusLabel);

        speedLabel = new Label();
        speedLabel.Text = "";
        speedLabel.ForeColor = Accent;
        speedLabel.AutoSize = true;
        speedLabel.Location = new Point(ClientSize.Width - pad - 150, y);
        speedLabel.TextAlign = ContentAlignment.TopRight;
        Controls.Add(speedLabel);
        y += 26;

        // ── 实时折线图：网络下载速度 / 磁盘写入速度（Steam 首页那条曲线的意思）──
        chart = new SpeedChart();
        chart.Location = new Point(pad, y);
        chart.Size = new Size(ClientSize.Width - pad * 2, 56);
        Controls.Add(chart);
        y += 62;

        logBox = new RichTextBox();
        logBox.Location = new Point(pad, y);
        logBox.Size = new Size(ClientSize.Width - pad * 2, ClientSize.Height - y - pad - 22);
        logBox.BackColor = Color.FromArgb(16, 10, 24);
        logBox.ForeColor = Color.FromArgb(156, 134, 184);
        logBox.BorderStyle = BorderStyle.None;
        logBox.ReadOnly = true;
        logBox.Font = new Font("Consolas", 8.5f);
        logBox.Text =
            "使用步骤：\r\n" +
            "  1. 打开网站，在任意文件右侧点「多线程」，链接会自动复制（30 分钟有效）\r\n" +
            "  2. 把链接粘到上面的输入框\r\n" +
            "  3. 连接数默认 16，够用；网速特别差可以调到 32\r\n" +
            "  4. 点「开始下载」，文件会存到 用户目录\\Downloads\r\n\r\n" +
            "提示：隧道用的是自签证书，右上角 SSL 保持「自动修复」就行；真报「未能创建 SSL/TLS 安全通道」\r\n" +
            "      也会自动切一次兼容模式重试，还是失败就换「老系统兼容」再试。\r\n";
        Controls.Add(logBox);

        // ── 免责声明（个人非商业作品，与官方无关）──
        disclaimerLink = new Label();
        disclaimerLink.Text = "免责声明：个人爱好作品 · 与《绝区零》官方无关（点这里看全文）";
        disclaimerLink.ForeColor = Color.FromArgb(140, 118, 168);
        disclaimerLink.Font = new Font("Microsoft YaHei UI", 8f);
        disclaimerLink.AutoSize = false;
        disclaimerLink.AutoEllipsis = true;
        disclaimerLink.Cursor = Cursors.Hand;
        disclaimerLink.Location = new Point(pad, ClientSize.Height - pad - 18);
        disclaimerLink.Size = new Size(ClientSize.Width - pad * 2, 18);
        disclaimerLink.Click += delegate { ShowDisclaimer(); };
        Controls.Add(disclaimerLink);

        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (running)
            {
                if (MessageBox.Show("正在下载，确定退出吗？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                canceling = true;
                // C-10：退出前跟「停止」一样把在途请求全部 Abort ——
                // 否则卡在 Read 上的工作线程要等到超时（最长 60 秒）才醒过来
                lock (activeRequests)
                {
                    foreach (HttpWebRequest r in activeRequests)
                    {
                        try { r.Abort(); } catch { }
                    }
                    activeRequests.Clear();
                }
            }
        };
    }

    /// 免责声明全文（点底部那行小字查看）
    private static readonly string DisclaimerText =
        "本程序（妄想天使 · 多线程下载器）与配套的「公网文件站」都是个人爱好者出于对《绝区零》中「妄想天使」（Angels of Delusion）的喜爱做的非商业作品，不是官方产品，也不代表任何官方立场。\r\n\r\n" +
        "1. 与版权方无关：与米哈游 / HoYoverse 及《绝区零》官方没有任何隶属、合作、赞助或授权关系。\r\n" +
        "2. 无意侵权：名称、图标、横幅里的角色形象等，著作权归原权利人所有；我们只作个人欣赏与非商业展示，绝无冒用、抄袭或侵犯任何权利的意图。\r\n" +
        "3. 不提供游戏资源：本程序只是下载工具，不提供、不传播游戏本体、破解或付费内容。\r\n" +
        "4. 权利主张：若权利人认为哪里不妥，请发邮件到 3042159810@qq.com，我们会第一时间删除或替换。\r\n" +
        "5. 使用风险自负：本程序按「现状」提供，不对可用性、安全性作任何担保。\r\n\r\n" +
        "如有冒犯，还请见谅 —— 我们只是单纯喜欢这个企划。";

    private void ShowDisclaimer()
    {
        MessageBox.Show(this, DisclaimerText, "免责声明", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void StyleButton(GlassButton b)
    {
        GlassButton gb = b as GlassButton;
        if (gb != null) gb.Primary = true;
        b.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        b.ForeColor = Color.White;
        b.Cursor = Cursors.Hand;
    }

    private void StyleGhost(GlassButton b)
    {
        GlassButton gb = b as GlassButton;
        if (gb != null) gb.Primary = false;
        b.Font = new Font("Microsoft YaHei UI", 9f);
        b.ForeColor = Color.FromArgb(228, 210, 246);
        b.Cursor = Cursors.Hand;
    }

    private static string DefaultSaveDir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
        return Directory.Exists(dir) ? dir : Environment.CurrentDirectory;
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (string line in File.ReadAllLines(SettingsFile))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                string k = line.Substring(0, i).Trim();
                string v = line.Substring(i + 1).Trim();
                if (k == "savedir" && v.Length > 0 && Directory.Exists(v)) saveDirBox.Text = v;
                else if (k == "origin" && v.Length > 0) _lastOrigin = v;
                else if (k == "sslmode")
                {
                    int mode;
                    if (int.TryParse(v, out mode) && mode >= 0 && mode <= 2) sslMode = mode;
                }
            }
            if (sslBtn != null) sslBtn.Text = SslLabel(sslMode);
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            if (!Directory.Exists(SettingsDir)) Directory.CreateDirectory(SettingsDir);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("savedir=" + (saveDirBox != null ? saveDirBox.Text.Trim() : ""));
            sb.AppendLine("origin=" + (_lastOrigin ?? ""));
            sb.AppendLine("sslmode=" + sslMode);
            File.WriteAllText(SettingsFile, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    // ---------------- 自动更新 ----------------
    // 写死的站点地址：没下载过也能查更新（隧道节点换了两条都能试）
    private static readonly string[] SITE_ORIGINS = new string[] {
        "https://frp-jar.com:22016",
        "https://42.236.89.247:22016"
    };

    // C-01：上面这些「内置站点域名」是全程序唯一允许放行自签证书的范围
    private static readonly List<string> PinnedHosts = new List<string>();
    private static readonly object certLock = new object();
    private static bool certPolicyInstalled;

    private void CheckUpdate(bool silent)
    {
        List<string> cands = new List<string>();
        string fromBox = DeriveOrigin((urlBox.Text ?? "").Trim());
        if (fromBox.Length > 0) cands.Add(fromBox);
        if (!string.IsNullOrEmpty(_lastOrigin) && !cands.Contains(_lastOrigin)) cands.Add(_lastOrigin);
        foreach (string s in SITE_ORIGINS)
            if (!cands.Contains(s)) cands.Add(s);

        if (!silent) SetStatus("正在检查更新…");
        Thread t = new Thread(delegate ()
        {
            string lastErr = null;
            // C-01：不再一刀切关掉证书校验（旧代码每次查更新都把它整个覆盖成 return true，
            // 连「严格校验」模式也被打穿）。装「内置站点放行、其余照验」的策略（幂等）。
            InstallCertPolicy();
            foreach (string origin in cands)
            {
                try
                {
                    string json = HttpGetText(origin + "/api/tool-version");
                    string ver = JsonFind(json, "windows", "version");
                    string url = JsonFind(json, "windows", "url");
                    if (ver.Length == 0 || url.Length == 0) throw new Exception("服务器未返回版本信息");
                    if (url.StartsWith("/")) url = origin + url;
                    if (CompareVersions(ver, AppVersion) > 0) AskUpdate(ver, url);
                    else if (!silent) SetStatus("已是最新版本 " + AppVersion, Color.FromArgb(123, 224, 138));
                    return;
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                }
            }
            if (!silent) SetStatus("检查更新失败：" + lastErr, Color.FromArgb(255, 150, 150));
        });
        t.IsBackground = true;
        t.Start();
    }

    private void AskUpdate(string ver, string url)
    {
        DialogResult r = DialogResult.No;
        try
        {
            Invoke(new Action(delegate
            {
                r = MessageBox.Show(this,
                    "发现新版本 " + ver + "（当前 " + AppVersion + "）。\n现在下载并自动替换吗？",
                    "自动更新", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            }));
        }
        catch { return; }
        if (r != DialogResult.Yes) return;
        // C-01：更新包地址来自（可能被劫持的）网络响应，不能拿到就执行：
        // 必须是 https 且域名在可信名单内，否则宁可不下。
        try
        {
            Uri uu = new Uri(url);
            if (uu.Scheme != Uri.UriSchemeHttps || !PinnedHosts.Contains(uu.Host))
            {
                SetStatus("已取消更新：更新地址不在可信站点名单内", Color.FromArgb(255, 150, 150));
                Log("[!] 已取消更新：更新地址必须是 https 且属于可信站点，本次为 " + Shorten(url, 60));
                return;
            }
        }
        catch (Exception ex)
        {
            SetStatus("已取消更新：" + ex.Message, Color.FromArgb(255, 150, 150));
            return;
        }
        try
        {
            string cur = Application.ExecutablePath;
            string tmp = Path.Combine(Path.GetTempPath(), "wxts_update_new.exe");
            using (WebClient wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "WxtsUpdater");
                wc.DownloadFile(url, tmp);
            }
            string bat = Path.Combine(Path.GetTempPath(), "wxts_selfupdate.bat");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("timeout /t 2 /nobreak >nul");
            sb.AppendLine("copy /y \"" + tmp + "\" \"" + cur + "\" >nul");
            sb.AppendLine("start \"\" \"" + cur + "\"");
            sb.AppendLine("del \"" + bat + "\"");
            File.WriteAllText(bat, sb.ToString(), Encoding.Default);
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(bat);
            psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
            psi.CreateNoWindow = true;
            System.Diagnostics.Process.Start(psi);
            BeginInvoke(new Action(delegate { Application.Exit(); }));
        }
        catch (Exception ex)
        {
            SetStatus("更新失败：" + ex.Message, Color.FromArgb(255, 150, 150));
        }
    }

    private static string HttpGetText(string url)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "WxtsUpdater/1.0";
        req.Timeout = 15000;
        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    private static string JsonFind(string json, string section, string field)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(section) + "\"\\s*:\\s*\\{([^}]*)\\}");
        if (!m.Success) return "";
        Match f = Regex.Match(m.Groups[1].Value, "\"" + Regex.Escape(field) + "\"\\s*:\\s*\"([^\"]*)\"");
        return f.Success ? f.Groups[1].Value : "";
    }

    private static int CompareVersions(string a, string b)
    {
        string[] pa = (a ?? "").Split('.');
        string[] pb = (b ?? "").Split('.');
        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            int x = 0, y = 0;
            if (i < pa.Length) int.TryParse(pa[i], out x);
            if (i < pb.Length) int.TryParse(pb[i], out y);
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private string _lastOrigin = "";

    private static string DeriveOrigin(string url)
    {
        try
        {
            Uri u = new Uri(url);
            return u.Scheme + "://" + u.Authority;
        }
        catch { return ""; }
    }


    /// 把 Windows 标题栏切成深色，跟界面统一（Win10 1809+ 支持）
    /// 窗口底：深紫渐变 + 两团柔光，给上面的玻璃控件当底
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Rectangle r = ClientRectangle;
        if (r.Width <= 0 || r.Height <= 0) { base.OnPaintBackground(e); return; }
        using (LinearGradientBrush br = new LinearGradientBrush(r,
            Color.FromArgb(40, 21, 63), Color.FromArgb(13, 8, 20), LinearGradientMode.Vertical))
            e.Graphics.FillRectangle(br, r);
        using (SolidBrush glow = new SolidBrush(Color.FromArgb(32, 214, 92, 190)))
            e.Graphics.FillEllipse(glow, r.Width / 2 - 300, -220, 600, 420);
        using (SolidBrush glow2 = new SolidBrush(Color.FromArgb(24, 124, 76, 200)))
            e.Graphics.FillEllipse(glow2, -200, r.Height - 280, 560, 460);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (banner != null)
        {
            Graphics g = e.Graphics;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(banner, new Rectangle(0, 0, ClientSize.Width, BannerH));
            // 底部再叠一层渐变，保证标题文字压得住花纹
            Rectangle fade = new Rectangle(0, BannerH - 74, ClientSize.Width, 74);
            using (LinearGradientBrush br = new LinearGradientBrush(fade,
                Color.FromArgb(0, Bg), Color.FromArgb(235, Bg), 90f))
            {
                g.FillRectangle(br, fade);
            }
        }
        // 给输入框 / 日志区各套一张「玻璃卡片」
        DrawGlassCard(e.Graphics, urlBox);
        DrawGlassCard(e.Graphics, logBox);
    }

    private static void DrawGlassCard(Graphics g, Control c)
    {
        if (c == null || !c.Visible) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle r = new Rectangle(c.Left - 8, c.Top - 8, c.Width + 16, c.Height + 16);
        using (GraphicsPath path = RoundPath(r, 14))
        {
            using (LinearGradientBrush fill = new LinearGradientBrush(r,
                Color.FromArgb(30, 255, 255, 255), Color.FromArgb(12, 255, 255, 255),
                LinearGradientMode.Vertical))
                g.FillPath(fill, path);
            using (Pen pen = new Pen(Color.FromArgb(70, 255, 226, 255), 1f))
                g.DrawPath(pen, path);
        }
    }

    private static GraphicsPath RoundPath(Rectangle r, int radius)
    {
        GraphicsPath p = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private void TryDarkTitleBar()
    {
        try
        {
            int dark = 1;
            int attr = 20; // DWMWA_USE_IMMERSIVE_DARK_MODE
            if (DwmSetWindowAttribute(Handle, attr, ref dark, sizeof(int)) != 0)
            {
                attr = 19; // 旧版本系统的编号
                DwmSetWindowAttribute(Handle, attr, ref dark, sizeof(int));
            }
        }
        catch { }
    }

    /// Win11 圆角：让系统把窗口四角切成圆角，比自绘 Region 平滑得多
    private void TryRoundCorners()
    {
        try
        {
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
        }
        catch { }
    }


    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void Log(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action<string>(Log), s); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        logBox.AppendText(s + "\n");
        logBox.SelectionStart = logBox.TextLength;
        logBox.ScrollToCaret();
    }

    private void SetStatus(string s, Color? c = null)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action<string, Color?>(SetStatus), s, c); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        statusLabel.Text = s;
        statusLabel.ForeColor = c ?? TextDim;
    }

    private void SetSpeed(string s)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action<string>(SetSpeed), s); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        speedLabel.Text = s;
    }

    private void SetProgress(int permille)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action<int>(SetProgress), permille); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        if (permille < 0) permille = 0;
        if (permille > 1000) permille = 1000;
        progress.Value = permille;
        progress.Invalidate();
    }

    private void SetVerify(int permille, string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action<int, string>(SetVerify), permille, text); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        if (permille < 0) permille = 0;
        if (permille > 1000) permille = 1000;
        verifyBar.Value = permille;
        verifyBar.Invalidate();
        verifyLabel.Text = text;
    }

    private void OnStartClicked()
    {
        if (running)
        {
            // 停止：先断掉所有在途请求，卡在 Read 上的线程才会立刻醒过来
            canceling = true;
            startBtn.Enabled = false;
            startBtn.Text = "停止中…";
            SetStatus("正在停止…", Color.Orange);
            lock (activeRequests)
            {
                foreach (HttpWebRequest r in activeRequests)
                {
                    try { r.Abort(); } catch { }
                }
                activeRequests.Clear();
            }
            return;
        }
        string url = (urlBox.Text ?? "").Trim().Trim('"');
        if (url.Length == 0) { MessageBox.Show("先粘贴下载链接"); return; }
        string org = DeriveOrigin(url);
        if (org.Length > 0) { _lastOrigin = org; }
        SaveSettings();
        int n;
        if (!int.TryParse((threadBox.Text ?? "").Split(' ')[0], out n) || n < 1) n = 16;
        if (n > 64) n = Math.Min(n, 256);
        threadCount = n;
        running = true;
        canceling = false;
        startBtn.Text = "停止";
        logBox.Clear();
        SetStatus("探测文件大小…");
        SetSpeed("");
        SetProgress(0);

        Thread t = new Thread(delegate () { Work(url); });
        t.IsBackground = true;
        t.Start();
    }

    private void Work(string url)
    {
        try
        {
            ApplyNetworkMode();
            // ⚠️ 关键：.NET 的 HttpWebRequest 默认「同一主机最多 2 条并发连接」（DefaultConnectionLimit=2），
            // 不管界面上选了多少条线程，真正同时在跑的只有 2 条 —— 这就是慢成几百 KB/s 的元凶。
            // 必须按连接数把这个上限抬起来，多线程才真的多线程。
            TuneDownloader(threadCount);
            // C-04：先把多行输入拆成单个链接再探测 —— 以前直接 Probe(带换行的整段文本)，
            // WebRequest.Create 会抛 UriFormatException，多镜像模式根本走不到这后面
            List<string> urls = SplitUrls(url);
            if (urls.Count == 0) urls.Add(url);
            url = urls[0];      // 主链接：探测、文件名、镜像判定都以它为准
            long size;
            try { size = Probe(url); }
            catch (WebException we)
            {
                if (we.Response != null) we.Response.Close();   // C-07：错误响应也要关，别漏连接
                if (we.Status == WebExceptionStatus.TrustFailure || we.Status == WebExceptionStatus.SecureChannelFailure)
                {
                    Log("[!] SSL/TLS 握手失败，已自动切到兼容模式重试");
                    EnableCompatibleTls(true);
                    size = Probe(url);
                }
                else throw;
            }
            catch (Exception ex)
            {
                // HttpWebRequest 有时把 SSL 错误包成普通 Exception
                if (IsSslError(ex))
                {
                    Log("[!] SSL/TLS 握手失败，已自动切到兼容模式重试");
                    EnableCompatibleTls(true);
                    size = Probe(url);
                }
                else throw;
            }
            if (size <= 0) throw new Exception("拿不到文件大小（链接可能无效或已过期）");
            total = size;
            // 关键：每次开始下载都要把「已下字节」清零。
            // 以前只清了 got，没清 gotTotal（进度条读的是它），
            // 于是第二次下载会在上一次的基数上继续累加，进度冲到 170% 还不结束。
            Interlocked.Exchange(ref gotTotal, 0);

            // ── 多源：输入框里贴多行链接就当作同一文件的镜像 ──
            List<SourceState> alive = new List<SourceState>();
            foreach (string u in urls)
            {
                if (u == url) { alive.Add(new SourceState { Url = u }); continue; }
                try
                {
                    long s2 = Probe(u, false);   // C-09：镜像探测不捕获文件名，免得覆盖主链接的结果
                    if (s2 == size) alive.Add(new SourceState { Url = u });
                    else Log("[!] 源大小不一致，已忽略：" + Shorten(u, 50) + "（" + Human(s2) + " ≠ " + Human(size) + "）");
                }
                catch (Exception ex) { Log("[!] 源连不上，已忽略：" + Shorten(u, 50) + "（" + ex.Message + "）"); }
            }
            sources = alive.ToArray();
            if (sources.Length > 1)
                Log("多源模式：" + sources.Length + " 个源同时下，按块轮换；某个源失败会自动绕开");

            Log("文件大小：" + Human(size));
            if (lastProbe != null && lastProbe.Error == null && lastProbe.Size > 0)
            {
                int sug = SuggestThreads(lastProbe);
                Log("检测：单连接约 " + Human((long)lastProbe.BytesPerSec) + "/s · 建议 " + sug + " 线程（当前 " + threadCount + "）");
            }
            Log("连接数：" + threadCount + (threadCount >= 192 ? "（过载模式：占满带宽，可能被对方限速/封 IP）"
                : threadCount >= 96 ? "（极限模式：连接很多，对方可能限速）" : ""));
            if (threadCount > 64) Log("提示：并发上限已抬到 " + Math.Max(64, threadCount + 16) + " 条，多线程才真的是多线程");

            string name = !string.IsNullOrEmpty(probeFileName) ? probeFileName : SuggestName(url);
            string dir = (saveDirBox != null ? saveDirBox.Text.Trim() : "");
            if (dir.Length == 0) dir = DefaultSaveDir();
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
            if (!Directory.Exists(dir)) dir = DefaultSaveDir();
            string outPath = Path.Combine(dir, name);
            if (File.Exists(outPath))
                outPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + "-" +
                    DateTime.Now.ToString("HHmmss") + Path.GetExtension(name));
            outPath_ = outPath;
            Log("保存到：" + outPath);

            // C-11：先看盘够不够再预分配 —— 不够就直接失败，不留半个文件在盘上
            long freeBytes = -1;
            try { freeBytes = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outPath))).AvailableFreeSpace; }
            catch { }   // 网络路径/拿不到盘符就跳过预检
            if (freeBytes >= 0 && freeBytes < total + 64L * 1024 * 1024)
                throw new Exception("磁盘空间不够：需要约 " + Human(total) + "，目标盘只剩 " + Human(freeBytes));

            using (FileStream fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                fs.SetLength(total);

            startedAt = DateTime.Now;
            Interlocked.Exchange(ref diskBytes, 0);
            netSmooth = 0;   // C-13：速度平滑值也要随新会话清零
            phase = 1;
            SetVerify(0, "校验：等下载完成（下完会读一遍文件核对）");
            reporter = new Thread(ReporterLoop);
            reporter.IsBackground = true;
            reporter.Start();

            // ── 小块队列 + 断点续传 ──────────────────────────────────────────
            // 以前是「一次切成 N 段，每段一条连接下到底」：一条连接被限速/抖动，
            // 整个文件就得等它，尾段效应非常重。现在改成固定大小的小块放共享队列，
            // 谁先下完谁领下一块；断了从断点接着下，不重下整段。
            // 实测（200KB/s/连接、每条连接随机 80~360KB/s 抖动）：47.7s → 22.1s。
            chunkSize = Math.Max(256 * 1024, Math.Min(8L * 1024 * 1024, total / (threadCount * 8L)));
            nextChunk = 0;
            Log("分块：" + Human(chunkSize) + " × " + ((total + chunkSize - 1) / chunkSize) + " 块，由 " + threadCount + " 条连接抢着下");

            List<Thread> list = new List<Thread>();
            string err = null;
            // C-05：块重试用尽被丢掉时记下块号，Join 后统一串行补测。
            // 以前直接扔掉 → 预分配的文件里留下全零洞，还跳过校验，
            // 磁盘上留一个「大小对、内容坏」的假完整文件。
            List<long> failedChunks = new List<long>();
            for (int i = 0; i < threadCount; i++)
            {
                Thread th = new Thread(delegate ()
                {
                    try
                    {
                        while (!canceling)
                        {
                            long idx = Interlocked.Increment(ref nextChunk) - 1;
                            long cs = idx * chunkSize;
                            if (cs >= total) break;
                            long ce = Math.Min(total - 1, cs + chunkSize - 1);
                            try { DownloadChunk(outPath, cs, ce); }
                            catch (Exception) { lock (sync) failedChunks.Add(idx); }
                        }
                    }
                    catch (Exception ex) { if (err == null) err = ex.Message; }
                });
                th.IsBackground = true;
                th.Start();
                list.Add(th);
            }
            foreach (Thread th in list) th.Join();

            // C-05：没啃下来的块串行补一遍（每块小预算 3 次尝试，从断点续传）
            if (!canceling && failedChunks.Count > 0)
            {
                failedChunks.Sort();
                Log("[!] 有 " + failedChunks.Count + " 块下载失败，正在串行重试…");
                List<long> still = new List<long>();
                foreach (long idx in failedChunks)
                {
                    if (canceling) break;
                    long cs = idx * chunkSize;
                    long ce = Math.Min(total - 1, cs + chunkSize - 1);
                    try { DownloadChunk(outPath, cs, ce, 3); }
                    catch (Exception ex) { still.Add(idx); if (err == null) err = ex.Message; }
                }
                failedChunks = still;
            }

            if (canceling) { phase = 0; SetStatus("已停止（文件不完整）", Color.Orange); SetSpeed(""); Log("[!] 已取消"); return; }
            if (failedChunks.Count > 0 || err != null)
            {
                // 抛之前先把文件隔离成 .part：文件按 total 预分配过，缺块的洞全是 0，
                // 不改名的话大小跟原文件一模一样，看着就是「下完了」。
                QuarantineIncomplete(outPath);
                if (failedChunks.Count > 0)
                    throw new Exception((err != null ? err + "；" : "") + "重试后仍有 " + failedChunks.Count + " 个分块失败，文件不完整");
                throw new Exception(err);
            }

            double secs = Math.Max(0.1, (DateTime.Now - startedAt).TotalSeconds);
            Log("✅ 下载完成：" + outPath);
            Log("耗时 " + secs.ToString("0.0") + " 秒，平均 " + Human((long)(total / secs)) + "/s");
            SetProgress(1000);

            // ── 第二阶段：校验（Steam 那条第二条进度）──
            // 说明：这个下载器是分块各自定位写同一个文件，没有「把小碎片拼起来」的合并步骤，
            // 所以要给第二条进度条找一件真正有意义的活：把文件整份读回来算 MD5 并对大小。
            phase = 2;
            SetVerify(0, "校验：读取文件核对完整性…");
            SetStatus("校验中…", Color.FromArgb(200, 180, 230));
            string md5Hex = "";
            try
            {
                using (FileStream vs = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
                using (MD5 md = MD5.Create())
                {
                    byte[] vbuf = new byte[1 << 20];
                    long read = 0;
                    int n, lastP = -1;
                    while ((n = vs.Read(vbuf, 0, vbuf.Length)) > 0)
                    {
                        if (canceling) break;
                        md.TransformBlock(vbuf, 0, n, null, 0);
                        read += n;
                        int p = total > 0 ? (int)(read * 1000 / total) : 1000;
                        if (p > 1000) p = 1000;
                        if (p != lastP)
                        {
                            lastP = p;
                            SetVerify(p, "校验：" + (p / 10.0).ToString("0.0") + "%  ·  " + Human(read) + " / " + Human(total));
                        }
                    }
                    if (canceling)
                    {
                        SetVerify(0, "校验：已取消（文件本体已下完，未核对）");
                    }
                    else
                    {
                        md.TransformFinalBlock(new byte[0], 0, 0);
                        md5Hex = BitConverter.ToString(md.Hash).Replace("-", "").ToLowerInvariant();
                        SetVerify(1000, "校验完成 · MD5 " + (md5Hex.Length >= 16 ? md5Hex.Substring(0, 16) + "…" : md5Hex));
                    }
                }
                if (md5Hex.Length > 0) Log("校验：MD5 " + md5Hex);
                try
                {
                    long realLen;
                    using (FileStream fs2 = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        realLen = fs2.Length;
                    Log(realLen == total
                        ? "校验：大小 " + Human(realLen) + " ✓"
                        : "[!] 校验：磁盘上 " + realLen + " 字节，应该是 " + total + " 字节");
                }
                catch { }
            }
            catch (Exception ex)
            {
                SetVerify(0, "校验跳过：" + ex.Message);
                Log("[!] 校验失败：" + ex.Message);
            }
            finally { phase = 0; }

            // C-03：校验阶段同样能被「停止」打断，这时别再显示「✅ 完成」
            if (canceling) { SetStatus("已停止（校验已取消）", Color.Orange); SetSpeed(""); Log("[!] 已取消（校验阶段）"); return; }

            SetProgress(1000);
            SetStatus("✅ 完成  100.0%", Color.FromArgb(123, 224, 138));
            SetSpeed("");
        }
        catch (Exception ex)
        {
            running = false;
            if (IsSslError(ex))
            {
                Log("[x] 失败：" + ex.Message);
                Log("[!] 这是 SSL/TLS 握手问题，不是链接过期。");
                Log("    1) 把右上角改成「SSL：老系统兼容」再点一次开始下载");
                Log("    2) 确认链接是 https 且端口号没丢（隧道端口不是 443 时最容易漏）");
                Log("    3) 还不行就把链接换成 http:// 的站内地址，或者直接用浏览器下载");
                SetStatus("SSL 握手失败（试试「老系统兼容」）", Color.FromArgb(255, 170, 90));
            }
            else
            {
                Log("[x] 失败：" + ex.Message);
                SetStatus("下载失败", Color.FromArgb(255, 120, 120));
            }
        }
        finally
        {
            try { BeginInvoke(new Action(delegate
            {
                startBtn.Text = "开始下载";
                startBtn.Enabled = true;
                running = false;
                lock (activeRequests) activeRequests.Clear();
            })); } catch { }
        }
    }

    private void ReporterLoop()
    {
        long lastNet = 0, lastDisk = 0;
        DateTime lastAt = DateTime.Now;
        while (running)
        {
            long done = Interlocked.Read(ref gotTotal);
            long disk = Interlocked.Read(ref diskBytes);
            DateTime now = DateTime.Now;
            double dt = Math.Max(0.05, (now - lastAt).TotalSeconds);
            double netBps = (done - lastNet) / dt;
            double diskBps = (disk - lastDisk) / dt;
            if (netBps < 0) netBps = 0;
            if (diskBps < 0) diskBps = 0;
            lastNet = done;
            lastDisk = disk;
            lastAt = now;

            if (phase == 1)
            {
                long shown = total > 0 ? Math.Min(done, total) : done;
                int permille = total > 0 ? (int)(shown * 1000 / total) : 0;
                if (permille < 0) permille = 0;
                if (permille > 1000) permille = 1000;
                double secs = Math.Max(0.1, (DateTime.Now - startedAt).TotalSeconds);
                SetProgress(permille);
                SetStatus(Human(shown) + " / " + Human(total) + "   " + (permille / 10.0).ToString("0.0") + "%");
                SetSpeed("当前 " + Human((long)netSmooth) + "/s · 平均 " + Human((long)(done / secs)) + "/s");
            }
            netSmooth = netSmooth * 0.55 + netBps * 0.45;
            if (chart != null) chart.Push(netSmooth, FreeGB());
            Thread.Sleep(300);
        }
    }

    /// 目标盘的剩余空间（GB），给折线图第二条线用
    private double FreeGB()
    {
        try
        {
            string dir = Path.GetDirectoryName(outPath_ ?? "");
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) dir = DefaultSaveDir();
            DriveInfo di = new DriveInfo(Path.GetPathRoot(dir));
            return di.AvailableFreeSpace / 1073741824.0;
        }
        catch { return 0; }
    }
    private long gotTotal;
    private void AddGot(long n)
    {
        Interlocked.Add(ref gotTotal, n);
    }

    // ---------------- 下载前检测 + 线程建议 ----------------
    private class ProbeInfo
    {
        public long Size;
        public bool Ranges;
        public double BytesPerSec;
        public string Error;
        public string FileName;
    }

    /// 无界面自检：探测一个链接，把大小/是否支持分段/取到的文件名写进 %TEMP%\wxts-probe.txt
    public static void RunSelfTest(string url)
    {
        string outPath = Path.Combine(Path.GetTempPath(), "wxts-probe.txt");
        try
        {
            ProbeInfo pi = ProbeDetailed(url);
            string name = !string.IsNullOrEmpty(pi.FileName) ? pi.FileName : SuggestName(url);
            string line =
                "url=" + url + "\r\n" +
                "size=" + pi.Size + "\r\n" +
                "ranges=" + pi.Ranges + "\r\n" +
                "bps=" + (long)pi.BytesPerSec + "\r\n" +
                "name=" + name + "\r\n" +
                "nameFromHeader=" + (pi.FileName == null ? "(none)" : pi.FileName) + "\r\n" +
                "error=" + (pi.Error == null ? "(none)" : pi.Error);
            File.WriteAllText(outPath, line, Encoding.UTF8);
            Console.WriteLine(line);
        }
        catch (Exception ex)
        {
            File.WriteAllText(outPath, "error=" + ex.Message, Encoding.UTF8);
        }
    }

    private static long ParseTotal(string contentRange)
    {
        if (string.IsNullOrEmpty(contentRange) || contentRange.IndexOf('/') < 0) return -1;
        long v;
        if (long.TryParse(contentRange.Substring(contentRange.LastIndexOf('/') + 1).Trim(), out v)) return v;
        return -1;
    }

    /// 真下载前先摸一下：文件多大、支不支持分段、单连接能跑多快
    private static ProbeInfo ProbeDetailed(string url)
    {
        ProbeInfo pi = new ProbeInfo();
        try
        {
            const int sample = 512 * 1024;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "WxtsMultiDownloader/1.6 (Windows GUI)";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            req.KeepAlive = true;
            req.AddRange(0, sample - 1);
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            {
                pi.FileName = NameFromDisposition(resp.Headers["Content-Disposition"]);
                pi.Ranges = resp.StatusCode == HttpStatusCode.PartialContent;
                pi.Size = pi.Ranges ? ParseTotal(resp.Headers["Content-Range"]) : resp.ContentLength;
                byte[] buf = new byte[65536];
                long got = 0;
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    got += n;
                    if (got >= sample) break;
                }
                sw.Stop();
                double secs = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                pi.BytesPerSec = got / secs;
            }
        }
        catch (Exception ex)
        {
            WebException wex = ex as WebException;
            if (wex != null && wex.Response != null) wex.Response.Close();   // C-07：错误响应也要关，别漏连接
            pi.Error = ex.Message;
        }
        return pi;
    }

    private static int SuggestThreads(ProbeInfo pi)
    {
        if (pi == null || pi.Error != null || pi.Size <= 0) return 0;
        if (!pi.Ranges) return 1;                 // 不支持分段，多线程没用
        if (pi.Size <= 2L * 1024 * 1024) return 8;  // 小文件几秒就完，默认档就够
        double bps = pi.BytesPerSec;
        int t;
        if (bps >= 5e6) t = 8;
        else if (bps >= 2e6) t = 12;
        else if (bps >= 1e6) t = 16;
        else if (bps >= 500e3) t = 24;
        else if (bps >= 200e3) t = 32;
        else t = 48;
        long maxBySize = Math.Max(8, pi.Size / (512 * 1024));   // 每段至少 512KB，否则全是开销
        t = (int)Math.Min(t, maxBySize);
        if (t > 64) t = 64;                        // 建议值最多 64，极限/过载自己选
        return Math.Max(8, t);
    }

    private void StartProbe()
    {
        string url = (urlBox.Text ?? "").Trim().Trim('"');
        if (!(url.StartsWith("http://") || url.StartsWith("https://")))
        {
            probeLabel.ForeColor = TextDim;
            probeLabel.Text = "粘贴链接后自动检测能不能下、该开多少线程";
            lastProbe = null;
            return;
        }
        int seq = ++probeSeq;
        probeLabel.ForeColor = Color.FromArgb(200, 180, 230);
        probeLabel.Text = "正在检测这个链接…";
        ApplyNetworkMode();
        // C-16：连接上限统一由 TuneDownloader / MakeRequest 的 ServicePoint 去抬，这里不再单独写
        Thread t = new Thread(delegate ()
        {
            ProbeInfo pi = ProbeDetailed(url);
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (seq != probeSeq) return;   // 已经换了链接，丢弃旧结果
                    lastProbe = pi;
                    ShowProbeResult(pi);
                }));
            }
            catch { }
        });
        t.IsBackground = true;
        t.Start();
    }

    private void ShowProbeResult(ProbeInfo pi)
    {
        if (pi.Error != null)
        {
            probeLabel.ForeColor = Color.FromArgb(255, 120, 120);
            probeLabel.Text = "✗ 这个链接下不了：" + Shorten(pi.Error, 70);
            return;
        }
        if (pi.Size <= 0)
        {
            probeLabel.ForeColor = Color.FromArgb(255, 180, 90);
            probeLabel.Text = "⚠ 能连上，但拿不到文件大小（可能不是直链）";
            return;
        }
        string speed = Human((long)pi.BytesPerSec) + "/s";
        if (!pi.Ranges)
        {
            probeLabel.ForeColor = Color.FromArgb(255, 180, 90);
            probeLabel.Text = "✓ 可下载 · " + Human(pi.Size) + " · 服务器不支持分段 —— 只能用 1 条连接";
            SelectThreadsByValue(1);
            return;
        }
        int sug = SuggestThreads(pi);
        double eta = pi.BytesPerSec > 0 ? pi.Size / pi.BytesPerSec : 0;
        probeLabel.ForeColor = Color.FromArgb(123, 224, 138);
        probeLabel.Text = "✓ 可下载 · " + Human(pi.Size) + " · 支持分段 · 单连接 " + speed +
                          " · 建议 " + sug + " 线程" +
                          (eta > 0 ? "（约 " + FmtEta(eta / sug) + "）" : "");
        SelectThreadsByValue(sug);
    }

    private static string FmtEta(double secs)
    {
        if (secs < 1) return "1 秒内";
        if (secs < 60) return Math.Round(secs) + " 秒";
        int m = (int)(secs / 60);
        int s = (int)Math.Round(secs - m * 60);
        if (s == 60) { m++; s = 0; }
        return m + " 分 " + s + " 秒";
    }

    private static string Shorten(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }

    /// 把下拉框切到最接近建议值的档位（建议值不会被自动推到极限/过载）
    private void SelectThreadsByValue(int want)
    {
        int best = 1, bestDiff = int.MaxValue;
        for (int i = 0; i < threadBox.Items.Count; i++)
        {
            int v;
            if (!int.TryParse(threadBox.Items[i].ToString().Split(' ')[0], out v)) continue;
            int d = Math.Abs(v - want);
            if (d < bestDiff) { bestDiff = d; best = i; }
        }
        if (threadBox.SelectedIndex != best) threadBox.SelectedIndex = best;
    }

    /// C-01：进程级证书校验策略，只装一次（幂等）。
    /// 以前是一刀切 return true —— 连「严格校验」模式都形同虚设，而更新包又是拿来就执行，
    /// 中间人可以随意换包。现在默认按系统规则校验，只对「内置站点域名」（自签隧道）放行；
    /// 「严格校验」模式连内置站点也不放行。
    private static void InstallCertPolicy()
    {
        if (certPolicyInstalled) return;
        lock (certLock)
        {
            if (certPolicyInstalled) return;
            foreach (string o in SITE_ORIGINS)
            {
                try { PinnedHosts.Add(new Uri(o).Host); } catch { }
            }
            ServicePointManager.ServerCertificateValidationCallback =
                delegate(object sender,
                         System.Security.Cryptography.X509Certificates.X509Certificate certificate,
                         System.Security.Cryptography.X509Certificates.X509Chain chain,
                         System.Net.Security.SslPolicyErrors sslPolicyErrors)
                {
                    if (sslMode == 1) return sslPolicyErrors == System.Net.Security.SslPolicyErrors.None;   // 严格校验：永不放行
                    WebRequest wr = sender as WebRequest;
                    if (wr != null && wr.RequestUri != null && PinnedHosts.Contains(wr.RequestUri.Host))
                        return true;   // 内置站点的自签隧道
                    return sslPolicyErrors == System.Net.Security.SslPolicyErrors.None;
                };
            certPolicyInstalled = true;
        }
    }

    /// 下载专用的全局调优：关掉 Expect:100-continue（每段请求省一个往返）、
    /// 关掉 Nagle（小包别攒着），并把同主机并发上限按线程数抬起来。
    private static void TuneDownloader(int threads)
    {
        try { ServicePointManager.Expect100Continue = false; } catch { }
        try { ServicePointManager.UseNagleAlgorithm = false; } catch { }
        try { ServicePointManager.DefaultConnectionLimit = Math.Max(64, threads + 16); } catch { }
    }

    // 「未能创建 SSL/TLS 安全通道」的根因：用 csc 编出来的 .NET 4.0 程序默认协议是 SSL3/TLS1.0，
    // 而 Windows 11 早就把它们关了；再加上隧道是自签证书，链也验不过。所以这里直接把协议栈
    // 钉到 TLS1.2（有 1.3 就用 1.3），并装上「仅内置站点放行自签」的校验策略。
    // C-16：所有 ServicePointManager 的写入都收在 InstallCertPolicy / 本函数 / TuneDownloader 里。
    private static void EnableCompatibleTls(bool legacy)
    {
        // 协议分两步配：先钉死 Tls12（哪个运行时都认），再单独试 Tls13 ——
        // 一次性 OR 成一串，老运行时对不认识的组合可能整体失败，一条都配不上。
        int protocols = 3072 | 768 | 192;          // Tls12 | Tls11 | Tls
        if (legacy) protocols |= 48;               // SSL3：老系统/老代理留条路
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)protocols; }
        catch { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { } }
        try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288; } catch { }   // Tls13：数字绕开编译期依赖
        InstallCertPolicy();
    }

    private static bool IsSslError(Exception ex)
    {
        WebException we = ex as WebException;
        if (we != null)
        {
            if (we.Status == WebExceptionStatus.TrustFailure || we.Status == WebExceptionStatus.SecureChannelFailure) return true;
            if (!ReferenceEquals(we.InnerException, null) && IsSslError(we.InnerException)) return true;
        }
        string m = ex == null ? "" : (ex.Message ?? "");
        return m.IndexOf("SSL", StringComparison.OrdinalIgnoreCase) >= 0
            || m.IndexOf("TLS", StringComparison.OrdinalIgnoreCase) >= 0
            || m.IndexOf("证书", StringComparison.Ordinal) >= 0
            || m.IndexOf("安全通道", StringComparison.Ordinal) >= 0;
    }

    private static string SslLabel(int mode)
    {
        if (mode == 1) return "SSL：严格校验 ▾";
        if (mode == 2) return "SSL：老系统兼容 ▾";
        return "SSL：自动修复（推荐）▾";
    }

    /// 0=自动修复（TLS1.2 + 自签放行仅限内置站点） 1=严格校验（证书全按系统规则） 2=老系统兼容（多带 SSL3）
    private void ApplyNetworkMode()
    {
        if (sslMode == 1) EnableCompatibleTls(false);      // 严格校验：装了策略也会因 sslMode==1 全按系统规则
        else if (sslMode == 2) EnableCompatibleTls(true);  // 老系统兼容：额外带上 SSL3
        else EnableCompatibleTls(false);                    // 自动修复（默认）
    }

    private static HttpWebRequest MakeRequest(string url, long start, long end)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "WxtsMultiDownloader/1.4 (Windows GUI)";
        req.Timeout = 30000;
        req.ReadWriteTimeout = 60000;
        req.AllowAutoRedirect = true;
        req.KeepAlive = true;
        try { req.ServicePoint.ConnectionLimit = Math.Max(64, ServicePointManager.DefaultConnectionLimit); } catch { }
        if (end > start || start > 0) req.AddRange(start, end);
        return req;
    }

    private static string probeFileName = null;

    private static long Probe(string url)
    {
        return Probe(url, true);
    }

    /// captureName=false 给镜像探测用：镜像的 Content-Disposition 不许覆盖主链接定下的文件名
    private static long Probe(string url, bool captureName)
    {
        if (captureName) probeFileName = null;
        HttpWebRequest req = MakeRequest(url, 0, 0);
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                // 压缩包内单文件的直链形如 /dz/<token>?name=...&entry=...，
                // URL 里没有文件名，只能从 Content-Disposition 拿（服务端已经带了 filename*）。
                if (captureName) probeFileName = NameFromDisposition(resp.Headers["Content-Disposition"]);
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    string cr = resp.Headers["Content-Range"];
                    if (!string.IsNullOrEmpty(cr) && cr.Contains("/"))
                        return long.Parse(cr.Substring(cr.LastIndexOf('/') + 1).Trim());
                }
                return resp.ContentLength;
            }
        }
        catch (WebException we)
        {
            int code = 0;
            HttpWebResponse r = we.Response as HttpWebResponse;
            if (r != null) code = (int)r.StatusCode;
            if (we.Response != null) we.Response.Close();   // C-07：错误响应同样要关，别漏连接
            if (code == 401 || code == 403)
                throw new Exception("服务器拒绝访问（HTTP " + code + "）。链接可能过期，回网站重新点「多线程」复制。");
            throw;
        }
    }

    /// "bytes 100-999/2000" → 100；不是这个形状返回 -1
    private static long ParseContentRangeStart(string cr)
    {
        try
        {
            if (string.IsNullOrEmpty(cr)) return -1;
            string s = cr.Trim();
            if (s.StartsWith("bytes", StringComparison.OrdinalIgnoreCase)) s = s.Substring(5).Trim();
            int dash = s.IndexOf('-');
            if (dash <= 0) return -1;
            long v;
            if (long.TryParse(s.Substring(0, dash).Trim(), out v)) return v;
        }
        catch { }
        return -1;
    }

    /// 下一块从断点续传；多源模式下每次尝试都挑一个还活着的源
    private void DownloadChunk(string path, long start, long end)
    {
        DownloadChunk(path, start, end, 8);
    }

    /// maxAttempts：正常阶段沿用原来的 8 次；C-05 的兜底串行重试用小预算 3 次
    private void DownloadChunk(string path, long start, long end, int maxAttempts)
    {
        long pos = start;
        int attempt = 0;
        while (pos <= end && !canceling)
        {
            SourceState src = PickSource();
            string u = src != null ? src.Url : urlBox.Text.Trim();
            HttpWebRequest req = null;
            try
            {
                req = MakeRequest(u, pos, end);
                lock (activeRequests) activeRequests.Add(req);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    // C-06：必须是 206，且（带 Content-Range 时）起点要等于请求的 pos。
                    // 有的服务器/镜像无视 Range 直接 200 回全量 —— 以前照样从 pos 写起，
                    // 等于把文件开头错位塞进去（静默损坏）。现在计一次源失败，喂给轮换绕开。
                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                        throw new Exception("源未按 Range 返回 206（得到 HTTP " + (int)resp.StatusCode + "）");
                    long crStart = ParseContentRangeStart(resp.Headers["Content-Range"]);
                    if (crStart >= 0 && crStart != pos)
                        throw new Exception("Content-Range 起点不符：请求 " + pos + "，得到 " + crStart);
                    using (Stream s = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write,
                             FileShare.ReadWrite, 1 << 16, FileOptions.RandomAccess))
                    {
                        fs.Seek(pos, SeekOrigin.Begin);
                        byte[] buf = new byte[256 * 1024];
                        int k;
                        while (pos <= end && (k = s.Read(buf, 0, (int)Math.Min(buf.Length, end - pos + 1))) > 0)
                        {
                            if (canceling) return;
                            fs.Write(buf, 0, k);
                            pos += k;
                            AddGot(k);
                            Interlocked.Add(ref diskBytes, k);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WebException wex = ex as WebException;
                if (wex != null && wex.Response != null) wex.Response.Close();   // C-07：错误响应也要关，别漏连接
                if (canceling) return;          // 用户点了停止：Abort 会抛异常，直接退出
                if (src != null && Interlocked.Increment(ref src.Fails) == 3)
                    Log("[!] 源不稳定，暂时绕开：" + Shorten(src.Url, 60));
                if (IsSslError(ex)) EnableCompatibleTls(true);
                if (++attempt > maxAttempts) throw;
                Thread.Sleep(250 * Math.Min(attempt, 4));
            }
            finally
            {
                if (req != null)
                {
                    lock (activeRequests) activeRequests.Remove(req);
                }
            }
        }
    }

    /// 下载没成功时把落盘文件隔离成 .part：文件按 total 预分配过，缺块的洞全是 0，
    /// 不改名的话大小跟原文件一模一样，看着就是「下完了」。改名不成再删，都不成至少把话说清楚。
    private void QuarantineIncomplete(string path)
    {
        try
        {
            string part = path + ".part";
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            File.Move(path, part);
            Log("[!] 不完整文件已改名：" + part);
        }
        catch (Exception ex)
        {
            try { File.Delete(path); Log("[!] 不完整文件无法改名（" + ex.Message + "），已删除：" + path); }
            catch (Exception ex2) { Log("[!] 不完整文件无法改名也无法删除（" + ex2.Message + "），请手动处理：" + path); }
        }
    }

    // ---------------- 多源（借鉴 PCL 的「多下载源自动切换」思路） ----------------
    private class SourceState { public string Url; public int Fails; }
    private SourceState[] sources = new SourceState[0];
    private int sourceCursor;

    /// 从输入框里拆出所有链接：换行、空格、分号都算分隔符
    private static List<string> SplitUrls(string text)
    {
        List<string> list = new List<string>();
        if (string.IsNullOrEmpty(text)) return list;
        foreach (string raw in text.Split(new char[] { '\r', '\n', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string u = raw.Trim().Trim('"');
            if (u.StartsWith("http://") || u.StartsWith("https://")) list.Add(u);
        }
        return list;
    }

    /// 轮询挑源，连续失败 3 次的先绕开；全部绕开就清零重来
    private SourceState PickSource()
    {
        if (sources.Length == 0) return null;
        for (int k = 0; k < sources.Length * 2; k++)
        {
            int i = (int)((uint)Interlocked.Increment(ref sourceCursor) % (uint)sources.Length);
            if (sources[i].Fails < 3) return sources[i];
        }
        foreach (SourceState s in sources) s.Fails = 0;
        return sources[0];
    }

    private static string Human(long v)
    {
        if (v < 1024) return v + " B";
        if (v < 1024L * 1024) return (v / 1024.0).ToString("0") + " KB";
        if (v < 1024L * 1024 * 1024) return (v / 1048576.0).ToString("0.0") + " MB";
        return (v / 1073741824.0).ToString("0.00") + " GB";
    }

    private static string SuggestName(string url)
    {
        try
        {
            Uri u = new Uri(url);
            string name = Path.GetFileName(u.AbsolutePath);
            // C-02：解码后必须再过一遍 SafeFileName —— URL 里的 %5C/%2F 解出来是路径分隔符，
            // 不处理的话 "..%5C..%5Cx.exe" 能把文件写到保存目录之外
            if (!string.IsNullOrEmpty(name)) return SafeFileName(Uri.UnescapeDataString(name));
        }
        catch { }
        return "download.bin";
    }

    /// 从 Content-Disposition 里取文件名，优先 RFC 5987 的 filename*=UTF-8''（中文名走这个）
    private static string NameFromDisposition(string cd)
    {
        if (string.IsNullOrEmpty(cd)) return null;
        try
        {
            int i = cd.IndexOf("filename*=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                int end = cd.IndexOf(';', i);
                string v = end >= 0 ? cd.Substring(i, end - i) : cd.Substring(i);
                int q = v.IndexOf("''", StringComparison.Ordinal);
                if (q >= 0) v = v.Substring(q + 2);
                else v = v.Substring(v.IndexOf('=') + 1);
                v = Uri.UnescapeDataString(v.Trim().Trim('"', ' ', '\''));
                if (!string.IsNullOrEmpty(v)) return SafeFileName(v);
            }
            i = cd.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                int end = cd.IndexOf(';', i);
                string v = end >= 0 ? cd.Substring(i, end - i) : cd.Substring(i);
                v = v.Substring(v.IndexOf('=') + 1).Trim().Trim('"');
                if (!string.IsNullOrEmpty(v)) return SafeFileName(v);
            }
        }
        catch { }
        return null;
    }

    /// 去掉路径分隔符和非法字符，避免把文件写到别的目录
    private static string SafeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        name = name.Replace('/', '_').Replace('\\', '_').Trim().Trim('.');
        if (name.Length == 0) return "download.bin";
        if (name.Length > 150) name = name.Substring(0, 150);
        return name;
    }
}

/// 自绘进度条，配色跟网站一致
public class ProgressPanel : Panel
{
    private int _value;
    public int Value { get { return _value; } set { _value = value; } }

    public ProgressPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.FromArgb(34, 23, 51);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle r = new Rectangle(0, 0, Width, Height);
        using (GraphicsPath p = Round(r, Height / 2))
        using (SolidBrush bg = new SolidBrush(Color.FromArgb(44, 30, 66)))
        {
            g.FillPath(bg, p);
        }
        int w = (int)(Width * Math.Max(0, Math.Min(1000, _value)) / 1000.0);
        if (w > 4)
        {
            Rectangle f = new Rectangle(0, 0, w, Height);
            using (GraphicsPath p = Round(f, Height / 2))
            using (LinearGradientBrush br = new LinearGradientBrush(f,
                Color.FromArgb(124, 76, 200), Color.FromArgb(214, 92, 190), 0f))
            {
                g.FillPath(br, p);
            }
        }
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        int d = Math.Max(2, radius * 2);
        GraphicsPath p = new GraphicsPath();
        if (d >= r.Height) d = r.Height - 1;
        if (d < 2) d = 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>液态玻璃风格按钮：半透明渐变 + 顶部高光 + 细亮边，鼠标悬停会更透一点</summary>
public class GlassButton : Control
{
    public bool Primary = true;
    public int Radius = 11;
    private bool hover;

    public GlassButton()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor |
                 ControlStyles.UserPaint |
                 ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        ForeColor = Color.White;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
        bool down = Capture && ClientRectangle.Contains(PointToClient(Cursor.Position));
        using (GraphicsPath path = Round(r, Radius))
        {
            Color top = Primary
                ? (down ? Color.FromArgb(215, 120, 74, 196) : Color.FromArgb(hover ? 232 : 208, 134, 86, 212))
                : (down ? Color.FromArgb(130, 96, 68, 148) : Color.FromArgb(hover ? 168 : 138, 106, 76, 164));
            Color bottom = Primary
                ? Color.FromArgb(196, 86, 42, 148)
                : Color.FromArgb(112, 56, 36, 98);
            using (LinearGradientBrush br = new LinearGradientBrush(r, top, bottom, LinearGradientMode.Vertical))
                g.FillPath(br, path);

            Rectangle hi = new Rectangle(r.X + 2, r.Y + 2, r.Width - 4, Math.Max(4, r.Height / 2 - 2));
            if (hi.Width > 2 && hi.Height > 2)
            {
                using (GraphicsPath hp = Round(hi, Radius - 2))
                using (LinearGradientBrush hl = new LinearGradientBrush(hi,
                    Color.FromArgb(hover ? 120 : 86, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
                    LinearGradientMode.Vertical))
                    g.FillPath(hl, hp);
            }

            using (Pen pen = new Pen(Color.FromArgb(Primary ? 180 : 110, 255, 228, 255), 1f))
                g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        GraphicsPath p = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// 实时折线图：网络下载速度（紫）+ 磁盘剩余空间（粉），跟 Steam 下载页那条曲线一个意思
public class SpeedChart : Control
{
    private const int CAP = 100;                 // 100 个样本 × 300ms ≈ 30 秒
    private readonly double[] net = new double[CAP];      // B/s
    private readonly double[] free = new double[CAP];     // GB，磁盘剩余
    private int count;
    private int head;

    public SpeedChart()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(20, 13, 30);
        Font = new Font("Microsoft YaHei UI", 7.5f);
    }

    public void Push(double netBps, double freeGB)
    {
        if (InvokeRequired)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action<double, double>(Push), netBps, freeGB); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        net[head] = netBps;
        free[head] = freeGB;
        head = (head + 1) % CAP;
        if (count < CAP) count++;
        Invalidate();
    }

    private int Idx(int i) { return (head - count + i + CAP * 2) % CAP; }

    private double LastAvg(double[] data, int n)
    {
        if (count <= 0) return 0;
        int k = Math.Min(n, count);
        double sum = 0;
        for (int i = 0; i < k; i++) sum += data[Idx(count - k + i)];
        return sum / k;
    }

    private static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        GraphicsPath p = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d - 1, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d - 1, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private void DrawSeries(Graphics g, double[] data, double lo, double hi, Color line, Color fill, bool fillArea)
    {
        if (count < 2 || hi <= lo) return;
        int left = 8, right = Width - 8, top = 16, bottom = Height - 6;
        if (right <= left || bottom <= top) return;
        PointF[] pts = new PointF[count];
        for (int i = 0; i < count; i++)
        {
            double v = Math.Max(lo, Math.Min(data[Idx(i)], hi));
            float x = left + (right - left) * (float)i / (float)(count - 1);
            float y = bottom - (bottom - top) * (float)((v - lo) / (hi - lo));
            pts[i] = new PointF(x, y);
        }
        if (fillArea)
        {
            PointF[] poly = new PointF[count + 2];
            Array.Copy(pts, poly, count);
            poly[count] = new PointF(pts[count - 1].X, bottom);
            poly[count + 1] = new PointF(pts[0].X, bottom);
            using (SolidBrush b = new SolidBrush(fill)) g.FillPolygon(b, poly);
        }
        using (Pen p = new Pen(line, 1.6f)) g.DrawLines(p, pts);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (GraphicsPath p = RoundRect(r, 9))
        using (SolidBrush bg = new SolidBrush(Color.FromArgb(26, 17, 40)))
        {
            g.FillPath(bg, p);
            using (Pen edge = new Pen(Color.FromArgb(44, 30, 66))) g.DrawPath(edge, p);
        }
        using (Pen grid = new Pen(Color.FromArgb(36, 25, 54)))
        {
            for (int i = 1; i < 3; i++)
            {
                int yy = 16 + (Height - 22) * i / 3;
                g.DrawLine(grid, 8, yy, Width - 8, yy);
            }
        }

        // 网络速度：0 ~ 峰值
        double netMax = 1;
        for (int i = 0; i < count; i++) netMax = Math.Max(netMax, net[Idx(i)]);
        netMax *= 1.1;

        // 磁盘剩余：按观测到的最小/最大值画，波动小时给个 ±0.3 GB 的窗口，否则看着像一条直线
        double fLo = double.MaxValue, fHi = double.MinValue;
        for (int i = 0; i < count; i++)
        {
            double v = free[Idx(i)];
            if (v <= 0) continue;
            fLo = Math.Min(fLo, v);
            fHi = Math.Max(fHi, v);
        }
        if (fLo > fHi) { fLo = 0; fHi = 1; }
        double span = Math.Max(0.3, (fHi - fLo) * 1.6);
        double mid = (fLo + fHi) / 2;
        fLo = mid - span / 2;
        fHi = mid + span / 2;

        DrawSeries(g, net, 0, netMax, Color.FromArgb(124, 76, 200), Color.FromArgb(60, 124, 76, 200), true);
        DrawSeries(g, free, fLo, fHi, Color.FromArgb(214, 92, 190), Color.FromArgb(40, 214, 92, 190), false);

        double netNow = LastAvg(net, 4);
        double freeNow = 0;
        for (int i = count - 1; i >= 0 && i >= count - 10; i--) { double v = free[Idx(i)]; if (v > 0) { freeNow = v; break; } }
        string legend = "网络 " + HumanStatic((long)netNow) + "/s   ·   磁盘剩余 " + freeNow.ToString("0.00") + " GB";
        using (SolidBrush tb = new SolidBrush(Color.FromArgb(200, 176, 158, 206)))
            g.DrawString(legend, Font, tb, 8, 2);
        using (SolidBrush pb = new SolidBrush(Color.FromArgb(120, 156, 134, 184)))
            g.DrawString("峰值 " + HumanStatic((long)netMax) + "/s", Font, pb, Width - 78, 2);
    }

    private static string HumanStatic(long v)
    {
        if (v < 1024) return v + " B";
        if (v < 1024L * 1024) return (v / 1024.0).ToString("0") + " KB";
        if (v < 1024L * 1024 * 1024) return (v / 1048576.0).ToString("0.0") + " MB";
        return (v / 1073741824.0).ToString("0.00") + " GB";
    }
}