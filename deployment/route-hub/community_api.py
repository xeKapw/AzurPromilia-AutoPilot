"""Schema extraction for the offline author API. No service dependencies."""


def interfaces(schema, rewards):
    defs = schema["$defs"]
    catalog = {}
    permissions = {"view.codex": ["codex.read", "state.write"], "view.draft": ["state.write"],
                   "view.dashboard": ["state.write"], "nav.locate": ["nav.read"], "task.patrol": ["task.patrol"], "task.chests": ["task.chests"],
                   "nav.goto": ["nav.goto"], "task.result": ["task.read"], **{op: [op] for op in rewards}}
    for kind, field in (("node", "op"), ("view", "source")):
        for spec in defs[kind]["oneOf"]:
            if "$ref" in spec:
                spec = defs[spec["$ref"].split("/")[-1]]
            key = spec["properties"][field]["const"]
            if kind == "view":
                key = "view." + key
            catalog[key] = (spec, permissions.get(key, ["scene.read"] if key.startswith("scene.") else []))
    catalog["route.routine"] = (defs["routeRoutine"], ["task.chests"])
    catalog["expression"] = (defs["expression"], [])

    catalog["plans"] = (defs["plans"], ["workflow.add"])
    return catalog


def details(key, perms, pages, coordinates):
    if key == "route.routine":
        return {"schemaVersion": 2, "capabilities": perms, "requiresConfirmation": True,
                "localOnly": False, "workspace": "chestRoute", "startsImmediately": False}
    if key == "plans":
        return {"schemaVersion": 2, "capabilities": perms, "requiresConfirmation": True,
                "templates": ["material-run", "home-assistant"], "startsImmediately": False,
                "conditionalCapabilities": {"op": ["task.patrol", "task.daily", "task.mail", "task.home"],
                                            "revisit": "home.revisit"}}

    info = {"capabilities": perms}
    if key == "view.dashboard":
        info.update(schemaVersion=2, conditionalCapabilities={"codex": "codex.read", "map": "map.layer"})
    elif key in ("scene.wait", "scene.select"):
        info["v2Pages"] = sorted(pages)
    elif key == "scene.match":
        info["v2Signals"] = {"enemyBar": {"const": True, "excludes": {"combat": False}, "missing": "wait"}}
    elif key in ("nav.locate", "expression"):
        info["v2Coordinates"] = {"fields": coordinates, "rounding": "nearestAwayFromZero", "missing": "fallback"}
    return info


def standalone(schema, spec):
    defs = schema["$defs"]
    referenced = {}

    def include(value):
        if isinstance(value, dict):
            if "$ref" in value:
                key = value["$ref"].split("/")[-1]
                if key not in referenced:
                    referenced[key] = defs[key]
                    include(defs[key])
            for child in value.values():
                include(child)
        elif isinstance(value, list):
            for child in value:
                include(child)

    include(spec)
    return {"$schema": schema["$schema"], **spec, "$defs": referenced}


def validate_dashboard_screen(tab, path, obj, check, unique, label):
    import re
    blocks = tab["blocks"]
    names = {b["key"] for b in blocks}
    placed = set()
    rows = tab["screen"]
    check(isinstance(rows, list) and 1 <= len(rows) <= 24, path)
    for row in rows:
        obj(row, path, "layout", "when", "items")
        check(row["when"] == "always" and row["layout"] in ("row", "split", "card", "stack", "grid"), path)
        for item in unique(row["items"], path, 8):
            label(item, path)
            tag, _, content = item.partition(":")
            if tag == "field":
                check(content in names and content not in placed, path)
                placed.add(content)
            else:
                check(tag in ("title", "strong", "text", "muted", "badge"), path)
                label(content, path)
                rest = re.sub(r"\{([a-z0-9_]+)\}", lambda m: "" if m[1] in names else "{}", content)
                check("{" not in rest and "}" not in rest, path)
    check(placed == names, path)


def check_payload(routine, check):
    """The workshop stores routine as JSON. Match the client's 16-level document limit."""
    import math
    import re

    def visit(value, depth):
        if isinstance(value, (dict, list)):
            check(depth <= 16, "routine")
            if isinstance(value, dict):
                for key in value:
                    visit(key, depth)
                value = value.values()
            for child in value:
                visit(child, depth + 1)
        elif isinstance(value, str):
            check(not re.search(r"[\ud800-\udfff\u202a-\u202e\u2066-\u2069]", value), "routine")
        elif isinstance(value, float):
            check(math.isfinite(value), "routine")

    check(isinstance(routine, dict) and routine, "routine")
    visit(routine, 2)


def validate_routine(routine, spec, check):
    import re

    def visit(value, node, key):
        if "propertyNames" in node:
            check(isinstance(value, dict) and set(node["required"]) <= set(value) and
                  node["minProperties"] <= len(value) <= node["maxProperties"], key)
            for name, rows in value.items():
                visit(name, node["propertyNames"], key)
                visit(rows, node["additionalProperties"], key + "." + name)
        elif "properties" in node:
            check(isinstance(value, dict) and set(node["required"]) <= set(value) <= set(node["properties"]), key)
            for name in value:
                visit(value[name], node["properties"][name], key + "." + name)
        elif "items" in node:
            check(isinstance(value, list) and node["minItems"] <= len(value) <= node["maxItems"], key)
            for item in value:
                visit(item, node["items"], key)
            if node.get("uniqueItems", True):
                check(len(set(value)) == len(value), key)
        elif "pattern" in node:
            check(isinstance(value, str) and len(value) <= 80 and re.fullmatch(node["pattern"], value)
                  and not re.search(r"[\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]", value), key)
        elif "enum" in node:
            check(value in node["enum"], key)
        elif "const" in node:
            check(type(value) is int and value == node["const"], key)
        else:
            check(type(value) is int and node["minimum"] <= value <= node["maximum"], key)

    visit(routine, spec, "routine")
    lists = set()
    for group in routine.get("screen", []):
        for item in group["items"]:
            if group["layout"] == "list":
                check(len(group["items"]) == 1 and item not in lists and
                      (item, group["when"]) in {("points", "plan"), ("history", "history")}, "screen")
                lists.add(item)
            elif ":" in item:
                label = item.split(":", 2 if item.startswith("button:") else 1)[-1]
                check(label.strip(), "screen")
            else:
                check(item not in ("points", "history"), "screen")
    flow = routine.get("flow", {})
    if flow:
        seen = set()
        todo = ["start"]
        while todo:
            state = todo.pop()
            check(state in flow, "flow")
            if state in seen:
                continue
            seen.add(state)
            todo.extend(row.split("@")[1] for row in flow[state] if "@" in row)
        check(seen == set(flow), "flow")
    for event, rows in [*routine["events"].items(), *flow.items()]:
        check(":" not in rows[-1], event)
        for rule in rows:
            names = [term.lstrip("!") for term in rule.partition(":")[0].split("+")]
            check(len(set(names)) == len(names), event)


def decide(program, event, facts, check):
    routine = program.get("routine", {})
    events = routine.get("events", {}) if not event.startswith("flow.") else {
        "flow." + name: rows for name, rows in routine.get("flow", {}).items()}
    check(event in events and isinstance(facts, dict) and all(type(x) is bool for x in facts.values()), "event")
    candidates = []
    for rule in events[event]:
        condition, _, action = rule.rpartition(":")
        terms = condition.split("+") if condition else []
        if all(facts.get(term.lstrip("!"), False) != term.startswith("!") for term in terms):
            candidates.append(action)
    return {"event": event, "candidates": candidates}


def bundle(out, source, directory, load, templates, members, catalog):
    import json
    import zipfile
    guide = directory / "AGENT.md"
    files = {"community_pack.py": source, "AGENTS.md": guide if guide.is_file() else directory.parent / "AGENTS.md"}
    files["community_api.py"] = source.with_name("community_api.py")
    for name in ("plugin.schema.json", "manifest.schema.json", "dashboard.md", "plans.md", "route-routine.md", "screen.md"):
        files["workshop-plugin/" + name] = directory / name
    for template in templates:
        load(directory / template)
        for name in members:
            files[f"workshop-plugin/{template}/{name}"] = directory / template / name
    content = {name: path.read_bytes() for name, path in files.items()}
    content["api.json"] = json.dumps(catalog, indent=2).encode()
    with zipfile.ZipFile(out, "x") as archive:
        for name, raw in content.items():
            archive.writestr(zipfile.ZipInfo(name), raw, compress_type=zipfile.ZIP_DEFLATED)
