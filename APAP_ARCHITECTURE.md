# APAP (AzurPromilia-AutoPilot) 高密度架构与防漏改动手册

## 1. 全链路数据主干（5 段式）

排查任何识别、定位、显示或飞控异常，严格按此主干从上游到下游一次查清，避免局部盲猜。

| 阶段 | 核心模块 | 职责与关键输入/输出 | 常见故障点 |
| :--- | :--- | :--- | :--- |
| 1. 抓屏与位姿定位 | 原生 WGC + 内联守卫 -> `src/autopilot/runner.py`, `aa_runner.py`, `actuator.py`, `estimator.py` | 抓屏 -> 小地图配准 (`sift`/`sift_b`/`phase_f`/`direct_d`/`spectral_e`) -> `player_pose`, `pose_uncertainty`, 自适应 PPD 转向 | 后端白名单硬编码 `== 'sift'`；录制与巡航未共用定位引擎 |
| 2. 双通道目标感知 | `src/image/minimap_special_icon.py` + `src/perception/world_range.py` | 2D 小地图图标（偏移、`edge_clamped`、北向顺时针 `bearing_deg`）+ 3D 浮标 OCR（`d_3d_m`、裁剪图） | 角度约定混用；3D 浮标距离误贴给近处瞬时假点 |
| 3. 实时联合绑定与确认 | `src/map/fixed_sites.py` (`score_catalog_sites_joint`) + `src/map/discovery_journal.py` (`_bind_record`, `accept_world_range`) + `src/map/special_kibo_sightings.py` | 多帧 2D 射线 + 多帧 3D 球面距联合打分（含 `est_z`/`ground_z`）-> `associated` 或 `region_merged` + 单调确认 | 3D 坐标 `[x, y, z]` 长度校验过滤掉刷点；只改蛋漏改特殊奇波 |
| 4. 后端聚合与区域合并 | `viewer/data.py` (`group_sightings`, `_merge_nearby_regional_groups`) | 刷新周期归组 -> 多射线目录投票 -> 38m 竞争点合并 / 35m 邻近组合并 -> 透传 `region_merged`, `bearing_track`, `world_3d_history` | 聚合层未透传实时写入的 `region_merged` 或拆分相邻两点 |
| 5. 前端三端渲染 | `frontend/src/lib/types.ts`, `features/map/MapView.tsx`, `features/discoveries/DiscoveriesPanel.tsx`, `features/terrain/Terrain3DPage.tsx` | 2D 地图圆标/方向箭头/区域标 + 发现面板详情与复核 + 3D 地形航线与 2D/3D 射线收敛 | 仅改 3D 地形渲染未接回实时识别；`pose` vs `player_pose` 字段名不一致 |

## 2. 强制“成对改动”防漏矩阵

每次动手改代码前，必须定位命中的行并逐列核对，禁止只改半条链路。

| 改动类型 | 必须同步核对的成对模块 | 典型漏改事故 |
| :--- | :--- | :--- |
| 更换/调整定位或识别引擎 | 巡航主干 (`runner.py`, `aa_runner.py`, `special_kibo_scan_task.py`) + 录制/回放入口 + 后端白名单 + 离线调试工具 | 只换巡航不换录制；后端白名单漏配新后端导致固定点绑定静默跳过 |
| 修改定位 / 射线 / 打分算法 | 实时绑定 (`fixed_sites.py` + `discovery_journal.py` 的 `_bind_record` & `accept_world_range`) + `viewer/data.py` 投票 + `Terrain3DPage.tsx` 射线 | 只改 3D 地形显示效果，实时识别仍跑旧逻辑 |
| 修改目标逻辑（双通道） | 奇波蛋 (`_fixed_site_catalog['eggs']`, `unconfirmed`, 黄色箭头 `#facc15`) + 特殊奇波 (`_spawn_points_3d`, `suspected`, 紫色箭头 `#a855f7`) | 修了奇波蛋忘记特殊奇波，或单调确认只保护了一边 |
| 新增/修改字段契约 | `discovery_journal.py` / `fixed_sites.py` -> `special_kibo_sightings.py` -> `viewer/data.py` -> `types.ts` -> `MapView.tsx` / `DiscoveriesPanel.tsx` / `Terrain3DPage.tsx` | 后端写入新字段但聚合层或前端类型漏透传 |
| 修改飞控 / 升降 / 守卫 | `runner.py` + `aa_runner.py` + `actuator.py` + `special_kibo_scan_task.py` | 误恢复已禁用试验飞控；误在原地升降时触发扫描 |

## 3. 跨层关键契约（高频踩坑点）

1. **坐标维度兼容**：奇波蛋目录通常为 `[x, y]`，特殊奇波刷点常带高程 `[x, y, z]`，所有坐标解析统一取 `pos[:2]`。
2. **方位轨迹键名兼容**：`bearing_track` 同时存在 `pose` 与 `player_pose`，读取时必须兼容两者。
3. **方位角约定**：`bearing_track` 中的 `bearing_deg` 为北向顺时针（`0°=N, 90°=E`）；世界数学角换算为 `worldDeg = (90 - bearing_deg + 360) % 360`。
4. **3D 球面距**：真实空间距为 `hypot(d_horiz_m, site_z - player_z)`，联合打分优先用 3D 球面距残差，缺失高程时回退水平距。
5. **区域合并阈值**：`<= 38m` 内得分接近（`>= 0.62 * top_score`）的竞争点自动合并为 `region_merged`（加权质心 + `region_site_count`）；`> 38m` 远距竞争点保持歧义不合并。

## 4. 项目硬红线（禁止回退）

- **原地升降不扫描**：严禁原地升降期间按扫描（会导致高低不准）；边飞边调保持正常检测。
- **确认单调不可逆**：奇波蛋与特殊奇波一旦经目录锁定、3D 浮标或区域合并转正，永不降级回疑似。
- **疑似统一方向箭头**：未精确定位的疑似目标渲染为方向箭头（蛋黄 `#facc15`、特殊奇波紫 `#a855f7`），保留截图与悬停/点击详情。
- **航线传送点编号**：传送落点编号为 `1`，传送点击点（含 Boss 传送点）不占 `1` 号。
- **Windows 前端构建**：`npm run build` 前务必设置 `$env:TEMP = $env:TMP = '<out>\_tmp'`。
