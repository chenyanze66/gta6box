# 构建 + 跑全部场景；工作目录固定在 E 盘，不占 C 盘
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$env:GTABOX_WORK = 'E:\GTA6Box-work'
New-Item -ItemType Directory -Force -Path $env:GTABOX_WORK | Out-Null

Push-Location $PSScriptRoot
try {
    dotnet build GTA6Box.sln -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host '构建失败' -ForegroundColor Red; exit 1 }

    $exe = Join-Path $PSScriptRoot 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
    & $exe selftest
    $code = $LASTEXITCODE
    Write-Host ''
    if ($code -eq 0) { Write-Host '全部通过' -ForegroundColor Green } else { Write-Host '有失败项' -ForegroundColor Red }
    exit $code
}
finally { Pop-Location }
