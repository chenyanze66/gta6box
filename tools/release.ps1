# 一次性发布：客户端 + 运行环境，同一个版本号
# 用法: tools\release.ps1 -PayloadDir <GTA6Box VODKA 运行环境目录>  （本地 dev 已切 VODKA，发布前先跑 pack-payload 生成同号目录）
param(
    [Parameter(Mandatory)][string]$PayloadDir,
    # 可选：AMD 显卡用的运行环境目录
    [string]$PayloadDirAmd,
    [string]$Version = (Get-Date).ToString('yyyy.MM.dd.HHmm'),
    [string]$Server = 'https://chuanpiao.ltd/gta6',
    [string]$AdminBase = 'https://chuanpiao.ltd/gta6-ops-k7m3x9',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112',
    [string]$SiteFiles = '/opt/memory-sync/nav-site/gta6box/files',
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $repo 'dist\GTA6Box.exe'

if (-not $SkipBuild) {
    Write-Host '[1/6] 构建客户端'
    $out = Join-Path $env:TEMP ('gta6-release-' + $Version)
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    dotnet publish (Join-Path $repo 'src\GTA6Box.Shell.Wpf\GTA6Box.Shell.Wpf.csproj') -c Release -r win-x64 `
        --self-contained true -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -o $out --nologo -v q | Out-Null
    Copy-Item (Join-Path $out 'gta6box-shell-wpf.exe') $dist -Force
}
$ver = (Get-Item $dist).VersionInfo.ProductVersion
if ($ver -notmatch '^\d{4}\.\d{2}\.\d{2}\.\d{4}$') { throw "客户端版本号不合法: $ver" }
$Version = $ver
Write-Host ('     版本: ' + $Version)

# 上传前包结构前检：必须在 [2/6] 打包之前通过，缺件或版本不一致时不打包、不上传。
$payloadRoot = $PayloadDir
if (-not (Test-Path -LiteralPath $payloadRoot -PathType Container)) {
    throw ('运行环境目录不存在：' + $payloadRoot)
}
$payloadProblems = @()
$vodkaPath = Join-Path $payloadRoot 'bin\vodka.exe'
if (-not (Test-Path -LiteralPath $vodkaPath -PathType Leaf)) {
    $payloadProblems += '缺少 bin\vodka.exe（2026-12-15 起运行环境为 VODKA）'
} else {
    $vodkaBytes = (Get-Item -LiteralPath $vodkaPath).Length
    if ($vodkaBytes -lt 25 * 1MB) {
        $payloadProblems += ('bin\vodka.exe 只有 ' + $vodkaBytes + ' 字节，小于 25MB')
    }
}
$shaderDir = Join-Path $payloadRoot 'bin\shader-replace'
if (-not (Test-Path -LiteralPath $shaderDir -PathType Container)) {
    $payloadProblems += '缺少 bin\shader-replace 目录（VODKA 要求与 vodka.exe 同层）'
} else {
    $shaderCount = @(Get-ChildItem -LiteralPath $shaderDir -Recurse -File).Count
    if ($shaderCount -lt 150) { $payloadProblems += ('bin\shader-replace 只有 ' + $shaderCount + ' 个文件，少于 150') }
}
$binDir = Join-Path $payloadRoot 'bin'
if (-not (Test-Path -LiteralPath $binDir -PathType Container)) {
    $payloadProblems += '缺少 bin 目录'
} else {
    $binCount = @(Get-ChildItem -LiteralPath $binDir -Recurse -File).Count
    if ($binCount -lt 200) {
        $payloadProblems += ('bin 目录下只有 ' + $binCount + ' 个文件，少于 200 个')
    }
}
foreach ($reqRuntime in @('bin\D3D12\D3D12Core.dll', 'bin\dlss\nvngx_dlss.dll', 'bin\fsr\amd_fidelityfx_upscaler_dx12.dll', 'bin\streamline\sl.interposer.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payloadRoot $reqRuntime) -PathType Leaf)) { $payloadProblems += ('缺少运行库 ' + $reqRuntime) }
}
foreach ($requiredFile in @('runtime.json', 'play.ps1', 'quality-preset.ps1')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payloadRoot $requiredFile) -PathType Leaf)) {
        $payloadProblems += ('缺少 ' + $requiredFile)
    }
}
$modsDir = Join-Path $payloadRoot 'mods'
if (-not (Test-Path -LiteralPath $modsDir -PathType Container)) {
    $payloadProblems += '缺少 mods 目录'
} else {
    $modsCount = @(Get-ChildItem -LiteralPath $modsDir -Recurse -File).Count
    if ($modsCount -lt 50) {
        $payloadProblems += ('mods 目录下只有 ' + $modsCount + ' 个文件，少于 50 个')
    }
}
# 版本一致性：与 pack-payload 同口径，仅忽略前导 v 与大小写；dev 后缀保留。
$runtimePath = Join-Path $payloadRoot 'runtime.json'
$playPath = Join-Path $payloadRoot 'play.ps1'
if ((Test-Path -LiteralPath $runtimePath -PathType Leaf) -and (Test-Path -LiteralPath $playPath -PathType Leaf)) {
    $runtimeInfo = $null
    $runtimeParsed = $false
    try {
        $runtimeInfo = Get-Content -LiteralPath $runtimePath -Raw -Encoding UTF8 | ConvertFrom-Json
        $runtimeParsed = $true
    } catch {
        $payloadProblems += ('runtime.json 不是有效 JSON：' + $_.Exception.Message)
    }
    # 统一版本口径（2026-12-15）：唯一版本源是 runtime.json.version；必须与客户端 ProductVersion（$Version）相同。
    # 不再要求 play.ps1 第一行写内核版本，也不展示 VODKA 上游 0.7.x 作为内核版本。
    $runtimeVersion = ''
    if ($runtimeParsed) {
        if ($null -ne $runtimeInfo -and $null -ne $runtimeInfo.version) { $runtimeVersion = ([string]$runtimeInfo.version).Trim() }
        if (-not $runtimeVersion) { $payloadProblems += 'runtime.json 缺 version' }
        $name = '' + $runtimeInfo.name
        if ($name -ne 'vodka') { $payloadProblems += ('runtime.json.name=' + $name + '，期望 vodka') }
        if ($runtimeVersion) {
            $normRuntime = $runtimeVersion.TrimStart('v', 'V').ToLowerInvariant()
            if ($normRuntime -ne $Version.ToLowerInvariant()) {
                $payloadProblems += ('版本不一致：runtime.json.version=' + $runtimeVersion + '，客户端=' + $Version)
            }
        }
    }
}
if ($payloadProblems.Count -gt 0) {
    throw ('运行环境包前检失败（' + $payloadRoot + '）：' + ($payloadProblems -join '；'))
}

Write-Host '[2/6] 打包运行环境'
$zip = Join-Path $env:TEMP ('payload-' + $Version + '.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
Push-Location $PayloadDir
& 'C:\Program Files\7-Zip\7z.exe' a -tzip -mx=1 $zip '*' -r | Out-Null
Pop-Location
Write-Host ('     ' + [math]::Round((Get-Item $zip).Length/1MB,1) + ' MB')

$tok = (ssh -i $Key $Srv 'grep GTA6_ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
if (-not $tok) { throw '取不到 admin token' }

# Publish-failure rollback (2026-12-15): upload endpoints switch the live manifest immediately; back up the old manifest on the server first and restore it on any failure.
$manifestBak = '/opt/gta6/files/manifest.pre-' + $Version + '.json'
$bkOut = ssh -i $Key $Srv ('test -f /opt/gta6/files/manifest.json && cp -a /opt/gta6/files/manifest.json ' + $manifestBak + ' && echo manifest-backed-up') 2>&1 | Out-String
if ($bkOut -notmatch 'manifest-backed-up') { throw 'pre-release manifest backup failed; nothing uploaded' }
Write-Host ('     manifest backup -> ' + $manifestBak)

try {

Write-Host '[3/6] 上传运行环境（同号）'
$r1 = curl.exe -sS --max-time 900 -X POST -H ('X-Admin-Token: ' + $tok) `
    -H 'Content-Type: application/octet-stream' --data-binary ('@' + $zip) `
    ($AdminBase + '/api/admin/upload/payload-archive?version=' + $Version)
$j1 = $r1 | ConvertFrom-Json
if (-not $j1.ok) { throw ('运行环境上传失败: ' + $r1) }
Write-Host ('     ' + $j1.files + ' 文件 / ' + [math]::Round($j1.bytes/1MB,1) + ' MB, zip ' + [math]::Round($j1.archive.size/1MB,1) + ' MB')

Write-Host '[4/6] 上传客户端（同号）'
# 148MB 按服务器实测上行 205 KB/s 约需 12 分钟，300 秒必然超时；与运行环境同一口径给 900。
$r2 = curl.exe -sS --max-time 900 -X POST -H ('X-Admin-Token: ' + $tok) `
    -H 'Content-Type: application/octet-stream' --data-binary ('@' + $dist) `
    ($AdminBase + '/api/admin/upload/client?version=' + $Version)
$j2 = $r2 | ConvertFrom-Json
if (-not $j2.ok) { throw ('客户端上传失败: ' + $r2) }
Write-Host ('     ' + [math]::Round($j2.size/1MB,1) + ' MB，已通知 ' + $j2.kicked + ' 台设备')

if ($PayloadDirAmd) {
    Write-Host '[4.5/6] 打包并上传 AMD 运行环境'
    $zipAmd = Join-Path $env:TEMP ('payload-amd-' + $Version + '.zip')
    if (Test-Path $zipAmd) { Remove-Item $zipAmd -Force }
    Push-Location $PayloadDirAmd
    & 'C:\Program Files\7-Zip\7z.exe' a -tzip -mx=1 $zipAmd '*' -r | Out-Null
    Pop-Location
    $rAmd = curl.exe -sS --max-time 900 -X POST -H ('X-Admin-Token: ' + $tok) -H 'Content-Type: application/octet-stream' --data-binary ('@' + $zipAmd) ($AdminBase + '/api/admin/upload/payload-archive?version=' + $Version + '&variant=amd')
    $jAmd = $rAmd | ConvertFrom-Json
    if (-not $jAmd.ok) { throw ('AMD 运行环境上传失败: ' + $rAmd) }
    Write-Host ('     ' + $jAmd.files + ' 文件, zip ' + [math]::Round($jAmd.archive.size/1MB,1) + ' MB')
}
Write-Host '[5/6] 全员放行 + 官网同步'
$null = Invoke-WebRequest ($AdminBase + '/api/rollout') -Method Post -Headers @{'X-Admin-Token'=$tok} `
    -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes('{"mode":"all","percent":100}')) -UseBasicParsing
# 官网那份和 /c/ 里那份是同一个字节，重新 scp 148MB 要十几分钟、纯属浪费。
# 两个目录在同一个文件系统（实测设备号同为 /dev/vda3），ln -f 秒完成、不多占空间。
$clientDir = '/opt/gta6/files/client'
# 不靠版本号拼文件名：直接从刚更新过的 manifest 里取 client.url 的真实文件名，
# 服务端怎么命名就用什么，避免"命名规则与假设不一致"导致硬链接找不到源。
$urlLeaf = ''
try {
    $latestNow = curl.exe -s --max-time 20 ($Server + '/api/latest') | ConvertFrom-Json
    if ($latestNow.client.url) { $urlLeaf = (($latestNow.client.url -split '/') | Where-Object { $_ }) | Select-Object -Last 1 }
} catch { $urlLeaf = '' }
if (-not $urlLeaf) { throw '取不到 client.url，无法确定 /c/ 里的壳文件名，停发版（不做 scp 兜底，避免白传 148MB）' }
# 这个文件名来自服务端返回，会被拼进远端 shell 命令，必须白名单校验，不许带任何元字符。
if ($urlLeaf -notmatch '^[A-Za-z0-9._-]+$') { throw ('client.url 文件名含非法字符，拒绝拼进远端命令：' + $urlLeaf) }
$remoteLeaf = $urlLeaf
Write-Host ('     /c/ 壳文件名（取自 manifest client.url）：' + $remoteLeaf)
$lnCmd = 'test -f ' + $clientDir + '/' + $remoteLeaf + ' && ln -f ' + $clientDir + '/' + $remoteLeaf + ' ' + $SiteFiles + '/GTA6Box.exe && chmod 644 ' + $SiteFiles + '/GTA6Box.exe && stat -c %s ' + $SiteFiles + '/GTA6Box.exe'
Write-Host ('     硬链接：' + $clientDir + '/' + $remoteLeaf + ' -> ' + $SiteFiles + '/GTA6Box.exe')
$eapSite = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$lnOut = ssh -i $Key $Srv $lnCmd 2>&1 | Out-String
$lnRc = $LASTEXITCODE
$ErrorActionPreference = $eapSite
if ($lnOut.Trim()) { Write-Host ('     ' + $lnOut.Trim()) }
if ($lnRc -ne 0) {
    # 排障信息直接给到位：列出 client 目录现有文件，人工一眼看出服务端实际落盘名。
    $ErrorActionPreference = 'Continue'
    $lsOut = ssh -i $Key $Srv ('ls -l ' + $clientDir) 2>&1 | Out-String
    $ErrorActionPreference = $eapSite
    Write-Host ('     ' + $clientDir + ' 现有文件：')
    if ($lsOut.Trim()) { Write-Host ('     ' + ($lsOut.Trim() -replace "`n", "`n     ")) }
    throw ('官网硬链接失败（退出码 ' + $lnRc + '）：源 ' + $clientDir + '/' + $remoteLeaf + ' 不存在或链接失败。官网 GTA6Box.exe 仍是旧版本，需要人工处理；不做 scp 兜底，避免又白传 148MB')
}

Write-Host '[6/6] 校验'
$m = curl.exe -s --max-time 20 ($Server + '/api/latest') | ConvertFrom-Json
if ($m.latest -ne $Version -or $m.client.version -ne $Version) {
    throw ('版本没对齐: latest=' + $m.latest + ' client=' + $m.client.version)
}
Write-Host ('     manifest latest=' + $m.latest + '  client=' + $m.client.version + '  mode=' + $m.mode)
Write-Host ('     压缩包 ' + [math]::Round($m.archive.size/1MB,1) + ' MB / 客户端 ' + [math]::Round($m.client.size/1MB,1) + ' MB')
Write-Host '发布完成'
} catch {
    $relErr = $_
    Write-Host ('[release] failed, restoring manifest: ' + $relErr.Exception.Message)
    try {
        $rb = ssh -i $Key $Srv ('cp -a ' + $manifestBak + ' /opt/gta6/files/manifest.json && echo manifest-restored') 2>&1 | Out-String
        Write-Host ('     ' + $rb.Trim())
    } catch { Write-Host ('     manifest restore failed, manual fix needed: ' + $_.Exception.Message) }
    throw
}
