package com.wxts.downloader;
import android.util.TypedValue;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ContentValues;
import android.content.DialogInterface;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Environment;
import android.os.Handler;
import android.os.Looper;
import android.provider.DocumentsContract;
import android.provider.MediaStore;
import android.text.TextUtils;
import android.graphics.drawable.GradientDrawable;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.content.Context;
import android.os.StatFs;
import android.view.Gravity;
import android.view.View;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.ArrayAdapter;
import android.widget.AdapterView;
import android.widget.TextView;
import android.widget.Toast;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.PrintWriter;
import java.io.RandomAccessFile;
import java.io.StringWriter;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLDecoder;
import java.security.SecureRandom;
import java.security.MessageDigest;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import javax.net.ssl.HostnameVerifier;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSession;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

/* JADX INFO: loaded from: classes.dex */
public class MainActivity extends Activity {
    public static final String AppVersion = "2.12";
    private static final int REQ_PICK_DIR = 1001;
    private static final int DEFAULT_THREADS = 16;
    /** 可选连接数：单连 / 普通 / 极限 / 过载（“1 单连”给不支持分段的源用） */
    private static final String[] THREAD_CHOICES = new String[]{
            "1 单连", "8", "16", "24", "32", "48", "64", "96 极限", "128 极限", "192 过载·畜生模式", "256 过载·家里没浮木的，可以试试"
    };
    private static final int[] THREAD_VALUES = new int[]{1, 8, 16, 24, 32, 48, 64, 96, 128, 192, 256};
    /** 写死的站点地址：没下载过也能查更新；隧道节点换了两条都能试 */
    private static final String[] SITE_ORIGINS = new String[]{
            "https://frp-jar.com:22016",
            "https://42.236.89.247:22016"
    };
    /** 隧道节点是自签证书：trust-all 工厂只对 SITE_ORIGINS 的主机逐连接套用（见 tuneTls），
     *  不再 setDefault 全局放行 —— 用户贴的任意地址仍走系统证书校验 */
    private static SSLSocketFactory tunnelSslFactory = null;
    private static HostnameVerifier tunnelHostnameVerifier = null;
    private int threads = DEFAULT_THREADS;
    private ProgressBar bar;
    private ProgressBar verifyBar;      // 第二条：校验进度
    private TextView verifyLabel;
    private SpeedChartView chart;       // 网络速度 + 磁盘剩余 的实时折线
    private long lastSampleBytes;
    private long lastSampleAt;
    private long lastNotifyAt;
    private ScrollView logScroll;
    private TextView logText;
    private SharedPreferences prefs;
    private TextView saveLabel;
    private Button startBtn;
    private TextView statusText;
    private EditText urlInput;
    private Spinner threadSpinner;
    private TextView probeLabel;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private volatile boolean running = false;
    /** 用户点了停止：所有在途连接会被 disconnect，卡住的读立刻抛异常 */
    private volatile boolean canceling = false;
    private final java.util.List<HttpURLConnection> activeConns =
            java.util.Collections.synchronizedList(new java.util.ArrayList<HttpURLConnection>());
    private final AtomicLong gotBytes = new AtomicLong(0);
    private long totalBytes = 0;
    /** 本次下载的 .part 临时文件：失败/取消时删掉（成功路径由 publishToDownloads 删） */
    private volatile File partFile = null;
    /** 多源：同一个文件的若干镜像 */
    private String[] sources = new String[0];
    /** 每个源的连续失败次数：多条线程会同时 +1，必须原子 */
    private AtomicInteger[] srcFails = new AtomicInteger[0];
    private final java.util.concurrent.atomic.AtomicInteger srcCursor = new java.util.concurrent.atomic.AtomicInteger(0);
    private long startTime = 0;
    private final StringBuilder logBuf = new StringBuilder();
    private String saveTreeUri = "";
    /** 失败报告：失败时自动生成一份文本，「失败报告」按钮可导出/分享 */
    private volatile String lastFailureReport = null;
    private volatile String lastFailureFile = "";

    @Override // android.app.Activity
    protected void onCreate(Bundle bundle) {
        super.onCreate(bundle);
        try {
            buildUi();
        } catch (Throwable th) {
            showCrash(th);
        }
    }

    private void showCrash(Throwable th) {
        try {
            StringWriter stringWriter = new StringWriter();
            th.printStackTrace(new PrintWriter(stringWriter));
            new AlertDialog.Builder(this).setTitle("启动失败：" + th.getClass().getSimpleName()).setMessage(stringWriter.toString()).setPositiveButton("关闭", (DialogInterface.OnClickListener) null).show();
        } catch (Throwable th2) {
            finish();
        }
    }

    private void buildUi() {
        trustAllTls();
        final int BG = 0xFF140D1E, CARD = 0xFF221733, TXT = 0xFFF3E6FF, DIM = 0xFFA791C8;

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackground(new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, new int[]{0xFF2C1642, 0xFF140D1E}));

        // ── 顶部横幅：和 Windows 版同一张图 ──
        FrameLayout header = new FrameLayout(this);
        ImageView banner = new ImageView(this);
        banner.setImageResource(R.drawable.banner);
        banner.setScaleType(ImageView.ScaleType.CENTER_CROP);
        header.addView(banner, new FrameLayout.LayoutParams(-1, -1));
        TextView title = new TextView(this);
        title.setText("妄想天使 · 多线程下载器");
        title.setTextColor(0xFFFFFFFF);
        title.setTextSize(TypedValue.COMPLEX_UNIT_SP, 20);
        title.setTypeface(null, android.graphics.Typeface.BOLD);
        title.setShadowLayer(dp(6), 0, dp(2), 0xEE000000);
        title.setGravity(Gravity.BOTTOM);
        FrameLayout.LayoutParams titleLp = new FrameLayout.LayoutParams(-1, -1);
        titleLp.leftMargin = dp(20);
        titleLp.bottomMargin = dp(30);
        header.addView(title, titleLp);
        TextView sub = new TextView(this);
        sub.setText("多开几路连接，绕过单连接限速");
        sub.setTextColor(0xFFEBD6FA);
        sub.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        sub.setShadowLayer(dp(4), 0, dp(1), 0xCC000000);
        FrameLayout.LayoutParams subLp = new FrameLayout.LayoutParams(-1, -2);
        subLp.leftMargin = dp(20);
        subLp.bottomMargin = dp(10);
        header.addView(sub, subLp);
        root.addView(header, new LinearLayout.LayoutParams(-1, dp(150)));

        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        int pad = dp(18);
        body.setPadding(pad, dp(14), pad, pad);

        // ── 链接输入 ──
        this.urlInput = new EditText(this);
        this.urlInput.setHint("https://… 或 http://…");
        this.urlInput.setTextColor(TXT);
        this.urlInput.setHintTextColor(0xFF7A6A92);
        this.urlInput.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        this.urlInput.setSingleLine(false);
        this.urlInput.setMinLines(3);
        this.urlInput.setGravity(Gravity.TOP | Gravity.START);
        this.urlInput.setBackground(glassBg(12));
        this.urlInput.setPadding(dp(12), dp(10), dp(12), dp(10));
        body.addView(this.urlInput, lp(0, 0, 0));

        // ── 检测结果（能不能下 / 建议多少线程）──
        this.probeLabel = new TextView(this);
        this.probeLabel.setText("粘贴链接后自动检测能不能下、该开多少线程");
        this.probeLabel.setTextColor(DIM);
        this.probeLabel.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        body.addView(this.probeLabel, lp(0, 0, 8));

        // ── 连接数 + 开始下载 ──
        LinearLayout row1 = new LinearLayout(this);
        row1.setOrientation(LinearLayout.HORIZONTAL);
        row1.setGravity(Gravity.CENTER_VERTICAL);
        TextView tl = new TextView(this);
        tl.setText("连接数");
        tl.setTextColor(DIM);
        tl.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
        row1.addView(tl);
        this.threadSpinner = new Spinner(this);
        ArrayAdapter<String> threadAdapter = new ArrayAdapter<String>(
                this, android.R.layout.simple_spinner_item, THREAD_CHOICES) {
            @Override
            public View getView(int position, View convertView, android.view.ViewGroup parent) {
                TextView tv = new TextView(MainActivity.this);
                // 收起状态只显示「256 过载 ▾」，完整备注放下拉里，避免一行放不下折成三行
                String label = THREAD_CHOICES[position];
                int dot = label.indexOf('·');
                tv.setText(dot > 0 ? label.substring(0, dot) + " ▾" : label);
                tv.setTextColor(TXT);
                tv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
                tv.setGravity(Gravity.CENTER_VERTICAL);
                tv.setSingleLine(true);
                tv.setEllipsize(android.text.TextUtils.TruncateAt.END);
                tv.setPadding(dp(10), 0, dp(6), 0);
                return tv;
            }

            @Override
            public View getDropDownView(int position, View convertView, android.view.ViewGroup parent) {
                // 下拉项自己做：深色底 + 亮字 + 固定高度，避免系统默认样式在黑底上糊成一片
                TextView tv = new TextView(MainActivity.this);
                tv.setText(THREAD_CHOICES[position]);
                tv.setTextColor(0xFFF3E6FF);
                tv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
                tv.setGravity(Gravity.CENTER_VERTICAL);
                tv.setPadding(dp(14), dp(10), dp(14), dp(10));
                tv.setMinHeight(dp(46));
                tv.setBackgroundColor(0xFF241636);
                return tv;
            }
        };
        this.threadSpinner.setAdapter(threadAdapter);
        this.threadSpinner.setPopupBackgroundResource(android.R.color.transparent);
        this.threadSpinner.setDropDownWidth(dp(290));   // 下拉要比收起状态宽，才放得下完整备注
        this.threadSpinner.setBackgroundColor(0x00000000);
        LinearLayout spinnerBox = new LinearLayout(this);
        spinnerBox.setBackground(glassBg(10));
        LinearLayout.LayoutParams spinLp = new LinearLayout.LayoutParams(0, dp(40), 1.0f);
        spinLp.leftMargin = dp(10);
        spinnerBox.addView(this.threadSpinner, new LinearLayout.LayoutParams(-1, -1));
        row1.addView(spinnerBox, spinLp);
        this.startBtn = new Button(this);
        this.startBtn.setText("开始下载");
        this.startBtn.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15);
        this.startBtn.setTextColor(0xFFFFFFFF);
        this.startBtn.setBackground(accentGlassBg(12));
        LinearLayout.LayoutParams startLp = new LinearLayout.LayoutParams(dp(112), dp(40));
        startLp.leftMargin = dp(10);
        row1.addView(this.startBtn, startLp);
        this.startBtn.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                if (running) {
                    // 停止：先断所有在途连接，卡在 read 上的线程才会立刻退出
                    canceling = true;
                    startBtn.setText("停止中…");
                    startBtn.setEnabled(false);
                    setStatus("正在停止…");
                    cancelActive();
                    return;
                }
                String u = urlInput.getText().toString().trim();
                if (TextUtils.isEmpty(u)) {
                    toast("先粘贴下载链接");
                    return;
                }
                startDownload(u);
            }
        });
        body.addView(row1, lp(0, 0, 12));

        // ── 保存位置 + 两个按钮 ──
        LinearLayout row2 = new LinearLayout(this);
        row2.setOrientation(LinearLayout.HORIZONTAL);
        row2.setGravity(Gravity.CENTER_VERTICAL);
        this.saveLabel = new TextView(this);
        this.saveLabel.setTextColor(DIM);
        this.saveLabel.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        row2.addView(this.saveLabel, new LinearLayout.LayoutParams(0, -2, 1.0f));
        Button folderBtn = new Button(this);
        folderBtn.setText("选择文件夹");
        folderBtn.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        folderBtn.setTextColor(TXT);
        folderBtn.setBackground(glassBg(10));
        folderBtn.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                pickSaveDir();
            }
        });
        row2.addView(folderBtn, new LinearLayout.LayoutParams(dp(84), dp(36)));
        Button updateBtn = new Button(this);
        updateBtn.setText("检查更新");
        updateBtn.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        updateBtn.setTextColor(TXT);
        updateBtn.setBackground(glassBg(10));
        updateBtn.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                checkUpdate(false);
            }
        });
        LinearLayout.LayoutParams updLp = new LinearLayout.LayoutParams(dp(80), dp(36));
        updLp.leftMargin = dp(8);
        row2.addView(updateBtn, updLp);
        Button failBtn = new Button(this);
        failBtn.setText("失败报告");
        failBtn.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        failBtn.setTextColor(TXT);
        failBtn.setBackground(glassBg(10));
        failBtn.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                exportFailureReport();
            }
        });
        LinearLayout.LayoutParams failLp = new LinearLayout.LayoutParams(dp(84), dp(36));
        failLp.leftMargin = dp(8);
        row2.addView(failBtn, failLp);
        body.addView(row2, lp(0, 0, 10));

        // ── 进度 / 状态 / 日志 ──
        this.bar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        this.bar.setMax(1000);
        this.bar.setProgress(0);
        body.addView(this.bar, lp(0, dp(16), 12));

        // 第二条进度：校验（下完读一遍文件算 MD5）
        this.verifyLabel = new TextView(this);
        this.verifyLabel.setText("校验：等待下载完成");
        this.verifyLabel.setTextColor(0xFFA791C8);
        this.verifyLabel.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11);
        body.addView(this.verifyLabel, lp(0, 0, 6));
        this.verifyBar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        this.verifyBar.setMax(1000);
        this.verifyBar.setProgress(0);
        body.addView(this.verifyBar, lp(0, dp(10), 4));

        // 实时折线：网络下载速度 + 磁盘剩余空间
        this.chart = new SpeedChartView(this);
        body.addView(this.chart, lp(0, dp(56), 8));

        this.statusText = new TextView(this);
        this.statusText.setText("等待开始");
        this.statusText.setTextColor(0xFFCFB9E8);
        this.statusText.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
        body.addView(this.statusText, lp(0, 0, 8));
        this.logScroll = new ScrollView(this);
        this.logScroll.setBackground(glassBg(12));
        this.logScroll.setPadding(dp(10), dp(10), dp(10), dp(10));
        this.logText = new TextView(this);
        this.logText.setTextColor(0xFF9C86B8);
        this.logText.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f);
        this.logText.setText("使用步骤：\n" +
                "  1. 打开网站，在任意文件右侧点「多线程」，链接会自动复制（30 分钟有效）\n" +
                "  2. 把链接粘到上面的输入框，会自动检测能不能下、建议开多少线程\n" +
                "  3. 连接数默认听建议；对面单连接限速狠就往右加到 96/128 极限、192/256 过载\n" +
                "  4. 点「开始下载」，完成后自动存到你选的位置\n\n" +
                "提示：隧道用的是自签证书，本程序已默认放行并强制 TLS 1.2；真报 SSL 错误就把系统时间校准再试。");
        this.logScroll.addView(this.logText);
        body.addView(this.logScroll, new LinearLayout.LayoutParams(-1, 0, 1.0f));

        // ── 免责声明（点开看全文）──
        TextView disclaimer = new TextView(this);
        disclaimer.setText("免责声明：个人爱好作品 · 与《绝区零》官方无关（点这里看全文）");
        disclaimer.setTextColor(0xFF8C76A8);
        disclaimer.setTextSize(TypedValue.COMPLEX_UNIT_SP, 10.5f);
        disclaimer.setSingleLine(false);
        disclaimer.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                showDisclaimer();
            }
        });
        body.addView(disclaimer, lp(0, 0, 8));
        root.addView(body, new LinearLayout.LayoutParams(-1, 0, 1.0f));

        this.prefs = getSharedPreferences("wxts", 0);
        this.saveTreeUri = this.prefs.getString("tree", "");
        int savedThreads = this.prefs.getInt("threads", DEFAULT_THREADS);
        int savedIdx = 2;
        for (int k = 0; k < THREAD_VALUES.length; k++) {
            if (THREAD_VALUES[k] == savedThreads) {
                savedIdx = k;
            }
        }
        this.threadSpinner.setSelection(savedIdx);
        this.threads = THREAD_VALUES[savedIdx];
        this.threadSpinner.setOnItemSelectedListener(new AdapterView.OnItemSelectedListener() {
            @Override
            public void onItemSelected(AdapterView<?> adapterView, View view, int i, long j) {
                MainActivity.this.threads = THREAD_VALUES[i];
                MainActivity.this.prefs.edit().putInt("threads", MainActivity.this.threads).apply();
            }

            @Override
            public void onNothingSelected(AdapterView<?> adapterView) {
            }
        });
        refreshSaveLabel();
        setContentView(root);
        // Android 6~9：老版本靠 WRITE_EXTERNAL_STORAGE 写公共下载目录，targetSdk 抬上去之后
        // 这个权限必须运行时申请，否则保存会失败（Android 10+ 走 MediaStore，不需要它）
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                requestPermissions(new String[]{"android.permission.POST_NOTIFICATIONS"}, 9002);
            } catch (Throwable t) {
            }
        }
        if (Build.VERSION.SDK_INT >= 23 && Build.VERSION.SDK_INT <= 28) {
            try {
                if (checkSelfPermission(android.Manifest.permission.WRITE_EXTERNAL_STORAGE) != 0) {
                    requestPermissions(new String[]{android.Manifest.permission.WRITE_EXTERNAL_STORAGE}, 9001);
                }
            } catch (Throwable t) {
                // 申请失败就算了，保存时会退回应用私有目录
            }
        }
        this.urlInput.addTextChangedListener(new android.text.TextWatcher() {
            @Override
            public void beforeTextChanged(CharSequence s, int a, int b, int c) {
            }

            @Override
            public void onTextChanged(CharSequence s, int a, int b, int c) {
            }

            @Override
            public void afterTextChanged(android.text.Editable e) {
                scheduleProbe();
            }
        });
        checkUpdate(true);
    }

private static final String DISCLAIMER =
            "本程序（妄想天使 · 多线程下载器）与配套的「公网文件站」都是个人爱好者出于对《绝区零》中"
            + "「妄想天使」（Angels of Delusion）的喜爱做的非商业作品，不是官方产品，也不代表任何官方立场。\n\n"
            + "1. 与版权方无关：与米哈游 / HoYoverse 及《绝区零》官方没有任何隶属、合作、赞助或授权关系。\n"
            + "2. 无意侵权：名称、图标、横幅里的角色形象等，著作权归原权利人所有；我们只作个人欣赏与非商业展示，"
            + "绝无冒用、抄袭或侵犯任何权利的意图。\n"
            + "3. 不提供游戏资源：本程序只是下载工具，不提供、不传播游戏本体、破解或付费内容。\n"
            + "4. 权利主张：若权利人认为哪里不妥，请发邮件到 3042159810@qq.com，我们会第一时间删除或替换。\n"
            + "5. 使用风险自负：本程序按「现状」提供，不对可用性、安全性作任何担保。\n\n"
            + "如有冒犯，还请见谅 —— 我们只是单纯喜欢这个企划。";

    private void showDisclaimer() {
        new AlertDialog.Builder(this)
                .setTitle("免责声明")
                .setMessage(DISCLAIMER)
                .setPositiveButton("知道了", null)
                .show();
    }
    /** 液态玻璃：半透明白 + 顶部更亮 + 细亮边 */
    private GradientDrawable glassBg(int radiusDp) {
        GradientDrawable d = new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                new int[]{0x3DFFFFFF, 0x1AFFFFFF, 0x26FFFFFF});
        d.setCornerRadius(dp(radiusDp));
        d.setStroke(dp(1), 0x55FFE2FF);
        return d;
    }

    /** 主按钮的玻璃：紫粉渐变 + 高光边 */
    private GradientDrawable accentGlassBg(int radiusDp) {
        GradientDrawable d = new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                new int[]{0xE88C56D4, 0xD05A2B96, 0xC84A2482});
        d.setCornerRadius(dp(radiusDp));
        d.setStroke(dp(1), 0xAAFFE2FF);
        return d;
    }
    private GradientDrawable roundBg(int color, int radiusDp, int strokeColor, int strokeWidthDp) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(color);
        d.setCornerRadius(dp(radiusDp));
        if (strokeWidthDp > 0) {
            d.setStroke(dp(strokeWidthDp), strokeColor);
        }
        return d;
    }

    private final Handler probeHandler = new Handler(Looper.getMainLooper());
    private Runnable probeRunnable;
    private int probeSeq = 0;
    /* 探测时从 Content-Disposition 拿到的文件名（压缩包内单文件直链的 URL 里没有文件名） */
    private String probedFileName = null;
    /* 上次测速的采样窗口（秒）/字节数：太短时提示「仅供参考」，别再虚报 */
    private volatile double probeSampleSecs = 0;
    private volatile long probeSampleBytes = 0;

    /** 计时（下载进度的「已用」）：mm:ss，超过一小时 h:mm:ss */
    private static String fmtDur(double secs) {
        long t = (long) Math.max(0, Math.round(secs));
        long h = t / 3600;
        long m = (t % 3600) / 60;
        long s = t % 60;
        if (h > 0) return String.format("%d:%02d:%02d", h, m, s);
        return String.format("%d:%02d", m, s);
    }

    /** 预计剩余时间：跟电脑版同一套口语 */
    private static String fmtEta(double secs) {
        if (secs < 1) return "1 秒内";
        if (secs < 60) return Math.round(secs) + " 秒";
        if (secs >= 3600) {
            int hh = (int) (secs / 3600);
            int mm = (int) Math.round((secs - hh * 3600) / 60);
            if (mm == 60) { hh++; mm = 0; }
            return hh + " 小时 " + mm + " 分";
        }
        int m = (int) (secs / 60);
        int s = (int) Math.round(secs - m * 60);
        if (s == 60) { m++; s = 0; }
        return m + " 分 " + s + " 秒";
    }

    /** 输入停 800ms 自动检测：能不能下、多大、支不支持分段、单连接多快、建议几条线程 */
    private void scheduleProbe() {
        if (probeRunnable != null) {
            probeHandler.removeCallbacks(probeRunnable);
        }
        probeRunnable = new Runnable() {
            @Override
            public void run() {
                startProbe(urlInput.getText().toString().trim());
            }
        };
        probeHandler.postDelayed(probeRunnable, 800);
    }

    private void startProbe(final String url) {
        if (!url.startsWith("http://") && !url.startsWith("https://")) {
            probeLabel.setTextColor(0xFFA791C8);
            probeLabel.setText("粘贴链接后自动检测能不能下、该开多少线程");
            return;
        }
        final int seq = ++probeSeq;
        probeLabel.setTextColor(0xFFC8B4E6);
        probeLabel.setText("正在检测这个链接…");
        new Thread(new Runnable() {
            @Override
            public void run() {
                long size = -1;
                boolean ranges = false;
                double bps = 0;
                String err = null;
                try {
                    HttpURLConnection c = tuneTls(url, (HttpURLConnection) new URL(url).openConnection());
                    c.setConnectTimeout(15000);
                    c.setReadTimeout(15000);
                    c.setRequestProperty("Range", "bytes=0-524287");
                    c.setRequestProperty("Accept-Encoding", "identity");
                    int code = c.getResponseCode();
                    probedFileName = nameFromDisposition(c.getHeaderField("Content-Disposition"));
                    ranges = code == 206;
                    if (ranges) {
                        String cr = c.getHeaderField("Content-Range");
                        if (cr != null && cr.contains("/")) {
                            size = Long.parseLong(cr.substring(cr.lastIndexOf('/') + 1).trim());
                        }
                    } else if (code == 200) {
                        size = c.getContentLengthLong();
                    } else if (code == 401 || code == 403) {
                        throw new Exception("服务器拒绝访问（HTTP " + code + "）");
                    }
                    long t0 = System.currentTimeMillis();
                    InputStream in = c.getInputStream();
                    byte[] buf = new byte[65536];
                    long got = 0;
                    int n;
                    long firstAt = -1;
                    // 测速要测稳定段：至少 1.2 秒（4MB 封顶），从「读到第一个字节」开始计时，
                    // 不再拿开头几百 KB 的突发当全程速度（以前会虚报成几十 MB/s）
                    while ((n = in.read(buf)) > 0) {
                        if (firstAt < 0) {
                            firstAt = System.currentTimeMillis();
                        }
                        got += n;
                        long since = System.currentTimeMillis() - firstAt;
                        if (since >= 1200 && got >= 256 * 1024) {
                            break;
                        }
                        if (got >= 4L * 1024 * 1024) {
                            break;
                        }
                    }
                    in.close();
                    c.disconnect();
                    long elapsed = firstAt > 0 ? System.currentTimeMillis() - firstAt : 0;
                    double secs = Math.max(0.25, elapsed / 1000.0);
                    bps = got / secs;
                    probeSampleSecs = secs;
                    probeSampleBytes = got;
                } catch (Exception e) {
                    err = e.getMessage();
                }
                final long fSize = size;
                final boolean fRanges = ranges;
                final double fBps = bps;
                final String fErr = err;
                ui.post(new Runnable() {
                    @Override
                    public void run() {
                        if (seq != probeSeq) {
                            return;
                        }
                        applyProbeResult(fSize, fRanges, fBps, fErr);
                    }
                });
            }
        }).start();
    }

    private void applyProbeResult(long size, boolean ranges, double bps, String err) {
        if (err != null) {
            probeLabel.setTextColor(0xFFFF7878);
            probeLabel.setText("✗ 这个链接下不了：" + err);
            return;
        }
        if (size <= 0) {
            probeLabel.setTextColor(0xFFFFB45A);
            probeLabel.setText("⚠ 能连上，但拿不到文件大小（可能不是直链）");
            return;
        }
        if (!ranges) {
            probeLabel.setTextColor(0xFFFFB45A);
            probeLabel.setText("✓ 可下载 · " + human(size) + " · 服务器不支持分段 —— 只能用 1 条连接");
            selectThreadsByValue(1);
            return;
        }
        int sug = suggestThreads(size, bps);
        String note = "";
        if (probeSampleSecs > 0 && probeSampleSecs < 0.6) {
            note = "（测速样本短，仅供参考）";
        } else if (bps > 1024) {
            note = "（单连接约 " + fmtEta(size / bps) + "，多开更快）";
        }
        probeLabel.setTextColor(0xFF7BE08A);
        probeLabel.setText("✓ 可下载 · " + human(size) + " · 支持分段 · 单连接 " + human((long) bps) + "/s · 建议 " + sug + " 线程" + note);
        selectThreadsByValue(sug);
    }

    private static int suggestThreads(long size, double bps) {        if (size <= 2L * 1024 * 1024) return 8;
        int t;
        if (bps >= 5e6) t = 8;
        else if (bps >= 2e6) t = 12;
        else if (bps >= 1e6) t = 16;
        else if (bps >= 500e3) t = 24;
        else if (bps >= 200e3) t = 32;
        else t = 48;
        long maxBySize = Math.max(8, size / (512 * 1024));
        t = (int) Math.min(t, maxBySize);
        if (t > 64) t = 64;
        return Math.max(8, t);
    }

    private void selectThreadsByValue(int want) {
        if (threadSpinner == null) return;
        int best = 1;
        int bestDiff = Integer.MAX_VALUE;
        for (int i = 0; i < THREAD_VALUES.length; i++) {
            int d = Math.abs(THREAD_VALUES[i] - want);
            if (d < bestDiff) {
                bestDiff = d;
                best = i;
            }
        }
        if (threadSpinner.getSelectedItemPosition() != best) {
            threadSpinner.setSelection(best);
        }
    }

    private void refreshSaveLabel() {
        if (this.saveLabel == null) {
            return;
        }
        if (this.saveTreeUri == null || this.saveTreeUri.length() == 0) {
            this.saveLabel.setText("保存到：系统「下载」目录");
        } else {
            this.saveLabel.setText("保存到：已选定的文件夹");
        }
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void pickSaveDir() {
        try {
            Intent intent = new Intent("android.intent.action.OPEN_DOCUMENT_TREE");
            intent.addFlags(67);
            startActivityForResult(intent, REQ_PICK_DIR);
        } catch (Exception e) {
            toast("这个系统不支持选文件夹：" + e.getMessage());
        }
    }

    @Override // android.app.Activity
    protected void onActivityResult(int i, int i2, Intent intent) {
        Uri data;
        super.onActivityResult(i, i2, intent);
        if (i != REQ_PICK_DIR || i2 != -1 || intent == null || (data = intent.getData()) == null) {
            return;
        }
        try {
            getContentResolver().takePersistableUriPermission(data, 3);
        } catch (Exception e) {
        }
        this.saveTreeUri = data.toString();
        if (this.prefs != null) {
            this.prefs.edit().putString("tree", this.saveTreeUri).apply();
        }
        refreshSaveLabel();
        toast("保存位置已改");
    }

    /* JADX INFO: Access modifiers changed from: private */
    /* JADX INFO: Access modifiers changed from: private */
    public void checkUpdate(final boolean z) {
        final java.util.List<String> cands = new java.util.ArrayList<String>();
        String saved = this.prefs != null ? this.prefs.getString("origin", "") : "";
        if (saved != null && saved.length() > 0) {
            cands.add(saved);
        }
        for (int i = 0; i < SITE_ORIGINS.length; i++) {
            if (!cands.contains(SITE_ORIGINS[i])) {
                cands.add(SITE_ORIGINS[i]);
            }
        }
        if (!z) {
            setStatus("正在检查更新…");
        }
        new Thread(new Runnable() {
            @Override
            public void run() {
                String lastErr = null;
                for (int ci = 0; ci < cands.size(); ci++) {
                    String origin = cands.get(ci);
                    try {
                        String json = MainActivity.httpGet(origin + "/api/tool-version");
                        String ver = MainActivity.jsonField(json, "android", "version");
                        String url = MainActivity.jsonField(json, "android", "url");
                        if (ver.length() == 0 || url.length() == 0) {
                            throw new Exception("服务器没返回版本信息");
                        }
                        if (url.startsWith("/")) {
                            url = origin + url;
                        }
                        if (MainActivity.compareVersion(ver, MainActivity.AppVersion) > 0) {
                            MainActivity.this.promptUpdate(ver, url);
                        } else if (!z) {
                            MainActivity.this.setStatus("已是最新版本 " + MainActivity.AppVersion);
                        }
                        return;
                    } catch (Exception e) {
                        lastErr = e.getMessage();
                    }
                }
                if (!z) {
                    MainActivity.this.setStatus("检查更新失败：" + lastErr);
                }
            }
        }).start();
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void promptUpdate(final String str, final String str2) {
        this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.5
            @Override // java.lang.Runnable
            public void run() {
                try {
                    new AlertDialog.Builder(MainActivity.this).setTitle("发现新版本 " + str).setMessage("当前 " + MainActivity.AppVersion + "，是否下载新版安装包？\n下载完成后点安装即可覆盖升级。").setPositiveButton("去下载", new DialogInterface.OnClickListener() { // from class: com.wxts.downloader.MainActivity.5.1
                        @Override // android.content.DialogInterface.OnClickListener
                        public void onClick(DialogInterface dialogInterface, int i) {
                            try {
                                MainActivity.this.startActivity(new Intent("android.intent.action.VIEW", Uri.parse(str2)));
                            } catch (Exception e) {
                                MainActivity.this.toast("打不开浏览器：" + e.getMessage());
                            }
                        }
                    }).setNegativeButton("以后再说", (DialogInterface.OnClickListener) null).show();
                } catch (Exception e) {
                }
            }
        });
    }

    /* JADX INFO: Access modifiers changed from: private */
    public static String httpGet(String str) throws Exception {
        str = upgradeTunnelUrl(str);
        HttpURLConnection httpURLConnection = tuneTls(str, (HttpURLConnection) new URL(str).openConnection());
        httpURLConnection.setConnectTimeout(15000);
        httpURLConnection.setReadTimeout(15000);
        httpURLConnection.setRequestProperty("User-Agent", "WxtsUpdater/1.0 (Android)");
        try {
            InputStream inputStream = httpURLConnection.getInputStream();
            ByteArrayOutputStream byteArrayOutputStream = new ByteArrayOutputStream();
            byte[] bArr = new byte[8192];
            while (true) {
                int i = inputStream.read(bArr);
                if (i <= 0) {
                    inputStream.close();
                    return new String(byteArrayOutputStream.toByteArray(), "UTF-8");
                }
                byteArrayOutputStream.write(bArr, 0, i);
            }
        } finally {
            httpURLConnection.disconnect();
        }
    }

    /* JADX INFO: Access modifiers changed from: private */
    public static String jsonField(String str, String str2, String str3) {
        int iIndexOf = str.indexOf("\"" + str2 + "\"");
        if (iIndexOf < 0) {
            return "";
        }
        int iIndexOf2 = str.indexOf(123, iIndexOf);
        int iIndexOf3 = str.indexOf(125, iIndexOf2);
        if (iIndexOf2 < 0 || iIndexOf3 < 0) {
            return "";
        }
        Matcher matcher = Pattern.compile("\"" + str3 + "\"\\s*:\\s*\"([^\"]*)\"").matcher(str.substring(iIndexOf2, iIndexOf3));
        return matcher.find() ? matcher.group(1) : "";
    }

    /* JADX INFO: Access modifiers changed from: private */
    public static int compareVersion(String str, String str2) {
        int i;
        int i2;
        String[] strArrSplit = str.split("\\.");
        String[] strArrSplit2 = str2.split("\\.");
        int iMax = Math.max(strArrSplit.length, strArrSplit2.length);
        int i3 = 0;
        while (i3 < iMax) {
            try {
                i = i3 < strArrSplit.length ? Integer.parseInt(strArrSplit[i3].trim()) : 0;
            } catch (Exception e) {
                i = 0;
            }
            try {
                i2 = i3 < strArrSplit2.length ? Integer.parseInt(strArrSplit2[i3].trim()) : 0;
            } catch (Exception e2) {
                i2 = 0;
            }
            if (i != i2) {
                return i > i2 ? 1 : -1;
            }
            i3++;
        }
        return 0;
    }

    private LinearLayout.LayoutParams lp(int i, int i2, int i3) {
        if (i == 0) {
            i = -1;
        }
        if (i2 == 0) {
            i2 = -2;
        }
        LinearLayout.LayoutParams layoutParams = new LinearLayout.LayoutParams(i, i2);
        layoutParams.topMargin = dp(i3);
        return layoutParams;
    }

    private int dp(int i) {
        return (int) (i * getResources().getDisplayMetrics().density);
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void toast(final String str) {
        this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.6
            @Override // java.lang.Runnable
            public void run() {
                Toast.makeText(MainActivity.this, str, 0).show();
            }
        });
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void log(final String str) {
        this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.7
            @Override // java.lang.Runnable
            public void run() {
                MainActivity.this.logBuf.append(str).append('\n');
                // 日志封顶 ~200 行：超了就整行砍最老的，免得长任务把内存和 TextView 越撑越大
                StringBuilder buf = MainActivity.this.logBuf;
                int lines = 0;
                for (int p = 0; p < buf.length(); p++) {
                    if (buf.charAt(p) == 10) {
                        lines++;
                    }
                }
                int drop = lines - 200;
                if (drop > 0) {
                    int cut = 0;
                    for (int p = 0; p < buf.length() && drop > 0; p++) {
                        if (buf.charAt(p) == 10) {
                            cut = p + 1;
                            drop--;
                        }
                    }
                    buf.delete(0, cut);
                }
                MainActivity.this.logText.setText(buf.toString());
                MainActivity.this.logScroll.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.7.1
                    @Override // java.lang.Runnable
                    public void run() {
                        MainActivity.this.logScroll.fullScroll(130);
                    }
                });
            }
        });
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void setStatus(final String str) {
        this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.8
            @Override // java.lang.Runnable
            public void run() {
                MainActivity.this.statusText.setText(str);
            }
        });
    }

    /** 只把 trust-all 工厂建出来存着；不再 setDefault 全局放行（套用规则见 tuneTls） */
    private void trustAllTls() {
        initTunnelTls();
    }

    private static void initTunnelTls() {
        if (tunnelSslFactory != null) {
            return;
        }
        try {
            TrustManager[] trustManagerArr = {new X509TrustManager() { // from class: com.wxts.downloader.MainActivity.9
                @Override // javax.net.ssl.X509TrustManager
                public void checkClientTrusted(X509Certificate[] x509CertificateArr, String str) {
                }

                @Override // javax.net.ssl.X509TrustManager
                public void checkServerTrusted(X509Certificate[] x509CertificateArr, String str) {
                }

                @Override // javax.net.ssl.X509TrustManager
                public X509Certificate[] getAcceptedIssuers() {
                    return new X509Certificate[0];
                }
            }};
            SSLContext sSLContext = SSLContext.getInstance("TLS");
            sSLContext.init(null, trustManagerArr, new SecureRandom());
            tunnelSslFactory = sSLContext.getSocketFactory();
            tunnelHostnameVerifier = new HostnameVerifier() { // from class: com.wxts.downloader.MainActivity.10
                @Override // javax.net.ssl.HostnameVerifier
                public boolean verify(String str, SSLSession sSLSession) {
                    return true;
                }
            };
        } catch (Exception e) {
        }
    }

    /** 隧道节点（SITE_ORIGINS 的主机）用自签证书：只对这些地址逐连接放行 TLS；
     *  其它任意 URL（用户贴的链接、保存的 origin）保持系统默认证书校验 */
    private static HttpURLConnection tuneTls(String urlStr, HttpURLConnection conn) {
        if (!(conn instanceof HttpsURLConnection) || !isTunnelUrl(urlStr)) {
            return conn;
        }
        initTunnelTls();
        HttpsURLConnection https = (HttpsURLConnection) conn;
        if (tunnelSslFactory != null) {
            https.setSSLSocketFactory(tunnelSslFactory);
        }
        if (tunnelHostnameVerifier != null) {
            https.setHostnameVerifier(tunnelHostnameVerifier);
        }
        return conn;
    }

    private static boolean isTunnelUrl(String urlStr) {
        try {
            String host = new URL(urlStr).getHost();
            for (int i = 0; i < SITE_ORIGINS.length; i++) {
                if (host.equalsIgnoreCase(new URL(SITE_ORIGINS[i]).getHost())) {
                    return true;
                }
            }
        } catch (Exception e) {
        }
        return false;
    }

    /** 断掉所有在途连接，让阻塞的 read 立刻抛异常 */
    private void cancelActive() {
        synchronized (activeConns) {
            for (HttpURLConnection c : activeConns) {
                try { c.disconnect(); } catch (Exception ignored) { }
            }
            activeConns.clear();
        }
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void startDownload(final String str) {
        this.running = true;
        this.canceling = false;
        this.activeConns.clear();
        this.startBtn.setText("停止");
        this.startBtn.setEnabled(true);
        this.gotBytes.set(0L);
        this.lastSampleBytes = 0L;
        this.lastSampleAt = System.currentTimeMillis();
        if (this.verifyBar != null) this.verifyBar.setProgress(0);
        if (this.verifyLabel != null) this.verifyLabel.setText("校验：等待下载完成");
        if (this.chart != null) this.chart.reset();
        this.totalBytes = 0L;
        this.partFile = null;
        this.startTime = System.currentTimeMillis();
        this.logBuf.setLength(0);
        this.logText.setText("");
        this.bar.setProgress(0);
        setStatus("探测文件大小…");
        // 前台服务：切到后台 / 息屏后进程不会被回收，下载能继续跑
        DownloadKeepAliveService.start(this, "正在探测文件…切到后台也会继续");
        log("链接：" + str);
        try {
            URL url = new URL(str);
            String str2 = url.getProtocol() + "://" + url.getAuthority();
            if (this.prefs != null) {
                this.prefs.edit().putString("origin", str2).apply();
            }
        } catch (Exception e) {
        }
        new Thread(new Runnable() { // from class: com.wxts.downloader.MainActivity.11
            @Override // java.lang.Runnable
            public void run() {
                try {
                    try {
                        MainActivity.this.doDownload(str);
                        MainActivity.this.running = false;
                    } catch (Exception e2) {
                        MainActivity.this.running = false;
                        // 失败/取消都把 .part 垃圾清掉，别在应用私有目录里越积越多
                        MainActivity.this.deletePartFile();
                        if (!MainActivity.this.canceling) {
                            MainActivity.this.log("失败：" + e2.getClass().getSimpleName() + " " + e2.getMessage());
                            MainActivity.this.recordFailure(e2);
                            String msg = e2.getMessage();
                            MainActivity.this.setStatus(msg != null && msg.length() > 0 ? "下载失败：" + msg : "下载失败");
                        }
                        // 取消时 doDownload 里已提示「已停止（文件不完整）」，不再当失败报
                    } finally {
                        // 无论成功/失败/取消，前台服务都收掉，别让通知挂着耗电
                        DownloadKeepAliveService.stop(MainActivity.this);
                        MainActivity.this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.11.1
                            @Override // java.lang.Runnable
                            public void run() {
                                MainActivity.this.startBtn.setText("开始下载");
                                MainActivity.this.startBtn.setEnabled(true);
                            }
                        });
                    }
                } catch (Throwable th) {
                    MainActivity.this.running = false;
                    MainActivity.this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.11.1
                        @Override // java.lang.Runnable
                        public void run() {
                            MainActivity.this.startBtn.setText("开始下载");
                            MainActivity.this.startBtn.setEnabled(true);
                        }
                    });
                    throw th;
                }
            }
        }).start();
    }

    // ─────────────── 失败报告 + 隧道 501 自愈（对齐电脑版 FR-FAIL-01/02、FR-SRV-01） ───────────────
    /** 内置隧道域名只认 https：http 链接自动升 https，别让用户撞上 501 白页 */
    private static String upgradeTunnelUrl(String u) {
        if (u == null) return null;
        String t = u.trim();
        if (t.length() == 0) return t;
        if (isTunnelUrl(t) && t.regionMatches(true, 0, "http://", 0, 7)) {
            return "https://" + t.substring(7);
        }
        return t;
    }

    /** 异常归类成「类型 + 建议」，口径和电脑版失败报告一致 */
    private String[] classifyFailure(Throwable e) {
        String m = e == null ? "" : String.valueOf(e.getMessage());
        String cls = e == null ? "" : e.getClass().getSimpleName();
        String low = m.toLowerCase();
        if (cls.contains("SSL") || low.contains("ssl") || low.contains("handshake") || low.contains("certificate")) {
            return new String[]{"SSL 握手失败", "校准手机时间（开自动同步）；还不行换个网络再试，个别运营商会卡 22016 端口"};
        }
        if (low.contains("timed out") || low.contains("timeout")) {
            return new String[]{"连接超时", "换个网络再试；隧道节点偶尔抽风，回站点重新复制一条新链接（旧的 30 分钟过期）"};
        }
        if (cls.contains("UnknownHost")) {
            return new String[]{"域名解析失败", "检查手机网络 / DNS；域名解析不出来时直接用节点 IP 那条链接"};
        }
        if (low.contains("connection reset") || low.contains("broken pipe") || low.contains("unexpected end")) {
            return new String[]{"连接被中途断开", "多半是对面限速或掐连接，把连接数降到 16 / 8 再试，别开过载"};
        }
        if (low.contains("http 403")) {
            return new String[]{"链接过期或被拒（403）", "回站点重新点一次「多线程」复制新链接（有效期 30 分钟）"};
        }
        if (low.contains("http 404")) {
            return new String[]{"文件不存在（404）", "文件可能被删了或改名了，回站点刷新列表确认"};
        }
        if (low.contains("http 501")) {
            return new String[]{"隧道 501（http 访问了 https 端口）", "把链接开头的 http:// 换成 https://，或直接从站点复制链接"};
        }
        if (low.contains("http 5")) {
            return new String[]{"服务器 5xx", "服务器那边的问题，过几分钟再试；一直这样把报告发我"};
        }
        if (low.contains("磁盘空间不足")) {
            return new String[]{"磁盘空间不足", "清理手机空间，或换一个保存位置再下"};
        }
        if (low.contains("不是分段响应") || low.contains("content-range")) {
            return new String[]{"服务器不支持分段下载", "把连接数改成「1 单连」再试（对面不理 Range 时多开只会把文件写错位）"};
        }
        if (low.contains("校验") || low.contains("md5")) {
            return new String[]{"下载完校验不通过", "多半是中途被掐断，重下一次；一直不过就换连接数或换时间段"};
        }
        if (low.contains("拿不到文件大小")) {
            return new String[]{"探测不到文件大小", "链接可能没签名或已过期，回站点重新复制；个别不支持 Range 的源也会这样"};
        }
        return new String[]{"下载失败", "先重试一次；反复失败把这份报告发我（里面有现场日志）"};
    }

    /** 失败时自动落盘一份报告；「失败报告」按钮可再导出 / 分享 */
    private void recordFailure(Throwable e) {
        try {
            String[] kind = classifyFailure(e);
            StringBuilder sb = new StringBuilder();
            sb.append("妄想天使 · 多线程下载器 —— 下载失败报告\n");
            sb.append("版本：").append(AppVersion).append("（Android）\n");
            sb.append("时间：").append(new java.text.SimpleDateFormat("yyyy-MM-dd HH:mm:ss", java.util.Locale.CHINA).format(new java.util.Date())).append("\n");
            sb.append("机型：").append(Build.MANUFACTURER).append(" ").append(Build.MODEL)
              .append(" · Android ").append(Build.VERSION.RELEASE).append(" (API ").append(Build.VERSION.SDK_INT).append(")\n");
            sb.append("链接：").append(urlInput != null ? urlInput.getText().toString().trim() : "").append("\n");
            sb.append("连接数：").append(threads).append("\n");
            sb.append("已下/总大小：").append(human(gotBytes.get())).append(" / ").append(human(totalBytes)).append("\n");
            sb.append("错误类型：").append(kind[0]).append("\n");
            sb.append("异常：").append(e == null ? "(无)" : (e.getClass().getSimpleName() + ": " + e.getMessage())).append("\n\n");
            sb.append("建议：\n  - ").append(kind[1].replace("；", "\n  - ")).append("\n\n");
            StringWriter sw = new StringWriter();
            if (e != null) e.printStackTrace(new PrintWriter(sw));
            sb.append("堆栈：\n").append(sw.toString()).append("\n");
            String tail = logBuf.toString();
            if (tail.length() > 3000) tail = tail.substring(tail.length() - 3000);
            sb.append("最近日志：\n").append(tail);
            lastFailureReport = sb.toString();
            File dir = getExternalFilesDir(null);
            if (dir == null) dir = getFilesDir();
            File f = new File(dir, "失败报告-" + new java.text.SimpleDateFormat("yyyyMMdd-HHmmss", java.util.Locale.CHINA).format(new java.util.Date()) + ".txt");
            FileOutputStream fos = new FileOutputStream(f);
            fos.write(lastFailureReport.getBytes("UTF-8"));
            fos.close();
            lastFailureFile = f.getAbsolutePath();
            log("[!] 失败报告已生成：" + kind[0] + "（点「失败报告」可导出）");
        } catch (Throwable ignored) {
        }
    }

    /** 一键导出：整份报告 + 分享（微信/QQ/邮件都行） */
    private void exportFailureReport() {
        final String rep = lastFailureReport;
        if (rep == null || rep.length() == 0) {
            toast("还没有失败报告 —— 下载失败后会自动生成，再点这里导出");
            return;
        }
        new AlertDialog.Builder(this)
                .setTitle("失败报告")
                .setMessage(rep.length() > 4000 ? rep.substring(0, 4000) + "\n…（完整版已存到 " + lastFailureFile + "）" : rep)
                .setPositiveButton("分享", new DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(DialogInterface d, int w) {
                        try {
                            Intent it = new Intent(Intent.ACTION_SEND);
                            it.setType("text/plain");
                            it.putExtra(Intent.EXTRA_SUBJECT, "妄想天使下载器 失败报告 " + AppVersion);
                            it.putExtra(Intent.EXTRA_TEXT, rep);
                            startActivity(Intent.createChooser(it, "分享失败报告"));
                        } catch (Exception ex) {
                            toast("分享失败：" + ex.getMessage());
                        }
                    }
                })
                .setNegativeButton("保存位置", new DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(DialogInterface d, int w) {
                        toast("报告已保存：" + lastFailureFile);
                    }
                })
                .show();
    }

    /** 失败/取消时把 .part 临时文件删掉（成功路径由 publishToDownloads 删） */
    private void deletePartFile() {
        File f = this.partFile;
        this.partFile = null;
        if (f != null && f.exists()) {
            try {
                f.delete();
            } catch (Throwable ignored) {
            }
        }
    }

    /* JADX INFO: Access modifiers changed from: private */
    public void doDownload(final String str) throws Exception {
        final long jProbeSize = probeSize(str);
        if (jProbeSize <= 0) {
            throw new Exception("拿不到文件大小，链接可能无效或需要登录");
        }
        this.totalBytes = jProbeSize;

        // 多源：输入框里贴多行链接就当作同一文件的镜像（和电脑版同一套规则）
        java.util.List<String> mirrors = new java.util.ArrayList<String>();
        mirrors.add(str);
        for (String u : str.split("[\\s;]+")) {
            String t = u.trim();
            if (!t.startsWith("http://") && !t.startsWith("https://")) {
                continue;
            }
            if (mirrors.contains(t)) {
                continue;
            }
            try {
                long s2 = probeSize(t);
                if (s2 == jProbeSize) {
                    mirrors.add(t);
                } else {
                    log("[!] 源大小不一致，已忽略：" + t);
                }
            } catch (Exception e) {
                log("[!] 源连不上，已忽略：" + t);
            }
        }
        this.sources = mirrors.toArray(new String[0]);
        this.srcFails = new AtomicInteger[this.sources.length];
        for (int i = 0; i < this.srcFails.length; i++) {
            this.srcFails[i] = new AtomicInteger(0);
        }
        if (this.sources.length > 1) {
            log("多源模式：" + this.sources.length + " 个源同时下，按块轮换；某个源失败会自动绕开");
        }
        log("文件大小：" + human(jProbeSize));
        String strGuessName = (probedFileName != null && probedFileName.length() > 0) ? probedFileName : guessName(str);
        File externalFilesDir = getExternalFilesDir(null);
        if (externalFilesDir == null) {
            externalFilesDir = getFilesDir();
        }
        if (externalFilesDir == null) {
            throw new Exception("拿不到可写目录");
        }
        File file = new File(externalFilesDir, strGuessName + ".part");
        this.partFile = file;
        // 先看磁盘够不够：.part 是稀疏文件，不够也是下到一半才炸，提前报明白
        long freeBytes = -1L;
        try {
            freeBytes = new StatFs(externalFilesDir.getAbsolutePath()).getAvailableBytes();
        } catch (Throwable t) {
            // StatFs 拿不到就跳过预检，照旧往下走
        }
        long needBytes = jProbeSize + 32L * 1024 * 1024;
        if (freeBytes >= 0 && freeBytes < needBytes) {
            throw new Exception("磁盘空间不足：需要约 " + human(needBytes) + "，剩余 " + human(freeBytes));
        }
        RandomAccessFile randomAccessFile = new RandomAccessFile(file, "rw");
        randomAccessFile.setLength(jProbeSize);
        randomAccessFile.close();
        log("临时文件：" + file.getAbsolutePath());
        final int segs = this.threads > 0 ? this.threads : DEFAULT_THREADS;
        setStatus("开始下载，共 " + segs + " 段");
        if (segs >= 192) {
            log("过载模式：开 " + segs + " 条连接，占满带宽，对方可能限速或封 IP");
        } else if (segs >= 96) {
            log("极限模式：开 " + segs + " 条连接，单连接被限速时最有用");
        }
        final long chunkSize = Math.max(256 * 1024, Math.min(8L * 1024 * 1024, jProbeSize / ((long) segs * 8L)));
        final long chunkCount = (jProbeSize + chunkSize - 1) / chunkSize;
        final AtomicLong nextChunk = new AtomicLong(0);
        log("分块：" + human(chunkSize) + " × " + chunkCount + " 块，由 " + segs + " 条连接抢着下");
        ArrayList arrayList = new ArrayList();
        boolean[] zArr = {false};
        final String[] strArr = {""};
        for (int i = 0; i < segs; i++) {
            final boolean[] zArr2 = zArr;
            final File file2 = file;
            Thread thread = new Thread(new Runnable() {
                @Override
                public void run() {
                    try {
                        while (MainActivity.this.running && !MainActivity.this.canceling) {
                            long idx = nextChunk.getAndIncrement();
                            long s = idx * chunkSize;
                            if (s >= jProbeSize) {
                                break;
                            }
                            long e = Math.min(jProbeSize - 1, s + chunkSize - 1);
                            MainActivity.this.downloadChunk(file2, s, e);
                        }
                    } catch (Exception ex) {
                        zArr2[0] = true;
                        strArr[0] = ex.getMessage();
                        MainActivity.this.log("分块失败：" + strArr[0]);
                    }
                }
            });
            thread.start();
            arrayList.add(thread);
        }
        boolean[] zArr3 = zArr;
        String str2 = strGuessName;
        File file3 = file;
        Thread thread2 = new Thread(new Runnable() { // from class: com.wxts.downloader.MainActivity.13
            @Override // java.lang.Runnable
            public void run() {
                while (MainActivity.this.running && !MainActivity.this.canceling) {
                    long j3 = MainActivity.this.gotBytes.get();
                    final int i3 = jProbeSize > 0 ? Math.min(1000, (int) ((1000 * j3) / jProbeSize)) : 0;
                    double elapsedSecs = Math.max(0.1, (System.currentTimeMillis() - MainActivity.this.startTime) / 1000.0);
                    double avgBps = j3 / elapsedSecs;
                    String etaText = "";
                    if (jProbeSize > 0 && avgBps > 1024 && j3 < jProbeSize) {
                        etaText = "  ·  预计剩余 " + MainActivity.fmtEta((jProbeSize - j3) / avgBps);
                    }
                    final String str3 = MainActivity.human(j3) + " / " + MainActivity.human(jProbeSize) + "  " + (((double) i3) / 10.0d) + "%"
                            + "  ·  已用 " + MainActivity.fmtDur(elapsedSecs) + etaText + "  " + MainActivity.this.speedText(j3);
                    // 折线采样：网络速度（按两次采样的差值）+ 磁盘剩余
                    long nowAt = System.currentTimeMillis();
                    double dt = Math.max(0.2, (nowAt - MainActivity.this.lastSampleAt) / 1000.0);
                    double netBps = (j3 - MainActivity.this.lastSampleBytes) / dt;
                    if (netBps < 0) netBps = 0;
                    MainActivity.this.lastSampleBytes = j3;
                    MainActivity.this.lastSampleAt = nowAt;
                    final double fNet = netBps;
                    final double fFree = MainActivity.this.freeGB(file3);
                    MainActivity.this.ui.post(new Runnable() { // from class: com.wxts.downloader.MainActivity.13.1
                        @Override // java.lang.Runnable
                        public void run() {
                            MainActivity.this.bar.setProgress(i3);
                            MainActivity.this.statusText.setText(str3);
                            if (MainActivity.this.chart != null) {
                                MainActivity.this.chart.push(fNet, fFree);
                            }
                        }
                    });
                    // 通知栏每 2 秒更新一次进度（切到后台也能看到）
                    long notifyNow = System.currentTimeMillis();
                    if (notifyNow - MainActivity.this.lastNotifyAt > 2000L) {
                        MainActivity.this.lastNotifyAt = notifyNow;
                        DownloadKeepAliveService.update(MainActivity.this,
                                "正在下载 " + (((double) i3) / 10.0d) + "%  ·  " +
                                MainActivity.human(j3) + " / " + MainActivity.human(jProbeSize), i3);
                    }
                    try {
                        Thread.sleep(400L);
                    } catch (InterruptedException e) {
                        return;
                    }
                }
            }
        });
        thread2.start();
        Iterator it = arrayList.iterator();
        while (it.hasNext()) {
            ((Thread) it.next()).join();
        }
        this.running = false;
        thread2.join(1000L);
        if (canceling) {
            log("[!] 已取消（文件不完整）");
            setStatus("已停止（文件不完整）");
            DownloadKeepAliveService.stop(this);
            throw new Exception("已取消");
        }
        if (!zArr3[0]) {
            // 第二阶段：校验（读一遍 .part 算 MD5，进度打到第二条进度条）
            log("下载完成，开始校验…");
            setStatus("校验中…");
            String md5 = verifyFile(file3, jProbeSize);
            log("下载完成，保存到相册/下载目录…");
            String strPublishToDownloads = publishToDownloads(file3, str2);
            long jMax = Math.max(1L, System.currentTimeMillis() - this.startTime) / 1000;
            log("已完成：" + strPublishToDownloads);
            log("总耗时 " + jMax + " 秒，平均 " + human(jProbeSize / Math.max(1L, jMax)) + "/s");
            setStatus("✅ 完成：" + str2);
            DownloadKeepAliveService.stop(this);
            return;
        }
        throw new Exception("有分段下载失败：" + strArr[0]);
    }

    private long probeSize(String str) throws Exception {
        HttpURLConnection httpURLConnectionOpen = open(str, 0L, 0L);
        // 挑明要 1 字节：探大小顺带探这源理不理 Range（镜像探测时把不分段的源暴露出来）
        httpURLConnectionOpen.setRequestProperty("Range", "bytes=0-0");
        try {
            int responseCode = httpURLConnectionOpen.getResponseCode();
            if (responseCode == 206) {
                String headerField = httpURLConnectionOpen.getHeaderField("Content-Range");
                long j = -1L;
                if (headerField != null && headerField.contains("/")) {
                    try {
                        j = Long.parseLong(headerField.substring(headerField.lastIndexOf(47) + 1).trim());
                    } catch (NumberFormatException nfe) {
                        j = -1L;   // 总大小是“*”（动态内容）：按拿不到大小处理
                    }
                }
                httpURLConnectionOpen.disconnect();
                return j;
            }
            if (responseCode == 200) {
                long contentLengthLong = httpURLConnectionOpen.getContentLengthLong();
                httpURLConnectionOpen.disconnect();
                return contentLengthLong;
            }
            if (responseCode == 401 || responseCode == 403) {
                throw new Exception("服务器拒绝访问（HTTP " + responseCode + "），请确认链接带签名且未过期");
            }
            if (responseCode == 501) {
                throw new Exception("HTTP 501：这条隧道只认 https，把链接开头的 http:// 换成 https:// 再试");
            }
            throw new Exception("HTTP " + responseCode);
        } catch (Throwable th) {
            httpURLConnectionOpen.disconnect();
            throw th;
        }
    }

    private HttpURLConnection open(String str, long j, long j2) throws Exception {
        str = upgradeTunnelUrl(str);            // 内置隧道走 http 会被 SakuraFrp 甩 501，先升 https
        HttpURLConnection httpURLConnection = tuneTls(str, (HttpURLConnection) new URL(str).openConnection());
        httpURLConnection.setConnectTimeout(20000);
        httpURLConnection.setReadTimeout(60000);
        httpURLConnection.setRequestProperty("User-Agent", "WxtsMultiDownloader/1.0 (Android)");
        httpURLConnection.setRequestProperty("Accept-Encoding", "identity");
        if (j2 > j || j > 0) {
            httpURLConnection.setRequestProperty("Range", "bytes=" + j + "-" + j2);
        }
        httpURLConnection.setInstanceFollowRedirects(true);
        return httpURLConnection;
    }

    /* JADX INFO: Access modifiers changed from: private */
    /* JADX INFO: Access modifiers changed from: private */
    /** 轮询挑源：连续失败 3 次的先绕开，全挂就清零重来 */
    private String pickSource() {
        if (this.sources.length == 0) {
            return "";
        }
        for (int k = 0; k < this.sources.length * 2; k++) {
            int i = Math.abs(this.srcCursor.getAndIncrement() % this.sources.length);
            if (this.srcFails[i].get() < 3) {
                return this.sources[i];
            }
        }
        for (int i = 0; i < this.srcFails.length; i++) {
            this.srcFails[i].set(0);
        }
        return this.sources[0];
    }

    private int sourceIndex(String u) {
        for (int i = 0; i < this.sources.length; i++) {
            if (this.sources[i].equals(u)) {
                return i;
            }
        }
        return -1;
    }

    public void downloadChunk(File file, long start, long end) throws Exception {
        long pos = start;
        int attempt = 0;
        // 文件句柄只开一次：以前每轮重试都 new 一个、异常路径还不关，过载模式跑一阵就句柄泄漏
        RandomAccessFile out = new RandomAccessFile(file, "rw");
        try {
            while (pos <= end && this.running && !this.canceling) {
                String u = pickSource();
                int idx = sourceIndex(u);
                HttpURLConnection conn = null;
                try {
                    conn = open(u, pos, end);
                    this.activeConns.add(conn);
                    int code = conn.getResponseCode();
                    // 必须是 206 且 Content-Range 起点等于要写的 pos；200 只在 pos==0（从头开始）
                    // 时可以收。否则对面没理 Range，会把整份文件错位写进 pos 偏移直接毁文件 ——
                    // 宁可算这源失败去重试/换源，也绝不能写
                    if (code != 206 && !(code == 200 && pos == 0)) {
                        throw new Exception("HTTP " + code + "：不是分段响应，拒绝错位写入");
                    }
                    if (code == 206) {
                        long startAt = contentRangeStart(conn.getHeaderField("Content-Range"));
                        if (startAt != pos) {
                            throw new Exception("Content-Range 起点 " + startAt + " != 请求起点 " + pos + "，拒绝写入");
                        }
                    }
                    InputStream in = conn.getInputStream();
                    out.seek(pos);
                    byte[] buf = new byte[262144];
                    int n;
                    while (pos <= end && !this.canceling && (n = in.read(buf)) > 0) {
                        out.write(buf, 0, n);
                        pos += n;
                        this.gotBytes.addAndGet(n);
                    }
                    in.close();
                    if (pos > end || this.canceling) {
                        return;
                    }
                } catch (Exception e) {
                    if (this.canceling) {
                        return;                 // 用户点了停止，disconnect 会抛异常，直接退出
                    }
                    if (idx >= 0) {
                        this.srcFails[idx].incrementAndGet();
                    }
                    if (++attempt > 8) {
                        throw e;
                    }
                    Thread.sleep(300L * Math.min(attempt, 4));
                } finally {
                    if (conn != null) {
                        this.activeConns.remove(conn);
                        try { conn.disconnect(); } catch (Exception ignored) { }
                    }
                }
            }
        } finally {
            try { out.close(); } catch (Exception ignored) { }
        }
    }

    /** 从 “bytes 123-456/789”（或个别服务器的 “bytes=123-…”）里抠出起点 123；解析不了返回 -1（调用方按起点不匹配处理） */
    private static long contentRangeStart(String cr) {
        if (cr == null) {
            return -1L;
        }
        try {
            String s = cr.trim();
            int i = 0;
            while (i < s.length() && !Character.isDigit(s.charAt(i))) {
                i++;
            }
            int dash = s.indexOf('-', i);
            if (i >= s.length() || dash <= i) {
                return -1L;
            }
            return Long.parseLong(s.substring(i, dash).trim());
        } catch (Exception e) {
            return -1L;
        }
    }

    /* JADX INFO: Access modifiers changed from: private */
    public String speedText(long j) {
        return human((long) ((j * 1000.0d) / Math.max(1L, System.currentTimeMillis() - this.startTime))) + "/s";
    }

    /* JADX INFO: Access modifiers changed from: private */
    public static String human(long j) {
        if (j < 1024) {
            return j + " B";
        }
        if (j < 1048576) {
            return String.format("%.0f KB", Double.valueOf(j / 1024.0d));
        }
        return j < 1073741824 ? String.format("%.1f MB", Double.valueOf(j / 1048576.0d)) : String.format("%.2f GB", Double.valueOf(j / 1.073741824E9d));
    }

    private static String guessName(String str) {
        try {
            String path = new URL(str).getPath();
            int iLastIndexOf = path.lastIndexOf(47);
            if (iLastIndexOf >= 0) {
                path = path.substring(iLastIndexOf + 1);
            }
            if (path.contains("%")) {
                path = URLDecoder.decode(path, "UTF-8");
            }
            if (path.isEmpty()) {
                path = "download.bin";
            }
            return path.replaceAll("[\\\\/:*?\"<>|]", "_");
        } catch (Exception e) {
            return "download.bin";
        }
    }

    /* 从 Content-Disposition 取文件名：优先 filename*=UTF-8''…（中文名走这个），退回 filename="…" */
    private static String nameFromDisposition(String cd) {
        if (cd == null || cd.length() == 0) {
            return null;
        }
        try {
            int i = cd.toLowerCase().indexOf("filename*=");
            if (i >= 0) {
                int end = cd.indexOf(';', i);
                String v = end >= 0 ? cd.substring(i, end) : cd.substring(i);
                int q = v.indexOf("''");
                if (q >= 0) {
                    v = v.substring(q + 2);
                } else {
                    v = v.substring(v.indexOf('=') + 1);
                }
                v = URLDecoder.decode(v.trim().replace("\"", "").replace("'", ""), "UTF-8");
                if (v.length() > 0) {
                    return safeName(v);
                }
            }
            i = cd.toLowerCase().indexOf("filename=");
            if (i >= 0) {
                int end = cd.indexOf(';', i);
                String v = end >= 0 ? cd.substring(i, end) : cd.substring(i);
                v = v.substring(v.indexOf('=') + 1).trim().replace("\"", "");
                if (v.length() > 0) {
                    return safeName(v);
                }
            }
        } catch (Exception e) {
            return null;
        }
        return null;
    }

    private static String safeName(String name) {
        String s = name.replaceAll("[\\\\/:*?\"<>|\\r\\n]", "_").trim();
        while (s.startsWith(".")) {
            s = s.substring(1);
        }
        if (s.length() == 0) {
            return "download.bin";
        }
        return s.length() > 150 ? s.substring(0, 150) : s;
    }

    /** 校验阶段：把下载好的文件读一遍算 MD5，进度打到第二条进度条上 */
    private String verifyFile(File f, long total) {
        String hex = "";
        try {
            MessageDigest md = MessageDigest.getInstance("MD5");
            FileInputStream in = new FileInputStream(f);
            byte[] buf = new byte[1 << 20];
            long read = 0;
            int n, lastP = -1;
            while ((n = in.read(buf)) > 0) {
                if (this.canceling) break;
                md.update(buf, 0, n);
                read += n;
                int p = total > 0 ? (int) ((read * 1000L) / total) : 1000;
                if (p > 1000) p = 1000;
                if (p != lastP) {
                    lastP = p;
                    final int fp = p;
                    final long fr = read;
                    final long ft = total;
                    ui.post(new Runnable() {
                        @Override public void run() {
                            if (verifyBar != null) verifyBar.setProgress(fp);
                            if (verifyLabel != null) {
                                verifyLabel.setText("校验：" + (fp / 10.0d) + "%  ·  " + human(fr) + " / " + human(ft));
                            }
                        }
                    });
                }
            }
            in.close();
            byte[] d = md.digest();
            StringBuilder sb = new StringBuilder();
            for (byte b : d) sb.append(String.format("%02x", b));
            hex = sb.toString();
            final String hexf = hex;
            ui.post(new Runnable() {
                @Override public void run() {
                    if (verifyBar != null) verifyBar.setProgress(1000);
                    if (verifyLabel != null) {
                        verifyLabel.setText("校验完成 · MD5 " + hexf.substring(0, Math.min(16, hexf.length())) + "…");
                    }
                }
            });
            log("校验：MD5 " + hex);
        } catch (Exception e) {
            log("[!] 校验失败：" + e.getMessage());
            final String err = String.valueOf(e.getMessage());
            ui.post(new Runnable() {
                @Override public void run() {
                    if (verifyLabel != null) verifyLabel.setText("校验跳过：" + err);
                }
            });
        }
        return hex;
    }

    /** 目标目录所在卷的剩余空间（GB），给折线图第二条线 */
    private double freeGB(File f) {
        try {
            String p = f != null ? f.getAbsolutePath() : getFilesDir().getAbsolutePath();
            StatFs sf = new StatFs(p);
            return sf.getAvailableBytes() / 1073741824.0d;
        } catch (Throwable t) {
            return 0;
        }
    }
    private String publishToDownloads(File file, String str) throws Exception {
        if (this.saveTreeUri != null && this.saveTreeUri.length() > 0) {
            try {
                Uri uri = Uri.parse(this.saveTreeUri);
                Uri uriCreateDocument = DocumentsContract.createDocument(getContentResolver(), DocumentsContract.buildDocumentUriUsingTree(uri, DocumentsContract.getTreeDocumentId(uri)), "application/octet-stream", str);
                if (uriCreateDocument != null) {
                    OutputStream outputStreamOpenOutputStream = getContentResolver().openOutputStream(uriCreateDocument);
                    FileInputStream fileInputStream = new FileInputStream(file);
                    byte[] bArr = new byte[262144];
                    long j = 0;
                    while (true) {
                        int i = fileInputStream.read(bArr);
                        if (i <= 0) {
                            fileInputStream.close();
                            outputStreamOpenOutputStream.close();
                            file.delete();
                            return "选定文件夹/" + str + "（" + human(j) + "）";
                        }
                        outputStreamOpenOutputStream.write(bArr, 0, i);
                        j += (long) i;
                    }
                }
            } catch (Exception e) {
                log("选定文件夹写入失败，改存系统下载目录：" + e.getMessage());
            }
        }
        if (Build.VERSION.SDK_INT >= 29) {
            ContentValues contentValues = new ContentValues();
            contentValues.put("_display_name", str);
            contentValues.put("mime_type", "application/octet-stream");
            Uri uriInsert = getContentResolver().insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, contentValues);
            if (uriInsert == null) {
                throw new Exception("无法创建下载目录条目");
            }
            OutputStream outputStreamOpenOutputStream2 = getContentResolver().openOutputStream(uriInsert);
            FileInputStream fileInputStream2 = new FileInputStream(file);
            byte[] bArr2 = new byte[262144];
            long j2 = 0;
            while (true) {
                int i2 = fileInputStream2.read(bArr2);
                if (i2 <= 0) {
                    fileInputStream2.close();
                    outputStreamOpenOutputStream2.close();
                    file.delete();
                    return "下载/" + str + "（" + human(j2) + "）";
                }
                outputStreamOpenOutputStream2.write(bArr2, 0, i2);
                j2 += (long) i2;
            }
        } else {
            File file2 = new File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), str);
            FileInputStream fileInputStream3 = new FileInputStream(file);
            FileOutputStream fileOutputStream = new FileOutputStream(file2);
            byte[] bArr3 = new byte[262144];
            while (true) {
                int i3 = fileInputStream3.read(bArr3);
                if (i3 <= 0) {
                    fileInputStream3.close();
                    fileOutputStream.close();
                    file.delete();
                    return file2.getAbsolutePath();
                }
                fileOutputStream.write(bArr3, 0, i3);
            }
        }
    }
}

/** 实时折线：网络下载速度（紫）+ 磁盘剩余空间（粉），跟 Steam 下载页那条曲线一个意思 */
class SpeedChartView extends View {
    private static final int CAP = 100;
    private final double[] net = new double[CAP];
    private final double[] free = new double[CAP];
    private int count;
    private int head;
    private final Paint bgPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint gridPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint netPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint freePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint textPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF rect = new RectF();
    private final Path netPath = new Path();
    private final Path freePath = new Path();

    SpeedChartView(Context c) {
        super(c);
        setWillNotDraw(false);
        bgPaint.setColor(0xFF1A1128);
        gridPaint.setColor(0xFF2A1C3A);
        gridPaint.setStrokeWidth(dp(1));
        netPaint.setColor(0xFF7C4CC8);
        netPaint.setStrokeWidth(dp(1.6f));
        netPaint.setStyle(Paint.Style.STROKE);
        freePaint.setColor(0xFFD65CBE);
        freePaint.setStrokeWidth(dp(1.2f));
        freePaint.setStyle(Paint.Style.STROKE);
        textPaint.setColor(0xFFB09ECE);
        textPaint.setTextSize(dp(9));
    }

    private float dp(float v) {
        return v * getResources().getDisplayMetrics().density;
    }

    void reset() {
        count = 0;
        head = 0;
        invalidate();
    }

    void push(double n, double f) {
        net[head] = n;
        free[head] = f;
        head = (head + 1) % CAP;
        if (count < CAP) count++;
        invalidate();
    }

    private int idx(int i) {
        return (head - count + i + CAP * 2) % CAP;
    }

    @Override
    protected void onDraw(Canvas c) {
        float w = getWidth();
        float h = getHeight();
        if (w <= 0 || h <= 0) return;
        rect.set(0, 0, w, h);
        c.drawRoundRect(rect, dp(9), dp(9), bgPaint);
        for (int i = 1; i < 3; i++) {
            float y = dp(16) + (h - dp(22)) * i / 3f;
            c.drawLine(dp(8), y, w - dp(8), y, gridPaint);
        }
        double netMax = 1;
        double fLo = 1e9, fHi = -1e9;
        for (int i = 0; i < count; i++) {
            netMax = Math.max(netMax, net[idx(i)]);
            double v = free[idx(i)];
            if (v > 0) {
                fLo = Math.min(fLo, v);
                fHi = Math.max(fHi, v);
            }
        }
        if (fLo > fHi) {
            fLo = 0;
            fHi = 1;
        }
        double span = Math.max(0.3, (fHi - fLo) * 1.6);
        double mid = (fLo + fHi) / 2;
        drawSeries(c, net, 0, netMax * 1.1, netPath, netPaint);
        drawSeries(c, free, mid - span / 2, mid + span / 2, freePath, freePaint);

        double netNow = count > 0 ? net[(head - 1 + CAP) % CAP] : 0;
        double freeNow = 0;
        for (int i = count - 1; i >= 0 && i >= count - 10; i--) {
            double v = free[idx(i)];
            if (v > 0) {
                freeNow = v;
                break;
            }
        }
        String legend = "网络 " + human((long) netNow) + "/s   ·   磁盘剩余 " + String.format("%.2f", freeNow) + " GB";
        c.drawText(legend, dp(8), dp(12), textPaint);
        c.drawText("峰值 " + human((long) netMax) + "/s", w - dp(78), dp(12), textPaint);
    }

    private void drawSeries(Canvas c, double[] data, double lo, double hi, Path p, Paint paint) {
        if (count < 2 || hi <= lo) return;
        float left = dp(8), right = getWidth() - dp(8), top = dp(16), bottom = getHeight() - dp(6);
        p.reset();
        for (int i = 0; i < count; i++) {
            double v = Math.max(lo, Math.min(data[idx(i)], hi));
            float x = left + (right - left) * i / (float) (count - 1);
            float y = bottom - (bottom - top) * (float) ((v - lo) / (hi - lo));
            if (i == 0) p.moveTo(x, y);
            else p.lineTo(x, y);
        }
        c.drawPath(p, paint);
    }

    private static String human(long v) {
        if (v < 1024) return v + " B";
        if (v < 1048576) return String.format("%.0f KB", v / 1024.0d);
        if (v < 1073741824L) return String.format("%.1f MB", v / 1048576.0d);
        return String.format("%.2f GB", v / 1073741824.0d);
    }
}