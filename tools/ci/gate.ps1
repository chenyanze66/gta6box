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

# gate 启动时在哪个分支，结束时就必须回到哪个分支。
# 今天两次把提交落到 test 上，根因就是 gate 跑完停在 test 不回来——脚本不能指望人不顺手。
$startBranch = (git rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
if (-not $startBranch -or $startBranch -eq 'HEAD') { $startBranch = $From }

# -Promote 固定走 test → release；普通门禁走 From → To。入口处立即固定两边完整 SHA。
if ($Promote) { $From = 'test'; $To = 'release' }

function Get-BranchTipSha([string]$Name) {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $raw = (git rev-parse --verify --quiet ('refs/heads/' + $Name + '^{commit}') 2>$null | Out-String).Trim()
    $rc = $LASTEXITCODE
    $ErrorActionPreference = $eap
    if ($rc -ne 0 -or $raw -notmatch '^[0-9a-fA-F]{40}$') { return '' }
    return $raw.ToLowerInvariant()
}

$fromSha = Get-BranchTipSha $From
if (-not $fromSha) {
    Write-Host ('[gate] 无法把源分支 ' + $From + ' 解析为完整提交 SHA，终止')
    Pop-Location
    exit 1
}
$toSha = Get-BranchTipSha $To
if (-not $toSha) {
    Write-Host ('[gate] 无法把目标分支 ' + $To + ' 解析为完整提交 SHA，终止')
    Pop-Location
    exit 1
}
Write-Host ('[gate] 固定提交：' + $From + '=' + $fromSha + '，' + $To + '=' + $toSha)

function Assert-BranchNotMoved([string]$Name, [string]$ExpectedSha, [string]$Stage) {
    $actual = Get-BranchTipSha $Name
    if ($actual -ne $ExpectedSha) {
        $wasShort = if ($ExpectedSha.Length -ge 7) { $ExpectedSha.Substring(0, 7) } else { $ExpectedSha }
        $nowShort = if ($actual.Length -ge 7) { $actual.Substring(0, 7) } elseif ($actual) { $actual } else { '(不存在)' }
        throw ('[gate] 分支 ' + $Name + ' 在' + $Stage + '已移动：固定 ' + $wasShort + '，当前 ' + $nowShort + '；终止，不使用新提交继续')
    }
}

# 门禁专属推送：只推入口固定（或合并后确认）的 SHA，写一次性令牌，钩子校验后立即删除。
function Invoke-GatePush([System.Collections.IDictionary]$Refs) {
    $guard = Join-Path $Repo '.git\gate-approved'
    $lines = @()
    $refspecs = @()
    foreach ($name in @($Refs.Keys)) {
        $ref = 'refs/heads/' + $name
        $expected = ([string]$Refs[$name]).ToLowerInvariant()
        $sha = Get-BranchTipSha $name
        if (-not $sha) { throw ('取不到 ' + $name + ' 的提交号') }
        if ($sha -ne $expected) {
            throw ('[gate] 分支 ' + $name + ' 在推送前已移动：固定 ' + $expected.Substring(0, 7) + '，当前 ' + $sha.Substring(0, 7) + '；拒绝推送')
        }
        $lines += ([guid]::NewGuid().ToString('N') + '|' + $ref + '|' + $expected)
        # 直接推固定 SHA，不在 push 阶段重新按分支名解析最新提交。
        $refspecs += ($expected + ':' + $ref)
    }
    [IO.File]::WriteAllText($guard, ($lines -join [string][char]10), (New-Object Text.ASCIIEncoding))
    try {
        # 只认退出码。git 会把远端 banner、进度、"Switched to branch" 这类正常信息写到 stderr，
        # 在 $ErrorActionPreference='Stop' 下会被当成终止错误把脚本打断。同一类毛病今天踩了三次：
        # 冒烟（af7526c）、checkout（56c98ac）、本处 push。stderr 内容只落日志，绝不参与成败判定。
        $eapPush = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $pushOut = & git push origin @refspecs 2>&1 | Out-String
        $pushRc = $LASTEXITCODE
        $ErrorActionPreference = $eapPush
        if ($pushOut.Trim()) {
            foreach ($ln in ($pushOut -split "`n")) {
                if ($ln.Trim()) { Write-Host ('[gate][push] ' + $ln.TrimEnd()) }
            }
        }
        if ($pushRc -ne 0) { throw ('git push 失败，退出码 ' + $pushRc + '（上面 [gate][push] 打的是远端原话，据此判因）') }
    } finally {
        Remove-Item $guard -Force -ErrorAction SilentlyContinue
    }
}

# 从这里起，任何路径都可能切分支（含 -Promote 的 checkout release），
# 整段包进 try/finally：退出前一定把分支切回 $startBranch（含 throw 与各种 exit）。
try {
if ($Promote) {
    if (-not $ConfirmRelease) { Write-Host '发布合并必须人工确认：加 -ConfirmRelease'; Pop-Location; exit 2 }
    Assert-BranchNotMoved $From $fromSha '发版复核前'
    Assert-BranchNotMoved $To $toSha '发版复核前'
    # 发版同样要有 +2，且校验对象必须明确：test 头必须是 gate 产生的 merge，
    # 取它的第二父（被合入的来源提交）校验报告与签字——不靠回溯猜，也不校验 merge 自身。
    Write-Host '=== 发版前 +2 复核（版本维护） ==='
    $testSha = $fromSha
    $tParentsRaw = (git rev-list --parents -n 1 $testSha 2>$null | Out-String).Trim()
    $tParentsRc = $LASTEXITCODE
    if ($tParentsRc -ne 0) {
        Write-Host ('[gate] 读取 test 固定提交的父链失败（退出码 ' + $tParentsRc + '），不推进 release')
        Pop-Location
        exit 5
    }
    $tParents = @($tParentsRaw -split '\s+' | Where-Object { $_ })
    if ($tParents.Count -lt 3) {
        Write-Host '[gate] test 头不是 merge 提交：发版只接受经 gate 合入的 test（历史遗留请先归并）'
        Pop-Location
        exit 5
    }
    Write-Host ('[gate] 发版校验对象：test 第二父 ' + $tParents[2].Substring(0, 7))
    & (Join-Path $Repo 'tools\ci\sign.ps1') -Repo $Repo -Check -Head $tParents[2]
    $promoteSignRc = $LASTEXITCODE
    if ($promoteSignRc -ne 0) {
        Write-Host ('[gate] 发版复核未通过（退出码 ' + $promoteSignRc + '），不推进 release')
        Pop-Location
        exit 5
    }
    Assert-BranchNotMoved $From $fromSha '发版合并前'
    Assert-BranchNotMoved $To $toSha '发版合并前'
    $eapRel = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    git checkout $To
    $coRc = $LASTEXITCODE
    if ($coRc -ne 0) {
        $ErrorActionPreference = $eapRel
        Write-Host ('[gate] 发版切换分支失败（' + $To + '，退出码 ' + $coRc + '），未合并、未推送')
        Pop-Location
        exit 6
    }
    Assert-BranchNotMoved $To $toSha '切换发版目标分支后'
    git merge --no-ff $fromSha -m ('release: 合入 ' + $From + '（' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
    $mergeRc = $LASTEXITCODE
    if ($mergeRc -ne 0) {
        Write-Host ('[gate] 发版合并失败（退出码 ' + $mergeRc + '），开始回滚、不推送')
        $mergeHeadRaw = (git rev-parse -q --verify MERGE_HEAD 2>$null | Out-String).Trim()
        $mergeHeadRc = $LASTEXITCODE
        if ($mergeHeadRc -eq 0 -and $mergeHeadRaw) {
            git merge --abort
            $abortRc = $LASTEXITCODE
            if ($abortRc -ne 0) { Write-Host ('[gate] git merge --abort 失败（退出码 ' + $abortRc + '）') }
            else { Write-Host '[gate] 合并已中止（git merge --abort）' }
        } else {
            Write-Host ('[gate] 未处于合并状态，无需 git merge --abort（MERGE_HEAD 检出码 ' + $mergeHeadRc + '）')
        }
        git checkout $startBranch
        $backRc = $LASTEXITCODE
        $ErrorActionPreference = $eapRel
        if ($backRc -ne 0) {
            Write-Host ('[gate] 发版合并失败后切回原分支失败：' + $startBranch + '（退出码 ' + $backRc + '），未推送')
            Pop-Location
            exit 11
        }
        Write-Host ('[gate] 发版合并失败，已切回原分支 ' + $startBranch + '，未推送')
        Pop-Location
        exit 6
    }
    $mergedRaw = (git rev-parse --verify HEAD 2>$null | Out-String).Trim()
    $mergedRc = $LASTEXITCODE
    $ErrorActionPreference = $eapRel
    if ($mergedRc -ne 0 -or $mergedRaw -notmatch '^[0-9a-fA-F]{40}$') {
        Write-Host ('[gate] 发版合并后取不到 release 的固定提交 SHA（退出码 ' + $mergedRc + '），未推送')
        Pop-Location
        exit 6
    }
    $mergedSha = $mergedRaw.ToLowerInvariant()
    $mergeParentsRaw = (git rev-list --parents -n 1 $mergedSha 2>$null | Out-String).Trim()
    $mergeParentsRc = $LASTEXITCODE
    $mergeParents = @($mergeParentsRaw -split '\s+' | Where-Object { $_ })
    if ($mergeParentsRc -ne 0 -or $mergeParents.Count -lt 3 -or $mergeParents[1] -ne $toSha -or $mergeParents[2] -ne $fromSha) {
        Write-Host ('[gate] 发版合并结果与固定提交不符（期望第一父 ' + $toSha.Substring(0, 7) + '、第二父 ' + $fromSha.Substring(0, 7) + '），未推送')
        Pop-Location
        exit 6
    }
    Assert-BranchNotMoved $From $fromSha '发版合并后'
    Assert-BranchNotMoved $To $mergedSha '发版合并后'
    if ($Push) {
        Assert-BranchNotMoved $From $fromSha '发版推送前'
        $pushMap = [ordered]@{}
        $pushMap[$To] = $mergedSha
        Invoke-GatePush $pushMap
    }
    Pop-Location
    Write-Host '[gate] 已合并 test → release（finally 会把分支切回起点）'
    exit 0
}

# 没有可合入的提交就别跑评审：否则 diff 为空会假通过
$savedEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$aheadRaw = @(git rev-list --count ($toSha + '..' + $fromSha) 2>$null)
$countRc = $LASTEXITCODE
$ErrorActionPreference = $savedEap
if ($countRc -ne 0 -or $aheadRaw.Count -eq 0) {
    Write-Host ('[gate] git rev-list 失败（退出码 ' + $countRc + '，检查固定提交 ' + $To + '/' + $From + '）')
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

Assert-BranchNotMoved $From $fromSha '构建/冒烟后、评审前'
Assert-BranchNotMoved $To $toSha '构建/冒烟后、评审前'
$env:GTA6_SMOKE_RESULT = '通过'
Write-Host '=== 3/4 AI 复检 ==='
# 评审方向：要合入的是 $From 相对 $To 的新提交，所以 diff 用 $toSha...$fromSha。
# 不要改成 From→To：那样在 dev 领先时差异为空，评审会假通过。
# 评审与签字均绑定入口固定的完整 SHA，不再引用会移动的分支名。
$reviewArgs = @{ Repo = $Repo; Base = $toSha; Head = $fromSha; Scope = $Scope; Policy = $Policy }
if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
    Write-Host '[gate] GTA6_CI_SKIP_REVIEW=1，本次跳过 AI 复检（仅本地演练）'
    $reviewArgs['AllowMissingKey'] = $true
}
& (Join-Path $Repo 'tools\ci\review.ps1') @reviewArgs
$rc = $LASTEXITCODE
if ($rc -eq 3) { Write-Host '[gate] AI 复检不通过（P1/P2），不合并'; Pop-Location; exit 3 }
if ($rc -eq 4) { Write-Host '[gate] AI 复检不可用，不合并'; Pop-Location; exit 4 }

Assert-BranchNotMoved $From $fromSha 'AI 复检后、签字检查前'
Assert-BranchNotMoved $To $toSha 'AI 复检后、签字检查前'
# 第四道：版本维护 +2 复核。AI 报告必须与本次 head SHA 绑定且 P1=P2=0，否则不放行。
Write-Host '=== 4/4 +2 复核（版本维护） ==='
if ($env:GTA6_CI_SKIP_REVIEW -eq '1') {
    Write-Host '[gate] 演练模式：跳过 +2 复核（正式合并必须去掉 GTA6_CI_SKIP_REVIEW）'
} else {
    # 逐提交校验：区间里每个提交都必须有干净报告 + 2 签字，只查 HEAD 等于前面几个提交没人看
    $commits = @(git rev-list ($toSha + '..' + $fromSha) 2>$null)
    Write-Host ('[gate] 区间内 ' + $commits.Count + ' 个提交，逐个校验报告与签字')
    $bad = @()
    foreach ($cm in $commits) {
        $shortCm = $cm.Substring(0, 7)
        & (Join-Path $Repo 'tools\ci\sign.ps1') -Repo $Repo -Check -Head $cm | Out-Null
        $rcCm = $LASTEXITCODE
        if ($rcCm -ne 0) { $bad += ($shortCm + '(rc=' + $rcCm + ')') } else { Write-Host ('  ' + $shortCm + ' OK') }
    }
    if ($bad.Count -gt 0) {
        Write-Host ('[gate] 以下提交缺干净报告或 +2 签字：' + ($bad -join ', '))
        Write-Host '[gate] rc=5 缺签字 / 6 P1P2 未清 / 7 缺报告（分批报告见 reports/ai-review/batches）'
        Pop-Location
        exit 5
    }
    Write-Host '[gate] 区间内每个提交都有干净报告与 +2 签字'
}

Assert-BranchNotMoved $From $fromSha '签字检查后、合并前'
Assert-BranchNotMoved $To $toSha '签字检查后、合并前'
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
        Write-Host '[gate] 缺 .git/hooks/pre-push，拒绝推送（先运行 tools\ci\install-hooks.ps1）'
        Pop-Location
        exit 8
    }
    if ((Test-Path $hookTpl) -and ((Get-Content $hookPath -Raw) -replace "`r`n", "`n") -ne ((Get-Content $hookTpl -Raw) -replace "`r`n", "`n")) {
        Write-Host '[gate] .git/hooks/pre-push 与 tools\ci\pre-push 不一致，拒绝推送（先运行 tools\ci\install-hooks.ps1 重装模板）'
        Pop-Location
        exit 8
    }
}

# 合并前工作区必须干净：脏工作区会让 checkout 失败，而旧版本没检查返回码，会假报「已合并」
$dirtyNow = @(git status --porcelain)
if ($dirtyNow.Count -gt 0) {
    Write-Host ('[gate] 工作区有未提交改动，拒绝合并（先提交或清理）：' + ($dirtyNow -join '; '))
    Pop-Location
    exit 6
}
Assert-BranchNotMoved $From $fromSha '合并前'
Assert-BranchNotMoved $To $toSha '合并前'
# git 把 "Switched to branch ..." 写到 stderr，在 $ErrorActionPreference='Stop' 下会被当成
# 终止错误把脚本打断（表现为"门禁跑完四项却什么都没合并"）。这里只认退出码，不看 stderr。
$eapGit = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
git checkout $To
$coRc = $LASTEXITCODE
if ($coRc -ne 0) {
    $ErrorActionPreference = $eapGit
    Write-Host ('[gate] 切到目标分支失败（' + $To + '，退出码 ' + $coRc + '），未合并')
    Pop-Location
    exit 6
}
$ErrorActionPreference = $eapGit
Assert-BranchNotMoved $To $toSha '切换到目标分支后'
$ErrorActionPreference = 'Continue'
# 合并固定源 SHA；操作完成后再核对第一父为固定目标 SHA、第二父为固定源 SHA。
git merge --no-ff $fromSha -m ('merge: ' + $From + ' → ' + $To + '（流水线+AI复检通过 ' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
$mergeRc = $LASTEXITCODE
if ($mergeRc -ne 0) {
    Write-Host ('[gate] 合并失败（退出码 ' + $mergeRc + '，冲突或脏工作区），开始回滚、未推送')
    $mergeHeadRaw = (git rev-parse -q --verify MERGE_HEAD 2>$null | Out-String).Trim()
    $mergeHeadRc = $LASTEXITCODE
    if ($mergeHeadRc -eq 0 -and $mergeHeadRaw) {
        git merge --abort
        $abortRc = $LASTEXITCODE
        if ($abortRc -ne 0) { Write-Host ('[gate] git merge --abort 失败（退出码 ' + $abortRc + '）') }
        else { Write-Host '[gate] 合并已中止（git merge --abort）' }
    } else {
        Write-Host ('[gate] 未处于合并状态，无需 git merge --abort（MERGE_HEAD 检出码 ' + $mergeHeadRc + '）')
    }
    git checkout $startBranch
    $backRc = $LASTEXITCODE
    $ErrorActionPreference = $eapGit
    if ($backRc -ne 0) {
        Write-Host ('[gate] 合并失败后切回原分支失败：' + $startBranch + '（退出码 ' + $backRc + '），未推送')
        Pop-Location
        exit 11
    }
    Write-Host ('[gate] 合并失败，已切回原分支 ' + $startBranch + '，未推送')
    Pop-Location
    exit 6
}
$mergedRaw = (git rev-parse --verify HEAD 2>$null | Out-String).Trim()
$mergedRc = $LASTEXITCODE
$ErrorActionPreference = $eapGit
if ($mergedRc -ne 0 -or $mergedRaw -notmatch '^[0-9a-fA-F]{40}$') {
    Write-Host ('[gate] 合并后取不到固定提交 SHA（退出码 ' + $mergedRc + '），未推送')
    Pop-Location
    exit 6
}
$mergedSha = $mergedRaw.ToLowerInvariant()
$mergeParentsRaw = (git rev-list --parents -n 1 $mergedSha 2>$null | Out-String).Trim()
$mergeParentsRc = $LASTEXITCODE
$mergeParents = @($mergeParentsRaw -split '\s+' | Where-Object { $_ })
if ($mergeParentsRc -ne 0 -or $mergeParents.Count -lt 3 -or $mergeParents[1] -ne $toSha -or $mergeParents[2] -ne $fromSha) {
    Write-Host ('[gate] 合并结果与固定提交不符（期望第一父 ' + $toSha.Substring(0, 7) + '、第二父 ' + $fromSha.Substring(0, 7) + '），未推送')
    Pop-Location
    exit 6
}
Assert-BranchNotMoved $From $fromSha '合并后'
Assert-BranchNotMoved $To $mergedSha '合并后'
if ($Push) {
    Assert-BranchNotMoved $From $fromSha '推送前'
    Assert-BranchNotMoved $To $mergedSha '推送前'
    # 两条线一起推：只推 $To 会让 dev 永远留在本地，仓库两条线悄悄不同步。
    # 去重：$From 与 $To 相同（如 -From test -To test）时，重复 refspec 会让 push 直接失败。
    $pushShas = @{}
    $pushShas[$From] = $fromSha
    $pushShas[$To] = $mergedSha
    $pushRefs = @(@($From, $To) | Select-Object -Unique)
    $pushMap = [ordered]@{}
    foreach ($n in $pushRefs) { $pushMap[$n] = $pushShas[$n] }
    Invoke-GatePush $pushMap

    # 收尾自检：四道门全绿之后，本地两条线与 origin 的 SHA 必须逐一等于固定值；
    # 任何一对不等就响亮失败并打印期望/本地/远端 SHA，绝不静默返回 0。
    $eapChk = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $bad = @()
    foreach ($n in @(@($From, $To) | Select-Object -Unique)) {
        $wantSha = ([string]$pushShas[$n]).ToLowerInvariant()
        $lSha = Get-BranchTipSha $n
        # 远端取真值：ls-remote 直接问服务器，不用本地 remote-tracking 缓存，
        # 否则 push 成功后缓存滞后会把成功误判成"不同步"。
        $rRaw = (git ls-remote origin ('refs/heads/' + $n) 2>$null | Out-String).Trim()
        $rRc = $LASTEXITCODE
        $rSha = if ($rRaw) { (($rRaw -split '\s+')[0]).ToLowerInvariant() } else { '' }
        $wantShort = if ($wantSha.Length -ge 7) { $wantSha.Substring(0, 7) } else { $wantSha }
        $lShort = if ($lSha.Length -ge 7) { $lSha.Substring(0, 7) } elseif ($lSha) { $lSha } else { '(无)' }
        $rShort = if ($rSha.Length -ge 7) { $rSha.Substring(0, 7) } elseif ($rSha) { $rSha } else { '(无)' }
        $ok = ($wantSha -and $lSha -eq $wantSha -and $rRc -eq 0 -and $rSha -eq $wantSha)
        Write-Host ('[gate] 收尾自检 ' + $n.PadRight(5) + ' 固定 ' + $wantShort + ' / 本地 ' + $lShort + ' / origin ' + $rShort + '  ' + $(if ($ok) { '一致' } else { '不一致' }))
        if (-not $ok) { $bad += ($n + '(固定=' + $wantShort + ' 本地=' + $lShort + ' 远端=' + $rShort + ' ls-remoteRc=' + $rRc + ')') }
    }
    $ErrorActionPreference = $eapChk
    if ($bad.Count -gt 0) {
        Write-Host '[gate] 收尾自检失败：本地或远端未对齐固定提交，仓库两条线已经分家'
        Write-Host ('[gate] ' + ($bad -join ' ; '))
        Pop-Location
        exit 10
    }
    Write-Host ('[gate] 收尾自检通过：' + $From + ' / ' + $To + ' 本地与 origin SHA 与固定值一致')
}
Pop-Location
Write-Host ('[gate] 已合并 ' + $From + ' → ' + $To)
} finally {
    # 无论成功、throw 还是任何 exit 路径，都把分支切回 gate 启动时那一条。
    # 切不回去就响亮失败：分支留在 test 上，下一次顺手提交就会落错。
    $eapBack = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $curBranch = (git -C $Repo rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
    if ($curBranch -ne $startBranch) {
        git -C $Repo checkout $startBranch 2>$null | Out-Null
        $coBackRc = $LASTEXITCODE
        $ErrorActionPreference = $eapBack
        if ($coBackRc -ne 0) {
            Write-Host ('[gate] 收尾切回分支失败：目标 ' + $startBranch + '，当前仍在 ' + $curBranch + '（退出码 ' + $coBackRc + '）')
            Write-Host '[gate] 常见原因是工作区有未提交改动挡住了 checkout；分支没切回去，下一次提交很可能落错分支'
            Write-Host '[gate] 本次以 11 退出。11 会覆盖本次流程原先的退出码，若上面还有别的失败原因，请按上面的日志判断，不要只看退出码'
            exit 11
        }
        Write-Host ('[gate] 收尾已切回分支：' + $startBranch + '（离开时在 ' + $curBranch + '）')
    } else {
        $ErrorActionPreference = $eapBack
        Write-Host ('[gate] 收尾分支：已在 ' + $startBranch)
    }
}
# 已实测（PowerShell 5.1）：try 里的 exit N 会先执行 finally，然后以 N 退出，本行根本不会被执行——
# 所以这里不会覆盖任何失败退出码；只有 finally 里切回分支失败时才以 11 覆盖原码，那已在日志中明示。
exit 0
