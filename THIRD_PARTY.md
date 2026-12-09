# 第三方组件清单

本项目的体量约束（规格 §1.3）：服务端为纯 Python 标准库单进程；
Windows 客户端为 .NET Framework 4.x 单文件；Android 客户端无第三方依赖。

| 组件 | 用途 | 位置 | 许可 |
|---|---|---|---|
| .NET Framework 4.x（编译目标） | Windows 客户端运行时（系统自带） | — | 微软 EULA |
| Android SDK（aapt2/d8/apksigner） | Android 客户端构建工具链 | 构建时安装 | Apache-2.0（工具） |
| Python 标准库 | 文件站服务端 | 系统 Python | PSF |
| ffmpeg / ffprobe | ZIP 内音视频预览转码（**可选**外部工具，站点部署方自备，声明版本即可） | 不随仓库分发 | LGPL/GPL（按所选构建） |
| Chrome（headless） | tools/*.mjs 回归脚本驱动（开发期工具，非发布物） | 开发机本地安装 | — |

仓库内所有受版权保护的游戏相关美术资产均见 NOTICE 第 3 条，
不进入发布物。
