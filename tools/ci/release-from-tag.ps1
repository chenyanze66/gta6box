# 由 Gitee 上的 tag 触发发布。
#   rc-*  → 只发调试环境（gta6-dev）
#   v*    → 生产发布，必须显式设 GTA6_ALLOW_PROD_RELEASE=1 才执行
# 已发布 tag 记录在 reports/ci/released-tags.txt，不重复发。
param(
    [string]$Repo = '',
    [string]$PayloadDir = 'D:\Apps\Larp-payload',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112'
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$stateDir = Join-Path $Repo 'reports\ci'
New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
$stateFile = Join-Path $stateDir 'released-tags.txt'
if (-not (Test-Path $stateFile)) { [IO.File]::WriteAllText($stateFile, '') }
$done = @(Get-Content $stateFile | Where-Object { $_.Trim().Length -gt 0 })

function Upload-File([string]$Base, [string]$Token, [string]$Path, [string]$Query, [int]$TimeoutSec) {
    $args = @('-sS', '--max-time', $TimeoutSec.ToString(), '-X', 'POST',
              '-H', ('X-Admin-Token: ' + $Token), '-H', 'Content-Type: application/octet-stream',
              '--data-binary', ('@' + $Path), ($Base + $Query))
    $resp = & curl.exe @args 2>&1 | Out-String
    return $resp
}

Push-Location $Repo
git fetch origin --tags --quiet 2>$null
$tags = @(git tag --list 'v*'; git tag --list 'rc-*')
Pop-Location

$found = 0
foreach ($tag in ($tags | Sort-Object)) {
    if ($done -contains $tag) { continue }
    $isProd = $tag -like 'v*'
    $isRc = $tag -like 'rc-*'
    if (-not $isProd -and -not $isRc) { continue }
    $found++
    if ($isProd -and $env:GTA6_ALLOW_PROD_RELEASE -ne '1') {
        Write-Host ('[release] 跳过生产 tag ' + $tag + '（未设 GTA6_ALLOW_PROD_RELEASE=1）')
        continue
    }
    Write-Host ('[release] 发现 tag ' + $tag + ' → ' + $(if ($isProd) { '生产' } else { '调试环境' }))
    if ($isProd) {
        & (Join-Path $Repo 'tools\release.ps1') -PayloadDir $PayloadDir
        if ($LASTEXITCODE -ne 0) { Write-Host '[release] 生产发布失败'; exit 1 }
    } else {
        $out = Join-Path $env:TEMP ('gta6-rc-' + $tag)
        if (Test-Path $out) { Remove-Item $out -Recurse -Force }
        & dotnet publish (Join-Path $Repo 'src\GTA6Box.Client.App\GTA6Box.Client.App.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out --nologo -v q | Out-Null
        $exe = Join-Path $out 'gta6box-shell.exe'
        $ver = (Get-Item $exe).VersionInfo.ProductVersion
        $zip = Join-Path $env:TEMP ('payload-rc-' + $tag + '.zip')
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Push-Location $PayloadDir
        & 'C:\Program Files\7-Zip\7z.exe' a -tzip -mx=1 $zip '*' -r | Out-Null
        Pop-Location
        $stok = (& ssh -i $Key $Srv 'grep GTA6_ADMIN_TOKEN /opt/gta6-staging/.env | cut -d= -f2').Trim()
        $r1 = Upload-File 'https://chuanpiao.ltd/gta6-dev/api/admin' $stok $zip ('/upload/payload-archive?version=' + $ver) 900
        $r2 = Upload-File 'https://chuanpiao.ltd/gta6-dev/api/admin' $stok $exe ('/upload/client?version=' + $ver) 300
        if ($r1 -notmatch '"ok":true' -or $r2 -notmatch '"ok":true') {
            Write-Host ('[release] 调试环境发布失败: ' + $r1 + ' | ' + $r2)
            exit 1
        }
        Write-Host ('[release] 调试环境已发布 ' + $ver)
    }
    Add-Content -Path $stateFile -Value $tag -Encoding UTF8
}
if ($found -eq 0) { Write-Host '[release] 没有待发布的 tag' }
