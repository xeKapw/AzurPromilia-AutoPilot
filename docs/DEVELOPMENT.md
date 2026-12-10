# 开发指南

环境、依赖安装与源码启动步骤见 [README](../README.md)；提交约定见 [CONTRIBUTING](../CONTRIBUTING.md)。本文只列开发入口与离线验证方式，以下命令在项目根目录执行。

## 模块入口

| 主题 | 入口与职责 |
| --- | --- |
| 桌面与运行时 | [app_desktop.py](../app_desktop.py) 解析启动参数、创建本机服务；[skibo/engine.py](../skibo/engine.py) 管理真实引擎生命周期；[MockRuntime](../skibo/server/mock_runtime.py) 提供演示状态机。 |
| 服务与接口 | [server/app.py](../skibo/server/app.py) 定义路由与 Host／令牌校验；[server/api.py](../skibo/server/api.py) 聚合业务与读写权限。 |
| 捕获与定位 | [capture.py](../src/core/capture.py)、[wgc_capture.py](../src/core/wgc_capture.py) 提供截图；[localization_quality.py](../src/map/localization_quality.py)、[map_data.py](../src/map/map_data.py) 处理定位质量与地图数据。 |
| 导航与输入 | [runner.py](../src/autopilot/runner.py)、[aa_runner.py](../src/autopilot/aa_runner.py) 组织控制循环；[actuator.py](../src/autopilot/actuator.py)、[flight.py](../src/interaction/flight.py) 管理动作、持键与释放。 |
| 任务与录制 | [special_kibo_scan_task.py](../src/tasks/onetime/special_kibo_scan_task.py) 串联扫描任务；[recording.py](../skibo/recording.py)、[input_track.py](../src/map/input_track.py)、[input_track_replay.py](../src/tasks/input_track_replay.py) 分别承载录制、输入轨数据和原始输入轨回放。 |
| 发现与目录关联 | [discovery_journal.py](../src/map/discovery_journal.py)、[site_binding.py](../src/map/site_binding.py)、[special_kibo_sightings.py](../src/map/special_kibo_sightings.py) 保存与关联观察；[viewer/data.py](../viewer/data.py) 聚合展示数据。 |
| 前端 | [queries.ts](../frontend/src/lib/queries.ts) 集中请求，[types.ts](../frontend/src/lib/types.ts) 定义契约；[MapView](../frontend/src/features/map/MapView.tsx)、[DiscoveriesPanel](../frontend/src/features/discoveries/DiscoveriesPanel.tsx)、[Terrain3DPage](../frontend/src/features/terrain/Terrain3DPage.tsx) 消费地图、发现和地形数据。 |
| OCR 语言 | [ocr.py](../src/core/ocr.py) 输出识别框；[ocr_text.py](../src/core/ocr_text.py) 规范化文字，维护方法见 [繁体中文适配](ZH_TW_ADAPTATION.md)。 |

排查识别问题时，沿“源帧 → 定位／感知 → 目录关联 → 后端聚合 → 前端显示”追踪相关字段。修改字段或资格判定时核对对应消费者与测试；涉及蛋和特殊奇波的共享逻辑时同时检查两条路径。算法阈值以当前实现与配置为准。

## 输入与数据边界

- 保持同一任务的单一输入所有者；沿用任务的 `executor.interaction` 与 `FlightController` 的按键归属、释放链，不另建并发发键器。控制改动须保留源帧新鲜度、输入门、心跳、停止／取消和释放确认边界。
- 保留服务的回环监听、Host／令牌校验、只读权限和运行互斥。不要为测试绕过安全门，也不要把观察结果或目录关联升级成未经证明的定位、到点或发现证据。
- [desktop.py](../skibo/desktop.py) 区分资源根与数据根；源码模式的数据根默认是项目目录。界面调试应使用新建临时目录并显式传入 `--data-root`；`--simulate` 选择 Mock，不连接游戏、不发送输入，也不生成真实发现证据。
- 测试只使用临时配置、合成数据或已获授权的最小夹具。不得覆盖用户配置、航线、记录、缓存或原始证据；不要提交令牌、`.env`、完整日志、账号信息及未获授权的资源。反馈前按 [SECURITY](../SECURITY.md) 脱敏。

## 安全离线验证

使用 [tools/check_offline.py](../tools/check_offline.py) 运行相关测试文件，不直接整仓执行 `unittest discover`：

```powershell
.venv\Scripts\python.exe -B tools\check_offline.py --pattern test_server_contracts.py
.venv\Scripts\python.exe -B tools\check_offline.py --pattern test_input_transport_routing.py
```

入口先做只读 AST／历史摘要检查，再按文件顺序启动独立测试进程；工作目录及用户目录环境指向新临时目录，数值库限制为单线程，Windows 子进程按工具默认值限内存。必要时通过 `--memory-mb` 与 `--timeout` 指定预算，并如实记录实际覆盖范围。

可复用的夹具示例在 [test_server_contracts.py](../tests/test_server_contracts.py)：

1. 用 `tempfile.TemporaryDirectory()` 创建数据根，仅写入合成地图与测试配置。
2. 构造 `MockRuntime(root)`，注入 `create_app(runtime, root, token=测试令牌, readonly=True)`；写接口测试单独使用可写临时夹具。
3. 用进程内 `TestClient` 调用接口，并用 `Mock`／`patch` 替换不属于测试目标的预热与外部依赖；清理时调用 `runtime.shutdown()`。

离线保护会拦截临时目录之外的写入、应用网络／子进程，以及真实输入和 WGC 通道。新增测试应延续这些夹具，不导入或执行桌面启动器、不启动真实游戏。保护机制用于可信工程测试，不是恶意原生代码沙箱；离线通过也不代表实机截图、OCR 或航线执行通过。

前端改动可在已安装依赖的环境中检查类型与 lint：

```powershell
.\tools\frontend.ps1 run typecheck
.\tools\frontend.ps1 run lint
```

资源、模型或依赖改动还需核对 [NOTICE](../NOTICE)、[许可范围](../LICENSE_SCOPE.md) 与 [第三方许可清单](../LICENSES/README.md)。许可文件一致性可运行 `.venv\Scripts\python.exe -B tools\verify_project_licenses.py` 检查；工程检查不代替素材与模型的来源、再分发许可核实。
