# NEXT 创意工坊

新页面使用 /next/ 和 /api/next/。应用基于现有 v92 服务镜像，沿用原有账号 Cookie、用户 ID、管理员和诊断包接口。旧首页继续由 v92 提供。新线路、文件夹、互动和插件包保存在数据卷 next-hub 子目录。

## 线路分类与筛选

单条和文件夹共用线路用途。巡航对应 `patrol`，刷闪对应 `farm_shiny` 和 `farm_mixed`。同类文件夹显示用途和总条数，混合文件夹分别显示每种用途的条数。地图旁的数字是整个资源的节点总数。分类直接取自已有线路，作者无需重新上传。

「只看文件夹」可以和用途、地图、推荐一起使用。指定用途和地图时，文件夹内至少要有一条线路同时符合这两个条件。筛选不会改变文件夹内的条数或下载内容。

## 构建与隔离验证

先按集成版要求安装 web 的锁定依赖。在仓库根目录运行以下命令。

```powershell
node deployment/route-hub/build.cjs
Set-Location deployment/route-hub
tar -cf candidate.tar Dockerfile next_main.py next_hub.py next_validation.py community_pack.py community_api.py community_hub.py notify_gateway.py site/hub.js site/hub.css site/index.html
```

将归档解到独立构建目录。在服务器上复用已发布的 site/felis.webp 和 site/sprout-valley.webp，或用 Pillow 将旧服务的 basemaps/felis.jpg、basemaps/sprout_valley.jpg 缩至最长边 2048，按质量 82 转为对应 WebP。构建上下文只包含上述文件。基础镜像需要包含 v92 的 app 和 static，固定在已验证的 v92 标签。不要把生产环境变量、用户数据或本机线路放进上下文。

```sh
docker build -t apap-route-hub:next-candidate .
docker run -d --name apap-next-check -p 127.0.0.1:18091:8080 --tmpfs /data:rw,size=256m \
  -e DATA_DIR=/data -e SESSION_SECRET="$(openssl rand -hex 32)" apap-route-hub:next-candidate
```

将本机 IPv6 回环端口 19091 转发到服务器 127.0.0.1 的 18091。确认目标为上述全新、使用 tmpfs 的一次性测试容器后，使用带 requests 的 Python 运行 smoke.py。脚本会注册临时账号和写入测试资源，禁止连接生产服务或生产数据卷。验证社区插件时，创建测试容器时另加 `-e APAP_COMMUNITY_PREVIEW=1` 和 `-e 'APAP_PLUGIN_AUTHORS=*'`，验证登录投稿、匿名读取和管理员审核。完成后删除测试容器。

## 发布与回滚

1. 保存原 Compose 文件和运行镜像标签，在受限备份目录中用 SQLite backup API 为 hub.db 和已存在的 next-hub/resources.db 创建一致性快照，保存已有 ZIP。检查快照 quick_check。
2. 将通过验证的同一镜像标记为独立版本。将构建目录保留在 next-releases 下。检查 apap-route-hub 的 build、image 和 pull_policy，保留原端口、网络和挂载。仅在需要变更社区插件开放范围时调整下文的预览配置，其他环境变量保持原样。运行 docker compose config -q。
3. 执行 docker compose up -d --no-build --no-deps apap-route-hub。检查原首页、/api/config、/next/、脚本、样式、两张底图、/api/next/health 和 /api/next/resources。未登录请求 /api/next/resources?manage=true 应返回 403。另行在正常浏览器及桌面客户端验证公网访问。
4. 社区预览已启用时先执行下文的版本回退检查。如需回滚，恢复上一步备份的 Compose 文件，确认原镜像标签仍指向备份记录中的镜像，再次仅重建 apap-route-hub 服务。保留 next-hub 数据。正常版本回退无需覆盖用户数据库。

## 客户端边界

独立 WebView 只接收指定页面发出的 ready、choose、import、plugins 和 choosePlugin 消息。plugins 可携带 64 位十六进制摘要，只定位已核验目录中的卡片，不能触发下载、授权或启用。用户先在客户端选择本机线路，再确认公开发布。下载线路会在本地重新校验并保存为副本。旧数据包在「创意工坊 → 已安装 → 数据包」导入。新版 NEXT 的「创意工坊 → 插件」直接展示审核目录。点击卡片上的「安装和更新」，确认版本和权限后启用。普通浏览器提供 ZIP 下载，可在「插件管理」导入。

客户端通过 `pluginPicker` 声明支持原生选框。选择文件时，`choosePlugin` 只携带请求 ID。客户端用主窗口所属的 Windows 对话框选择 ZIP，在本地检查包结构、大小和清单摘要。只向原工坊页面回传文件名与已校验的内容，不接收页面指定的路径，不传本地路径。点「提交审核」才会向服务器发送文件。独立浏览器沿用网页文件选择框。

验收时从软件内进入「创意工坊 → 插件 → 上传插件」，确认 Windows 文件对话框实际可见，取消后能再选，选错文件有提示，选好文件后仅在点击「提交审核」时发出一次请求。拦截浏览器文件选择事件无法验证原生窗口是否出现。投稿测试只用隔离账号与隔离工坊。

## 社区插件投稿与审核

该模块默认关闭，关闭时不挂载新接口，也不初始化社区表。启用 `APAP_COMMUNITY_PREVIEW=1` 后，插件目录公开可读。设置 `APAP_PLUGIN_AUTHORS=*` 允许所有已登录用户投稿。也可以填写逗号分隔的账号 ID 限定投稿人，留空时仅管理员可投稿。审核始终只允许管理员操作。新版本通过前，已上架版本仍可下载。配置改变后需重建工坊服务。

1. 先运行 `py -3.13 deployment/route-hub/check_community.py`。使用[独立作者工具](../../docs/workshop-plugin/README.md)生成非示例标识、真实最低版本的包。按上文构建页面和隔离容器。
2. 在工坊「插件」页点右上角「上传插件」，登录后选择插件 ZIP，再点「提交审核」。首次投稿和更新使用同一入口。提交后进入「我的发布 → 插件」，包含管理员在内的所有用户只看到本人的投稿。管理员从「管理中心 → 插件审核」处理全站投稿。提交走独立的 `POST /api/next/plugins/submit`，沿用已有账号和请求头要求。首个有效投稿绑定作者。相同内容重复提交返回已有状态，每名作者最多同时待审十版。单个 ZIP 最大 512 KiB。
3. 审核页先显示待审版本，同组按投稿时间倒序展示，每页 300 条，搜索与状态筛选先于分页，刷新保留筛选和页码。核对版本时，对照同一 ID 下除当前摘要外已批准的最高三段数字版本，范围与双版本目录一致。含 `workflow.add` 的巡航和领奖权限使用工作流文案，逐项确认加入方案。手动入口仍须每次另行确认。管理员通过、拒绝、撤回或封禁指定摘要。拒绝、撤回和封禁须填写原因。所有动作保留账号与时间。拒绝后使用新版本重新投稿。
4. `GET /api/next/plugins/catalog` 默认返回每个标识最高的已批准 v1 包和完整封禁列表。仅已批准版本可通过 `download/{sha256}` 下载。撤回会回落到其余已批准版本，封禁额外通知刷新目录的客户端停用。网页没有向桌面派发游戏命令的权限。
5. `resources.db` 的 community_authors、community_versions、community_reviews 和 community_favorites 四张独立表按原备份流程保存。预览包随版本一同保存在数据库内，旧表和旧文件不变。关闭预览可撤掉新接口，请先考虑已安装用户获取封禁清单的需要。

网页的 `GET /api/next/plugins/browse` 复用客户端版本筛选，仅返回已上架的公开版本、实际投稿账号昵称及当前账号的收藏状态。`PUT /api/next/plugins/favorite/{id}?active=true` 需要登录，收藏按账号与插件 ID 保存，切换版本后继续有效。撤回或封禁所有版本后不再展示。客户端目录协议不含账号或收藏信息。

### 路线规则与发行版

投稿、核对和批准共用验包入口。工坊校验两份 JSON、大小、摘要、清单、工作区、手动入口、动作和权限集合。`chestRoute` 只允许 `task.chests`。工坊把 `routine` 作为非空 JSON 对象保存，检查文档深度、数值与字符。安装和运行时由本机校验具体规则。作者工具打包时按配套 SDK 严格校验。审核前请在目标发行版上验证。后续新增路线参数、决策和界面字段无需部署工坊，新增权限或宿主动作仍需同步。

目录和内嵌网页分别请求 `catalog?schema=2&workspace=chestRoute&host=0.2.12` 和 `browse?host=0.2.12`。按三段数字比较，先筛最低兼容版本再取各 ID 的最高版本。路线工作区以 0.2.12 为首个目标发行版，清单声明更高时以清单为准。目录保留清单原值供摘要和元数据复核，网页和审核队列显示生效的最低版本。旧客户端未报版本的目录按 0.2.11 处理。无合适版本时内嵌网页提示升级，目录省略该插件。独立浏览器不带 host，展示最新已批准版本。封禁列表不按版本过滤。

回退到读取 plugin.schema.json 的旧工坊之前，核对已批准和待审的路线包能否用旧规则解析。旧版本无法预览它不认识的规则，也不按发行版筛选目录。保留原包、审核历史和数据库。

## 社区插件 v2 升级与回退

- v2 指 `plugin.json` 的 `schemaVersion`，与清单版本、插件发行版本和 `minHost` 分开。旧记录的 `meta` 缺少该字段时按 v1 读取，无需迁表或重打包。新投稿从服务端校验结果写入该字段。
- 目录参数 schema=2 同时接受 v1、v2。再加 workspace=chestRoute 和受支持的 host 版本时返回通过审核的手动宝箱工作区。省略 schema 时只返回 v1。先过滤再按同一 ID 的三段数字版本取最高版。仅有 v2 的 ID 不出现在旧目录。两种目录都保留所有封禁摘要。代理须透传查询串并遵守 `no-store`。
- 新客户端访问只支持 v1 的旧服务时，服务会忽略参数，缺少版本字段按 v1 处理。旧客户端内嵌网页也会加载服务端的投稿页，登录账号能提交 v2 不代表本机能安装。管理员的「发布数据包」走普通 `/api/next/packs`，社区包请走「插件」页右上角的「上传插件」。下载按已批准摘要授权，目录筛选不限制直接下载。

### 部署顺序

1. 先暂停社区投稿和审核，保留目录与封禁读取。用同一提交构建网页和镜像，确认镜像包含支持 v2 的 `community_pack.py`、新版 `community_hub.py` 和开启预览时挂载路由的 `next_main.py`。桌面发布不会自动更新工坊服务。
2. 在隔离环境用同一 ID 依次投稿并批准 v1 的 1.9.0 和带图层的 v2 的 1.10.0。核对权限、最低宿主版本与下载摘要。默认目录应取前者，带参数目录应取后者。撤回后两者均回到前者，随后封禁 v2，两边都应返回该封禁且下载返回 404。
3. 确认所有旧实例已退出流量并停止访问共享库，再开放 v2 投稿和审核。旧实例无法审核 v2，也会把已批准的 v2 发给旧客户端。旧版和新版客户端可以同时使用升级后的服务。

### 回退检查

优先回退到保留双版本校验和目录分流的镜像。必须退到仅支持 v1 的服务时，先暂停投稿，仅保留回退操作员的审核写入权限。在新版审核页逐页撤回已批准的 v2，拒绝或封禁待审 v2。随后暂停审核，对当前 `next-hub/resources.db` 只读执行全库核验。目录只显示每个 ID 的最高版，无法证明旧版已全部撤回。

```sql
SELECT id, version, digest, state FROM community_versions
WHERE state IN ('approved', 'pending')
  AND COALESCE(json_extract(meta, '$.schemaVersion'), 1) <> 1;
```

查询成功且返回零行，并核对两种目录均只剩 v1 和完整封禁后，方可切换旧镜像。若仍有记录，按摘要在新版审核页处理后重新核验。撤回不会停用已安装副本，需要停用时按审核流程封禁。旧服务无法核对留存的 v2 正文，恢复双版本服务后再处理这些记录。保留数据库和审核历史，避免用升级前快照覆盖新增封禁。
