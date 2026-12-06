# 把守夜人注册成登录自启的计划任务（只跑一次）。
param([string]$Repo = '')
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$script = Join-Path $Repo 'tools\ci\watch.ps1'
if (-not (Test-Path $script)) { throw ('找不到守夜人脚本: ' + $script) }
$ps = (Get-Command powershell.exe).Source
$action = New-ScheduledTaskAction -Execute $ps -Argument ('-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $script + '"')
$trigger = New-ScheduledTaskTrigger -AtLogOn
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
Register-ScheduledTask -TaskName 'GTA6Box-CI-Watch' -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
Write-Host '已注册计划任务 GTA6Box-CI-Watch（登录时后台运行）'
Write-Host ('日志：' + (Join-Path $Repo 'reports\ci\watch.log'))
