# 桌面打包与发布边界

项目代码允许依 `AGPL-3.0-only` 条款使用、修改和分发，包括商业使用；完整条件见 [LICENSE](../LICENSE) 与 [LICENSE_SCOPE.md](../LICENSE_SCOPE.md)。源码可获取不等于发行资源齐备，也不代表第三方软件、模型和游戏素材的交付条件已经落实。本文不改变 `release-policy.json` 或任何既有批准状态。

## 实际构建入口

桌面目录包由 [tools/build_desktop.py](../tools/build_desktop.py) 驱动 [packaging/desktop.spec](../packaging/desktop.spec)。在项目根目录、满足下述前置条件后运行：

```sh
python -B tools/build_desktop.py --output out/desktop-candidate
```

`--output` 必须是项目 `out/` 下尚不存在的目录；省略时使用带时间戳的新目录。脚本先检查并复制输入到 staging，再用 `uv sync --locked --no-dev --group build` 创建独立构建环境，随后调用 PyInstaller。不要跳过入口直接运行 spec；spec 依赖该流程提供的 staging 和构建身份。

产物目录为 `<输出目录>/dist/AzurPromilia-AutoPilot/`，当前 spec 创建的入口是 `APAP-实机.exe`。脚本同时生成 `build-info.json`、`artifact-manifest.json` 和第三方通知材料；这些材料用于核对工程身份，不能代替许可或发布批准。

## 当前前置条件与缺项

- 使用 Windows 构建环境，准备符合 `pyproject.toml` 的 Python、可用的 uv 及锁定依赖；前端环境和使用说明见 [README](../README.md)。
- 先生成 `frontend/dist/index.html` 及配套前端产物；桌面脚本不会替代前端构建。源码、依赖锁、许可原文、资源 catalog 和程序素材必须满足脚本的 `REQUIRED_INPUTS` 检查。
- `special_kibo_outputs/patrol_routes_baseline.json` 是强制输入。当前基线固定为新芽 001–009、弗利斯 001–009 和一条刷闪线路，共 19 条、227 个航点；从明确选定的编辑库固化，保留动作与刷闪设置，不携带用户选择、文件夹和其他路线。
- `PROGRAM_MAP_ASSETS` 中的 CNN、箭头模型、识别图像和地图辅助数据放在 `_internal`。使用 `--runtime-resources <资源目录>` 时，只读取 [精确通用资源清单](../resources/bundled-runtime-files.json) 和 OCR 三文件，优先保留当前源码中的同名资源，不递归复制该目录。
- 通用资源位于 EXE 同级的 `assets/`、`local-ocr/`，`_internal/builtin-resource-manifest.json` 记录其大小和哈希。现有部署器在首次启动时向数据根补齐缺失文件；遇到已有不同内容会拒绝覆盖，应保留原数据并使用新的数据目录核验。底图及导航实验网格不收集。
- 桌面窗口、截图、后台子会话三个宿主强制进入 `_internal/native/`，使用 .NET 8 外置运行时单文件发布。**.NET 8 Desktop Runtime x64** 是可选增强环境：后台子会话必须安装，独立桌面和原生截图在可用时启用；未安装时常规功能回退 pywebview／.NET Framework 与 Python WGC。桌面仍需要 **WebView2 Evergreen Runtime**。应用只提示当前功能真正缺少的环境；“设置 → 运行资源”显示安装状态、是否必需、官方下载安装入口和重新检测。下载仅打开官方链接，安装由用户手动进行，不需要 SDK。
- Windows 自带的 **.NET Framework 4.x** 是备用 pywebview 窗口使用的组件，不能替代现代 .NET 8；Windows 11 包含 WebView2，Windows 10 大多已有，但仍需检测。依据见 [微软 .NET 安装说明](https://learn.microsoft.com/en-us/dotnet/core/install/windows)、[Framework 系统版本表](https://learn.microsoft.com/en-us/dotnet/framework/get-started/system-requirements)和 [WebView2 分发说明](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)。
- 静态验收不启动宿主。交付时从 ZIP 解压到普通权限目录，不能沿用开发沙箱中带低完整性标签的已展开文件；单个 EXE 的哈希一致不代表其运行权限一致。
- `artifact-manifest.json` 记录外部输入与通用资源部署清单；可用 `--source-commit <SHA>` 绑定对应源码提交。验证命令为 `python -B tools/check_desktop_artifact.py --build <构建目录>`，本机品牌构建须同时加 `--local-brand`。当前单管理员入口不支持该工具自动执行窗口验收。

`--offline` 仅要求 uv 使用本机缓存的锁定依赖，不会补齐缺失输入或资源。`--local-brand` 只允许本机使用已记录身份的品牌素材，仍保留 `not_approved`，不能据此认定可公开分发。

## 交付时核对

1. 对照最终目录包核实实际入口、child native 宿主、必要资源、运行依赖及支持环境；构建成功不等于运行验证完成。
2. 保留 [NOTICE](../NOTICE)、[许可清单与原文](../LICENSES/README.md)，按最终交付版本核对 [第三方待核项](THIRD_PARTY.md) 和 [素材来源](ASSET_SOURCES.md)。原生组件的对应源码、通知及适用的替换／重链接安排需落到交付材料。
3. 提供与制品版本对应的项目源码及所需构建、安装脚本，按实际交付方式履行 AGPL 条款；普通仓库首页不能代替准确版本的对应源码。
4. 核实制品、构建身份、文件哈希与随包说明一致，排除用户配置、日志、截图、缓存和凭据。通知文档若在包内改名或搬移，其链接也须按交付目录核对。

当前脚本将制品标记为本地工程验收包，并写入 `commercial_status: unapproved`。整理文档、收集许可或完成工程检查均不会改变该状态；公开交付前仍需落实上述实际缺项及适用许可条件。
