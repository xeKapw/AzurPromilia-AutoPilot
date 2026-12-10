# C# 窗口抓帧实施计划

**目标** 让 C# 读取既有 WGC 抓屏宿主的帧，并提供独立的只读验证入口。依据是 [迁移设计](../specs/2026-12-08-csharp-migration-design.md)。

**设计** `Apap.Capture` 负责窗口客户区、原生进程生命周期以及共享内存协议。`Apap.Capture.Probe` 对调用者指定的同会话窗口采样，输出新帧数、画面采样变化数、跳过的序号和已观测帧的最大间隔。窗口定位采用显式句柄，探针不改变焦点或发送输入。沿用宿主现有源码和协议，独立发布的本机宿主可与仓库中的生产版本并存。

## 验证

- [x] 添加合成内存测试，覆盖已提交帧、旧帧或重复帧、双槽切换、复制期间更新和宿主结束状态。
- [x] 实现 .NET 10 读取器以及 Windows 进程和窗口桥接。编译探针并离线测试参数和窗口拒绝路径。
- [ ] 实机分别比较正常显示、被遮挡或位于后台、窗口真正最小化时的结果。有子会话时，在游戏对应的 Windows 会话内运行探针。游戏窗口保持正常、隐藏主桌面预览的情况单独记录。

当前协议里的 QPC 是宿主写完像素的时刻。间隔和帧龄用来诊断抓屏交付，后续接定位或飞控前还需验证原始帧时间及暂停恢复边界。窗口移动或改变尺寸会结束当前采集，新开一次探针即可读取新几何。真正最小化会由当前捕获实现报告 `WindowUnavailable`。

## 本机试跑

从仓库根目录运行。在没有 .NET 8 Desktop Runtime 的电脑上，可用下列命令在 `out/` 生成自包含宿主。探针本身使用 .NET 10。

```powershell
dotnet publish native/ApapCaptureHost/ApapCaptureHost.csproj -c Release --self-contained true --artifacts-path out/csharp-capture-build --output out/csharp-capture-host
dotnet build dotnet/Apap.Capture.Probe -c Release
```

游戏停在大世界，运行如下命令。前台和后台各跑一轮，每轮尽量让画面有变化。要测最小化，先启动一次探针，再手动最小化游戏观察结果。

```powershell
$session = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
$game = @(Get-Process -Name AzurPromilia,AzurPromiliaJP -ErrorAction SilentlyContinue |
    Where-Object { $_.SessionId -eq $session -and $_.MainWindowHandle -ne 0 })
if ($game.Count -ne 1) { throw '当前 Windows 会话需要有且只有一个可识别的蓝色星原窗口' }
$hwnd = $game[0].MainWindowHandle.ToInt64()
dotnet dotnet/Apap.Capture.Probe/bin/Release/net10.0/Apap.Capture.Probe.dll "$hwnd" 15 out/csharp-capture-host/apap_capture_host.exe
```

`frames` 增加表示宿主交付了新的帧序号，`sample_changes` 增加表示画面采样有变化。静止画面允许采样值保持不变，可以通过观察移动镜头时的计数来区分静止与冻帧。`skipped sequences` 是探针没有读到的发布序号，不能单独用来判定游戏掉帧。调动窗口位置会使本次测试结束，测试遮挡时只切换焦点或移动其他窗口。
