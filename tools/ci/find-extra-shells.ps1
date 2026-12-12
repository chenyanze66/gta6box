# tools\ci\find-extra-shells.ps1 — 全盘找"多余的壳"，机器上只许一个客户端。
# 老板原话：「要保证我电脑上只有一个」。清理是一次性的，这条是"能发现"：
# 每次构建都会重新生成产物，靠人去记不现实。
#
# 判据：安装根（默认 D:\GTA6Box）顶层那 1 个 GTA6Box.exe 之外的壳 exe 一律列出来；
# 近 24 小时内新生成的标 WARN（说明刚有构建/发布动作），其余标 INFO（历史遗留）。
# 只读：不删、不动、不启动任何 exe。
param(
    [string]$InstallRoot = 'D:\GTA6Box',
    [string[]]$ScanRoots = @('D:\GTA6Box', 'D:\Apps\GTA6Box'),
    [int]$RecentHours = 24
)

$ErrorActionPreference = 'SilentlyContinue'
$allow = Join-Path $InstallRoot 'GTA6Box.exe'
$now = Get-Date
$found = @()

foreach ($r in $ScanRoots) {
    if (-not (Test-Path $r)) { continue }
    Get-ChildItem $r -Recurse -File -Include 'GTA6Box.exe', '*gta6box-shell*.exe' |
        ForEach-Object {
            if ($_.FullName -eq $allow) { return }
            $ageH = ($now - $_.LastWriteTime).TotalHours
            $kind = if ($ageH -le $RecentHours) { 'WARN' } else { 'INFO' }
            $found += [pscustomobject]@{
                Kind = $kind; Path = $_.FullName; Bytes = $_.Length; AgeHours = [math]::Round($ageH, 1)
            }
        }
}

"allowed=$allow"
"extra_total=$($found.Count) warn=$(@($found | Where-Object Kind -eq 'WARN').Count)"
foreach ($f in $found | Sort-Object AgeHours) {
    "$($f.Kind) $($f.Path)  $($f.Bytes)B  age=$($f.AgeHours)h"
}
if ($found.Count -eq 0) { "RESULT PASS"; exit 0 }
"RESULT WARN extra_shells=$($found.Count)（只告警不阻塞：构建产物属正常，但人不该去双击它们）"
exit 0
