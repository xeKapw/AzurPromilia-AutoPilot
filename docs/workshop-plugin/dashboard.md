# V2 面板与地图图层

在每个标签页加入可选的 screen 可排版现有控件，见 [界面 SDK](screen.md)。

沿用原有 `manifest.json`。在 `plugin.json` 设置 `schemaVersion: 2` 和 `view.source: "dashboard"`。面板可单独使用，也可与手动 `actions` 共存。所有数据内联，包内只放这两个 JSON 文件。

## 让 AI 离线制作清单

在支持 V2 的 SDK 解压目录运行前两条命令，把接口输出和下面的提示交给 AI，修改后运行第三条。源码仓库中将 `community_pack.py` 换成 `deployment/route-hub/community_pack.py`。只需 Python，无需启动游戏。

```sh
python community_pack.py api view.dashboard
python community_pack.py init my-plan --template dashboard-map --id studio.plan --title "采集计划" --author "示例作者"
python community_pack.py check my-plan --json
```

> 只改 my-plan/plugin.json。按本地 Schema 做一页“采集”，放一个可勾选的“出发前”清单，选项为“整理背包”和“确认线路”。移除示例图层、图鉴和多余权限。不要生成脚本、动作或虚构坐标。运行 check，报告结果。

预期的完整 `plugin.json` 如下。

```json
{
  "schemaVersion": 2,
  "capabilities": ["state.write"],
  "view": {
    "source": "dashboard",
    "tabs": [{"label": "采集", "blocks": [
      {"key": "prep", "label": "出发前", "kind": "checklist", "choices": ["整理背包", "确认线路"]}
    ]}],
    "layers": []
  }
}
```

## 选块与保存

每个面板有 1–8 页，每页含 `label` 和 1–16 个 `blocks`。每块必填 `key`、`label`、`kind`，只加下表列出的字段。块键跨页唯一，图层 ID 在图层中唯一，均匹配 `^[a-z][a-z0-9_]{0,31}$`。标签、选项、列名和单元格为非空白文本，最多 80 字，禁止控制字符和双向控制符。

| kind | 额外字段与限制 |
|---|---|
| toggle | `initial` 为布尔值 |
| number | `min`、`initial`、`max` 为 0–1000000 的整数，按此顺序非递减 |
| select | `choices` 为 1–32 个不同选项，`initial` 为从 0 开始的有效索引 |
| text | `initial` 沿用标签限制，允许空字符串 |
| checklist、queue | `choices` 为 1–128 个不同选项。清单初始全未选，队列初始按原序排列 |
| table | `columns` 为 1–8 个不同列名，`rows` 为 1–512 行，每行是与列数等长的数组 |
| note | `text` 沿用标签限制，上限放宽到 500 字 |
| codex、map | 无额外字段，分别保存关注的图鉴 ID 和勾选的图层 ID |

面板必需 `state.write`，有图鉴块加 `codex.read`。只在用户明确保存时写入本地状态，保存时复核版本。表格和说明只读。不要在包内填写 `state`。

## 图层与显示限制

参照 [dashboard-map](dashboard-map/plugin.json)。`layers` 必填，最多 64 层。空数组时省去地图块和 `map.layer`，有图层时全包恰好一个地图块，并声明 `map.layer`。

每层必填 `id`、`label`、`mapId`（`sprout-valley` 或 `felis`）、`mapVersion`（底图版本标签）、`color`（`#RRGGBB`）、`kind`、`points`。点用线路坐标 `[x,y]`，两轴均为 0–32768 的有限数。`pins`、`line`、`area` 分别至少 1、2、3 点，全部图层合计最多 4096 点。分支和断点拆层。

勾选后点击「保存并应用图层」，另行开启强化小地图。底图 ID、版本和边界匹配时才显示，内置任务优先。图层不会启动导航。示例点仅演示格式。离线用 [Schema](plugin.schema.json) 检查结构，再用 `check` 复核键和 ID 唯一性、点数总和、数值关系及权限。离线校验无法确认实际底图与点位。

## V2 手动动作增量

- `scene.wait.page` 和 `scene.select.routes` 的页面键增加 `ap.mail`、`ap.daily`、`ap.title`。
- `scene.match.where` 可写 `"enemyBar": true`，不接受 `false`，也不能与 `"combat": false` 同用。
- 用 `{"ref":"loc","field":"x","fallback":-1}` 读取先前 `nav.locate` 节点 `loc` 的线路坐标，另一轴用 `y`。坐标四舍五入，缺失时返回必填的整数 `fallback`。两轴均无需 `target`，`distanceM` 仍需 `target`，按场景米向上取整。
