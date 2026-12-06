# 部署到调试环境（不影响线上 /opt/gta6）
$ErrorActionPreference = 'Stop'
$here = Split-Path $PSScriptRoot -Parent
& (Join-Path $PSScriptRoot 'deploy-server.ps1') -RemoteDir '/opt/gta6-staging' -Port 8768 -Service 'gta6-staging' @args
Start-Sleep -Seconds 2
$code = curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6-dev/health'
Write-Host ('调试环境 /gta6-dev/health -> ' + $code)
Write-Host '线上环境未改动；确认没问题后再跑 deploy-server.ps1 发线上'