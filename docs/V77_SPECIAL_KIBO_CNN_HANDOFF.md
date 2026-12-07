# v77 特殊奇波 CNN 与素材交接

本轮已完成本地源码接入、权重安装、素材归档和离线验证。**最终使用 candidate03，不是编号更新的 candidate04/05。原蛋 CNN 保留。旧分发 EXE 未重建，未提交或上传 GitHub。**

## 目录

- 修改后的 v77 源码：`D:\Code\Project-SPECIALkibo\APAP-Release-exe-release-i1jegz56\out\gemini-recorded-follow-v77\ready\code`
- 本地启动：上述 `code` 的上级目录中 `Start-Real-Admin.cmd`，由用户操作。
- 本轮评测与备份：`D:\Code\Project-SPECIALkibo\APAP-Release-exe-release-i1jegz56\out\special-kibo-cnn-v77-t1l9q6qh`
- 永久素材库：`D:\Code\Project-SPECIALkibo\APAP-Training-Assets`

以下源码路径相对 v77 `code`，评测路径相对本轮评测目录。

## 已实现

- 四分类：`egg / special_kibo / other_icon / background`，1536 参数，RGB、32×32、float32、除以255。只向特殊发现链输出 `special_kibo`；不使用新模型替代原蛋模型。
- `src/perception/special_icon_cnn.py`：小地图局部候选、批量 CNN、误报排除。概率门槛0.90、类别差值0.55；每帧最多24位置×5微移。
- 强白光／空心金环先作为中性候选，不硬猜蛋或特殊。清晰帧确认类别；中性光斑只延续已确认、唯一匹配的旧轨迹，不新建发现、不刷新类别证据，原3秒类别期限保留。
- `src/image/actual_special_kibo.py`：统一加载入口；优先模板旁权重，否则从程序 `resource_root()/assets/map` 读取。显式模型路径不被替换。缺权重明确记录旧基线，现存损坏权重不静默回退。
- `src/map/discovery_journal.py`：CNN启用时阻断旧颜色特殊候选绕过；处理同目标类别冲突，保留空间独立的蛋与特殊。实际加载状态、模型哈希、中性候选、冲突均有诊断。
- `src/perception/icon_tracking.py`、`icon_multitrack.py`、`src/map/special_kibo_sightings.py`：中性光斑的同帧测量、身份续接与来源校验。
- `src/perception/icon_cnn4.py`：严格检查模型类别顺序、结构、尺寸、权重键和有限数值。
- `skibo/live_setup.py`：修复启用CNN后模板为None导致启动自检报错。
- `tools/build_desktop.py`：加入模型程序资源构建清单；`src/experiment_registry.py`登记选择与回退。
- 更新了 v77 的 `docs/PROJECT_RELEASE_PLAN.md`、`PROJECT_KNOWLEDGE_INDEX.md`、`KNOWN_ISSUES.md`。

独立回退：启动前设置环境变量 `APAP_SPECIAL_ICON_DETECTOR=legacy`；清除变量恢复CNN。无需修改用户配置。

## 最终权重与训练来源

已安装：`code/assets/map/special_kibo_cnn.npz`，7433字节。

SHA-256：`49d92437ab4f206d078c8ea622d5e2acbdf3ce7668ea7647878961946c43283e`

永久归档：`APAP-Training-Assets/historical_models/special-kibo-cnn-v77-local-v1/`，含权重、当时训练脚本、tiny_model源码、manifest和最终评测。

- candidate03：本次三组连拍（按同一次遭遇计）、用户确认正确的 `c9fb…`、Boss负例 `4274…`、人工目视审核的历史清晰蛋图、紫色地形负例。
- `3fe…`、`d29…` 两组未进入**所选模型**梯度训练，但开发中已多次查看，不宣称是未触碰的独立测试集。
- 后来全量加入上述两组的 candidate04/05 出现新Boss／场景假阳性，保留报告但没有安装。不要按编号挑最新权重。
- 复现所选模型使用永久模型归档中的脚本；评测目录里的训练脚本后来为试训修改过。

## 素材整理

`APAP-Training-Assets/raw_runs/2026-12-02_special_kibo/` 已保存七组原样副本，共344文件；`index.json`有用户标签，`manifest.jsonl`有原路径、大小和SHA-256。

| 组 | 用途／真值说明 |
|---|---|
| `burst_20261202_151512_771857` | 特殊、蓝Boss、顶部任务标 |
| `burst_20261202_151545_813873` | 特殊与蓝Boss相邻 |
| `burst_20261202_151816_034427` | 左下贴边特殊、右下蛋 |
| `4274eb1fb5b447d0a6752823c6f5cdff` | 用户确认Boss误报 |
| `3fe014794a49490199ee4ce844c49623` | 用户确认左特殊右蛋，强闪烁 |
| `c9fb7b9786c94ea787188deea64ed3b8` | 用户确认正确特殊识别 |
| `d29b70931b6a4894b0335bcd82627465` | 完整60张蛋证据；重点37–42特殊漏检；`companion_metadata/`另存eggs.json、summary.json |

- `historical_review_only/`：历史去重86张候选、14张配对全图、63份元数据，56个run；均待审核，不能把自动发现标签当训练真值。
- `historical/`：已审核选用的历史蛋负例及来源。
- `datasets/special_kibo_cnn/real/`：裁片和 `frames.json`、`manifest.jsonl`、`historical_manifest.jsonl`、`hard_negative_manifest.jsonl`。偏移裁片不算新遭遇。
- 三组桌面原图3440×1440，游戏客户区精确裁剪 **XYXY `[1476,183,3396,1263]`**，得到1920×1080，不缩放。
- 用户上传220×220小地图对应全图 **`world[13:233,34:254]`**，11组配对逐像素一致。历史290×248候选按记录的 `crop_origin`，不能按图片高度错误缩放模型裁片。

## 验证结果

53项相关隔离测试通过，0失败/跳过；未跑前端和全项目测试，未实机操作。

128帧按原连拍时序回放，数字为特殊识别＋跟踪输出：

| 场景 | 旧版 | 本次 |
|---|---:|---:|
| 第一组44帧 | 38 | 40 |
| 第二组44帧 | 43 | 43 |
| 第三组40帧 | 33 | 38 |

三组在首次确认后均保持至末帧；第三组蛋仍35/40，双目标同时35/40；所给蓝Boss、任务标、红框Boss反例无特殊假阳性。按0.35秒间隔每组抽8帧：新特殊6/8、7/8、6/8；旧版7/8、7/8、4/8。第一组等待清晰帧导致首次确认晚一个采样点，不能只报提升。

- `3fe…`：3张直接确认，1张中性强光。
- `d29…` 37–42：38/39/41/42直接确认；37/40中性强光。这是稀疏发现截图，不能补帧冒充连续视频。
- 原 `d29…/eggs.json` 中37–42的蛋均有识别记录并关联同一蛋巢；“地图未标蛋”还需核显示／落图链路，本轮不能宣称已经修好。
- 原蛋模型文件哈希未变；已有同类蛋中心偏移导致短暂重复轨迹的问题未扩展修改。

优先看：`final_evaluation.json`、`final_flicker_review.png`、`final_temporal.json`、`final_cadence035.json`、`model_selection.json`。测试在 `buoy_check/neutral_tracking_tests.json`，备份在 `code_before/` 和 `code_before_neutral_tracking/`。

## 3D浮标：仅检查，未修

九帧原算法抽查：第一组仅1/3读到特殊距离；第二组无合格距离且有骑手纹理假候选；第三组3/3读到特殊113米、蛋74米，但额外特殊候选使特殊距离的唯一性检查全部拒绝。

另发现：`unique_range_evidence` 输出距离在 `proof.distance_m`，`DiscoveryJournal.accept_world_range` 的直接投影分支读取顶层 `distance_m`，字段层级不一致。

证据：`buoy_check/baseline.json`、`buoy_check/marker_review.png`。不要用小地图CNN回放证明3D浮标可靠。

下一步：先复用本次代码和所选权重；需要分发时重新打包并核模型确实进入制品。不覆盖原图、用户运行数据或路线；上传／发Release另按用户授权处理。
