# 安装本地 git 钩子（一次性）。
param([string]$Repo = 'D:\Apps\GTA6Box')
$src = Join-Path $Repo 'tools\ci\pre-push'
$dst = Join-Path $Repo '.git\hooks\pre-push'
Copy-Item $src $dst -Force
Write-Host '已安装 pre-push：禁止直接推 test/release'