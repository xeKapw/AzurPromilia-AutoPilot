<img src="assets/brand/banner.svg" alt="AzurPromilia-AutoPilot 动画横幅" width="100%" />

<p align="center">
  <img src="web/public/brand/star.webp" width="116" alt="APAP NEXT 星翼图标">
</p>

<h1 align="center">APAP NEXT</h1>

<p align="center">
  <strong>《蓝色星原：旅谣》探索与日常自动化工作台</strong><br>
  在地图上规划航线，沿途记录发现，把每天要做的事排成一条工作流。
</p>

<p align="center">
  <a href="https://github.com/xeKapw/AzurPromilia-AutoPilot/releases"><strong>下载 NEXT</strong></a> ·
  <a href="#第一次巡航">快速上手</a> ·
  <a href="docs/使用与验收.md">使用手册</a> ·
  <a href="docs/工坊与路线格式.md">创意工坊</a> ·
  <a href="https://github.com/xeKapw/AzurPromilia-AutoPilot/issues">反馈问题</a>
</p>

<p align="center">
  <img alt="Windows 10 / 11 x64" src="https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-2563ab">
  <img alt="内置航线 19 条" src="https://img.shields.io/badge/内置航线-19_条-257765">
  <img alt="客户端 简中 · 繁中 · 日服实验性" src="https://img.shields.io/badge/客户端-简中_·_繁中_·_日服实验性-7362ad">
</p>

> **按 <kbd>F10</kbd> 急停。** 本机模式下，游戏在前台时也能按；如果改过急停键，以「设置 → 按键与输入」为准。使用子会话时，先点一下主桌面的工作台，再按 <kbd>F10</kbd>。任务会停止，游戏和子会话保持运行。
>
> **遇到异常要反馈？** 按 <kbd>F11</kbd> 停止任务并保存诊断包。有游戏画面时会附上截图，分享前请检查内容。

## 第一次巡航

1. **安装工作台。** 从 [NEXT 发布页](https://github.com/xeKapw/AzurPromilia-AutoPilot/releases) 选择 `APAP-NEXT-…-win-x64-Setup.exe`，或完整解压 `APAP-NEXT-…-win-x64.zip`，运行 `APAP-NEXT.exe`。不要下载页面底部的 `Source code` 源码包。
2. **连接游戏。** 进入大世界，在「设置 → 窗口与采集」选中游戏窗口。首次建议用 1920 × 1080 窗口模式，保持游戏在前台。核对客户端语言和按键，保存设置。
3. **选一条航线。** 在「插件管理」启用巡航，打开「巡航」，从地图左上角选择角色所在区域。下载或导入底图，核对传送点与地标是否对齐，再勾选一条内置航线试跑。
4. **回看这一趟。** 在「上次巡航」查看进度和轨迹，在「发现」复核沿途记录。想绕开一处障碍？到「线路编辑」调整航点，把内置航线另存为个人副本。

> 想自己操作角色？打开地图右下角的机器人按钮，按需开启「常驻定位」或「常驻扫描」。启动其他任务时，常驻助手会自动关闭。[查看使用方法](docs/使用与验收.md#地图右下角的常驻助手)

## 选择你的玩法

| 想做什么 | 从这里开始 |
| :--- | :--- |
| **规划飞行** | [巡航与线路编辑](docs/巡航升降与共享线路.md) · 弗利斯城邦 10 条、新芽山谷 9 条。按离地高度飞行，或逐点指定海拔、升降距离和时长。 |
| **手动探索** | [地图增强](docs/使用与验收.md#实用工具) · 在巡航地图右下角点折叠地图图标开启。回到游戏按 <kbd>M</kbd> 打开大地图，点左下角齿轮调整图层、小地图和追踪目标。 |
| **循环刷闪** | [刷闪](docs/使用与验收.md#刷闪) · 在线路中混排普通与 S 据点，设置战斗循环、冷却和遇闪后的处理方式。 |
| **取蛋、开宝箱** | [偷蛋大王](docs/偷蛋大王.md) · 按巢点规划取蛋顺序，查看奖励截图，重试未取到的蛋巢。「每日宝箱」另有独立的采集记录。 |
| **安排日常** | [工作流](docs/使用与验收.md#工作流) · 将磨坊、孵蛋、领取日常奖励和邮件附件按顺序组合，指定某一步失败后是否继续。 |
| **分享线路** | [创意工坊](docs/工坊与路线格式.md) · 浏览、安装和管理内容包。分享线路时，先把选中的线路送到工坊页面，确认发布后才会公开，不附带本机队伍、排轴或日志。 |

**每日进度按北京时间 04:00 换日。** 巡航跨日时，在下一条路线开始前检查日期，重新开始巡航批次，工作流中的其他任务不会因此重跑。

### 同一台电脑，还想做别的事？

默认使用本机模式，前台输入需要游戏窗口获得焦点。完整版还提供 [Windows 子会话](docs/子会话验证.md)：游戏在独立的 Windows 桌面运行，你可以在主桌面查看进度或接管操作。使用前请以管理员权限运行工作台，在首页「运行资源」检查环境。家庭版及 N 版等属于实验性支持，以实际连接结果为准。

### 四套主题与图标

| <img src="web/public/brand/star.webp" width="54" alt="星翼"> | <img src="web/public/brand/sakura.webp" width="54" alt="樱羽"> | <img src="web/public/mark.svg" width="54" alt="经典绿"> | <img src="web/src/chick-mark.svg" width="54" alt="菜鸡色"> |
| :---: | :---: | :---: | :---: |
| 星翼 · 默认 | 樱羽 | 经典绿 | 菜鸡色 |

图标可以跟随主题，也可以单独选择。界面支持浅色、深色和跟随系统。

## 安装、更新与数据

- **运行环境**：发行包自带 .NET 桌面运行时。界面无法加载时检查 [WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)；提示缺少 MSVC 组件时安装 [Visual C++ x64 运行库](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170)。
- **个人数据**：默认保存在 `%LOCALAPPDATA%\APAP-NEXT`。可用 `--data "D:\APAP-Profile"` 指定独立目录。换电脑前请先退出工作台，再[备份个人数据](docs/使用与验收.md#数据与备份)。
- **版本更新**：默认只检查正式版。要接收 Beta，请在「设置 → 通用设置 → 软件更新」勾选「允许下载预览版」后重新检查。
- **更新失败**：查看数据目录下的 `logs/update.log`。旧版若提示 `Move` 目标文件已存在，可将新版 ZIP 解压到新的空目录，启动后沿用原数据目录。

### 常见问题

| 现象 | 先检查这里 |
| :--- | :--- |
| 画面在动，角色不动 | 打开「运行诊断」，检查目标窗口和前台状态。游戏以管理员权限运行时，工作台也应使用对应权限。 |
| 整条线路都偏移了 | 核对地图区域、底图版本和比例。用相距较远的两个传送点检查标定，先别逐个移动航点。 |
| 只想留一张图，不想停任务 | 游戏中按 <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>F8</kbd>，或点「日志 → 运行概览」下方的截图按钮。 |
| 如何复现并反馈异常？ | 工作台聚焦时按 <kbd>\\</kbd> 标记异常，按 <kbd>F11</kbd> 急停并导出。提交 [Issue](https://github.com/xeKapw/AzurPromilia-AutoPilot/issues) 时请写明版本、运行模式、所在地图、操作步骤和实际结果。 |

<details>
<summary>客户端语言：简体中文、繁體中文与实验性日服</summary>

在「通用设置」中将游戏客户端语言设为简体中文或繁體中文，与游戏内设置保持一致。繁中使用 Windows 繁中 OCR，识别后转为简体匹配已有规则；部分含字图标仍使用简中模板。缺少组件时，点击主页「运行资源」中的「一键安装」，确认后由 Windows 更新补全对应语言的基本键入和 OCR，可能需要管理员授权或重启。此操作不切换 Windows 显示语言。安装完成后重新启动任务。

**日服适配（实验性，默认关闭）**：在插件管理中启用，首次使用请核对 `AzurPromiliaJP` 窗口和按键。任务和工作流沿用普通客户端的启用设置。跨区连续失败时会暂停，请手动切至目标地区后继续。每日宝箱支持日文交互、奖励和首领传送名称。各模块仍需在日服实机核验，建议先单独试跑。切换前请停止运行；切换会取消孵化回访。日服使用本地 OCR 模型和独立日文词表，窗口、按键、校准参数、宝箱账本和家园索引保存在数据目录的 `ja-JP/` 中；关闭插件后恢复原客户端配置。路线和历史记录仍共用。日文词表与首领名称对照参考用户提供的 `APAP-NEXT-alpha-v0.1.1-ja` 适配包。

[日服适配验证记录](docs/日服适配验证.md)

</details>

<details>
<summary>下载线路、校验与回滚机制</summary>

默认在启动时检查正式版更新，发现新版本时点击侧栏绿色的「有可用更新」即可查看，不会自动下载安装。在「设置 → 通用设置 → 软件更新」可关闭启动检查，仍可手动检查。勾选「允许下载预览版」后也可获取预览版（如 `alpha-v0.1.2`）。先比较三段版本号，同号按 alpha → beta → rc → 正式版升级。切换后请重新检查，不会自动降级。安装版在更新重启后同步 Windows「已安装的应用」中的版本号。

默认自动优选：下载前并发测试 GitHub 和五条第三方镜像线路，传输中断时换源，支持分段的线路可接着下载。手动指定线路时只从所选线路下载。取消会清除临时文件。版本信息和 SHA-256 校验值始终来自 GitHub 官方；版本接口网络异常时改查官方最新正式版链接，仅在能确认更高正式版且校验文件有效时提供更新。

选择「自定义」可填写 HTTPS 镜像前缀（如 `https://mirror.example/gh/`），程序会在其后追加完整 GitHub 下载链接。自定义地址保存在本机，不参与自动优选。

校验通过后，结束任务并保存设置，点击「安装并重启」。程序先检查空间、核对版本与发布标签，再退出并检查文件冲突。未收录的个人文件若与新版同名，更新会在替换前停止，请按日志中的路径迁出冲突文件后重试。改动过的旧发行文件若与新版同名，会单独保存在安装目录的 `.update-…-modified/` 下，其他改动过的文件留在原处。

新版沿用原数据目录，首次工作台渲染成功后只删除临时备份。替换失败或启动 60 秒内未确认时尝试恢复原文件并重启旧版。下载包和更新日志分别位于数据目录的 `downloads/` 和 `logs/update.log`。日志记录改动文件的备份位置、失败阶段与回滚结果。源码预览或数据目录在程序目录内时，请另行解压新版。

</details>

## 文档与参与开发

| 主题 | 资料 |
| :--- | :--- |
| 操作与排障 | [使用手册](docs/使用与验收.md) · [窗口、采集与输入](docs/Windows设备.md) · [子会话验证](docs/子会话验证.md) · [转向灵敏度](docs/转向灵敏度.md) |
| 开发与扩展 | [开发入口](AGENTS.md) · [项目计划书](docs/项目计划书.md) · [基础模块](docs/基础模块.md) · [工具与插件接入](docs/统一工具与插件接入规范.md) · [工作流接入](docs/工作流接入规范.md) |
| 验证与发布 | [交付核对表](docs/交付核对表.md) · [识别与实测](docs/识别与实测.md) · [第三方组件](docs/第三方组件.md) |

本仓库的 `NEXT-main` 是主线，`NEXT-dev` 用于日常开发。提交功能或修复时，请以 `NEXT-dev` 为目标分支。旧版 APAP 的历史代码保留在 [`past/*` 分支](https://github.com/xeKapw/AzurPromilia-AutoPilot/branches/all?query=past%2F)。

**致谢**

感谢提供线路、标定数据、适配资料和实测反馈的玩家。

- 感谢 [星原档案室／普罗米利亚星图](https://promilia.wiki/map) 整理地图点位。点位按 [CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/) 使用，项目对点位做了分类筛选、去重和坐标转换。
- 感谢 [BWIKI - 蓝色星原：旅谣](https://wiki.biligame.com/ap) 的编辑们整理和分享游戏资料。
- 感谢群友 **@柚子乌** 和 **@悠米** 为 APAP NEXT 制作图标。

<details>
<summary>从源码启动、检查与打包</summary>

### 从源码预览

以下命令在源码根目录运行，重开前先退出已有工作台。开发环境使用 PowerShell 7.4+、`global.json` 锁定的 .NET SDK、`.node-version` 和 `web/package.json` 指定的 Node.js 与 npm。首次安装前端依赖或锁文件变化后执行 `npm.cmd --prefix web ci --ignore-scripts`。

| 场景 | 操作 |
| --- | --- |
| 只改了 C#，已有 `web/dist/index.html` | `dotnet run --project .\src\Desktop\Desktop.csproj -c Release` 自动增量构建并启动。此命令的输出与 BAT 预览目录分开 |
| 首次运行或改了界面、样式、文案 | 先执行 `npm.cmd --prefix web run build`，成功后执行上一行的 `dotnet run`。桌面项目会复制 `web/dist`，不会自动运行前端构建 |
| 只看界面布局 | `npm.cmd --prefix web run dev`，在 Edge 打开终端显示的地址。浏览器预览没有桌面文件对话框、真实数据和任务控制 |

### 检查与打包

源码开发从 `AGENTS.md` 进入。缺少指定 SDK 时运行 `pwsh -File .\tools\sdk.ps1`，它校验并安装到 `%LOCALAPPDATA%\APAP-NEXT-SDK`。构建脚本会优先选择该目录，手动运行 `dotnet` 时需确保终端能找到对应 SDK。

```powershell
# 规则检查、前端安装与测试、前端构建、锁定还原、解决方案编译及算法检查
pwsh -File .\tools\build.ps1 -CheckOnly
# 仅需本机版时执行，包含上述检查
pwsh -File .\tools\build.ps1 -LocalOnly
# 完整版：先按 docs/子会话验证.md 从对应发行包的 notices/child-session/ 还原宿主源码
pwsh -File .\tools\build-child.ps1 -Repository ..\apap-child-host
pwsh -File .\tools\build.ps1 -WithChild
# 额外生成中文 Windows 安装包（需 Inno Setup 6.5+ 及 Languages/ChineseSimplified.isl）
pwsh -File .\tools\build.ps1 -Installer
```

`build.bat` 固定构建带宿主的完整版。`dev.bat` 及 `start.bat` 找不到已有产物时的自动构建使用本机版。要预览子会话，请先构建完整版，再用 `start.bat` 打开最近一次构建。

首次还原和收集第三方声明需要联网。发布脚本在 `artifacts\<时间>\` 生成独立目录、ZIP 和 SHA-256，并校验目录与压缩包。复查指定产物用 `pwsh -File .\tools\verify.ps1 -Path <目录或ZIP路径>`，完整版加 `-WithChild` 核对宿主是否齐全。

打包前在 `Directory.Build.props` 设置三段 `Version` 和 `ReleaseStage`（`alpha`、`beta`、`rc` 或 `stable`）。发布标签必须与包内 `release-tag.txt` 一致，如 `alpha-v0.1.1` 或 `v0.1.1`。发布时上传原名 `APAP-NEXT-0.1.1-win-x64.zip` 和对应的 `.zip.sha256`。客户端优先使用 Release 资产的 SHA-256 摘要，缺失时读取同名校验文件。

</details>
