# APAP NEXT 社区插件开发

这是给插件作者和编程 Agent 的离线开发包。创建、查询、试算、校验和打包只需 Python 3.10+ 标准库。可选的截图检测和内置线路查询还需本机兼容的 APAP NEXT 客户端。在解压目录运行下列命令。源码仓库内使用时，脚本位于 `deployment/route-hub/community_pack.py`，样例和协议位于 `docs/workshop-plugin/`。

## 给 AI 的最短流程

SDK 解压后，面板控件和图层示例见 `workshop-plugin/dashboard.md`，工作流授权、磨坊配方编号和孵蛋消耗见 `workshop-plugin/plans.md`。源码仓库中两份指南与本文同目录。生成家园计划前先查配方表，在确认说明中写清每槽数量、品质偏好、用卡和回访可能带来的追加消耗。不要猜测原料用量。

1. 把需求拆成显示、保存、手动检查、执行四类。查 `api.json` 或 `python community_pack.py api 接口名`，按返回的样例和 Schema 选模板。先列出不支持的部分和每项权限的用途。禁止猜字段、加脚本、改宿主、读个人档案或代用户授权。
2. 用 `init` 新建目录，只编辑 `manifest.json` 和 `plugin.json`。普通计算与手动动作沿用 V1。需要以下增量才用 `plugin.json` 的 `schemaVersion: 2`，清单格式不变。权限取面板、动作和计划的精确并集。
3. 运行 `inspect`、`check`、`preview`。有纯计算入口时用 `call` 复算，按 `error` 和 `field` 修正。打包后再查 ZIP。交付两份源文件、预览、ZIP、摘要、最低宿主、权限和实测清单。标清哪些只做了离线验证，未经委托不投稿。

| V2 阶段 | 从哪里开始 | 不可越过的边界 |
|---|---|---|
| 1 面板与图层 | `api view.dashboard`，模板 `dashboard-map` | 控件和图层内联。需 `state.write`，图鉴加 `codex.read`，有图层加 `map.layer`。手动保存并应用，只显示匹配底图的图层，无自动导航 |
| 2 加入工作流 | `api plans`，模板 `material-run` | 1–8 个固定选项，需 `workflow.add` 和各任务同名权限。仅内置普通巡航、日常、邮件和下列家园模块。逐项预览确认后加入，另行启动。不能把动作、计算结果或面板值绑定到任务 |
| 3 回访与数据更新 | `home-assistant`、`dashboard-map` | `task.home` 仅磨坊或孵蛋，禁止种子消费。`revisit:true` 加 `home.revisit`，间隔由宿主决定。图层数据只能由用户手动从已下载的同来源、同包 ID、其他版本图层包切换，可切回。无网络更新接口 |

`plans` 可单独使用或与 `actions`、`view` 并列。每次授权限定一个只读任务，重复用工作流组循环。授权不能导入导出，停用或切版后需重新确认。查结果看工作流日志。以下手动动作仍逐次确认任务，`task.result` 只读对应手动请求的回执。

以下命令使用 PowerShell 7。Windows 的 Python 启动器也可以用 `py -3.13`。

```powershell
python community_pack.py api
python community_pack.py api branch
python community_pack.py init my-plan --template material-plan --id studio.material --title "材料计划" --author "示例作者" --json
python community_pack.py inspect my-plan
python community_pack.py call my-plan plan --args '{"double":true}'
python community_pack.py check my-plan --json
python community_pack.py preview my-plan --json
python community_pack.py pack my-plan --out my-plan.zip --json
python community_pack.py check my-plan.zip --json
```

默认材料样例开启双倍后应返回 `{"status":"success","values":{"missing":93,"runs":6,"minutes":18}}`。参数允许省略，自动填充默认值。多余字段、错误类型、越界值均会报错。输出目标必须尚不存在。

独立 SDK 的 `preview --json` 输出完整声明。源码仓库装好 web 依赖后可从仓库根目录运行 `python deployment/route-hub/community_pack.py preview docs/workshop-plugin/dashboard-map --out dashboard.html`。HTML 仅供本地核对，不能验证游戏画面、地图匹配、工作流执行或回访。

## 接口速查

| 需求 | 查询名 | 模板 |
| --- | --- | --- |
| 算术、比较、分支与输出 | `expression`、`branch`、`finish` | `material-plan` |
| 等待单页 | `scene.wait` | `world-ready` |
| 同时检测多页并分别跳转 | `scene.select` | `scene-guide` |
| 在大世界同帧判断一个或多个条件 | `scene.match` | `world-signals` |
| 从小地图读取坐标、判断距目标是否在指定半径内 | `nav.locate` | `map-check` |
| 提请玩家确认一轮普通巡航 | `task.patrol` | `patrol-request` |
| 从当前位置前往指定地面坐标 | `nav.goto` | `goto-check` |
| 读取本插件上次启动的任务并分支 | `task.result` | `goto-check`、`patrol-followup` |
| 请求领取日常奖励或邮件附件，按耗时判断 | `task.daily`、`task.mail`、`task.result`、`expression` | `reward-check` |
| 本地图鉴筛选与关注 | `view.codex` | `codex-list` |
| 独立多槽草稿 | `view.draft` | `home-drafts` |

查看完整调用上下文用 `python community_pack.py preview workshop-plugin/scene-guide --json`。各接口片段所引用的参数和目标节点必须在同一入口定义。完整协议见 `workshop-plugin/plugin.schema.json` 与 `workshop-plugin/manifest.schema.json`。

也可以直接从作者的 Python 进程调用工具。

```python
from community_pack import api, load, describe, call

schema = api("scene.select")["schema"]
meta, program, zip_bytes = load("workshop-plugin/material-plan")
print(describe(program)["plan"]["defaults"])
print(call(program, "plan", {"double": True}))
```

## 判断画面条件

```powershell
python community_pack.py api scene.match
python community_pack.py init my-check --template world-signals --id studio.check --title "战斗观察" --author "示例作者" --json
python community_pack.py inspect my-check
python community_pack.py probe .\game.png --host "D:\APAP-NEXT"
```

模板的 `battle` 入口区分命中、未命中、未确认。优先看 `status` 和 `values.confirmed`，仅在确认后读取 `values.combat`。`onFoot` 入口示范同时检查多项并等待条件成立。复制节点时在同一入口定义所有目标。

```json
{
  "op": "scene.match", "where": { "combat": true },
  "timeoutMs": 3000, "stableFrames": 2, "attempts": 2,
  "onMatch": "seen", "onMismatch": "absent", "onTimeout": "unknown"
}
```

- `where` 至少填一项，值只能是布尔常量。可选 `combat` 战斗迹象、`bossBar` 首领血条、`skillHud` 步行技能栏、`mounted` 骑乘、`flying` 飞行、`interact` 交互提示词或拾取行图标。首领血条计入战斗迹象，飞行计入骑乘，骑乘排除步行技能栏。互相矛盾的条件会被拒绝。
- V2 可写 `"where":{"enemyBar":true}`，要求出现敌方血条。它计入 `combat`，与 `combat:false` 互斥。禁止 `enemyBar:false`。未见血条时中断连续计数并继续等待，即便设置了 `onMismatch` 也不会走该分支。单图 `probe` 仍只返回原有六项。
- 只有无遮挡且有小地图的大世界画面参与判断。同一帧所有指定项相符才算命中。连续命中走 `onMatch`，连续不符走 `onMismatch`。省略 `onMismatch` 时继续等到命中或超时。过场、遮挡、页面切换都会中断连续计数。所有尝试耗尽走 `onTimeout`。未识别到某项仅代表缺少该画面迹象，不能据此确认击杀、脱战或交互成功。
- `probe` 使用作者指定的可信客户端目录和一张完整游戏客户区截图（PNG、JPEG、BMP），返回 `page` 和六个布尔信号。未确认大世界时两者均为 `null`。Python 调用为 `community_pack.probe(image, host)`。检测使用自带的简体中文资源，不打开工作台、连接游戏或读取存档。单图只用于核对信号，不能替代连续帧或实际运行验证。旧客户端缺少配套协议时返回 `community.hostRequired`。

## 定位和请求巡航

```powershell
python community_pack.py api nav.locate
python community_pack.py api task.patrol
python community_pack.py routes --host "D:\APAP-NEXT"
python community_pack.py init my-trip --template patrol-request --id studio.trip --title "起点检查" --author "示例作者" --json
python community_pack.py inspect my-trip
```

用 `routes` 或 Python 的 `routes(host)["routes"]` 查询此客户端随包提供的普通巡航线路。返回 `mapId`、`mapVersion`、`routeId`、`name`、`start.x/y`、`points`、`flight`、`teleport`。不打开工作台、读取玩家资料或启动任务。选择目标时使用返回的线路 ID，文件名和线路文件内的原始 ID 均不可替代它。个人副本可能覆盖内置线路，运行时以玩家当前线路库为准。

下面的 Python 片段按所选线路修改刚创建的模板。可以按需要删掉 `request` 入口，仅保留定位后请求巡航的路径。

```python
import json
from pathlib import Path
from community_pack import routes

catalog = routes(r"D:\APAP-NEXT")["routes"]
line = next(r for r in catalog if r["routeId"] == "builtin-23c77363242e")
file = Path("my-trip/plugin.json")
p = json.loads(file.read_bytes())
for action in p["actions"].values():
    nodes = action["nodes"]
    nodes["offer"].update(mapId=line["mapId"], routeId=line["routeId"])
    if "check" in nodes:
        nodes["check"].update(mapId=line["mapId"], mapVersion=line["mapVersion"],
                              target={**line["start"], "radiusM": 25})
file.write_text(json.dumps(p, ensure_ascii=False, indent=2), encoding="utf-8")
```

- 只需要位置时，从 `map-check` 的 `locate` 入口开始，权限为 `nav.read`。在大世界用指定底图独立匹配两帧小地图。成功走 `onMatch`，宿主的 `observations[].location` 提供 `mapId`、`mapVersion`、`x`、`y` 和可空的 `distanceM`。坐标用线路单位，原点在左上，距离用场景米。V2 表达式可直接引用线路坐标，例如 `{"ref":"find","field":"x","fallback":-1}`。
- 判断范围时传 `target: {"x":961.49213404,"y":557.65174876,"radiusM":25}`。三项均支持数字常量或有界整数参数引用。x/y 在 0 至 32768 之间且必须在实际底图内，半径 1 至 5000 米。两帧都在半径内（含边界）走 `onMatch`，两帧都在外面走可选的 `onMismatch`。省略后者会继续等。只查位置时不能写 `onMismatch`。连续确认固定两帧，不传 `stableFrames`。超时与重试沿用画面节点预算。
- 未能确认、战斗、遮挡、其他页面或错图时继续等待，全部尝试耗尽走 `onTimeout`，本次记录的 `location`、`matched` 为 null。缺底图、版本不符和目标越界分别报 `atlas.required`、`route.version`、`community.range`。检查 `near` 入口时，只有 `values.located` 为真才能使用 `values.inside`。
- `task.patrol` 是终点，字段只有 `op`、`mapId` 和固定的 `routeId`。包含此节点的入口需声明空的 `outputs: {}`，插件增加单独的 `task.patrol` 权限。直接请求线路不需要 `nav.read`，模板的另一入口会定位，整包需要两项权限。手动核对得到 `confirmation`，玩家再次确认后才会启动内置巡航。这不代表到达或任务成功。没有完成回调，不能指定循环、任务队列、脚本、按键或工作流。定位检查是发出请求时的观察，确认前玩家仍可移动。
- 离线 `call` 执行到任一宿主节点时返回 `community.hostRequired` 和节点路径。`inspect` 列出只读画面需求 `requiresScene`、候选巡航 `patrols`、地面目标 `destinations` 和结果来源 `results`。直接请求移动可能没有只读画面步骤。完成后执行 `python community_pack.py pack my-trip --out my-trip.zip --json`，再用 `check` 复核 ZIP。

## 指定目标和按结果分支

```powershell
python community_pack.py api nav.goto
python community_pack.py api task.result
python community_pack.py init my-trip-steps --template patrol-followup --id studio.steps --title "到达后检查" --author "示例作者" --json
python community_pack.py inspect my-trip-steps
python community_pack.py pack my-trip-steps --out my-trip-steps.zip --json
python community_pack.py check my-trip-steps.zip --json
```

一份插件内可以组合多次手动调用。`patrol-followup` 先用 `approach` 请求前往起点。任务结束后，玩家运行 `follow`。只有 300 秒内确认到达，才用 `nav.locate` 重新检查两帧位置。此时仍在起点 25 米内，才出现另一个巡航确认按钮。最后用 `review` 读该次巡航。更换线路时同步修改 `approach.move`、`follow.near` 的地图、版本和目标，以及 `follow.offer` 的地图和线路 ID。目标是否能从当前位置步行抵达需实测。

```json
{
  "op": "nav.goto", "mapId": "sprout-valley", "mapVersion": "1",
  "target": { "x": 961.49213404, "y": 557.65174876, "radiusM": 5 }
}
```

- 权限为 `nav.goto`，入口需 `"outputs": {}`。三项数值的写法同 `nav.locate`，到达半径为 1 至 60 场景米。宿主按底图换算，若超出地面停留点允许的 0.5 至 60 线路单位会拒绝。只生成一个临时地面停留点，不向玩家线路库写文件。不能指定传送、飞行、切人、交互或自动重试。点击确认后内置巡航才接管，可能打开地图定位。
- 接口返回 `confirmation` 时这次入口已经结束。没有后台续跑。查看结果需要 `task.read`，该权限只允许按当前包的入口和节点查询，不接受任意任务编号。只查历史状态不会读取画面。

```json
{
  "op": "task.result", "action": "approach", "node": "move", "maxAgeSec": 300,
  "routes": { "done": "near", "partial": "skip", "unavailable": "skip", "failed": "skip", "stopped": "skip", "missing": "skip" }
}
```

- `action` 和 `node` 指向同包的 `nav.goto`、`task.patrol`、`task.daily` 或 `task.mail`。六个分支都要填写，值是当前入口的节点名，可以共用目标。只有 `done` 表示完成。`partial` 表示部分完成，`unavailable` 表示无法完成，`failed` 表示失败，`stopped` 表示执行中停止。不要根据历史到达结果推断当前位置。
- 查询入口必须包含来源入口的全部同名同类型参数，查询时这些参数的值也须一致。可增加查询专用参数。示例 `goto-check` 里，玩家改过 `go` 的坐标或半径后，`review` 也要填同样的值。
- 每个来源节点只保留本次客户端会话中最近一次实际启动的结果。按安装来源、包标识、版本、摘要、入口、节点、参数和任务类别匹配，导航和巡航还会核对底图和线路内容。待确认不会覆盖历史结果。过期、重启、停用、切换版本、没有可用执行记录或匹配失败走 `missing`。不会向前查找更早的记录。`maxAgeSec` 是任务结束后有效秒数，范围 1 至 3600，省略取 3600。
- 运行记录的 `observations[]` 含查询节点 `node`、来源 `action` 和 `sourceNode`。`task` 缺记录时为 `null`，否则提供最后一次尝试的 `status`、`attemptId`、`durationMs`、`retry`（从 0 开始）以及可空的 `count`、`total`、`skipped`。进度计数含跳过点，空值表示未提供。节点按状态跳转，可在各分支用 `finish.values` 返回布尔值或整数。使用 `ref` 可把查询节点的字段用于后续计算。

## 跨节点取值与领奖

```powershell
python community_pack.py api expression
python community_pack.py api task.daily
python community_pack.py init my-rewards --template reward-check --id studio.rewards --title "领奖核对" --author "示例作者" --json
python community_pack.py inspect my-rewards
```

在 `branch.condition` 或 `finish.values` 内用 `ref` 指向同一入口的观察或查询节点。所有到达该表达式的路径都必须先经过它。引用按节点名解析，与 JSON 的书写顺序无关。跨入口读任务要先用 `task.result`。下面把查询节点 `last` 的最后一次尝试耗时与整数参数 `limit` 比较。

```json
{
  "op": "branch",
  "condition": {
    "fn": "gte",
    "left": { "ref": "last", "field": "durationSec", "fallback": -1 },
    "right": { "param": "limit" }
  },
  "onTrue": "slow",
  "onFalse": "normal"
}
```

| 来源 | 字段 | 规则 |
|---|---|---|
| 所有观察和查询 | `available` | 布尔值。已取得观察或任务记录，未必匹配或完成 |
| 画面观察和定位 | `attempt` | 1 到实际尝试上限，超时也返回最后一次序号 |
| `scene.match` 和指定目标的 `nav.locate` | `matched` | 仅确认匹配时为真。先看 available 区分超时和不符合 |
| 指定目标的 `nav.locate` | `distanceM` | 到目标的场景米，向上取整 |
| V2 的 `nav.locate`，目标可选 | `x`、`y` | 线路坐标，四舍五入到整数，缺值取 `fallback` |
| `task.result` | `durationSec`、`retry`、`count`、`total` | 用时向上取整到秒、重试次数、进度和总数。进度可能包含跳过点 |
| 导航或巡航的查询 | `skipped` | 跳过点数 |
| 领奖的查询 | `received`、`nothingToClaim` | 分别表示确认领取和确认没有可领项。均为假表示缺少证据 |

除 `attempt` 外，每个整数引用都要提供 32 位整数 `fallback`，例如 -1。缺记录、没有提供该字段或数值超出有效范围时返回它。零值会保留。布尔值和 `attempt` 禁止填写 fallback。算术校验按非负 32 位整数和 fallback 的并集取上下界，重试次数按 0 至 5。先用 `min` 限制上界可避免加法溢出。可机读字段见 `api.json` 的 `referenceFields` 和 `requiresFallback`。

`{"op":"task.daily"}` 和 `{"op":"task.mail"}` 分别申请同名权限，只能作为终点，入口 `outputs` 必须为空。每次单独确认一个类别，调用内置领取任务一轮，不接受额外参数、指定邮件或循环。请求 60 秒后失效。运行后在工具页查看进度。重新打开本插件并手动运行对应的结果入口，查询需 `task.read`。原始 `task.received` 为 true、false 或 null。已确认领取后若未能返回大世界，仍可能部分完成。`done` 也可能只是确认没有待领取项。未确认时不要自动重领。

## 约定

- `api`、`inspect`、`call`、`probe`、`routes` 默认向标准输出写一份 UTF-8 JSON。其他命令带 `--json` 可获得同样格式。成功退出码为 0，校验失败退出码为 2。常见错误有 `community.schema` 结构不合法、`community.range` 数值越界、`community.graph` 节点或时间预算错误、`community.permission` 权限不匹配、`community.probe` 客户端离线查询失败。
- `actions` 最多八个入口，均为 `sources: ["manual"]`。每个入口最多 32 个参数、16 个输出、128 个节点。布尔和 32 位整数按类型传递。按完整参数范围验证计算。路径必须无环且所有节点可达。单入口简写由工具识别为 `main`。
- 画面权限为 `scene.read`。`scene.wait` 和 `scene.select` 支持大世界 `ap.world`、菜单 `ap.menu`、世界地图 `ap.map`、区域地图 `ap.region`。`plugin.json` 的 `schemaVersion` 为 2 时还支持邮件 `ap.mail`、日常 `ap.daily` 和开始旅程页 `ap.title`，最多可同时选择 7 页。单次等待 1000 至 10000 毫秒，连续确认帧数和尝试次数均为 1 至 3，最长路径含重试最多 30 秒。真实检查须由玩家在桌面端启动。离线 `call` 到达观察、查询或任务节点时返回 `community.hostRequired`，不会伪造识别结果。没有开放游戏输入、任意 OCR、网络或外部脚本接口。
- `presets: true` 需要 `state.write`，每个入口可保存八套参数。面板和动作可以并存，数据各自独立。保存面板不会启动动作。
- 安装包只交付两个 JSON。工具按实际字节重算成员摘要。标识与版本一经分发，内容变更需提升版本。示例前缀 `example.` 和最低版本 `0.0.0` 仅供本地。公开投稿前填写实际最低兼容版本并运行 `check 文件.zip --public --json`。

界面布局与绑定见 workshop-plugin/screen.md。普通插件使用 view.tabs[].screen，宝箱路线使用 routine.screen。接近状态、纠偏与补降见 workshop-plugin/route-routine.md。用 `python community_pack.py api route.routine` 查询接口，用 `decide` 离线试算。
