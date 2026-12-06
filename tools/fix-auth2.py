
import re
p = r"D:\Apps\GTA6Box\server\app.py"
s = open(p, encoding="utf-8").read()

role_map = {
    "api_upload_client": "admin", "api_upload_payload": "admin", "api_rollout": "admin",
    "api_revoke": "admin", "api_unrevoke": "admin", "api_retry": "admin", "api_diag": "admin",
    "api_delete_device": "admin", "api_codes": "maintainer", "api_codes_generate": "admin",
    "api_code_unbind": "maintainer", "api_code_disable": "admin", "api_codes_export": "admin",
    "api_prune": "super", "api_purge": "super",
    "api_overview": "maintainer", "api_devices": "maintainer", "api_device": "maintainer",
    "api_versions": "maintainer", "api_events": "maintainer", "api_health_full": "maintainer",
}

pat = re.compile(r"def (\w+)\(([^)]*)\):\n(.*?)(?=\n@app\.|\nclass |\Z)", re.S)
count = 0
def repl(m):
    global count
    fn, params, body = m.group(1), m.group(2), m.group(3)
    if "require_admin(x_admin_token)" not in body:
        return m.group(0)
    role = role_map.get(fn, "admin")
    if "x_session" not in params:
        if "x_admin_token" in params:
            params = params.replace("x_admin_token: str | None = Header(default=None)",
                                    "x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)")
        else:
            params = params + ", x_admin_token: str | None = Header(default=None), x_session: str | None = Header(default=None)"
    body = body.replace("require_admin(x_admin_token)",
                        'require_admin(x_admin_token, x_session, "' + role + '")', 1)
    count += 1
    return "def " + fn + "(" + params + "):\n" + body

s = pat.sub(repl, s)
open(p, "w", encoding="utf-8").write(s)
print("patched", count, "endpoints")
