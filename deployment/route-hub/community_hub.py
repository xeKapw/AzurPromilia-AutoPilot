"""Separate review queue for preview plugins. No items are inserted into legacy resources."""
import json
import re
import time
from typing import Annotated
from fastapi import APIRouter, Depends, HTTPException, Query, Response, UploadFile
from pydantic import BaseModel, Field

from app.auth import get_current_user, require_admin, require_user
from app.community_pack import LIMIT, VERSION, digest, read_plugin
from app.next_hub import names, store, plugin_author

router = APIRouter(prefix="/api/next/plugins")
LEGACY_HOST = "0.2.11"
ROUTE_HOST = "0.2.12"


def submission(data):
    # Review, approval and submission share the same package and permission checks.
    try:
        return read_plugin(data, hub=True)
    except ValueError as error:
        raise HTTPException(422, str(error)) from error


def initialize():
    with store() as db:
        db.executescript("""
        CREATE TABLE IF NOT EXISTS community_authors (
          id TEXT PRIMARY KEY, owner INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS community_versions (
          id TEXT NOT NULL, version TEXT NOT NULL, digest TEXT NOT NULL UNIQUE,
          meta TEXT NOT NULL, state TEXT NOT NULL, submitted INTEGER NOT NULL,
          reason TEXT NOT NULL DEFAULT '', body BLOB NOT NULL, PRIMARY KEY(id,version));
        CREATE TABLE IF NOT EXISTS community_reviews (
          digest TEXT NOT NULL, actor INTEGER NOT NULL, action TEXT NOT NULL, reason TEXT NOT NULL, ts INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS community_favorites (
          uid INTEGER NOT NULL, id TEXT NOT NULL, PRIMARY KEY(uid,id));
        """)


def audit(db, sha, uid, state, reason=""):
    db.execute("INSERT INTO community_reviews VALUES (?,?,?,?,?)", (sha, uid, state, reason, int(time.time())))


@router.post("/submit")
def submit(file: UploadFile, user=Depends(require_user)):
    if not plugin_author(user):
        raise HTTPException(403, "当前账号没有社区插件投稿权限")
    data = file.file.read(LIMIT + 1)
    m, p, manifest = submission(data)
    key, version, sha = m["id"], m["version"], digest(data)
    uid = user["id"]
    item = {name: m[name] for name in ("id", "version", "title", "author", "description", "minHost")}
    item.update(digest=sha, manifestDigest=manifest, schemaVersion=p["schemaVersion"], capabilities=p["capabilities"])
    if "workspace" in p:
        item["workspace"] = p["workspace"]
    with store() as db:
        db.execute("BEGIN IMMEDIATE")
        db.execute("INSERT OR IGNORE INTO community_authors VALUES (?,?)", (key, uid))
        if db.execute("SELECT owner FROM community_authors WHERE id=?", (key,)).fetchone()[0] != uid:
            raise HTTPException(403, "该插件标识已归属其他作者")
        prior = db.execute("SELECT digest,state FROM community_versions WHERE id=? AND version=?", (key, version)).fetchone()
        if prior:
            if prior["digest"] != sha:
                raise HTTPException(409, "该版本已有不同内容，请提升版本号")
            return dict(prior)
        count = db.execute("""SELECT count(*) FROM community_versions JOIN community_authors USING(id)
                           WHERE owner=? AND state='pending'""", (uid,)).fetchone()[0]
        if count >= 10:
            raise HTTPException(429, "请等待已有投稿完成审核")
        db.execute("""INSERT INTO community_versions (id,version,digest,meta,state,submitted,body)
                      VALUES (?,?,?,?,'pending',?,?)""",
                   (key, version, sha, json.dumps(item, ensure_ascii=False), int(time.time()), data))
        audit(db, sha, uid, "pending")
    return {"digest": sha, "state": "pending"}


@router.get("/submissions")
def submissions(user=Depends(require_user), page: Annotated[int, Query(ge=1, le=2**31 - 1)] = 1,
                mine: bool = False, state: str = "", q: Annotated[str, Query(max_length=100)] = ""):
    size = 300
    clauses, args = [], []
    if mine or not user["is_admin"]:
        clauses.append("owner=?")
        args.append(user["id"])
    if state:
        clauses.append("state=?")
        args.append(state)
    with store() as db:
        if q.strip():
            term = q.strip().lower()
            authors = names(r[0] for r in db.execute("SELECT DISTINCT owner FROM community_authors"))
            owners = [uid for uid, name in authors.items() if term in name.lower()]
            clauses.append("""(instr(lower(v.id || ' ' || v.version || ' ' || json_extract(meta,'$.title')
                || ' ' || json_extract(meta,'$.author')),?) OR owner IN (SELECT value FROM json_each(?)))""")
            args.extend((term, json.dumps(owners)))
        where = " AND ".join(clauses) or "1"
        rows = db.execute(f"""SELECT meta,state,owner,submitted,reason FROM community_versions v
            JOIN community_authors USING(id) WHERE {where} ORDER BY (state='pending') DESC, v.rowid DESC LIMIT ? OFFSET ?""",
            (*args, size + 1, (page - 1) * size)).fetchall()
    authors = names(row["owner"] for row in rows[:size])
    items = []
    for row in rows[:size]:
        item = json.loads(row["meta"])
        items.append(dict(item, minHost=minimum(item), state=row["state"], owner=row["owner"],
                          ownerName=authors.get(row["owner"]), reason=row["reason"], submitted=row["submitted"]))
    return {"canSubmit": plugin_author(user), "hasMore": len(rows) > size, "items": items}


def version_order(row):
    return tuple(map(int, row["version"].split(".")))


@router.get("/inspect/{sha}")
def inspect(sha: str, user=Depends(require_admin)):
    with store() as db:
        row = db.execute("SELECT id,body FROM community_versions WHERE digest=?", (sha,)).fetchone()
        if not row:
            raise HTTPException(404, "未找到该投稿")
        candidates = db.execute("""SELECT version,digest FROM community_versions
            WHERE id=? AND state='approved' AND digest<>?""", (row["id"], sha))
        previous = max(candidates, key=version_order, default=None)
        if previous:
            previous = db.execute("SELECT body FROM community_versions WHERE digest=?", (previous["digest"],)).fetchone()
    def details(data):
        m, p, _ = submission(data)
        return {"manifest": m, "plugin": p}
    return {"current": details(row["body"]), "previous": details(previous["body"]) if previous else None}


class Review(BaseModel):
    state: str
    reason: str = Field(default="", max_length=500)


@router.post("/review/{sha}")
def review(sha: str, body: Review, user=Depends(require_admin)):
    allowed = {"pending": {"approved", "rejected", "blocked"}, "approved": {"withdrawn", "blocked"},
               "withdrawn": {"blocked"}}
    with store() as db:
        db.execute("BEGIN IMMEDIATE")
        row = db.execute("SELECT state,body FROM community_versions WHERE digest=?", (sha,)).fetchone()
        if not row or body.state not in allowed.get(row["state"], set()):
            raise HTTPException(409, "状态已变化，请刷新后重试")
        if body.state == "approved":
            if digest(row["body"]) != sha:
                raise HTTPException(409, "投稿内容已变化")
            submission(row["body"])
        elif not body.reason.strip():
            raise HTTPException(422, "请填写审核原因")
        db.execute("UPDATE community_versions SET state=?,reason=? WHERE digest=?", (body.state, body.reason, sha))
        audit(db, sha, user["id"], body.state, body.reason)
    return {"state": body.state}


def release(value):
    if not re.fullmatch(VERSION, value):
        raise HTTPException(422, "minHost")
    return tuple(map(int, value.split(".")))


def minimum(item):
    # Early development builds wrote their assembly version (0.1.0) to route packages.
    if item.get("workspace") == "chestRoute" and release(item["minHost"]) < release(ROUTE_HOST):
        return ROUTE_HOST
    return item["minHost"]


def published(db, schema, workspace, host, *, browse=False):
    packages, blocked = {}, []
    supported = release(host) if host else None
    for row in db.execute("SELECT id,version,digest,meta,state,submitted FROM community_versions WHERE state IN ('approved','blocked')"):
        key = row["id"]
        if row["state"] == "blocked":
            blocked.append({k: row[k] for k in ("id", "version", "digest")})
            continue
        item = json.loads(row["meta"])
        if "workspace" in item and (schema != "2" or workspace != item["workspace"]):
            continue
        # Rows submitted before schema negotiation were validated as v1.
        version = item.get("schemaVersion", 1)
        if type(version) is not int or version not in (1, 2) or (version == 2 and schema != "2"):
            continue
        if schema == "2":
            item["schemaVersion"] = version
        else:
            item.pop("schemaVersion", None)
        compatible = supported is None or release(minimum(item)) <= supported
        if not compatible and not browse:
            continue
        if browse:
            item.update(minHost=minimum(item), requiresUpdate=not compatible)
        order = (compatible, version_order(row))
        if key not in packages or order > packages[key][0]:
            packages[key] = (order, item, row["submitted"])
    return packages, blocked


@router.get("/catalog")
def catalog(schema: str = "1", workspace: str = "", host: str = ""):
    # Keep the desktop protocol independent of account-specific workshop fields.
    with store() as db:
        packages, blocked = published(db, schema, workspace, host or LEGACY_HOST)
    return {"packages": [item for _, item, _ in packages.values()], "blocked": blocked}


@router.get("/browse")
def browse(host: str = "", user=Depends(get_current_user)):
    uid = user["id"] if user else None
    with store() as db:
        packages, _ = published(db, "2", "chestRoute", host, browse=True)
        owners = {r["id"]: r["owner"] for r in db.execute("SELECT id,owner FROM community_authors") if r["id"] in packages}
        saved = {r[0] for r in db.execute("SELECT id FROM community_favorites WHERE uid=?", (uid,))}
    authors = names(owners.values())
    items = [dict(item, ownerName=authors.get(owners.get(key)), mine=uid is not None and owners.get(key) == uid,
                  saved=key in saved, submitted=submitted) for key, (_, item, submitted) in packages.items()]
    return {"items": sorted(items, key=lambda item: item["submitted"], reverse=True)}


@router.put("/favorite/{key}")
def favorite(key: str, active: bool, user=Depends(require_user)):
    with store() as db:
        db.execute("BEGIN IMMEDIATE")
        if active:
            if not db.execute("SELECT 1 FROM community_versions WHERE id=? AND state='approved'", (key,)).fetchone():
                raise HTTPException(404, "插件尚未通过审核或已下架")
            db.execute("INSERT OR IGNORE INTO community_favorites VALUES (?,?)", (user["id"], key))
        else:
            db.execute("DELETE FROM community_favorites WHERE uid=? AND id=?", (user["id"], key))
    return {"saved": active}


@router.get("/download/{sha}")
def download(sha: str):
    with store() as db:
        row = db.execute("SELECT body FROM community_versions WHERE digest=? AND state='approved'", (sha,)).fetchone()
    if not row or digest(row["body"]) != sha:
        raise HTTPException(404, "版本尚未通过审核或已下架")
    return Response(row["body"], media_type="application/zip",
                    headers={"Content-Disposition": f'attachment; filename="{sha}.zip"'})
