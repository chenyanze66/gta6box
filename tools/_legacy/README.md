# tools/_legacy — 一次性 / 已废弃脚本归档

这里只作历史留档，**不再执行、不再维护**。

- `fix-auth*.py`（6 个）：2026-12 早期用正则给 `server/app.py` 打 RBAC（maintainer/admin/super）补丁的一次性脚本；功能已合进 `app.py`，留作追溯，**不要再跑**。
- `pre-push.disabled`：旧 pre-push 钩子的备份（正文带未解冲突标记）。现行钩子模板是 `tools/ci/pre-push`，安装用 `tools/ci/install-hooks.ps1`。
