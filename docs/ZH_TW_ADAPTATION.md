# 繁体中文客户端支持说明

本文说明《蓝色星原：旅谣》繁体中文（台灣，`zh_TW`）客户端的识别适配原理、
开关方式、词表维护与上游更新后的回归方法。

## 1. 适配原理

本项目的界面判定、地图名、传送按钮、TP 选项、采集提示与菜单文字全部按
**简体中文词表**匹配（`src/tasks/screen_state.py`、
`src/tasks/onetime/special_kibo_scan_task.py`、`src/tasks/gathering.py` 等）。
图片模板、CNN 与小地图/大地图像素算法与语言无关，不需要适配。

适配点只有一处：`src/core/ocr.py` 的 `OCREngine._parse_result` 在生成
`Box.name` 时调用 `src/core/ocr_text.py` 的 `canonicalize_ocr_text()`。
选择繁体中文后，OCR 文字先按 `assets/lang/zh_tw_to_zh_cn.json` 做
**繁 → 简**规范化，再交给所有既有逻辑，因此不需要改动遍布各处的匹配代码。

词表由 [OpenCC](https://github.com/BYVoid/OpenCC)（Apache-2.0）的
`TSPhrases.txt` + `TSCharacters.txt` 编译，只做**字面**繁→简转换；
故意 **不收录** 以下两本词典：

| 词典 | 原因 |
| --- | --- |
| `TWPhrasesRev.txt`（台湾用词→大陆用词） | 语义本地化，会把 `傳送` 变成 `發送`、`區域性` 变成 `局部`，破坏界面字面匹配 |
| `TWVariantsRevPhrases.txt`（异体字反向规范） | 方向相反，会把 `吃` 变成 `喫` 等，与“繁体→简体”需求相反 |

台湾界面用词与简体官方用词不同、但含义一致的情况（如 `自訂標記` 对应简体
`自定义标记`、`新增標記` 对应 `添加标记`），由词表顶层的
`game_phrases` 人工维护，并优先于 OpenCC 词条执行。

## 2. 如何开启

优先级：**环境变量/命令行 > 任务界面配置**（`--game-locale` 本质上就是设置该环境变量）。

| 方式 | 操作 | 作用范围 |
| --- | --- | --- |
| 任务界面 | 「特殊奇波扫描」任务配置 → **游戏语言** → `繁體中文` | 保存到任务配置，下次加载/运行生效 |
| 命令行 | `APAP-实机.exe --game-locale zh_TW` | 本次进程，覆盖界面配置 |
| 环境变量 | `set APAP_GAME_LOCALE=zh_TW` | 本次进程及其子进程，优先级最高 |

可选值：`zh_CN`（默认，简体）、`zh_TW`（繁体）。
启动时会检查词表；选择繁体但词表缺失/损坏会直接报错并给出版本文件路径，
避免巡航开始后才出现“什么都识别不到”。

> ⚠️ **不要**把任务或语言框架的 `locale` 改成 `zh_TW`。`assets/lang/*.json`
> 的 `zh_TW` 正则匹配的是繁体原文，而本方案输出的是规范化后的简体文本，
> 两者混用会互相抵消。界面语言框架保持默认 `zh_CN`。

## 3. 改动清单

| 文件 | 作用 |
| --- | --- |
| `src/core/ocr_text.py`（新增） | 语言开关、词表加载、最长匹配转换、启动检查 |
| `assets/lang/zh_tw_to_zh_cn.json`（新增） | 繁→简词表（由工具生成，勿手改 `passes`） |
| `assets/lang/zh_tw_to_zh_cn.LICENSE.txt`（新增） | OpenCC 的 Apache-2.0 许可原文与出处 |
| `tools/zh_tw_pack.py`（新增） | 生成 / 校验 / 查询词表的维护工具 |
| `tests/test_zh_tw_adaptation.py`（新增） | 词表、开关与 OCR 输出规范化的回归测试 |
| `src/core/ocr.py` | `_parse_result` 调用规范化（3 行）；`status` 暴露 `game_locale` |
| `src/tasks/onetime/special_kibo_scan_task.py` | 「游戏语言」配置项、加载/运行时应用、启动前校验词表 |
| `app_desktop.py` | `--game-locale` 参数 |
| `frontend/src/lib/config-visibility.ts` | 设置页「游戏语言」的展示名与说明 |
| `tools/build_desktop.py` | 打包必需输入加入词表与许可文件 |
| `tools/check_release.py` | 工程文件白名单加入新增文件 |
| `NOTICE` | 注明词表来源与许可 |
| `README.md` | 功能简介与本文链接 |

## 4. 维护词表

### 4.1 校验现有词表

```powershell
python tools\zh_tw_pack.py check
python tools\zh_tw_pack.py lookup 傳送 星脈節點 自訂標記
```

`check` 会打印词条数量并跑一组回归样例（含 `傳送→传送`、`自訂標記→自定义标记`），
任一不符即返回非零退出码。

### 4.2 从 OpenCC 重新生成

```powershell
git clone --depth 1 --filter=blob:none --sparse https://github.com/BYVoid/OpenCC.git
git -C OpenCC sparse-checkout set data/dictionary
python tools\zh_tw_pack.py build --opencc-dir OpenCC
```

重新生成会保留词表里已有的 `game_phrases` 人工词条（已有条目优先）。
因此日常维护请**直接编辑 `assets/lang/zh_tw_to_zh_cn.json` 的 `game_phrases`**；
`tools/zh_tw_pack.py` 的 `DEFAULT_GAME_PHRASES` 只用于首次生成或词表缺失时的种子。

新增词条后请同步更新 `tools/zh_tw_pack.py` 的 `PROBES` 与
`tests/test_zh_tw_adaptation.py` 的样例。

### 4.3 判断该不该加 `game_phrases`

* 只是字形不同（`冒險地圖`/`冒险地图`、`星脈節點`/`星脉节点`）：OpenCC 已覆盖，
  **不需要**新增。
* 台湾官方用词 ≠ 简体官方用词（`自訂標記` vs `自定义标记`、`新增標記` vs
  `添加标记`）：**需要**新增，否则匹配不上。
* 整句有歧义时优先加完整词组（最长匹配），不要加单字，避免误伤其他文字。

## 5. 上游更新后的回归清单

1. 拉取上游更新后，搜索新增的**简体中文字面量**是否用于 OCR 匹配：

   ```powershell
   rg -nP "[\p{Han}]" src\tasks src\map src\core | rg -i "search|match|pattern"
   ```

   重点检查 `screen_state.py` 的地图名/标题、`special_kibo_scan_task.py` 的
   传送/计分/菜单词、`gathering.py` 的拾取前缀。
2. 若新增词与繁体写法只是字形差异 → 无需处理，OpenCC 已覆盖。
3. 若新增词在台湾客户端是另一种说法 → 加入 `game_phrases` 并补测试样例。
4. 运行 `python tools\zh_tw_pack.py check` 与
   `python tools\check_offline.py --pattern "test_zh_tw_adaptation.py"`。
5. 若新增/改名了打包文件，同步：
   * `tools/build_desktop.py` 的 `REQUIRED_INPUTS`
   * `tools/check_release.py` 的 `EXTRA_ENGINEERING_FILES`
   * `python tools\refresh_release_policy.py --write --output out\<新目录>`，
     人工核对后替换 `release-policy.json`（不要改商业批准字段）

## 6. 设计取舍

* **为什么只改 OCR 出口**：所有文字都经过 `_parse_result`，在出口统一规范化
  可以避免改动几十处匹配逻辑，也保证新代码天然兼容繁体客户端。
* **为什么默认简体且原样返回**：简体客户端下 `canonicalize_ocr_text` 直接
  返回原文，不加载词表、不产生额外开销，不影响现有行为。
* **为什么不做自动检测**：繁简自动判别在专有名词与歧义字上容易误判；
  显式开关可预测、可回退。
* **为什么环境变量优先**：命令行与启动脚本可以显式指定本次运行的语言，
  不受已保存配置影响，便于排查与多账号场景。
* **缺词表不打断巡航**：运行期加载失败时原样返回文本；只有启动前显式
  选择繁体时才报错，避免半途失效。
* **不收录台湾用词词典**：本方案只做字面转换，用词差异由少量人工
  `game_phrases` 精确修补，避免大范围语义替换破坏匹配。

## 7. 已知限制

* 词表只覆盖**识别文字**，不改变已保存的用户数据。识别结果、报告与证据图上的
  文字一律是规范化后的简体（与简体客户端一致）。
* 航线、点位与社区数据保持原样（现有数据源为简体）；请勿混用繁体点位名，
  否则规范化的 OCR 地名会与数据名对不上。
* 非中文客户端（`en_US` / `ja_JP` 等）不在本方案内；其中 `ko_KR`/`es_ES`
  的 PP-OCRv5 识别字典本身不含对应文字，需要另行更换模型。
* 识别字典必须包含繁体字（发行包自带 PP-OCRv5 字典已覆盖）；若使用自备的
  纯简体字典，OCR 原文就会缺字，词表再全也无法还原。
* 最长匹配按“词表内最长命中”执行，通用于本项目的短 UI 文案；不做分词，
  极长的多行文本可能出现跨行误配（实际 OCR 已按 box 拆分，风险很低）。
* 专有名词若台服另行译名（不是字形差异，例如地名/角色名的不同译法），
  OpenCC 无法推断。请对照台服实机截图，把“台服写法 → 项目简体写法”加入
  `game_phrases`；两张冒险地图名与区域按钮建议优先核对。
* OpenCC 的歧义字采用其默认首选（如 `乾→干`，但 `乾隆` 等由 `TSPhrases`
  保护）；若游戏专有名词被误转，用 `game_phrases` 修正。
* 词表提交版本记录在 `source.commit`；升级 OpenCC 后请重建并复跑回归。
