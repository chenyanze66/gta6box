# 门禁：dev → test 自动合并；test → release 需人工确认。
# 用法：
#   tools\ci\gate.ps1                 # 跑流水线 + 评审，通过后把 dev 合并进 test
#   tools\ci\gate.ps1 -NoMerge        # 只跑检查，不合并
#   tools\ci\gate.ps1 -Promote        # 把 test 合并进 release（需 -ConfirmRelease）
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [string]$From = 'dev',
    [string]$To = 'test',
    [switch]$NoMerge,
    [switch]$Push,
    [switch]$Promote,
    [switch]$ConfirmRelease
)
$ErrorActionPreference = 'Stop'
Push-Location $Repo

if ($Promote) {
    if (-not $ConfirmRelease) { Write-Host '发布合并必须人工确认：加 -ConfirmRelease'; Pop-Location; exit 2 }
    git checkout release
    git merge --no-ff test -m ('release: 合入 test（' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
    if ($Push) {
    $env:GTA6_CI_APPROVED = '1'
    git push origin release
}
    Pop-Location
    Write-Host '[gate] 已合并 test → release'
    exit 0
}

Write-Host '=== 1/3 构建 ==='
& (Join-Path $Repo 'tools\ci\build.ps1') -Repo $Repo
if ($LASTEXITCODE -ne 0) { Write-Host '[gate] 构建失败，终止'; Pop-Location; exit 1 }

Write-Host '=== 2/3 冒烟 ==='
& (Join-Path $Repo 'tools\ci\smoke.ps1') -Repo $Repo
if ($LASTEXITCODE -ne 0) { Write-Host '[gate] 冒烟失败，终止'; Pop-Location; exit 1 }

Write-Host '=== 3/3 AI 复检 ==='
# 评审方向说明：本次要合入的是 $From 相对 $To 的新提交，
# 所以 diff 用 $To...$From。不要改成 From→To，那样在 dev 领先时差异为空，评审会假通过。
$reviewArgs = @{ Repo = $Repo; Base = $To; Head = $From }
if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
    Write-Host '[gate] GTA6_CI_SKIP_REVIEW=1，本次跳过 AI 复检（仅本地演练）'
    $reviewArgs['AllowMissingKey'] = $true
}
& (Join-Path $Repo 'tools\ci\review.ps1') @reviewArgs
$rc = $LASTEXITCODE
if ($rc -eq 3) { Write-Host '[gate] AI 复检不通过（P1/P2），不合并'; Pop-Location; exit 3 }
if ($rc -eq 4) { Write-Host '[gate] AI 复检不可用，不合并'; Pop-Location; exit 4 }

if ($NoMerge) { Write-Host '[gate] 检查全部通过（未合并）'; Pop-Location; exit 0 }

git checkout $To
git merge --no-ff $From -m ('merge: ' + $From + ' → ' + $To + '（流水线+AI复检通过 ' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
if ($Push) {
    $env:GTA6_CI_APPROVED = '1'
    git push origin $To
}
Pop-Location
Write-Host ('[gate] 已合并 ' + $From + ' → ' + $To)