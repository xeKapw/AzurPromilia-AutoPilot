# C# 本地底图预览

**目标** 把本地 PNG 接入 React 已有的粗略底图层，适用于 C# 桌面预览和离线地图验证。参考 [迁移设计](../specs/2026-12-08-csharp-migration-design.md)。

**职责** `Apap.Maps` 管理地图来源、预览代次与内存结果。Windows 图像适配器只负责将经过尺寸检查的 PNG 缩成最长边 512 像素的 PNG。HTTP 适配器沿用现有 tiles 元数据和 z0 入口。桌面默认读发布目录下的 `assets/map`，也可以指定已有 APAP 数据目录。

- [x] 用 C# HTTP 测试覆盖有图、无图、无效图、旧代次、来源改变和越界瓦片。
- [x] 用合成 PNG 验证 Windows 缩图尺寸及画面方向。读取原图后只保留缩图，同一时间只处理一个解码任务。
- [x] 61 项 C# 测试、180 项前端断言通过。发布精简预览包并核验全部 56 个文件，未携带本地底图。
- [ ] 用已有地图 PNG 检查 WebView2 实际显示、底图方向与航线叠加。

## 如何试用

解压 `out/APAP-CSharp-LocalMap.zip`，在解压目录中创建 `assets/map`。把现有 `sprout_valley.png` 或 `felis.png` 复制进去，然后运行 `Apap.Launcher.exe`。应用已打开时，也可以复制替换式的地图文件；预览页每 3 秒检查一次本地来源，后台准备时每 500 毫秒更新状态。

开发时可以直接指定现有数据目录，例如在仓库根目录运行 `dotnet run --project dotnet/Apap.Desktop -c Release -- frontend/dist out/APAP-CSharp-LocalMap/routes <含 assets/map 的目录>`。原图只读。缓存按照文件长度、创建时间和写入时间换代，后台队列取消已被替换的待处理版本。当前 z0 预览用于二维工作台，高清瓦片、地图下载安装和三维地形贴图有各自的未迁入口。
