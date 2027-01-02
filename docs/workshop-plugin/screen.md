# 插件界面 SDK

插件作者在 plugin.json 里写 screen。客户端在打开已启用的插件时渲染，切换同一 ID 的新包并重新打开页面即可生效。普通 V2 面板使用 view.tabs 内各页的 screen，路线使用 routine.screen。省略时继续使用旧版布局。

## 普通插件

下面是一份完整的 plugin.json。用 `python community_pack.py init my-panel --template dashboard-map --id local.my-panel --title "我的面板" --author Local` 建目录，替换其中的 plugin.json，然后运行 `python community_pack.py check my-panel` 和 `python community_pack.py pack my-panel --out my-panel.zip`。保存和应用沿用该面板的能力授权。

```json
{
  "schemaVersion": 2,
  "capabilities": ["state.write"],
  "view": {
    "source": "dashboard",
    "layers": [],
    "tabs": [{
      "label": "目标",
      "blocks": [
        {"key":"goal","kind":"number","label":"每日目标","min":1,"max":50,"initial":10},
        {"key":"period","kind":"select","label":"时段","choices":["白天","夜间"],"initial":0}
      ],
      "screen": [
        {"layout":"split","when":"always","items":["strong:当前计划","badge:{period} · {goal} 个"]},
        {"layout":"grid","when":"always","items":["field:goal","field:period"]}
      ]
    }]
  }
}
```

`field:键名` 放置该页已声明的控件。每个控件都要出现一次。文本里的 `{键名}` 取该控件的当前值。选择框显示所选文字，列表和图层显示数量，表格显示行数。控件可以使用数字、开关、输入框、选择框、清单、队列、图鉴、表格、说明和地图图层，详见 dashboard.md。普通面板仅使用 always。保存草稿不会改变游戏行为。

## 路线插件

用 `python community_pack.py init my-route --template chest-direct --id local.my-route --title "我的路线" --author Local` 创建可独立修改的本地插件。下面是可直接替换 routine.screen 的侧栏。选点、地图切换、定位和记录页复用客户端的控件及当前任务数据。

```json
[
  {"layout":"split","when":"always","items":["title:{title}","badge:今日领取 {taken}"]},
  {"layout":"row","when":"always","items":["maps"]},
  {"layout":"tabs","when":"always","items":["button:plan:选择点位","button:history:查看记录"]},
  {"layout":"split","when":"selecting","items":["selectAll","button:continue:继续未尝试","button:retry:补拿 {retry}"]},
  {"layout":"card","when":"focus","items":["strong:#{number} · {id}","muted:{kind}","button:locate:定位"]},
  {"layout":"row","when":"plan","items":["summary"]},
  {"layout":"list","when":"plan","items":["points"]},
  {"layout":"list","when":"history","items":["history"]}
]
```

| 字段 | 可用值 |
|---|---|
| layout | row 横排，split 两端对齐，stack 竖排，card 卡片，grid 两列。路线还可用 tabs 标签按钮和 list 滚动列表 |
| when | always 常驻，plan 计划页，selecting 选点中，focus 计划页有焦点，preview 核对中，running 执行中，history 记录页 |
| 文本 | title、strong、text、muted、badge 后接冒号及文本。支持花括号数据绑定 |
| 组件 | maps、tabs、controls、selectAll、summary、identity、coordinates、segment |
| 按钮 | button 后依次填写命令与文字，用冒号分隔。命令有 all、clear、continue、retry、plan、history、locate |
| 列表 | points 用于 plan，history 用于 history。各自独占一个 list 行，每种最多一次 |
| 页面数据 | title、map、taken、total、selected、remaining、segments、attempts、progress、retry |
| 焦点数据 | number、id、x、y、z、kind、segment、status |

每页 1 至 24 行，每行 1 至 8 项，每项最多 80 个字符。文字按纯文本显示，不执行 HTML、JS 或外部请求。客户端独立展示确认、停止、权限和错误提示。UI 可以选点、切页和定位，不提供绕过玩家确认的开跑按钮。确认时客户端从已启用的包重新读取任务参数，校验所选点和游戏日。流程及参数见 route-routine.md。

## 验收

- 用 `api view.dashboard` 和 `api route.routine` 查询 JSON Schema。用 `check` 校验目录，打包后再用 `inspect` 核对 ZIP 内容和版本。
- 在源码仓库内可用 `preview my-panel --out panel.html` 检查普通面板布局。实际路线地图依赖客户端地图与本地记录，需在 APAP 里打开已启用的插件检查。
- 检查切图、全选与取消、切换列表、核对请求和停止。变更界面与规则应提升插件版本并保持 ID。宿主扩展新识别信号、组件类型或底层动作时需要更新客户端。
