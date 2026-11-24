<div align="center">

# Autopilot-AzurPromilia

_飞遍星原，记录每一次特别的发现。_

![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?logo=windows)
![Python](https://img.shields.io/badge/Python-3.12-3776AB?logo=python&logoColor=white)
![License](https://img.shields.io/badge/License-AGPL--3.0--only-blue)

[![QQ群](https://img.shields.io/badge/QQ%E7%BE%A4-807843214-12B7F5?logo=qq&logoColor=white)](https://qm.qq.com/q/3B9UPDpwjC)
[![Telegram](https://img.shields.io/badge/Join-Telegram_Group-26A5E4?logo=telegram&logoColor=white)](https://t.me/+-qh-4D7o15wwYTU1)

**项目状态：Beta · `cbt-3`（私有源码预览，暂无正式安装包）**

</div>

## ✨ 特性

* 🧭 沿规划航线自动巡航，实时查看进度、轨迹和扫描覆盖
* ✨ 识别小地图上的特殊奇波与奇波蛋，保存发现图片和观测记录
* 📍 结合固定刷新点目录标记发现位置，区分已定位、未定位和待确认
* 🗺️ 地图工作台：点位搜索、图层筛选、栖息地物种与头像
* 🛠️ 航线编辑：航点、升降、陆行／飞行段、撤销与导入导出
* 🎨 深浅主题、游戏内巡航HUD与本地运行记录

## 🚀 开始使用

APAP面向《蓝色星原：旅谣》（Azur Promilia）。目前优先适配 **Windows、1920×1080、前台镜头转向＋W**；请在游戏中将小地图设为**北向锁定方向**。

目前需从源码运行，准备：

* Python 3.12 和 [uv](https://docs.astral.sh/uv/)
* Node.js 22.13+（22.x）或24+
* [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)

```powershell
git clone --branch beta/cbt-3 https://github.com/xeKapw/Autopilot-AzurPromilia.git
cd Autopilot-AzurPromilia
uv sync --locked
if ($LASTEXITCODE -ne 0) { throw 'Python 依赖安装失败' }
npm.cmd --prefix frontend ci --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw '前端依赖安装失败' }
npm.cmd --prefix frontend run build
if ($LASTEXITCODE -ne 0) { throw '前端构建失败' }
$demoData = Join-Path $env:LOCALAPPDATA 'APAP-cbt-3.1-demo'
New-Item -ItemType Directory -Force -Path $demoData | Out-Null
.\.venv\Scripts\python.exe -B app_desktop.py --simulate --data-root "$demoData"
```

上述命令使用独立的演示数据目录，不连接游戏。真实运行需自行准备地图、识别模板和OCR模型，并使用管理员权限显式添加`--real`；进入界面后仍需手动开始。详细步骤见[源码快速开始](docs/PUBLIC_SOURCE_QUICKSTART.md)。

> `beta/cbt-3` 基于 v50。源码保留 24 条项目默认路线、两图 23 个传送点坐标，以及一条去掉采集身份和时间的落点/朝向先验。先验只辅助搜索，传送后仍要重新核验本次位置和朝向；不附个人录制、原始缓存或实测数据。同名 `cbt-3` 标签仍指向初始源码检查点；下载最新源码请选择 `beta/cbt-3` 分支。离线测试和 Mock 不代表实机已飞通整条路线。
>
> 不同路线、设备和光效下的效果可能不同，特殊奇波的正式服连续识别仍待验证。目录标记属于刷新点关联，不是目标实测坐标。本项目非官方工具，不保证账号安全，请自行了解并遵守游戏规则。

## 📝 TODO

* [x] 地图、航线、发现与记录工作台
* [x] 前台巡航与小地图连续识别
* [x] 固定刷新点关联与发现证据保存
* [x] 航线编辑、主题与巡航HUD
* [ ] 更多路线、设备与实际遭遇测试
* [ ] 特殊奇波正式服连续样本验证
* [ ] 普通电脑长时间运行与跨环境检查
* [ ] 完善资源准备流程与安装包

## 🔧 开发

前端位于`frontend/`，桌面入口为`app_desktop.py`，引擎和地图逻辑位于`src/`。

```powershell
# 前端检查与构建
.\tools\frontend.ps1 run typecheck
.\tools\frontend.ps1 run lint
.\tools\frontend.ps1 run build

# 定向离线检查：仅Mock与临时数据，不操作游戏
.venv\Scripts\python.exe -B tools\check_offline.py --pattern test_server_contracts.py --memory-mb 768
```

写代码前请阅读[AGENTS.md](AGENTS.md)。[贡献说明](CONTRIBUTING.md) · [已知问题](docs/KNOWN_ISSUES.md) · [开发计划](docs/PROJECT_RELEASE_PLAN.md)

反馈问题时请附版本和复现步骤，日志、截图先脱敏；不要公开账号、会话令牌或完整配置。安全问题见[SECURITY.md](SECURITY.md)。

## 🙏 致谢

项目许可与第三方通知见 [NOTICE](NOTICE) 和 [许可清单](LICENSES/README.md)。

[蓝色星原地图](https://ap-map.csxylic.com/) — 地图资料、奇波头像与地图图标参考来源。

[React](https://react.dev/)、[Leaflet](https://leafletjs.com/)、[pywebview](https://pywebview.flowrl.com/)及其他开源组件。

地图、游戏图像、模型和本机应用图标不随源码提供，各自权利不因项目开源而改变。详见[素材来源](docs/ASSET_SOURCES.md)和[第三方说明](docs/THIRD_PARTY.md)。

## 许可

[AGPL-3.0-only](LICENSE)。第三方组件保留各自许可，适用范围见[LICENSE_SCOPE.md](LICENSE_SCOPE.md)。
