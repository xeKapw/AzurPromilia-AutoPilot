"""Pure protocol checks shared with Algorithms. Does not import the service or access a database."""
import copy
import io
import json
from pathlib import Path
import zipfile
from community_pack import OPS, PAGES, TEMPLATES, WORLD_SIGNALS, api, build, call, describe, digest, parse, read_plugin, sdk, validate

DOC = Path(__file__).resolve().parents[2] / "docs" / "workshop-plugin"


def reject(call, key):
    try:
        call()
    except ValueError as exc:
        assert str(exc).startswith(key), (key, exc)
    else:
        raise AssertionError(key)


def check_plans(meta):
    _, material, _ = read_plugin(build(DOC / "material-run"), False)
    _, home, _ = read_plugin(build(DOC / "home-assistant"), False)
    interface = api("plans")
    assert interface["capabilities"] == ["workflow.add"] and interface["example"] == material["plans"]
    assert interface["requiresConfirmation"] and not interface["startsImmediately"]
    assert set(interface["schema"]["$defs"]["plan"]["required"]) == {"id", "label", "op"}
    buf = io.BytesIO()
    sdk(buf)
    with zipfile.ZipFile(buf) as bundle:
        assert "community_api.py" in bundle.namelist()
        assert "workshop-plugin/screen.md" in bundle.namelist()
        guide = bundle.read("AGENTS.md").decode("utf-8")
        for name in ("dashboard.md", "plans.md"):
            path = f"workshop-plugin/{name}"
            assert path in guide and bundle.read(path) == (DOC / name).read_bytes()
        plans_doc = bundle.read("workshop-plugin/plans.md").decode("utf-8").splitlines()
        labels = json.loads((DOC.parents[1] / "web/src/zh-CN.json").read_bytes())
        for recipe in range(7):
            assert f"| {recipe} | {labels[f'recipe.{recipe}']} |" in plans_doc
        assert parse(bundle.read("api.json"))["interfaces"]["plans"] == api()["interfaces"]["plans"]
        for name in interface["templates"]:
            assert bundle.read(f"workshop-plugin/{name}/plugin.json") == (DOC / name / "plugin.json").read_bytes()
    assert call(material, "estimate", {})["values"]["runs"] == 12
    assert not describe(home)
    reject(lambda: call(home, "hatch", {}), "community.schema")
    patrol, daily, mail = material["plans"]
    mill, hatch = home["plans"]
    caps = ["workflow.add", "task.daily", "task.mail", "task.patrol", "task.home", "home.revisit"]
    plans = [patrol, daily, mail, mill, hatch]
    program = dict(schemaVersion=2, capabilities=caps, plans=plans)
    validate(meta, program)
    validate(meta, dict(program, plans=plans + [dict(daily, id=f"d{i}") for i in range(3)]))
    validate(meta, dict(material, view=home["view"], plans=plans, capabilities=caps + ["state.write"]))
    reject(lambda: validate(meta, dict(program, schemaVersion=1)), "community.schema")
    for cap in caps:
        reject(lambda: validate(meta, dict(program, capabilities=[c for c in caps if c != cap])), "community.permission")
    for invalid in ([], {}, plans * 2, plans + [daily]):
        reject(lambda: validate(meta, dict(program, plans=invalid)), "community.schema")
    for original, fields in (
        (daily, dict(id="Bad", label=" ", op="nav.goto", grant="x", sources=["manual"], rounds=2)),
        (patrol, dict(routeId="custom", mapId="unknown")),
        (hatch, dict(revisit=1, recipe=0, quantity=1, module="farm", interval=5)),
        (mill, dict(seed=True, recipe=False, quantity=0)),
    ):
        for field, value in fields.items():
            updated = [dict(p, **{field: value}) if p is original else p for p in plans]
            reason = "range" if original is mill and field in ("recipe", "quantity") else "schema"
            reject(lambda: validate(meta, dict(program, plans=updated)), "community." + reason)
    for field in ("module", "recipe", "quantity", "revisit"):
        missing = {k: v for k, v in mill.items() if k != field}
        reject(lambda: validate(meta, dict(program, plans=[missing])), "community.schema")
    for recipe, quantity in ((0, 1), (6, 99), (7, 1), (0, 100)):
        single = dict(program, capabilities=["workflow.add", "task.home"],
                      plans=[dict(mill, recipe=recipe, quantity=quantity)])
        if recipe > 6 or quantity > 99:
            reject(lambda: validate(meta, single), "community.range")
        else:
            validate(meta, single)
            reject(lambda: validate(meta, dict(single, capabilities=single["capabilities"] + ["home.revisit"])),
                   "community.permission")


def main():
    for name in TEMPLATES:
        raw = build(DOC / name)
        assert raw == build(DOC / name)
        meta, p, _ = read_plugin(raw, False)
        reject(lambda: read_plugin(raw), "community.localOnly")
        assert meta["files"]["plugin.json"] == digest((DOC / name / "plugin.json").read_bytes())
    meta, p, _ = read_plugin(build(DOC / "world-ready"), False)
    check_plans(meta)
    cases = json.loads((DOC / "cases.json").read_text("utf8"))
    _, plan, _ = read_plugin(build(DOC / "material-plan"), False)
    more = json.loads((DOC / "action-cases.json").read_text("utf8"))
    _, guide, _ = read_plugin(build(DOC / "scene-guide"), False)
    scenes = json.loads((DOC / "scene-cases.json").read_text("utf8"))
    _, signals, _ = read_plugin(build(DOC / "world-signals"), False)
    conditions = parse((DOC / "signal-cases.json").read_bytes())
    _, nav, _ = read_plugin(build(DOC / "map-check"), False)
    _, patrol, _ = read_plugin(build(DOC / "patrol-request"), False)
    _, move, _ = read_plugin(build(DOC / "goto-check"), False)
    _, follow, _ = read_plugin(build(DOC / "patrol-followup"), False)
    _, rewards, _ = read_plugin(build(DOC / "reward-check"), False)
    chest_meta, direct, _ = read_plugin(build(DOC / "chest-direct"), False)
    assert direct["workspace"] == "chestRoute"
    assert api("route.routine")["example"] == direct["routine"]
    leg = {"via": [{"east": -58, "north": 158}], "extraM": 18, "entryM": 0}
    def with_leg(route, key="tp-03>chest-101-102008"):
        return dict(direct, routine=dict(direct["routine"], approaches={key: route}))
    validate(chest_meta, with_leg(leg))
    reject(lambda: validate(chest_meta, with_leg(leg, "*>chest-101-102008")), "community.schema")
    for invalid in (dict(leg, via=[]), dict(leg, via=leg["via"] * 6), dict(leg, extraM=31),
                    dict(leg, entryM=-1), dict(leg, via=[dict(east=201, north=0)]), dict(leg, script="bad")):
        reject(lambda: validate(chest_meta, with_leg(invalid)), "community.schema")
    from community_api import decide
    from community_pack import check
    assert decide(direct, "flow.scan", {"flying": True, "probed": True}, check)["candidates"] == ["descend@start", "search"]
    assert decide(direct, "flow.start", {"flying": True, "near": True}, check)["candidates"] == ["lower", "search@scan"]
    assert decide(direct, "hover", {"front": True}, check)["candidates"] == ["orient", "scan", "finish"]
    assert decide(direct, "hover", {"box": True}, check)["candidates"] == ["probe", "scan", "finish"]
    for flag in ("other", "misaligned"):
        assert decide(direct, "hover", {"box": True, flag: True}, check)["candidates"] == ["scan", "finish"]
    assert decide(direct, "attack", {"ultimateReady": True, "skillReady": True}, check)["candidates"] == ["ultimate", "skill", "attack"]
    assert decide(direct, "enemy", {"newBar": True}, check)["candidates"][0] == "fight"
    for old, new in (("search@scan", "search@oops"), ("search@scan", "search"), ("search@scan", "exec@scan"),
                     ("title:{title}", "text:{unknown}"), ("title:{title}", "button:launch:go"),
                     ('"probeDepthCm": 150', '"probeDepthCm": 501'), ('"canopyGapCm": 50', '"canopyGapCm": 61'),
                     ('"faceRetryMs": 120', '"faceRetryMs": 59'), ('"faceRetryMs": 120', '"faceRetryMs": 121'),
                     ('"turnBudgetMs": 950', '"turnBudgetMs": 249'), ('"turnBudgetMs": 950', '"turnBudgetMs": 1201'),
                     ('"chestScorePct": 60', '"chestScorePct": 44'), ('"chestScorePct": 60', '"chestScorePct": 96'),
                     ('"brakeLeadCm": 85', '"brakeLeadCm": 101'), ('"ultimateMs": 15000', '"ultimateMs": 7999'),
                     ('"ultimateMs": 15000', '"ultimateMs": 30001'), ('"ultimateReady:ultimate"', '"ultimateReady:script"')):
        bad = json.loads(json.dumps(direct).replace(old, new))
        reject(lambda: validate(chest_meta, bad), "community.schema")
    dashboard_meta, sample, _ = read_plugin(build(DOC / "dashboard-map"), False)
    tab = sample["view"]["tabs"][0]
    tab["screen"] = [dict(layout="grid", when="always", items=["field:" + b["key"] for b in tab["blocks"]])]
    validate(dashboard_meta, sample)
    tab["screen"][0]["items"].pop()
    reject(lambda: validate(dashboard_meta, sample), "community.schema")
    legacy = dict(direct)
    legacy.pop("routine")
    validate(chest_meta, legacy)
    public_meta = dict(chest_meta, id="sample.route", minHost="0.1.0")
    validate(public_meta, direct, True)
    future = dict(direct, routine=dict(direct["routine"], futureRoute={"offset": [1, 2, 3]}))
    validate(public_meta, future, True, hub=True)
    reject(lambda: validate(public_meta, future, True), "community.schema")
    deep = json.loads("[" * 15 + "0" + "]" * 15)
    for invalid in (None, {}, [], {"x": deep}, {"x": float("nan")}, {"x": "\ud800"}, {"x": "\u202e"}):
        reject(lambda: validate(public_meta, dict(future, routine=invalid), True, hub=True), "community.schema")
    for invalid in (dict(future, extra=1), dict(future, workspace="other"), dict(future, schemaVersion=1),
                    dict(future, capabilities=["task.chests", "nav.goto"]), dict(future, capabilities=[]),
                    dict(future, actions={"manual": dict(direct["actions"]["valley50"], sources=["workflow"])}), legacy):
        reject(lambda: validate(public_meta, invalid, True, hub=True), "community.")
    reject(lambda: validate(public_meta, legacy, True), "community.localOnly")
    legacy.pop("workspace")
    reject(lambda: validate(public_meta, legacy, True), "community.localOnly")
    for rows in (["near:attack", "link"], ["unknown:link", "teleport"], ["near:link"],
                 ["near+!near:link", "teleport"], ["link", "link"]):
        invalid = dict(direct["routine"], events=dict(direct["routine"]["events"], travel=rows))
        reject(lambda: validate(chest_meta, dict(direct, routine=invalid)), "community.schema")
    invalid = dict(direct["routine"], limits=dict(direct["routine"]["limits"], maxPress=500))
    reject(lambda: validate(chest_meta, dict(direct, routine=invalid)), "community.schema")
    reject(lambda: validate(chest_meta, dict(direct, workspace="other")), "community.schema")
    reject(lambda: validate(chest_meta, dict(direct, presets=True)), "community.schema")
    assert api("task.chests")["capabilities"] == ["task.chests"]
    assert describe(direct)["valley50"]["chests"][0]["limit"] == 50
    reject(lambda: call(direct, "felis50", {}), "community.hostRequired")
    for category in ("daily", "mail"):
        op = "task." + category
        assert api(op)["capabilities"] == [op]
        assert describe(rewards)[category]["rewards"] == [{"node": "claim", "category": category}]
        reject(lambda: call(rewards, category, {}), "community.hostRequired")
        reject(lambda: call(rewards, category + "Result", {}), "community.hostRequired")
    assert api("nav.goto")["capabilities"] == ["nav.goto"] and api("task.result")["capabilities"] == ["task.read"]
    assert set(api()["taskStates"]) == set(api("task.result")["schema"]["properties"]["routes"]["required"])
    assert describe(follow)["follow"]["requiresScene"] and describe(follow)["review"]["results"][0]["maxAgeSec"] == 3600
    assert not describe(move)["go"]["requiresScene"] and describe(move)["go"]["destinations"][0]["target"]["x"] == {"param": "x"}
    reject(lambda: call(move, "go", {}), "community.hostRequired · actions.go.nodes.move")
    reject(lambda: call(move, "review", {}), "community.hostRequired · actions.review.nodes.last")
    assert api("nav.locate")["capabilities"] == ["nav.read"]
    assert api("task.patrol")["capabilities"] == ["task.patrol"]
    assert api("nav.locate")["schema"]["$defs"]["navMap"]["enum"] == list(api()["maps"])
    assert describe(nav)["near"]["requiresScene"] and not describe(patrol)["request"]["requiresScene"]
    assert describe(patrol)["request"]["patrols"][0]["routeId"] == "builtin-23c77363242e"
    reject(lambda: call(nav, "near", {}), "community.hostRequired · actions.near.nodes.check")
    reject(lambda: call(patrol, "request", {}), "community.hostRequired · actions.request.nodes.offer")
    for key in WORLD_SIGNALS:
        example = copy.deepcopy(signals)
        example["actions"]["battle"]["nodes"]["check"]["where"] = {key: True}
        if key == "enemyBar":
            reject(lambda: validate(meta, example), "community.schema")
            example["schemaVersion"] = 2
        validate(meta, example)
    for name in api()["interfaces"]:
        spec = api(name)
        assert spec["example"] and spec["template"] in TEMPLATES and spec["schema"]["description"]
    assert set(api("scene.select")["schema"]["$defs"]["scenePage"]["enum"]) == PAGES
    assert set(api("scene.match")["schema"]["$defs"]["worldSignals"]["properties"]) == WORLD_SIGNALS
    assert api("scene.match")["capabilities"] == ["scene.read"] and set(api()["worldSignals"]) == WORLD_SIGNALS
    assert set(api("expression")["schema"]["oneOf"][-1]["properties"]["fn"]["enum"]) == OPS.keys()
    assert describe(p)["main"]["requiresScene"] and not describe(plan)["plan"]["requiresScene"]
    for entry, args, expected in parse((DOC / "calculations.json").read_bytes()):
        assert call(plan, entry, args) == {"status": "success", "values": expected}
    reject(lambda: call(plan, "plan", {"rate": True}), "community.range")
    reject(lambda: call(plan, "plan", {"double": 1}), "community.range")
    reject(lambda: call(plan, "plan", {"other": 1}), "community.schema")
    reject(lambda: call(plan, "other", {}), "community.schema")
    reject(lambda: call(guide, "locate", {}), "community.hostRequired")
    reject(lambda: call(signals, "battle", {}), "community.hostRequired · actions.battle.nodes.check")
    groups = ((p, cases), (plan, more), (guide, scenes), (signals, conditions),
              (move, parse((DOC / "task-cases.json").read_bytes())),
              (rewards, parse((DOC / "reference-cases.json").read_bytes())),
              (nav, parse((DOC / "nav-cases.json").read_bytes())), (patrol, parse((DOC / "patrol-cases.json").read_bytes())))
    for source, group in groups:
        for field, value, key in group:
            program = copy.deepcopy(source)
            parts = field.split(".")
            target = program
            for part in parts[:-1]:
                target = target[part]
            target[parts[-1]] = value
            reject(lambda: validate(meta, program), key)
    plan["view"] = parse((DOC / "home-drafts/plugin.json").read_bytes())["view"]
    validate(meta, plan)
    del plan["view"], plan["presets"]
    plan["capabilities"] = []
    validate(meta, plan)
    optional = copy.deepcopy(p)
    optional["entry"] = "check"
    optional["parameters"]["observeNow"] = {"type": "boolean", "label": "Observe", "default": False}
    optional["nodes"]["check"] = dict(op="branch", condition={"param": "observeNow"}, onTrue="observe", onFalse="unknown")
    validate(meta, optional)
    assert call(optional, "main", {})["status"] == "partial"
    reject(lambda: call(optional, "main", {"observeNow": True}), "community.hostRequired")
    optional["capabilities"] = []
    reject(lambda: validate(meta, optional), "community.permission")
    reject(lambda: parse(b'{"a":0,"a":1}'), "community.schema")
    for name, reason in (("../plugin.json", "archive"), ("plugin.json", "digest")):
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as z:
            z.writestr("manifest.json", json.dumps(meta))
            z.writestr(name, "{}")
        reject(lambda: read_plugin(buf.getvalue(), False), "community." + reason)
    action = {k: v for k, v in p.items() if k not in ("schemaVersion", "capabilities")}
    action.update(sources=["manual"], label="World")
    multi = dict(schemaVersion=1, capabilities=["scene.read"], actions=dict(a=action, b=action))
    validate(meta, multi)
    action["sources"] = ["workflow"]
    reject(lambda: validate(meta, multi), "community.schema")
    print(f"{len(TEMPLATES)} samples, {sum(len(group) for _, group in groups)} shared rejections, API catalog, SDK, plans, calls, ZIP and manual scope passed")


if __name__ == "__main__":
    main()
