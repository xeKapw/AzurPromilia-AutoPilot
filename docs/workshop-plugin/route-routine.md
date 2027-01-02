# 本地路线规则 SDK v1

V2 手动插件可在 plugin.json 顶层写入 routine。当前接入点为 chestRoute 工作区和 task.chests 权限。每次执行仍要玩家确认地图和点位。旧包省略 routine 时沿用原执行路径。发布需要指定工作区和规则，只能申请 task.chests，通过工坊审核后在支持该工作区的客户端显示。

## 最低发行版

路线工作区首个目标版本为 `0.2.12`。发布包的 `manifest.json` 请把 `minHost` 写成已验证支持所有用到的功能的最低 APAP NEXT 发行版本。以后若依赖更新的接口，按实际发行版提高该值。插件自己的 `version` 独立递增。工坊目录按客户端版本选择可安装的最高版。

集成测试可在 alpha 构建时指定 `-p:CommunityPreviewHost=0.2.12`，只改变插件目录查询与安装检查。正式包按应用程序集版本。请用配套作者工具检查规则并在目标客户端验证后再投稿。工坊检查包结构和权限，新增 `routine` 字段由对应版本的作者工具和客户端解析。客户端不认识的规则会在安装前拒绝，已启用的版本保持原状。

## 0.5.10 的连续起飞与指定绕行

连续飞行和换位重试沿用离场时的实测位置，在附近搜索小地图，确认新的稳定位置后起飞。日志中 `positioning=mini` 表示以小地图开始，`nav.relocate` 表示定位丢失后转入重定位。传送段保留大地图。途中插旗仍需开启高程校准并满足异常条件。

骑乘直降时如果挤回箱顶，优先向当前侧让开。横移受阻时交替尝试向外的两个斜方向。让开后重新按实测位置对准箱位并检查下降需求，沿用该点的转身时长、交互和补降次数。距箱心 2.4 米内的非战斗换位省去预先抬升。

高空让位两次仍贴近箱心且高差超过 6 米时，先降到箱位上方 4.5 米，再测三帧位置。纠偏后最近三帧都离箱心至少 0.95 米、当前距离不超过 2.4 米即可继续下降。让位次数不因分段重置。若仍无法下降，按 `blocked` 决定是否对当前箱位救援一次。短暂丢失镜头时先复用同一捕获源静止直降前的方向，仍无读数时允许相对扫视，角色箭头独立复核。

### 外置路线的拾取记录

- 中文客户端复用游戏的单行 OCR。以 1920 × 1080 为例，在左下角 X 74–316、Y 638–766 内跟踪三行名称的纵向位置，按画面高度缩放。使用交互前的可见行作基线，跳过滑入中的残行。相邻采样的位置和笔画稳定后才读取一行，保留实际识别的名称和数量，同名材料跨帧去重。
- 按 F 后开始检查已有帧，通常每 360 毫秒一次，2.35–5.8 秒内缩到 180 毫秒，战斗时以最后看到目标的时间更新。出现新内容后最多 900 毫秒内每 60 毫秒检查像素。每次 OCR 结束后至少间隔 160 毫秒，单点最多 10 次。主会话和子会话都按耗时调节。单点内两次 OCR 用时达到 40 毫秒后，对应间隔改为 220、90、240 毫秒，单点预算缩至 6 次。耗时偏高会再退让，错过的检查不补跑。
- 单笔尤尼达到 200 立即结束补读。先读到精华时确认领取并停手，最多再等 1.5 秒补金额。未读到的金额保留空值。其他材料只记在 `materials`，不能证明已领取。开箱记录只显示本次看到的项目，不能保证包含所有掉落。
- 日志每点汇总 `samples`、`bursts`、`ocr`、`limit`、`totalOcrMs` 和 `maxOcrMs`。使用现有游戏日记录目录，不另存画面。内置每日宝箱沿用原识别路径。

直降包可选填 `routine.approaches`。每条规则只作用于指定方向的一段。出发点是上一箱位的完整 ID 或实际传送点名称，目标是箱位完整 ID。自选补拿、传送救援按实际起点重新匹配。例如下面的配置只修改从 102005 飞向 102002 的线路。

```json
{
  "approaches": {
    "chest-101-102005>chest-101-102002": {
      "via": [{"east": 64, "north": 9}, {"east": 15, "north": 9}],
      "extraM": 10,
      "entryM": 6
    }
  }
}
```

- 最多 64 条规则。每段 `via` 按顺序给出 1 至 5 个转折点，每个分量是相对目标箱心的整数米，范围为 −200 到 200。向东和向北为正。宿主按当前地图比例换算。
- `extraM` 在这段巡航高度上增加 0 至 30 米。`entryM` 为 0 时沿用自动入口。非零时只适用于已有巡航限高的箱位，最后一个转折点作为水平入口，距箱心需在 4 至 24 米内且具备净空。水平进入高度为箱位 Z 加 2 至 8 米，填 1 时按 2 米处理。最后仍在箱侧单独刹车并下降到箱位高度。
- 路径超出地图、额外绕行超过 180 米、入口不合适或与专用通道冲突时沿用原规划。日志 `approach=auto` 表示自动规划，其余值为匹配的起点。专用洞穴和步行路径保持原逻辑。

## 0.5.9 的侧方直降与换向

- 有 `turnBudgetMs` 且在 `flow` 中使用 `orient` 时，骑乘转身可以直接按箱位选择八向键。转身只复核位置、箱心留距、箭头和菜单，地形仍用于额外下探、落地和步行。在这个模式下，`flow.start` 含 `descend` 且省略 `lower` 即选择箱位直降。保留 `start` 的 `lower` 可沿用悬停接近。
- 普通飞行点在箱侧刹车，三帧精定位后才执行最后的定高动作。距箱心不足 1.10 米时向外挪，超过 2.40 米时从当前侧靠近，几乎重叠时按计划侧移出。主下降在实测位置进行，目标为箱位 Z。树冠下的横向入口保留通行高度，特殊洞穴和步行段沿用专用路径。下降中连续定位过近会中断并复核，低空距箱心不足 0.95 米会重新让位。
- 可在 `start` 把 `flying+near:orient` 放在 `flying+near+!deepened+!other:descend` 前。每档先对准箱位，未转动可换另一侧。明确的宝箱菜单优先。可在 `hover` 的 `scan` 和 `finish` 之间加入 `last+misaligned+!mountedOnly:land`，让仍未对准的点尝试安全下骑。没有可靠落脚面时仅尝试附近可用落点。
- `probeDepthCm` 大于 200 时，直降后的开阔地按完整支撑、窄边、外圈临边或缺口、脚下无同层支撑且空中有净空分档，各自每次最多补降 3.5、2.5、2、1 米。首次转身受阻且无其他菜单时，`scan` 可用 `flying+near+!probed+!other:descend@start` 请求第二次下探。每点最多两次，额外按键时长不累计为实际位移。
- 骑乘连续飞行优先使用已确认领取的箱位高程。未确认且补降后仍有同层地面时，可沿用该处地面作参考。只有规则包含 `measure` 且玩家开启高程校准，才会在缺少同层支撑的补降或升降画面中断后仍未核实时，尝试在下一段途中插旗。轻微平移、连续未领取、普通长降和传送重开均不单独触发。
- `lidOffset`、`dropReady`、`dropPaused` 对应让位、授权下降和中途复核。`orient=direct`、`orient=alternate`、`orient=check` 分别记录选键、换向和复核。续飞记录含 `departureZ`、`source`、`verify`，实际发起途中测高时记录 `event=verifyDeparture`。沿用本机记录和既有权限。

## 0.5.8 的连续转身和补降

- 在 `flow.start` 中把 `flying+near:face` 放在 `lower` 之后、`search@scan` 之前。先对准箱位，进入 `hover` 后由 `front:orient` 控制角色。进入扇形搜索时才左右观察。镜头尚未对准时，近距离最多调整三次。
- 启用 `turnBudgetMs` 后，本地飞行首次交互前，镜头偏差在 12° 以内、箭头偏差至少 75° 时可以连续转身。按当前箭头选顺时针或逆时针，每次只按一个方向，距下个正方向约 15° 时松开旧键并换键。每次续按需要新画面、箭头和定位，单次有效期受 `faceRetryMs` 限制。短暂的菜单提示可让转身提前结束，按 F 前仍需复查。云端、扫视和小角度纠偏沿用分段短按。
- 飞行转身检查水平移动空间、箱心留距和实际位移。禁止下骑点和地面缺失点仍可在空中转身。此检查不能授权补降、下骑或判定空箱。
- `flow.scan` 在试按后补降规则之后可加入 `flying+near+!deepened+!probed+!other:descend@start`。首次补降受阻时，转身后用实测位置重新判断。第二次补降仍要求上次补降后有过交互尝试。开启窄边复核时，普通飞行点若外圈临边，脚下同层、35 厘米内圈八向走面及上方净空通过复核，可额外下探至多 60 厘米。落在不满足条件的边缘时继续悬停。
- 诊断记录中 `roll=switch` 给出旧键、新键、箭头和已用时间，`roll=stop` 给出停止原因，`mountedDescent=skip` 给出地面判断。一次连转的 `orient=check` 汇总整段耗时和最终方向键。结果行的 `turnMs` 为累计方向键时间，`boxSamples` 为宝箱实体检测次数。沿用原有本机记录目录、游戏日和工作流权限。

## 0.5.6 的低空转身与近箱检测

- 在 `routine.tuning` 声明 `turnBudgetMs` 启用按当前镜头和箭头逐步切换方向键。取值 250–1200 毫秒。示例包每点最多用 950 毫秒，`faceRetryMs` 设为 120 毫秒，限制单次按键。旧包省略总时长时保留原转向规则。
- 示例的 `flow.start` 先申请 `descend`，只在 `!near` 时申请 `face`。进入 hover 后 `front:orient` 使用箱位和三帧实测位置计算目标方位，沿短方向选取八向键。单次选键最多向前看 90°，随后按最近两帧的稳定箭头复核。方向相差 25° 以内时可申请试按，明确菜单优先。
- 最后一段水平飞行的实测位移、箭头和导航方向一致，且到点后箭头仍吻合时，宿主在下降过程中保留这一方向，避免相反的镜头读数干扰选键。箭头跨过箱位的正背面时，若下一组按键会抵消刚完成的转动，可沿刚才的方向再短按一次。日志中 `inbound` 为保留的进场方向，`follow` 表示沿用按键。
- 大角度首次按键最多 80 毫秒，随后按实测位移、箱心余量和剩余角度调整。按键期间只额外检查宝箱菜单区域。若提示消失且实测箭头跨过提示方向，可回转一次，按转过角度占比计算 25–55 毫秒。前后箭头不稳、位置变化超过 20 厘米或时序过期时跳过回转。累计最多十次转身、两次留距，均计入总时长。绕箱累计偏移达到 35° 时停止转身。连续两次未改善 5° 时停止当前方向的尝试。插件在扫视末尾再次申请 `orient` 时，若镜头已变化至少 22.5° 且箭头稳定，可在剩余预算内重试一次，仍无进展则停止。
- `chestScorePct` 可设 45–95，省略时不开启宝箱实体辅助。示例取 60。仅在靠近箱位且菜单未解决交互时升级当前帧的检测，每点最多三次。使用已有模型，复用同帧 HUD、OCR 和奖励跟踪结果。只接受与地图方位相差不超过 35° 的普通宝箱框，选键时最多修正 2°。
- `hover` 的 `box` 只在当前帧检测符合条件时成立。示例用 `!front+box+misaligned:orient` 处理扫视中的偏向，用 `box+!other+!misaligned:probe` 申请交互。允许一次额外的见箱试按，仍受 maxPress、朝向和菜单检查约束。历史检测保留给记录，不能触发战斗或确认领取。示例的 `enemy` 只响应 newBar。

## 0.5.5 的骑乘朝向复核

- 在 `routine.tuning` 声明 `faceRetryMs` 启用八向转身和朝向复核，可选 60–120 毫秒。示例用 85 毫秒。省略时保留旧包正面短按方式。
- 在 flow.start 中先处理偏离落点，再将 `flying+near+!deepened:orient` 放在首次 descend 前。到点时若箭头稳定且偏差超过 20°，可以先转身一次。转身高度下限为箱位下方 2 米，上限为箱位和同层地面中较高者上方 2 米。宿主按镜头到箱位的夹角选择方向键，并检查箱心距离与落点支撑。
- hover 使用 `!shifted+!persistent:orient`，正面及左右扫视时均可纠正箭头。出现其他交互仍允许转身，选中宝箱时交互优先。每次按键后清空定位窗口，重新取三帧并检查最近两帧箭头差是否在 12° 以内。同一高度正面最多两次转身，单点总计最多四次转身及一次后退留距。
- 示例使用 `front+!other+!misaligned:probe` 和 `last+!other:probe`。misaligned 表示朝向未确认，包含箭头不稳和偏差超过 20°。末尾允许在没有其他交互时试按。方向未确认的试按不能作为记录未发现或再次补降的依据。

## 0.5.4 的转身、换位和战斗

- 在 hover 中把 `front+!other:orient`、`last+!other:orient` 放在 probe 前。宿主复核角色箭头、镜头方向、支撑和箱心安全距离。每点最多两次前进转身和一次后退留距，每次移动后需要新的三帧定位。交互菜单优先。
- 在 flow.start 的 align 前使用 `flying+deepened+!near:lift`、`flying+stalled+!near:lift`。仅在距离小于 0.85 米或超过 2.4 米且不超过 6 米时申请一次恢复。净空允许时抬升至目标上方 2.7 米，受遮挡时只允许同层短移。后续 align 使用已选位置并复核实际落点，沿用单点换位预算。
- after 的 `clearLaunch` 在续飞前检查中心及 0.75 米、1.5 米两圈净空。地面候选位置在 3.75 米内，须复核同层可通行路径和箱心距离。飞行状态优先保留原离场通道。blocked 可用 `connected+launch+!retried:reposition` 在首次连飞起飞失败时再换一次位置。每次尝试最多 4 步、6 次转向和 6 秒。离场不重复写入上一点的结果。
- enemy 使用 `["newBar:fight","ignore"]` 时仅用新增血条识别并跟踪目标。旧包显式使用 mimic 时保留外观模型。attack 可写 `["offCenter:turn","ultimateReady:ultimate","skillReady:skill","attack"]`，只在目标可见时执行。tuning.ultimateMs 范围 8000–30000 毫秒，默认 15000。R、E 分别沿用刷闪 5000、2000 毫秒的施法保护，其间可平 A。ready 由时间推算，无法保证技能释放。
- 本次交互后新出现的左下角奖励是领取依据。单笔尤尼至少 200 或精华至少 1 个，任一满足即可。血条消失只触发停手和等待。奖励确认后，等待脱战和定位只影响后续是否续飞。

## 0.5.3 的骑乘下降

- `descend` 可以出现在 flow 和 hover 中。示例包在 start 优先申请 `flying+near+!deepened:descend`，在 scan 用 `flying+probed+!other:descend@start` 申请第二次。动作执行后清空定位窗口，再按实测位置和目标重新确定朝向。已补降时省略 lower，避免因坡面小幅偏移反向抬升。旧版 `deepen` 留给原包。
- 每点最多执行两次 `descend`，第二次要求上次下降后发过 F。需飞行、非战斗、交接确认、三帧定位、距箱心 0.85–2.4 米和同层地面复核。额外指令行程读取 `probeDepthCm`，默认 150 厘米，完整支撑最高 200 厘米，复核通过的窄边或遮挡位置最高 100 厘米。单次含接近共不超过 8 米。只有计划接近段更新估值。
- 在第一次 `descend` 与 `lower` 之间加入 `flying+near+!deepened+!mountedOnly:align`，可在地形限制补降时寻找同侧 1 米内可用位置，移动不能穿过箱心保护区。只对普通飞行入口生效。沿用 landingMoves 和 landingExtraMoves 的单点总预算。
- hover 不声明 `land` 即不会为普通取箱主动下坐骑。按 F 至少两次后仍有明确提示时，宿主以 `persistent` 查询 hover 的下降或下骑动作。示例包使用 `persistent+!other:descend`。战斗和特殊步行入口独立处理。
- hover 的 `finish` 等待最后一次 F 后的新血条窗口结束。两次补降、近距离试按、完整搜索、脚下支撑和无交互证据等条件均满足才记未发现，其余情况复查。只有确认奖励才算领取。
- 方向丢失且必须移动时先尝试恢复镜头，持续 1.8 秒仍不可用则复查。近距离失去朝向 650 毫秒后可继续原地交互，不按假设朝向移动。骑乘状态不明超过 2 秒、持续无稳定定位超过本地 4 秒或云端 9 秒会单独报告。计时针对持续收到相应画面的接近阶段。

## 0.5.2 的停位与测高

插件可在 `routine.flow.start` 的下降动作前加入 `flying+offPad+!mountedOnly:align`，在 `routine.flow.scan` 补降前加入 `flying+probed+heightGap+!other:measure@start`。两项均可独立省略。

| 字段 | 用途 |
|---|---|
| offPad、align | 交接精定位与目标停点偏离，或越过箱位。脚下已有支撑时继续原流程。需要换位时沿用 landingMoves 和 landingExtraMoves，重新检查实际停位 |
| heightGap、measure | 升降期间画面中断，且启用了高程校准。试按无提示、未进入战斗且地形适合时，申请一次插旗并在重新定位后读取高度。未测出有效结果时保留原估值 |
| hover 的 shifted | 换位后实测离上次空中试按位置至少 35 厘米。在 hover 开头写 `shifted+!other:probe` 可申请一次贴低试按，计入 maxPress。仅有小范围支撑时可悬停试按，不下坐骑 |
| tuning.brakeLeadCm | 0–100 厘米。限制沿最后一段水平直线提前刹车的距离，最高为该段长度的十分之一。若末尾在同一坐标下降，提前刹车应用于下降前的水平停点，保留原下降动作。默认 0 |
| tuning.canopyGapCm | 0–60 厘米。遮挡点外圈仅一侧只记有高层时，基础陆地与中心走面的最大高差。要求 landingMarginCm 小于 75，脚下有同层走面且内圈八个方向通过检查。默认 0 关闭 |

不改变普通巡航的测高条件。换位移动后的 `trim` 来自连续两次位移方向，只用于修正下一步短移，不参与公共转向标定。

## 0.5.1 的普通落地参数

在 `routine.tuning` 中设置以下可选整数。旧版显式规则未声明新字段时保持原有换位上限和 75 厘米外圈检查。未声明整个 `routine` 的早期兼容包使用当前内置默认值，即额外 3 次和内圈 50 厘米。

| 参数 | 范围 | 用途 |
|---|---|---|
| landingMoves | 1–5 | 基础换位次数。默认 4 次 |
| landingExtraMoves | 0–3 | 每次换位后，实测到同一落点的距离缩短至少 4 厘米且剩余不超过 1.2 米时，允许的额外次数。0 表示不追加 |
| landingMarginCm | 50–75 | 脚下和外圈三侧有同层支撑，仅一侧高度未知时，复核内圈八个方向的半径。75 表示关闭内圈复核 |

内圈复核不适用于已知断层、越界、脚下无同层支撑、禁止下坐骑的点。旧动作 deepen、地面移动和换位目标仍须通过完整外圈检查。所有参数服从单点时限和总按键次数上限。单点的 `direct_no_safe_drop` 和 `direct_dismount_failed` 分别表示落点未通过检查、下坐骑未确认。

## 0.5.0 的接近流程

插件可在 `routine.flow` 里自定义接近阶段。每个目标从 `start` 开始，落地和地面换位后重新进入 `start`。状态名以小写英文字母开头，最多 24 个英文字母、数字或下划线。最多 16 个状态，每个状态最多 16 行，最后一行无条件。所有状态都须从 `start` 可达。

```json
{
  "start": ["flying+near:lower", "face", "!near:move", "!reachable:reacquire", "!reachable:review", "flying:lower", "search@scan"],
  "scan": ["drift:restart@start", "drift:review", "flying+probed+!other+!deepened:deepen", "search"]
}
```

按顺序试用候选动作。每次只接收一个可用动作，`@状态名` 指定下一次评估的位置，省略时保持当前状态。无动作可执行时记为复查。没有跳转的 `search` 会在下一帧继续经过本状态的前置判断。空中动作、落地和敌人处理仍须通过宿主的实测条件。出现明确交互提示、奖励、战斗或危险状态时先处理这些信号。复查不会产生已领取记录。

| 条件 | 含义 |
|---|---|
| flying、ground | 飞行或已下坐骑 |
| near、reachable | near 为 0.95 米到 reachCm，骑乘补降后下限为 0.85 米。reachable 为 0.82 到 3.2 米 |
| tooClose、far、drift | 距箱心小于 0.85 米、超过 3.2 米、已经开始搜索后偏离可尝试范围 |
| stalled、corrected、rescued | 连续移动无进展、已做短距离纠偏、已刹停重定位 |
| front、last、probed、other | 扇形正面、末尾、已试按、存在其他交互 |
| mountedOnly、deepened、stepped | 禁止下坐骑、已补降、地面已换位 |

| 动作 | 行为 |
|---|---|
| lower、face、move | 贴近箱位高度、转动镜头、按实测位移短移 |
| orient | 首次补降前申请按方向键调整角色朝向，需要设置 faceRetryMs 或 turnBudgetMs。0.5.6 示例包把转向放在补降后的 hover 中 |
| nudge、sidestep | 短距离前后修正、受阻时侧移 |
| restart、reacquire | 重新接近、刹停后重新定位。重定位每点最多一次 |
| descend | 申请骑乘贴地下降，适用上方的单点次数和地形限制 |
| deepen | 无提示试按后在有支撑的位置补降一次，不插旗、不改写高程基准 |
| search、review | 交给 hover 或 ground 表、记录待复查 |

`routine.tuning` 可只写需要改变的参数。reachCm 为接近区外沿，probeDepthCm 为补降深度，reacquireCm 为允许重定位的最大距离，fixSpreadCm 为三帧定位最大偏差。maxCorrections 和 landingMoves 控制纠偏和安全落点换位次数。movePercent 控制短移比例，settleMs 控制空中移动后等待，approachMs 控制接近时限。单位为厘米、毫秒或百分数，范围见 `api route.routine`。所有上限受宿主单点时限与地形检查约束。飞控使用 APAP 公用速度和校准设置。长距离下降不会单独触发插旗。

```sh
python community_pack.py decide my-route flow.start --args '{"flying":true,"near":true,"reachable":true}'
python community_pack.py decide my-route flow.scan --args '{"flying":true,"probed":true}'
```

`decide` 输出按条件匹配的候选动作，不模拟物理环境。对照运行日志中 direct id、state、action、next、dist 排查。旧包没有 flow 时走兼容流程。

## 插件界面

`routine.screen` 允许插件自己编排地图侧栏、数据绑定和交互，见 [界面 SDK](screen.md)。声明 screen 时它接管 ui.header 和 ui.details 的排版。地图顺序和箭头仍由 ui 提供。

空闲时路线工作区读取 APAP 当前地图，手动切图会同步保存。若插件不支持当前地图，界面显示插件排序中的第一张可用地图，打开页面不会修改全局选择。任务执行时跟随实际入口，结束后继续使用用户选择的地图。

可选的 routine.ui 由插件提供，四个字段一起声明。mapOrder 指定地图标签顺序，未列出的可用地图追加到末尾。header 对 maps、tabs、controls 三组组件排序。details 按顺序展示 identity、coordinates、segment 中的一项或多项。arrows 取 current 或 off。各数组内不可重复。示例见 chest-direct/plugin.json。宿主提供组件实现，保留权限、确认、停止和错误提示。旧包未声明 ui 时使用默认布局。

## 给编程 Agent

```sh
python community_pack.py api route.routine
python community_pack.py init my-route --template chest-direct --id local.my-route --title "My Route" --author Local
python community_pack.py decide my-route attack --args '{"offCenter":false,"skillReady":true}'
python community_pack.py decide my-route lost --args '{"quiet":true,"prompt":true,"expired":true}'
python community_pack.py check my-route
python community_pack.py pack my-route --out my-route.zip
```

修改 my-route/plugin.json 中的 routine 时以 api 输出为准。用同一插件 ID 更新可沿用本地记录。换 ID 会隔离记录。更新后须重新导入并确认切换。诊断时用 inspect 读取包内规则。

## 规则求值

events 每个事件由 1 至 12 条有序规则组成。条件和动作之间用冒号，多个条件用 + 表示同时满足，! 表示取反。最后一条必须无条件，不能写重复行或重复条件。没有提供的事实视为假。比如 `["offCenter:turn","skillReady:skill","attack"]` 会优先转向，其次释放技能，最后普通攻击。decide 只返回匹配的候选动作。宿主每次根据新观测执行首个可用动作，动作冷却、距离、目标、地形、超时和停止约束仍生效。没有脚本、按键名、文件路径和网络调用。

| 事件 | 可判断条件 | 可选动作 |
|---|---|---|
| order | 无 | nearest 就近，catalog 目录顺序 |
| travel | near 距离代价合适，sameArea 共用传送点 | link 连飞，teleport 独立出发 |
| blocked | connected 连飞中，launch 起飞失败，retried 已尝试恢复 | reposition 就地换位，rescue 本点救援一次，review 复查，stop 停止 |
| hover | front 正面，last 扇形结束，probed 试按过，mountedOnly 禁下骑，other 有其他交互，shifted 换位，persistent 提示持续，misaligned 朝向未确认，box 当前帧检测到相符宝箱 | orient 转身，probe 试按，scan 转向，descend 骑乘下降，land 尝试安全下坐骑，finish 结束搜索，review 复查 |
| ground | front，last，probed，stepped 已换位，other | probe，scan，step 安全换位，finish 结束搜索 |
| enemy | mimic 识别到宝箱怪，newBar 新血条，blind 试按触发 | fight 战斗，ignore 忽略该信号，review 复查 |
| attack | offCenter 偏离中心且可转向，skillReady 可尝试 E，ultimateReady 可尝试 R | turn，ultimate，skill，attack |
| lost | quiet 脱战并重新定位，prompt 可交互，combat 战斗中，attacked 已攻击，expired 等待期结束 | pickup 交互，search 转向查找，wait 等待，review 复查 |
| after | confirmed 奖励确认，battle 发生战斗，empty 未发现，review 需复查 | continue 允许续飞，clearLaunch 复核起飞位置再续飞，teleport 重新出发 |
| journal | detected 有交互证据，battle，empty | unconfirmed 领取未确认，empty 未发现，review 复查 |

priority 可写最多 100 个目标完整 ID，按顺序优先访问选中的匹配项，剩余项按 order 排序。不能借此新增地图坐标。洞穴、步行链和不能直接起飞的地点保留宿主安全约束。确认奖励始终优先于 journal，规则不能伪造领取。传送起点失败时会停止，连续救援同一故障起点也会停止。

limits 的 linkExtraM 是相对传送允许多飞的米数，heightWeight 是高差代价百分比，hoverCm 是接近时离地目标厘米数。probeMs、rewardMs、lostMs、battleMs、skillMs 分别表示试按观察、奖励等待、丢失目标等待、战斗时限、技能间隔。maxPress 和 maxMoves 限制交互与接近次数。取值范围由 api route.routine 给出。

controls 决定地图快捷按钮的显示和顺序，可选 all、clear、continue、retry。retry 指定补拿集合，可选 unopened、review、empty。历史按地图、配置和北京时间 04:00 游戏日保存。只有确认领取才排除。页面组件、定位、飞控、奖励识别和实际输入由宿主提供。

## 接入与日志

仅手动确认，不注册工作流或后台任务。输入为已启用包、地图和玩家选点，输出为本轮进度、确认数和跳过数。运行日志沿用 dailyChests 分类，按 direct id 和包版本核对。旧版内置每日宝箱不读取这些规则。离线试算无法验证识别、实际碰撞或战斗结果。
