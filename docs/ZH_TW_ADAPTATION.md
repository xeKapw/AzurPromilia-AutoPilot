# 繁体中文客户端适配

本页说明游戏语言开关、OCR 文字规范化与词表维护。开发环境见 [README](../README.md)，离线测试及数据保护边界见 [开发指南](DEVELOPMENT.md)。本页命令均在项目根目录执行。

## 游戏语言开关

| 方式 | 设置 | 生效范围 |
| --- | --- | --- |
| 任务配置 | 「特殊奇波扫描」的「游戏语言」选 `繁體中文`（`zh_TW`） | 保存为任务配置，加载配置或运行任务时应用。 |
| 启动参数 | 在原启动命令后附加 `--game-locale zh_TW` | 本次进程；由 [app_desktop.py](../app_desktop.py) 写入 `APAP_GAME_LOCALE`。 |
| 环境变量 | PowerShell：`$env:APAP_GAME_LOCALE = "zh_TW"` | 从该终端启动的进程及其子进程。 |

可选值为 `zh_CN`（默认）与 `zh_TW`。显式启动参数会覆盖已有环境变量；未传参数时，有效的 `APAP_GAME_LOCALE` 优先于任务配置。回到简体可使用 `zh_CN`；要恢复由任务配置决定，移除启动参数并在启动终端执行 `Remove-Item Env:APAP_GAME_LOCALE -ErrorAction SilentlyContinue`。

此开关只描述游戏客户端语言。任务／语言框架的匹配 `locale` 应保持 `zh_CN`：[patrol.json](../assets/lang/patrol.json) 的 `zh_TW` 分支匹配繁体原文，与已经转成简体的 OCR 输出不匹配。

[SpecialKiboScanTask](../src/tasks/onetime/special_kibo_scan_task.py) 的 `validate_detection_assets()` 在任务准备时调用 `require_game_locale_assets()`。选择繁体且词表缺失或无效时会提前报错并显示路径；不是所有桌面启动模式都会触发这项校验。运行期转换器加载失败则原样返回文字，不能据此认定繁体适配仍然有效。

## OCR 规范化链路

[OCREngine._parse_result](../src/core/ocr.py) 在写入 `Box.name` 前调用 [canonicalize_ocr_text](../src/core/ocr_text.py)：

- `zh_CN` 原样返回；`zh_TW` 加载 [zh_tw_to_zh_cn.json](../assets/lang/zh_tw_to_zh_cn.json)。
- 先按 `game_phrases` 修正游戏用词，再依序应用 OpenCC 的 `TSPhrases.txt`、`TSCharacters.txt`；每一轮均采用最长匹配。
- 后续界面、传送与采集等文字匹配继续使用项目既有简体词表，无需在各处添加繁体分支。

工具不收录 `TWPhrasesRev.txt` 和 `TWVariantsRevPhrases.txt`，以免广泛用词替换或异体字反向转换破坏游戏界面的字面匹配。台湾界面与项目词表的用词差异用精确的 `game_phrases` 处理，例如 `自訂標記 → 自定义标记`、`新增標記 → 添加标记`。

规范化只处理 OCR 文本，不改写截图、图片模板、航线或既有用户数据。OCR 模型的识别字典本身必须覆盖繁体字；漏识别的字无法靠词表还原。不同客户端的布局、专有名词及图像识别效果仍需独立验证。

## 维护词表

[tools/zh_tw_pack.py](../tools/zh_tw_pack.py) 提供 `check`、`lookup`、`build` 三个子命令。只读核对现有词表：

```powershell
.venv\Scripts\python.exe -B tools\zh_tw_pack.py check
.venv\Scripts\python.exe -B tools\zh_tw_pack.py lookup 傳送 星脈節點 自訂標記
```

`check` 校验结构并运行 `PROBES`，失败返回非零退出码；`lookup` 显示给定文字的转换结果。

维护游戏用词时：

1. 先用 `lookup` 验证；纯字形差异若已覆盖，无需重复加入。
2. 用有来源的界面文字核对项目实际匹配词，编辑 JSON 顶层的 `game_phrases`；有歧义时优先添加完整词组，避免单字替换误伤。
3. 同步补充工具的 `PROBES` 和 [test_zh_tw_adaptation.py](../tests/test_zh_tw_adaptation.py) 的回归样例。`passes` 由工具生成，不手工维护。

从 OpenCC 重建时，在项目外的独立目录准备 [OpenCC](https://github.com/BYVoid/OpenCC) 检出，确认含 `data/dictionary/TSPhrases.txt`、`data/dictionary/TSCharacters.txt` 和 `LICENSE`，然后运行项目自己的工具：

```powershell
$opencc = Read-Host "OpenCC 检出目录的绝对路径"
.venv\Scripts\python.exe -I -B tools\zh_tw_pack.py build --opencc-dir $opencc
```

默认会更新项目词表及其许可文本，记录上游 `source.commit`，并自动执行 `check`。已有词表中的 `game_phrases` 优先覆盖 `DEFAULT_GAME_PHRASES` 种子；不要用修改种子的方式代替维护现有词条。

审查生成差异时核对来源提交、游戏词条和许可文本。若使用 `--out` 生成候选，工具仅继承该目标文件中已有的游戏词条；应先复制现有词表到候选路径。自定义输出不会同步生成许可文件，校验候选需传 `check --pack <候选路径>`。

## 许可与回归

OpenCC 衍生词表适用 Apache-2.0；[随词表的许可文本](../assets/lang/zh_tw_to_zh_cn.LICENSE.txt) 与 [NOTICE](../NOTICE) 中的署名应一并保留。项目源码采用 [AGPL-3.0-only](../LICENSE)；这两项许可均不自动授予游戏素材或 OCR 模型的再分发权，详见 [许可范围](../LICENSE_SCOPE.md)。

```powershell
.venv\Scripts\python.exe -B tools\check_offline.py --pattern test_zh_tw_adaptation.py
.venv\Scripts\python.exe -B tools\verify_project_licenses.py
```

语言测试覆盖词表与许可存在性、繁简转换、环境变量优先级、缺词表回退、OCR 框输出、地图标题和任务配置。任务配置测试使用临时数据根及 `metadata_only=True`，无需启动游戏；查看结果中的跳过项，依赖缺失导致跳过不代表相关路径通过。

上游新增 OCR 匹配词时，重点核对 [screen_state.py](../src/tasks/screen_state.py)、[扫描任务](../src/tasks/onetime/special_kibo_scan_task.py) 与 [gathering.py](../src/tasks/gathering.py)，按需要补游戏词条并重跑以上检查。若改变词表或许可文件路径，还需同步 [build_desktop.py](../tools/build_desktop.py) 的 `REQUIRED_INPUTS` 与 [check_release.py](../tools/check_release.py) 的 `EXTRA_ENGINEERING_FILES`；离线通过只证明所检查的文字与契约，不证明实机识别效果。
