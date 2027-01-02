"""Offline author tool and the hub's shared validator. Standard library only."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import zipfile
import zlib

if __package__:
    from . import community_api
else:
    import community_api

LIMIT = 512 * 1024
TEMPLATES = ("material-plan", "codex-list", "home-drafts", "world-ready", "scene-guide", "world-signals",
             "map-check", "patrol-request", "goto-check", "patrol-followup", "reward-check", "dashboard-map",
             "material-run", "home-assistant", "chest-direct")
FILES = ("manifest.json", "plugin.json")
VERSION = r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}"
IDENT = r"[a-zA-Z][a-zA-Z0-9_]{0,31}"
RESERVED = {"completed", "status", "error", "duration", "count", "total", "constructor", "prototype"}
FILTERS = {"unowned", "owned", "unreached", "needStarBond", "variant", "normal", "watched"}
BASE_PAGES = {"ap.world", "ap.menu", "ap.map", "ap.region"}
EXTRA_PAGES = {"ap.mail", "ap.daily", "ap.title"}
PAGES = BASE_PAGES | EXTRA_PAGES
BASE_SIGNALS = {"combat", "bossBar", "skillHud", "mounted", "flying", "interact"}
WORLD_SIGNALS = BASE_SIGNALS | {"enemyBar"}
COORDINATES = ("x", "y")
MAPS = ("sprout-valley", "felis")
TASK_STATES = ("done", "partial", "unavailable", "failed", "stopped", "missing")
REWARDS = ("task.daily", "task.mail")
REF_FIELDS = {"scene.wait": ["available", "attempt"], "scene.select": ["available", "attempt"],
              "scene.match": ["available", "attempt", "matched"],
              "nav.locate": ["available", "attempt", "matched", "distanceM", *COORDINATES],
              "task.result": ["available", "durationSec", "retry", "count", "total", "skipped", "received", "nothingToClaim"]}
FALLBACK_FIELDS = ("durationSec", "retry", "count", "total", "skipped", "distanceM", *COORDINATES)
OPS = {"add": lambda x, y: x + y, "sub": lambda x, y: x - y, "mul": lambda x, y: x * y,
       "min": min, "max": max, "ceilDiv": lambda x, y: -(-x // y), "gte": lambda x, y: x >= y}


def check(ok, field, reason="schema"):
    if not ok:
        raise ValueError(f"community.{reason} · {field}")


def obj(value, field, *names):
    check(isinstance(value, dict), field)
    if names:
        diff = set(value) ^ set(names)
        check(not diff, f"{field}.{','.join(sorted(diff))[:100]}")
    return value


def label(value, field, limit=80):
    check(isinstance(value, str) and value.strip() and len(value) <= limit
          and not re.search(r"[\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069\ud800-\udfff]", value), field)


def unique(items, field, limit):
    check(isinstance(items, list) and 1 <= len(items) <= limit
          and all(isinstance(v, str) for v in items) and len(set(items)) == len(items), field)
    return set(items)


def fields(raw, field, limit):
    check(len(obj(raw, field)) <= limit, field)
    for key, value in raw.items():
        check(re.fullmatch(IDENT, key) and key not in ("constructor", "prototype"), f"{field}.{key}")
        yield key, value


def integer(value):
    return type(value) is int and -2147483648 <= value <= 2147483647


def reference(e, path, prior, nodes, actions, version=1):
    key = e["ref"]
    check(isinstance(key, str) and key in prior, path + ".ref", "graph")
    source = nodes[key]
    op, field = source["op"], e.get("field")
    check(field in REF_FIELDS.get(op, ()) and (version == 2 or field not in COORDINATES), path + ".field")
    if op == "nav.locate" and field in ("matched", "distanceM"):
        check("target" in source, path + ".field")
    if op == "task.result":
        reward = actions[source["action"]]["nodes"][source["node"]]["op"] in REWARDS
        check(field != "skipped" if reward else field not in ("received", "nothingToClaim"), path + ".field")
    if field in FALLBACK_FIELDS:
        fallback = obj(e, path, "ref", "field", "fallback")["fallback"]
        check(integer(fallback), path + ".fallback")
        return min(0, fallback), max(5 if field == "retry" else 2147483647, fallback)
    obj(e, path, "ref", "field")
    return (1, source.get("attempts", 1)) if field == "attempt" else None


def expression(e, params, path, read=None, depth=0):
    check(depth <= 4, path)
    if integer(e):
        return e, e
    if type(e) is bool:
        return None
    if "param" in obj(e, path):
        name = obj(e, path, "param")["param"]
        check(isinstance(name, str) and name in params, path)
        spec = params[name]
        return None if spec["type"] == "boolean" else (spec["min"], spec["max"])
    if "ref" in e and read:
        return read(e, path)
    obj(e, path, "fn", "left", "right")
    a = expression(e["left"], params, path + ".left", read, depth + 1)
    b = expression(e["right"], params, path + ".right", read, depth + 1)
    check(a is not None and b is not None, path)
    fn = e["fn"]
    if fn == "gte":
        return None
    check(isinstance(fn, str) and fn in OPS, path)
    check(fn != "ceilDiv" or b[0] > 0, path, "range")
    bounds = [OPS[fn](x, y) for x in a for y in b]
    check(all(integer(v) for v in bounds), path, "range")
    return min(bounds), max(bounds)


def location(node, params, path, limits):
    move = node["op"] == "nav.goto"
    if move:
        obj(node, path, "op", "mapId", "mapVersion", "target")
    else:
        extra = [key for key in ("target", "onMismatch") if key in node]
        obj(node, path, "op", "mapId", "mapVersion", "timeoutMs", "onMatch", "onTimeout", *extra, *limits)
    check(node["mapId"] in MAPS and "stableFrames" not in limits, path)
    label(node["mapVersion"], path + ".mapVersion")
    targets = [] if move else [node["onMatch"]]
    if "onMismatch" in node:
        check("target" in node and isinstance(node["onMismatch"], str), path + ".onMismatch")
        targets.append(node["onMismatch"])
    if "target" in node:
        target = obj(node["target"], path + ".target", "x", "y", "radiusM")
        for field, value in target.items():
            key = path + ".target." + field
            lo, hi = (1, 60 if move else 5000) if field == "radiusM" else (0, 32768)
            if isinstance(value, dict):
                obj(value, key, "param")
                bounds = expression(value, params, key)
                valid = bounds is not None and lo <= bounds[0] <= bounds[1] <= hi
            else:
                valid = type(value) in (int, float) and lo <= value <= hi
            check(valid, key, "range")
    return targets


def result_routes(node, params, path, actions):
    obj(node, path, "op", "action", "node", "routes", *(["maxAgeSec"] if "maxAgeSec" in node else []))
    age = node.get("maxAgeSec", 3600)
    check(integer(age) and 1 <= age <= 3600, path + ".maxAgeSec", "range")
    check(isinstance(node["action"], str) and node["action"] in actions, path + ".action")
    source = obj(actions[node["action"]], path + ".action")
    nodes = obj(source.get("nodes"), path + ".node")
    check(isinstance(node["node"], str) and obj(nodes.get(node["node"]), path + ".node").get("op")
          in ("nav.goto", "task.patrol", *REWARDS), path + ".node")
    for key, spec in obj(source.get("parameters"), path + ".action").items():
        check(key in params and params[key]["type"] == obj(spec, path).get("type"), path + ".action")
    return list(obj(node["routes"], path + ".routes", *TASK_STATES).values())


def action(a, actions, named=False, version=1):
    pages = PAGES if version == 2 else BASE_PAGES
    extra = []
    if named and "outputLabels" in a:
        extra.append("outputLabels")
    obj(a, "action", "entry", "parameters", "outputs", "nodes", *extra)
    params, outputs, nodes = a["parameters"], a["outputs"], a["nodes"]
    for key, p in fields(params, "parameters", 32):
        path = "parameters." + key
        if obj(p, path).get("type") == "integer":
            obj(p, path, "label", "type", "min", "max", "default")
            check(all(integer(p[n]) for n in ("min", "max", "default"))
                  and p["min"] <= p["default"] <= p["max"], path, "range")
        else:
            obj(p, path, "label", "type", "default")
            check(p["type"] == "boolean" and type(p["default"]) is bool, path)
        label(p["label"], path)
    for key, kind in fields(outputs, "outputs", 16):
        check(key not in RESERVED and kind in ("boolean", "integer"), "outputs." + key)
    if extra:
        labels = obj(a["outputLabels"], "outputLabels")
        check(labels.keys() == outputs.keys(), "outputLabels")
        for name, text in labels.items():
            label(text, "outputLabels." + name)
    edges, required = {}, set()
    for key, node in fields(nodes, "nodes", 128):
        path = "nodes." + key
        op = obj(node, path).get("op")
        if op == "task.result":
            required.add("task.read")
            edges[key] = (0, result_routes(node, params, path, actions))
        elif op in REWARDS:
            obj(node, path, "op")
            check(not outputs, path)
            required.add(op)
            edges[key] = (0, [])
        elif op == "nav.goto":
            check(not outputs, path)
            required.add(op)
            edges[key] = (0, location(node, params, path, []))
        elif op == "task.chests":
            obj(node, path, "op", "mapId", "limit", "distanceCm", "fanDeg")
            check(not outputs and node["mapId"] in MAPS, path)
            for field, low, high in (("limit", 1, 50), ("distanceCm", 100, 180), ("fanDeg", 20, 65)):
                check(type(node[field]) is int and low <= node[field] <= high, path + "." + field)
            required.add(op)
            edges[key] = (0, [])
        elif op == "task.patrol":
            obj(node, path, "op", "mapId", "routeId")
            check(not outputs and node["mapId"] in MAPS and isinstance(node["routeId"], str)
                  and re.fullmatch(r"[a-zA-Z0-9_-]{1,96}", node["routeId"]), path)
            required.add("task.patrol")
            edges[key] = (0, [])
        elif op == "finish":
            obj(node, path, "op", "status", "values")
            values = obj(node["values"], path)
            check(node["status"] in ("success", "partial") and values.keys() == outputs.keys(), path)
            edges[key] = (0, [])
        elif op == "branch":
            obj(node, path, "op", "condition", "onTrue", "onFalse")
            edges[key] = (0, [node["onTrue"], node["onFalse"]])
        else:
            limits = [k for k in ("attempts", "stableFrames") if k in node]
            required.add("nav.read" if op == "nav.locate" else "scene.read")
            if op == "nav.locate":
                targets = location(node, params, path, limits)
            elif op == "scene.wait":
                obj(node, path, "op", "page", "timeoutMs", "onMatch", "onTimeout", *limits)
                check(isinstance(node["page"], str) and node["page"] in pages, path + ".page")
                targets = [node["onMatch"]]
            elif op == "scene.match":
                other = "onMismatch" in node
                obj(node, path, "op", "where", "timeoutMs", "onMatch", "onTimeout", *limits,
                    *(["onMismatch"] if other else []))
                where = obj(node["where"], path + ".where")
                check(where, path + ".where")
                for signal, expected in where.items():
                    valid = version == 2 and expected is True if signal == "enemyBar" else (
                        signal in BASE_SIGNALS and type(expected) is bool)
                    check(valid, path + ".where." + signal)
                for signal, implied in (("flying", "mounted"), ("bossBar", "combat"), ("enemyBar", "combat")):
                    check(not where.get(signal) or where.get(implied, True), path + ".where." + implied)
                check(not where.get("skillHud") or not (where.get("mounted") or where.get("flying")),
                      path + ".where.skillHud")
                targets = [node["onMatch"]]
                if other:
                    check(isinstance(node["onMismatch"], str), path + ".onMismatch")
                    targets.append(node["onMismatch"])
            else:
                check(op == "scene.select", path + ".op")
                obj(node, path, "op", "routes", "timeoutMs", "onTimeout", *limits)
                routes = obj(node["routes"], path + ".routes")
                check(len(routes) >= 2 and routes.keys() <= pages, path + ".routes")
                targets = list(routes.values())
            for field in limits:
                check(integer(node[field]) and 1 <= node[field] <= 3, path + "." + field, "range")
            ms = node["timeoutMs"]
            if isinstance(ms, dict):
                param = obj(ms, path, "param")["param"]
                check(isinstance(param, str) and param in params and params[param]["type"] == "integer"
                      and params[param]["min"] >= 1000, path, "range")
                ms = params[param]["max"]
            check(integer(ms) and 1000 <= ms <= 10000, path, "range")
            edges[key] = (ms * node.get("attempts", 1), [*targets, node["onTimeout"]])
    seen, stack = {}, set()

    def walk(key):
        check(isinstance(key, str) and key in edges and key not in stack, f"nodes.{key}", "graph")
        if key not in seen:
            stack.add(key)
            cost, targets = edges[key]
            seen[key] = cost + max((walk(t) for t in targets), default=0)
            stack.remove(key)
        return seen[key]

    duration = walk(a["entry"])
    check(duration <= 30000 and len(seen) == len(nodes), "entry", "graph")
    prior = {a["entry"]: set()}
    for key in reversed(seen):
        node, path = nodes[key], "nodes." + key

        def read(e, field):
            return reference(e, field, prior[key], nodes, actions, version)

        if node["op"] == "finish":
            for name, v in node["values"].items():
                bounds = expression(v, params, path + "." + name, read)
                check((bounds is None) == (outputs[name] == "boolean"), path + "." + name)
        elif node["op"] == "branch":
            check(expression(node["condition"], params, path + ".condition", read) is None, path)
        before_next = prior[key] | {key}
        for target in edges[key][1]:
            prior[target] = prior[target] & before_next if target in prior else before_next
    return required


BLOCK_FIELDS = {
    "toggle": ("initial",), "number": ("min", "max", "initial"), "text": ("initial",),
    "select": ("choices", "initial"), "checklist": ("choices",), "queue": ("choices",),
    "table": ("columns", "rows"), "note": ("text",), "codex": (), "map": (),
}


def identifier(value, path, seen):
    check(isinstance(value, str) and re.fullmatch(r"[a-z][a-z0-9_]{0,31}", value) and value not in seen, path)
    seen.add(value)


def dashboard_block(block, path, keys):
    kind = obj(block, path).get("kind")
    check(isinstance(kind, str) and kind in BLOCK_FIELDS, path + ".kind")
    obj(block, path, "kind", "label", "key", *BLOCK_FIELDS[kind])
    identifier(block["key"], path + ".key", keys)
    label(block["label"], path + ".label")
    initial = block.get("initial")
    if kind == "toggle":
        check(type(initial) is bool, path + ".initial")
    elif kind == "number":
        check(all(integer(block[k]) for k in BLOCK_FIELDS[kind])
              and 0 <= block["min"] <= initial <= block["max"] <= 1000000, path, "range")
    elif kind == "text" and initial != "":
        label(initial, path + ".initial")
    elif kind in ("select", "queue", "checklist"):
        choices = unique(block["choices"], path + ".choices", 32 if kind == "select" else 128)
        for choice in choices:
            label(choice, path + ".choices")
        if kind == "select":
            check(integer(initial) and 0 <= initial < len(choices), path + ".initial", "range")
    elif kind == "table":
        columns = unique(block["columns"], path + ".columns", 8)
        for column in columns:
            label(column, path + ".columns")
        rows = block["rows"]
        check(isinstance(rows, list) and 1 <= len(rows) <= 512, path + ".rows")
        for i, row in enumerate(rows):
            check(isinstance(row, list) and len(row) == len(columns), f"{path}.rows[{i}]")
            for j, cell in enumerate(row):
                label(cell, f"{path}.rows[{i}][{j}]")
    elif kind == "note":
        label(block["text"], path + ".text", 500)
    return kind


def dashboard_layers(layers):
    ids, total = set(), 0
    minimum = {"pins": 1, "line": 2, "area": 3}
    for i, layer in enumerate(layers):
        path = f"view.layers[{i}]"
        obj(layer, path, "id", "label", "mapId", "mapVersion", "color", "kind", "points")
        identifier(layer["id"], path + ".id", ids)
        label(layer["label"], path + ".label")
        label(layer["mapVersion"], path + ".mapVersion")
        check(layer["mapId"] in MAPS, path + ".mapId")
        check(isinstance(layer["color"], str) and re.fullmatch(r"#[0-9a-fA-F]{6}", layer["color"]), path + ".color")
        kind, points = layer["kind"], layer["points"]
        check(isinstance(kind, str) and kind in minimum, path + ".kind")
        check(isinstance(points, list) and minimum[kind] <= len(points) <= 4096 - total, path + ".points")
        total += len(points)
        for j, pair in enumerate(points):
            check(isinstance(pair, list) and len(pair) == 2
                  and all(type(v) in (int, float) and 0 <= v <= 32768 for v in pair), f"{path}.points[{j}]", "range")


def dashboard(view):
    obj(view, "view", "source", "tabs", "layers")
    tabs, layers = view["tabs"], view["layers"]
    check(isinstance(tabs, list) and 1 <= len(tabs) <= 8, "view.tabs")
    check(isinstance(layers, list) and len(layers) <= 64, "view.layers")
    keys, required, maps = set(), {"state.write"}, 0
    for i, tab in enumerate(tabs):
        path = f"view.tabs[{i}]"
        obj(tab, path, "label", "blocks", *(["screen"] if isinstance(tab, dict) and "screen" in tab else []))
        label(tab["label"], path + ".label")
        blocks = tab["blocks"]
        check(isinstance(blocks, list) and 1 <= len(blocks) <= 16, path + ".blocks")
        for j, block in enumerate(blocks):
            kind = dashboard_block(block, f"{path}.blocks[{j}]", keys)
            if kind == "map":
                maps += 1
            elif kind == "codex":
                required.add("codex.read")
        if "screen" in tab:
            community_api.validate_dashboard_screen(tab, path, obj, check, unique, label)
    check(maps == int(bool(layers)), "view.layers")
    if layers:
        dashboard_layers(layers)
        required.add("map.layer")
    return required


def plan_permissions(plans):
    check(isinstance(plans, list) and 1 <= len(plans) <= 8, "plans")
    ids, required = set(), {"workflow.add"}
    for i, plan in enumerate(plans):
        path = f"plans[{i}]"
        op = obj(plan, path).get("op")
        common = ("id", "label", "op")
        if op == "task.patrol":
            obj(plan, path, *common, "routeId", "mapId")
            check(plan["mapId"] in MAPS, path + ".mapId")
            check(isinstance(plan["routeId"], str) and re.fullmatch(r"builtin-[a-f0-9]{12}", plan["routeId"]),
                  path + ".routeId")
        elif op == "task.home":
            mill = plan.get("module") == "mill"
            obj(plan, path, *common, "module", "revisit", *(("recipe", "quantity") if mill else ()))
            check(mill or plan["module"] == "hatch", path + ".module")
            check(type(plan["revisit"]) is bool, path + ".revisit")
            if plan["revisit"]:
                required.add("home.revisit")
            if mill:
                for key, low, high in (("recipe", 0, 6), ("quantity", 1, 99)):
                    check(integer(plan[key]) and low <= plan[key] <= high, path + "." + key, "range")
        else:
            check(op in REWARDS, path + ".op")
            obj(plan, path, *common)
        identifier(plan["id"], path + ".id", ids)
        label(plan["label"], path + ".label")
        required.add(op)
    return required


def validate(m, p, public=False, *, hub=False):
    obj(m, FILES[0], "id", "version", "title", "author", "description", "type", "game", "minHost", "mapId", "locale", "files")
    for key in ("id", "version", "minHost", "author", "title", "description"):
        label(m[key], key, 500 if key == "description" else 80)
    check(re.fullmatch(r"[a-z][a-z0-9-]{0,30}(?:\.[a-z][a-z0-9-]{0,30}){1,3}", m["id"])
          and not re.match(r"(?:apap|builtin|con|prn|aux|nul|com\d|lpt\d)\.", m["id"]), "id")
    check(m["game"] == "azur-promilia" and m["type"] == "plugin" and m["locale"] == "zh-CN"
          and m["mapId"] == "" and all(re.fullmatch(VERSION, m[k]) for k in ("version", "minHost")), FILES[0])
    check(not public or (m["minHost"] != "0.0.0" and not m["id"].startswith("example.")), "minHost/id", "localOnly")
    version = obj(p, FILES[1]).get("schemaVersion")
    check(integer(version) and version in (1, 2), "schemaVersion")
    caps = set() if p.get("capabilities") == [] else unique(p.get("capabilities"), "capabilities", 14 if version == 2 else 10)
    keys = ["schemaVersion", "capabilities"]
    required = set()
    if "view" in p:
        keys.append("view")
        v = obj(p["view"], "view")
        if version == 2 and v.get("source") == "dashboard":
            required = dashboard(v)
        elif v.get("source") == "codex":
            obj(v, "view", "source", "filters", "sort")
            check(unique(v["filters"], "filters", 7) <= FILTERS and v["sort"] in ("id", "name", "missing"), "view")
            required = {"codex.read", "state.write"}
        else:
            obj(v, "view", "source", "groups", "slots", "choices")
            check(v["source"] == "draft" and integer(v["slots"]) and 1 <= v["slots"] <= 4, "view")
            for field, limit in (("groups", 16), ("choices", 32)):
                for item in unique(v[field], field, limit):
                    label(item, field)
            required = {"state.write"}
    if "plans" in p:
        check(version == 2, "plans")
        keys.append("plans")
        required.update(plan_permissions(p["plans"]))
    if "routine" in p:
        check(version == 2 and p.get("workspace") == "chestRoute", "routine")
        keys.append("routine")
        if hub:
            community_api.check_payload(p["routine"], check)
        else:
            spec = parse((docs() / "plugin.schema.json").read_bytes())["$defs"]["routeRoutine"]
            community_api.validate_routine(p["routine"], spec, check)
    if "workspace" in p:
        keys.append("workspace")
        check(p["workspace"] == "chestRoute" and "actions" in p and "presets" not in p and "plans" not in p and "view" not in p, "workspace")
    if "actions" in p:
        keys.append("actions")
        if "presets" in p:
            check(p["presets"] is True, "presets")
            keys.append("presets")
            required.add("state.write")
        check(p["actions"], "actions")
        for key, a in fields(p["actions"], "actions", 8):
            check(obj(a, key).get("sources") == ["manual"], key)
            label(a.get("label"), key)
            if "workspace" in p:
                nodes = obj(a.get("nodes"), key)
                check(a.get("parameters") == {} and len(nodes) == 1 and
                      obj(next(iter(nodes.values())), key).get("op") == "task.chests", "workspace")
            try:
                body = {k: val for k, val in a.items() if k not in ("sources", "label")}
                required.update(action(body, p["actions"], named=True, version=version))
            except ValueError as exc:
                code, _, field = str(exc).partition(" · ")
                raise ValueError(f"{code} · actions.{key}.{field}") from exc
    elif "view" not in p and "plans" not in p:
        required.update(action({k: val for k, val in p.items() if k not in keys}, {"main": p}, version=version))
        keys.extend(["entry", "nodes", "parameters", "outputs"])
    obj(p, FILES[1], *keys)
    check(not public or "task.chests" not in caps or ("routine" in p and caps == {"task.chests"}),
          "task.chests", "localOnly")
    check(caps == required, "capabilities (expected " + json.dumps(sorted(required)) + ")", "permission")


def parse(raw):
    def pairs(items):
        result = dict(items)
        check(len(result) == len(items), "duplicate key")
        return result

    try:
        return json.loads(raw.decode("utf-8"), object_pairs_hook=pairs)
    except json.JSONDecodeError as exc:
        raise ValueError(f"community.schema · JSON line {exc.lineno} column {exc.colno}") from exc
    except (UnicodeError, RecursionError, OverflowError) as exc:
        raise ValueError("community.schema · JSON") from exc


def digest(data):
    return hashlib.sha256(data).hexdigest()


def read_plugin(data, public=True, *, hub=False):
    check(len(data) <= LIMIT, "ZIP", "archive")
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as z:
            check(len(z.infolist()) == 2 and sorted(z.namelist()) == list(FILES), "ZIP", "archive")
            for entry in z.infolist():
                check(entry.orig_filename == entry.filename and entry.file_size <= LIMIT // 2
                      and entry.compress_type in (0, 8) and not entry.flag_bits & 1, entry.filename, "archive")
            manifest, body = (z.read(f) for f in FILES)
    except (RuntimeError, zipfile.BadZipFile, OSError, EOFError, zlib.error, UnicodeError) as exc:
        raise ValueError("community.archive · ZIP") from exc
    m, p = parse(manifest), parse(body)
    check(obj(m, FILES[0]).get("files") == {FILES[1]: digest(body)}, FILES[1], "digest")
    validate(m, p, public, hub=hub)
    return m, p, digest(manifest)


def build(folder):
    check(sorted(f.name for f in folder.iterdir()) == list(FILES), "folder", "archive")
    for f in folder.iterdir():
        check(f.is_file() and not f.is_symlink() and f.stat().st_size <= LIMIT // 2, f.name, "archive")
    m = obj(parse((folder / FILES[0]).read_bytes()), FILES[0])
    body = (folder / FILES[1]).read_bytes()
    m["files"] = {FILES[1]: digest(body)}
    validate(m, parse(body))
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        for name, data in zip(FILES, (json.dumps(m, ensure_ascii=False, indent=2).encode(), body)):
            z.writestr(zipfile.ZipInfo(name), data, compress_type=zipfile.ZIP_DEFLATED)
    return buf.getvalue()

def docs():
    local = Path(__file__).resolve().with_name("workshop-plugin")
    return local if local.is_dir() else Path(__file__).resolve().parents[2] / "docs" / "workshop-plugin"

def initialize(folder, template, package_id, title, author):
    check(template in TEMPLATES, "template")
    source = docs() / template
    meta, _, _ = read_plugin(build(source), False)
    meta.update(id=package_id, title=title, author=author)
    body = (source / FILES[1]).read_bytes()
    validate(meta, parse(body))
    folder.mkdir(parents=True, exist_ok=False)
    for name, content in zip(FILES, (json.dumps(meta, ensure_ascii=False, indent=2).encode(), body)):
        with (folder / name).open("xb") as file:
            file.write(content)

def load(source, public=False):
    source = Path(source)
    if source.is_dir():
        data = build(source)
    else:
        check(source.stat().st_size <= LIMIT, "ZIP", "archive")
        data = source.read_bytes()
    meta, program, _ = read_plugin(data, public)
    return meta, program, data

def entries(program):
    return program.get("actions", {"main": program} if "entry" in program else {})

def describe(program):
    result = {}
    for name, item in entries(program).items():
        operations = sorted({node["op"] for node in item["nodes"].values()})
        result[name] = {"label": item.get("label", name), "parameters": item["parameters"],
                        "defaults": {key: v["default"] for key, v in item["parameters"].items()},
                        "outputs": item["outputs"], "operations": operations,
                        "requiresScene": any(op.startswith("scene.") or op == "nav.locate" for op in operations),
                        "rewards": [{"node": k, "category": n["op"].split(".")[1]}
                                    for k, n in item["nodes"].items() if n["op"] in REWARDS],
                        "destinations": [{"node": k, "mapId": n["mapId"], "mapVersion": n["mapVersion"], "target": n["target"]}
                                         for k, n in item["nodes"].items() if n["op"] == "nav.goto"],
                        "results": [{"node": k, "action": n["action"], "sourceNode": n["node"],
                                     "maxAgeSec": n.get("maxAgeSec", 3600)}
                                    for k, n in item["nodes"].items() if n["op"] == "task.result"],
                        "chests": [{"node": k, **n} for k, n in item["nodes"].items() if n["op"] == "task.chests"],
                        "patrols": [{"node": k, "mapId": n["mapId"], "routeId": n["routeId"]}
                                    for k, n in item["nodes"].items() if n["op"] == "task.patrol"]}
    return result

def call(program, name, args):
    """Only call an action from a package validated by load(). Never opens a device."""
    available = entries(program)
    check(name in available, "actions." + name)
    item = available[name]
    params = item["parameters"]
    obj(args, "args")
    for key in args:
        check(key in params, "args." + key)
    values = {}
    for key, spec in params.items():
        value = args.get(key, spec["default"])
        valid = type(value) is bool if spec["type"] == "boolean" else integer(value) and spec["min"] <= value <= spec["max"]
        check(valid, "args." + key, "range")
        values[key] = value

    def evaluate(e):
        if not isinstance(e, dict):
            return e
        if "param" in e:
            return values[e["param"]]
        return OPS[e["fn"]](evaluate(e["left"]), evaluate(e["right"]))

    key = item["entry"]
    for _ in item["nodes"]:
        node = item["nodes"][key]
        if node["op"] == "finish":
            return {"status": node["status"], "values": {k: evaluate(v) for k, v in node["values"].items()}}
        check(node["op"] == "branch", f"actions.{name}.nodes.{key}", "hostRequired")
        key = node["onTrue"] if evaluate(node["condition"]) else node["onFalse"]
    raise ValueError("community.graph · entry")

def host_query(host, arg, feature):
    host = Path(host).resolve()
    exe = host / "APAP-NEXT.exe"
    # Older hosts ignore unrecognized flags and start the workbench. Check the bundled protocol first.
    schema = host / "docs" / "workshop-plugin" / "plugin.schema.json"
    check(exe.is_file() and schema.is_file() and feature in parse(schema.read_bytes()).get("$defs", {}),
          "host", "hostRequired")
    try:
        proc = subprocess.run([str(exe), "--community-probe", arg], capture_output=True, timeout=30)
    except subprocess.TimeoutExpired as exc:
        raise ValueError("community.probe · timeout") from exc
    check(proc.stdout, "host", "probe")
    result = obj(parse(proc.stdout), "probe")
    check(proc.returncode == 0, result.get("kind", "host"), "probe")
    return result

def routes(host):
    """Discover bundled patrol targets without starting a workbench or opening a player profile."""
    result = obj(host_query(host, "--routes", "navMap"), "routes", "routes")
    check(isinstance(result["routes"], list), "routes", "probe")
    for route in result["routes"]:
        obj(route, "route", "routeId", "mapId", "mapVersion", "name", "start", "points", "flight", "teleport")
        check(route["mapId"] in MAPS and isinstance(route["routeId"], str)
              and re.fullmatch(r"builtin-[0-9a-f]{12}", route["routeId"]), "route", "probe")
    return result

def probe(image, host):
    """Inspect an author's still image with an explicitly selected local APAP NEXT build."""
    image = Path(image).resolve()
    check(image.is_file() and image.suffix.lower() in (".png", ".jpg", ".jpeg", ".bmp"), "image", "probe")
    result = host_query(host, str(image), "worldSignals")
    obj(result, "probe", "page", "signals")
    signals = result["signals"]
    check((result["page"] is None and signals is None) or
          (result["page"] == "ap.world" and isinstance(signals, dict) and signals.keys() in (BASE_SIGNALS, WORLD_SIGNALS)
           and all(type(v) is bool for v in signals.values())), "signals", "probe")
    return result

def api(name=None):
    """Return the interface list or one self-contained schema and a working example."""

    schema = parse((docs() / "plugin.schema.json").read_bytes())
    catalog = community_api.interfaces(schema, REWARDS)

    def details(key, perms):
        return community_api.details(key, perms, EXTRA_PAGES, COORDINATES)

    if name is None:
        return {"schemaVersion": 2, "schemaVersions": [1, 2], "sources": ["manual"], "templates": TEMPLATES,
                "interfaces": {k: details(k, perms) for k, (_, perms) in catalog.items()},
                "functions": list(OPS), "pages": sorted(PAGES), "worldSignals": sorted(WORLD_SIGNALS),
                "maps": MAPS, "taskStates": TASK_STATES, "maxWaitMs": 30000,
                "referenceFields": REF_FIELDS, "requiresFallback": FALLBACK_FIELDS}
    check(name in catalog, name, "unknownApi")
    spec, permissions = catalog[name]
    template = {"route.routine": "chest-direct", "plans": "material-run", "view.dashboard": "dashboard-map", "view.codex": "codex-list", "view.draft": "home-drafts",
                "scene.wait": "world-ready", "scene.select": "scene-guide", "scene.match": "world-signals",
                "nav.locate": "map-check", "task.patrol": "patrol-request", "task.chests": "chest-direct",
                "nav.goto": "goto-check", "task.result": "goto-check",
                **{op: "reward-check" for op in REWARDS}}.get(name, "material-plan")
    _, program, _ = load(docs() / template)
    if name == "route.routine":
        example = program["routine"]
    elif name == "plans":
        example = program["plans"]
    elif name.startswith("view."):
        example = program["view"]
    elif name == "expression":
        example = {"fn": "ceilDiv", "left": 93, "right": 8}
    else:
        example = next(n for a in entries(program).values() for n in a["nodes"].values() if n["op"] == name)
    return {"name": name, **details(name, permissions), "template": template, "example": example,
            "schema": community_api.standalone(schema, spec)}

def sdk(out):
    community_api.bundle(out, Path(__file__), docs(), load, TEMPLATES, FILES, api())


if __name__ == "__main__":
    if sys.flags.isolated:
        sys.path.append(str(Path(__file__).resolve().parent))
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("command", choices=["decide", "api", "init", "inspect", "call", "probe", "routes", "check", "preview", "pack", "sdk"])
    cli.add_argument("source", nargs="?", help="source folder, ZIP, interface name for api or screenshot for probe")
    cli.add_argument("--host", type=Path, help="trusted APAP NEXT directory for probe or routes")
    cli.add_argument("entry", nargs="?", help="action name for call")
    cli.add_argument("--args", default="{}", help="JSON argument overrides for call")
    cli.add_argument("--json", action="store_true", help="machine-readable output including validation errors")
    cli.add_argument("--out", type=Path)
    cli.add_argument("--public", action="store_true")
    cli.add_argument("--template", choices=TEMPLATES, default="material-plan")
    cli.add_argument("--id")
    cli.add_argument("--title")
    cli.add_argument("--author")
    args = cli.parse_args()
    structured = args.json or args.command in ("decide", "api", "inspect", "call", "probe", "routes")
    if structured:
        sys.stdout.reconfigure(encoding="utf-8")

    def emit(value):
        print(json.dumps(value, ensure_ascii=False))

    try:
        if args.command == "routes":
            check(args.host and not args.source and not args.out and not args.public, "routes --host <directory>")
            emit(routes(args.host))
            sys.exit(0)
        if args.command == "probe":
            check(args.host and args.source and not args.entry and not args.out and not args.public,
                  "probe <image> --host <directory>")
            emit(probe(args.source, args.host))
            sys.exit(0)
        check(args.host is None, "--host")
        if args.command == "sdk":
            if not args.out or args.source or args.public:
                cli.error("sdk requires --out file.zip")
            sdk(args.out)
            emit({"file": str(args.out), "sha256": digest(args.out.read_bytes())})
            sys.exit(0)
        if (args.entry is not None) != (args.command in ("call", "decide")):
            cli.error("call requires one action name after the source")
        if args.command == "api":
            emit(api(args.source))
            sys.exit(0)
        if not args.source:
            cli.error("source folder or ZIP required")
        args.source = Path(args.source)
        if args.command == "init":
            if args.public or args.out or not all((args.id, args.title, args.author)):
                cli.error("init requires a new directory, --id, --title and --author. Local only.")
            initialize(args.source, args.template, args.id, args.title, args.author)
        m, p, data = load(args.source, args.public)
        if args.command == "decide":
            emit(community_api.decide(p, args.entry, parse(args.args.encode("utf-8")), check))
            sys.exit(0)
        if args.command == "call":
            emit(call(p, args.entry, parse(args.args.encode("utf-8"))))
            sys.exit(0)
        summary = {"schemaVersion": p["schemaVersion"], "id": m["id"], "version": m["version"], "title": m["title"],
                   "capabilities": p["capabilities"], "sha256": digest(data)}
        if args.command == "inspect":
            summary.update(routine=p.get("routine"), plans=p.get("plans", []), actions=describe(p), view=p.get("view"),
                           presets=p.get("presets", False))
        if args.command == "preview":
            if args.out:
                check(docs().parent.name == "docs", "preview --out", "repositoryRequired")
                script = docs().parents[1] / "web/scripts/preview-community.mjs"
                subprocess.run(["node", str(script), str(args.out.resolve())], check=True,
                               input=json.dumps({"item": m, "program": p}).encode())
            elif structured:
                summary["program"] = p
        if args.command == "pack":
            if not args.out or not args.source.is_dir():
                cli.error("pack requires a source directory and --out file.zip")
            with args.out.open("xb") as out:
                out.write(data)
        if structured:
            emit(summary)
        else:
            print(m["id"], m["version"], m["title"], *p["capabilities"], digest(data))
            if args.command == "preview" and not args.out:
                print(json.dumps(p, ensure_ascii=False, indent=2))
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        if structured:
            code, sep, field = str(error).partition(" · ")
            emit({"error": code if sep else "community.io", "field": field if sep else str(error)})
            sys.exit(2)
        cli.error(str(error))
