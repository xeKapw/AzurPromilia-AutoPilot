# C# 桌面入口实施计划

**目标** 用 .NET 10 启动本机服务和 WebView2，加载现有 React 工作台。依据是 [迁移设计](../specs/2026-12-08-csharp-migration-design.md)。

**边界** 这是桌面演示入口。它与现有生产入口使用不同的 WebView2 用户目录。巡航服务保持模拟模式，界面中的地图、定位、资源管理与实机能力仍随各自模块迁入。演示窗口先用系统标题栏，同时保留原窗口宿主的自定义标题栏行为。

## 实施

- [x] 给 `Apap.Server` 增加可选的 React 构建目录和宿主读取的 `/api/state`。验证 `/`、静态资源、API 与本机访问约束。
- [x] 新增 .NET 10 的 `Apap.Desktop`，共享现有 WebView2 宿主代码，在同进程启动回环服务。使用动态端口和临时会话令牌，关窗后停止本机服务。
- [x] 构建 React 和 C# 桌面入口，运行 50 项 C# 测试。通过实际 React 首页、脚本和样式做本机 HTTP 验证。
- [x] 发布 Windows x64 自包含目录，核对随包前端和当前构建一致，运行时清单包含 .NET、Windows Desktop 和 ASP.NET Core。
- [ ] 实机打开窗口并检查页面加载和系统窗口控件。

## 本机运行

双击 `out/csharp-desktop-preview/Apap.Desktop.exe`。同目录的 `frontend/dist` 和运行时文件随预览一起使用。系统需要 WebView2。重新构建预览时，从仓库根目录执行以下命令。

```powershell
pnpm --dir frontend run build
dotnet publish dotnet/Apap.Desktop -c Release -r win-x64 --self-contained true --artifacts-path out/csharp-desktop-build --output out/csharp-desktop-preview
```

从源码运行时可显式给出两个目录 `dotnet run --project dotnet/Apap.Desktop -c Release -- frontend/dist <C# 航线目录>`。航线目录可省略。普通航线 API 可用于模拟会话，React 工作台中的完整地图、路线编辑和设置功能仍依赖各自的迁移计划。
