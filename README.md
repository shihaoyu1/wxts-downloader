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

2.11 版起，下载引擎补上了一条**可恢复、可校验、可安全升级**的端到端链路：

- **跨会话续传**：进度落在 `<文件>.part` + `<文件>.wxts.json` 控制文件里（已完成的字节区间表，原子写盘）。中途关机/退出，下次重新开始**只重取未完成的区间**，不从零来
- **If-Range 绑定**：每个 `Range` 请求都带资源 ETag；服务器资源变了（ETag/总长不符）会**整体作废重来**，绝不把新旧字节拼在一起
- **三级校验**：同目录有 `.sha256` / `sha256sums.txt` 旁挂 → 强校验；没有 → 自洽校验（覆盖断言 + 大小断言 + 记录 SHA-256）；都没有就明说 `unverified`，**绝不显示「校验通过」**
- **完成三重断言**：块表覆盖 `[0,total)` 无空洞 + 磁盘字节相等 + 校验通过，三者都过才把 `.part` 原子改名成最终文件
- **下载事件 hook**：`settings.ini` 里写 `on_download_complete=…`（占位符 `{file}` `{url}` `{task}` `{dir}`），完成/失败/开始/停止都会执行本地命令
- **结构化自检**：`下载器.exe --probe <链接>` 输出 JSON（大小/Range 支持/建议线程/文件名来源/ETag），退出码 0/2，可脚本化
- **ETag 侧车**：下载完成后写 `<文件>.wxts.etag`；同一文件再遇到 `304 Not Modified` 直接跳过重复下载
- **签名更新链**：`/api/tool-version` 返回 RSA-SHA256 签名清单（版本+大小+sha256+防回滚版本号）；客户端内嵌**公钥信任链**（当前键 + 历史键）**先验签、再落盘、再原子替换**，旧版本留 `.previous` 槽位可回退；签名载荷带 `key_id`（公钥指纹），验签失败时日志直接对出「服务端用的钥匙 vs 客户端信任的钥匙」差在哪

2.12 版起，围绕「翻车也能自救」补了四件事：

- **下载失败原因报告（FR-FAIL）**：任何一步失败（SSL 握手 / 链接过期 403 / 磁盘满 / 服务器资源中途变更 / 校验不过 / 分块重试尽……）都会归类成明确的错误类型 + 建议处理，自动落盘一份报告，主界面新增「失败报告」按钮**一键导出**（文本给人看，末尾附机器可读 JSON）；`--selftest-failure-report` 已进 CI
- **GitHub 热补丁更新渠道（FR-HOT）**：站点隧道挂着、清单未签名、站点版本停更——任何一种都不再把你钉死在旧版上：客户端会再查一遍**本仓库的 GitHub Release**，有新版照常提示（正规 CA https + sha256 摘要核验 + 原子替换），与站点签名清单双通道互为备份；`--check-github-update [版本]` 可命令行自检整条链路（已进 CI）
- **渲染质量修复（FR-RD，不改任何布局）**：**根因修复——`app.config` 里的 PMV2 开关节名原先误写成 `ApplicationConfigurationEntry`（官方节名是 `…ConfigurationSection`），WinForms 的 PerMonitorV2 从未真正生效**，高 DPI / 多屏 DPI 下窗口被 DWM 位图拉伸才是文字模糊的源头；现改为正确节名 + 裸 exe 启动自动补写该开关 + 进程级 `SetProcessDpiAwarenessContext` 兜底；另加 `WS_EX_COMPOSITED` + 日志批量重绘（WM_SETREDRAW）消除闪烁撕裂、横幅按设备像素预渲染不再每帧重采样、全部自绘路径统一 HighQuality 质量档
- **隧道 501 自愈（FR-SRV）**：SakuraFrp 隧道开了「自动 HTTPS」，`http://` 访问会吃 501 —— 现在探测/下载/镜像全程自动升级 `https://` 重试（只对内置隧道域名生效，别的站不碰）；顺带修了客户端只读顶层 `payload/sig`、不认服务端 v2 嵌套 `manifest` 契约的问题（C-17）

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
## 实测（双限速模型，FR-QA-01）

`tools/bench_server.py` 现在有两种**独立**模式，跑分必须标注用的是哪一种：

- `--limit-mode=global`：全局令牌桶，模拟「按 IP / 单出口整体限速」—— 多线程只能在这个总闸门里抢
- `--limit-mode=per-connection`：每连接独立限速（80~360 KB/s 随机抖动），模拟「单连接被限速 / 多链路」—— **这才是做多源/多连接加速对比的唯一合法模式**

| 模式 | 场景 | 耗时 | 平均速度 |
|---|---|---|---|
| per-connection | 固定分段（老算法） | 47.7 s | 1.34 MB/s |
| per-connection | 共享块队列（单源） | 22.1 s | 2.89 MB/s |
| global（1.5 MB/s 总闸门） | 共享块队列（单源） | 22.1 s | 2.89 MB/s |
| per-connection | 共享块队列 + 双镜像 | 22.8 s | 2.80 MB/s |

> 口径说明：上表「global 模式 22.1 s」为**未在双模式基准下复现过的历史观测**（旧版 bench 只有一种混合模型），
> 仅作参考不作基线，不进 Release Notes。多源加速结论只在 `per-connection` 模式下有效 ——
> 在按 IP 整体限速下开多线程不会更快，这是物理上限（见「已知限制」）。

复现：

```bash
python tools/bench_server.py 8077 1.5 --limit-mode=per-connection
python tools/bench_server.py 8078 1.5 --limit-mode=per-connection   # 第二个镜像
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
    /win32manifest:windows\app.manifest ^
    /resource:android\res\drawable\banner.jpg,WxtsBanner ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
    windows\MultiDownloaderGui.cs windows\UpdatePubkey.cs
copy windows\app.config 多线程下载器.exe.config
```

> `banner.jpg` 那行别漏：窗口顶部的横幅是编译时嵌进去的资源（`WxtsBanner`），漏掉编译出来的 exe 顶部就是空白。
> `app.manifest`（PerMonitorV2 高 DPI）与 `app.config`（.NET Framework 4.7+ 的 WinForms DPI 开关）配套使用；`UpdatePubkey.cs` 是更新验签公钥**信任链**（由 `tools/make_update_key.py` 生成，#0 为当前键、其余为历史键）。
>
> **轮换签名密钥（务必按序）**：①`python tools/make_update_key.py`（新私钥写入 `site/update_key.json`，新公钥进链头，历史键自动继承）→ ②把新 `update_key.json` 拷到服务端目录并重启 → ③跑 `python tools/make_update_key.py --verify site/update_key.json windows/UpdatePubkey.cs`（配对自检，不配对会非零退出）→ ④提交 `.cs`、发新客户端。旧私钥的签名由链内历史公钥继续验过，老客户端不再集体「签名验证失败」。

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

- 单源且对方按 IP 整体限速时，任何客户端都无法突破 —— 这是物理上限，加线程只会更快被拉黑（所以多源加速实验只在 `per-connection` 限速模式下做，见上）
- Windows 版依赖 .NET Framework 4.x；安卓版最低 API 24
- 多源要求各镜像**文件大小完全一致**，否则自动忽略
- 安卓端更新走「下载完整 APK → 系统安装器」，不做运行时二进制热补丁（APK 完整性由系统校验）
- 服务端未配置 `update_key.json` 私钥时，站点通道会提示「清单未签名」并拒绝该通道的自动更新（安全默认，不降级）；**GitHub 热补丁渠道不受影响**，仍可从本仓库 Release 更新 Windows 版
- 历史上（v2.17 及更早）客户端只内嵌**单一**公钥：服务端换钥匙的瞬间，老客户端站点通道全部「清单签名验证失败」只能靠 GitHub 渠道自愈（2026-12 就这么翻过一次车）；v2.18 起改为**多键信任链**，服务端正常轮换不再砸断老客户端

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

许可与资产边界详见 [NOTICE](NOTICE) 与 [THIRD_PARTY.md](THIRD_PARTY.md)。
