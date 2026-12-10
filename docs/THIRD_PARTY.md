# 第三方组件与许可

项目代码采用 `AGPL-3.0-only`，适用范围见 [LICENSE_SCOPE.md](../LICENSE_SCOPE.md)，正文见 [LICENSE](../LICENSE)，版权及来源通知见 [NOTICE](../NOTICE)。第三方软件、模型和游戏素材分别适用各自的条款。

## 清单与原文

第三方登记以 [LICENSES/collection-manifest.json](../LICENSES/collection-manifest.json) 及其指向的许可、版权和通知原文为准；目录说明见 [LICENSES/README.md](../LICENSES/README.md)。清单记录版本、文件哈希、收集范围、原生组件与待核项，不能由本文的摘要替代。

依赖锁和构建环境清单不等于最终发行包的完整组件清单。开发依赖是否入包、原生库是否被嵌入，以及实际交付版本，均须对照最终制品确认。保留原文及来源证据不代表再分发已经获准；当前清单的 `redistribution_approved` 仍为 `false`。

## 组件边界

| 范围 | 交付时需注意 |
| --- | --- |
| 前端与服务端依赖 | React、Leaflet、FastAPI 等各自的许可和版权通知须随实际交付保留，不能统一改标为项目 AGPL。 |
| 桌面宿主 | pywebview、pythonnet、CPython、WebView2 SDK 和系统 WebView2 Runtime 的来源与条款分别核对。 |
| 图像与推理 | OpenCV、Pillow、NumPy、OpenVINO 等外层包的许可不替代内含编解码库、数学库或运行库的条款。 |
| 原生库 | FFmpeg、GEOS、OpenSSL、微软运行库等以实际版本、组合方式及对应原文为准；源码、通知和适用的替换／重链接安排需落实到交付。 |
| 输入与构建工具 | pynput 等运行依赖与 PyInstaller 等构建工具分别处理；构建工具的许可或例外不能推广到整个产品。 |

模型权重、OCR 字典及其他非代码资源另见 [素材来源](ASSET_SOURCES.md)。库本身可分发不代表与它搭配的模型或游戏素材也可分发。

## 已知待核项

当前清单保留以下 `pending` 项，后续状态以清单为准：

- `proxy_tools`：发布包元数据、源码声明与保留正文存在冲突，适用许可仍待核。
- `react-remove-scroll-bar 2.3.8`：发布包缺许可正文，后补文本尚未与该版本建立准确关联。

对原生组件，版本匹配或本地存档不能单独证明对应源码已交付、修改兼容性已验证或再分发条件已满足。许可收集和工程测试不改变发布批准状态。构建入口与交付约束见 [发布说明](COMMERCIAL_RELEASE.md)。
