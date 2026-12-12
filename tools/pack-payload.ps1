<#
.SYNOPSIS
  GTA6Box 运行环境包打包闸：结构闸 -> 二进制版本闸（双锚点）-> 三处一致闸 -> 打包 -> 包内回读。
.DESCRIPTION
  输入两个目录：上游 larp 包解压目录（-UpstreamDir，为底）+ 我们的覆盖层（-OverlayDir，覆盖同名）。
  仓库 payload/ 只是覆盖层（9 个文件），单独打包会得到 10MB 空壳包，用户装上起不来。
  版本以 bin\larp.exe 里的字符串为硬证据：runtime.json 与 play.ps1 头注释都是我们自己写的字符串，
  两边能一起写错（1.1.8 就是这么来的），只有二进制不会撒谎。提取只用两条互证锚点，不做通用正则。
  失败统一输出 PACK-FAIL [E-XXX]，退出码 1；成功输出 PACK-OK，退出码 0。
.EXAMPLE
  pwsh tools\pack-payload.ps1 -UpstreamDir D:\pkg\larp -OverlayDir payload -Out dist
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$UpstreamDir,
    [Parameter(Mandatory = $true)][string]$OverlayDir,
    [string]$Out = 'dist',
    [string]$Version = '',
    [switch]$SyncVersion,
    [switch]$KeepStage
)

$ErrorActionPreference = 'Stop'
$LARP_MIN_BYTES = 15728640   # 15MB；实测 17,990,144 B
$BIN_MIN_FILES = 200         # 实测 268

function ConvertTo-Normalized {
    <# 只去前导 v 与大小写；dev 后缀不归一化（1.3.0 ≠ 1.3.0dev）。 #>
    param([string]$Text)
    if (-not $Text) { return '' }
    return $Text.Trim().TrimStart('v', 'V').ToLower()
}

function Assert-PayloadShape {
    <# 结构闸：先确认合出来的包"能跑"，再谈版本。 #>
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$StageDir)

    $larp = Join-Path $StageDir 'bin\larp.exe'
    if (-not (Test-Path -LiteralPath $larp)) {
        throw ('PACK-FAIL [E-MISSING-RUNTIME] 包内缺 bin\larp.exe（' + $larp + '）；-UpstreamDir 指错了，或只合并了覆盖层')
    }
    $larpBytes = (Get-Item -LiteralPath $larp).Length
    if ($larpBytes -lt $LARP_MIN_BYTES) {
        throw ('PACK-FAIL [E-MISSING-RUNTIME] bin\larp.exe 只有 ' + $larpBytes + 'B，小于 15MB 下限（实测应 17,990,144 B）')
    }

    $binDir = Join-Path $StageDir 'bin'
    $binFiles = @(Get-ChildItem -LiteralPath $binDir -Recurse -File).Count
    if ($binFiles -lt $BIN_MIN_FILES) {
        throw ('PACK-FAIL [E-EMPTY-BIN] bin\ 下只有 ' + $binFiles + ' 个文件，少于 200 下限（实测应 268）；多半没合并上游目录')
    }

    [pscustomobject]@{ LarpPath = $larp; LarpBytes = $larpBytes; BinFiles = $binFiles }
}

function Get-BinVersion {
    <# 二进制版本提取：只用两条互证锚点，各命中 1 次且必须相同。
       A: (vX.Y.Z[后缀])no LARP_* variable set
       B: skip submitting untouched title command lists(vX.Y.Z[后缀])
       这个 exe 里有 283 处依赖库版本串（0.2.4 x45、0.6.8 x35…），通用正则会乱撞。 #>
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$ExePath)

    $bytes = [IO.File]::ReadAllBytes($ExePath)
    $latin = [Text.Encoding]::GetEncoding(28591).GetString($bytes)   # Latin1：1 字节 = 1 字符，偏移即字节偏移

    $anchors = @(
        @{ Id = 'A'; Pattern = '(v\d+\.\d+\.\d+[a-z]{0,4})no LARP_\* variable set' },
        @{ Id = 'B'; Pattern = 'skip submitting untouched title command lists(v\d+\.\d+\.\d+[a-z]{0,4})' }
    )
    $found = @()
    foreach ($a in $anchors) {
        $ms = [regex]::Matches($latin, $a.Pattern)
        if ($ms.Count -ne 1) {
            throw ('PACK-FAIL [E-VERSION-ANCHOR] 锚点 ' + $a.Id + ' 命中 ' + $ms.Count + ' 次（要求正好 1 次）；上游可能改了提示串，需人工更新锚点，不许退回通用正则猜')
        }
        $found += [pscustomobject]@{ Id = $a.Id; Raw = $ms[0].Groups[1].Value; Offset = $ms[0].Index }
    }
    if ($found[0].Raw -ne $found[1].Raw) {
        throw ('PACK-FAIL [E-VERSION-ANCHOR-CONFLICT] 锚点 A=' + $found[0].Raw + ' @0x' + $found[0].Offset.ToString('X') + ' / B=' + $found[1].Raw + ' @0x' + $found[1].Offset.ToString('X') + ' 不一致')
    }

    [pscustomobject]@{
        Raw        = $found[0].Raw
        Normalized = (ConvertTo-Normalized $found[0].Raw)
        Anchors    = ('A@0x' + $found[0].Offset.ToString('X') + ',B@0x' + $found[1].Offset.ToString('X'))
    }
}

function Assert-RuntimeVersion {
    <# 三处一致闸：二进制（锚点值）/ runtime.json.version / play.ps1 头注释。
       归一化只去前导 v 与大小写，dev 后缀不归一化。
       -SyncVersion：以二进制为准改写 stage 内的 runtime.json 与 play.ps1 头注释（只改 stage，不动仓库）。 #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$StageDir,
        [Parameter(Mandatory = $true)]$Bin,
        [string]$ExpectVersion = '',
        [switch]$SyncVersion
    )

    $rjPath = Join-Path $StageDir 'runtime.json'
    $playPath = Join-Path $StageDir 'play.ps1'
    if (-not (Test-Path -LiteralPath $rjPath)) { throw ('PACK-FAIL [E-RUNTIME-MISSING] 找不到 runtime.json：' + $rjPath) }
    if (-not (Test-Path -LiteralPath $playPath)) { throw ('PACK-FAIL [E-PLAY-MISSING] 找不到 play.ps1：' + $playPath) }

    $rj = Get-Content -LiteralPath $rjPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $name = ('' + $rj.name).Trim()
    $rjVer = ('' + $rj.version).Trim()
    if (-not $name) { throw 'PACK-FAIL [E-RUNTIME-NAME] runtime.json 缺 name（界面品牌名取此处，禁止写死）' }

    $headLines = @(Get-Content -LiteralPath $playPath -TotalCount 5 -Encoding UTF8)
    $hm = [regex]::Match(($headLines -join "`n"), 'v?(\d+\.\d+\.\d+[a-z]*)')
    if (-not $hm.Success) { throw 'PACK-FAIL [E-VERSION-HEAD] play.ps1 头 5 行里找不到 x.y.z 版本号' }
    $playVer = $hm.Groups[1].Value

    if ($ExpectVersion -and (ConvertTo-Normalized $ExpectVersion) -ne $Bin.Normalized) {
        throw ('PACK-FAIL [E-VERSION-EXPECT] -Version=' + $ExpectVersion + ' 与二进制 ' + $Bin.Raw + ' 不一致')
    }

    $rjNorm = ConvertTo-Normalized $rjVer
    $playNorm = ConvertTo-Normalized $playVer

    if ($Bin.Normalized -ne $rjNorm -or $Bin.Normalized -ne $playNorm) {
        $detail = 'bin=' + $Bin.Raw + '(' + $Bin.Anchors + ') runtime.json=' + $rjVer + ' play.ps1=' + $playVer
        if (-not $SyncVersion) {
            throw ('PACK-FAIL [E-VERSION-BINARY-MISMATCH] ' + $detail + '；以二进制为准，确认后加 -SyncVersion 由脚本改写 stage 内两个文件')
        }
        Write-Warning ('三处版本不一致：' + $detail + '；按 -SyncVersion 以二进制为准改写（只改 stage）')

        $rj | Add-Member -NotePropertyName version -NotePropertyValue $Bin.Raw -Force
        ($rj | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $rjPath -Encoding UTF8

        $newHead = @()
        $replaced = $false
        foreach ($l in $headLines) {
            if (-not $replaced -and $l -match 'v?\d+\.\d+\.\d+[a-z]*') {
                $newHead += [regex]::Replace($l, 'v?\d+\.\d+\.\d+[a-z]*', $Bin.Raw, 1)
                $replaced = $true
            }
            else { $newHead += $l }
        }
        $rest = @(Get-Content -LiteralPath $playPath -Encoding UTF8 | Select-Object -Skip 5)
        Set-Content -LiteralPath $playPath -Value ($newHead + $rest) -Encoding UTF8
        Write-Warning ('play.ps1 头注释已改写为 ' + $Bin.Raw + '（只改 stage 副本；仓库 payload\play.ps1 必须同步修改，否则下次打包仍会拦）')

        $rj = Get-Content -LiteralPath $rjPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $rjVer = ('' + $rj.version).Trim()
        $playVer = ([regex]::Match(((Get-Content -LiteralPath $playPath -TotalCount 5 -Encoding UTF8) -join "`n"), 'v?(\d+\.\d+\.\d+[a-z]*)').Groups[1].Value)
        if ((ConvertTo-Normalized $rjVer) -ne $Bin.Normalized -or (ConvertTo-Normalized $playVer) -ne $Bin.Normalized) {
            throw ('PACK-FAIL [E-VERSION-SYNC] 改写后仍不一致：runtime.json=' + $rjVer + ' play.ps1=' + $playVer + ' bin=' + $Bin.Raw)
        }
    }

    $tag = ''
    $buildPath = Join-Path $StageDir 'BUILD.txt'
    if (Test-Path -LiteralPath $buildPath) { $tag = ((Get-Content -LiteralPath $buildPath -TotalCount 1 -Encoding UTF8) + '').Trim() }

    # BUILD.txt 渠道与二进制 dev 冲突时，界面整行隐藏（这里只记录冲突，不改文件）
    $tagConflict = $false
    if ($tag -and ($tag -match '(?i)stable') -and ($Bin.Normalized -match 'dev')) { $tagConflict = $true }

    [pscustomobject]@{
        Name        = $name
        Version     = $rjVer
        HeadVersion = $playVer
        BinVersion  = $Bin.Raw
        Normalized  = $Bin.Normalized
        BuildTag    = $tag
        TagConflict = $tagConflict
    }
}

function Read-PackedRuntime {
    <# 包内回读：从 zip 里取 runtime.json，返回字节数 / sha256 / 内容。 #>
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$ZipPath)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipObj = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $entry = $zipObj.Entries | Where-Object { $_.FullName -eq 'runtime.json' } | Select-Object -First 1
        if (-not $entry) { throw 'PACK-FAIL [E-PKG-RUNTIME] 包内根目录找不到 runtime.json（压缩根应为 payload 根）' }
        $ms = New-Object System.IO.MemoryStream
        $stream = $entry.Open()
        try { $stream.CopyTo($ms) } finally { $stream.Dispose() }
        $bytes = $ms.ToArray()
        $sha = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)) -replace '-', '').ToLower()
        $text = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
        $json = $text | ConvertFrom-Json
        [pscustomobject]@{ Bytes = $bytes.Length; Sha256 = $sha; Json = $json }
    }
    finally { $zipObj.Dispose() }
}

$stage = $null
try {
    if (-not (Test-Path -LiteralPath $UpstreamDir)) { throw ('PACK-FAIL [E-UPSTREAM-MISSING] 上游目录不存在：' + $UpstreamDir) }
    if (-not (Test-Path -LiteralPath $OverlayDir)) { throw ('PACK-FAIL [E-OVERLAY-MISSING] 覆盖层目录不存在：' + $OverlayDir) }

    # 1) 合并：上游为底，覆盖层覆盖同名文件
    $stage = Join-Path $env:TEMP ('gta6box-pack-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item -Path (Join-Path $UpstreamDir '*') -Destination $stage -Recurse -Force
    Copy-Item -Path (Join-Path $OverlayDir '*') -Destination $stage -Recurse -Force
    $upCount = @(Get-ChildItem -LiteralPath $UpstreamDir -Recurse -File).Count
    $ovCount = @(Get-ChildItem -LiteralPath $OverlayDir -Recurse -File).Count
    Write-Host ('STAGE merged: upstream=' + $upCount + ' files, overlay=' + $ovCount + ' files -> ' + $stage)

    # 1.5) 剔除客户端状态文件与 manifest 排除项（与 server 的 _rebuild_manifest 同口径）
    $exclExt   = @('.log', '.md', '.torrent')
    $exclNames = @('.manifest.json', '.pending')
    $exclRel   = @('VIctory-RTX/target/release/darner.exe')
    $excluded  = New-Object System.Collections.Generic.List[object]
    foreach ($f in @(Get-ChildItem -LiteralPath $stage -Recurse -File)) {
        $rel = $f.FullName.Substring($stage.Length + 1).Replace('\', '/')
        if ($exclNames -contains $f.Name -or $exclExt -contains $f.Extension.ToLower() -or $exclRel -contains $rel) {
            $excluded.Add([pscustomobject]@{ Rel = $rel; Bytes = $f.Length })
        }
    }
    foreach ($e in $excluded) { Remove-Item -LiteralPath (Join-Path $stage ($e.Rel -replace '/', '\')) -Force -ErrorAction SilentlyContinue }
    $exclBytes = ($excluded | Measure-Object -Property Bytes -Sum).Sum
    if (-not $exclBytes) { $exclBytes = 0 }
    Write-Host ('STAGE excluded: ' + $excluded.Count + ' files / ' + $exclBytes + 'B' + $(if ($excluded.Count) { ' (' + (($excluded | ForEach-Object { $_.Rel }) -join ', ') + ')' } else { '' }))

    # 2) 结构闸
    $shape = Assert-PayloadShape -StageDir $stage
    Write-Host ('GATE shape ok: bin\larp.exe=' + $shape.LarpBytes + 'B, bin\ files=' + $shape.BinFiles)

    # 3) 二进制版本闸（双锚点，唯一硬证据）
    $bin = Get-BinVersion -ExePath $shape.LarpPath
    Write-Host ('GATE bin version: ' + $bin.Raw + '  anchors=' + $bin.Anchors)

    # 4) 三处一致闸
    $info = Assert-RuntimeVersion -StageDir $stage -Bin $bin -ExpectVersion $Version -SyncVersion:$SyncVersion
    Write-Host ('GATE version ok: bin=' + $info.BinVersion + ' runtime.json=' + $info.Version + ' play.ps1=' + $info.HeadVersion + ' normalized=' + $info.Normalized)
    if ($info.TagConflict) { Write-Host 'GATE notice: BUILD.txt 渠道(stable) 与二进制(dev) 冲突 -> 界面该行整行隐藏（本闸只记录）' }

    # 5) 打包
    New-Item -ItemType Directory -Force -Path $Out | Out-Null
    $verTag = $info.Normalized
    $zip = Join-Path $Out ('payload-' + $verTag + '.zip')
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

    # 6) 包内回读
    $packed = Read-PackedRuntime -ZipPath $zip
    $pName = ('' + $packed.Json.name).Trim()
    $pVer = ('' + $packed.Json.version).Trim()
    if ($pName -ne $info.Name -or (ConvertTo-Normalized $pVer) -ne $info.Normalized) {
        Remove-Item -LiteralPath $zip -Force
        throw ('PACK-FAIL [E-PKG-MISMATCH] 包内 runtime.json=' + $pName + ' ' + $pVer + '，期望 ' + $info.Name + ' ' + $info.Version + '；本次 zip 已删除')
    }

    # 7) 清单
    $all = @(Get-ChildItem -LiteralPath $stage -Recurse -File)
    $sum = ($all | Measure-Object -Property Length -Sum).Sum
    $lines = @(
        ('version=' + $info.Version),
        ('version_normalized=' + $info.Normalized),
        ('runtime=' + $info.Name + ' ' + $info.Version),
        ('bin_version=' + $info.BinVersion),
        ('bin_version_anchors=' + $bin.Anchors),
        ('build_tag=' + $info.BuildTag),
        ('build_tag_conflict=' + $info.TagConflict.ToString().ToLower()),
        ('files=' + $all.Count),
        ('bytes=' + $sum),
        ('bin_files=' + $shape.BinFiles),
        ('larp_exe_bytes=' + $shape.LarpBytes),
        ('excluded_files=' + $excluded.Count),
        ('excluded_bytes=' + $exclBytes),
        ('runtime_json_bytes=' + $packed.Bytes),
        ('runtime_json_sha256=' + $packed.Sha256),
        ('upstream=' + $UpstreamDir),
        ('overlay=' + $OverlayDir),
        ('zip=' + (Split-Path -Leaf $zip)),
        ('zip_bytes=' + (Get-Item -LiteralPath $zip).Length)
    )
    $lines | Set-Content -LiteralPath (Join-Path $Out ($verTag + '.txt')) -Encoding UTF8

    Write-Host ('PACK-OK ' + $info.Version + ' runtime=' + $info.Name + ' ' + $info.Version + ' bin=' + $info.BinVersion + ' files=' + $all.Count + ' bytes=' + $sum + ' zip=' + (Split-Path -Leaf $zip))
    exit 0
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
finally {
    if ($stage -and (Test-Path -LiteralPath $stage) -and -not $KeepStage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
