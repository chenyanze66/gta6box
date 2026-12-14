# 安装/更新本地 pre-push 钩子：把 tools/ci/pre-push 原样复制到 .git/hooks/pre-push。
# 钩子已存在且内容不同时，先在同目录留备份，再覆盖。
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$template = Join-Path $Repo 'tools\ci\pre-push'
$hookDir = Join-Path $Repo '.git\hooks'
$hookPath = Join-Path $hookDir 'pre-push'

if (-not (Test-Path -LiteralPath $template -PathType Leaf)) {
    throw ('找不到 pre-push 模板：' + $template)
}
if (-not (Test-Path -LiteralPath $hookDir -PathType Container)) {
    New-Item -ItemType Directory -Force -Path $hookDir | Out-Null
}

if (Test-Path -LiteralPath $hookPath -PathType Leaf) {
    $oldHash = (Get-FileHash -LiteralPath $hookPath -Algorithm SHA256).Hash
    $newHash = (Get-FileHash -LiteralPath $template -Algorithm SHA256).Hash
    if ($oldHash -eq $newHash) {
        Write-Host ('pre-push 钩子已安装且与模板一致，无需覆盖：' + $hookPath)
        exit 0
    }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $backup = Join-Path $hookDir ('pre-push.bak-' + $stamp)
    $seq = 1
    while (Test-Path -LiteralPath $backup) {
        $backup = Join-Path $hookDir ('pre-push.bak-' + $stamp + '-' + $seq)
        $seq++
    }
    Copy-Item -LiteralPath $hookPath -Destination $backup -Force
    Copy-Item -LiteralPath $template -Destination $hookPath -Force
    Write-Host ('已备份旧 pre-push 钩子：' + $backup)
    Write-Host ('已安装 pre-push 钩子（覆盖旧版）：' + $hookPath)
} else {
    if (Test-Path -LiteralPath $hookPath -PathType Container) {
        throw ('pre-push 目标路径是目录，无法安装钩子：' + $hookPath)
    }
    Copy-Item -LiteralPath $template -Destination $hookPath -Force
    Write-Host ('已安装 pre-push 钩子：' + $hookPath)
}
exit 0
