# C# 精简包启动器

**目标** Windows x64 精简包启动前检查运行时，给缺少的组件提供微软官方下载链接，允许安装后重新检测。

**设计** `Apap.Launcher.exe` 用 WinForms 和 .NET Framework 4.8，兼容已经装好的 4.8.1。它探测同一套 x64 .NET 安装的基础、桌面和 ASP.NET Core 共享框架，并检查 WebView2 Evergreen。环境齐全时启动同目录的 `Apap.Desktop.exe`。精简版继续使用原来的 React 发布目录。此前的自包含发布方式继续使用独立目录。

- [x] 测试运行时列表解析、版本兼容、缺项与预发布版判定。
- [x] 实现启动检查、下载按钮和重检窗口，官网链接由用户点击打开。
- [x] 用 Release 发布运行时独立安装的 Windows x64 精简包。56 项 C# 测试通过。本机以 `--check` 验证实际的 .NET x64 与 WebView2 探测，并核对 ZIP 内容。
- [ ] 在缺运行时的 Windows 机器上检查提示窗口、下载跳转及安装后重检。

## 使用与构建

解压 `out/APAP-CSharp-Lean.zip` 后运行 `Apap.Launcher.exe`。环境齐全时直接打开桌面，缺项时显示相应官方下载按钮。安装后点击「重新检测」，通过后点击「启动 APAP」。

本次 ZIP 为 1,193,396 字节，解压目录中的文件合计 3,695,792 字节，启动器为 19,456 字节。系统运行时和游戏资源另计。

从仓库根目录运行 `./tools/build_csharp_lean.ps1` 可重建。若目标目录已存在，可以给本次输出取新名称，如 `./tools/build_csharp_lean.ps1 -Name APAP-CSharp-Lean-test`。
