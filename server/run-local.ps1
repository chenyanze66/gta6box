# 本地起服务（默认 127.0.0.1:8767）
param(
    [int]$Port = 8767,
    [string]$DataDir = 'E:\GTA6Box-work\m2\data',
    [string]$FilesDir = 'E:\GTA6Box-work\m2\files'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$env:GTA6_DATA_DIR = $DataDir
$env:GTA6_FILES_DIR = $FilesDir
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $FilesDir 'payload') | Out-Null

Push-Location $PSScriptRoot
try { python -m uvicorn app:app --host 127.0.0.1 --port $Port --log-level info }
finally { Pop-Location }
