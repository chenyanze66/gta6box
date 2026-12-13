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
        # 只认退出码。git 会把远端 banner、进度、"Switched to branch" 这类正常信息写到 stderr，
        # 在 $ErrorActionPreference='Stop' 下会被当成终止错误把脚本打断。同一类毛病今天踩了三次：
        # 冒烟（af7526c）、checkout（56c98ac）、本处 push。stderr 内容只落日志，绝不参与成败判定。
        $eapPush = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $pushOut = & git push origin @Refs 2>&1 | Out-String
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
    # 发版同样要有 +2，且校验对象必须明确：test 头必须是 gate 产生的 merge，
    # 取它的第二父（被合入的来源提交）校验报告与签字——不靠回溯猜，也不校验 merge 自身。
    Write-Host '=== 发版前 +2 复核（版本维护） ==='
    $testSha = (git rev-parse test 2>$null).Trim()
    $tParents = @((git rev-list --parents -n 1 $testSha 2>$null) -split '\s+' | Where-Object { $_ })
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
    $eapRel = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    git checkout release
    git merge --no-ff test -m ('release: 合入 test（' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
    $ErrorActionPreference = $eapRel
    if ($Push) { Invoke-GatePush @('release') }
    Pop-Location
    Write-Host '[gate] 已合并 test → release（finally 会把分支切回起点）'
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
    # 逐提交校验：区间里每个提交都必须有干净报告 + 2 签字，只查 HEAD 等于前面几个提交没人看
    $commits = @(git rev-list ($To + '..' + $From) 2>$null)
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

# 合并前工作区必须干净：脏工作区会让 checkout 失败，而旧版本没检查返回码，会假报「已合并」
$dirtyNow = @(git status --porcelain)
if ($dirtyNow.Count -gt 0) {
    Write-Host ('[gate] 工作区有未提交改动，拒绝合并（先提交或清理）：' + ($dirtyNow -join '; '))
    Pop-Location
    exit 6
}
# git 把 "Switched to branch ..." 写到 stderr，在 $ErrorActionPreference='Stop' 下会被当成
# 终止错误把脚本打断（表现为"门禁跑完四项却什么都没合并"）。这里只认退出码，不看 stderr。
$eapGit = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
git checkout $To
$coRc = $LASTEXITCODE
if ($coRc -ne 0) { $ErrorActionPreference = $eapGit; Write-Host '[gate] 切到目标分支失败，未合并'; Pop-Location; exit 6 }
git merge --no-ff $From -m ('merge: ' + $From + ' → ' + $To + '（流水线+AI复检通过 ' + (Get-Date -Format 'yyyy-MM-dd HH:mm') + '）')
$mergeRc = $LASTEXITCODE
$ErrorActionPreference = $eapGit
if ($mergeRc -ne 0) {
    Write-Host '[gate] 合并失败（冲突或脏工作区），已回退到源分支，未推送'
    $ErrorActionPreference = 'Continue'
    git merge --abort 2>$null | Out-Null
    git checkout $From 2>$null | Out-Null
    $ErrorActionPreference = $eapGit
    Pop-Location
    exit 6
}
if ($Push) {
    # 两条线一起推：只推 $To 会让 dev 永远留在本地，仓库两条线悄悄不同步。
    # 去重：$From 与 $To 相同（如 -From test -To test）时，重复 refspec 会让 push 直接失败。
    $pushRefs = @(@($From, $To) | Select-Object -Unique)
    Invoke-GatePush $pushRefs

    # 收尾自检：四道门全绿之后，本地两条线与 origin 的 SHA 必须逐一相等；
    # 任何一对不等就响亮失败并打印两条线 SHA，绝不静默返回 0。
    $eapChk = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $bad = @()
    foreach ($n in @($From, $To)) {
        $lSha = (git rev-parse --verify ('refs/heads/' + $n) 2>$null | Out-String).Trim()
        # 远端取真值：ls-remote 直接问服务器，不用本地 remote-tracking 缓存，
        # 否则 push 成功后缓存滞后会把成功误判成"不同步"。
        $rRaw = (git ls-remote origin ('refs/heads/' + $n) 2>$null | Out-String).Trim()
        $rSha = if ($rRaw) { ($rRaw -split '\s+')[0] } else { '' }
        $lShort = if ($lSha.Length -ge 7) { $lSha.Substring(0, 7) } elseif ($lSha) { $lSha } else { '(无)' }
        $rShort = if ($rSha.Length -ge 7) { $rSha.Substring(0, 7) } elseif ($rSha) { $rSha } else { '(无)' }
        $ok = ($lSha -and $rSha -and $lSha -eq $rSha)
        Write-Host ('[gate] 收尾自检 ' + $n.PadRight(5) + ' 本地 ' + $lShort + ' / origin ' + $rShort + '  ' + $(if ($ok) { '一致' } else { '不一致' }))
        if (-not $ok) { $bad += ($n + '(本地=' + $lShort + ' 远端=' + $rShort + ')') }
    }
    $ErrorActionPreference = $eapChk
    if ($bad.Count -gt 0) {
        Write-Host '[gate] 收尾自检失败：本地与远端不同步，仓库两条线已经分家'
        Write-Host ('[gate] ' + ($bad -join ' ; '))
        Pop-Location
        exit 10
    }
    Write-Host ('[gate] 收尾自检通过：' + $From + ' / ' + $To + ' 本地与 origin SHA 一致')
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
