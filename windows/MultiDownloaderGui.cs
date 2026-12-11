// 多线程分段下载器 · 图形版
// 编译（README 有完整版）：
//   csc /target:winexe /win32icon:app.ico /win32manifest:app.manifest ^
//       /out:多线程下载器.exe MultiDownloaderGui.cs UpdatePubkey.cs
// app.manifest = PerMonitorV2 高 DPI；UpdatePubkey.cs = 更新清单验签公钥（tools/make_update_key.py 生成）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
                Environment.ExitCode = MainForm.RunSelfTest(args[i + 1]);
                return;
            }
        // 清单验签模式（CI / 手工检查用）：--check-manifest <manifest.json> [最低清单版本]
        // 用内嵌公钥验 RSA-SHA256 签名 + 防回滚（manifest_version 下限）+ 防冻结（expires）。
        // 退出码 0=可信 / 2=不可信 —— 用它把「客户端验签链」纳入 CI。
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--check-manifest")
            {
                int floor = 0;
                if (i + 2 < args.Length)
                {
                    int v;
                    if (int.TryParse(args[i + 2], out v)) floor = v;
                }
                Environment.ExitCode = MainForm.RunManifestCheck(args[i + 1], floor);
                return;
            }
        // 失败报告自检（CI / 手工）：--selftest-failure-report —— 合成一个失败任务，
        // 走一遍「失败原因分类 + 报告生成 + 关键段落断言」。退出码 0=通过 / 2=失败。
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--selftest-failure-report")
            {
                Environment.ExitCode = MainForm.RunFailureReportSelfTest();
                return;
            }
        // GitHub 热补丁渠道端到端（CI / 手工）：--check-github-update [假装的当前版本]
        // 查本仓库最新 Release → 找 Windows exe 资产 → 校验下载 URL 真实可达。
        // 退出码 0=拿到确定答案（有/无更新）/ 2=渠道故障 / 3=GitHub API 限流（软跳过）。
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--check-github-update")
            {
                string pretend = null;
                if (i + 1 < args.Length && args[i + 1].IndexOf("--") < 0) pretend = args[i + 1];
                Environment.ExitCode = MainForm.RunGitHubUpdateCheck(pretend);
                return;
            }
        // ── 渲染基线自愈（FR-RD-01）：必须发生在 WinForms 任何初始化之前 ──
        // 1) 裸 exe 分发（旁边没有同名 .config）会丢 .NET 4.7+ 的 PerMonitorV2 开关，
        //    高 DPI / 多屏 DPI 下窗口被 DWM 位图拉伸 → 文字发糊。这里在 WinForms
        //    读配置之前把缺失的开关补写进 <exe>.config。
        TryEnsureDpiConfig();
        // 2) 编译时若没嵌 manifest（本地手工构建常见），进程级钉一次 PMV2 兜底；
        //    manifest 已声明时该调用幂等失败，无副作用。
        TryPinPerMonitorV2();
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

    /// 裸 exe 分发时把 .NET 4.7+ 的 WinForms PerMonitorV2 开关补进 <exe>.config（FR-RD-01）。
    /// WinForms 在首个控件初始化时才读该配置段；Main 里趁早补写，别无副作用。
    private static void TryEnsureDpiConfig()
    {
        try
        {
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrEmpty(exe)) return;
            if (exe.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) < 0) return;
            string cfg = exe + ".config";
            const string entry =
                "<System.Windows.Forms.ApplicationConfigurationSection>" +
                "<add key=\"DpiAwareness\" value=\"PerMonitorV2\" />" +
                "</System.Windows.Forms.ApplicationConfigurationSection>";
            if (!File.Exists(cfg))
            {
                string canonical =
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?><configuration>" +
                    "<startup><supportedRuntime version=\"v4.0\" sku=\".NETFramework,Version=v4.0\" /></startup>" +
                    entry + "</configuration>";
                File.WriteAllText(cfg, canonical, new UTF8Encoding(false));
            }
            else
            {
                string cur = File.ReadAllText(cfg);
                if (cur.IndexOf("DpiAwareness", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    int close = cur.LastIndexOf("</configuration>", StringComparison.OrdinalIgnoreCase);
                    if (close >= 0) File.WriteAllText(cfg, cur.Insert(close, entry), new UTF8Encoding(false));
                }
            }
        }
        catch { }   // exe 目录不可写等：不挡启动
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    /// 编译时没嵌 manifest 的 exe（本地手工构建常见）在这里兜底钉一次 PMV2；
    /// manifest 已声明 PMV2 时该调用幂等失败，什么都不改变（FR-RD-01）。
    private static void TryPinPerMonitorV2()
    {
        try
        {
            if (Environment.OSVersion.Version.Major < 10) return;
            SetProcessDpiAwarenessContext(new IntPtr(-4));   // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        }
        catch { }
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

    // ── 任务模型与事件流（FR-GEN-01/02）：状态机 + 结构化 JSONL 事件 ──
    // 状态：Queued → Probing → Downloading → Verifying → (Completed | Failed | Paused)
    private string taskId = "";
    private string taskState = "Idle";
    private long eventSeq;
    private static readonly string EventFile = Path.Combine(Path.GetTempPath(), "wxts-task-events.jsonl");
    private string taskUrl = "", taskName = "";

    // ── 控制文件（FR-DL-01/02）：<final>.part + <final>.wxts.json，跨会话续传 ──
    private string finalPath = "";
    private string partPath = "";
    private string ctrlPath = "";
    private List<long[]> doneRanges = new List<long[]>();   // 排序后互不重叠的 [start,end]（闭区间）
    private readonly object doneLock = new object();
    private readonly object ctrlSaveLock = new object();
    private string ctrlEtag = "";
    private string ctrlLastModified = "";
    private bool ctrlRanges = true;
    private string wholeSha256 = "";
    private string verifyState = "";     // ""=未校验  self_consistent  strong  unverified
    private long chunkMarks;              // 块完成计数：每 16 块落一次盘（NFR-3）
    private volatile bool resourceChanged;

    // ── Hooks（FR-UX-01）：命令行只来自本地 settings.ini，服务端不可下发（NFR-9）──
    private Dictionary<string, string> settingMap = new Dictionary<string, string>();

    // ── 重试 jitter（FR-DL-05）：可注入随机源，固定种子可复现 ──
    private static readonly Random jitter = new Random(0);
    private static readonly object jitterLock = new object();

    private static int NextJitter(int lo, int hi)
    {
        lock (jitterLock) { return jitter.Next(lo, hi); }
    }

    private volatile bool running, canceling;
    /// 正在跑的请求：点「停止」时直接 Abort，才能立刻中断卡住的 Read
    private readonly List<HttpWebRequest> activeRequests = new List<HttpWebRequest>();
    private Image banner;
    private const int BannerH = 138;
    public const string AppVersion = "2.18";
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

    // ── FR-FAIL-01/02：失败原因记录 + 一键导出 ──
    private FailureReport failureRec;            // 本次会话最近一次失败的结构化记录
    private readonly object failLock = new object();
    private GlassButton failBtn;                 // 「失败报告」一键导出按钮
    private long retryTotal;                     // 块级重试累计（进失败报告）
    private int lastHttpStatus;                  // 最近一次 HTTP 错误状态码（0=无）
    private long failedChunksCount;              // 兜底串行重试后仍失败的分块数
    private readonly List<string> logTail = new List<string>();        // 最近日志（进失败报告）
    private readonly Queue<string> pendingLogs = new Queue<string>();  // 批量写日志的缓冲
    private readonly object logLock = new object();
    private System.Windows.Forms.Timer logFlushTimer;
    // ── FR-RD-03：渲染质量缓存 ──
    private Image bannerScaled;                  // 横幅按设备像素预渲染的缓存
    private int bannerScaledW = -1;
    private float bannerScaledDpi = -1f;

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
        // FR-RD-02：UserPaint + AllPaintingInWmPaint + 双缓冲全家桶，配合 WS_EX_COMPOSITED，
        // 消除自绘背景/横幅重绘时的闪烁与撕裂（不改动任何布局尺寸）。
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoScaleMode = AutoScaleMode.Dpi;   // FR-TX-01：PerMonitorV2 声明在 app.manifest，容器按 DPI 缩放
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

        // FR-RD-02：日志批量落盘 —— 高频 Log() 只进队列，每 120ms 用 WM_SETREDRAW 一次性
        // 追加，RichTextBox 不再逐行重绘（高线程数下载时日志刷屏导致的闪烁/撕裂源头）。
        logFlushTimer = new System.Windows.Forms.Timer();
        logFlushTimer.Interval = 120;
        logFlushTimer.Tick += delegate { FlushPendingLogs(); };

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
        saveDirBox.Width = ClientSize.Width - pad * 2 - 56 - 74 - 92 - 92;   // FR-FAIL-02：右侧给「失败报告」按钮留位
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

        // ── FR-FAIL-02：一键导出失败报告 ──
        failBtn = new GlassButton();
        failBtn.Text = "失败报告";
        failBtn.Width = 86;
        failBtn.Height = 26;
        failBtn.Location = new Point(bx + 74 + 92, y - 1);
        StyleGhost(failBtn);
        failBtn.Click += delegate { OnExportFailureClicked(); };
        Controls.Add(failBtn);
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
            "  4. 点「开始下载」，文件会存到 用户目录\\Downloads\r\n" +
            "  5. 下载失败会自动生成失败报告，「失败报告」按钮可一键导出\r\n\r\n" +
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
            FlushPendingLogs();   // 退出前把缓冲里的日志写完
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
        FormClosed += delegate
        {
            if (bannerScaled != null) { try { bannerScaled.Dispose(); } catch { } bannerScaled = null; }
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
                if (k.Length == 0) continue;
                settingMap[k.ToLowerInvariant()] = v;   // hooks / minsplit 等都从本地 ini 读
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
            settingMap["savedir"] = saveDirBox != null ? saveDirBox.Text.Trim() : "";
            settingMap["origin"] = _lastOrigin ?? "";
            settingMap["sslmode"] = sslMode.ToString();
            // hooks 等非托管键原样写回：settings.ini 是用户本地文件，程序不弄丢用户写的东西
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in settingMap)
                sb.AppendLine(kv.Key + "=" + kv.Value);
            File.WriteAllText(SettingsFile, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }
    private string SettingGet(string key, string dflt)
    {
        string v;
        return settingMap.TryGetValue(key.ToLowerInvariant(), out v) ? v : dflt;
    }
    private void SettingSet(string key, string val)
    {
        settingMap[key.ToLowerInvariant()] = val;
    }
    // ══════════════════════════════════════════════════════════════════
    // 任务状态机 / 事件流（FR-GEN-01/02）
    // ══════════════════════════════════════════════════════════════════
    private void SetTaskState(string s)
    {
        taskState = s;
        Log("[任务 " + taskId + "] " + s);
        EmitEvent("task." + s.ToLowerInvariant(), "");
    }
    /// 事件对象只含 task_id/seq/ts/event/state/total/got/verify_state 这些安全字段（§5 契约），
    /// UI 与外部工具都是这条流的消费方；错误信息一律 JsonEsc 后放进 extra。
    private void EmitEvent(string ev, string extra)
    {
        try
        {
            eventSeq++;
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"task_id\":\"").Append(taskId).Append("\",\"seq\":").Append(eventSeq)
              .Append(",\"ts\":\"").Append(DateTime.Now.ToString("o")).Append("\",\"event\":\"").Append(ev)
              .Append("\",\"state\":\"").Append(taskState).Append("\",\"total\":").Append(total)
              .Append(",\"got\":").Append(Interlocked.Read(ref gotTotal))
              .Append(",\"verify_state\":\"").Append(verifyState).Append("\"")
              .Append(extra.Length > 0 ? "," + extra : "")
              .Append("}");
            File.AppendAllText(EventFile, sb.ToString() + "\n", Encoding.UTF8);
        }
        catch { }
    }
    // ══════════════════════════════════════════════════════════════════
    // Hooks（FR-UX-01，对标 aria2 --on-download-*）：
    //   settings.ini 里写 on_download_complete=… 即完成时执行；占位符
    //   {file} {part} {url} {task} {dir}。命令只读本地配置 —— 服务端下发的
    //   任何内容都不会变成命令（NFR-9）。
    // ══════════════════════════════════════════════════════════════════
    private void RunHook(string key)
    {
        try
        {
            string cmd;
            if (!settingMap.TryGetValue(key, out cmd) || string.IsNullOrEmpty(cmd)) return;
            cmd = cmd.Replace("{file}", finalPath ?? "").Replace("{part}", partPath ?? "")
                     .Replace("{url}", urlBox != null ? (urlBox.Text ?? "") : "")
                     .Replace("{task}", taskId ?? "")
                     .Replace("{dir}", finalPath != null && finalPath.Length > 0 ? Path.GetDirectoryName(finalPath) : "");
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + cmd);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            System.Diagnostics.Process.Start(psi);
            Log("[hook] " + key + " → " + cmd);
        }
        catch (Exception ex) { Log("[!] hook " + key + " 执行失败：" + ex.Message); }
    }
    // ══════════════════════════════════════════════════════════════════
    // 失败原因记录 + 一键导出（FR-FAIL-01/02）
    // ══════════════════════════════════════════════════════════════════
    /// 失败发生时把现场整理成结构化报告：自动落盘一份，「失败报告」按钮一键导出。
    private void RecordFailure(string stage, Exception ex)
    {
        try
        {
            FailureReport fr = new FailureReport();
            string type, descr;
            List<string> advice;
            ClassifyFailure(ex, out type, out descr, out advice);
            fr.AppVersion = AppVersion;
            fr.TaskId = taskId;
            fr.Stage = stage;
            fr.ErrorType = type;
            fr.ErrorDescr = descr;
            fr.Advice = advice;
            fr.Message = ex != null ? (ex.Message ?? "") : "";
            fr.Url = taskUrl;
            fr.FileName = taskName;
            fr.SavePath = finalPath;
            fr.TotalHuman = total > 0 ? Human(total) : "";
            long got = Interlocked.Read(ref gotTotal);
            fr.GotHuman = got > 0 ? Human(got) : "0 B";
            fr.Phase = taskState;
            fr.Etag = ctrlEtag;
            fr.SslMode = SslLabel(sslMode);
            fr.Threads = threadCount.ToString();
            fr.ChunkHuman = chunkSize > 0 ? Human(chunkSize) : "";
            ProbeInfo pr = lastProbe;
            fr.ProbeLine = pr != null
                ? ("size=" + (pr.Size > 0 ? Human(pr.Size) : "unknown") + " ranges=" + pr.Ranges +
                   " bps=" + (long)pr.BytesPerSec + " etag=" + (pr.Etag ?? ""))
                : "未探测";
            StringBuilder ssb = new StringBuilder();
            ssb.Append(sources.Length).Append(" 个源：");
            for (int i = 0; i < sources.Length; i++)
            {
                ssb.Append(i + 1).Append("→").Append(Shorten(sources[i].Url, 48))
                   .Append("（失败 ").Append(sources[i].Fails).Append("）");
            }
            fr.SourcesLine = ssb.ToString();
            fr.FailedChunksNote = failedChunksCount > 0 ? ("重试后仍有 " + failedChunksCount + " 个分块失败") : "";
            fr.Retries = Interlocked.Read(ref retryTotal).ToString();
            fr.StartedAt = startedAt > DateTime.MinValue ? startedAt.ToString("o") : "";
            fr.CapturedAt = DateTime.Now.ToString("o");
            lock (logLock) { fr.LogTail = new List<string>(logTail); }
            lock (failLock) { failureRec = fr; }
            try
            {
                string target;
                if (!string.IsNullOrEmpty(finalPath)) target = finalPath + ".failure-report.txt";
                else
                {
                    string rd = Path.Combine(SettingsDir, "failure-reports");
                    if (!Directory.Exists(rd)) Directory.CreateDirectory(rd);
                    target = Path.Combine(rd, (taskId.Length > 0 ? taskId : "task") + ".txt");
                }
                File.WriteAllText(target, fr.BuildText(), new UTF8Encoding(true));
                Log("[i] 失败报告已生成：" + target + "（主界面「失败报告」按钮可一键导出）");
            }
            catch (Exception wex) { Log("[!] 失败报告自动落盘失败：" + wex.Message); }
        }
        catch { }
    }

    /// FR-FAIL-01：错误分层 —— 不把原始异常甩给用户，而是归到能指导下一步的类型。
    private void ClassifyFailure(Exception ex, out string type, out string descr, out List<string> advice)
    {
        advice = new List<string>();
        type = "other";
        descr = "未归类的失败";
        string m = ex != null ? (ex.Message ?? "") : "";
        int code = lastHttpStatus;
        if (IsSslError(ex))
        {
            type = "ssl_tls";
            descr = "SSL/TLS 握手或证书校验失败（隧道是自签证书，严格校验模式必然失败）";
            advice.Add("把主界面右上角 SSL 模式切到「自动修复」或「老系统兼容」再试");
            advice.Add("确认链接是 https:// 且端口没丢（隧道端口不是 443，最容易漏）");
            advice.Add("检查系统时间是否偏差过大（证书有有效期，时间不对会校验失败）");
            return;
        }
        if (m.IndexOf("资源已变更", StringComparison.Ordinal) >= 0 || m.IndexOf("ETag 已变更", StringComparison.Ordinal) >= 0)
        {
            type = "resource_changed";
            descr = "服务器上的文件在中途变了（ETag/总长变化），旧字节不能与新字节拼接";
            advice.Add("直接重新开始一次任务（旧进度会被自动作废，绝不硬拼）");
            return;
        }
        if (m.IndexOf("校验和不符", StringComparison.Ordinal) >= 0)
        {
            type = "checksum_mismatch";
            descr = "下载完成后强校验不通过：文件内容与旁挂 sha256 不一致";
            advice.Add("删掉 .part 与同名文件后重新下载（镜像文件可能损坏，或换个源）");
            return;
        }
        if (m.IndexOf("VerifyCompletion", StringComparison.Ordinal) >= 0)
        {
            type = "verify_failed";
            descr = "完成性断言失败：块表覆盖 / 磁盘大小 / 实际字节 三者对不齐";
            advice.Add("磁盘可能写满或被占用：清理空间后重新开始，会自动续传");
            return;
        }
        if (m.IndexOf("磁盘空间不够", StringComparison.Ordinal) >= 0)
        {
            type = "disk_space";
            descr = "目标盘剩余空间不足以放下整个文件";
            advice.Add("清理磁盘空间，或把「保存到」换一个盘");
            return;
        }
        if (m.IndexOf("拿不到文件大小", StringComparison.Ordinal) >= 0)
        {
            type = "no_size";
            descr = "探测不到文件大小（链接可能不是直链，或响应没有大小信息）";
            advice.Add("确认粘的是直链而不是网页地址；网页链接请先在站点里点「多线程」");
            return;
        }
        if (code == 501 || m.IndexOf("(501)", StringComparison.Ordinal) >= 0)
        {
            type = "tunnel_need_https";
            descr = "隧道启用了自动 HTTPS，用 http 访问会被拒绝（501）";
            advice.Add("把链接开头的 http:// 改成 https://（端口不变）再试");
            return;
        }
        if (code == 401 || code == 403 || m.IndexOf("(403)", StringComparison.Ordinal) >= 0 || m.IndexOf("(401)", StringComparison.Ordinal) >= 0)
        {
            type = "link_expired";
            descr = "服务器拒绝访问（HTTP " + code + "）。下载链接是签名的，通常意味着过期";
            advice.Add("回站点文件页重新点「多线程」复制链接（有效期 30 分钟）");
            advice.Add("换了网络环境（出口 IP 变了）签名也会失效，同样要重新复制");
            return;
        }
        if (code == 416)
        {
            type = "range_invalid";
            descr = "源返回 416：请求的字节区间已不可用";
            advice.Add("该源已临时拉黑；重新开始任务会自动重探测并换源");
            return;
        }
        if (code >= 500)
        {
            type = "server_error";
            descr = "服务器端错误（HTTP " + code + "）";
            advice.Add("稍后重试；多镜像时通常只有一个源坏，重新开始会自动绕开");
            return;
        }
        if (m.IndexOf("个分块失败", StringComparison.Ordinal) >= 0)
        {
            type = "chunks_failed";
            descr = "多路下载后仍有分块重试不成功，文件不完整";
            advice.Add("网络不稳：把连接数调低（如 16）再重新开始，.part 会自动续传");
            return;
        }
        WebException wex = ex as WebException;
        if (wex != null)
        {
            if (wex.Status == WebExceptionStatus.Timeout)
            {
                type = "timeout";
                descr = "请求超时（连接建立慢或中途断流）";
                advice.Add("降低连接数、稍后重试；隧道带宽小的时段尤其明显");
                return;
            }
            if (wex.Status == WebExceptionStatus.ConnectFailure || wex.Status == WebExceptionStatus.NameResolutionFailure)
            {
                type = "network_unreachable";
                descr = "连不上服务器（" + wex.Status + "）";
                advice.Add("检查本机网络 / DNS / 代理；隧道节点偶尔维护，可稍后再试");
                return;
            }
        }
        advice.Add("用「失败报告」导出本报告反馈，定位会更准");
    }

    /// FR-FAIL-02：「失败报告」按钮 —— 一键导出文本报告。
    private void OnExportFailureClicked()
    {
        FailureReport fr;
        lock (failLock) fr = failureRec;
        string text;
        string defaultName;
        if (fr != null)
        {
            text = fr.BuildText();
            defaultName = fr.SuggestFileName();
        }
        else
        {
            string latest = FindLatestFailureReport();
            if (latest == null)
            {
                MessageBox.Show(this,
                    "本次会话还没有记录到下载失败。\n" +
                    "（失败时会自动生成报告；历史报告在 %APPDATA%\\WxtsDownloader\\failure-reports）",
                    "失败报告", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { text = File.ReadAllText(latest, Encoding.UTF8); }
            catch (Exception rex)
            {
                MessageBox.Show(this, "读取历史失败报告失败：" + rex.Message, "失败报告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            defaultName = Path.GetFileName(latest);
        }
        using (SaveFileDialog dlg = new SaveFileDialog())
        {
            dlg.Title = "导出失败报告";
            dlg.Filter = "文本报告 (*.txt)|*.txt|所有文件 (*.*)|*.*";
            dlg.FileName = defaultName;
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                File.WriteAllText(dlg.FileName, text, new UTF8Encoding(true));
                Log("失败报告已导出：" + dlg.FileName);
                SetStatus("失败报告已导出", Color.FromArgb(123, 224, 138));
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "explorer.exe", "/select,\"" + dlg.FileName + "\""));
                }
                catch { }
            }
            catch (Exception wex)
            {
                MessageBox.Show(this, "导出失败：" + wex.Message, "失败报告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// 跨会话兜底：找 %APPDATA%\WxtsDownloader\failure-reports 里最新的报告
    private static string FindLatestFailureReport()
    {
        try
        {
            string rd = Path.Combine(SettingsDir, "failure-reports");
            if (!Directory.Exists(rd)) return null;
            string best = null;
            DateTime bestAt = DateTime.MinValue;
            foreach (string f in Directory.GetFiles(rd, "*.txt"))
            {
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (t > bestAt) { bestAt = t; best = f; }
            }
            return best;
        }
        catch { return null; }
    }
    // ══════════════════════════════════════════════════════════════════
    // 极简 JSON 读/写（FR-DL-01 控制文件、探针输出都用 JSON，零第三方依赖）
    // ══════════════════════════════════════════════════════════════════
    internal static string JsonEsc(string s)
    {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') { sb.Append('\\'); sb.Append(c); }
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.ToString();
    }
    private static string JsonParseString(string s, ref int i)
    {
        i++;
        StringBuilder sb = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"') { i++; break; }
            if (c == '\\' && i + 1 < s.Length)
            {
                char e = s[i + 1];
                if (e == 'u' && i + 5 < s.Length)
                {
                    int code;
                    if (int.TryParse(s.Substring(i + 2, 4), System.Globalization.NumberStyles.HexNumber,
                                     System.Globalization.CultureInfo.InvariantCulture, out code))
                        sb.Append((char)code);
                    i += 6;
                }
                else
                {
                    if (e == 'n') sb.Append('\n');
                    else if (e == 'r') sb.Append('\r');
                    else if (e == 't') sb.Append('\t');
                    else if (e == 'b') sb.Append('\b');
                    else if (e == 'f') sb.Append('\f');
                    else sb.Append(e);
                    i += 2;
                }
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
    private static object JsonParseValue(string s, ref int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
        if (i >= s.Length) return null;
        char c = s[i];
        if (c == '{')
        {
            i++;
            Dictionary<string, object> m = new Dictionary<string, object>();
            while (i < s.Length)
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r' || s[i] == ',')) i++;
                if (i >= s.Length || s[i] == '}') { i++; break; }
                if (s[i] != '"') { i++; continue; }
                string key = JsonParseString(s, ref i);
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
                if (i < s.Length && s[i] == ':') i++;
                object v = JsonParseValue(s, ref i);
                m[key] = v;
            }
            return m;
        }
        if (c == '[')
        {
            i++;
            List<object> l = new List<object>();
            while (i < s.Length)
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r' || s[i] == ',')) i++;
                if (i >= s.Length || s[i] == ']') { i++; break; }
                l.Add(JsonParseValue(s, ref i));
            }
            return l;
        }
        if (c == '"') return JsonParseString(s, ref i);
        if (c == 't' && s.Length - i >= 4 && s.Substring(i, 4) == "true") { i += 4; return true; }
        if (c == 'f' && s.Length - i >= 5 && s.Substring(i, 5) == "false") { i += 5; return false; }
        if (c == 'n' && s.Length - i >= 4 && s.Substring(i, 4) == "null") { i += 4; return null; }
        int j = i;
        while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '-' || s[j] == '+' || s[j] == '.' || s[j] == 'e' || s[j] == 'E')) j++;
        if (j == i) { i++; return null; }
        string num = s.Substring(i, j - i);
        long lv;
        double dv;
        if (long.TryParse(num, out lv)) { i = j; return lv; }
        if (double.TryParse(num, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out dv)) { i = j; return dv; }
        i = j;
        return num;
    }
    private static Dictionary<string, object> JsonParseObj(string s)
    {
        try
        {
            int i = 0;
            return JsonParseValue(s, ref i) as Dictionary<string, object>;
        }
        catch { return null; }
    }
    private static long JsonLong(object v, long dflt)
    {
        if (v is long) return (long)v;
        if (v is double) return (long)(double)v;
        if (v is int) return (long)(int)v;
        return dflt;
    }
    private static string JsonStr(object v, string dflt)
    {
        return v is string ? (string)v : dflt;
    }
    /// 顶层字符串字段（payload/sig 的 base64 值里没有引号，这个形状够用）
    private static string JsonTopString(string json, string field)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(field) + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : "";
    }
    // ══════════════════════════════════════════════════════════════════
    // 控制文件（FR-DL-01）：写盘必须 tmp → Flush/fsync → 原子替换
    // ══════════════════════════════════════════════════════════════════
    private void SaveCtrl()
    {
        lock (ctrlSaveLock)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("{\"ver\":1,\"task_id\":\"").Append(taskId).Append("\",\"url\":\"").Append(JsonEsc(taskUrl))
                  .Append("\",\"out_name\":\"").Append(JsonEsc(taskName))
                  .Append("\",\"total\":").Append(total).Append(",\"chunk_size\":").Append(chunkSize)
                  .Append(",\"etag\":\"").Append(JsonEsc(ctrlEtag)).Append("\",\"last_modified\":\"").Append(JsonEsc(ctrlLastModified))
                  .Append("\",\"ranges\":").Append(ctrlRanges ? "true" : "false")
                  .Append(",\"threads\":").Append(threadCount)
                  .Append(",\"updated_at\":\"").Append(DateTime.Now.ToString("o")).Append("\"");
                sb.Append(",\"done\":[");
                lock (doneLock)
                {
                    for (int k = 0; k < doneRanges.Count; k++)
                    {
                        if (k > 0) sb.Append(",");
                        sb.Append("[").Append(doneRanges[k][0]).Append(",").Append(doneRanges[k][1]).Append("]");
                    }
                }
                sb.Append("],\"whole_sha256\":\"").Append(wholeSha256).Append("\",\"verify_state\":\"").Append(verifyState)
                  .Append("\",\"got\":").Append(Interlocked.Read(ref gotTotal)).Append("}");
                string tmp = ctrlPath + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] b = Encoding.UTF8.GetBytes(sb.ToString());
                    fs.Write(b, 0, b.Length);
                    fs.Flush(true);   // fsync：掉电后不出现「声称有但没落盘」的字节（NFR-3）
                }
                if (File.Exists(ctrlPath)) File.Replace(tmp, ctrlPath, null);
                else File.Move(tmp, ctrlPath);
            }
            catch (Exception ex) { Log("[!] 控制文件保存失败：" + ex.Message); }
        }
    }
    /// 恢复：total 一致 + ETag 未变 → 装 done 区间；否则当作全量重下。
    /// 损坏/不一致只降级（返回 false），绝不把半截状态当真值（FR-DL-01）。
    private bool LoadCtrl()
    {
        try
        {
            if (!File.Exists(ctrlPath) || !File.Exists(partPath)) return false;
            Dictionary<string, object> c = JsonParseObj(File.ReadAllText(ctrlPath, Encoding.UTF8));
            if (c == null) { Log("[!] 控制文件解析失败，全量重下"); return false; }
            long t = JsonLong(c.ContainsKey("total") ? c["total"] : null, -1);
            if (t != total) { Log("[!] 控制文件总长不符（" + t + " ≠ " + total + "），全量重下"); return false; }
            string et = JsonStr(c.ContainsKey("etag") ? c["etag"] : null, "");
            if (ctrlEtag.Length > 0 && et.Length > 0 && et != ctrlEtag)
            { Log("[!] 资源 ETag 已变化，旧进度作废（FR-DL-03）"); return false; }
            object doneObj;
            if (c.TryGetValue("done", out doneObj))
            {
                List<object> arr = doneObj as List<object>;
                if (arr != null)
                    foreach (object o in arr)
                    {
                        List<object> pair = o as List<object>;
                        if (pair == null || pair.Count < 2) continue;
                        long a = JsonLong(pair[0], -1), b = JsonLong(pair[1], -1);
                        if (a >= 0 && b >= a && a < total) doneRanges.Add(new long[] { a, Math.Min(b, total - 1) });
                    }
            }
            doneRanges.Sort(delegate(long[] x, long[] y) { return x[0].CompareTo(y[0]); });
            Log("续传：磁盘已有 " + Human(SumDone()) + "，只重取未完成的区间（FR-DL-02）");
            return true;
        }
        catch (Exception ex) { Log("[!] 控制文件损坏，降级为全量重下：" + ex.Message); return false; }
    }
    private long SumDone()
    {
        lock (doneLock)
        {
            long s = 0;
            foreach (long[] r in doneRanges) s += r[1] - r[0] + 1;
            return s;
        }
    }
    private bool IsChunkDone(long idx)
    {
        long start = idx * chunkSize;
        long end = Math.Min(total - 1, start + chunkSize - 1);
        lock (doneLock)
        {
            // 整块覆盖判定：chunkSize 跨会话可能变化，只看起点会误跳「半完成块」。
            // done 区间互不重叠且有序：块 [start,end] 被完全覆盖 ⟺ 存在区间 r 满足
            // r[0] <= start 且 r[1] >= end。
            int lo = 0, hi = doneRanges.Count - 1, best = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (doneRanges[mid][0] <= start) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best >= 0 && doneRanges[best][1] >= end;
        }
    }
    /// 完成一个块就并入 done 集合（排序后合并相邻/重叠区间）
    private void MarkChunkDone(long start, long end)
    {
        lock (doneLock)
        {
            int at = doneRanges.Count;
            for (int k = 0; k < doneRanges.Count; k++)
                if (doneRanges[k][0] > start) { at = k; break; }
            doneRanges.Insert(at, new long[] { start, end });
            for (int k = doneRanges.Count - 2; k >= 0; k--)
            {
                if (doneRanges[k + 1][0] <= doneRanges[k][1] + 1)
                {
                    doneRanges[k][1] = Math.Max(doneRanges[k][1], doneRanges[k + 1][1]);
                    doneRanges.RemoveAt(k + 1);
                }
            }
        }
    }
    /// FR-DL-07 断言①：块表覆盖 [0,total) 无空洞
    private bool RangesCoverWhole()
    {
        lock (doneLock)
        {
            long expect = 0;
            foreach (long[] r in doneRanges)
            {
                if (r[0] > expect) return false;
                if (r[1] + 1 > expect) expect = r[1] + 1;
            }
            return expect >= total;
        }
    }
    // ══════════════════════════════════════════════════════════════════
    // 校验和旁挂（FR-UX-06）与 ETag 侧车（FR-UX-03）
    // ══════════════════════════════════════════════════════════════════
    /// 找 <final>.sha256 / <final>.sha256sum / sha256sums.txt / checksums.txt，
    /// 命中同名条目 → 返回期望 hex；没有旁挂 → null（保持 unverified，不得声称通过）
    private static string FindChecksumSidecar(string finalPath)
    {
        try
        {
            string baseName = Path.GetFileName(finalPath);
            string dir = Path.GetDirectoryName(finalPath);
            string[] files = new string[]
            {
                finalPath + ".sha256", finalPath + ".sha256sum",
                Path.Combine(dir, "sha256sums.txt"), Path.Combine(dir, "checksums.txt")
            };
            foreach (string f in files)
            {
                if (!File.Exists(f)) continue;
                foreach (string line in File.ReadAllLines(f))
                {
                    string ln = line.Trim();
                    if (ln.Length < 66) continue;
                    string hex = ln.Substring(0, 64).ToLowerInvariant();
                    string rest = ln.Substring(64).Trim().TrimStart('*');
                    if (rest.Length == 0 || baseName.Equals(rest, StringComparison.OrdinalIgnoreCase)
                        || baseName.Equals(Path.GetFileName(rest), StringComparison.OrdinalIgnoreCase))
                    {
                        bool okHex = true;
                        foreach (char ch in hex) if (!(ch >= '0' && ch <= '9') && !(ch >= 'a' && ch <= 'f')) { okHex = false; break; }
                        if (okHex) return hex;
                    }
                }
            }
        }
        catch { }
        return null;
    }
    private static void WriteEtagSidecar(string finalPath, string etag, long totalBytes, string sha256)
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"etag\":\"").Append(etag == null ? "" : etag.Replace("\"", "\\\""))
              .Append("\",\"total\":").Append(totalBytes)
              .Append(",\"sha256\":\"").Append(sha256 ?? "")
              .Append("\",\"ts\":\"").Append(DateTime.Now.ToString("o")).Append("\"}");
            File.WriteAllText(finalPath + ".wxts.etag", sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }
    private static Dictionary<string, object> ReadEtagSidecar(string finalPath)
    {
        try
        {
            if (!File.Exists(finalPath) || !File.Exists(finalPath + ".wxts.etag")) return null;
            return JsonParseObj(File.ReadAllText(finalPath + ".wxts.etag", Encoding.UTF8));
        }
        catch { return null; }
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
        // C-21：更新检查只问「我们自己的站点」。
        // 以前会把输入框 / 上次下载的 origin 也当更新源去问 /api/tool-version ——
        // 你贴过 kali.download 之类的链接，它就被记成 origin，每次开程序都去问人家要更新，
        // 对方 404 就刷一行「更新检查失败」，看着像被劫持，其实是我们自己在问外人。
        string fromBox = DeriveOrigin((urlBox.Text ?? "").Trim());
        if (fromBox.Length > 0 && IsSiteHost(fromBox)) cands.Add(fromBox);
        if (!string.IsNullOrEmpty(_lastOrigin) && IsSiteHost(_lastOrigin) && !cands.Contains(_lastOrigin)) cands.Add(_lastOrigin);
        foreach (string s in SITE_ORIGINS)
            if (!cands.Contains(s)) cands.Add(s);

        if (!silent) SetStatus("正在检查更新…");
        Thread t = new Thread(delegate ()
        {
            string lastErr = null;
            bool serverCurrent = false;   // 站点通道是否明确说「已是最新」
            InstallCertPolicy();
            foreach (string origin in cands)
            {
                try
                {
                    string json = HttpGetText(origin + "/api/tool-version");
                    // ── FR-SEC-02：先验签 → 再看版本 → 才谈下载。
                    // manifest = {payload(base64) + sig(base64)}；公钥编译进客户端（UpdatePubkey.cs）。
                    // C-17：服务端 v2 契约把签名清单放在 manifest 字段里，老服务器在顶层 ——
                    // 先按嵌套读，读不到再回退顶层（两个形状都认，修掉「明明有签名却报未提供」）。
                    Dictionary<string, object> rootObj = JsonParseObj(json);
                    Dictionary<string, object> manifestObj = null;
                    if (rootObj != null && rootObj.ContainsKey("manifest"))
                        manifestObj = rootObj["manifest"] as Dictionary<string, object>;
                    string payloadB64 = JsonStr(manifestObj != null && manifestObj.ContainsKey("payload") ? manifestObj["payload"] : null, "");
                    string sigB64 = JsonStr(manifestObj != null && manifestObj.ContainsKey("sig") ? manifestObj["sig"] : null, "");
                    if (payloadB64.Length == 0) payloadB64 = JsonTopString(json, "payload");
                    if (sigB64.Length == 0) sigB64 = JsonTopString(json, "sig");
                    if (payloadB64.Length == 0) throw new Exception("服务器未提供签名清单");
                    if (sigB64.Length == 0)
                    {
                        // NFR-2：无签名 = 不可信，宁可不下这条站点通道
                        //（下面还有 GitHub 热补丁渠道兜底，不至于彻底没法更新）
                        throw new Exception("清单未签名（服务端未配置更新私钥），拒绝站点通道自动更新");
                    }
                    byte[] payload = Convert.FromBase64String(payloadB64);
                    string payloadJson = Encoding.UTF8.GetString(payload);
                    int sigKey; string sigKeyId;
                    if (!VerifyUpdateSig(payload, sigB64, out sigKey, out sigKeyId))
                    {
                        // 验签失败：把「服务端声明的 key_id」和「本客户端信任的 key_id」
                        // 摆在一起 —— 服务签名配不配对一眼可见，不再只能喊一句「签名错了」
                        string serverKid = "unknown";
                        Dictionary<string, object> pm0 = JsonParseObj(payloadJson);
                        if (pm0 != null && pm0.ContainsKey("key_id"))
                            serverKid = JsonStr(pm0["key_id"], "unknown");
                        throw new Exception("清单签名验证失败：服务端 key_id=" + serverKid +
                            "，本客户端信任 key_id=[" + TrustedKeyIds() +
                            "] —— 服务端签名钥匙与客户端信任链不配对；请先用 GitHub 渠道更新一次客户端");
                    }
                    Log("[i] 清单签名验证通过（服务端 key_id=" + sigKeyId + "，匹配信任链 #" + sigKey + "）");
                    Dictionary<string, object> pm = JsonParseObj(payloadJson);
                    long mv = JsonLong(pm != null && pm.ContainsKey("manifest_version") ? pm["manifest_version"] : null, 0);
                    long expires = JsonLong(pm != null && pm.ContainsKey("expires") ? pm["expires"] : null, 0);
                    long floor;
                    if (!long.TryParse(SettingGet("last_manifest_version", "0"), out floor)) floor = 0;
                    if (mv <= floor)
                        throw new Exception("清单版本号不升反降（" + mv + " ≤ 已接受 " + floor + "），防回滚拒绝");
                    if (expires > 0 && expires <= DateTimeOffset.Now.ToUnixTimeSeconds())
                        throw new Exception("清单已过期（防冻结）");
                    string ver = JsonFind(payloadJson, "windows", "version");
                    string url2 = JsonFind(payloadJson, "windows", "url");
                    string sizeS = JsonFindNum(payloadJson, "windows", "size");
                    string sha = JsonFind(payloadJson, "windows", "sha256");
                    if (ver.Length == 0 || url2.Length == 0) throw new Exception("清单里没有 Windows 版本信息");
                    if (url2.StartsWith("/")) url2 = origin + url2;
                    if (CompareVersions(ver, AppVersion) > 0)
                    {
                        AskUpdate(ver, url2, sizeS, sha, mv, false);
                        return;
                    }
                    serverCurrent = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                    Log("[!] 更新检查（" + Shorten(origin, 40) + "）：" + ex.Message);
                }
            }
            // ── FR-HOT-01：GitHub 热补丁渠道 ──
            // 站点隧道挂着 / 清单没签名 / 站点版本停更，都不该把用户钉死在旧版上：
            // 直接读本仓库的 GitHub Release（正规 CA 的 https，不走自签放行），
            // 版本必须大于当前 AppVersion 才提示，下载后按 sha256 摘要核验再原子替换。
            string ghNote = null;
            try
            {
                GhRelease gh = FetchGitHubLatestWindows();
                if (gh.Error != null) ghNote = gh.Error;
                else if (gh.Has && CompareVersions(gh.Version, AppVersion) > 0)
                {
                    AskUpdate(gh.Version, gh.ExeUrl,
                        gh.ExeSize > 0 ? gh.ExeSize.ToString() : "", gh.ExeSha256, 0, true);
                    return;
                }
                else if (!gh.Has) ghNote = "最新 Release 没有 Windows exe 资产";
            }
            catch (Exception ghex) { ghNote = ghex.Message; }
            if (ghNote != null) Log("[!] GitHub 热补丁渠道：" + ghNote);

            if (!silent)
            {
                if (serverCurrent)
                    SetStatus("已是最新版本 " + AppVersion + "（站点 + GitHub 双渠道已查）", Color.FromArgb(123, 224, 138));
                else if (lastErr != null)
                    SetStatus("检查更新失败：" + lastErr, Color.FromArgb(255, 150, 150));
                else
                    SetStatus("暂无新版本（GitHub：" + Shorten(ghNote, 60) + "）", Color.FromArgb(123, 224, 138));
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    // ── RSA-SHA256 验签（FR-SEC-02）：公钥编译进客户端，绝不从网络取 ──
    private static bool VerifyUpdateSig(byte[] payload, string sigB64, out int keyIndex, out string keyId)
    {
        keyIndex = -1;
        keyId = "";
        try
        {
            byte[] sig = Convert.FromBase64String(sigB64);
            for (int i = 0; i < UpdateKey.N_B64.Length; i++)
            {
                using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
                {
                    RSAParameters rp = new RSAParameters();
                    rp.Modulus = Convert.FromBase64String(UpdateKey.N_B64[i]);
                    rp.Exponent = Convert.FromBase64String(UpdateKey.E_B64);
                    rsa.ImportParameters(rp);
                    if (rsa.VerifyData(payload, CryptoConfig.MapNameToOID("SHA256"), sig))
                    {
                        keyIndex = i;
                        keyId = KeyFingerprint(rp.Modulus);
                        return true;
                    }
                }
            }
            return false;
        }
        catch { return false; }
    }

    // 公钥指纹 = 模数 sha256 前 8 位十六进制，与服务端签名载荷里的 key_id 同算法
    //（tools/make_update_key.py 的 key_fingerprint）；对账「服务端用的钥匙」和
    // 「客户端信任的钥匙」全靠它，日志里一眼看出配不配对。
    private static string KeyFingerprint(byte[] modulus)
    {
        using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
        {
            byte[] h = sha.ComputeHash(modulus);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < 4; i++) sb.Append(h[i].ToString("x2"));
            return sb.ToString();
        }
    }

    private static string TrustedKeyIds()
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        for (int i = 0; i < UpdateKey.N_B64.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            try { sb.Append(KeyFingerprint(Convert.FromBase64String(UpdateKey.N_B64[i]))); }
            catch { sb.Append("?"); }
        }
        return sb.ToString();
    }

    /// CI / 手工检查清单：退出码 0=可信 / 2=不可信。
    /// 验签 + 防回滚（manifest_version ≥ floor）+ 防冻结（expires 未过）。
    public static int RunManifestCheck(string file, int floor)
    {
        try
        {
            string json = File.ReadAllText(file, Encoding.UTF8);
            string payloadB64 = JsonTopString(json, "payload");
            string sigB64 = JsonTopString(json, "sig");
            if (payloadB64.Length == 0) { Console.WriteLine("payload: (missing)"); return 2; }
            if (sigB64.Length == 0) { Console.WriteLine("sig: (unsigned) —— NFR-2 拒绝未签名清单"); return 2; }
            byte[] payload = Convert.FromBase64String(payloadB64);
            int ki; string kid;
            if (!VerifyUpdateSig(payload, sigB64, out ki, out kid))
            {
                string serverKid = "unknown";
                try
                {
                    Dictionary<string, object> pm0 = JsonParseObj(Encoding.UTF8.GetString(payload));
                    if (pm0 != null && pm0.ContainsKey("key_id")) serverKid = JsonStr(pm0["key_id"], "unknown");
                }
                catch { }
                Console.WriteLine("sig: INVALID（服务端 key_id=" + serverKid +
                    "，信任链 key_id=[" + TrustedKeyIds() + "]）");
                return 2;
            }
            string payloadJson = Encoding.UTF8.GetString(payload);
            Dictionary<string, object> pm = JsonParseObj(payloadJson);
            long mv = JsonLong(pm != null && pm.ContainsKey("manifest_version") ? pm["manifest_version"] : null, -1);
            long expires = JsonLong(pm != null && pm.ContainsKey("expires") ? pm["expires"] : null, 0);
            Console.WriteLine("sig: VALID  manifest_version=" + mv + "  expires=" + expires +
                "  key_id=" + kid + "（信任链 #" + ki + "）");
            if (mv < floor) { Console.WriteLine("manifest_version " + mv + " < floor " + floor + "（防回滚）"); return 2; }
            if (expires > 0 && expires <= DateTimeOffset.Now.ToUnixTimeSeconds()) { Console.WriteLine("manifest expired（防冻结）"); return 2; }
            Console.WriteLine("MANIFEST OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("manifest check error: " + ex.Message);
            return 2;
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // GitHub 热补丁渠道（FR-HOT-01）
    // ══════════════════════════════════════════════════════════════════
    private class GhRelease
    {
        public bool Has;
        public string Version = "";
        public string AssetName = "";
        public string ExeUrl = "";
        public long ExeSize;
        public string ExeSha256 = "";
        public string Error;
    }

    /// GitHub 下载/校验允许的域（正规 CA，不走自签放行名单）
    private static readonly List<string> GitHubUpdateHosts = new List<string>(new string[] {
        "github.com", "api.github.com",
        "objects.githubusercontent.com", "release-assets.githubusercontent.com"
    });

    /// 拉本仓库最新 Release 的 Windows exe 资产信息。
    /// 匿名 API 60 次/小时；设了 GH_TOKEN 环境变量（CI）则用 Bearer，5000 次/小时。
    private static GhRelease FetchGitHubLatestWindows()
    {
        GhRelease r = new GhRelease();
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/shihaoyu1/wxts-downloader/releases/latest");
            req.UserAgent = "WxtsDownloader-HotPatch/1.0 (windows)";
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 20000;
            string tok = Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string json = sr.ReadToEnd();
                    ParseGitHubRelease(json, r);
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse er = wex.Response as HttpWebResponse;
                int code = er != null ? (int)er.StatusCode : 0;
                string body = "";
                try { using (StreamReader sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd(); }
                catch { }
                if (code == 404) { r.Error = "还没有任何 Release（404）"; return r; }
                if (code == 403 || body.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0)
                { r.Error = "github api rate-limited"; return r; }
                r.Error = code > 0 ? ("github api HTTP " + code) : wex.Message;
                return r;
            }
        }
        catch (Exception ex) { r.Error = ex.Message; }
        return r;
    }

    private static void ParseGitHubRelease(string json, GhRelease r)
    {
        Dictionary<string, object> root = JsonParseObj(json);
        if (root == null) { r.Error = "release json 解析失败"; return; }
        string tag = JsonStr(root.ContainsKey("tag_name") ? root["tag_name"] : null, "");
        if (tag.Length == 0) { r.Error = "release 缺 tag_name"; return; }
        r.Version = tag.TrimStart('v').TrimStart('V');
        object assetsObj;
        if (!root.TryGetValue("assets", out assetsObj)) return;
        List<object> assets = assetsObj as List<object>;
        if (assets == null) return;
        foreach (object ao in assets)
        {
            Dictionary<string, object> a = ao as Dictionary<string, object>;
            if (a == null) continue;
            string name = JsonStr(a.ContainsKey("name") ? a["name"] : null, "");
            if (name.Length == 0 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            r.Has = true;
            r.AssetName = name;
            r.ExeUrl = JsonStr(a.ContainsKey("browser_download_url") ? a["browser_download_url"] : null, "");
            r.ExeSize = JsonLong(a.ContainsKey("size") ? a["size"] : null, 0);
            string digest = JsonStr(a.ContainsKey("digest") ? a["digest"] : null, "");
            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                r.ExeSha256 = digest.Substring(7).ToLowerInvariant();
            break;
        }
    }

    /// CI 端到端：--check-github-update [当前版本占位]。
    /// 拿到确定答案（有更新且下载 URL 可达 / 确认无更新）→ 0；渠道故障 → 2；限流 → 3（软跳过）。
    public static int RunGitHubUpdateCheck(string pretendCurrent)
    {
        string cur = string.IsNullOrEmpty(pretendCurrent) ? AppVersion : pretendCurrent;
        try
        {
            GhRelease gh = FetchGitHubLatestWindows();
            if (gh.Error != null)
            {
                Console.WriteLine("{\"ok\":false,\"current\":\"" + JsonEsc(cur) + "\",\"error\":\"" + JsonEsc(gh.Error) + "\"}");
                return gh.Error == "github api rate-limited" ? 3 : 2;
            }
            bool has = gh.Has && CompareVersions(gh.Version, cur) > 0;
            int head = -1;
            if (has)
            {
                head = HeadStatus(gh.ExeUrl);
                if (head != 200)
                {
                    Console.WriteLine("{\"ok\":false,\"current\":\"" + JsonEsc(cur) + "\",\"latest\":\"" + JsonEsc(gh.Version) +
                        "\",\"exe_asset\":\"" + JsonEsc(gh.AssetName) + "\",\"head_status\":" + head + "}");
                    return 2;
                }
            }
            Console.WriteLine("{\"ok\":true,\"current\":\"" + JsonEsc(cur) + "\",\"latest\":\"" + JsonEsc(gh.Version) +
                "\",\"exe_asset\":\"" + JsonEsc(gh.Has ? gh.AssetName : "") +
                "\",\"size\":" + gh.ExeSize +
                ",\"sha256\":\"" + gh.ExeSha256 + "\"" +
                ",\"has_update\":" + (has ? "true" : "false") +
                ",\"head_status\":" + head + "}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("{\"ok\":false,\"current\":\"" + JsonEsc(cur) + "\",\"error\":\"" + JsonEsc(ex.Message) + "\"}");
            return 2;
        }
    }

    private static int HeadStatus(string url)
    {
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "HEAD";
            req.UserAgent = "WxtsDownloader-HotPatch/1.0 (windows)";
            req.Timeout = 20000;
            req.AllowAutoRedirect = true;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                return (int)resp.StatusCode;
        }
        catch (WebException wex)
        {
            HttpWebResponse hr = wex.Response as HttpWebResponse;
            return hr != null ? (int)hr.StatusCode : -1;
        }
        catch { return -1; }
    }

    /// CI 自检：--selftest-failure-report。合成一个失败任务，走一遍分类 + 报告生成，
    /// 断言关键段落全部出现。0=通过 / 2=失败。
    public static int RunFailureReportSelfTest()
    {
        try
        {
            FailureReport fr = new FailureReport();
            fr.AppVersion = AppVersion;
            fr.TaskId = "selftest" + Guid.NewGuid().ToString("N").Substring(0, 8);
            fr.Stage = "download";
            fr.ErrorType = "link_expired";
            fr.ErrorDescr = "服务器拒绝访问（HTTP 403）。链接可能过期";
            fr.Advice = new List<string>(new string[] { "回站点文件页重新点「多线程」复制链接（30 分钟有效）" });
            fr.Message = "selftest: 远程服务器返回了错误: (403) Forbidden";
            fr.Url = "https://frp-jar.com:22016/api/dl/selftest.bin?sig=x";
            fr.FileName = "selftest.bin";
            fr.SavePath = "";
            fr.TotalHuman = "1.0 MB";
            fr.GotHuman = "256 KB";
            fr.Phase = "Failed";
            fr.Etag = "selftest-etag";
            fr.SslMode = "SSL：自动修复（推荐）";
            fr.Threads = "16";
            fr.ChunkHuman = "512 KB";
            fr.ProbeLine = "size=1.0MB ranges=true bps=131072 etag=selftest-etag";
            fr.SourcesLine = "1 个源：1→https://frp-jar.com:22016/api/dl/…（失败 0）";
            fr.FailedChunksNote = "重试后仍有 3 个分块失败";
            fr.Retries = "11";
            fr.StartedAt = DateTime.Now.AddSeconds(-5).ToString("o");
            fr.CapturedAt = DateTime.Now.ToString("o");
            fr.LogTail = new List<string>(new string[] { "[任务 abc] Downloading", "[x] 失败：(403) Forbidden" });
            string text = fr.BuildText();
            string path = Path.Combine(Path.GetTempPath(), "wxts-failure-report-selftest.txt");
            File.WriteAllText(path, text, new UTF8Encoding(true));
            string[] must = new string[]
            {
                "下载失败报告", "错误类型: link_expired", "建议处理",
                "下载链接: https://frp-jar.com:22016", "已下载: 256 KB",
                "机器可读附录", "\"task_id\"", "selftest"
            };
            int missing = 0;
            foreach (string k in must)
                if (text.IndexOf(k, StringComparison.Ordinal) < 0) { Console.WriteLine("missing marker: " + k); missing++; }
            Console.WriteLine("{\"ok\":" + (missing == 0 ? "true" : "false") + ",\"path\":\"" + JsonEsc(path) +
                "\",\"bytes\":" + text.Length + ",\"missing\":" + missing + "}");
            return missing == 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"" + JsonEsc(ex.Message) + "\"}");
            return 2;
        }
    }

    private void AskUpdate(string ver, string url, string sizeS, string sha256, long manifestVersion, bool fromGitHub)
    {
        DialogResult r = DialogResult.No;
        try
        {
            Invoke(new Action(delegate
            {
                r = MessageBox.Show(this,
                    "发现新版本 " + ver + "（当前 " + AppVersion + "）。\n来源：" +
                    (fromGitHub ? "GitHub Release（sha256 摘要核验）" : "文件站（RSA-SHA256 签名清单验签通过）") +
                    "。\n现在下载并自动替换吗？",
                    "自动更新", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            }));
        }
        catch { return; }
        if (r != DialogResult.Yes) return;
        // 更新包地址必须 https 且域名在对应渠道的可信名单内（校验过的清单也一样，双保险）
        List<string> allow = fromGitHub ? GitHubUpdateHosts : PinnedHosts;
        try
        {
            Uri uu = new Uri(url);
            if (uu.Scheme != Uri.UriSchemeHttps || !allow.Contains(uu.Host))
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
        long wantSize = -1;
        // 0 / 空 = 服务器没给大小：不能当成「必须等于 0」，否则正常包也会被拒
        if (!long.TryParse(sizeS, out wantSize) || wantSize <= 0) wantSize = -1;
        try
        {
            string cur = Application.ExecutablePath;
            // C-20：每轮用独立的临时文件名。以前固定写 %TEMP%\wxts_update_new.exe，
            // 上一轮失败的残留（或杀软/索引器正扫它）会把文件锁住，下载/搬运直接报
            // 「正由另一进程使用」——更新永远装不上。现在：换名 + 顺手清理旧残留。
            string stamp2 = DateTime.Now.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string tmp = Path.Combine(Path.GetTempPath(), "wxts_update_" + stamp2 + ".exe");
            try
            {
                string stale = Path.Combine(Path.GetTempPath(), "wxts_update_new.exe");
                if (File.Exists(stale)) File.Delete(stale);
            }
            catch { }
            try
            {
                foreach (string old in Directory.GetFiles(Path.GetTempPath(), "wxts_update_*.exe"))
                {
                    try { if (old != tmp) File.Delete(old); } catch { }
                }
            }
            catch { }
            // FR-SEC-02：禁止 WebClient 直接覆盖正在运行的自身 exe —— 先下到 .new，验完再换
            DownloadUpdateFile(url, tmp);
            if (wantSize > 0)
            {
                long fsz = new FileInfo(tmp).Length;
                if (fsz != wantSize)
                    throw new Exception("更新包大小不符（应 " + wantSize + "，得 " + fsz + "），拒绝应用");
            }
            if (sha256.Length > 0)
            {
                string got = Sha256File(tmp);
                if (!string.Equals(got, sha256, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("更新包 sha256 不符（可能被替换），拒绝应用");
            }
            Log("[update] manifest_version=" + manifestVersion + " artifact_sha256=" +
                Shorten(sha256, 16) + "… sig_verified=true（FR-SEC-04）");
            // FR-SEC-03 双槽：当前 exe 备份成 .previous（保留回退位）
            try
            {
                File.Copy(cur, cur + ".previous", true);
                Log("[update] 旧版本已备份：" + cur + ".previous");
            }
            catch { }
            try { if (File.Exists(cur + ".old")) File.Delete(cur + ".old"); } catch { }
            try
            {
                // Windows 允许改名正在运行的 exe：cur → .old，.new → cur，然后启动新进程退出
                MoveWithRetry(cur, cur + ".old", 8);
                MoveWithRetry(tmp, cur, 25);   // 新下载的 exe 常被杀软实时扫描锁住，最多等 ~4 秒
            }
            catch (Exception mex)
            {
                // 兜底：退出后由独立 bat 完成覆盖（避免安全软件锁改名时更新直接失败）
                Log("[!] 原地替换失败（" + mex.Message + "），走退出后覆盖");
                string bat = Path.Combine(Path.GetTempPath(), "wxts_selfupdate.bat");
                StringBuilder sb2 = new StringBuilder();
                sb2.AppendLine("@echo off");
                sb2.AppendLine("timeout /t 2 /nobreak >nul");
                sb2.AppendLine("set N=0");
                sb2.AppendLine(":retry");
                sb2.AppendLine("copy /y \"" + tmp + "\" \"" + cur + "\" >nul 2>&1");
                sb2.AppendLine("if not errorlevel 1 goto ok");
                sb2.AppendLine("set /a N+=1");
                sb2.AppendLine("if %N% GEQ 30 goto giveup");
                sb2.AppendLine("timeout /t 1 /nobreak >nul");
                sb2.AppendLine("goto retry");
                sb2.AppendLine(":ok");
                sb2.AppendLine("start \"\" \"" + cur + "\"");
                sb2.AppendLine("del \"" + bat + "\"");
                sb2.AppendLine("exit /b 0");
                sb2.AppendLine(":giveup");
                sb2.AppendLine("start \"\" \"" + cur + "\"");
                sb2.AppendLine("del \"" + bat + "\"");
                File.WriteAllText(bat, sb2.ToString(), Encoding.Default);
                System.Diagnostics.ProcessStartInfo psi2 = new System.Diagnostics.ProcessStartInfo(bat);
                psi2.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
                psi2.CreateNoWindow = true;
                System.Diagnostics.Process.Start(psi2);
                if (!fromGitHub) { SettingSet("last_manifest_version", manifestVersion.ToString()); SaveSettings(); }
                BeginInvoke(new Action(delegate { Application.Exit(); }));
                return;
            }
            if (!fromGitHub) { SettingSet("last_manifest_version", manifestVersion.ToString()); SaveSettings(); }
            Log("[update] 新版本 " + ver + " 已就位，重启…");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cur));
            BeginInvoke(new Action(delegate { Application.Exit(); }));
        }
        catch (Exception ex)
        {
            SetStatus("更新失败：" + ex.Message, Color.FromArgb(255, 150, 150));
            Log("[!] 更新失败：" + ex.Message);
            if (ex.Message.IndexOf("另一进程", StringComparison.Ordinal) >= 0 ||
                ex.Message.IndexOf("being used", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log("[i] 多半是安全软件正在扫描刚下好的 exe：等两三秒再点一次「检查更新」；急用就直接用浏览器从站点下载覆盖。");
            }
        }
    }

    /// 被杀软 / 搜索索引短暂占用时 File.Move 会抛「正由另一进程使用」——退避重试几次基本都能过
    private static void MoveWithRetry(string src, string dst, int tries)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(src, dst);
                return;
            }
            catch (IOException)
            {
                if (i >= tries) throw;
                Thread.Sleep(150 + i * 120);
            }
        }
    }

    private static void DownloadUpdateFile(string url, string dst)
    {
        Exception last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "WxtsUpdater/2";
                req.Timeout = 30000;              // 建连 / 首字节
                req.ReadWriteTimeout = 30000;     // 单次读超时（卡死才断，慢但连续的下载不会被误杀）
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (FileStream fs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buf = new byte[1 << 16];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
                }
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                if (attempt >= 2) break;
                Thread.Sleep(800 + attempt * 1200);   // 网络抖一下 / 被墙一下，重试两次
            }
        }
        throw new Exception("下载更新包失败：" + (last != null ? last.Message : "未知错误") +
                            "（已重试 3 次；急用就用浏览器从站点直接下载覆盖）");
    }

    private static string Sha256File(string path)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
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

    /// C-22：清单里的 size 是 JSON 数字（"size":347648 没引号），老 JsonFind 只认带引号的字符串，
    /// 于是 size 读成空 → 解析成 0 → 校验时「应 0 得 347648」把正常更新包拒了。
    private static string JsonFindNum(string json, string section, string field)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(section) + "\"\\s*:\\s*\\{([^}]*)\\}");
        if (!m.Success) return "";
        Match f = Regex.Match(m.Groups[1].Value, "\"" + Regex.Escape(field) + "\"\\s*:\\s*(\\d+)");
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


    /// FR-RD-02：WS_EX_COMPOSITED —— 整个窗口（含子控件）由 DWM 一次性合成，
    /// 消除自绘背景与控件交替重绘时肉眼可见的撕裂，且不改任何布局。
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x02000000;   // WS_EX_COMPOSITED
            return cp;
        }
    }

    /// 把 Windows 标题栏切成深色，跟界面统一（Win10 1809+ 支持）
    /// 窗口底：深紫渐变 + 两团柔光，给上面的玻璃控件当底
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.CompositingQuality = CompositingQuality.HighQuality;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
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
        Graphics g0 = e.Graphics;
        g0.CompositingQuality = CompositingQuality.HighQuality;
        g0.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (banner != null)
        {
            Graphics g = e.Graphics;
            EnsureBannerScaled(g);
            // 画的是「按设备像素预渲染」的缓存位图，目标矩形映射回设备像素是 1:1，
            // 不再每帧现场重采样 —— 高 DPI 下横幅发糊、忽明忽暗的源头就断在这里（FR-RD-03）。
            if (bannerScaled != null)
                g.DrawImage(bannerScaled, new Rectangle(0, 0, ClientSize.Width, BannerH));
            else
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

    /// FR-RD-03：把横幅按「设备像素」预渲染成位图缓存（HighQualityBicubic + TileFlipXY
    /// 防边缘渗透）。窗口宽度或 DPI 变了才重建，平时每帧只做一次 1:1 blit。
    private void EnsureBannerScaled(Graphics refG)
    {
        try
        {
            float dpi = refG.DpiX;
            if (bannerScaled != null && bannerScaledW == ClientSize.Width &&
                Math.Abs(bannerScaledDpi - dpi) < 0.5f) return;
            int dw = Math.Max(1, (int)Math.Round(ClientSize.Width * dpi / 96.0));
            int dh = Math.Max(1, (int)Math.Round(BannerH * dpi / 96.0));
            Bitmap bmp = new Bitmap(dw, dh);
            using (Graphics bg = Graphics.FromImage(bmp))
            {
                bg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                bg.SmoothingMode = SmoothingMode.AntiAlias;
                bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                bg.CompositingQuality = CompositingQuality.HighQuality;
                using (ImageAttributes ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);
                    bg.DrawImage(banner, new Rectangle(0, 0, dw, dh),
                        0, 0, banner.Width, banner.Height, GraphicsUnit.Pixel, ia);
                }
            }
            Image old = bannerScaled;
            bannerScaled = bmp;
            bannerScaledW = ClientSize.Width;
            bannerScaledDpi = dpi;
            if (old != null) { try { old.Dispose(); } catch { } }
        }
        catch { bannerScaled = null; }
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
        lock (logLock)
        {
            logTail.Add(s);                        // 失败报告要带「最近日志」
            if (logTail.Count > 80) logTail.RemoveAt(0);
            pendingLogs.Enqueue(s);
            if (logFlushTimer != null) logFlushTimer.Enabled = true;
        }
    }

    /// FR-RD-02：把积压的日志一次性画完：先关重绘，批量 AppendText，
    /// 再开重绘并滚到末尾 —— RichTextBox 逐行刷新的闪烁/撕裂从这里消失。
    private void FlushPendingLogs()
    {
        if (IsDisposed || logBox == null) return;
        List<string> batch;
        lock (logLock)
        {
            if (pendingLogs.Count == 0) { if (logFlushTimer != null) logFlushTimer.Enabled = false; return; }
            batch = new List<string>(pendingLogs);
            pendingLogs.Clear();
        }
        try
        {
            SendMessage(logBox.Handle, 0x000B /* WM_SETREDRAW */, IntPtr.Zero, IntPtr.Zero);
            try
            {
                for (int i = 0; i < batch.Count; i++) logBox.AppendText(batch[i] + "\n");
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
            finally
            {
                SendMessage(logBox.Handle, 0x000B, new IntPtr(1), IntPtr.Zero);
                logBox.Invalidate(true);
            }
        }
        catch { }
        lock (logLock) { if (logFlushTimer != null) logFlushTimer.Enabled = pendingLogs.Count > 0; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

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
        lock (logLock) { pendingLogs.Clear(); logTail.Clear(); }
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
        taskId = Guid.NewGuid().ToString("N");      // FR-GEN-01：稳定任务 ID
        eventSeq = 0;
        resourceChanged = false;
        try
        {
            ApplyNetworkMode();
            // ⚠️ 关键：.NET 的 HttpWebRequest 默认「同一主机最多 2 条并发连接」（DefaultConnectionLimit=2），
            // 必须按连接数把这个上限抬起来，多线程才真的多线程。
            TuneDownloader(threadCount);
            // C-04：先把多行输入拆成单个链接再探测
            List<string> urls = SplitUrls(url);
            if (urls.Count == 0) urls.Add(url);
            url = urls[0];
            taskUrl = url;

            SetTaskState("Probing");
            EmitEvent("task.created", "\"src\":\"gui\"");
            ProbeInfo pi = null;
            try
            {
                string effUrl = url;
                pi = ProbeAutoHttps(url, out effUrl);   // FR-SRV-01：隧道 http 501 → 自动升 https
                if (!string.Equals(effUrl, url, StringComparison.Ordinal))
                {
                    Log("[!] 隧道已启用自动 HTTPS（HTTP 访问被 501 拒绝），已自动改用 https 重试（FR-SRV-01）");
                    url = effUrl;
                    urls[0] = effUrl;
                    taskUrl = effUrl;
                    if (urls.Count == 1)
                    { try { BeginInvoke(new Action(delegate { urlBox.Text = effUrl; })); } catch { } }
                }
            }
            catch (WebException we)
            {
                if (we.Response != null) we.Response.Close();
                if (we.Status == WebExceptionStatus.TrustFailure || we.Status == WebExceptionStatus.SecureChannelFailure)
                {
                    Log("[!] SSL/TLS 握手失败，已自动切到兼容模式重试");
                    EnableCompatibleTls(true);
                    pi = ProbeDetailed(url);
                }
                else throw;
            }
            catch (Exception ex)
            {
                if (IsSslError(ex))
                {
                    Log("[!] SSL/TLS 握手失败，已自动切到兼容模式重试");
                    EnableCompatibleTls(true);
                    pi = ProbeDetailed(url);
                }
                else throw;
            }
            if (pi != null) lastProbe = pi;   // 失败报告里带上真实探测结果
            if (pi.Error != null) throw new Exception("探测失败：" + pi.Error);
            if (pi.NotModified) pi.Size = -1;   // 上层用 sidecar 处理，这里视为拿不到大小
            if (pi.Size <= 0) throw new Exception("拿不到文件大小（链接可能无效或已过期）");
            total = pi.Size;
            ctrlEtag = pi.Etag ?? "";
            ctrlLastModified = pi.LastModified ?? "";
            ctrlRanges = pi.Ranges;
            if (!ctrlRanges)
                Log("[!] 服务器不支持分段（Accept-Ranges 缺失），降级为单连接（ranges=false，FR-GEN-03）");
            Interlocked.Exchange(ref gotTotal, 0);
            Interlocked.Exchange(ref retryTotal, 0);   // FR-FAIL-01：失败报告的统计口径
            failedChunksCount = 0;
            lastHttpStatus = 0;

            // ── FR-GEN-04 多源准入：逐个探测，总长完全一致才纳入；不一致记原因并忽略 ──
            List<SourceState> alive = new List<SourceState>();
            foreach (string u in urls)
            {
                if (u == url) { alive.Add(new SourceState { Url = u }); continue; }
                try
                {
                    string ueff = u;
                    ProbeInfo pj = ProbeAutoHttps(u, out ueff);   // FR-SRV-01：镜像同样自动升 https
                    if (pj.Error == null && pj.Size == pi.Size)
                        alive.Add(new SourceState { Url = ueff });
                    else
                        Log("[!] 源不一致，忽略：" + Shorten(u, 50) + "（" +
                            (pj.Error != null ? pj.Error : "大小 " + Human(pj.Size) + " ≠ " + Human(pi.Size)) + "，FR-GEN-04）");
                }
                catch (Exception ex) { Log("[!] 源连不上，已忽略：" + Shorten(u, 50) + "（" + ex.Message + "）"); }
            }
            sources = alive.ToArray();
            if (sources.Length > 1)
                Log("多源模式：" + sources.Length + " 个源同时下，按块轮换；某个源失败会自动绕开");

            Log("文件大小：" + Human(total) + (ctrlEtag.Length > 0 ? "  ETag " + Shorten(ctrlEtag, 20) : ""));
            if (pi.Ranges && pi.BytesPerSec > 0)
            {
                int sug = SuggestThreads(pi);
                Log("检测：单连接约 " + Human((long)pi.BytesPerSec) + "/s · 建议 " + sug + " 线程（当前 " + threadCount + "）");
            }

            string name = !string.IsNullOrEmpty(pi.FileName) ? pi.FileName : SuggestName(url);
            string dir = (saveDirBox != null ? saveDirBox.Text.Trim() : "");
            if (dir.Length == 0) dir = DefaultSaveDir();
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
            if (!Directory.Exists(dir)) dir = DefaultSaveDir();
            string finalCandidate = Path.Combine(dir, name);
            taskName = name;

            // ── FR-UX-03 ETag 侧车：同名文件已存在且资源未变 → 直接跳过重复下载 ──
            Dictionary<string, object> sidecar = ReadEtagSidecar(finalCandidate);
            if (sidecar != null)
            {
                long seTotal = JsonLong(sidecar.ContainsKey("total") ? sidecar["total"] : null, -1);
                if (seTotal == total)
                {
                    string setag = JsonStr(sidecar.ContainsKey("etag") ? sidecar["etag"] : null, "");
                    if (setag.Length > 0)
                    {
                        ProbeInfo pk = ProbeDetailed(url, setag);
                        if (pk.NotModified)
                        {
                            finalPath = finalCandidate; partPath = ""; ctrlPath = "";
                            wholeSha256 = JsonStr(sidecar.ContainsKey("sha256") ? sidecar["sha256"] : null, "");
                            verifyState = "unverified";   // 跳过 ≠ 校验通过
                            Log("资源未变（ETag 304），之前已下载过，跳过重复下载（FR-UX-03）：" + finalPath);
                            SetTaskState("Verifying");
                            EmitEvent("task.skipped_unchanged", "\"reason\":\"etag_304\"");
                            SetTaskState("Completed");
                            RunHook("on_download_complete");
                            SetProgress(1000);
                            SetStatus("✅ 已下载过（资源未变，已跳过）", Color.FromArgb(123, 224, 138));
                            SetSpeed("");
                            return;
                        }
                    }
                }
            }

            if (File.Exists(finalCandidate))
                finalCandidate = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + "-" +
                    DateTime.Now.ToString("HHmmss") + Path.GetExtension(name));
            finalPath = finalCandidate;
            partPath = finalPath + ".part";
            ctrlPath = finalPath + ".wxts.json";
            outPath_ = partPath;    // 进度显示指向 .part（FR-DL-01：完成后才改名）
            Log("保存到：" + finalPath + "（下载中：" + partPath + "）");

            // ── FR-DL-01/02：控制文件加载，跨会话续传 ──
            doneRanges.Clear();
            wholeSha256 = "";
            verifyState = "";
            bool resumed = LoadCtrl();
            long onDiskAlready = SumDone();
            if (!resumed) onDiskAlready = 0;
            Interlocked.Exchange(ref gotTotal, onDiskAlready);
            if (!resumed)
            {
                try { if (File.Exists(ctrlPath)) File.Delete(ctrlPath); } catch { }
            }

            // C-11：先看盘够不够再预分配（续传时只需补缺口）
            long needBytes = Math.Max(0, total - onDiskAlready);
            long freeBytes = -1;
            try { freeBytes = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(finalPath))).AvailableFreeSpace; } catch { }
            if (freeBytes >= 0 && freeBytes < needBytes + 64L * 1024 * 1024)
                throw new Exception("磁盘空间不够：还需约 " + Human(needBytes) + "，目标盘只剩 " + Human(freeBytes));

            using (FileStream fs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
                if (fs.Length != total) fs.SetLength(total);

            startedAt = DateTime.Now;
            Interlocked.Exchange(ref diskBytes, 0);
            netSmooth = 0;
            phase = 1;
            SetVerify(0, "校验：等下载完成（覆盖断言 + 回读校验）");
            reporter = new Thread(ReporterLoop);
            reporter.IsBackground = true;
            reporter.Start();

            SetTaskState("Downloading");
            EmitEvent("task.probe_done", "\"ranges\":" + (ctrlRanges ? "true" : "false"));
            RunHook("on_download_start");
            SaveCtrl();

            // ── 小块队列 + 断点续传（FR-DL-04：minSplit 可配，默认 256KB）──
            long minSplit = 256L * 1024;
            long ms;
            if (long.TryParse(SettingGet("minsplit", "262144"), out ms) && ms >= 64L * 1024 && ms <= 8L * 1024 * 1024)
                minSplit = ms;
            chunkSize = Math.Max(minSplit, Math.Min(8L * 1024 * 1024, total / Math.Max(1, threadCount * 8L)));
            nextChunk = 0;
            Log("分块：" + Human(chunkSize) + " × " + ((total + chunkSize - 1) / chunkSize) + " 块，由 " + threadCount +
                " 条连接抢着下" + (onDiskAlready > 0 ? "（续传：跳过已完成的 " + Human(onDiskAlready) + "）" : ""));

            List<Thread> list = new List<Thread>();
            string err = null;
            List<long> failedChunks = new List<long>();
            for (int i = 0; i < threadCount; i++)
            {
                Thread th = new Thread(delegate ()
                {
                    try
                    {
                        while (!canceling && !resourceChanged)
                        {
                            long idx = Interlocked.Increment(ref nextChunk) - 1;
                            long cs = idx * chunkSize;
                            if (cs >= total) break;
                            if (IsChunkDone(idx)) continue;   // FR-DL-02：上次已完成，跳过
                            long ce = Math.Min(total - 1, cs + chunkSize - 1);
                            try
                            {
                                DownloadChunk(partPath, cs, ce);
                                MarkChunkDone(cs, ce);
                                if (Interlocked.Increment(ref chunkMarks) >= 16)
                                {
                                    Interlocked.Exchange(ref chunkMarks, 0);
                                    SaveCtrl();   // 每 16 块落一次盘（NFR-3）
                                }
                            }
                            catch (ResourceChangedException rcEx)
                            {
                                if (err == null) err = rcEx.Message;
                                resourceChanged = true;   // 整个任务立即失效（FR-DL-03）
                            }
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
            if (!canceling && !resourceChanged && failedChunks.Count > 0)
            {
                failedChunks.Sort();
                Log("[!] 有 " + failedChunks.Count + " 块下载失败，正在串行重试…");
                List<long> still = new List<long>();
                foreach (long idx in failedChunks)
                {
                    if (canceling || resourceChanged) break;
                    long cs = idx * chunkSize;
                    long ce = Math.Min(total - 1, cs + chunkSize - 1);
                    try { DownloadChunk(partPath, cs, ce, 3); MarkChunkDone(cs, ce); }
                    catch (Exception ex) { still.Add(idx); if (err == null) err = ex.Message; }
                }
                failedChunks = still;
            }
            SaveCtrl();   // 终态落盘

            if (canceling && !resourceChanged)
            {
                phase = 0;
                SetTaskState("Paused");
                RunHook("on_download_pause");
                SetStatus("已停止（进度已保存，可续传）", Color.Orange);
                SetSpeed("");
                Log("[!] 已停止（.part 与控制文件已保留，重新开始会续传）");
                return;
            }
            if (resourceChanged)
            {
                try { if (File.Exists(ctrlPath)) File.Delete(ctrlPath); } catch { }
                SetTaskState("Failed");
                EmitEvent("task.failed", "\"error\":\"resource_changed\"");
                RunHook("on_download_error");
                throw new Exception((err != null ? err + "；" : "") +
                    "服务器资源已变更（ETag/总长变化），旧进度作废，请重新开始任务（FR-DL-03）");
            }
            if (failedChunks.Count > 0 || err != null)
            {
                failedChunksCount = failedChunks.Count;   // FR-FAIL-01：进失败报告
                SetTaskState("Failed");
                EmitEvent("task.failed", "\"error\":\"chunks_failed\"");
                RunHook("on_download_error");
                throw new Exception((err != null ? err + "；" : "") + "重试后仍有 " + failedChunks.Count +
                    " 个分块失败，文件不完整（.part 保留，可续传重试）");
            }

            // ══ 第二阶段：校验（FR-DL-06 三级 + FR-DL-07 三重断言）══
            SetTaskState("Verifying");
            EmitEvent("task.verifying", "");
            phase = 2;
            SetVerify(0, "校验：覆盖断言 + 回读校验…");
            SetStatus("校验中…", Color.FromArgb(200, 180, 230));

            bool covered = RangesCoverWhole();
            long diskLen = -1;
            using (FileStream fs2 = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                diskLen = fs2.Length;
            long gotSum = SumDone();
            if (!covered || diskLen != total || gotSum != total)
            {
                string why = !covered ? "块表覆盖不完整（存在空洞）"
                    : (diskLen != total ? "磁盘上 " + diskLen + " 字节，应为 " + total
                    : "块表字节 " + gotSum + " ≠ " + total);
                SetTaskState("Failed");
                EmitEvent("task.failed", "\"error\":\"verify_incomplete\"");
                RunHook("on_download_error");
                SetVerify(0, "校验失败：" + why);
                throw new Exception("VerifyCompletion 断言失败：" + why + "（不改名、.part 保留，FR-DL-07）");
            }

            // FR-UX-06：校验和旁挂存在 → 强校验；否则自洽校验（记录 sha256 备下次复用）
            string expectSha = FindChecksumSidecar(finalPath);
            string shaHex = "";
            try
            {
                using (FileStream vs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] vbuf = new byte[1 << 20];
                    long read = 0;
                    int n, lastP = -1;
                    while ((n = vs.Read(vbuf, 0, vbuf.Length)) > 0)
                    {
                        if (canceling) break;
                        sha.TransformBlock(vbuf, 0, n, null, 0);
                        read += n;
                        int p = total > 0 ? (int)(read * 1000 / total) : 1000;
                        if (p > 1000) p = 1000;
                        if (p != lastP)
                        {
                            lastP = p;
                            SetVerify(p, "校验：回读 " + (p / 10.0).ToString("0.0") + "%  ·  " + Human(read) + " / " + Human(total));
                        }
                    }
                    if (!canceling)
                    {
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        shaHex = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    }
                }
            }
            catch (Exception ex)
            {
                SetVerify(0, "校验跳过：" + ex.Message);
                Log("[!] 校验失败：" + ex.Message);
            }
            wholeSha256 = shaHex;

            if (canceling)
            {
                phase = 0;
                SetTaskState("Paused");
                RunHook("on_download_pause");
                SetVerify(0, "校验：已取消（文件本体已下完，未核对完）");
                SetStatus("已停止（校验中断，重新开始会续校）", Color.Orange);
                SetSpeed("");
                Log("[!] 已取消（校验阶段）");
                return;
            }

            if (expectSha != null && shaHex.Length > 0)
            {
                if (!string.Equals(shaHex, expectSha, StringComparison.OrdinalIgnoreCase))
                {
                    verifyState = "strong";
                    SetTaskState("Failed");
                    EmitEvent("task.failed", "\"error\":\"checksum_mismatch\"");
                    RunHook("on_download_error");
                    SetVerify(0, "校验失败：sha256 与旁挂不符");
                    Log("[!] 旁挂校验和不符：期望 " + Shorten(expectSha, 20) + " 实得 " + Shorten(shaHex, 20) + "（强校验失败，不改名）");
                    SetStatus("下载失败（校验和不符）", Color.FromArgb(255, 120, 120));
                    RecordFailure("verify", new Exception("旁挂校验和不符（checksum_mismatch）：期望 " + Shorten(expectSha, 20) + " 实得 " + Shorten(shaHex, 20)));
                    return;
                }
                verifyState = "strong";
                Log("校验：sha256 与旁挂一致（强校验通过）");
            }
            else if (shaHex.Length > 0)
            {
                verifyState = "self_consistent";
                Log("校验：无旁挂校验和，本次为自洽校验（覆盖+大小+记录 SHA-256），非内容级强校验（FR-DL-06）");
            }
            else
            {
                verifyState = "unverified";
                Log("[!] 校验：未能回读，标记 unverified");
            }

            SaveCtrl();   // sha / verify_state 先进控制文件，再改名
            // ── FR-DL-01：仅 Completed 后才原子重命名为最终文件名 ──
            if (File.Exists(finalPath)) { try { File.Delete(finalPath); } catch { } }
            File.Move(partPath, finalPath);
            try { if (File.Exists(ctrlPath)) File.Delete(ctrlPath); } catch { }
            WriteEtagSidecar(finalPath, ctrlEtag, total, wholeSha256);

            double secs = Math.Max(0.1, (DateTime.Now - startedAt).TotalSeconds);
            Log("✅ 下载完成：" + finalPath);
            Log("耗时 " + secs.ToString("0.0") + " 秒，平均 " + Human((long)(total / secs)) + "/s");
            if (wholeSha256.Length > 0) Log("校验：SHA-256 " + wholeSha256);
            SetProgress(1000);
            SetVerify(1000, "校验完成 · SHA-256 " + (wholeSha256.Length >= 16 ? wholeSha256.Substring(0, 16) + "…" : wholeSha256) +
                " · " + (verifyState == "strong" ? "强校验" : verifyState == "self_consistent" ? "自洽" : "未校验"));
            SetTaskState("Completed");
            RunHook("on_download_complete");
            EmitEvent("task.completed", "\"sha256\":\"" + wholeSha256 + "\"");
            phase = 0;
            SetStatus("✅ 完成  100.0%  （" + (verifyState == "strong" ? "强校验通过" : "自洽校验") + "）",
                Color.FromArgb(123, 224, 138));
            SetSpeed("");
        }
        catch (Exception ex)
        {
            if (taskState != "Failed" && taskState != "Completed")
            {
                SetTaskState("Failed");
                EmitEvent("task.failed", "\"error\":\"" + JsonEsc(ex.Message) + "\"");
                RunHook("on_download_error");
            }
            RecordFailure(taskState == "Verifying" ? "verify" : "download", ex);   // FR-FAIL-01：结构化失败报告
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
        long lastNet = 0, lastDisk = 0, loopTicks = 0;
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
                double avgBps = done / secs;
                string etaText = "";
                if (total > 0 && avgBps > 1024 && shown < total)
                {
                    etaText = " · 预计剩余 " + FmtEta((total - shown) / avgBps);
                }
                SetProgress(permille);
                SetStatus(Human(shown) + " / " + Human(total) + "   " + (permille / 10.0).ToString("0.0") + "%"
                          + " · 已用 " + FmtDur(secs) + etaText);
                SetSpeed("当前 " + Human((long)netSmooth) + "/s · 平均 " + Human((long)avgBps) + "/s");
            }
            netSmooth = netSmooth * 0.55 + netBps * 0.45;
            if (chart != null) chart.Push(netSmooth, FreeGB());
            // FR-DL-01：控制文件周期落盘（6 拍 × 300ms ≈ 1.8s，与每 16 块落盘互补）
            if (phase == 1 && running && !canceling && (++loopTicks % 6) == 0 && partPath != null && partPath.Length > 0)
                SaveCtrl();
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
        public double SampleSecs;    // 实际测速窗口（秒）：太短时提示「仅供参考」
        public long SampleBytes;     // 窗口内实际收到的字节
        public string Error;
        public string FileName;
        public string Etag;          // FR-GEN-03：下载引擎 If-Range 绑定用
        public string LastModified;  // FR-GEN-03：ETag 缺失时的回退基线
        public bool NotModified;     // FR-UX-03：If-None-Match 命中 304 → 资源未变
    }

    /// 无界面自检（FR-UX-02）：--probe <链接> → 结构化 JSON 写 %TEMP%\wxts-probe.json
    /// 并打到 stdout；退出码 0=可下 / 2=失败。替代旧的自由文本。
    public static int RunSelfTest(string url)
    {
        string outPath = Path.Combine(Path.GetTempPath(), "wxts-probe.json");
        int rc = 0;
        string json;
        try
        {
            ProbeInfo pi = ProbeDetailed(url);
            string name = !string.IsNullOrEmpty(pi.FileName) ? pi.FileName : SuggestName(url);
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"ok\":").Append(pi.Error == null && pi.Size > 0 ? "true" : "false")
              .Append(",\"url\":\"").Append(JsonEsc(url)).Append("\"")
              .Append(",\"size\":").Append(pi.Size)
              .Append(",\"ranges\":").Append(pi.Ranges ? "true" : "false")
              .Append(",\"bps\":").Append((long)pi.BytesPerSec)
              .Append(",\"suggest_threads\":").Append(SuggestThreads(pi))
              .Append(",\"name\":\"").Append(JsonEsc(name)).Append("\"")
              .Append(",\"name_source\":\"").Append(string.IsNullOrEmpty(pi.FileName) ? "url" : "content-disposition").Append("\"")
              .Append(",\"etag\":\"").Append(JsonEsc(pi.Etag)).Append("\"")
              .Append(",\"last_modified\":\"").Append(JsonEsc(pi.LastModified)).Append("\"")
              .Append(",\"not_modified\":").Append(pi.NotModified ? "true" : "false")
              .Append(",\"error\":").Append(pi.Error == null ? "null" : "\"" + JsonEsc(pi.Error) + "\"")
              .Append("}");
            json = sb.ToString();
            if (pi.Error != null || pi.Size <= 0) rc = 2;
        }
        catch (Exception ex)
        {
            json = "{\"ok\":false,\"url\":\"" + JsonEsc(url) + "\",\"error\":\"" + JsonEsc(ex.Message) + "\"}";
            rc = 2;
        }
        try { File.WriteAllText(outPath, json + "\r\n", Encoding.UTF8); } catch { }
        Console.WriteLine(json);
        return rc;
    }

    private static long ParseTotal(string contentRange)
    {
        if (string.IsNullOrEmpty(contentRange) || contentRange.IndexOf('/') < 0) return -1;
        long v;
        if (long.TryParse(contentRange.Substring(contentRange.LastIndexOf('/') + 1).Trim(), out v)) return v;
        return -1;
    }

    /// 真下载前先摸一下：文件多大、支不支持分段、单连接能跑多快（FR-GEN-03）。
    /// v2：同时捕获 ETag / Last-Modified（If-Range 绑定），支持 If-None-Match 探测 304。
    private static ProbeInfo ProbeDetailed(string url)
    {
        return ProbeDetailed(url, null);
    }

    private static ProbeInfo ProbeDetailed(string url, string ifNoneMatch)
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
            if (!string.IsNullOrEmpty(ifNoneMatch)) req.Headers["If-None-Match"] = ifNoneMatch;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            {
                pi.Etag = resp.Headers["ETag"];
                pi.LastModified = resp.Headers["Last-Modified"];
                pi.FileName = NameFromDisposition(resp.Headers["Content-Disposition"]);
                if (resp.StatusCode == HttpStatusCode.NotModified)
                {
                    pi.NotModified = true;      // FR-UX-03：资源未变
                    pi.Ranges = true;
                    pi.Size = 0;
                }
                else
                {
                    pi.Ranges = resp.StatusCode == HttpStatusCode.PartialContent;
                    pi.Size = pi.Ranges ? ParseTotal(resp.Headers["Content-Range"]) : resp.ContentLength;
                }
                // C-19：测速要测「稳定段」，别拿开头 512KB 的突发当全程速度。
                // 以前只要收满 512KB 就停，缓冲好的链路几十毫秒就够 → 报出几十 MB/s，
                // 线程建议和「约几秒」全都虚高。现在：至少测 1.2 秒（4MB 封顶），
                // 并且从「读到第一个字节」开始计时（扣掉建连和 TTFB）。
                byte[] buf = new byte[65536];
                long got = 0;
                int n;
                double firstAt = -1;
                const long cap = 4L * 1024 * 1024;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (firstAt < 0) firstAt = sw.Elapsed.TotalSeconds;
                    got += n;
                    double sinceFirst = sw.Elapsed.TotalSeconds - firstAt;
                    if (sinceFirst >= 1.2 && got >= 256 * 1024) break;
                    if (got >= cap) break;
                }
                sw.Stop();
                double measured = firstAt >= 0 ? (sw.Elapsed.TotalSeconds - firstAt) : 0;
                double secs = Math.Max(0.25, measured);
                pi.BytesPerSec = got / secs;
                pi.SampleSecs = secs;
                pi.SampleBytes = got;
            }
        }
        catch (WebException wex)
        {
            HttpWebResponse r304 = wex.Response as HttpWebResponse;
            if (r304 != null && r304.StatusCode == HttpStatusCode.NotModified)
            {
                // 有的 .NET 栈把 304 当异常抛：同样按「资源未变」处理
                pi.NotModified = true;
                pi.Ranges = true;
                pi.Etag = r304.Headers["ETag"];
                pi.LastModified = r304.Headers["Last-Modified"];
                r304.Close();
            }
            else
            {
                if (wex.Response != null) wex.Response.Close();
                pi.Error = wex.Message;
            }
        }
        catch (Exception ex)
        {
            pi.Error = ex.Message;
        }
        return pi;
    }

    // ── FR-SRV-01：SakuraFrp 类隧道启用了「自动 HTTPS」，用 HTTP 访问会吃 501。──
    // 只对内置站点域名（frp-jar.com / 回退 IP）做 http→https 自动升级，别的站不碰。
    private static bool IsTunnelHost(string url)
    {
        try
        {
            string host = new Uri(url).Host;
            lock (certLock) { return PinnedHosts.Contains(host); }
        }
        catch { return false; }
    }

    /// 这个 URL 的主机是不是我们自己的站点（SITE_ORIGINS 里的域名 / 节点 IP）
    private static bool IsSiteHost(string url)
    {
        try
        {
            string host = new Uri(url).Host;
            foreach (string o in SITE_ORIGINS)
            {
                try
                {
                    if (string.Equals(new Uri(o).Host, host, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    /// 探测，必要时自动把内置隧道域名从 http 升级成 https 重试（FR-SRV-01）。
    /// effUrl 返回实际成功的那个链接（调用方应改用它继续下载）。
    private static ProbeInfo ProbeAutoHttps(string url, out string effUrl)
    {
        effUrl = url;
        ProbeInfo pi = ProbeDetailed(url);
        if (pi.Error != null
            && pi.Error.IndexOf("(501)", StringComparison.Ordinal) >= 0
            && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && IsTunnelHost(url))
        {
            string up = "https://" + url.Substring("http://".Length);
            ProbeInfo pj = ProbeDetailed(up);
            if (pj.Error == null)
            {
                effUrl = up;
                return pj;
            }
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
            string effUrl = url;
            ProbeInfo pi = ProbeAutoHttps(url, out effUrl);   // FR-SRV-01：隧道 http→https 自动升级
            bool upgraded = !string.Equals(effUrl, url, StringComparison.Ordinal);
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (seq != probeSeq) return;   // 已经换了链接，丢弃旧结果
                    lastProbe = pi;
                    ShowProbeResult(pi);
                    if (upgraded && probeLabel != null)
                        probeLabel.Text += "（隧道需 https，已自动升级）";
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
        string note = "";
        if (pi.SampleSecs > 0 && pi.SampleSecs < 0.6)
            note = "（测速样本短，仅供参考）";
        else if (eta > 0)
            note = "（单连接约 " + FmtEta(eta) + "，多开更快）";
        probeLabel.ForeColor = Color.FromArgb(123, 224, 138);
        probeLabel.Text = "✓ 可下载 · " + Human(pi.Size) + " · 支持分段 · 单连接 " + speed +
                          " · 建议 " + sug + " 线程" + note;
        SelectThreadsByValue(sug);
    }

    /// 计时格式（下载进度里的「已用」）：mm:ss，超过一小时 h:mm:ss
    private static string FmtDur(double secs)
    {
        long t = (long)Math.Max(0, Math.Round(secs));
        long h = t / 3600, m = (t % 3600) / 60, s = t % 60;
        if (h > 0) return h + ":" + m.ToString("00") + ":" + s.ToString("00");
        return m + ":" + s.ToString("00");
    }

    private static string FmtEta(double secs)
    {
        if (secs < 1) return "1 秒内";
        if (secs < 60) return Math.Round(secs) + " 秒";
        if (secs >= 3600)
        {
            int hh = (int)(secs / 3600);
            int mm = (int)Math.Round((secs - hh * 3600) / 60);
            if (mm == 60) { hh++; mm = 0; }
            return hh + " 小时 " + mm + " 分";
        }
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

    /// FR-DL-03：资源身份变更（ETag/总长不符）→ 整个任务立即失效，不是普通重试错误
    private class ResourceChangedException : Exception
    {
        public ResourceChangedException(string msg) : base(msg) { }
    }

    private void DownloadChunk(string path, long start, long end)
    {
        DownloadChunk(path, start, end, 8);
    }

    /// maxAttempts：正常阶段 8 次；C-05 的兜底串行重试用小预算 3 次。
    /// v2：If-Range 绑定（FR-DL-03）+ 错误分层重试（FR-DL-05）+ 指数退避加 jitter。
    private void DownloadChunk(string path, long start, long end, int maxAttempts)
    {
        long pos = start;
        int attempt = 0;
        while (pos <= end && !canceling && !resourceChanged)
        {
            SourceState src = PickSource();
            string u = src != null ? src.Url : urlBox.Text.Trim();
            HttpWebRequest req = null;
            try
            {
                req = MakeRequest(u, pos, end);
                // FR-DL-03：Range 请求带 If-Range —— 服务器返回 200 说明旧字节已不作数
                if (ctrlEtag.Length > 0) req.Headers["If-Range"] = ctrlEtag;
                else if (ctrlLastModified.Length > 0) req.Headers["If-Range"] = ctrlLastModified;
                lock (activeRequests) activeRequests.Add(req);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    // C-06 + FR-DL-03：必须 206；200 且 ETag 已变 → 资源变更（任务级失效）
                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                    {
                        if (resp.StatusCode == HttpStatusCode.OK)
                        {
                            string netag = resp.Headers["ETag"];
                            if (ctrlEtag.Length > 0 && netag != null && netag != ctrlEtag)
                                throw new ResourceChangedException(
                                    "资源 ETag 已变更（" + Shorten(ctrlEtag, 16) + " → " + Shorten(netag, 16) + "），旧字节不可再拼接");
                        }
                        throw new Exception("源未按 Range 返回 206（得到 HTTP " + (int)resp.StatusCode + "）");
                    }
                    long crStart = ParseContentRangeStart(resp.Headers["Content-Range"]);
                    if (crStart >= 0 && crStart != pos)
                        throw new Exception("Content-Range 起点不符：请求 " + pos + "，得到 " + crStart);
                    long crTotal = ParseTotal(resp.Headers["Content-Range"]);
                    if (crTotal >= 0 && crTotal != total)
                        throw new ResourceChangedException(
                            "Content-Range 总长不符：期望 " + total + "，得到 " + crTotal + "（FR-DL-03）");
                    using (Stream s = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write,
                             FileShare.ReadWrite, 1 << 16, FileOptions.RandomAccess))
                    {
                        fs.Seek(pos, SeekOrigin.Begin);
                        byte[] buf = new byte[256 * 1024];
                        int k;
                        while (pos <= end && (k = s.Read(buf, 0, (int)Math.Min(buf.Length, end - pos + 1))) > 0)
                        {
                            if (canceling || resourceChanged) return;
                            fs.Write(buf, 0, k);
                            pos += k;
                            AddGot(k);
                            Interlocked.Add(ref diskBytes, k);
                        }
                    }
                }
            }
            catch (ResourceChangedException) { throw; }
            catch (Exception ex)
            {
                WebException wex = ex as WebException;
                if (wex != null && wex.Response != null)
                {
                    HttpWebResponse errResp = wex.Response as HttpWebResponse;
                    int code = errResp != null ? (int)errResp.StatusCode : 0;
                    lastHttpStatus = code;   // FR-FAIL-01：失败原因分类口径
                    wex.Response.Close();
                    // FR-DL-05：按错误类型分层，不搞统一计数
                    if (code == 401 || code == 403)
                        throw new Exception("服务器拒绝访问（HTTP " + code + "）。链接可能过期，回网站重新点「多线程」复制。");
                    if (code == 416)
                    {
                        if (src != null) src.Fails = 100;   // 该源立即失效，不可重试
                        throw new Exception("源返回 416（区间已不可用），源标记失效（FR-DL-05）");
                    }
                }
                if (canceling || resourceChanged) return;
                if (src != null && Interlocked.Increment(ref src.Fails) == 3)
                    Log("[!] 源不稳定，暂时绕开：" + Shorten(src.Url, 60));
                if (IsSslError(ex)) EnableCompatibleTls(true);
                Interlocked.Increment(ref retryTotal);   // FR-FAIL-01：块级重试统计
                if (++attempt > maxAttempts) throw;
                // FR-DL-05：指数退避 + jitter（可注入随机源、固定种子可复现）
                int backoff = 250 << Math.Min(attempt, 4);
                Thread.Sleep(backoff + NextJitter(0, 250));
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
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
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
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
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
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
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
        // FR-TX-02：自绘文字统一走 GDI TextRenderer（与标准控件同一条渲染路径）
        TextRenderer.DrawText(g, legend, Font, new Point(8, 2), Color.FromArgb(200, 176, 158, 206));
        TextRenderer.DrawText(g, "峰值 " + HumanStatic((long)netMax) + "/s", Font, new Point(Width - 78, 2),
            Color.FromArgb(120, 156, 134, 184));
    }

    private static string HumanStatic(long v)
    {
        if (v < 1024) return v + " B";
        if (v < 1024L * 1024) return (v / 1024.0).ToString("0") + " KB";
        if (v < 1024L * 1024 * 1024) return (v / 1048576.0).ToString("0.0") + " MB";
        return (v / 1073741824.0).ToString("0.00") + " GB";
    }
}

/// <summary>
/// FR-FAIL-01/02：结构化失败报告。文本形态给人看，末尾附机器可读 JSON 便于脚本/反馈收集。
/// </summary>
public class FailureReport
{
    public string AppVersion = "";
    public string TaskId = "";
    public string Stage = "";
    public string ErrorType = "";
    public string ErrorDescr = "";
    public string Message = "";
    public string Url = "";
    public string FileName = "";
    public string SavePath = "";
    public string TotalHuman = "";
    public string GotHuman = "";
    public string Phase = "";
    public string Etag = "";
    public string SslMode = "";
    public string Threads = "";
    public string ChunkHuman = "";
    public string ProbeLine = "";
    public string SourcesLine = "";
    public string FailedChunksNote = "";
    public string Retries = "";
    public string StartedAt = "";
    public string CapturedAt = "";
    public List<string> Advice;
    public List<string> LogTail;

    public string BuildText()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("妄想天使 · 多线程下载器 —— 下载失败报告");
        sb.AppendLine("======================================================");
        sb.AppendLine("生成时间: " + CapturedAt);
        sb.AppendLine("应用版本: " + AppVersion + "    任务ID: " + TaskId);
        sb.AppendLine("失败阶段: " + Stage + "    任务状态: " + Phase);
        sb.AppendLine();
        sb.AppendLine("【一、失败原因】");
        sb.AppendLine("错误类型: " + ErrorType + " —— " + ErrorDescr);
        sb.AppendLine("原始信息: " + (Message.Length > 0 ? Message.Replace("\r", " ").Replace("\n", " ") : "（无）"));
        if (Advice != null && Advice.Count > 0)
        {
            sb.AppendLine("建议处理:");
            for (int i = 0; i < Advice.Count; i++) sb.AppendLine("  · " + Advice[i]);
        }
        sb.AppendLine();
        sb.AppendLine("【二、任务信息】");
        sb.AppendLine("下载链接: " + (Url.Length > 0 ? Url : "（无）"));
        sb.AppendLine("文件名: " + (FileName.Length > 0 ? FileName : "（未确定）"));
        sb.AppendLine("保存位置: " + (SavePath.Length > 0 ? SavePath : "（未确定）"));
        sb.AppendLine("总大小: " + (TotalHuman.Length > 0 ? TotalHuman : "未知") +
                      "    已下载: " + (GotHuman.Length > 0 ? GotHuman : "0 B"));
        sb.AppendLine("资源ETag: " + (Etag.Length > 0 ? Etag : "（无）"));
        sb.AppendLine();
        sb.AppendLine("【三、探测与网络环境】");
        sb.AppendLine("探测结果: " + ProbeLine);
        sb.AppendLine("SSL模式: " + SslMode + "    连接数: " + Threads +
                      "    分块: " + (ChunkHuman.Length > 0 ? ChunkHuman : "-"));
        sb.AppendLine("多源状态: " + SourcesLine);
        sb.AppendLine("重试统计: 块级重试 " + Retries + " 次" + (FailedChunksNote.Length > 0 ? "；" + FailedChunksNote : ""));
        sb.AppendLine("开始时间: " + (StartedAt.Length > 0 ? StartedAt : "-"));
        sb.AppendLine();
        sb.AppendLine("【四、最近日志】");
        if (LogTail != null && LogTail.Count > 0)
        {
            for (int i = 0; i < LogTail.Count; i++) sb.AppendLine("  " + LogTail[i]);
        }
        else sb.AppendLine("  （无）");
        sb.AppendLine();
        sb.AppendLine("—— 机器可读附录（JSON） ——");
        sb.Append(BuildJson());
        sb.AppendLine();
        return sb.ToString();
    }

    public string BuildJson()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"task_id\":\"").Append(MainForm.JsonEsc(TaskId))
          .Append("\",\"app_version\":\"").Append(MainForm.JsonEsc(AppVersion))
          .Append("\",\"stage\":\"").Append(MainForm.JsonEsc(Stage))
          .Append("\",\"state\":\"").Append(MainForm.JsonEsc(Phase))
          .Append("\",\"error_type\":\"").Append(MainForm.JsonEsc(ErrorType))
          .Append("\",\"error\":\"").Append(MainForm.JsonEsc(Message))
          .Append("\",\"url\":\"").Append(MainForm.JsonEsc(Url))
          .Append("\",\"file\":\"").Append(MainForm.JsonEsc(FileName))
          .Append("\",\"save_path\":\"").Append(MainForm.JsonEsc(SavePath))
          .Append("\",\"total\":\"").Append(MainForm.JsonEsc(TotalHuman))
          .Append("\",\"got\":\"").Append(MainForm.JsonEsc(GotHuman))
          .Append("\",\"ssl_mode\":\"").Append(MainForm.JsonEsc(SslMode))
          .Append("\",\"threads\":\"").Append(MainForm.JsonEsc(Threads))
          .Append("\",\"etag\":\"").Append(MainForm.JsonEsc(Etag))
          .Append("\",\"retries\":\"").Append(MainForm.JsonEsc(Retries))
          .Append("\",\"started_at\":\"").Append(MainForm.JsonEsc(StartedAt))
          .Append("\",\"captured_at\":\"").Append(MainForm.JsonEsc(CapturedAt))
          .Append("\"}");
        return sb.ToString();
    }

    public string SuggestFileName()
    {
        string id = TaskId != null && TaskId.Length > 8 ? TaskId.Substring(0, 8) : (TaskId ?? "task");
        return "wxts失败报告-" + id + "-" + DateTime.Now.ToString("HHmmss") + ".txt";
    }
}