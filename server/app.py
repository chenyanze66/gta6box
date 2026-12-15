"""GTA6Box 更新服务端 + 管理后台 API。

部署：uvicorn + systemd + Caddy handle_path /gta6/*
客户端接口：register / claim / progress / report / latest / pending / diag
管理接口：overview / devices / versions / events / rollout / revoke / retry / slot
鉴权：后台数据读写接口需要管理员（X-Admin-Token / X-Session）；health/latest/compat/status 保持公开
"""
from __future__ import annotations

import base64
import csv
import glob
import io
import re
import secrets
import hashlib
import json
import os
import shutil
import time
import zipfile
from typing import Any, Iterator

from fastapi import FastAPI, Header, HTTPException, Request
from fastapi.responses import FileResponse, HTMLResponse, JSONResponse, Response, StreamingResponse
from pydantic import BaseModel

import store

FILES_DIR = os.path.realpath(os.environ.get("GTA6_FILES_DIR", "files"))
DATA_DIR = os.path.realpath(os.environ.get("GTA6_DATA_DIR", "data"))
MANIFEST_PATH = os.path.join(FILES_DIR, "manifest.json")
DIAG_DIR = os.path.join(FILES_DIR, "diag")
WEB_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "web")
RATE_KBPS = int(os.environ.get("GTA6_RATE_KBPS", "0") or 0)
ROLLOUT_RETRY = 1800
PUBLIC_BASE = os.environ.get("GTA6_PUBLIC_BASE", "https://chuanpiao.ltd/gta6").rstrip("/")
EXCLUDE_EXT = (".log", ".md", ".torrent")
EXCLUDE_REL = {
    # v4.2.2 起是单文件布局，darner.exe 就在 payload 根目录，必须发；
    # 只排除旧版自动生成的那份
    "VIctory-RTX/target/release/darner.exe",
}

app = FastAPI(title="GTA6Box Update Service", docs_url=None, redoc_url=None)
store.init()

# 首次启动创建 super 账号，并把初始密码写到部署目录（只写一次）
try:
    _first_pwd = store.users_bootstrap()
    if _first_pwd:
        with open(os.path.join(DATA_DIR, "first-admin.txt"), "w", encoding="utf-8") as _f:
            _f.write("用户名: cyz\n密码: " + _first_pwd + "\n（登录后请立刻改密码）\n")
        store.event("auth", "已创建首个 super 账号 cyz")
except Exception as _e:
    store.event("auth", "创建初始账号失败: " + str(_e))


# ---------------- manifest ----------------

def _manifest() -> dict[str, Any] | None:
    if not os.path.isfile(MANIFEST_PATH):
        return None
    with open(MANIFEST_PATH, "r", encoding="utf-8") as f:
        return json.load(f)


def _manifest_save(m: dict[str, Any]) -> None:
    tmp = MANIFEST_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(m, f, ensure_ascii=False, indent=2)
    os.replace(tmp, MANIFEST_PATH)


def _rollout(m: dict[str, Any]) -> dict[str, Any]:
    r = m.get("rollout")
    if isinstance(r, dict):
        return {"mode": r.get("mode", "all"), "percent": int(r.get("percent", 100)),
                "allowlist": r.get("allowlist") or []}
    if isinstance(r, str):
        return {"mode": "all" if r == "all" else "percent", "percent": 100 if r == "all" else 5,
                "allowlist": []}
    return {"mode": "all", "percent": 100, "allowlist": []}


def visible_to(device_id: str, m: dict[str, Any]) -> bool:
    r = _rollout(m)
    if device_id in r["allowlist"]:
        return True
    if r["mode"] == "all":
        return True
    if r["mode"] == "percent":
        bucket = int(hashlib.sha256(device_id.encode("utf-8")).hexdigest()[:8], 16) % 100
        return bucket < r["percent"]
    return False


# ---------------- 鉴权 ----------------

def _admin_token() -> str:
    token = os.environ.get("GTA6_ADMIN_TOKEN", "").strip()
    if token:
        return token
    path = os.path.join(DATA_DIR, ".admin_token")
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as f:
            return f.read().strip()
    return ""


ROLE_RANK = {"maintainer": 1, "admin": 2, "super": 3}


def _resolve_user(x_admin_token: str | None, x_session: str | None,
                  authorization: str | None) -> dict[str, Any]:
    """老的管理 token 视为 super（给脚本用）；否则要求登录会话。"""
    expected = _admin_token()
    if x_admin_token and expected and secrets.compare_digest(x_admin_token, expected):
        return {"username": "root-token", "role": "super", "id": 0}
    token = (x_session or "").strip()
    if not token and authorization and authorization.lower().startswith("bearer "):
        token = authorization[7:].strip()
    user = store.session_user(token) if token else None
    if not user:
        raise HTTPException(status_code=401, detail="需要登录")
    return user


def require_admin(x_admin_token: str | None, x_session: str | None = None,
                  min_role: str = "admin", authorization: str | None = None) -> dict[str, Any]:
    user = _resolve_user(x_admin_token, x_session, authorization)
    if ROLE_RANK.get(user["role"], 0) < ROLE_RANK.get(min_role, 99):
        raise HTTPException(status_code=403, detail="权限不足（需要 " + min_role + "）")
    return user


def _auth(device_id: str, token: str) -> None:
    if not store.auth(device_id, token):
        raise HTTPException(status_code=401, detail="设备未注册或 token 不对")


# ---------------- 模型 ----------------

class RegisterIn(BaseModel):
    fingerprint: str
    client_ver: str | None = None
    payload_ver: str | None = None
    code: str | None = None
    platform: str | None = None
    gpu: str | None = None
    host: str | None = None
    cpu: str | None = None
    ram_mb: int | None = None


class ClaimIn(BaseModel):
    device_id: str
    token: str
    cur_ver: str | None = None


class ProgressIn(BaseModel):
    device_id: str
    token: str
    lease: str
    done: int = 0
    total: int = 0


class ReportIn(BaseModel):
    device_id: str
    token: str
    kind: str
    version: str | None = None
    ok: bool = True
    detail: str | None = None
    summary: str | None = None
    lease: str | None = None
    client_ver: str | None = None
    payload_ver: str | None = None
    gpu: str | None = None
    cpu: str | None = None
    ram_mb: int | None = None
    duration_s: float | None = None
    os_name: str | None = None
    shell: str | None = None


class BoostIn(BaseModel):
    boost: bool = True


class ExtractIn(BaseModel):
    device_id: str
    token: str
    phase: str
    percent: int = 0
    file: str | None = None


class HeartbeatIn(BaseModel):
    device_id: str
    token: str
    running: bool = True
    client_ver: str | None = None
    payload_ver: str | None = None
    shell: str | None = None


class RolloutIn(BaseModel):
    mode: str
    percent: int = 100
    allowlist: list[str] = []


class DiagIn(BaseModel):
    device_id: str
    token: str
    gz_b64: str
    meta: dict[str, Any] = {}


class RebindIn(BaseModel):
    device_id: str
    token: str
    code: str

# ---------------- 客户端接口 ----------------

@app.get("/health")
def health():
    m = _manifest()
    return {"ok": True, "latest": (m or {}).get("latest"), "time": int(time.time())}


@app.post("/api/probe")
async def api_probe(request: Request):
    """探针硬件上报（公开接口，只记录不下发）。"""
    body = await request.json()
    rid = store.add_probe(
        str(body.get("fingerprint") or "")[:128],
        str(body.get("gpu") or "")[:200],
        str(body.get("vendor") or "")[:16],
        str(body.get("cpu") or "")[:200],
        int(body.get("ram_mb") or 0),
        str(body.get("os") or "")[:64],
    )
    return {"ok": True, "id": rid}


@app.post("/api/check-code")
async def api_check_code(request: Request):
    """探针用：校验激活码能否在本机使用（不创建设备、不消耗码）。"""
    body = await request.json()
    result = store.check_code(str(body.get("code") or ""), str(body.get("fingerprint") or ""))
    return result


@app.post("/api/rebind")
def api_rebind(body: RebindIn):
    """换绑激活码：设备拿自己的旧凭据，把绑定切到一个新的 unused 码。

    旧码保持停用不复活；服务端只做绑定切换，不改停用状态。
    """
    _auth(body.device_id, body.token)
    if not (body.code or "").strip():
        raise HTTPException(status_code=400, detail="激活码为空")
    return store.rebind_code(body.device_id, body.code, actor=body.device_id)


@app.get("/api/entitlement")
def api_entitlement(device_id: str, token: str):
    """按设备查授权状态：客户端重启后靠它判断「激活码是否被停用」。"""
    _auth(device_id, token)
    return store.entitlement(device_id)

@app.post("/api/register")
def api_register(body: RegisterIn):
    if not body.fingerprint.strip():
        raise HTTPException(status_code=400, detail="fingerprint 为空")
    try:
        return store.register(body.fingerprint.strip(), body.client_ver, body.payload_ver,
                              body.platform, body.gpu, body.host, body.code, body.cpu, body.ram_mb)
    except PermissionError as ex:
        raise HTTPException(status_code=403, detail=str(ex))


@app.get("/api/latest")
def api_latest():
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    return m


@app.post("/api/claim")
def api_claim(body: ClaimIn):
    _auth(body.device_id, body.token)
    if store.entitlement(body.device_id).get("state") == "disabled":
        return {"granted": False, "retry_after": ROLLOUT_RETRY, "reason": "disabled"}
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    if m.get("latest") in (m.get("revoked") or []):
        return {"granted": False, "retry_after": ROLLOUT_RETRY, "reason": "revoked"}
    if not visible_to(body.device_id, m):
        return {"granted": False, "retry_after": ROLLOUT_RETRY, "reason": "rollout",
                "rollout": _rollout(m)}
    result = store.claim(body.device_id)
    if result.get("granted"):
        result["manifest"] = m
        # 能力标记：本服务端 /api/progress 对“无字节增长的上报”不刷新 last_progress（纯租约探活安全）。
        # 旧客户端忽略未知字段；新客户端没看到该标记时不发无增长探活，兼容旧服务端。
        result["lease_probe"] = True
    return result


@app.post("/api/extract")
def api_extract(body: ExtractIn):
    """解压进度：面板和后台都能看到进行到哪了。"""
    _auth(body.device_id, body.token)
    return store.set_extract(body.device_id, body.phase, body.percent, body.file)


@app.post("/api/heartbeat")
def api_heartbeat(body: HeartbeatIn):
    """客户端存活上报：程序启动/心跳时 running=True，退出前 running=False。"""
    _auth(body.device_id, body.token)
    return store.heartbeat(body.device_id, body.running, body.client_ver, body.payload_ver,
                           body.shell)


@app.post("/api/progress")
def api_progress(body: ProgressIn):
    _auth(body.device_id, body.token)
    return store.progress(body.device_id, body.lease, body.done, body.total)


@app.post("/api/report")
def api_report(body: ReportIn):
    _auth(body.device_id, body.token)
    store.report(body.device_id, body.kind, body.version, body.ok, body.detail, body.summary,
                 body.client_ver, body.payload_ver, body.gpu, body.duration_s, body.os_name,
                 body.cpu, body.ram_mb, body.shell)
    return {"ok": True}


@app.get("/api/pending")
def api_pending(device_id: str, token: str):
    _auth(device_id, token)
    return {"items": store.pending(device_id)}


@app.post("/api/ack")
def api_ack(payload: dict):
    device_id = payload.get("device_id", "")
    token = payload.get("token", "")
    _auth(device_id, token)
    store.ack([int(i) for i in payload.get("ids", [])], device_id)
    return {"ok": True}


@app.post("/api/diag")
def api_diag(body: DiagIn):
    _auth(body.device_id, body.token)
    os.makedirs(DIAG_DIR, exist_ok=True)
    stamp = time.strftime("%Y%m%dT%H%M%S")
    path = os.path.join(DIAG_DIR, body.device_id + "-" + stamp + ".gz")
    raw = base64.b64decode(body.gz_b64)
    with open(path, "wb") as f:
        f.write(raw)
    store.touch_diag(body.device_id)
    store.event("diag", "收到诊断包 " + os.path.basename(path) + "（" + str(len(raw)) + " 字节）", body.device_id)
    return {"ok": True, "stored": os.path.basename(path), "bytes": len(raw)}


# ---------------- 管理接口（只读） ----------------

@app.get("/api/overview")
def api_overview(x_admin_token: str | None = Header(default=None),
                 x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    m = _manifest() or {}
    latest = m.get("latest")
    rate = RATE_KBPS  # 0 = 用实测值
    client_latest = (m.get("client") or {}).get("version")
    data = store.overview(latest, int(m.get("total_bytes") or 0), rate, client_latest)
    data["rollout"] = _rollout(m) if m else {"mode": "all", "percent": 100, "allowlist": []}
    data["client"] = _client_info(m) if m else None
    data["revoked"] = m.get("revoked") or []
    data["shell_split"] = store.shell_split()
    data["codes"] = store.codes_stats()
    return data


@app.get("/api/devices")
def api_devices(q: str | None = None, ver: str | None = None, status: str | None = None,
                page: int = 1, size: int = 20,
                x_admin_token: str | None = Header(default=None),
                x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    m = _manifest() or {}
    return store.devices_page(q, ver, status, max(1, page), min(200, max(1, size)), m.get("latest"),
                              (m.get("client") or {}).get("version"))


@app.get("/api/devices/{device_id}")
def api_device(device_id: str, x_admin_token: str | None = Header(default=None),
               x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    detail = store.device_detail(device_id)
    if detail is None:
        raise HTTPException(status_code=404, detail="设备不存在")
    return detail


BASELINE_FILE = os.path.join(FILES_DIR, "baseline.txt")


def _baseline() -> str:
    try:
        with open(BASELINE_FILE, encoding="utf-8") as f:
            v = f.read().strip()
        if v:
            return v
    except OSError:
        pass
    return "1.2.0"


READONLY_FILES = os.environ.get("GTA6_READONLY_FILES", "") == "1"


def _forbid_if_readonly(what: str) -> None:
    """调试环境可以共用线上的版本文件，所以禁止任何删除动作。"""
    if READONLY_FILES:
        raise HTTPException(status_code=403,
                            detail="调试环境已禁止" + what + "（GTA6_READONLY_FILES=1）")


def _prune_payload(latest: str) -> list[str]:
    """A19：保留最新 3 个版本（latest + 最近两个历史版本）+ 基线，其余删除。"""
    if READONLY_FILES:
        return []
    keep = {latest, _baseline()}
    # 回退 latest-1 / latest-2 时服务端仍要能下载到旧版本文件（原先只留 latest，回退必 404）
    all_dirs = [os.path.basename(d) for d in glob.glob(os.path.join(FILES_DIR, "payload", "*")) if os.path.isdir(d)]
    older = sorted((d for d in all_dirs if d != latest and VERSION_RE.match(d)), reverse=True)
    keep.update(older[:2])
    removed: list[str] = []
    for d in glob.glob(os.path.join(FILES_DIR, "payload", "*")):
        name = os.path.basename(d)
        if name in keep or not os.path.isdir(d):
            continue
        shutil.rmtree(d, ignore_errors=True)
        removed.append(name)
    return removed


def _prune_client(keep_name: str) -> list[str]:
    removed: list[str] = []
    if READONLY_FILES:
        return removed
    for f in glob.glob(os.path.join(FILES_DIR, "client", "*.exe")):
        if os.path.basename(f) != keep_name:
            try:
                os.remove(f)
                removed.append(os.path.basename(f))
            except OSError:
                pass
    return removed


def _client_info(m: dict[str, Any]) -> dict[str, Any]:
    info = m.get("client") or {}
    url = info.get("url") or ""
    name = url.rsplit("/", 1)[-1] if url else "GTA6Box.exe"
    path = os.path.join(FILES_DIR, "client", name)
    exists = os.path.isfile(path)
    all_files = sorted(glob.glob(os.path.join(FILES_DIR, "client", "GTA6Box*.exe")), reverse=True)
    return {
        "version": info.get("version"),
        "declared_size": info.get("size"),
        "declared_sha": info.get("sha256"),
        "url": (info.get("url") or ("/c/" + name)),
        "name": name,
        "kept_files": [os.path.basename(f) for f in all_files],
        "file_exists": exists,
        "file_size": os.path.getsize(path) if exists else 0,
        "file_mtime": time.strftime("%m-%d %H:%M", time.localtime(os.path.getmtime(path))) if exists else None,
        "ok": bool(exists and info.get("size") and os.path.getsize(path) == int(info.get("size"))),
    }


@app.get("/api/versions")
def api_versions(x_admin_token: str | None = Header(default=None),
                 x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    m = _manifest() or {}
    counts = store.versions_counts()
    items = []
    for d in sorted(glob.glob(os.path.join(FILES_DIR, "payload", "*")), reverse=True):
        v = os.path.basename(d)
        files = []
        for root, _, names in os.walk(d):
            for n in names:
                files.append(os.path.join(root, n))
        size = sum(os.path.getsize(f) for f in files if os.path.isfile(f))
        manifest_ver = m.get("files") or []
        items.append({
            "version": v,
            "files": len(files),
            "bytes": size,
            "devices": counts.get(v, 0),
            "latest": v == m.get("latest"),
            "revoked": v in (m.get("revoked") or []),
            "mtime": time.strftime("%m-%d %H:%M", time.localtime(os.path.getmtime(d))),
        })
    return {"latest": m.get("latest"), "revoked": m.get("revoked") or [], "items": items,
            "client": _client_info(m) if m else None}


@app.get("/api/events")
def api_events(level: str | None = None, device: str | None = None, page: int = 1, size: int = 50,
               x_admin_token: str | None = Header(default=None),
               x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    return store.events_page(level, device, max(1, page), min(200, max(1, size)))


@app.get("/api/health/full")
def api_health_full():
    m = _manifest()
    disk = shutil.disk_usage(FILES_DIR if os.path.isdir(FILES_DIR) else ".")
    db_path = store.DB_PATH
    payload_dirs = glob.glob(os.path.join(FILES_DIR, "payload", "*"))
    diag = glob.glob(os.path.join(DIAG_DIR, "*.gz"))
    return {
        "ok": True,
        "manifest": m is not None,
        "latest": (m or {}).get("latest"),
        "files": len((m or {}).get("files") or []),
        "payload_versions": len(payload_dirs),
        "diag_count": len(diag),
        "disk_free": disk.free,
        "disk_total": disk.total,
        "db_bytes": os.path.getsize(db_path) if os.path.isfile(db_path) else 0,
        "uptime_seconds": round(time.time() - _STARTED),
        "rate_kbps": RATE_KBPS,
        "admin_configured": bool(_admin_token()),
    }


@app.get("/api/status")
def api_status():
    data = store.snapshot()
    m = _manifest()
    data["latest"] = (m or {}).get("latest")
    data["total_bytes"] = (m or {}).get("total_bytes")
    return data


# ---------------- 管理接口（写，需要 token） ----------------

@app.post("/api/rollout")
def api_rollout(body: RolloutIn, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    old = _rollout(m)
    m["rollout"] = {"mode": body.mode, "percent": max(0, min(100, body.percent)),
                    "allowlist": body.allowlist}
    _manifest_save(m)
    store.event("rollout", "灰度 " + old["mode"] + "/" + str(old["percent"]) + "% -> "
                + body.mode + "/" + str(body.percent) + "%")
    return {"ok": True, "rollout": m["rollout"]}


@app.post("/api/admin/shell-rollout")
def api_shell_rollout(body: RolloutIn, x_admin_token: str | None = Header(default=None),
                      x_session: str | None = Header(default=None)):
    """壳灰度：写 manifest.client.wpf_rollout，客户端按同一套 sha256 分桶决定是否换 WPF 壳。

    客户端规则：本地开关 GTA6BOX_NEW_UI=1 且服务端分桶命中，才换壳；任一方都能单独关掉。
    """
    require_admin(x_admin_token, x_session, "admin")
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    c = m.get("client") or {}
    old = c.get("wpf_rollout") or {"mode": "all", "percent": 0, "allowlist": []}
    c["wpf_rollout"] = {"mode": body.mode, "percent": max(0, min(100, body.percent)),
                        "allowlist": body.allowlist}
    m["client"] = c
    _manifest_save(m)
    store.event("shell_rollout", "壳灰度 " + old.get("mode", "?") + "/" + str(old.get("percent", 0))
                + "% -> " + body.mode + "/" + str(body.percent) + "%")
    return {"ok": True, "wpf_rollout": c["wpf_rollout"]}


@app.post("/api/versions/{version}/revoke")
def api_revoke(version: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    revoked = list(m.get("revoked") or [])
    if version not in revoked:
        revoked.append(version)
    m["revoked"] = revoked
    _manifest_save(m)
    store.event("revoke", "撤销版本 " + version)
    return {"ok": True, "revoked": revoked}


@app.post("/api/versions/{version}/unrevoke")
def api_unrevoke(version: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=503, detail="还没发布任何版本")
    revoked = [v for v in (m.get("revoked") or []) if v != version]
    m["revoked"] = revoked
    _manifest_save(m)
    store.event("unrevoke", "恢复版本 " + version)
    return {"ok": True, "revoked": revoked}


@app.post("/api/devices/{device_id}/retry")
def api_retry(device_id: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    if store.device_detail(device_id) is None:
        raise HTTPException(status_code=404, detail="设备不存在")
    iid = store.enqueue(device_id, "retry")
    return {"ok": True, "instruction": iid}


class ParamsIn(BaseModel):
    params: dict[str, str] = {}


@app.get("/api/admin/devices/{device_id}/params")
def api_get_params(device_id: str, x_admin_token: str | None = Header(default=None),
                   x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    return {"ok": True, "device": device_id, "params": store.get_device_params(device_id)}


@app.post("/api/admin/devices/{device_id}/params")
def api_set_params(device_id: str, body: ParamsIn, x_admin_token: str | None = Header(default=None),
                   x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    return {"ok": True, "device": device_id, "params": store.set_device_params(device_id, body.params)}


@app.post("/api/devices/{device_id}/diag")
def api_diag_request(device_id: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    if store.device_detail(device_id) is None:
        raise HTTPException(status_code=404, detail="设备不存在")
    iid = store.enqueue(device_id, "diag")
    return {"ok": True, "instruction": iid}


@app.get("/api/diag/{device_id}")
def api_diag_get(device_id: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    files = sorted(glob.glob(os.path.join(DIAG_DIR, device_id + "-*.gz")), reverse=True)
    if not files:
        raise HTTPException(status_code=404, detail="还没有诊断包")
    return FileResponse(files[0], media_type="application/gzip",
                        filename=os.path.basename(files[0]))


def _sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _clone_payload(src_dir: str, dst_dir: str) -> int:
    """把某个游戏层版本克隆成同内容的新版本目录（优先硬链接，失败才复制）。"""
    count = 0
    for root, _dirs, names in os.walk(src_dir):
        rel = os.path.relpath(root, src_dir)
        out_root = dst_dir if rel == "." else os.path.join(dst_dir, rel)
        os.makedirs(out_root, exist_ok=True)
        for n in names:
            src = os.path.join(root, n)
            out = os.path.join(out_root, n)
            try:
                os.link(src, out)
            except OSError:
                shutil.copy2(src, out)
            count += 1
    return count


VERSION_RE = re.compile(r"^\d{4}\.\d{2}\.\d{2}\.\d{4}$")


def _safe_version(version: str) -> str:
    v = (version or "").strip()
    if not v:
        v = time.strftime("%Y.%m.%d.%H%M")
    if not VERSION_RE.match(v):
        raise HTTPException(status_code=400, detail="版本号必须是 YYYY.MM.DD.HHmm，例如 2026.12.05.2238")
    try:
        time.strptime(v, "%Y.%m.%d.%H%M")
    except ValueError:
        raise HTTPException(status_code=400, detail="版本号里的时间不合法: " + v)
    return v


def _rebuild_manifest(version: str, client: dict | None, x_session: str | None = Header(default=None)) -> dict:
    payload = os.path.join(FILES_DIR, "payload", version)
    files: list[dict[str, Any]] = []
    total = 0
    for root, _dirs, names in os.walk(payload):
        for n in names:
            full = os.path.join(root, n)
            rel = os.path.relpath(full, payload).replace(os.sep, "/")
            if rel.lower().endswith(EXCLUDE_EXT) or rel in EXCLUDE_REL:
                continue
            if rel == "payload.zip" or (rel.startswith("payload-") and rel.endswith(".zip")):
                # 压缩包单独作为 archive/variants 下发，不进逐文件清单
                continue
                continue
            size = os.path.getsize(full)
            files.append({"path": rel, "size": size, "sha256": _sha256_file(full),
                          "url": PUBLIC_BASE + "/f/" + version + "/" + rel,
                          "optional": rel.lower().startswith("nvidia-sdk/")})
            total += size
    files.sort(key=lambda x: x["path"])
    m: dict[str, Any] = {"schema": 1, "latest": version,
                         "rollout": {"mode": "all", "percent": 100, "allowlist": []},
                         "revoked": [], "total_bytes": total, "files": files}
    # 压缩包模式：客户端整包下载后本地解压，省一半带宽
    # 按显卡厂商分包：payload.zip（NVIDIA，默认）、payload-amd.zip（AMD）
    variants: dict[str, Any] = {}
    for variant, name in (("nvidia", "payload.zip"), ("amd", "payload-amd.zip")):
        path = os.path.join(payload, name)
        if os.path.isfile(path):
            entry = {
                "size": os.path.getsize(path),
                "sha256": _sha256_file(path),
                "url": PUBLIC_BASE + "/f/" + version + "/" + name,
            }
            variants[variant] = entry
            if variant == "nvidia":
                m["archive"] = entry
    if variants:
        m["mode"] = "archive"
        m["variants"] = variants
    else:
        m["mode"] = "files"
    if client:
        m["client"] = client
    return m


async def _stream_to_file(request: Request, path: str, limit: int) -> int:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    size = 0
    with open(path, "wb") as f:
        async for chunk in request.stream():
            size += len(chunk)
            if size > limit:
                f.close()
                try:
                    os.remove(path)
                except OSError:
                    pass
                raise HTTPException(status_code=413, detail="文件太大")
            f.write(chunk)
    return size


@app.post("/api/admin/upload/client")
async def api_upload_client(request: Request, version: str | None = None,
                            x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    """浏览器/脚本直接 POST 客户端 exe 的原始字节。"""
    require_admin(x_admin_token, x_session, "admin")
    ver = _safe_version(version or "")
    name = "GTA6Box-" + ver + ".exe"
    target = os.path.join(FILES_DIR, "client", name)
    tmp = target + ".uploading"
    size = await _stream_to_file(request, tmp, 512 * 1024 * 1024)
    if size < 1024 * 1024:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise HTTPException(status_code=400, detail="文件太小，看起来不是客户端 exe")
    os.replace(tmp, target)
    m = _manifest()
    if m is None:
        raise HTTPException(status_code=400, detail="还没有发布过 payload，先传 payload 再传客户端")
    m["client"] = {"version": ver, "url": PUBLIC_BASE + "/c/" + name,
                   "sha256": _sha256_file(target), "size": size}
    _manifest_save(m)
    # 注意：这里不再把游戏层推到同号版本。
    # 以前每发一次客户端就把 latest 推高，导致所有设备瞬间显示「待更新」，
    # 覆盖率也会被清零。客户端版本只管客户端。
    store.event("upload", "客户端更新到 " + ver + "（游戏层仍为 " + str(m.get("latest")) + "）")

    # 只清理旧客户端文件；游戏层跟客户端版本无关，绝不能在这里 prune
    # （之前就是用客户端版本号去 prune，把正在用的 payload 目录删掉了）
    dropped_clients = _prune_client(name)
    if dropped_clients:
        store.event("prune", "按策略删除旧客户端: " + ", ".join(dropped_clients))

    kicked = store.enqueue_all("retry")
    store.event("upload", "上传客户端 " + ver + "（" + str(size) + " 字节），已通知 " + str(kicked) + " 台设备")
    return {"ok": True, "version": ver, "name": name, "size": size, "removed": dropped_clients,
            "kicked": kicked}


@app.post("/api/admin/upload/payload-archive")
async def api_upload_payload_archive(request: Request, version: str | None = None,
                                     variant: str = "nvidia",
                                     x_admin_token: str | None = Header(default=None),
                                     x_session: str | None = Header(default=None)):
    """上传运行环境压缩包。

    variant=nvidia：解包成目录（供逐文件校验/回滚），并保留 payload.zip；
    variant=amd   ：只保留 payload-amd.zip，不解包、不覆盖 nvidia 的目录。
    """
    require_admin(x_admin_token, x_session, "admin")
    ver = _safe_version(version or "")
    dest = os.path.join(FILES_DIR, "payload", ver)
    tmp_zip = os.path.join(DATA_DIR, "upload-payload.zip")
    size = await _stream_to_file(request, tmp_zip, 1024 * 1024 * 1024)
    try:
        if not zipfile.is_zipfile(tmp_zip):
            raise HTTPException(status_code=400, detail="不是有效的 zip")
        os.makedirs(dest, exist_ok=True)
        if variant == "nvidia":
            # 只有 NVIDIA 包负责解包（目录内容以它为准）
            for name in list(os.listdir(dest)):
                full = os.path.join(dest, name)
                if os.path.isdir(full):
                    shutil.rmtree(full)
                elif name != "payload-amd.zip":
                    os.remove(full)
            base_real = os.path.realpath(dest)
            with zipfile.ZipFile(tmp_zip) as z:
                for name in z.namelist():
                    if name.endswith("/"):
                        continue
                    out = os.path.realpath(os.path.join(dest, name))
                    if not out.startswith(base_real + os.sep):
                        raise HTTPException(status_code=400, detail="zip 里有非法路径: " + name)
                    os.makedirs(os.path.dirname(out), exist_ok=True)
                    with z.open(name) as src, open(out, "wb") as out_file:
                        shutil.copyfileobj(src, out_file)
            shutil.copyfile(tmp_zip, os.path.join(dest, "payload.zip"))
        else:
            zip_name = "payload-" + variant + ".zip"
            shutil.copyfile(tmp_zip, os.path.join(dest, zip_name))
    finally:
        try:
            os.remove(tmp_zip)
        except OSError:
            pass

    old = _manifest() or {}
    m = _rebuild_manifest(ver, old.get("client"))
    m["rollout"] = {"mode": "all", "percent": 100, "allowlist": []}
    _manifest_save(m)
    dropped = _prune_payload(ver)
    a = m.get("archive") or {}
    kicked = store.enqueue_all("retry")
    store.event("upload", "上传运行环境 " + ver + "（variant=" + variant + ", zip " + str(a.get("size")) + "），已通知 " + str(kicked) + " 台设备")
    return {"ok": True, "version": ver, "variant": variant, "mode": m.get("mode"),
            "files": len(m["files"]), "bytes": m["total_bytes"], "archive": a,
            "removed": dropped, "kicked": kicked}

@app.post("/api/admin/upload/payload")
async def api_upload_payload(request: Request, version: str | None = None,
                             x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    """POST 一个 zip（payload 根目录打包），服务端解包 + 重算 manifest。"""
    require_admin(x_admin_token, x_session, "admin")
    ver = _safe_version(version or "")
    dest = os.path.join(FILES_DIR, "payload", ver)
    zip_path = os.path.join(DATA_DIR, "upload-payload.zip")
    size = await _stream_to_file(request, zip_path, 2 * 1024 * 1024 * 1024)
    try:
        if not zipfile.is_zipfile(zip_path):
            raise HTTPException(status_code=400, detail="不是有效的 zip")
        os.makedirs(dest, exist_ok=True)
        base_real = os.path.realpath(dest)
        with zipfile.ZipFile(zip_path) as z:
            for name in z.namelist():
                if name.endswith("/"):
                    continue
                out = os.path.realpath(os.path.join(dest, name))
                if not out.startswith(base_real + os.sep):
                    raise HTTPException(status_code=400, detail="zip 里有非法路径: " + name)
                os.makedirs(os.path.dirname(out), exist_ok=True)
                with z.open(name) as src, open(out, "wb") as out_file:
                    shutil.copyfileobj(src, out_file)
    finally:
        try:
            os.remove(zip_path)
        except OSError:
            pass

    old = _manifest() or {}
    m = _rebuild_manifest(ver, old.get("client"))
    _manifest_save(m)
    dropped = _prune_payload(ver)
    if dropped:
        store.event("prune", "按策略删除旧游戏层: " + ", ".join(dropped))

    store.event("upload", "上传 payload " + ver + "（" + str(len(m["files"])) + " 文件 / "
                + str(m["total_bytes"]) + " 字节, zip " + str(size) + "）")
    return {"ok": True, "version": ver, "files": len(m["files"]), "bytes": m["total_bytes"],
            "removed": dropped}


class CodesIn(BaseModel):
    count: int = 1
    note: str | None = None


@app.get("/api/admin/codes")
def api_codes(q: str | None = None, sort: str = "used", status: str | None = None,
              x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    items = store.codes_list(q, sort=sort, status=status)
    used = sum(1 for i in items if i.get("device_id"))
    return {"ok": True, "stats": store.codes_stats(), "items": items, "used": used}


@app.post("/api/admin/codes")
def api_codes_generate(body: CodesIn, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    n = max(1, min(200, int(body.count)))
    made = store.codes_generate(n, body.note)
    store.event("codes", "生成激活码 " + str(len(made)) + " 个（" + (body.note or "无备注") + "）")
    return {"ok": True, "codes": made}


@app.post("/api/admin/codes/{code}/unbind")
def api_code_unbind(code: str, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    ok = store.code_unbind(code)
    if ok:
        store.event("codes", "解绑激活码 " + code)
    return {"ok": ok, "code": code}


@app.post("/api/admin/codes/{code}/disable")
def api_code_disable(code: str, disabled: bool = True, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    ok = store.code_disable(code, disabled)
    if ok:
        store.event("codes", ("停用" if disabled else "启用") + "激活码 " + code)
    return {"ok": ok, "code": code, "disabled": disabled}


@app.get("/api/admin/codes/export")
def api_codes_export(x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    rows = store.codes_list(None, limit=100000)
    buf = io.StringIO()
    w = csv.writer(buf)
    w.writerow(["激活码", "生成时间", "使用时间", "绑定设备", "备注", "状态"])
    for r in rows:
        w.writerow([r["code"],
                    time.strftime("%Y-%m-%d %H:%M", time.localtime(r["created_at"])),
                    time.strftime("%Y-%m-%d %H:%M", time.localtime(r["used_at"])) if r["used_at"] else "",
                    r["device_id"] or "",
                    r["note"] or "",
                    "停用" if r["disabled"] else ("已使用" if r["device_id"] else "未使用")])
    data = "\ufeff" + buf.getvalue()
    return Response(content=data.encode("utf-8"), media_type="text/csv; charset=utf-8",
                    headers={"Content-Disposition": 'attachment; filename="gta6-codes.csv"'})


@app.get("/api/admin/queue")
def api_queue(x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    m = _manifest()
    return {"ok": True, "latest": (m or {}).get("latest"), **store.queue_list((m or {}).get("latest"))}


@app.post("/api/admin/devices/{device_id}/boost")
def api_boost(device_id: str, body: BoostIn,
              x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    return store.set_boost(device_id, body.boost, actor="admin")


@app.delete("/api/admin/devices/{device_id}")
def api_delete_device(device_id: str, unbind: bool = True,
                      x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    result = store.delete_device(device_id, unbind)
    if result["ok"]:
        store.event("device", "删除设备 " + device_id
                    + ("（释放激活码: " + ", ".join(result["unbound"]) + "）" if result["unbound"] else ""))
    return result


@app.get("/api/admin/cleanup-guard")
def api_cleanup_guard(x_admin_token: str | None = Header(default=None),
                      x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    return {"readonly_files": READONLY_FILES}


@app.post("/api/admin/prune")
def api_prune(x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "super")
    m = _manifest() or {}
    latest = m.get("latest") or ""
    url = ((m.get("client") or {}).get("url") or "").rsplit("/", 1)[-1]
    if READONLY_FILES:
        return {"ok": True, "skipped": True, "reason": "调试环境禁止删除版本文件",
                "latest": latest, "baseline": _baseline(),
                "removed_payload": [], "removed_client": []}
    dropped_payloads = _prune_payload(latest) if latest else []
    dropped_clients = _prune_client(url) if url else []
    store.event("prune", "手动清理: payload=" + (", ".join(dropped_payloads) or "无")
                + " client=" + (", ".join(dropped_clients) or "无"))
    return {"ok": True, "latest": latest, "baseline": _baseline(),
            "removed_payload": dropped_payloads, "removed_client": dropped_clients}


@app.post("/api/admin/purge")
def api_purge(body: dict | None = None, x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    """清理历史上报（测试数据/陈旧记录），days<=0 表示全清。"""
    require_admin(x_admin_token, x_session, "super")
    days = int((body or {}).get("days", 7))
    cutoff = time.time() - days * 86400 if days > 0 else time.time() + 1
    deleted = store.purge_reports(cutoff)
    store.event("purge", "清理上报 " + str(deleted) + " 条")
    return {"ok": True, "deleted": deleted}


@app.post("/api/slot/release")
def api_slot_release(x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "admin")
    store.release_slot()
    return {"ok": True}


# ---------------- 文件分发（Range） ----------------

def _iter_range(path: str, start: int, end: int, chunk: int = 1 << 20,
                limited: bool = True) -> Iterator[bytes]:
    with open(path, "rb") as f:
        f.seek(start)
        remaining = end - start + 1
        began = time.monotonic()
        sent = 0
        while remaining > 0:
            data = f.read(min(chunk, remaining))
            if not data:
                break
            remaining -= len(data)
            sent += len(data)
            if limited and RATE_KBPS > 0:
                want = sent / (RATE_KBPS * 1024.0)
                slack = want - (time.monotonic() - began)
                if slack > 0:
                    time.sleep(slack)
            yield data


@app.get("/c/{name}")
def api_client_file(name: str, request: Request):
    """客户端自身的新版本（files/client/<name>）。"""
    base = os.path.realpath(os.path.join(FILES_DIR, "client"))
    target = os.path.realpath(os.path.join(base, name))
    if not target.startswith(base + os.sep) or not os.path.isfile(target):
        raise HTTPException(status_code=404, detail="文件不存在")
    # 客户端自身不限速：67 MB 若按 413 KB/s 要 165 秒，旧客户端 60 秒就超时了
    return _send_file(target, request, limited=False)


def _require_device(request: Request) -> None:
    """只有已注册且未停用的设备能下载游戏层文件，防止链接被直接转发。"""
    device_id = (request.headers.get("x-device-id") or "").strip()
    token = (request.headers.get("x-device-token") or "").strip()
    if not device_id or not token:
        raise HTTPException(status_code=401, detail="需要设备授权（未登记的设备不能下载）")
    if not store.auth(device_id, token):
        raise HTTPException(status_code=403, detail="设备未授权或已失效")
    if store.entitlement(device_id).get("state") == "disabled":
        raise HTTPException(status_code=403, detail="设备授权已停用")


@app.get("/f/{version}/{name:path}")
def api_file(version: str, name: str, request: Request):
    version = _safe_version(version)
    # 只有已注册设备能下载，链接被转发也没用
    _require_device(request)
    base = os.path.realpath(os.path.join(FILES_DIR, "payload", version))
    target = os.path.realpath(os.path.join(base, name))
    if not target.startswith(base + os.sep) and target != base:
        raise HTTPException(status_code=400, detail="路径非法")
    if not os.path.isfile(target):
        raise HTTPException(status_code=404, detail="文件不存在")
    return _send_file(target, request)


def _send_file(target: str, request: Request, limited: bool = True):
    size = os.path.getsize(target)
    range_header = request.headers.get("range", "")
    start, end, has_range = 0, size - 1, False
    if range_header.startswith("bytes="):
        spec = range_header[6:].split(",")[0].strip()
        left, _, right = spec.partition("-")
        if left.strip().isdigit():
            start = int(left.strip())
        if right.strip().isdigit():
            end = min(int(right.strip()), size - 1)
        has_range = True
    if start >= size or end < start:
        raise HTTPException(status_code=416, detail="Range 超出文件大小")

    headers = {"Accept-Ranges": "bytes", "Content-Length": str(end - start + 1)}
    if has_range:
        headers["Content-Range"] = "bytes " + str(start) + "-" + str(end) + "/" + str(size)
        return StreamingResponse(_iter_range(target, start, end, limited=limited), status_code=206, headers=headers,
                                 media_type="application/octet-stream")
    return StreamingResponse(_iter_range(target, 0, size - 1, limited=limited), status_code=200, headers=headers,
                             media_type="application/octet-stream")


# ---------------- 管理页面 ----------------

@app.get("/", response_class=HTMLResponse)
def root_info():
    """公开前缀的根：不暴露控制台，只回最基本信息。"""
    m = _manifest() or {}
    return HTMLResponse(
        "<!doctype html><meta charset=utf-8><title>GTA6Box</title>"
        "<body style='font-family:system-ui;padding:40px;color:#334155'>"
        "<h3>GTA6Box 更新服务</h3><p>latest=" + str(m.get("latest")) + "</p>"
        "<p>官网：<a href='/gta6box/'>/gta6box/</a></p></body>")


# /ui 专用禁缓存头。只给后台页面用：浏览器不缓存，后台改一行刷一下就能看到。
# 分发路径（/c/ 壳、/f/ 包）绝对不能带这几个头，否则 Accept-Ranges 断点续传
# 与 CDN 缓存全部作废。
_NO_CACHE = {
    "Cache-Control": "no-store, no-cache, must-revalidate, max-age=0",
    "Pragma": "no-cache",
    "Expires": "0",
}


@app.get("/ui", response_class=HTMLResponse)
def dashboard():
    """后台页面：每次请求现读磁盘，并且禁止浏览器/代理缓存。

    不加这几个头，浏览器会一直拿缓存渲染旧页面（表头、版本列、文案全是旧的），
    必须人肉 Ctrl+Shift+R 才更新，看起来像"改了没生效"。
    """
    path = os.path.join(WEB_DIR, "dashboard.html")
    if not os.path.isfile(path):
        return HTMLResponse("<h1>dashboard.html 缺失</h1>", status_code=500,
                            headers=_NO_CACHE)
    with open(path, "r", encoding="utf-8") as f:
        return HTMLResponse(f.read(), headers=_NO_CACHE)


class LoginIn(BaseModel):
    username: str
    password: str


class UserIn(BaseModel):
    username: str
    password: str
    role: str = "admin"


class RoleIn(BaseModel):
    role: str


class PasswordIn(BaseModel):
    password: str


@app.post("/api/auth/login")
def api_login(body: LoginIn, request: Request):
    ip = request.client.host if request.client else None
    u = store.user_login(body.username, body.password, ip)
    if not u:
        raise HTTPException(status_code=401, detail="用户名或密码不对")
    store.event("auth", u["username"] + " 登录（" + u["role"] + "）")
    return u


@app.post("/api/auth/logout")
def api_logout(x_session: str | None = Header(default=None)):
    if x_session:
        store.user_logout(x_session)
    return {"ok": True}


@app.get("/api/auth/me")
def api_me(x_admin_token: str | None = Header(default=None),
           x_session: str | None = Header(default=None),
           authorization: str | None = Header(default=None)):
    user = _resolve_user(x_admin_token, x_session, authorization)
    return {"username": user["username"], "role": user["role"]}


class PwdChangeIn(BaseModel):
    old: str
    new: str


@app.post("/api/auth/password")
def api_change_my_password(body: PwdChangeIn, x_admin_token: str | None = Header(default=None),
                           x_session: str | None = Header(default=None)):
    user = _resolve_user(x_admin_token, x_session, None)
    if user.get("id") == 0:
        raise HTTPException(status_code=400, detail="这是脚本 token，没有密码可改")
    if len(body.new) < 6:
        raise HTTPException(status_code=400, detail="新密码至少 6 位")
    if not store.user_change_password(user["username"], body.old, body.new):
        raise HTTPException(status_code=403, detail="原密码不对")
    store.event("auth", user["username"] + " 修改了自己的密码")
    return {"ok": True}


@app.get("/api/compat")
def api_compat(gpu: str | None = None):
    """客户端启动前自检：这个显卡型号在别人机器上跑得怎么样。"""
    return {"ok": True, "items": store.compat_stats(),
            "mine": store.compat_for((gpu or "").strip()) if gpu else None}


@app.get("/api/admin/compat")
def api_admin_compat(x_admin_token: str | None = Header(default=None),
                     x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "maintainer")
    return {"ok": True, "items": store.compat_stats()}


@app.get("/api/admin/users")
def api_users(x_admin_token: str | None = Header(default=None),
              x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "super")
    return {"ok": True, "items": store.users_list()}


@app.post("/api/admin/users")
def api_user_add(body: UserIn, x_admin_token: str | None = Header(default=None),
                 x_session: str | None = Header(default=None)):
    user = require_admin(x_admin_token, x_session, "super")
    try:
        created = store.user_add(body.username, body.password, body.role, user["username"])
    except ValueError as ex:
        raise HTTPException(status_code=400, detail=str(ex))
    store.event("auth", "新建账号 " + created["username"] + "（" + created["role"] + "）")
    return {"ok": True, **created}


@app.post("/api/admin/users/{username}/role")
def api_user_role(username: str, body: RoleIn, x_admin_token: str | None = Header(default=None),
                  x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "super")
    try:
        ok = store.user_set_role(username, body.role)
    except ValueError as ex:
        raise HTTPException(status_code=400, detail=str(ex))
    store.event("auth", "改角色 " + username + " -> " + body.role)
    return {"ok": ok}


@app.post("/api/admin/users/{username}/disable")
def api_user_disable(username: str, disabled: bool = True,
                     x_admin_token: str | None = Header(default=None),
                     x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "super")
    ok = store.user_set_disabled(username, disabled)
    store.event("auth", ("停用 " if disabled else "启用 ") + username)
    return {"ok": ok}


@app.delete("/api/admin/users/{username}")
def api_user_delete(username: str, x_admin_token: str | None = Header(default=None),
                    x_session: str | None = Header(default=None)):
    require_admin(x_admin_token, x_session, "super")
    ok = store.user_delete(username)
    store.event("auth", "删除账号 " + username)
    return {"ok": ok}


_STARTED = time.time()
