# 运行资源与构建

## 当前资源策略

- 品牌图标、界面/识别模板、通用地图识别、地图JSON与传送点/栖息地/固定点资料、发现图标及OCR三件套随程序版本提供。不要求用户逐项下载、运行准备CMD或手工保存设置。
- 只有弗利斯、新芽两张8192底图联网下载，线路顺序固定为GitHub Release资源包、备用地图源逐块下载。`resources/setup-catalog.json`固定资源包大小/SHA256与逐块512×512 WebP的URL、大小、SHA256和PNG生成配方。
- 资源包发布于仓库Release标签`map-resources-v1`；仓库当前私有，匿名访问附件失败时程序自动回退逐块下载，仓库转public后GitHub线路即成为免登录主渠道。客户端不内置令牌，不把私有地址交给公共加速服务。
- 下载器全局最多4个并发请求、每来源最多2个，两图交错下载并复用连接；已校验瓦片写入内容寻址缓存，取消/断网/重启后只补缺失块。实测空目录两图约178秒完成，未承诺所有网络固定耗时。
- 主底图按RGB拼接、PNG compress_level=3生成，最终字节身份必须与清单一致。Viewer没有显示缩图时读取主图，不将缩略图当导航底图。
- 导航底图通过字节解码支持Windows中文路径。自检实际解码，任务自检调用同一生产底图函数；文件存在不等于导航可用。

## 用户流程

完整解压到可写目录，双击`APAP-实机.exe`，允许管理员权限。首次无底图仍打开真实界面，但不创建巡航task/runner或游戏通道。设置→运行资源只显示两张地图，至少一图下载完成后点"重启软件"自动重启生效；未自动退出时手动关闭即可。

有有效地图后选地图、勾选航线、点开始；设置自动保存，没有保存按钮。默认24条航线随源码与程序保留。已保存地图缺失时不静默切换另一图。`Autopilot-AzurPromilia.exe`仅演示。

## 中文路径与截图落盘

用户数据目录可能含中文（解压目录、数据根）。全部巡航证据、走廊图、发现截图、瓦片与底图读写统一经`src/image/detection_assets.py`的`read_image`/`write_image`（字节编解码），不再依赖ANSI路径API的cv2.imread/imwrite。巡航开始前的走廊兜底（`_patrol_ensure_route_corridor`）在无缓存时按清单从本地底图重新裁剪生成，其写入同走该通道；跨地图切换成功后的大地图操作与同图流程一致，此前的"写入失败→退出重试"由同一根因修复。

## 构建范围

`tools/build_desktop.py --local-brand`校验本机品牌来源哈希，Vite public复制PNG/ICO，spec同时嵌入EXE图标并携带窗口ICO。该选项不改变素材分发批准。

`tools/prepare_runtime_bundle.py`读取已经登记的sidecar catalog、来源manifest和全部源文件，逐项验证大小、SHA256、origin/evidence、路径与链接后创建新产物；将180项非底图资源直接布置到EXE根。两张主图及显示图不混入包。`_internal/builtin-resource-manifest.json`保留随包文件来源，`runtime-bundle-manifest.json`记录产物身份。测试包保持`not_approved`。

显式`--data-root`指向新的可写目录时，仅自动补齐缺失的内置资源；不同内容拒绝覆盖，不创建配置，不联网。preflight只读，不自动部署。旧离线sidecar组包工具保留其严格bundled-only合同，不为两图下载放宽。

## 下载保护与验证

下载由`ResourceSetup`单后台工作器执行，只有受信HTTPS来源，大小/哈希/完整WebP解码/网格覆盖及最终PNG身份全部核验后原子安装。取消、运行互斥、不同内容不覆盖及失败回滚保留；Host/token/no-store不关闭。轮询只比文件身份，完整hash不在API锁内执行。

网络字节进度与下载、拼图、校验、安装阶段分开显示。地图下载使用新的临时目录，不用本地地图或预置缓存补齐验收。`tools/verify_user_map_download.py`从冻结EXE API验证两图真实下载、12＋12航线、OCR及生产导航底图函数，不执行真实引擎。

本机来源清单不是公开分发许可；资源更新当前通过重新打包，专用增量更新器暂缓。真实巡航由用户验证，不能以Mock、地图下载或合成OCR通过代替。
