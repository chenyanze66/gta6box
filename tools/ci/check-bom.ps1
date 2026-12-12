# tools\ci\check-bom.ps1 — 交付脚本必须 UTF-8 with BOM（前 3 字节 EF BB BF）。
# 为什么要机器检查：工具改脚本会抹掉 BOM，PS 5.1 按 GBK 读中文就语法错。这个坑已经踩过两次
# （play.ps1 一次、smoke-shell-launch.ps1 一次），不能靠记性。
param([string]$Root = 'D:\Apps\GTA6Box', [string[]]$ExtraDirs = @())
$ErrorActionPreference = 'Stop'
$dirs = @((Join-Path $Root 'tools\ci'), (Join-Path $Root 'source\tools\ci')) + $ExtraDirs
$bad = @(); $n = 0
foreach ($d in $dirs) {
    if (-not (Test-Path $d)) { continue }
    foreach ($f in Get-ChildItem $d -Filter *.ps1 -File) {
        $n++
        $b = [IO.File]::ReadAllBytes($f.FullName)
        $bom = ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)
        if (-not $bom) { $bad += $f.FullName }
    }
}
"checked=$n missing_bom=$($bad.Count)"
foreach ($f in $bad) { "BLOCK no_bom=$f" }
if ($bad.Count -gt 0) { "RESULT BLOCK"; exit 3 }
"RESULT PASS"; exit 0