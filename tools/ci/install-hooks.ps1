# 本地 pre-push 钩子已停用（Windows + Git Bash 路径解析不可靠，会误拒门禁推送）。
# 分支保护改为：test/release 只允许由 tools/ci/gate.ps1 推送（流程约束 + 合并提交可追溯）。
Write-Host '无需安装：分支保护已改为流程约束（见 docs/分支与流水线.md）'
