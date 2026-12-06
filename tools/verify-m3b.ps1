# M3b 验证：壳的静默同步 / 游戏运行暂停 / 开机自启 / 托盘常驻 / 离线包
param(
    [int]$Port = 8767,
    [string]$Root = 'E:\GTA6Box-work\m3b'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
# 壳写的日志是 UTF-8 无 BOM，PS 5.1 默认按 ANSI 读会乱码
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$shell = Join-Path $repo 'src\GTA6Box.Client.App\bin\Release\net8.0-windows\gta6box-shell.exe'
$server = Join-Path $repo 'server'
$base = 'http://127.0.0.1:' + $Port

Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*uvicorn*app:app*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-Process 'gta6box-shell' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600

if (Test-Path $Root) {
    for ($i = 0; $i -lt 5; $i++) {
        try { Remove-Item $Root -Recurse -Force -ErrorAction Stop; break }
        catch { Start-Sleep -Milliseconds 400 }
    }
}
New-Item -ItemType Directory -Force -Path $Root | Out-Null

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}
function Wait-Health([int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-RestMethod -Uri ($base + '/health') -TimeoutSec 2).ok) { return $true } } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function MakeFile([string]$path, [int]$bytes, [int]$seed) {
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    $r = New-Object Random($seed)
    $buf = New-Object byte[] $bytes
    $r.NextBytes($buf)
    [IO.File]::WriteAllBytes($path, $buf)
}
# 壳是 GUI 子系统程序（WinExe），没有 stdout；用退出码 + data\last-run.json 判定
function RunShell([string[]]$argList) {
    $proc = Start-Process -FilePath $shell -ArgumentList $argList -PassThru -Wait -WindowStyle Hidden
    $script:lastCode = $proc.ExitCode
    return ''
}

Write-Host '[0] 造 payload + 起服务 + 发布'
$payload = Join-Path $Root 'payload-src'
MakeFile (Join-Path $payload 'darner.exe') 1500000 21
MakeFile (Join-Path $payload 'VIctory-RTX\scripts\play-nvidia.ps1') 4096 22
$filesDir = Join-Path $Root 'files'
$dataDir = Join-Path $Root 'srvdata'

$stdout = Join-Path $Root 'server.out.log'
$stderr = Join-Path $Root 'server.err.log'
$env:GTA6_RATE_KBPS = '8000'
$env:GTA6_DATA_DIR = $dataDir
$env:GTA6_FILES_DIR = $filesDir
$srv = Start-Process -FilePath 'python' -ArgumentList @('-m','uvicorn','app:app','--host','127.0.0.1','--port',"$Port",'--log-level','info') -WorkingDirectory $server -PassThru -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr
Check '服务端启动' (Wait-Health 30) ('见 ' + $stderr)

$outDir = Join-Path $Root 'publish'
& (Join-Path $repo 'tools\publish.ps1') -PayloadDir $payload -Version '1.0.0' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.0') -OutDir $outDir | Out-Null
Check 'publish.ps1 成功' ((Test-Path (Join-Path $filesDir 'manifest.json'))) '没有 manifest'
$zip = Join-Path $outDir 'GTA6Box-1.0.0-full.zip'
Check '离线包已生成' (Test-Path $zip) '没有 zip'
$zipEntries = [IO.Compression.ZipFile]::OpenRead($zip).Entries | ForEach-Object { $_.FullName }
Check '离线包含 manifest + 壳 + payload' (($zipEntries -contains 'manifest.json') -and ($zipEntries -contains 'gta6box-shell.exe')) ('entries=' + ($zipEntries -join ','))
Check '离线包 payload 里没有重复 darner.exe' (-not ($zipEntries -contains 'payload\VIctory-RTX\darner.exe')) '重复文件还在'

Write-Host '[1] 壳静默同步（--tick）'
$install = Join-Path $Root 'install'
$out = RunShell @('--tick', '--root', $install, '--server', $base)
Check 'tick 退出码 0' ($lastCode -eq 0) ('exit=' + $lastCode)
Check '安装出 1.0.0' (((Get-Content (Join-Path $install 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
$last = Get-Content (Join-Path $install 'data\last-run.json') -Raw | ConvertFrom-Json
Check 'last-run.json 状态 updated' ($last.Status -eq 'updated') ('status=' + $last.Status)
Check 'app.log 有记录' ((Get-Content (Join-Path $install 'logs\app.log') -Raw) -match '安装|更新|注册') '没有日志'

Write-Host '[2] 再 tick：已是最新'
$out = RunShell @('--tick', '--root', $install, '--server', $base)
$last = Get-Content (Join-Path $install 'data\last-run.json') -Raw | ConvertFrom-Json
Check '状态 up-to-date' ($last.Status -eq 'up-to-date') ('status=' + $last.Status)

Write-Host '[3] 游戏运行中：只记录、不下载'
$env:GTA6BOX_FAKE_GAME_RUNNING = '1'
$out = RunShell @('--tick', '--root', $install, '--server', $base)
$last = Get-Content (Join-Path $install 'data\last-run.json') -Raw | ConvertFrom-Json
Check '状态 game-running' ($last.Status -eq 'game-running') ('status=' + $last.Status)
Check '日志里说明跳过' ((Get-Content (Join-Path $install 'logs\app.log') -Raw) -match '游戏在运行') '没有跳过日志'
Remove-Item Env:\GTA6BOX_FAKE_GAME_RUNNING

Write-Host '[4] 开机自启（注册表）'
$null = RunShell @('--install-autostart', '--root', $install)
$runValue = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'GTA6Box' -ErrorAction SilentlyContinue).GTA6Box
Check '自启项已写入' ($runValue -like '*gta6box-shell.exe*') ('value=' + $runValue)
Check '自启项带 --tray 和 root' ($runValue -match '--tray' -and $runValue -match '--root') $runValue
$null = RunShell @('--autostart-status')
Check '自启状态查询返回 0' ($lastCode -eq 0) ('exit=' + $lastCode)
$null = RunShell @('--uninstall-autostart')
$after = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'GTA6Box' -ErrorAction SilentlyContinue).GTA6Box
Check '自启项已移除' ($null -eq $after) ('value=' + $after)

Write-Host '[5] 托盘常驻'
$trayProc = Start-Process -FilePath $shell -ArgumentList @('--tray', '--root', $install, '--server', $base) -PassThru
Start-Sleep -Seconds 4
Check '托盘进程存活' ($null -ne (Get-Process -Id $trayProc.Id -ErrorAction SilentlyContinue)) '进程已退出'
Check 'app.log 记录壳启动' ((Get-Content (Join-Path $install 'logs\app.log') -Raw) -match '壳启动') '没有壳启动日志'
Stop-Process -Id $trayProc.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

Write-Host '[6] 一个 exe 装好（--install）'
$desktopLnk = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'GTA6Box.lnk'
if (Test-Path $desktopLnk) { Remove-Item $desktopLnk -Force }
$freshRoot = Join-Path $Root 'install-fresh'
$proc = Start-Process -FilePath $shell -ArgumentList @('--install', '--root', $freshRoot, '--server', $base) -PassThru -Wait -WindowStyle Hidden
Check 'install 退出码 0' ($proc.ExitCode -eq 0) ('exit=' + $proc.ExitCode)
Check 'install 装出 1.0.0' (((Get-Content (Join-Path $freshRoot 'current.txt') -Raw).Trim()) -eq '1.0.0') '没装上'
Check '桌面快捷方式已创建' (Test-Path $desktopLnk) '没有 lnk'
$lnkTarget = $null
if (Test-Path $desktopLnk) {
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($desktopLnk)
    $lnkTarget = $lnk.TargetPath + ' ' + $lnk.Arguments
}
Check '快捷方式指向壳且带 --tray' ($lnkTarget -like '*gta6box-shell.exe*tray*') ('lnk=' + $lnkTarget)
$runValue2 = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'GTA6Box' -ErrorAction SilentlyContinue).GTA6Box
Check 'install 同时设了开机自启' ($runValue2 -like '*gta6box-shell.exe*') ('value=' + $runValue2)

$null = RunShell @('--uninstall-autostart')
if (Test-Path $desktopLnk) { Remove-Item $desktopLnk -Force }
$leftRun = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'GTA6Box' -ErrorAction SilentlyContinue).GTA6Box
Check '测试后清掉自启与快捷方式' ((-not (Test-Path $desktopLnk)) -and ($null -eq $leftRun)) '清理不干净'

Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M3b 验证通过' -ForegroundColor Green } else { Write-Host 'M3b 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
