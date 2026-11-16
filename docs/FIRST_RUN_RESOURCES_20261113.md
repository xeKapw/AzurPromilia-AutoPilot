# 运行资源与内部构建

## 当前能力

设置→运行资源、巡航缺资源红框和空地图入口共用资源状态。清单位于程序资源根 `resources/setup-catalog.json`；正式远程下载清单仍为空，不能宣称联网下载已完成。基础目录式EXE可携Python运行环境，但没有正式安装器。

`skibo/resource_setup.py`负责单后台工作器、HTTPS白名单/重定向和非内网地址校验、大小/SHA256、取消、不覆盖已有不同内容及失败回滚。轮询只核文件身份，完整hash在工作器中执行。运行/暂停/准备与资源安装互斥，停止仍可用；Host/token/no-store不关闭。已核验：取消后可重试且不动用户已有文件；重启后需工作器重新校验已装文件。

每包独立状态和进度，两张地图分开展示；来源链接显示主页，不让UI提交任意URL或本机路径。OCR三件齐备安装至 `local-ocr`后下次启动发现，显式参数/环境优先。安装完成不自动运行游戏。

## 侧包构建规则

`tools/prepare_internal_resources.py`必须指定：

```powershell
.venv\Scripts\python.exe -B tools\prepare_internal_resources.py --source <资源根> --ocr-model-dir <OCR根> --resource-manifest <来源清单.json> --output <新目录>
```

清单schema为1，`files`每项必须有 `path`、`size`、`sha256`、`origin`、`evidence`。来源值仅为 `project_generated`、`user_capture`、`map_website`、`third_party_ocr`；这是来源声明，不是许可批准。先人工核制作/获取记录，再生成清单；禁止为通过工具编造证据。

工具只收明确运行路径，先全量校验再创建输出；不扫描资源目录，不收旧界面图集及其裁剪品。当前模板白名单：`assets/coco_annotations.json`（新格式，小图模板用`template_bbox`分离裁剪区与屏幕锚点）与独立小图文件。

## 本轮重建（2026-11-14）

- 两张底图从用户指定网站逐瓦片下载拼合（256块/图，含截断与解码校验），全图缩放比对与现用定位底图平均差<1/255；显示图4096由新底图重生成。网站底图下载不等于再分发许可。
- `char_button`模板从授权捕获的完整游戏帧（egg-frame-samples 20261108T190841Z 批次）按历史标注坐标重新裁剪，5帧白掩码匹配验证通过；新coco仅含此一模板。
- 确认弹窗与登出处理链（`ensure_main`/`handle_login`/`handle_confirm`/`find_confirm`）在当前巡航任务中没有任何调用者，属继承框架的死代码，已连同18个无消费者特征键删除；不需要用户补截图，运行资源不含这些模板。
- 输出：`out/resource-rebuild-20261114/`（staging/清单/侧包-02）、`out/internal-desktop-20261114/package-06`（build_id `20261113T183059Z-f8661ea38b6e`）、`APAP-Internal-Ready-04`（767文件，含侧包）。冻结验证6项与原生窗口Mock烟测通过。
- Ready-04仅供本机内部测试，`redistribution: not_approved`；不随公开源码分发。

## 内部测试副本组装

`tools/prepare_internal_test_bundle.py`要求catalog、`internal-resource-manifest.json`和实际bundles逐项一致；检查路径、大小、哈希、来源及制作证据，拒绝远程入口、链接/重解析点和清单外文件。全部预检通过后才创建新副本，逐文件复制并复核，原始来源清单放入`_internal/internal-resource-manifest.json`并纳入内部清单。状态始终为`not_approved`，不改原制品或用户数据；旧Ready副本未由此自动补齐。

## 离线完整包首次使用

完整解压到本机可写目录，先运行`1-准备运行资源.cmd`。显式`--prepare-local-resources`只安装受信catalog中的本地资源，校验大小和SHA256；不创建引擎、截图、输入或网络下载通道。首次任务配置仅在缺失时依据已安装有效地图新建；已有配置或损坏配置不覆盖。默认24条航线只读使用随包基线。

准备成功后由用户运行`2-启动巡航.cmd`：只读preflight通过、用户确认后，才请求管理员入口的`--real`。进入软件后仍须手动开始任务。查看界面可用`3-启动演示.cmd`；普通和管理员EXE直接双击均默认演示。全流程固定EXE同级数据根，不要求另装Python/Node，不改系统执行策略。自动验收不得执行真实入口。

本地侧包仍仅供本机测试，不等于正式远程资源下载或公开发行。

## 下一步

正式远程清单仍为空。先核资源再分发条款、准确下载身份和模型转换来源，再接入catalog并验证全程。暂停/存疑的页面导航辅助和实验代码保持保留，不按静态审计数量继续删除。旧包与旧图集不回用。优先级见[开发计划](PROJECT_RELEASE_PLAN.md)。
