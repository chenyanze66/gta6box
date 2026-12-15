<#
.SYNOPSIS
  GTA6Box VODKA 运行环境包打包闸（2026-12-15 切换）：结构闸 -> 统一版本写入 -> 打包 -> 包内回读。
.DESCRIPTION
  输入两个目录：VODKA 运行环境底包目录（-UpstreamDir：bin\vodka.exe、bin\shader-replace、运行库、mods 等）
   + 我们的覆盖层（-OverlayDir：play.ps1 / quality-preset.ps1 / runtime.json 等，覆盖同名）。
  版本口径（用户 2026-12-15 裁定）：**不单独保留内核版本，所有组件统一版本号**。
  唯一版本源是 -Version（GTA6Box 版本，如 2026.12.15.2150）；脚本把它写入 stage 的 runtime.json.version 与 BUILD.txt。
  VODKA 上游版本（0.7.x）只记在包内 VODKA_UPSTREAM.txt / 清单里作来源记录，不进入界面版本号。
  失败输出 PACK-FAIL [E-XXX] 退出码 1；成功输出 PACK-OK 退出码 0。
.EXAMPLE
  powershell -File tools\pack-payload.ps1 -UpstreamDir E:\GTA6Box-work\vodka-pack-base -OverlayDir payload -Version 2026.12.15.2150 -Out dist
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$UpstreamDir,
    [Parameter(Mandatory = $true)][string]$OverlayDir,
    [string]$Out = 'dist',
    [Parameter(Mandatory = $true)][string]$Version,
    [switch]$SyncVersion,   # 兼容旧调用：新口径下 -Version 即唯一版本源，无需二选一
    [switch]$KeepStage
)
$ErrorActionPreference = 'Stop'
function ConvertTo-Normalized([string]$Text) { if (-not $Text) { return '' }; return $Text.Trim().TrimStart('v', 'V').ToLowerInvariant() }
function Assert-VodkaShape([string]$StageDir) {
    $vodka = Join-Path $StageDir 'bin\vodka.exe'
    if (-not (Test-Path -LiteralPath $vodka -PathType Leaf)) { throw ('PACK-FAIL [E-MISSING-VODKA] 包内缺 bin\vodka.exe（' + $vodka + '）') }
    $vBytes = (Get-Item -LiteralPath $vodka).Length
    if ($vBytes -lt 25000000) { throw ('PACK-FAIL [E-VODKA-SMALL] bin\vodka.exe 只有 ' + $vBytes + 'B，小于 25,000,000 下限') }
    $shaderDir = Join-Path $StageDir 'bin\shader-replace'
    if (-not (Test-Path -LiteralPath $shaderDir -PathType Container)) { throw ('PACK-FAIL [E-NO-SHADER-REPLACE] 缺 bin\shader-replace\（VODKA 要求与 vodka.exe 同层）') }
    $shaderFiles = @(Get-ChildItem -LiteralPath $shaderDir -Recurse -File).Count
    if ($shaderFiles -lt 150) { throw ('PACK-FAIL [E-SHADER-REPLACE-SMALL] bin\shader-replace 只有 ' + $shaderFiles + ' 个文件（要求 ≥150）') }
    foreach ($req in @('bin\D3D12\D3D12Core.dll', 'bin\dlss\nvngx_dlss.dll', 'bin\fsr\amd_fidelityfx_upscaler_dx12.dll', 'bin\streamline\sl.interposer.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $StageDir $req) -PathType Leaf)) { throw ('PACK-FAIL [E-MISSING-RUNTIME] 缺 ' + $req) }
    }
    foreach ($top in @('play.ps1', 'quality-preset.ps1', 'runtime.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $StageDir $top) -PathType Leaf)) { throw ('PACK-FAIL [E-MISSING-TOP] 缺 ' + $top) }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $StageDir 'mods') -PathType Container)) { throw 'PACK-FAIL [E-NO-MODS] 缺 mods 目录' }
    $binFiles = @(Get-ChildItem -LiteralPath (Join-Path $StageDir 'bin') -Recurse -File).Count
    [pscustomobject]@{ VodkaPath = $vodka; VodkaBytes = $vBytes; ShaderFiles = $shaderFiles; BinFiles = $binFiles }
}
function Assert-UnifiedVersion([string]$StageDir, [string]$Ver) {
    $rjPath = Join-Path $StageDir 'runtime.json'
    $rj = Get-Content -LiteralPath $rjPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $name = ('' + $rj.name).Trim()
    if ($name -ne 'vodka') { throw ('PACK-FAIL [E-RUNTIME-NAME] runtime.json.name=' + $name + '，期望 vodka') }
    if ($name -ne $rj.name) { }
    $rj | Add-Member -NotePropertyName version -NotePropertyValue $Ver -Force
    ($rj | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $rjPath -Encoding UTF8
    $buildNote = 'GTA6Box ' + $Ver + ' · VODKA runtime'
    $upPath = Join-Path $StageDir 'VODKA_UPSTREAM.txt'
    if (Test-Path -LiteralPath $upPath) { $first = @(Get-Content -LiteralPath $upPath -Encoding UTF8 | Where-Object { $_.Trim().Length -gt 0 } | Select-Object -First 1); if ($first.Count -gt 0) { $buildNote = $buildNote + ' (upstream: ' + $first.Trim() + ')' } }
    Set-Content -LiteralPath (Join-Path $StageDir 'BUILD.txt') -Value @($buildNote, '统一版本口径：不单独保留内核版本；版本号与客户端/清单/服务器同号。') -Encoding UTF8
    $check = Get-Content -LiteralPath $rjPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if (('' + $check.version).Trim() -ne $Ver) { throw ('PACK-FAIL [E-VERSION-WRITE] 写入后 runtime.json.version=' + $check.version + '，期望 ' + $Ver) }
    [pscustomobject]@{ Name = ('' + $check.name).Trim(); Version = ('' + $check.version).Trim(); Build = $buildNote }
}
function Read-PackedRuntime([string]$ZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipObj = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $entry = $zipObj.Entries | Where-Object { $_.FullName -eq 'runtime.json' } | Select-Object -First 1
        if (-not $entry) { throw 'PACK-FAIL [E-PKG-RUNTIME] 包内根目录找不到 runtime.json' }
        $ms = New-Object System.IO.MemoryStream
        $stream = $entry.Open()
        try { $stream.CopyTo($ms) } finally { $stream.Dispose() }
        $bytes = $ms.ToArray()
        $sha = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)) -replace '-', '').ToLower()
        $text = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
        [pscustomobject]@{ Bytes = $bytes.Length; Sha256 = $sha; Json = ($text | ConvertFrom-Json) }
    } finally { $zipObj.Dispose() }
}
$stage = $null
try {
    if (-not (Test-Path -LiteralPath $UpstreamDir)) { throw ('PACK-FAIL [E-UPSTREAM-MISSING] 上游目录不存在：' + $UpstreamDir) }
    if (-not (Test-Path -LiteralPath $OverlayDir)) { throw ('PACK-FAIL [E-OVERLAY-MISSING] 覆盖层目录不存在：' + $OverlayDir) }
    if ($Version.Trim() -notmatch '^\d{4}\.\d{2}\.\d{2}\.\d{4}$') { throw ('PACK-FAIL [E-VERSION-FORMAT] -Version 必须形如 2026.12.15.2150（统一 GTA6Box 版本号），收到：' + $Version) }
    $ver = $Version.Trim()
    $norm = ConvertTo-Normalized $ver
    $stage = Join-Path $env:TEMP ('gta6box-pack-vodka-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item -Path (Join-Path $UpstreamDir '*') -Destination $stage -Recurse -Force
    Copy-Item -Path (Join-Path $OverlayDir '*') -Destination $stage -Recurse -Force
    Write-Host ('STAGE merged: upstream=' + @(Get-ChildItem -LiteralPath $UpstreamDir -Recurse -File).Count + ' files, overlay=' + @(Get-ChildItem -LiteralPath $OverlayDir -Recurse -File).Count + ' files -> ' + $stage)
    $exclExt = @('.log', '.torrent')
    $exclNames = @('.manifest.json', '.pending')
    $excluded = 0
    foreach ($ff in @(Get-ChildItem -LiteralPath $stage -Recurse -File)) {
        if (($exclNames -contains $ff.Name) -or ($exclExt -contains $ff.Extension.ToLower())) { Remove-Item -LiteralPath $ff.FullName -Force -ErrorAction SilentlyContinue; $excluded++ }
    }
    $shape = Assert-VodkaShape -StageDir $stage
    Write-Host ('GATE shape ok: bin\vodka.exe=' + $shape.VodkaBytes + 'B, shader-replace=' + $shape.ShaderFiles + ' files, bin files=' + $shape.BinFiles)
    $info = Assert-UnifiedVersion -StageDir $stage -Ver $ver
    Write-Host ('GATE unified version ok: runtime.json=' + $info.Name + ' ' + $info.Version + ' · BUILD=' + $info.Build)
    New-Item -ItemType Directory -Force -Path $Out | Out-Null
    $zip = Join-Path $Out ('payload-' + $norm + '.zip')
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
    $packed = Read-PackedRuntime -ZipPath $zip
    $pName = ('' + $packed.Json.name).Trim(); $pVer = ('' + $packed.Json.version).Trim()
    if ($pName -ne 'vodka' -or (ConvertTo-Normalized $pVer) -ne $norm) { Remove-Item -LiteralPath $zip -Force; throw ('PACK-FAIL [E-PKG-MISMATCH] 包内 runtime.json=' + $pName + ' ' + $pVer + '，期望 vodka ' + $ver + '；本次 zip 已删除') }
    $all = @(Get-ChildItem -LiteralPath $stage -Recurse -File); $sum = ($all | Measure-Object -Property Length -Sum).Sum
    $upNote = ''; $upPath = Join-Path $stage 'VODKA_UPSTREAM.txt'; if (Test-Path -LiteralPath $upPath) { $upNote = @(Get-Content -LiteralPath $upPath -Encoding UTF8 | Where-Object { $_.Trim().Length -gt 0 } | Select-Object -First 1) -join '' }
    $lines = @(
        ('version=' + $ver), ('version_normalized=' + $norm), ('runtime=' + $pName + ' ' + $pVer),
        ('unified_version=true'), ('upstream_note=' + $upNote), ('files=' + $all.Count), ('bytes=' + $sum),
        ('bin_files=' + $shape.BinFiles), ('vodka_exe_bytes=' + $shape.VodkaBytes), ('shader_replace_files=' + $shape.ShaderFiles),
        ('excluded_files=' + $excluded), ('runtime_json_bytes=' + $packed.Bytes), ('runtime_json_sha256=' + $packed.Sha256),
        ('upstream=' + $UpstreamDir), ('overlay=' + $OverlayDir), ('zip=' + (Split-Path -Leaf $zip)), ('zip_bytes=' + (Get-Item -LiteralPath $zip).Length)
    )
    $lines | Set-Content -LiteralPath (Join-Path $Out ($norm + '.txt')) -Encoding UTF8
    Write-Host ('PACK-OK ' + $ver + ' runtime=' + $pName + ' ' + $pVer + ' files=' + $all.Count + ' bytes=' + $sum + ' zip=' + (Split-Path -Leaf $zip))
    exit 0
}
catch { Write-Host $_.Exception.Message -ForegroundColor Red; exit 1 }
finally {
    if ($stage -and (Test-Path -LiteralPath $stage) -and -not $KeepStage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
    elseif ($stage) { Write-Host ('STAGE kept: ' + $stage) }
}