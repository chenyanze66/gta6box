"""SQLite 存储：设备、名额、上报、事件、指令。管理后台读接口全部从这里取数。"""
from __future__ import annotations

import hashlib
import json
import os
import secrets
import sqlite3
import collections
import time
from contextlib import contextmanager
from typing import Any, Iterator

DB_PATH = os.path.join(os.environ.get("GTA6_DATA_DIR", "data"), "gta6.db")

LEASE_TTL = 600
_RATE_SAMPLES: collections.deque = collections.deque(maxlen=240)  # (时间, 已下字节)
NO_PROGRESS_STEAL = 300
STALLED_HEAD_SECS = 300  # 队头在名额空闲时 5 分钟没动，强制让到队尾
HEAD_IDLE_SKIP = 150   # 队头 150 秒没来要名额就自动轮转到队尾
RETRY_MIN, RETRY_MAX = 60, 180

SCHEMA = """
CREATE TABLE IF NOT EXISTS probes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    fingerprint TEXT,
    gpu TEXT,
    vendor TEXT,
    cpu TEXT,
    ram_mb INTEGER,
    os TEXT,
    client_ver TEXT,
    created_at REAL
);

CREATE TABLE IF NOT EXISTS device_params (
    device TEXT,
    key TEXT,
    value TEXT,
    updated_at REAL,
    PRIMARY KEY (device, key)
);

CREATE TABLE IF NOT EXISTS devices (
    id          TEXT PRIMARY KEY,
    token       TEXT NOT NULL,
    fingerprint TEXT NOT NULL UNIQUE,
    first_seen  REAL NOT NULL,
    last_seen   REAL NOT NULL,
    client_ver  TEXT,
    payload_ver TEXT,
    platform    TEXT,
    gpu         TEXT,
    host        TEXT,
    note        TEXT,
    diag_at     REAL
);
CREATE TABLE IF NOT EXISTS users (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    username     TEXT UNIQUE NOT NULL,
    pwd_hash     TEXT NOT NULL,
    salt         TEXT NOT NULL,
    role         TEXT NOT NULL DEFAULT 'admin',
    created_at   REAL NOT NULL,
    last_login   REAL,
    disabled     INTEGER NOT NULL DEFAULT 0,
    created_by   TEXT
);

CREATE TABLE IF NOT EXISTS sessions (
    token      TEXT PRIMARY KEY,
    user_id    INTEGER NOT NULL,
    created_at REAL NOT NULL,
    expires_at REAL NOT NULL,
    ip         TEXT
);

CREATE TABLE IF NOT EXISTS codes (
    code       TEXT PRIMARY KEY,
    created_at REAL NOT NULL,
    used_at    REAL,
    device_id  TEXT,
    note       TEXT,
    disabled   INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS slot (
    id            INTEGER PRIMARY KEY CHECK (id = 1),
    owner         TEXT,
    lease         TEXT,
    acquired_at   REAL,
    expires_at    REAL,
    last_progress REAL,
    bytes_done    INTEGER DEFAULT 0,
    bytes_total   INTEGER DEFAULT 0
);
CREATE TABLE IF NOT EXISTS reports (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    device     TEXT,
    kind       TEXT,
    version    TEXT,
    ok         INTEGER,
    detail     TEXT,
    summary    TEXT,
    created_at REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS events (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    kind       TEXT NOT NULL,
    detail     TEXT,
    actor      TEXT,
    created_at REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS instructions (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    device     TEXT NOT NULL,
    kind       TEXT NOT NULL,
    created_at REAL NOT NULL,
    done_at    REAL
);
"""


@contextmanager
def db() -> Iterator[sqlite3.Connection]:
    conn = sqlite3.connect(DB_PATH, timeout=30, isolation_level=None)
    conn.row_factory = sqlite3.Row
    try:
        conn.execute("PRAGMA journal_mode=WAL")
        conn.execute("PRAGMA busy_timeout=30000")
        yield conn
    finally:
        conn.close()


def _columns(c: sqlite3.Connection, table: str) -> set[str]:
    return {row[1] for row in c.execute("PRAGMA table_info(" + table + ")")}


def _migrate(c: sqlite3.Connection) -> None:
    """老库升级：CREATE TABLE IF NOT EXISTS 不会补列。"""
    wanted = {
        "devices": {"note": "TEXT", "diag_at": "REAL", "uninstalled_at": "REAL",
                    "app_running": "INTEGER NOT NULL DEFAULT 0", "app_seen": "REAL",
                    "boost": "INTEGER NOT NULL DEFAULT 0", "boost_at": "REAL", "queued_at": "REAL", "last_claim_at": "REAL",
                    "cpu": "TEXT", "ram_mb": "INTEGER", "shell": "TEXT",
                    "extract_phase": "TEXT", "extract_percent": "INTEGER", "extract_file": "TEXT",
                    "extract_at": "REAL"},
        "reports": {"summary": "TEXT", "gpu": "TEXT", "duration_s": "REAL", "os": "TEXT", "shell": "TEXT"},
    }
    for table, cols in wanted.items():
        existing = _columns(c, table)
        for name, ddl in cols.items():
            if name not in existing:
                c.execute("ALTER TABLE " + table + " ADD COLUMN " + name + " " + ddl)
                print("migrated: " + table + "." + name)


def init() -> None:
    os.makedirs(os.path.dirname(DB_PATH) or ".", exist_ok=True)
    with db() as c:
        c.executescript(SCHEMA)
        _migrate(c)
        c.execute("INSERT OR IGNORE INTO slot (id) VALUES (1)")
        c.execute("CREATE INDEX IF NOT EXISTS idx_codes_device ON codes(device_id)")
        c.execute("CREATE INDEX IF NOT EXISTS idx_sessions_user ON sessions(user_id)")


# ---------------- 客户端接口（沿用） ----------------

def _entitlement_disabled(c: sqlite3.Connection, device_id: str) -> bool:
    """与 entitlement(device_id)["state"] == "disabled" 同口径：
    绑定过激活码且全部被停用；没有码记录的历史豁免（legacy）设备不算停用。"""
    rows = c.execute("SELECT disabled FROM codes WHERE device_id=?", (device_id,)).fetchall()
    return bool(rows) and not any(not r["disabled"] for r in rows)


def register(fingerprint: str, client_ver: str | None, payload_ver: str | None,
             platform: str | None, gpu: str | None, host: str | None,
             code: str | None = None, cpu: str | None = None, ram_mb: int | None = None) -> dict[str, Any]:
    now = time.time()
    device_id = "dev_" + hashlib.sha256(fingerprint.encode("utf-8")).hexdigest()[:10]
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        row = c.execute("SELECT * FROM devices WHERE fingerprint = ?", (fingerprint,)).fetchone()
        if not row:
            # 新设备：必须有可用激活码
            normalized = (code or "").strip().upper()
            if not normalized:
                c.execute("ROLLBACK")
                raise PermissionError("需要激活码")
            cr = c.execute("SELECT * FROM codes WHERE code = ?", (normalized,)).fetchone()
            if not cr:
                c.execute("ROLLBACK")
                raise PermissionError("激活码不存在")
            if cr["disabled"]:
                c.execute("ROLLBACK")
                raise PermissionError("激活码已停用")
            if cr["device_id"] and cr["device_id"] != device_id:
                c.execute("ROLLBACK")
                raise PermissionError("激活码已被其他机器使用")
        if row:
            if _entitlement_disabled(c, row["id"]):
                c.execute("ROLLBACK")
                raise PermissionError("激活码已停用")
            c.execute("UPDATE devices SET last_seen=?, client_ver=COALESCE(?,client_ver), "
                      "payload_ver=COALESCE(?,payload_ver), platform=COALESCE(?,platform), "
                      "gpu=COALESCE(?,gpu), host=COALESCE(?,host), "
                      "cpu=COALESCE(?,cpu), ram_mb=COALESCE(?,ram_mb) WHERE id=?",
                      (now, client_ver, payload_ver, platform, gpu, host, cpu, ram_mb, row["id"]))
            c.execute("COMMIT")
            return {"device_id": row["id"], "token": row["token"], "new": False}
        token = secrets.token_hex(16)
        c.execute("INSERT INTO devices (id, token, fingerprint, first_seen, last_seen, client_ver, "
                  "payload_ver, platform, gpu, host, cpu, ram_mb) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
                  (device_id, token, fingerprint, now, now, client_ver, payload_ver, platform, gpu, host,
                   cpu, ram_mb))
        # 绑定激活码（记录谁用的、什么时候）
        c.execute("UPDATE codes SET device_id=?, used_at=COALESCE(used_at, ?) WHERE code=?",
                  (device_id, now, (code or "").strip().upper()))
        c.execute("COMMIT")
        return {"device_id": device_id, "token": token, "new": True}


def check_code(code: str, fingerprint: str) -> dict:
    """探针用：只判断这个激活码在本机能不能用，不创建设备、不绑定。

    返回 state:
      unused      码没用过，可以绑定本机
      same        已绑定本机（重装/换盘），可以直接继续
      bound       已绑定其它机器
      disabled    已停用
      invalid     不存在
    """
    normalized = (code or "").strip().upper()
    if not normalized:
        return {"state": "invalid", "detail": "激活码为空"}
    device_id = "dev_" + hashlib.sha256((fingerprint or "").encode("utf-8")).hexdigest()[:10]
    with db() as c:
        cr = c.execute("SELECT * FROM codes WHERE code = ?", (normalized,)).fetchone()
        if not cr:
            return {"state": "invalid", "detail": "激活码不存在"}
        if cr["disabled"]:
            return {"state": "disabled", "detail": "激活码已停用"}
        if cr["device_id"]:
            if cr["device_id"] == device_id:
                return {"state": "same", "device_id": device_id, "detail": "已绑定本机"}
            return {"state": "bound", "device_id": cr["device_id"], "detail": "已绑定其它机器"}
        return {"state": "unused", "detail": "可用"}


def rebind_code(device_id: str, code: str, actor: str = "client") -> dict[str, Any]:
    """把一台已存在的设备换绑到一个新激活码。

    - 只认 unused 的码：invalid / disabled / bound 一律不绑
    - 旧码保持原状（不改 disabled、不解绑），换绑不等于复活旧码
    - 同一设备重复提交同一码视为幂等（state=same）
    """
    normalized = (code or "").strip().upper()
    now = time.time()
    if not normalized:
        return {"ok": False, "state": "invalid", "detail": "激活码为空"}
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        dev = c.execute("SELECT id FROM devices WHERE id=?", (device_id,)).fetchone()
        if not dev:
            c.execute("ROLLBACK")
            return {"ok": False, "state": "no_device", "detail": "设备未注册"}
        cr = c.execute("SELECT * FROM codes WHERE code=?", (normalized,)).fetchone()
        if not cr:
            c.execute("ROLLBACK")
            return {"ok": False, "state": "invalid", "detail": "激活码不存在"}
        if cr["disabled"]:
            c.execute("ROLLBACK")
            return {"ok": False, "state": "disabled", "detail": "激活码已停用"}
        if cr["device_id"] and cr["device_id"] != device_id:
            c.execute("ROLLBACK")
            return {"ok": False, "state": "bound", "detail": "激活码已被其他机器使用"}
        if cr["device_id"] == device_id:
            c.execute("COMMIT")
            return {"ok": True, "state": "same", "detail": "已绑定本机"}
        old = [r["code"] for r in c.execute(
            "SELECT code FROM codes WHERE device_id=? AND code<>?", (device_id, normalized))]
        c.execute("UPDATE codes SET device_id=?, used_at=COALESCE(used_at, ?) WHERE code=?",
                  (device_id, now, normalized))
        c.execute("COMMIT")
    event("rebind", "设备 " + device_id + " 换绑 " + normalized
          + "（旧码: " + (", ".join(old) or "无") + "）", actor)
    return {"ok": True, "state": "rebound", "device_id": device_id, "code": normalized,
            "previous": old}


def entitlement(device_id: str) -> dict[str, Any]:
    """按设备查授权状态（客户端重启后靠它判断是否被停用）。

    state:
      active    至少有一个未停用的码绑定在本机；或属下面的历史豁免（legacy）
      disabled  绑定在本机的码全部被停用（管理员主动动作）
      none      codes 表没有绑定，devices 表也没有这条记录（真正的未注册设备）

    历史豁免（legacy）
    ------------------
    register() 只在新设备那条路径上写 codes 绑定（第 208-210 行），在"注册必须带码"
    这套逻辑上线之前注册的老设备只写了 devices 表。这些设备 devices 有记录、codes
    一条绑定都没有：旧壳只看 Registered 就放行，新壳严格问本接口就会被判成"从未激活"
    而弹重新激活。

    devices 表里有这条记录本身就能证明它当初是带有效码注册进来的——register() 对新设备
    是强制的（无码 / 码不存在 / 已停用 / 已被别的机器用，一律 PermissionError），所以
    这条豁免不是放宽准入。此类设备返回 legacy=true，与正常激活的设备区分开，
    且 ever_activated 保持 false（它确实没有激活码记录）。

    代价（必须知道）：legacy 设备没有 codes 记录，**无法通过停用某个码来吊销**，
    管理员只能删掉这台设备（delete_device）。
    """
    now = int(time.time())
    with db() as c:
        rows = c.execute("SELECT code, disabled, used_at FROM codes WHERE device_id=? ORDER BY used_at",
                         (device_id,)).fetchall()
        dev = None
        if not rows:
            dev = c.execute("SELECT id, first_seen FROM devices WHERE id=?", (device_id,)).fetchone()
    if not rows:
        if dev is None:
            return {"state": "none", "ever_activated": False, "legacy": False,
                    "active_codes": 0, "disabled_codes": 0, "codes": [],
                    "checked_at": now}
        return {"state": "active", "ever_activated": False, "legacy": True,
                "registered_at": int(dev["first_seen"] or 0),
                "active_codes": 0, "disabled_codes": 0, "codes": [],
                "checked_at": now}
    enabled = [r for r in rows if not r["disabled"]]
    masked = []
    for r in rows:
        k = r["code"]
        masked.append((k[:5] + "-****-****-" + k[-4:]) if len(k) > 9 else k)
    return {"state": "active" if enabled else "disabled",
            "ever_activated": True,
            "legacy": False,
            "active_codes": len(enabled),
            "disabled_codes": len(rows) - len(enabled),
            "codes": masked,
            "checked_at": now}

def add_probe(fingerprint: str, gpu: str, vendor: str, cpu: str, ram_mb: int, os_name: str) -> int:
    """探针上报：只记硬件画像，不建设备、不占激活码。"""
    with db() as c:
        cur = c.execute(
            "INSERT INTO probes (fingerprint, gpu, vendor, cpu, ram_mb, os, created_at) "
            "VALUES (?,?,?,?,?,?,?)",
            (fingerprint, gpu, vendor, cpu, ram_mb, os_name, time.time()))
        return int(cur.lastrowid)


CODE_ALPHABET = "ACDEFGHJKLMNPQRTUVWXY34679"


def _new_code() -> str:
    parts = []
    for _ in range(3):
        parts.append("".join(secrets.choice(CODE_ALPHABET) for _ in range(4)))
    return "GTA6-" + "-".join(parts)


def codes_generate(count: int, note: str | None) -> list[str]:
    now = time.time()
    made: list[str] = []
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        while len(made) < count:
            code = _new_code()
            try:
                c.execute("INSERT INTO codes (code, created_at, note) VALUES (?,?,?)", (code, now, note))
                made.append(code)
            except sqlite3.IntegrityError:
                continue
        c.execute("COMMIT")
    return made


def codes_list(q: str | None = None, limit: int = 500, sort: str = "used",
               status: str | None = None) -> list[dict[str, Any]]:
    sql = "SELECT * FROM codes"
    where: list[str] = []
    args: list[Any] = []
    if q:
        where.append("(code LIKE ? OR device_id LIKE ? OR IFNULL(note,'') LIKE ?)")
        like = "%" + q.strip().upper() + "%"
        args += [like, like, like]
    if status == "used":
        where.append("device_id IS NOT NULL AND device_id <> ''")
    elif status == "free":
        where.append("(device_id IS NULL OR device_id = '') AND IFNULL(disabled,0) = 0")
    elif status == "disabled":
        where.append("IFNULL(disabled,0) = 1")
    if where:
        sql += " WHERE " + " AND ".join(where)
    # used：已绑定设备的排前面（这些才需要维护）；newest：纯按时间
    if sort == "newest":
        sql += " ORDER BY created_at DESC LIMIT ?"
    else:
        sql += (" ORDER BY CASE WHEN device_id IS NOT NULL AND device_id <> '' THEN 0 ELSE 1 END,"
                " CASE WHEN disabled = 1 THEN 1 ELSE 0 END, created_at DESC LIMIT ?")
    args.append(limit)
    with db() as c:
        return [dict(r) for r in c.execute(sql, args)]


ROLES = ("maintainer", "admin", "super")
ROLE_RANK = {"maintainer": 1, "admin": 2, "super": 3}


def _hash(pwd: str, salt: str) -> str:
    return hashlib.pbkdf2_hmac("sha256", pwd.encode("utf-8"), bytes.fromhex(salt), 200_000).hex()


def users_bootstrap() -> str | None:
    """首次启动建一个 super 账号，返回明文密码（只返回一次）。"""
    with db() as c:
        n = c.execute("SELECT COUNT(*) FROM users").fetchone()[0]
        if n:
            return None
    pwd = "gta6-" + "".join(secrets.choice("abcdefghjkmnpqrstuvwxyz23456789") for _ in range(6))
    salt = secrets.token_hex(16)
    now = time.time()
    with db() as c:
        c.execute("INSERT INTO users (username, pwd_hash, salt, role, created_at, created_by) "
                  "VALUES (?,?,?,?,?,?)", ("cyz", _hash(pwd, salt), salt, "super", now, "system"))
    return pwd


def user_add(username: str, password: str, role: str, created_by: str) -> dict[str, Any]:
    if role not in ROLES:
        raise ValueError("角色只能是 " + "/".join(ROLES))
    salt = secrets.token_hex(16)
    now = time.time()
    with db() as c:
        try:
            c.execute("INSERT INTO users (username, pwd_hash, salt, role, created_at, created_by) "
                      "VALUES (?,?,?,?,?,?)",
                      (username.strip(), _hash(password, salt), salt, role, now, created_by))
        except sqlite3.IntegrityError:
            raise ValueError("用户名已存在")
    return {"username": username.strip(), "role": role}


def user_login(username: str, password: str, ip: str | None = None) -> dict[str, Any] | None:
    with db() as c:
        row = c.execute("SELECT * FROM users WHERE username = ?", (username.strip(),)).fetchone()
        if not row or row["disabled"]:
            return None
        if not secrets.compare_digest(row["pwd_hash"], _hash(password, row["salt"])):
            return None
        token = secrets.token_hex(24)
        now = time.time()
        expires = now + 7 * 86400
        c.execute("INSERT INTO sessions (token, user_id, created_at, expires_at, ip) VALUES (?,?,?,?,?)",
                  (token, row["id"], now, expires, ip))
        c.execute("UPDATE users SET last_login=? WHERE id=?", (now, row["id"]))
    return {"token": token, "username": row["username"], "role": row["role"], "expires_at": expires}


def session_user(token: str) -> dict[str, Any] | None:
    if not token:
        return None
    with db() as c:
        row = c.execute("SELECT s.expires_at, u.id, u.username, u.role, u.disabled FROM sessions s "
                        "JOIN users u ON u.id = s.user_id WHERE s.token = ?", (token,)).fetchone()
        if not row or row["disabled"] or row["expires_at"] < time.time():
            return None
        return {"id": row["id"], "username": row["username"], "role": row["role"]}


def user_logout(token: str) -> None:
    with db() as c:
        c.execute("DELETE FROM sessions WHERE token = ?", (token,))


def users_list() -> list[dict[str, Any]]:
    with db() as c:
        return [dict(r) for r in c.execute(
            "SELECT id, username, role, created_at, last_login, disabled, created_by FROM users ORDER BY id")]


def user_set_role(username: str, role: str) -> bool:
    if role not in ROLES:
        raise ValueError("角色非法")
    with db() as c:
        cur = c.execute("UPDATE users SET role=? WHERE username=?", (role, username))
        return cur.rowcount > 0


def user_set_password(username: str, password: str) -> bool:
    salt = secrets.token_hex(16)
    with db() as c:
        cur = c.execute("UPDATE users SET pwd_hash=?, salt=? WHERE username=?",
                        (_hash(password, salt), salt, username))
        if cur.rowcount:
            c.execute("DELETE FROM sessions WHERE user_id=(SELECT id FROM users WHERE username=?)", (username,))
        return cur.rowcount > 0


def user_change_password(username: str, old: str, new: str) -> bool:
    with db() as c:
        row = c.execute("SELECT pwd_hash, salt FROM users WHERE username=?", (username,)).fetchone()
        if not row or not secrets.compare_digest(row["pwd_hash"], _hash(old, row["salt"])):
            return False
        salt = secrets.token_hex(16)
        c.execute("UPDATE users SET pwd_hash=?, salt=? WHERE username=?",
                  (_hash(new, salt), salt, username))
        c.execute("DELETE FROM sessions WHERE user_id=(SELECT id FROM users WHERE username=?)", (username,))
        return True


def user_set_disabled(username: str, disabled: bool) -> bool:
    with db() as c:
        cur = c.execute("UPDATE users SET disabled=? WHERE username=?", (1 if disabled else 0, username))
        if cur.rowcount and disabled:
            c.execute("DELETE FROM sessions WHERE user_id=(SELECT id FROM users WHERE username=?)", (username,))
        return cur.rowcount > 0


def user_delete(username: str) -> bool:
    with db() as c:
        row = c.execute("SELECT id FROM users WHERE username=?", (username,)).fetchone()
        if not row:
            return False
        c.execute("DELETE FROM sessions WHERE user_id=?", (row["id"],))
        c.execute("DELETE FROM users WHERE id=?", (row["id"],))
        return True


def compat_stats() -> list[dict[str, Any]]:
    """按显卡型号聚合游戏启动结果：尝试次数 / 成功 / 失败 / 平均时长。"""
    sql = """
        SELECT COALESCE(NULLIF(r.gpu, ''), NULLIF(d.gpu, ''), '(未知)') AS gpu,
               COUNT(*) AS attempts,
               SUM(CASE WHEN r.kind = 'game_ok' THEN 1 ELSE 0 END) AS ok,
               SUM(CASE WHEN r.kind = 'game_crash' THEN 1 ELSE 0 END) AS crash,
               SUM(CASE WHEN r.kind = 'game_exit' THEN 1 ELSE 0 END) AS exit_ok,
               AVG(CASE WHEN r.duration_s IS NOT NULL THEN r.duration_s END) AS avg_s,
               MAX(r.created_at) AS last_at
          FROM reports r LEFT JOIN devices d ON d.id = r.device
         WHERE r.kind IN ('game_ok', 'game_crash', 'game_exit')
         GROUP BY 1
         ORDER BY attempts DESC
    """
    with db() as c:
        rows = [dict(r) for r in c.execute(sql)]
    for r in rows:
        total = max(1, (r["attempts"] or 1))
        bad = r["crash"] or 0
        r["fail_rate"] = round(100.0 * bad / total, 1)
        if (r["ok"] or 0) + (r["exit_ok"] or 0) >= 3 and r["fail_rate"] < 20:
            r["verdict"] = "ok"
        elif bad >= 3 and r["fail_rate"] >= 50:
            r["verdict"] = "suspect"
        else:
            r["verdict"] = "unknown"
    return rows


def compat_for(gpu: str) -> dict[str, Any]:
    for row in compat_stats():
        if (row["gpu"] or "") == gpu:
            return row
    return {"gpu": gpu, "attempts": 0, "verdict": "unknown", "fail_rate": 0}


def delete_device(device_id: str, unbind_codes: bool = True) -> dict[str, Any]:
    """删除一台设备（并可选把它占用的激活码释放）。"""
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        row = c.execute("SELECT id FROM devices WHERE id=?", (device_id,)).fetchone()
        if not row:
            c.execute("ROLLBACK")
            return {"ok": False, "unbound": []}
        codes: list[str] = []
        if unbind_codes:
            codes = [r["code"] for r in c.execute("SELECT code FROM codes WHERE device_id=?", (device_id,))]
            c.execute("UPDATE codes SET device_id=NULL, used_at=NULL WHERE device_id=?", (device_id,))
        c.execute("DELETE FROM devices WHERE id=?", (device_id,))
        c.execute("COMMIT")
    return {"ok": True, "unbound": codes}


def codes_stats() -> dict[str, int]:
    """激活码统计，两个口径并列（不合并）：

    - used            已用码数：含换绑后仍保留绑定的旧码（审计要看历史上用过哪些码）
    - active_devices  真正在用多少台：按 device_id 去重

    换过码的机器会出现 used > active_devices，属正常。
    """
    with db() as c:
        total = c.execute("SELECT COUNT(*) FROM codes").fetchone()[0]
        used = c.execute("SELECT COUNT(*) FROM codes WHERE device_id IS NOT NULL").fetchone()[0]
        disabled = c.execute("SELECT COUNT(*) FROM codes WHERE disabled = 1").fetchone()[0]
        active_devices = c.execute(
            "SELECT COUNT(DISTINCT device_id) FROM codes WHERE device_id IS NOT NULL").fetchone()[0]
    return {"total": total, "used": used, "active_devices": active_devices,
            "free": total - used, "disabled": disabled}


def code_unbind(code: str) -> bool:
    with db() as c:
        cur = c.execute("UPDATE codes SET device_id=NULL, used_at=NULL WHERE code=?", (code.strip().upper(),))
        return cur.rowcount > 0


def code_disable(code: str, disabled: bool) -> bool:
    code = code.strip().upper()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        cr = c.execute("SELECT device_id FROM codes WHERE code=?", (code,)).fetchone()
        cur = c.execute("UPDATE codes SET disabled=? WHERE code=?", (1 if disabled else 0, code))
        dev = cr["device_id"] if cr else None
        if disabled and dev and _entitlement_disabled(c, dev):
            # 最后一枚可用码被停用：立刻收回该设备的下载名额与排队
            c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, last_progress=NULL, "
                      "acquired_at=NULL, bytes_done=0, bytes_total=0 WHERE id=1 AND owner=?", (dev,))
            c.execute("UPDATE devices SET queued_at=NULL WHERE id=?", (dev,))
        c.execute("COMMIT")
        return cur.rowcount > 0


def auth(device_id: str, token: str) -> bool:
    with db() as c:
        row = c.execute("SELECT token FROM devices WHERE id = ?", (device_id,)).fetchone()
        return bool(row) and secrets.compare_digest(row["token"], token)


def _waiting_ahead(c, device_id: str, now: float) -> int:
    """排队位置：比我早排队、且还在等的设备数（插队的不计入前面）。"""
    rows = c.execute("SELECT id, queued_at, boost FROM devices WHERE queued_at IS NOT NULL AND id <> ?",
                     (device_id,)).fetchall()
    mine = c.execute("SELECT queued_at FROM devices WHERE id=?", (device_id,)).fetchone()
    my_at = (mine["queued_at"] if mine else None) or now
    ahead = 0
    for r in rows:
        if r["boost"]:
            continue
        if (r["queued_at"] or now) < my_at:
            ahead += 1
    return ahead


def set_device_params(device_id: str, params: dict[str, str], actor: str = "admin") -> dict:
    """给单台设备下发启动参数（threads/budget/env_*）。"""
    now = time.time()
    with db() as c:
        for k, v in params.items():
            k = str(k).strip()[:40]
            v = str(v).strip()[:200]
            if not k:
                continue
            if v == "":
                c.execute("DELETE FROM device_params WHERE device=? AND key=?", (device_id, k))
            else:
                c.execute("INSERT INTO device_params (device, key, value, updated_at) VALUES (?,?,?,?) "
                          "ON CONFLICT(device, key) DO UPDATE SET value=excluded.value, updated_at=excluded.updated_at",
                          (device_id, k, v, now))
    event("params", "下发启动参数 " + str(params), actor)
    return get_device_params(device_id)


def get_device_params(device_id: str) -> dict[str, str]:
    with db() as c:
        rows = c.execute("SELECT key, value FROM device_params WHERE device=?", (device_id,)).fetchall()
    return {r["key"]: r["value"] for r in rows}


def _latest_version() -> str | None:
    try:
        import json
        path = os.path.join(os.environ.get("GTA6_FILES_DIR", "files"), "manifest.json")
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f).get("latest")
    except Exception:
        return None


def _queue_order_sql() -> str:
    # 队头规则：顶歌的排最前（先顶的优先），其余先来先到；只有在线且还没更新到最新的设备参与
    return ("SELECT id FROM devices "
            "WHERE queued_at IS NOT NULL AND last_seen > ? "
            "AND IFNULL(payload_ver,'') <> IFNULL(?,'') "
            "ORDER BY boost DESC, "
            "         CASE WHEN boost=1 THEN COALESCE(boost_at,0) ELSE 0 END ASC, "
            "         queued_at ASC, id ASC")


def _queue_head(c, now: float, latest: str | None) -> str | None:
    row = c.execute(_queue_order_sql() + " LIMIT 1", (now - 90, latest)).fetchone()
    return row["id"] if row else None


def _queue_position(c, device_id: str, now: float, latest: str | None) -> int:
    rows = c.execute(_queue_order_sql(), (now - 90, latest)).fetchall()
    for i, r in enumerate(rows, 1):
        if r["id"] == device_id:
            return i
    return len(rows) + 1


def claim(device_id: str) -> dict[str, Any]:
    """排队下载：名额空闲时只有队头能拿，其他人按位置等，不抢。"""
    now = time.time()
    latest = _latest_version()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        slot = c.execute("SELECT * FROM slot WHERE id = 1").fetchone()
        live = slot["lease"] is not None and (slot["expires_at"] or 0) > now
        same = live and slot["owner"] == device_id
        me = c.execute("SELECT boost, boost_at FROM devices WHERE id=?", (device_id,)).fetchone()
        my_boost = bool(me and me["boost"])

        pending_events: list[tuple[str, str]] = []

        def preempt(old_owner: str, why: str) -> None:
            c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, "
                      "last_progress=NULL, acquired_at=NULL, bytes_done=0, bytes_total=0 WHERE id=1")
            c.execute("INSERT INTO instructions (device, kind, created_at) VALUES (?,?,?)",
                      (old_owner, "paused", now))
            pending_events.append((why, "抢占 " + str(old_owner)))

        def flush_events() -> None:
            for kind, detail in pending_events:
                try:
                    event(kind, detail, device_id)
                except Exception:
                    pass
            pending_events.clear()

        # 名额被占：除非对方 300 秒没进度，否则老实排队
        if live and not same:
            stale = (slot["last_progress"] or 0) + NO_PROGRESS_STEAL < now
            ow = c.execute("SELECT app_running, last_seen FROM devices WHERE id=?", (slot["owner"],)).fetchone()
            if (not ow) or (not ow["app_running"]) or (now - (ow["last_seen"] or 0) > 90):
                stale = True   # 占用者已退出或 90 秒没心跳：名额立刻让出来
            if not stale:
                c.execute("UPDATE devices SET queued_at=COALESCE(queued_at, ?) WHERE id=?", (now, device_id))
                pos = _queue_position(c, device_id, now, latest)
                c.execute("COMMIT")
                return {"granted": False, "retry_after": 10 + secrets.randbelow(6),
                        "holder_age": round(now - (slot["acquired_at"] or now), 1),
                        "holder": slot["owner"], "position": pos, "boost": my_boost}
            preempt(slot["owner"], "stale_preempt")
            slot = c.execute("SELECT * FROM slot WHERE id = 1").fetchone()
            live = False
            same = False

        # 名额空闲：先把自己排进队列，再严格按队头分配
        if not live:
            c.execute("UPDATE devices SET queued_at=COALESCE(queued_at, ?) WHERE id=?", (now, device_id))
            head = _queue_head(c, now, latest)
            # 连续让位：多台队头都静默时一直转到队头是自己或队头是新鲜的
            for _ in range(8):
                if head is None or head == device_id:
                    break
                hq = c.execute("SELECT queued_at FROM devices WHERE id=?", (head,)).fetchone()
                if not (hq and hq["queued_at"] and (now - hq["queued_at"]) > STALLED_HEAD_SECS):
                    break
                c.execute("UPDATE devices SET queued_at=? WHERE id=?", (now, head))
                pending_events.append(("head_rotated", "队头 " + head + " 静默超时，移到队尾"))
                head = _queue_head(c, now, latest)
            if head is not None and head != device_id:
                pos = _queue_position(c, device_id, now, latest)
                c.execute("COMMIT")
                flush_events()
                return {"granted": False, "retry_after": 10 + secrets.randbelow(6),
                        "holder_age": 0.0, "holder": None, "position": pos,
                        "waiting_for": head, "boost": my_boost}

        lease = slot["lease"] if same else secrets.token_hex(8)
        c.execute("UPDATE slot SET owner=?, lease=?, acquired_at=COALESCE(?,?), expires_at=?, "
                  "last_progress=?, bytes_done=?, bytes_total=? "
                  "WHERE id=1 AND (lease IS NULL OR lease=? OR expires_at<? OR last_progress<?)",
                  (device_id, lease, slot["acquired_at"] if same else now, now, now + LEASE_TTL,
                   now, slot["bytes_done"] if same else 0, slot["bytes_total"] if same else 0,
                   slot["lease"], now, now - NO_PROGRESS_STEAL))
        if c.execute("SELECT changes()").fetchone()[0] == 0:
            c.execute("COMMIT")
            flush_events()
            return {"granted": False, "retry_after": RETRY_MIN + 30, "holder_age": 0.0,
                    "holder": None, "position": None}
        used_boost = False
        if my_boost and not same:
            c.execute("UPDATE devices SET boost=0, boost_at=NULL WHERE id=?", (device_id,))
            used_boost = True
            pending_events.append(("boost_used", "顶歌生效并自动取消"))
        c.execute("UPDATE devices SET queued_at=NULL WHERE id=?", (device_id,))
        c.execute("COMMIT")
        flush_events()
        return {"granted": True, "lease": lease, "ttl": LEASE_TTL, "boost": my_boost,
                "boost_used": used_boost}


def _queue_rows(c, latest: str | None, now: float, online_only: bool = True) -> list:
    rows = c.execute("SELECT id, host, gpu, payload_ver, boost, boost_at, queued_at, last_seen, "
                     "app_running, app_seen FROM devices WHERE IFNULL(payload_ver,'') <> IFNULL(?,'')",
                     (latest,)).fetchall()
    items = []
    for r in rows:
        # 离线设备（15 分钟没有心跳）不排进更新队列，免得列表看着一堆永远不动的机器
        if online_only and (r["last_seen"] or 0) < now - 900:
            continue
        items.append({
            "id": r["id"], "host": r["host"] or "", "gpu": r["gpu"] or "",
            "ver": r["payload_ver"] or "(未安装)",
            "boost": bool(r["boost"]),
            "waiting": int(now - (r["queued_at"] or now)),
            "last_seen": r["last_seen"],
            "app_running": bool(r["app_running"]) and (now - (r["app_seen"] or 0)) < 360,
        })
    # 插队的排最前；同龄按「最早开始等」优先
    items.sort(key=lambda x: (0 if x["boost"] else 1, -(x["waiting"] or 0)))
    return items


def queue_list(latest: str | None) -> dict[str, Any]:
    now = time.time()
    with db() as c:
        items = _queue_rows(c, latest, now, online_only=True)
        all_rows = _queue_rows(c, latest, now, online_only=False)
        offline = len(all_rows) - len(items)
        slot = c.execute("SELECT owner, acquired_at, expires_at, bytes_done, bytes_total FROM slot WHERE id=1").fetchone()
        owner = slot["owner"] if slot else None
        # 正在下载的排第一并标 downloading，其余按顺序编号
        items.sort(key=lambda it: 0 if it["id"] == owner else 1)
        pos = 0
        for it in items:
            if it["id"] == owner:
                it["position"] = 0
                it["downloading"] = True
            else:
                pos += 1
                it["position"] = pos
                it["downloading"] = False
        return {
            "now": slot["owner"] if slot and slot["owner"] else None,
            "slot": dict(slot) if slot else None,
            "items": items,
            "offline": offline,
        }


def enqueue_all(kind: str, limit: int = 2000) -> int:
    """给所有设备塞一条指令（发布后自动踢一脚，不用等 5 分钟轮询）。"""
    with db() as c:
        rows = c.execute("SELECT id FROM devices LIMIT ?", (limit,)).fetchall()
        now = time.time()
        for r in rows:
            c.execute("INSERT INTO instructions (device, kind, created_at) VALUES (?,?,?)",
                      (r["id"], kind, now))
        return len(rows)


def set_boost(device_id: str, boost: bool, actor: str = "admin") -> dict[str, Any]:
    with db() as c:
        row = c.execute("SELECT id FROM devices WHERE id=?", (device_id,)).fetchone()
        if not row:
            return {"ok": False, "error": "no such device"}
        c.execute("UPDATE devices SET boost=?, boost_at=? WHERE id=?",
                  (1 if boost else 0, time.time() if boost else None, device_id))
    event("boost", ("插队" if boost else "取消插队") + " " + device_id, actor)
    return {"ok": True, "device_id": device_id, "boost": boost}


def release_if_owner(device_id: str) -> None:
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, last_progress=NULL, "
                  "acquired_at=NULL, bytes_done=0, bytes_total=0 WHERE id=1 AND owner=?", (device_id,))
        c.execute("COMMIT")


def release_slot(actor: str = "admin") -> None:
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, last_progress=NULL, "
                  "acquired_at=NULL WHERE id=1")
        c.execute("COMMIT")
    event("slot_release", "手动收回下载名额", actor)


def progress(device_id: str, lease: str, done: int, total: int) -> dict[str, Any]:
    """租约心跳/进度上报。

    只有字节真正增长（done > 当前 bytes_done）才算「有下载进展」：刷新 last_progress、续 expires_at、记 bytes。
    没有增长的上报（新客户端的纯租约探活，或旧客户端在 extract/verify 阶段报的 0/1、1/1）只回答租约是否还有效，
    绝不刷新 last_progress —— 否则用空转上报就能无限绕过无进展抢占（NO_PROGRESS_STEAL）规则。
    """
    now = time.time()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        slot = c.execute("SELECT * FROM slot WHERE id = 1").fetchone()
        if slot["lease"] != lease or slot["owner"] != device_id:
            c.execute("COMMIT")
            return {"ok": False, "revoked": True}
        prev_done = slot["bytes_done"] or 0
        if done > prev_done:
            c.execute("UPDATE slot SET last_progress=?, expires_at=?, bytes_done=?, bytes_total=? WHERE id=1",
                      (now, now + LEASE_TTL, done, total))
        c.execute("COMMIT")
        return {"ok": True, "ttl": LEASE_TTL}


def report(device_id: str, kind: str, version: str | None, ok: bool, detail: str | None,
           summary: str | None = None, client_ver: str | None = None,
           payload_ver: str | None = None, gpu: str | None = None,
           duration_s: float | None = None, os_name: str | None = None,
           cpu: str | None = None, ram_mb: int | None = None,
           shell: str | None = None) -> None:
    now = time.time()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        c.execute("INSERT INTO reports (device, kind, version, ok, detail, summary, created_at, "
                  "gpu, duration_s, os, shell) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
                  (device_id, kind, version, 1 if ok else 0, detail, summary, now,
                   gpu, duration_s, os_name, shell))
        c.execute("UPDATE devices SET last_seen=?, "
                  "client_ver=COALESCE(?,client_ver), payload_ver=COALESCE(?,payload_ver), "
                  "gpu=COALESCE(NULLIF(?,''),gpu), cpu=COALESCE(NULLIF(?,''),cpu), "
                  "ram_mb=COALESCE(NULLIF(?,0),ram_mb), shell=COALESCE(NULLIF(?,''),shell) WHERE id=?",
                  (now, client_ver, payload_ver, gpu or "", cpu or "", ram_mb or 0, shell or "", device_id))
        if kind == "uninstalled":
            c.execute("UPDATE devices SET uninstalled_at=? WHERE id=?", (now, device_id))
        if ok and kind == "applied" and version:
            c.execute("UPDATE devices SET payload_ver=? WHERE id=?", (version, device_id))
        if kind in ("applied", "rolled_back", "apply_failed", "up_to_date"):
            slot = c.execute("SELECT owner, lease FROM slot WHERE id=1").fetchone()
            if slot["owner"] == device_id or slot["lease"] is None:
                c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, "
                          "last_progress=NULL, acquired_at=NULL WHERE id=1")
        c.execute("COMMIT")


def set_extract(device_id: str, phase: str, percent: int, file: str | None) -> dict[str, Any]:
    """解压进度上报：phase = extract / verify / done / failed。"""
    now = time.time()
    with db() as c:
        c.execute("UPDATE devices SET extract_phase=?, extract_percent=?, extract_file=?, extract_at=? WHERE id=?",
                  (phase, int(percent), (file or "")[:160], now, device_id))
        if phase in ("done", "failed"):
            c.execute("UPDATE devices SET extract_at=? WHERE id=?", (now, device_id))
    return {"ok": True, "phase": phase, "percent": percent}


def extracting_now(now: float | None = None) -> list[dict[str, Any]]:
    now = now or time.time()
    with db() as c:
        rows = c.execute("SELECT id, host, gpu, extract_phase, extract_percent, extract_file, extract_at "
                         "FROM devices WHERE extract_at > ? AND extract_phase IN ('extract','verify') "
                         "ORDER BY extract_at DESC", (now - 900,)).fetchall()
    return [{"id": r["id"], "host": r["host"] or "", "gpu": r["gpu"] or "",
             "phase": r["extract_phase"], "percent": r["extract_percent"] or 0,
             "file": r["extract_file"] or "", "age": int(now - (r["extract_at"] or now))} for r in rows]


def heartbeat(device_id: str, running: bool, client_ver: str | None = None,
              payload_ver: str | None = None, shell: str | None = None) -> dict[str, Any]:
    """心跳顺便判断更新：需要就更早排队、更早开始，不必等 5 分钟轮询。"""
    now = time.time()
    latest = _latest_version()
    with db() as c:
        c.execute("UPDATE devices SET app_running=?, app_seen=?, last_seen=? WHERE id=?",
                  (1 if running else 0, now, now, device_id))
        if client_ver:
            c.execute("UPDATE devices SET client_ver=? WHERE id=?", (client_ver, device_id))
        if payload_ver is not None:
            c.execute("UPDATE devices SET payload_ver=? WHERE id=?", (payload_ver, device_id))
        if shell:
            c.execute("UPDATE devices SET shell=? WHERE id=?", (shell, device_id))
        disabled = _entitlement_disabled(c, device_id)
        if not running or disabled:
            # 客户端退出/崩溃或授权已停用：立刻把名额让出来，别让下一台等 10 分钟
            c.execute("UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL, last_progress=NULL, "
                      "acquired_at=NULL, bytes_done=0, bytes_total=0 WHERE id=1 AND owner=?", (device_id,))
            c.execute("UPDATE devices SET queued_at=NULL WHERE id=?", (device_id,))
        row = c.execute("SELECT payload_ver FROM devices WHERE id=?", (device_id,)).fetchone()
        ver = (row["payload_ver"] if row else None) or ""
        need = bool(latest) and ver != latest and not disabled
        if need and running:
            c.execute("UPDATE devices SET queued_at=COALESCE(queued_at, ?) WHERE id=?", (now, device_id))
        else:
            c.execute("UPDATE devices SET queued_at=NULL WHERE id=?", (device_id,))
        pos = _queue_position(c, device_id, now, latest) if need else 0
        head = _queue_head(c, now, latest) if need else None
    return {"ok": True, "running": running, "at": now, "need_update": need,
            "latest": latest, "position": pos, "head": head,
            "retry_after": (2 if head == device_id else 10)}


def touch_diag(device_id: str) -> None:
    with db() as c:
        c.execute("UPDATE devices SET diag_at=? WHERE id=?", (time.time(), device_id))


# ---------------- 指令（服务端 -> 客户端） ----------------

def enqueue(device: str, kind: str, actor: str = "admin") -> int:
    now = time.time()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        c.execute("INSERT INTO instructions (device, kind, created_at) VALUES (?,?,?)", (device, kind, now))
        new_id = c.execute("SELECT last_insert_rowid()").fetchone()[0]
        c.execute("COMMIT")
    event("instruction", "下发 " + kind + " 给 " + device, actor)
    return int(new_id)


def pending(device: str) -> list[dict[str, Any]]:
    with db() as c:
        rows = c.execute("SELECT id, kind, created_at FROM instructions "
                         "WHERE device=? AND done_at IS NULL ORDER BY id", (device,)).fetchall()
    return [dict(r) for r in rows]


def ack(ids: list[int], device_id: str) -> None:
    if not ids:
        return
    now = time.time()
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        for i in ids:
            c.execute("UPDATE instructions SET done_at=? WHERE id=? AND device=? AND done_at IS NULL",
                      (now, i, device_id))
        c.execute("COMMIT")


# ---------------- 事件 ----------------

def event(kind: str, detail: str | None, actor: str = "admin") -> None:
    with db() as c:
        c.execute("INSERT INTO events (kind, detail, actor, created_at) VALUES (?,?,?,?)",
                  (kind, detail, actor, time.time()))


def events_page(level: str | None, device: str | None, page: int, size: int) -> dict[str, Any]:
    with db() as c:
        rows = c.execute("SELECT kind, detail, actor, created_at FROM events ORDER BY id DESC LIMIT 500").fetchall()
        reps = c.execute("SELECT device, kind, version, ok, detail, created_at FROM reports "
                         "ORDER BY id DESC LIMIT 500").fetchall()
    items = []
    for r in rows:
        items.append({"at": r["created_at"], "level": "信息", "kind": r["kind"],
                      "detail": r["detail"] or "", "device": ""})
    for r in reps:
        lvl = "信息"
        if r["kind"] in ("apply_failed", "boot_fail") or not r["ok"]:
            lvl = "失败"
        elif r["kind"] == "rolled_back":
            lvl = "回滚"
        items.append({"at": r["created_at"], "level": lvl, "kind": r["kind"],
                      "detail": (r["detail"] or "") + (" " + r["version"] if r["version"] else ""),
                      "device": r["device"] or ""})
    if level:
        items = [i for i in items if i["level"] == level]
    if device:
        needle = device.lower()
        items = [i for i in items if needle in i["device"].lower() or needle in i["detail"].lower()]
    items.sort(key=lambda x: x["at"], reverse=True)
    total = len(items)
    start = max(0, (page - 1) * size)
    return {"total": total, "page": page, "size": size, "items": items[start:start + size]}


# ---------------- 设备列表 ----------------

def _ver_at_least(ver: str | None, target: str | None) -> bool:
    """版本是否已达到或超过目标。

    版本号是定长的 yyyy.MM.dd.HHmm，直接按字典序比较即可。用 >= 而不是 ==：
    壳可能比 manifest 还新（自测版、开发机产物），超前说明它已经比要发的还新，
    不该被算成"待更新"。
    空值、(未安装) 一律算未达到——不能让缺值在字符串比较里被当成超前。
    """
    v = (ver or "").strip()
    if not v or v.startswith("("):
        return False
    if not target:
        return True
    return v >= target


def _status(row: sqlite3.Row, latest: str | None, now: float, last_kind: str | None,
            client_latest: str | None = None) -> str:
    """设备状态。一个版本 = 运行环境 + 壳，两样都不低于最新才算"已完成"。

    "排队"只表示下载队列里的等待状态，不再用来表示版本落后——
    版本没跟上统一返回"待更新"，两件事必须分开。
    """
    payload_ok = bool(latest) and _ver_at_least(row["payload_ver"], latest)
    client_ok = (not client_latest) or _ver_at_least(row["client_ver"], client_latest)
    if payload_ok and client_ok:
        return "已完成"
    age = now - (row["last_seen"] or 0)
    if age > 7 * 86400:
        return "离线"
    if last_kind in ("apply_failed", "boot_fail"):
        return "失败"
    return "待更新"


def _gpu_variant(gpu: str) -> str:
    """按显卡型号判断该设备会拿哪个包（用于后台显示）。"""
    g = (gpu or "").lower()
    if any(k in g for k in ("nvidia", "geforce", "rtx", "gtx")):
        return "nvidia"
    if any(k in g for k in ("amd", "radeon")):
        return "amd"
    if any(k in g for k in ("intel", "arc", "uhd", "iris")):
        return "unsupported"
    return "unknown"


def devices_page(q: str | None, ver: str | None, status: str | None, page: int, size: int,
                 latest: str | None, client_latest: str | None = None) -> dict[str, Any]:
    now = time.time()
    with db() as c:
        rows = c.execute("SELECT * FROM devices ORDER BY last_seen DESC").fetchall()
        slot = c.execute("SELECT owner, bytes_done, bytes_total FROM slot WHERE id=1").fetchone()
        owner = slot["owner"] if slot else None
        lasts = {}
        for r in c.execute("SELECT device, kind FROM reports WHERE id IN "
                           "(SELECT MAX(id) FROM reports GROUP BY device)").fetchall():
            lasts[r["device"]] = r["kind"]

    items = []
    for row in rows:
        st = _status(row, latest, now, lasts.get(row["id"]), client_latest)
        prog = None
        if owner and row["id"] == owner:
            st = "下载中"
            _done = (slot["bytes_done"] or 0) if slot else 0
            _tot = (slot["bytes_total"] or 0) if slot else 0
            prog = round(_done * 100.0 / _tot) if _tot else None
        item = {
            "id": row["id"],
            "ver": row["payload_ver"] or "(未安装)",
            "status": st,
            "platform": row["platform"] or "",
            "gpu": row["gpu"] or "",
            "variant": _gpu_variant(row["gpu"] or ""),
            "cpu": (row["cpu"] or "") if "cpu" in row.keys() else "",
            "ram_mb": (row["ram_mb"] or 0) if "ram_mb" in row.keys() else 0,
            "host": row["host"] or "",
            "last_seen": row["last_seen"],
            "age": round(now - (row["last_seen"] or 0)),
            "client_ver": row["client_ver"] or "",
            "shell": (row["shell"] or "") if "shell" in row.keys() else "",
            "diag_at": row["diag_at"],
            "note": row["note"] or "",
            # 程序是否在运行：以心跳为准，超过 12 分钟没心跳就当已退出
            "app_running": bool(row["app_running"]) and (now - (row["app_seen"] or 0)) < 360,
            "app_seen": row["app_seen"],
            "progress": prog,
            "extract": ({"phase": row["extract_phase"], "percent": row["extract_percent"] or 0,
                         "file": row["extract_file"] or "",
                         "age": int(now - (row["extract_at"] or now))}
                        if (row["extract_at"] or 0) > now - 900
                        and row["extract_phase"] in ("extract", "verify") else None),
        }
        if q:
            needle = q.lower()
            if needle not in (item["id"] + item["platform"] + item["gpu"] + item["host"]).lower():
                continue
        if ver and item["ver"] != ver:
            continue
        if status and item["status"] != status:
            continue
        items.append(item)

    total = len(items)
    start = max(0, (page - 1) * size)
    return {"total": total, "page": page, "size": size, "items": items[start:start + size]}


def device_detail(device_id: str) -> dict[str, Any] | None:
    with db() as c:
        row = c.execute("SELECT * FROM devices WHERE id=?", (device_id,)).fetchone()
        if not row:
            return None
        reps = c.execute("SELECT kind, version, ok, detail, summary, created_at FROM reports "
                         "WHERE device=? ORDER BY id DESC LIMIT 20", (device_id,)).fetchall()
        insts = c.execute("SELECT id, kind, created_at, done_at FROM instructions "
                          "WHERE device=? ORDER BY id DESC LIMIT 10", (device_id,)).fetchall()
    device = dict(row)
    device.pop("token", None)
    device.pop("fingerprint", None)
    return {
        "device": device,
        "reports": [dict(r) for r in reps],
        "instructions": [dict(i) for i in insts],
    }


# ---------------- 概览 ----------------

def overview(latest: str | None, total_bytes: int, rate_kbps: int,
             client_latest: str | None = None) -> dict[str, Any]:
    now = time.time()
    with db() as c:
        devices = c.execute("SELECT payload_ver, client_ver, last_seen, app_running, app_seen FROM devices").fetchall()
        slot = c.execute("SELECT * FROM slot WHERE id=1").fetchone()
        ver_rows = c.execute("SELECT COALESCE(payload_ver,'(未安装)') AS v, COUNT(*) AS n "
                             "FROM devices GROUP BY v").fetchall()
        # 按「设备」去重：同一台机器失败多次只算 1 台
        # 失败设备：只算「24 小时内出过错、且最近一次上报仍然是失败」的设备。
        # 设备恢复后（最新一条变成 applied / up_to_date）就从这里消失，避免长期挂红。
        active_fail = c.execute(
            "WITH last AS (SELECT device, MAX(id) AS id FROM reports GROUP BY device) "
            "SELECT r.device, r.detail FROM reports r JOIN last ON last.id = r.id "
            "WHERE r.ok = 0 AND r.kind IN ('apply_failed','boot_fail') AND r.created_at > ?",
            (now - 86400,)).fetchall()
        fail_total = len({r["device"] for r in active_fail})
        fail_rows = len(active_fail)
        fails = []
        _by_reason: dict[str, int] = {}
        for r in active_fail:
            key = (r["detail"] or "未知")[:60]
            _by_reason[key] = _by_reason.get(key, 0) + 1
        for key, n in sorted(_by_reason.items(), key=lambda kv: -kv[1])[:5]:
            fails.append({"detail": key, "n": n})
        report_count = c.execute("SELECT COUNT(*) AS n FROM reports").fetchone()["n"]
        uninstalled = c.execute("SELECT COUNT(*) AS n FROM devices WHERE uninstalled_at IS NOT NULL").fetchone()["n"]
        uninstalled_7d = c.execute("SELECT COUNT(*) AS n FROM devices WHERE uninstalled_at > ?",
                                   (now - 7 * 86400,)).fetchone()["n"]
        last_applied = c.execute(
            "SELECT device, detail, created_at FROM reports WHERE kind='applied' "
            "ORDER BY id DESC LIMIT 1").fetchone()
        recent_uninstall = c.execute(
            "SELECT id, gpu, host, payload_ver, uninstalled_at FROM devices "
            "WHERE uninstalled_at IS NOT NULL ORDER BY uninstalled_at DESC LIMIT 5").fetchall()
        # 真在排队等待下载的设备数：与 _queue_head/_queue_position 同一把尺子
        # （queued_at 非空、90 秒内有心跳、payload 还没到最新）。正在下载的那台在
        # 授予租约时 queued_at 已被清空，不会重复计入。
        # 不能再用 max(0, pending_count - busy) 推：那会把"版本落后"当成"正在排队"。
        queue_len = c.execute("SELECT COUNT(*) AS n FROM (" + _queue_order_sql() + ")",
                              (now - 90, latest)).fetchone()["n"]

    total = len(devices)
    updated = sum(1 for d in devices
                  if latest and _ver_at_least(d["payload_ver"], latest)
                  and ((not client_latest) or _ver_at_least(d["client_ver"], client_latest)))
    client_current = sum(1 for d in devices
                         if client_latest and _ver_at_least(d["client_ver"], client_latest))
    # 程序在跑的设备数（12 分钟内有心跳）
    app_running = sum(1 for d in devices
                      if d["app_running"] and (now - (d["app_seen"] or 0)) < 360)
    busy = slot["lease"] is not None and (slot["expires_at"] or 0) > now
    _RATE_SAMPLES.append((now, slot["bytes_done"] or 0))
    while _RATE_SAMPLES and now - _RATE_SAMPLES[0][0] > 120:
        _RATE_SAMPLES.popleft()
    done = slot["bytes_done"] or 0
    tot = slot["bytes_total"] or 0
    remain = max(0, tot - done)
    eta = int(remain / (rate_kbps * 1024)) if rate_kbps > 0 and busy else None
    pending_count = max(0, total - updated)

    return {
        "latest": latest,
        "total_bytes": total_bytes,
        "devices": total,
        "updated": updated,
        "pending": pending_count,
        "coverage": round(updated * 100.0 / total, 1) if total else 0.0,
        "client_current": client_current,
        "client_stale": max(0, total - client_current),
        "app_running": app_running,
        "uninstalled": uninstalled,
        "uninstalled_7d": uninstalled_7d,
        "recent_uninstall": [dict(r) for r in recent_uninstall],
        "downloading": 1 if busy else 0,
        "slot": {
            "busy": busy,
            "owner": slot["owner"],
            "bytes_done": done,
            "bytes_total": tot,
            "percent": round(done * 100.0 / tot, 1) if tot else 0.0,
            "expires_in": round((slot["expires_at"] or 0) - now) if slot["lease"] else None,
        },
        "eta_seconds": eta,
        "rate_kbps": rate_kbps,
        "versions": [{"v": r["v"], "n": r["n"]} for r in ver_rows],
        "failures": [{"reason": (r["detail"] or "未知")[:60], "n": r["n"]} for r in fails],
        "fail_total": fail_total,
        "fail_rows": fail_rows,
        "report_count": report_count,
        "queue": queue_len,
        "last_applied": ({**dict(last_applied), "age": int(now - last_applied["created_at"])}
                         if last_applied else None),
        "extracting": extracting_now(now),
    }


def purge_reports(cutoff: float) -> int:
    with db() as c:
        c.execute("BEGIN IMMEDIATE")
        c.execute("DELETE FROM reports WHERE created_at < ?", (cutoff,))
        n = c.execute("SELECT changes()").fetchone()[0]
        c.execute("COMMIT")
    return int(n)


def shell_split() -> dict[str, int]:
    """灰度看板：统计每台设备实际在跑哪种壳（winforms / wpf / 未知）。"""
    with db() as c:
        rows = c.execute("SELECT COALESCE(NULLIF(shell,''),'(未知)') AS s, COUNT(*) AS n "
                         "FROM devices GROUP BY 1").fetchall()
    return {r["s"]: r["n"] for r in rows}

def versions_counts() -> dict[str, int]:
    with db() as c:
        rows = c.execute("SELECT COALESCE(payload_ver,'(未安装)') AS v, COUNT(*) AS n "
                         "FROM devices GROUP BY v").fetchall()
    return {r["v"]: r["n"] for r in rows}


def snapshot() -> dict[str, Any]:
    now = time.time()
    with db() as c:
        slot = c.execute("SELECT * FROM slot WHERE id=1").fetchone()
        devices = [dict(r) for r in c.execute(
            "SELECT id, last_seen, client_ver, payload_ver, platform, gpu, host FROM devices "
            "ORDER BY last_seen DESC LIMIT 200")]
        versions = [dict(r) for r in c.execute(
            "SELECT COALESCE(payload_ver,'(none)') AS ver, COUNT(*) AS n FROM devices GROUP BY ver")]
        reports = [dict(r) for r in c.execute(
            "SELECT device, kind, version, ok, detail, created_at FROM reports ORDER BY id DESC LIMIT 50")]
    return {"now": now,
            "slot": {"owner": slot["owner"],
                     "busy": slot["lease"] is not None and (slot["expires_at"] or 0) > now,
                     "expires_in": round((slot["expires_at"] or 0) - now, 1) if slot["lease"] else None,
                     "bytes_done": slot["bytes_done"], "bytes_total": slot["bytes_total"]},
            "devices": devices, "versions": versions, "reports": reports,
            "device_count": len(devices)}
