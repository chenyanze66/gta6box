# 门禁：dev → test 自动合并；test → release 需人工确认。
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [string]$From = 'dev',
    [string]$To = 'test',
    [switch]$NoMerge,
    [switch]$Push,
    [switch]$Promote,
    [switch]$ConfirmRelease,
    [ValidateSet('full','product')][string]$Scope = 'product',
    [ValidateSet('strict','severity','block-p1')][string]$Policy = 'block-p1'
)
$ErrorActionPreference = 'Stop'
Push-Location $Repo

# 门禁专属推送：写一次性令牌，钩子校验后立即删除，不依赖任何全局环境变量
function Invoke-GatePush([string[]]$Refs) {
    $guard = Join-Path $Repo '.git\gate-approved'
    $epoch = [DateTimeOffset]::Now.ToUnixTimeSeconds()
    $lines = @()
    foreach ($name in $Refs) {
        $ref = 'refs/heads/' + $name
        $sha = (git rev-parse --verify $ref).Trim()
        if ($LASTEXITCODE -ne 0 -or -not $sha) { throw ('取不到 ' + $name + ' 的提交号') }
        $lines += ([guid]::NewGuid().ToString('N') + '|' + $ref + '|' + $sha)
    }
    [IO.File]::WriteAllText($guard, ($lines -join [string][char]10), (New-Object Text.ASCIIEncoding))
    try {
        & git push origin @Refs
        if ($LASTEXITCODE -ne 0) { throw ('git push 失败，退出码 ' + $LASTEXITCODE) }
    } finally {
        Remove-Item $guard -Force -ErrorAction SilentlyContinue
    }
}

if ($Promote) {
    if (-not $ConfirmRelease) { Write-Host '发布合并必须人工确认：加 -ConfirmRelease'; Pop-Location; exit 2 }
    # 发版同样要有 +2：release 只在有签核的 test 提交上推进。
    # -Check 内部：test 是 merge commit 时回溯第二父（被合入来源），普通提交时直接用自身，
    # 因此这里固定 -Head 'test' 是有意的，不代表校验 release..test 差异。
    Write-Host '=== 发版前 +2 复核（版本维护） ==='
    & (Join-Path $Repo 'tools\ci\sign.ps1') -Repo $Repo -Check -Head 'test'
    $promoteSignRc = $LASTEXITCODE
    if ($promoteSignRc -ne 0) {
        Write-Host ('[gate] 发版复核未通过（退出码 ' + $promoteSignRc + '），不推进 release')
        Pop-Location
        exit 5
    }
    git checkout release
    git merge --no-ff test -m ('release: 合入 test（' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
    if ($Push) { Invoke-GatePush @('release') }
    Pop-Location
    Write-Host '[gate] 已合并 test → release'
    exit 0
}

# 没有可合入的提交就别跑评审：否则 diff 为空会假通过
$savedEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$aheadRaw = @(git rev-list --count ($To + '..' + $From) 2>$null)
$countRc = $LASTEXITCODE
$ErrorActionPreference = $savedEap
if ($countRc -ne 0 -or $aheadRaw.Count -eq 0) {
    Write-Host ('[gate] git rev-list 失败（退出码 ' + $countRc + '，检查分支 ' + $To + '/' + $From + ' 是否存在）')
    Pop-Location
    exit 1
}
$aheadCount = [int]([string]$aheadRaw[0]).Trim()
if ($aheadCount -eq 0) {
    Write-Host ('[gate] ' + $From + ' 没有领先 ' + $To + ' 的提交，无需合并')
    Pop-Location
    exit 0
}
Write-Host ('[gate] 待合入 ' + $aheadCount + ' 个提交：' + $From + ' → ' + $To)

Write-Host '=== 1/4 构建 ==='
& (Join-Path $Repo 'tools\ci\build.ps1') -Repo $Repo
if ($LASTEXITCODE -ne 0) { Write-Host '[gate] 构建失败，终止'; Pop-Location; exit 1 }

$env:GTA6_BUILD_RESULT = '通过（0 错误）'
Write-Host '=== 2/4 冒烟 ==='
& (Join-Path $Repo 'tools\ci\smoke.ps1') -Repo $Repo
if ($LASTEXITCODE -ne 0) { Write-Host '[gate] 冒烟失败，终止'; Pop-Location; exit 1 }

$env:GTA6_SMOKE_RESULT = '通过'
Write-Host '=== 3/4 AI 复检 ==='
# 评审方向：要合入的是 $From 相对 $To 的新提交，所以 diff 用 $To...$From。
# 不要改成 From→To：那样在 dev 领先时差异为空，评审会假通过。
$reviewArgs = @{ Repo = $Repo; Base = $To; Head = $From; Scope = $Scope; Policy = $Policy }
if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
    Write-Host '[gate] GTA6_CI_SKIP_REVIEW=1，本次跳过 AI 复检（仅本地演练）'
    $reviewArgs['AllowMissingKey'] = $true
}
& (Join-Path $Repo 'tools\ci\review.ps1') @reviewArgs
$rc = $LASTEXITCODE
if ($rc -eq 3) { Write-Host '[gate] AI 复检不通过（P1/P2），不合并'; Pop-Location; exit 3 }
if ($rc -eq 4) { Write-Host '[gate] AI 复检不可用，不合并'; Pop-Location; exit 4 }

# 第四道：版本维护 +2 复核。AI 报告必须与本次 head SHA 绑定且 P1=P2=0，否则不放行。
Write-Host '=== 4/4 +2 复核（版本维护） ==='
if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
    Write-Host '[gate] 演练模式：跳过 +2 复核（正式合并必须去掉 GTA6_CI_SKIP_REVIEW）'
} else {
    & (Join-Path $Repo 'tools\ci\sign.ps1') -Repo $Repo -Check -Base $To -Head $From
    $signRc = $LASTEXITCODE
    if ($signRc -eq 5) { Write-Host '[gate] 缺 +2 复核签字，不合入（先 tools\ci\sign.ps1 -Verdict +2）'; Pop-Location; exit 5 }
    if ($signRc -eq 6) { Write-Host '[gate] AI 报告仍有 P1/P2，不合入'; Pop-Location; exit 6 }
    if ($signRc -eq 7) { Write-Host '[gate] 缺 AI 评审报告，不合入'; Pop-Location; exit 7 }
    if ($signRc -ne 0) { Write-Host ('[gate] +2 复核不可用（退出码 ' + $signRc + '），不合入'); Pop-Location; exit 5 }
}

if ($NoMerge) { Write-Host '[gate] 检查全部通过（未合并）'; Pop-Location; exit 0 }

# 推送前自证：演练开关不许产物；本机钩子必须与模板一致（钩子不被 git 跟踪，缺了就等于没保护）
if ($Push) {
    if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
        Write-Host '[gate] GTA6_CI_SKIP_REVIEW=1 的演练结果禁止推送（-Push 需真实评审）'
        Pop-Location
        exit 9
    }
    $hookPath = Join-Path $Repo '.git\hooks\pre-push'
    $hookTpl = Join-Path $Repo 'tools\ci\pre-push'
    if (-not (Test-Path $hookPath)) {
        Write-Host '[gate] 缺 .git/hooks/pre-push，拒绝推送（Copy-Item tools\ci\pre-push .git\hooks\pre-push）'
        Pop-Location
        exit 8
    }
    if ((Test-Path $hookTpl) -and ((Get-Content $hookPath -Raw) -replace "`r`n", "`n") -ne ((Get-Content $hookTpl -Raw) -replace "`r`n", "`n")) {
        Write-Host '[gate] .git/hooks/pre-push 与 tools\ci\pre-push 不一致，拒绝推送（先重装模板）'
        Pop-Location
        exit 8
    }
}

git checkout $To
git merge --no-ff $From -m ('merge: ' + $From + ' → ' + $To + '（流水线+AI复检通过 ' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
if ($Push) { Invoke-GatePush @($To) }
Pop-Location
Write-Host ('[gate] 已合并 ' + $From + ' → ' + $To)
