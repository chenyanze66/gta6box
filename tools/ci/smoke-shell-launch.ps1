# tools\ci\smoke-shell-launch.ps1
# 壳「真的能起窗口」的冒烟（发版前由 L2 单独跑一次，**不进每轮 UITEST 门禁**）。
#
# ⚠ 2026-12-15 复核副作用（重要）：本脚本默认启的是真实安装的 exe（默认 -Exe D:\GTA6Box\GTA6Box.exe），
#   不带 --shot / GTA6BOX_UITEST，因此它会走正常启动路径：抢单实例互斥、自启自愈写 HKCU Run、
#   CacheCap/IniCleanup 改真实 root、建托盘、发心跳（running=true 后强杀，不会补 running=false）、
#   启 30s 后的更新调度（可能拉到 pending 壳并在退出时换壳）。不适合放进自动门禁，也不要用它测临时安装。
#   → 自动门禁里的 WPF 启动冒烟已改为 tools\ci\smoke.ps1 内用 `--shot` 一次性截图模式 + 临时安装根：
#     该模式不建互斥、不建托盘、不自启自愈、不启心跳/调度，不碰真实 D:\GTA6Box。
#   → 本脚本定位不变：仅发版前人工在真机上跑；运行前确认没有已在托盘的实例，跑完按需补一次退出心跳/恢复自启项。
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
