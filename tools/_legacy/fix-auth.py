
import re
p = r"D:\Apps\GTA6Box\server\app.py"
s = open(p, encoding="utf-8").read()

if "ROLE_RANK" not in s:
    anchor = 'def require_admin(token: str | None) -> None:'
    assert anchor in s, "anchor missing"
    new = '''ROLE_RANK = {"maintainer": 1, "admin": 2, "super": 3}


def _resolve_user(x_admin_token: str | None, x_session: str | None,
                  authorization: str | None) -> dict[str, Any]:
    """老的管理 token 视为 super（给脚本用）；否则要求登录会话。"""
    admin = os.environ.get("ADMIN_TOKEN", "")
    if x_admin_token and admin and secrets.compare_digest(x_admin_token, admin):
        return {"username": "root-token", "role": "super", "id": 0}
    token = (x_session or "").strip()
    if not token and authorization and authorization.lower().startswith("bearer "):
        token = authorization[7:].strip()
    user = store.session_user(token) if token else None
    if not user:
        raise HTTPException(status_code=401, detail="需要登录")
    return user


def require_admin(token: str | None, x_session: str | None = None,
                  min_role: str = "admin", authorization: str | None = None) -> dict[str, Any]:
    user = _resolve_user(token, x_session, authorization)
    if ROLE_RANK.get(user["role"], 0) < ROLE_RANK.get(min_role, 99):
        raise HTTPException(status_code=403, detail="权限不足（需要 " + min_role + "）")
    return user
'''
    s = s.replace(anchor, new, 1)

role_map = {
    "api_upload_client": "admin", "api_upload_payload": "admin", "api_rollout": "admin",
    "api_revoke": "admin", "api_unrevoke": "admin", "api_retry": "admin", "api_diag": "admin",
    "api_delete_device": "admin", "api_codes": "maintainer", "api_codes_generate": "admin",
    "api_code_unbind": "maintainer", "api_code_disable": "admin", "api_codes_export": "admin",
    "api_prune": "super", "api_purge": "super",
    "api_overview": "maintainer", "api_devices": "maintainer", "api_device": "maintainer",
    "api_versions": "maintainer", "api_events": "maintainer", "api_health_full": "maintainer",
}

for fn, role in role_map.items():
    m = re.search(r"(@app\.\w+\(\"[^\"]+\"\))\ndef " + fn + r"\((.*?)\):", s, re.S)
    if not m:
        print("skip(no def):", fn); continue
    params = m.group(2)
    if "x_session" not in params:
        if "x_admin_token" in params:
            params = params.replace("x_admin_token: str | None = Header(default=None)",
                                    "x_admin_token: str | None = Header(default=None),\n            x_session: str | None = Header(default=None)")
        else:
            params = params + ",\n            x_admin_token: str | None = Header(default=None),\n            x_session: str | None = Header(default=None)"
        s = s[:m.start(2)] + params + s[m.end(2):]
    # 替换（或插入）鉴权调用
    m2 = re.search(r"(@app\.\w+\(\"[^\"]+\"\))\ndef " + fn + r"\(.*?\):\n(.*?)(?=\n@app\.|\Z)", s, re.S)
    body = m2.group(2)
    if "require_admin(x_admin_token)" in body:
        new_body = body.replace("require_admin(x_admin_token)",
                                'require_admin(x_admin_token, x_session, "' + role + '")', 1)
    elif "require_admin(" not in body:
        lines = body.split("\n")
        placed = False
        for i, ln in enumerate(lines):
            if ln.strip() and not ln.strip().startswith('"""'):
                if ln.strip().startswith('"""'):
                    continue
                lines.insert(i + 1, '    require_admin(x_admin_token, x_session, "' + role + '")')
                placed = True
                break
        if not placed:
            lines.insert(0, '    require_admin(x_admin_token, x_session, "' + role + '")')
        new_body = "\n".join(lines)
    else:
        new_body = body
    s = s[:m2.start(2)] + new_body + s[m2.end(2):]

open(p, "w", encoding="utf-8").write(s)
print("ok")
