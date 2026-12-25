# APAP NEXT

**日服适配（实验性，默认关闭）**：在插件管理中启用，首次使用请核对 `AzurPromiliaJP` 窗口和按键。任务和工作流沿用普通客户端的启用设置。跨区连续失败时会暂停，请手动切至目标地区后继续。每日宝箱支持日文交互、奖励和首领传送名称。各模块仍需在日服实机核验，建议先单独试跑。切换前请停止运行；切换会取消孵化回访。日服使用本地 OCR 模型和独立日文词表，窗口、按键、校准参数、宝箱账本和家园索引保存在数据目录的 `ja-JP/` 中；关闭插件后恢复原客户端配置。路线和历史记录仍共用。日文词表与首领名称对照参考用户提供的 `APAP-NEXT-alpha-v0.1.1-ja` 适配包。

Windows 10 / 11 x64 本地工作台。支持新芽山谷和弗利斯城邦，可编辑线路、巡航、刷闪（普通和 S 据点）、查看发现与轨迹，也能把磨坊、孵蛋、日常奖励和邮件附件编排到工作流。巡航支持按离地高度规划飞行，也可逐点设置海拔、升降米数或秒数。详见[巡航升降与共享线路](docs/巡航升降与共享线路.md)。各项实测范围见[交付核对表](docs/交付核对表.md)。

## 第一次使用

1. 解压完整 ZIP，打开 `APAP-NEXT\APAP-NEXT.exe`。发布包自带 .NET 桌面运行时，界面使用系统的 [WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)。若提示缺少 MSVC 运行库，可安装 [Visual C++ x64 运行库](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170)。
2. 在「插件库」启用需要的功能。侧栏的「刷闪」支持在同一条线路混排普通和 S 据点，四项日常操作在「实用工具」。有现成线路可直接选用，制作或修改线路进「线路编辑」。
3. 地图左上角切换区域，在线下载或导入有权使用的底图并核对标定。没有底图时可在坐标网格上编辑线路。运行前到「设置」核对游戏窗口、语言、按键和急停键（默认 **F10**）。

巡航内置 19 条默认航线，弗利斯城邦 001–010、新芽山谷 001–009，按地图内编号排列。编辑内置航线时另存为个人副本。

个人数据默认保存在 `%LOCALAPPDATA%\APAP-NEXT`。启动参数 `--data "D:\APAP-Profile"` 可指定独立目录。程序随附识别特征、刷闪识别模板、19 条默认巡航、两张地图的离线地形与道路、奇波目录与头像、发现图标和简中 OCR 模型，底图、个人线路、截图和记录由用户在本机管理。

在「通用设置」中将游戏客户端语言设为简体中文或繁體中文，与游戏内设置保持一致。繁中使用 Windows 繁中 OCR，识别后转为简体匹配已有规则；部分含字图标仍使用简中模板。缺少组件时，点击主页「运行资源」中的「一键安装」，确认后由 Windows 更新补全对应语言的基本键入和 OCR，可能需要管理员授权或重启。此操作不切换 Windows 显示语言。安装完成后重新启动任务。

默认在启动时检查正式版更新，发现新版本时点击侧栏绿色的「有可用更新」即可查看，不会自动下载安装。在「设置 → 通用设置 → 软件更新」可关闭启动检查，仍可手动检查。勾选「允许下载预览版」后也可获取预览版（如 `alpha-v0.1.2`）。先比较三段版本号，同号按 alpha → beta → rc → 正式版升级。切换后请重新检查，不会自动降级。安装版在更新重启后同步 Windows「已安装的应用」中的版本号。

默认自动优选：下载前并发测试 GitHub 和五条第三方镜像线路，传输中断时换源，支持分段的线路可接着下载。手动指定线路时只从所选线路下载。取消会清除临时文件。版本信息和 SHA-256 校验值始终来自 GitHub 官方；版本接口网络异常时改查官方最新正式版链接，仅在能确认更高正式版且校验文件有效时提供更新。

选择「自定义」可填写 HTTPS 镜像前缀（如 `https://mirror.example/gh/`），程序会在其后追加完整 GitHub 下载链接。自定义地址保存在本机，不参与自动优选。

校验通过后，结束任务并保存设置，点击「安装并重启」。程序先检查空间、核对版本与发布标签，再退出并检查文件冲突。未收录的个人文件若与新版同名，更新会在替换前停止，请按日志中的路径迁出冲突文件后重试。改动过的旧发行文件若与新版同名，会单独保存在安装目录的 `.update-…-modified/` 下，其他改动过的文件留在原处。

新版沿用原数据目录，首次工作台渲染成功后只删除临时备份。替换失败或启动 60 秒内未确认时尝试恢复原文件并重启旧版。下载包和更新日志分别位于数据目录的 `downloads/` 和 `logs/update.log`。日志记录改动文件的备份位置、失败阶段与回滚结果。源码预览或数据目录在程序目录内时，请另行解压新版。

## 按需查阅

| 想做什么 | 入口 |
| --- | --- |
| 跑线路、做据点、找发现、回看轨迹或备份 | [使用与验收](docs/使用与验收.md) |
| 排查采集、输入、权限和急停 | [Windows 设备](docs/Windows设备.md) |
| 导入路线、制作或订阅内容包 | [工坊与路线格式](docs/工坊与路线格式.md) |
| 跑刷闪（地面或飞行，遇闪搁置线路）、看受阻处理与转向估计的分层 | [使用与验收](docs/使用与验收.md) · [基础模块](docs/基础模块.md) · [转向灵敏度](docs/转向灵敏度.md) |
| 查模块分工、任务字段及失败处理 | [项目计划书](docs/项目计划书.md) · [工作流接入规范](docs/工作流接入规范.md) |
| 查验证范围、复核图像或准备发布 | [交付核对表](docs/交付核对表.md) · [识别与实测](docs/识别与实测.md) · [第三方组件](docs/第三方组件.md) |

## 从源码预览

以下命令在源码根目录运行，重开前先退出已有工作台。开发环境使用 PowerShell 7.4+、`global.json` 锁定的 .NET SDK、`.node-version` 和 `web/package.json` 指定的 Node.js 与 npm。首次安装前端依赖或锁文件变化后执行 `npm.cmd --prefix web ci --ignore-scripts`。

| 场景 | 操作 |
| --- | --- |
| 重开上次 BAT 预览 | `dotnet .\.work\desktop-preview\APAP-NEXT.dll`。需要已有预览目录和 .NET 10 桌面运行时，只加载上次生成的文件 |
| 只改了 C#，已有 `web/dist/index.html` | `dotnet run --project .\src\Desktop\Desktop.csproj -c Release` 自动增量构建并启动。此命令的输出与 BAT 预览目录分开 |
| 首次运行或改了界面、样式、文案 | 先执行 `npm.cmd --prefix web run build`，成功后执行上一行的 `dotnet run`。桌面项目会复制 `web/dist`，不会自动运行前端构建 |
| 只看界面布局 | `npm.cmd --prefix web run dev`，在 Edge 打开终端显示的地址。浏览器预览没有桌面文件对话框、真实数据和任务控制 |

本地工作区若有 `..\启动-next-ground-patrol-v2.bat`，双击即可查看最新桌面效果。它会检查单实例和前端依赖，每次构建网页，再构建桌面项目并用 `dotnet` 启动预览 DLL。日常预览无需生成 ZIP。

## 检查与打包

源码开发从 `AGENTS.md` 进入。缺少指定 SDK 时运行 `pwsh -File .\tools\sdk.ps1`，它校验并安装到 `%LOCALAPPDATA%\APAP-NEXT-SDK`。构建脚本会优先选择该目录，手动运行 `dotnet` 时需确保终端能找到对应 SDK。

```powershell
# 规则检查、前端安装与测试、前端构建、锁定还原、解决方案编译及算法检查
pwsh -File .\tools\build.ps1 -CheckOnly
# 发布时改用下列命令，包含上述检查
pwsh -File .\tools\build.ps1 -LocalOnly
# 本机版仅用于开发验证，官方更新仍使用完整版。
# 带子会话的发布目录与 ZIP（独立宿主源码也可从对应完整版 notices/child-session/ 还原，见 docs/子会话验证.md）
# 首次构建且没有宿主目录时获取 1.0.0-next.3；已有目录时跳过 clone，构建脚本会核验源码和产物摘要。
git clone --single-branch --branch child-host/1.0.0-next.3 https://github.com/yunhesi-wind/APAP-NEXT.git ..\apap-child-host
git -C ..\apap-child-host switch --detach 089cb1a2816d8ffeb5b812070e301142178c7b4d
pwsh -File .\tools\build-child.ps1 -Repository ..\apap-child-host
pwsh -File .\tools\build.ps1 -WithChild
# 额外生成中文 Windows 安装包（需 Inno Setup 6.5+ 及 Languages/ChineseSimplified.isl）
pwsh -File .\tools\build.ps1 -Installer
```

`build.bat` 固定构建带宿主的完整版。`dev.bat` 及 `start.bat` 找不到已有产物时的自动构建使用本机版。要预览子会话，请先构建完整版，再用 `start.bat` 打开最近一次构建。

首次还原和收集第三方声明需要联网。发布脚本在 `artifacts\<时间>\` 生成独立目录、ZIP 和 SHA-256，并校验目录与压缩包。复查指定产物用 `pwsh -File .\tools\verify.ps1 -Path <目录或ZIP路径>`，完整版加 `-WithChild` 核对宿主是否齐全。

打包前在 `Directory.Build.props` 设置三段 `Version` 和 `ReleaseStage`（`alpha`、`beta`、`rc` 或 `stable`）。发布标签必须与包内 `release-tag.txt` 一致，如 `alpha-v0.1.1` 或 `v0.1.1`。发布时上传原名 `APAP-NEXT-0.1.1-win-x64.zip` 和对应的 `.zip.sha256`。客户端优先使用 Release 资产的 SHA-256 摘要，缺失时读取同名校验文件。
