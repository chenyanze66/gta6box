# 守 tag：每 N 秒检查 Gitee 上有没有新 tag，有就触发发布。
param([string]$Repo = '', [int]$IntervalSec = 120)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$logDir = Join-Path $Repo 'reports\ci'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir 'release.log'
while ($true) {
    try {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Repo 'tools\ci\release-from-tag.ps1') -Repo $Repo 2>&1 | Out-String
        $out.Trim() | ForEach-Object { Add-Content -Path $log -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $_) -Encoding UTF8 }
    } catch { Add-Content -Path $log -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  异常: ' + $_.Exception.Message) -Encoding UTF8 }
    Start-Sleep -Seconds $IntervalSec
}
