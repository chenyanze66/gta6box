# 解压增强验证：自动放主程序 / 四件套不全不删包 / 已解压时界面不显示解压按钮
param([string]$Root = 'E:\GTA6Box-work\m8')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$rar = 'C:\Program Files\WinRAR\Rar.exe'
$shell = Join-Path $repo 'dist\GTA6Box.exe'

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}
function Run([string[]]$a){
    $ErrorActionPreference = 'Continue'
    $out = & $client @a 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    ([string]::Join([Environment]::NewLine, @($out | ForEach-Object { "$_" })))
}
function MakeRar([string]$srcDir, [string]$arcDir){
    New-Item -ItemType Directory -Force -Path $arcDir | Out-Null
    Push-Location $srcDir
    try { & $rar a -v1m -m0 (Join-Path $arcDir 'gta6.rar') '*' | Out-Null } finally { Pop-Location }
}

if (Test-Path $Root) { Remove-Item $Root -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $Root | Out-Null

Write-Host '[1] 四件套缺主程序 + 外面有 exe\game_scarlett_master.exe'
$src = Join-Path $Root 'src1'
New-Item -ItemType Directory -Force -Path $src | Out-Null
[IO.File]::WriteAllBytes((Join-Path $src 'gameos.xvd'), (New-Object byte[] 8192))
[IO.File]::WriteAllBytes((Join-Path $src 'appxmanifest.xml'), (New-Object byte[] 1024))
[IO.File]::WriteAllBytes((Join-Path $src 'MicrosoftGame.Config'), (New-Object byte[] 1024))
$r = New-Object Random(4); $buf = New-Object byte[] 3145728; $r.NextBytes($buf)
[IO.File]::WriteAllBytes((Join-Path $src 'audio.rpf'), $buf)
$arc1 = Join-Path $Root 'arc1'
MakeRar $src $arc1
# 主程序放在同级 exe\ 目录（和夸克网盘结构一致）
New-Item -ItemType Directory -Force -Path (Join-Path $arc1 'exe') | Out-Null
$masterBytes = New-Object byte[] 1048576
[IO.File]::WriteAllBytes((Join-Path $arc1 'exe\game_scarlett_master.exe'), $masterBytes)

$target1 = Join-Path $Root 'game1'
$out = Run @('extract','--from',$arc1,'--to',$target1)
Check '解压成功' ($lastCode -eq 0) ('exit=' + $lastCode + ' ' + $out)
Check '主程序已自动放入' (Test-Path (Join-Path $target1 'game_scarlett_master.exe')) '没复制'
Check '四件套齐全' ((Test-Path (Join-Path $target1 'gameos.xvd')) -and (Test-Path (Join-Path $target1 'appxmanifest.xml')) -and (Test-Path (Join-Path $target1 'MicrosoftGame.Config'))) '缺系统文件'
Check '输出提到主程序' ($out -match '主程序') $out
Check '压缩包已删除' (@(Get-ChildItem $arc1 -File).Count -eq 0) ('剩 ' + @(Get-ChildItem $arc1 -File).Count)

Write-Host '[2] 四件套不全（没有 exe\）→ 不删压缩包'
$src2 = Join-Path $Root 'src2'
New-Item -ItemType Directory -Force -Path $src2 | Out-Null
[IO.File]::WriteAllBytes((Join-Path $src2 'random.bin'), (New-Object byte[] 2097152))
$arc2 = Join-Path $Root 'arc2'
MakeRar $src2 $arc2
$before = @(Get-ChildItem $arc2 -File).Count
$out = Run @('extract','--from',$arc2,'--to',(Join-Path $Root 'game2'))
Check '解压整体失败（四件套不全）' ($lastCode -eq 1) ('exit=' + $lastCode + ' ' + $out)
Check '报错说明四件套不全' ($out -match '四件套') $out
Check '压缩包保留' (@(Get-ChildItem $arc2 -File).Count -eq $before) '被删了'

Write-Host '[3] 已解压时，界面不显示"解压游戏本体"按钮'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Get-Process GTA6Box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
$probe = Join-Path $Root 'probe'
New-Item -ItemType Directory -Force -Path (Join-Path $probe 'data') | Out-Null
Copy-Item $shell (Join-Path $probe 'GTA6Box.exe') -Force
$shell = Join-Path $probe 'GTA6Box.exe'
$cfg = @{ Server='https://chuanpiao.ltd/gta6'; GameDir='D:\GTA6\extracted\GTA6.Xbox.v1.0.2.1-CYBERLEEK'; AutoStart=$false; PayloadDir=''; LaunchScript='play.ps1' } | ConvertTo-Json
Set-Content (Join-Path $probe 'data\config.json') -Value $cfg -Encoding UTF8
$p = Start-Process -FilePath $shell -ArgumentList @('--tray','--first-run','--root',$probe) -PassThru
Start-Sleep -Seconds 6
$win = Get-Process GTA6Box -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $win) { Check '面板能打开' $false '没有窗口' }
else {
    $el = [Windows.Automation.AutomationElement]::FromHandle($win.MainWindowHandle)
    $all = $el.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
    $texts = @(); for ($i=0; $i -lt $all.Count; $i++){ $n = $all.Item($i).Current.Name; if ($n -and $n.Trim()){ $texts += $n.Trim() } }
    Check '面板能打开' $true ''
    Check '已解压 → 不显示「解压游戏本体」' (-not ($texts -contains '解压游戏本体')) ('控件: ' + ($texts -join ' | '))
    Check '界面显示已解压路径' ([bool]($texts | Where-Object { $_ -match 'GTA6.Xbox' })) ''
}
Get-Process GTA6Box -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host '解压增强验证通过' -ForegroundColor Green } else { Write-Host '有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
