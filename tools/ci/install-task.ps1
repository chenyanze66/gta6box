# 把守夜人注册成登录自启的计划任务（只跑一次）。
# 自动合并推送需要显式加 -EnablePush。
param([string]$Repo = '', [switch]$EnablePush)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$script = Join-Path $Repo 'tools\ci\watch.ps1'
if (-not (Test-Path $script)) { throw ('找不到守夜人脚本: ' + $script) }
$extra = if ($EnablePush) { ' -EnablePush' } else { '' }
$ps = (Get-Command powershell.exe).Source
if ($Repo -match '[&^%!]') { throw ('仓库路径含不适合计划任务的字符: ' + $Repo) }
$q = [char]34
$argLine = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $q + $script + $q + ' -Repo ' + $q + $Repo + $q + $extra
$action = New-ScheduledTaskAction -Execute $ps -Argument $argLine
$trigger = New-ScheduledTaskTrigger -AtLogOn
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero)
$existing = Get-ScheduledTask -TaskName 'GTA6Box-CI-Watch' -ErrorAction SilentlyContinue
if ($existing) { Unregister-ScheduledTask -TaskName 'GTA6Box-CI-Watch' -Confirm:$false }
Register-ScheduledTask -TaskName 'GTA6Box-CI-Watch' -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
Write-Host ('已注册计划任务 GTA6Box-CI-Watch（登录后台运行，推送=' + $EnablePush + '）')
Write-Host ('日志：' + (Join-Path $Repo 'reports\ci\watch.log'))
