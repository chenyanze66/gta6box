
import re
p = r"D:\Apps\GTA6Box\server\app.py"
lines = open(p, encoding="utf-8").read().split("\n")

role_map = {
    "api_upload_client": "admin", "api_upload_payload": "admin", "api_rollout": "admin",
    "api_revoke": "admin", "api_unrevoke": "admin", "api_retry": "admin", "api_diag": "admin",
    "api_delete_device": "admin", "api_codes": "maintainer", "api_codes_generate": "admin",
    "api_code_unbind": "maintainer", "api_code_disable": "admin", "api_codes_export": "admin",
    "api_prune": "super", "api_purge": "super", "api_overview": "maintainer",
    "api_devices": "maintainer", "api_device": "maintainer", "api_versions": "maintainer",
    "api_events": "maintainer", "api_health_full": "maintainer",
}

patched = 0
i = 0
while i < len(lines):
    ln = lines[i]
    if ln.strip() == "require_admin(x_admin_token)":
        # 往上找 def
        j = i
        while j >= 0 and not lines[j].lstrip().startswith("def "):
            j -= 1
        if j >= 0:
            name = re.match(r"\s*def\s+(\w+)\(", lines[j])
            fn = name.group(1) if name else ""
            role = role_map.get(fn, "admin")
            # 找签名结束行
            k = j
            while k < len(lines) and not lines[k].rstrip().endswith("):"):
                k += 1
            sig_end = lines[k]
            if "x_session" not in "\n".join(lines[j:k+1]):
                if sig_end.rstrip().endswith("):"):
                    lines[k] = sig_end.replace(
                        "):", ", x_session: str | None = Header(default=None)):", 1)
            lines[i] = ln.replace(
                "require_admin(x_admin_token)",
                'require_admin(x_admin_token, x_session, "' + role + '")', 1)
            patched += 1
    i += 1

open(p, "w", encoding="utf-8").write("\n".join(lines))
print("patched", patched)
