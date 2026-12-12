# tools\ci\smoke-shell-launch.ps1
# 壳「真的能起窗口」的冒烟（发版前由 L2 单独跑一次，**不进每轮 UITEST 门禁**）。
# 理由：门禁要快、稳、能反复跑；在里面 spawn 一个 148MB 单文件的 GUI 进程注定不稳。
#
# 用法：
#   pwsh -File tools\ci\smoke-shell-launch.ps1 [-Exe D:\GTA6Box\GTA6Box.exe] [-WaitSec 30] [-ColdStart]
#   -ColdStart  先清 %TEMP%\.net 下的单文件解压缓存，量"首次冷启动"
param(
    [string]$Exe = 'D:\GTA6Box\GTA6Box.exe',
    [int]$WaitSec = 30,
    [switch]$ColdStart
)

$ErrorActionPreference = 'Stop'
function Log($m) { "{0} {1}" -f (Get-Date -Format 'yyyy-MM-ddTHH:mm:ss'), $m }

if (-not (Test-Path $Exe)) { Log "FAIL exe_not_found=$Exe"; exit 2 }
Log ("exe=" + (Get-Item $Exe).FullName + " size=" + (Get-Item $Exe).Length)

if ($ColdStart) {
    $netTemp = Join-Path $env:TEMP '.net'
    if (Test-Path $netTemp) {
        try { Get-ChildItem $netTemp -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue } catch { }
        Log "coldstart cache cleared=$netTemp"
    } else { Log "coldstart cache not found=$netTemp (already cold)" }
}

$t0 = Get-Date
$p = Start-Process -FilePath $Exe -PassThru
$deadline = (Get-Date).AddSeconds($WaitSec)
$title = ''
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 250
    if ($p.HasExited) { break }
    try { $p.Refresh(); $title = $p.MainWindowTitle } catch { $title = '' }
    if ($title) { break }
}
$secs = [math]::Round(((Get-Date) - $t0).TotalSeconds, 2)

$alive = -not $p.HasExited
$ok = $alive -and ($title.Length -gt 0)
Log ("window_after=" + $secs + "s title=「" + $title + "」 alive=" + $alive)

# 只关自己起的这个，不碰 larp
try { $p | Stop-Process -Force -ErrorAction SilentlyContinue } catch { }

if ($ok) { Log "RESULT PASS"; exit 0 } else { Log "RESULT FAIL"; exit 1 }
