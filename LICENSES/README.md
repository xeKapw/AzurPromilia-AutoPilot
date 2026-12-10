# 第三方许可原文

本目录保留与清单所记录版本对应的许可、版权和通知原文，不改写其中的条件或免责声明。[collection-manifest.json](collection-manifest.json) 记录文本哈希、组件版本、收集范围与已知缺项；实际收录内容以该清单为准，不能将历史收集结果视为当前锁文件或最终制品的完整清单。

Python、前端依赖与原生组件分别登记。CPython、WebView2 SDK、OpenSSL、GEOS、FFmpeg 等应按最终交付的准确版本核对；文本收录、版本匹配或历史制品验证不代表对应源码及交付安排已经完成。原生条目的 `redistribution_approved` 状态仍以清单为准，本文不修改批准状态。

两项仍待核：proxy_tools 0.1.0的sdist与安装包没有正文，现已原样保留内容对应历史提交的BSD文本；发布包MIT元数据、源码BSD声明与正文存在冲突，且正文含占位符/异常拼接，不擅改或宣称已澄清。react-remove-scroll-bar 2.3.8发布包无正文，npm gitHead在声明仓库无法解析；找到的MIT文本是发布后补入，未作为2.3.8的准确正文收录。版本证据见collection-manifest及docs/THIRD_PARTY.md。

原生宿主相关 NuGet 原始通知另见[组件文本清单](native/dotnet-self-contained-8.0.34/manifest.json)。此目录沿用早期自包含候选的名称与收录范围；当前宿主使用外置 .NET 8 Desktop Runtime，保留这些原文不表示包内仍含 .NET 运行时，也不改变既有批准状态。

原始项目LICENSE为GNU官方AGPL v3英文正文，来源https://www.gnu.org/licenses/agpl-3.0.txt，34523字节，SHA-256：0d96a4ff68ad6d4b6f1f30f713b18d5184912ba8dd389f86aa7710db079abcb0。项目代码选择AGPL-3.0-only不修改FSF许可原文。

当前目录只收录实际第三方组件的许可与版本证据。组件来源、收录范围与待核事项见[第三方组件说明](../docs/THIRD_PARTY.md)。

素材、游戏图像、模型与用户数据不在项目代码授权范围内；来源边界见[素材来源说明](../docs/ASSET_SOURCES.md)，最终源码和制品按[发布工程说明](../docs/COMMERCIAL_RELEASE.md)核对。collect_license_notices.py只收集已有文本、不联网或替第三方清权。
