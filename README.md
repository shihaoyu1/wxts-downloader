![platform](https://img.shields.io/badge/platform-Windows%20%7C%20Android-7c4cc8?style=flat-square)
![ci](https://img.shields.io/github/actions/workflow/status/shihaoyu1/wxts-downloader/ci.yml?branch=main&style=flat-square&label=CI)
![license](https://img.shields.io/badge/license-MIT-d65cbe?style=flat-square)
![release](https://img.shields.io/github/v/release/shihaoyu1/wxts-downloader?style=flat-square&color=d65cbe)
![stars](https://img.shields.io/github/stars/shihaoyu1/wxts-downloader?style=flat-square&color=7c4cc8)
# 妄想天使 · 多线程下载器 + 公网文件站

> 个人爱好者作品，与《绝区零》官方无关。详见文末**免责声明**。

一套自用的小工具：

- **Windows 下载器**（C# / WinForms，单文件编译，免安装）
- **Android 下载器**（Java，无第三方依赖，手工 aapt2/d8 打包）
- **公网文件站**（Python 单文件服务端 + 原生前端，带访问密钥、图形验证码、设备封禁，以及网页内预览：视频边转边播 + 时长总览拖动定位）

下载器不是「线程数越多越快」的玩具，它做了三件真正影响速度的事：

1. **共享块队列**：文件切成固定大小的小块放进队列，谁下完谁领下一块 —— 慢连接不会再拖住整条尾巴
2. **断点续传**：任何一块失败，从已下到的字节位置重新发 `Range`，不重下整块
3. **多源**：链接框里每行贴一个镜像，所有连接在多个源之间轮换；某个源连续失败 3 次自动绕开

还顺带解决了几个容易踩的坑：

- .NET `HttpWebRequest` 默认**同一主机只并发 2 条连接**（`DefaultConnectionLimit = 2`），界面上选 32 线程实际只有 2 条在跑
- .NET 4.0 默认协议是 `Ssl3 / Tls`，Windows 11 早就禁用了，遇到 TLS 1.2 站点会报「未能创建 SSL/TLS 安全通道」
- 热群里「@ 也不理」：唤醒原因排队时被概率类唤醒淹没（桥接程序里修的，不在本仓库）

## 下载（不想自己编译的话）

到 [Releases](https://github.com/shihaoyu1/wxts-downloader/releases/latest) 直接下：

- Windows：`WxtsDownloader-x.y-win.exe`（免安装单文件）
- Android：`WxtsDownloader-x.y-android.apk`（API 24+，装过旧版请先卸载，签名换过）
## 界面

![Windows 版](docs/windows.png)

贴链接就自动探测（大小 / 是否支持分段 / 单连接速度 / 建议线程数）；下载时上面一条「下载」进度、下面一条「校验」进度（下完读一遍文件算 MD5），再下面是一张实时折线图：网络速度 + 磁盘剩余空间。

## 网页预览

文件站里点「预览」就能直接看压缩包里的东西，不用先下载：

- 视频 / 音频 / 图片 / 文本 / PDF 直接在网页里打开
- 几 MB 的小文件先整份载入浏览器再播（隧道只有一两百 KB/s 时，一边下一边播必定卡在第一帧）
- 大视频走**边转边播**：服务端用 ffmpeg 从 ZIP 里顺序读原片，实时转成 480p 的 fragmented MP4，chunked 直接推给浏览器，**全程不写磁盘**（内存只有编码缓冲）
- **时长总览**：进度条上拖到任意秒数，就从那一段重新起转、继续往后放；浅色那截是已缓冲范围；暂停状态下拖动会保持暂停
- **目录树**：预览面板按「文件夹 → 里面的文件」展开，不再是把所有文件平铺成一长条
- **Office / HTML 预览**：xlsx（多工作表、表格）、docx（正文段落）、pptx（每页文字）、csv/tsv、html（沙箱 iframe，脚本不执行）都能直接在网页里看
- **不再二次压缩**：上传的如果本身就是 `.zip/.rar/.7z/.tar/.gz…`，原样保存（加密的 zip 不会被套成 `x.zip.zip`）；`.zip` 可在线预览，`.rar/.7z` 只提供下载和多线程直链
- **加密 zip**：包是带密码的（ZipCrypto / AES）时，网页会让你输一次密码，之后就能列目录、预览、单文件下载；密码只存服务端内存 1 小时，前端拿到的是 pid
- **单个文件单独下载**：预览面板里每一行右边都有 ⬇，顶部还有「下载选中文件」，不用为了一个文件下整个包。链接是签名的（30 分钟、绑定包名+条目名，改一个字节就 403），带 `Range`，支持断点续传和多线程下载器

拖动为什么能做到「指哪打哪」：服务端 `/api/zip-stream?t=秒` 在**输入侧**做 `-ss` seek（内部通过 `/api/zip-raw` 的 `Range` 跳读到目标位置），不是先转完再切。实测拖动后的帧与「从头解码到同一秒」的真值帧 **SSIM = 1.000000**，也就是像素级一致；每次拖动到出画面约 1~2 秒。

代价说清楚：因为不落盘、也没有整片缓存，**往回拖需要重新转那一段**（不能秒回已经放过的内容）。真要做「整片可随意拖」就得后台整片转码，一个 2.4 GB 的片转出来 70~120 MB，还要等第一次转完 —— 这里选了不占磁盘的流式方案。

这套拖动逻辑有回归脚本，用真 Chrome（headless + CDP）跑，不是看截图猜的：

```bash
node tools/pv_seek_test.mjs <访问令牌> <压缩包名> <视频条目名> 0.55
# 也可以对准线上隧道：PV_BASE=https://你的域名:端口 node tools/pv_seek_test.mjs ...
```

它会依次检查：进度条拿到总时长 → 拖到 55% → 起播并持续往后走 → 暂停后拖动仍然暂停 → 点播放能接着放。
## 实测

测试环境：自带限速服务器（`tools/bench_server.py`），单个镜像整体限速 1.5 MB/s，每个连接速度在 80~360 KB/s 之间随机抖动，文件 64 MB。

| 场景 | 耗时 | 平均速度 |
|---|---|---|
| 固定分段（老算法） | 47.7 s | 1.34 MB/s |
| 共享块队列（单源） | 22.1 s | 2.89 MB/s |
| 共享块队列 + 双镜像 | 22.8 s | 2.80 MB/s（两个源各 1.5MB/s 上限，合计翻倍） |

复现：

```bash
python tools/bench_server.py 8077     # 另开一个窗口跑 8078 当第二个镜像
python tools/bench_server.py 8078
# C# 对比程序
csc /target:exe /out:bench.exe tools/bench.cs && bench.exe http://127.0.0.1:8077/file.bin 16 old
csc /target:exe /out:bench2.exe tools/bench2.cs && bench2.exe 16 http://127.0.0.1:8077/file.bin http://127.0.0.1:8078/file.bin
```

## 目录

```
windows/   MultiDownloaderGui.cs   单文件 WinForms 源码（csc 直接编译）
android/   src/ res/ AndroidManifest.xml build-apk.ps1
site/      server.py  +  静态前端（index.html / app.js / style.css / admin.html）
tools/     bench_server.py（限速测试服务器）、bench*.cs、make_icon.py（图标生成）、pv_seek_test.mjs（网页预览的拖动定位回归）
```

## 构建

**Windows**（系统自带 .NET Framework 编译器即可）：

```bat
csc /target:winexe /platform:anycpu /out:多线程下载器.exe ^
    /win32icon:windows\app.ico ^
    /resource:tools\banner.jpg,WxtsBanner ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
    windows\MultiDownloaderGui.cs
```

> `banner.jpg` 那行别漏：窗口顶部的横幅是编译时嵌进去的资源（`WxtsBanner`），漏掉编译出来的 exe 顶部就是空白（体积也会从约 282 KB 掉到 212 KB）。

**Android**（需要 Android SDK build-tools 与 JDK）：

```powershell
powershell -ExecutionPolicy Bypass -File android\build-apk.ps1
```

> 注意：`aapt2` 对中文绝对路径会报 `failed to open directory`，脚本里特意 `cd` 到工程目录用相对路径；`build-tools 34` 的 `d8` 有 NPE，脚本用的是 35。

**文件站**：

```bash
python site/server.py --port 8000
```

首次运行会生成 `config.json`（管理员口令、访问密钥、下载链接密钥）。**这些配置文件不要提交到仓库**，`.gitignore` 已经排除。

## 已知限制

- 单源且对方按 IP 整体限速时，任何客户端都无法突破 —— 这是物理上限，加线程只会更快被拉黑
- Windows 版依赖 .NET Framework 4.x；安卓版最低 API 24
- 多源要求各镜像**文件大小完全一致**，否则自动忽略

---

如果这个小工具帮你把文件下快了，**点个 ⭐ Star** 就是最好的鼓励，也能让更多人看到它。

## 免责声明

本仓库以及配套的「公网文件站」，均为个人爱好者出于对《绝区零》中「妄想天使」（Angels of Delusion）的喜爱而制作的**非商业作品**，不是官方产品，也不代表任何官方立场。

1. **与版权方无关**：与米哈游 / HoYoverse 及《绝区零》官方没有任何隶属、合作、赞助或授权关系。
2. **无意侵权**：名称、图标、横幅中出现的角色形象等，其著作权归原权利人所有。我们仅出于个人欣赏与非商业展示使用，绝无冒用、抄袭或侵犯任何权利的意图。
3. **不提供游戏资源**：本站只是自用的文件暂存与传输工具，不提供、不传播游戏本体、破解补丁或任何付费内容。
4. **权利主张**：若权利人认为本站或软件中的任何内容不妥，请通过邮箱 **3042159810@qq.com** 联系作者，我们会在第一时间删除或替换相关内容。
5. **使用风险自负**：本站与软件按「现状」提供，不对可用性、安全性作任何担保。

如有冒犯，还请见谅 —— 我们只是单纯喜欢这个企划。
