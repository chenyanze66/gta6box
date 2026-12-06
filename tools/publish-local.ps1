# 把一段 payload 发布到服务端目录（本地或远端挂载点共用）
param(
    [Parameter(Mandatory)][string]$PayloadDir,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$FilesDir,
    [Parameter(Mandatory)][string]$BaseUrl,
    [string]$Exclude = '*.log,*.md,*.torrent'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $repo 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
if (-not (Test-Path $exe)) { throw ('先构建: ' + $exe) }

$versionDir = Join-Path (Join-Path $FilesDir 'payload') $Version
New-Item -ItemType Directory -Force -Path $versionDir | Out-Null

Write-Host ('[1/2] 复制 payload -> ' + $versionDir)
$robocopy = 'robocopy'
& robocopy $PayloadDir $versionDir /E /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw ('robocopy 失败: ' + $LASTEXITCODE) }

Write-Host '[2/2] 生成 manifest'
$manifest = Join-Path $FilesDir 'manifest.json'
& $exe pack --src $PayloadDir --version $Version --out $manifest --base-url $BaseUrl --exclude $Exclude | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'pack 失败' }
Write-Host ('完成: ' + $manifest)
