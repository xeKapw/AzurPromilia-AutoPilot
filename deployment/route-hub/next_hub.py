"""NEXT publications use separate storage and v92's authenticated user IDs."""
import hashlib
import json
import os
import sqlite3
import time
import uuid
from contextlib import contextmanager

from fastapi import APIRouter, Depends, HTTPException, UploadFile
from fastapi.responses import FileResponse
from pydantic import BaseModel, Field

from app.auth import get_current_user, require_user, require_admin
from app.db import DATA_DIR, get_db
from app.next_validation import clean_route, read_pack

router = APIRouter(prefix="/api/next")
ROOT = DATA_DIR / "next-hub"
COMMUNITY = os.getenv("APAP_COMMUNITY_PREVIEW") == "1"
INVITED = set(os.getenv("APAP_PLUGIN_AUTHORS", "").split(","))


def plugin_author(user):
    return bool(user and (user["is_admin"] or "*" in INVITED or str(user["id"]) in INVITED))


@contextmanager
def store():
    db = sqlite3.connect(ROOT / "resources.db", timeout=10)
    db.row_factory = sqlite3.Row
    try:
        with db:
            yield db
    finally:
        db.close()


def init_next_hub():
    ROOT.mkdir(parents=True, exist_ok=True)
    with store() as db:
        db.executescript("""
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS resources (
          id TEXT PRIMARY KEY, owner INTEGER NOT NULL, kind TEXT NOT NULL,
          title TEXT NOT NULL, description TEXT NOT NULL, meta TEXT NOT NULL,
          payload TEXT NOT NULL, hidden INTEGER DEFAULT 0, featured INTEGER DEFAULT 0,
          downloads INTEGER DEFAULT 0, updated INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS votes (
          rid TEXT NOT NULL, uid INTEGER NOT NULL, kind TEXT NOT NULL,
          PRIMARY KEY(rid,uid,kind));
        CREATE TABLE IF NOT EXISTS comments (
          id TEXT PRIMARY KEY, rid TEXT NOT NULL, uid INTEGER NOT NULL,
          body TEXT NOT NULL, created INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS comments_resource ON comments(rid,created);
        CREATE INDEX IF NOT EXISTS public_items ON resources(hidden,featured,updated);
        """)


class Publication(BaseModel):
    title: str = Field(min_length=1, max_length=100)
    description: str = Field(default="", max_length=1800)
    folder: bool = False
    routes: list[dict] | None = Field(default=None, max_length=40)


class Comment(BaseModel):
    body: str = Field(min_length=1, max_length=1200)


def names(ids):
    result = {}
    with get_db() as users:
        ids = list(set(ids))
        for i in range(0, len(ids), 500):
            chunk = ids[i:i+500]
            marks = ",".join("?" for _ in chunk)
            result.update({r[0]: r[1] for r in users.execute(
                f"SELECT id,display_name FROM users WHERE id IN ({marks})", chunk)})
    return result


def current(db, rid, user=None, edit=False):
    row = db.execute("SELECT * FROM resources WHERE id=?", (rid,)).fetchone()
    if not row or (row["hidden"] and not (user and user["is_admin"])):
        raise HTTPException(404, "资源不存在或已下架")
    if edit and not (user and (user["is_admin"] or user["id"] == row["owner"])):
        raise HTTPException(403, "仅作者和管理员可以修改")
    return row


def nonempty(value):
    if not value.strip():
        raise HTTPException(422, "内容不能为空")
    return value.strip()


@router.get("/health")
def health():
    with store() as db:
        db.execute("SELECT 1 FROM resources LIMIT 1")
    return {"ok": True, "service": "apap-next-resources"}


@router.get("/resources")
def resources(manage: bool = False, user=Depends(get_current_user)):
    uid = user["id"] if user else 0
    if manage and not (user and user["is_admin"]):
        raise HTTPException(403, "需要管理员权限")
    with store() as db:
        rows = db.execute("""SELECT id,title,description,kind,owner,hidden,featured,downloads,updated,meta,
            (SELECT count(*) FROM comments WHERE rid=r.id) comments,
            (SELECT count(*) FROM votes WHERE rid=r.id AND kind='like') likes,
            EXISTS(SELECT 1 FROM votes WHERE rid=r.id AND uid=? AND kind='like') liked,
            EXISTS(SELECT 1 FROM votes WHERE rid=r.id AND uid=? AND kind='favorite') saved
            FROM resources r WHERE hidden=0 OR ? ORDER BY updated DESC, rowid DESC""",
            (uid, uid, manage)).fetchall()
    authors = names(r["owner"] for r in rows)
    items = []
    for row in rows:
        item = dict(row)
        owner = item.pop("owner")
        item.update(json.loads(item.pop("meta")), author=authors.get(owner, "用户"), mine=uid == owner)
        items.append(item)
    result = {"items": items, "user": user and {"name": user["display_name"], "admin": bool(user["is_admin"])}}
    if COMMUNITY:
        result["community"] = True
        result["canSubmitPlugin"] = plugin_author(user)
    return result


def serialize(routes):
    payload = json.dumps(routes, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
    if len(payload.encode()) > 8*1024*1024:
        raise HTTPException(413, "线路合计超过 8 MB")
    info = [{"name": r["name"], "map": r["mapId"],
             "type": "巡航" if r["purpose"] == "patrol" else "刷闪",
             "count": len(r["points"])} for r in routes]
    points = routes[0]["points"]
    every = max(1, (len(points)-1)//80+1)
    preview = [[round(p["x"], 2), round(p["y"], 2)] for p in points[:-1:every]+points[-1:]]
    return payload, json.dumps({"lines": info, "preview": preview}, ensure_ascii=False)


@router.post("/resources")
def create(body: Publication, user=Depends(require_user)):
    return publish(body, "", user)


@router.put("/resources/{rid}")
def replace(rid: str, body: Publication, user=Depends(require_user)):
    return publish(body, rid, user)


def publish(body, rid, user):
    title = nonempty(body.title)
    ts = int(time.time())
    with store() as db:
        db.execute("BEGIN IMMEDIATE")
        prior = current(db, rid, user, True) if rid else None
        if body.routes is not None:
            if not body.routes or prior and prior["kind"] == "pack":
                raise HTTPException(422, "请选择线路")
            payload, meta = serialize([clean_route(r) for r in body.routes])
            kind = "folder" if body.folder or len(body.routes) > 1 else "route"
        elif prior:
            payload, meta, kind = prior["payload"], prior["meta"], prior["kind"]
        else:
            raise HTTPException(422, "请选择线路")
        if prior:
            db.execute("""UPDATE resources SET title=?,description=?,kind=?,meta=?,payload=?,updated=?
                       WHERE id=?""", (title, body.description, kind, meta, payload, ts, rid))
        else:
            rid = uuid.uuid4().hex
            db.execute("""INSERT INTO resources(id,owner,kind,title,description,meta,payload,updated)
                        VALUES(?,?,?,?,?,?,?,?)""", (rid,user["id"],kind,title,body.description,meta,payload,ts))
    return {"id": rid}


@router.get("/resources/{rid}")
def detail(rid: str, user=Depends(get_current_user)):
    with store() as db:
        row = current(db, rid, user)
    return {"routes": [] if row["kind"] == "pack" else json.loads(row["payload"])}


@router.get("/comments")
def comments(rid: str = "", user=Depends(get_current_user)):
    with store() as db:
        if rid:
            current(db, rid, user)
        elif not (user and user["is_admin"]):
            raise HTTPException(403, "需要管理员权限")
        rows = db.execute("""SELECT * FROM comments WHERE rid=? OR ?='' ORDER BY created DESC,rowid DESC LIMIT 500""",
                          (rid, rid)).fetchall()
    people = names(r["uid"] for r in rows)
    return [{"id":r["id"], "rid":r["rid"], "author":people.get(r["uid"],"用户"), "body":r["body"],
             "created":r["created"],"mine":bool(user and user["id"] == r["uid"])} for r in rows]


@router.post("/resources/{rid}/comments")
def comment(rid: str, body: Comment, user=Depends(require_user)):
    with store() as db:
        current(db, rid)
        db.execute("INSERT INTO comments VALUES(?,?,?,?,?)",
                   (uuid.uuid4().hex, rid, user["id"], nonempty(body.body), int(time.time())))
    return {"ok": True}


@router.delete("/comments/{cid}")
def delete_comment(cid: str, user=Depends(require_user)):
    with store() as db:
        if not db.execute("DELETE FROM comments WHERE id=? AND (uid=? OR ?)",
                          (cid,user["id"],user["is_admin"])).rowcount:
            raise HTTPException(403, "无法删除此评论")
    return {"ok": True}


@router.put("/resources/{rid}/flags/{kind}")
def flag(rid: str, kind: str, active: bool, user=Depends(require_user)):
    with store() as db:
        db.execute("BEGIN IMMEDIATE")
        if kind in ("like","favorite"):
            current(db, rid)
            db.execute("INSERT OR IGNORE INTO votes VALUES(?,?,?)" if active else
                       "DELETE FROM votes WHERE rid=? AND uid=? AND kind=?", (rid,user["id"],kind))
        elif kind == "hidden" or kind == "featured" and user["is_admin"]:
            current(db, rid, user, True)
            db.execute(f"UPDATE resources SET {kind}=? WHERE id=?", (active,rid))
        else:
            raise HTTPException(403, "需要管理员权限")
    return {"ok":True}


@router.post("/packs")
def publish_pack(file: UploadFile, user=Depends(require_admin)):
    data = file.file.read(50*1024*1024+1)
    if len(data) > 50*1024*1024:
        raise HTTPException(413,"资源包超过 50 MB")
    spec = read_pack(data)
    rid = uuid.uuid4().hex
    meta = {"pack":spec["type"], "version":spec["version"], "sha256":hashlib.sha256(data).hexdigest()}
    path = ROOT / (rid+".zip")
    path.write_bytes(data)
    try:
        with store() as db:
            db.execute("""INSERT INTO resources(id,owner,kind,title,description,meta,payload,updated)
                VALUES(?,?,?,?,?,?,?,?)""", (rid,user["id"],"pack",spec["title"],spec.get("description",""),
                                              json.dumps(meta),path.name,int(time.time())))
    except Exception:
        path.unlink(missing_ok=True)
        raise
    return {"id":rid}


@router.get("/resources/{rid}/download")
def download(rid: str, inline: bool = False):
    with store() as db:
        row = current(db, rid)
        db.execute("UPDATE resources SET downloads=downloads+1 WHERE id=?", (rid,))
    if row["kind"] == "pack":
        if inline:
            return FileResponse(ROOT / row["payload"], media_type="application/octet-stream",
                                headers={"X-Content-Type-Options":"nosniff", "Content-Security-Policy":"default-src 'none'; sandbox"})
        return FileResponse(ROOT / row["payload"],filename="APAP-"+rid+".zip",media_type="application/zip")
    return {"routes":json.loads(row["payload"])}
