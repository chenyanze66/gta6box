# 版本维护复核（+2）：签发与校验。
# 规则：
#   P1 一律不放行（必须修掉）。
#   P2 两条路——修掉；或由版本维护写明理由签 -AcceptP2 承担责任（台账留证，可审计）。
#   签发/校验都必须绑定同一 SHA 的 AI 评审报告；报告事后补出更多 P1/P2 会自动让已签的 +2 失效。
#   报告优先取 merge commit 的「被合入来源提交」（第二父），避免发版被 merge commit 卡死。
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [string]$Sha = '',
    [ValidateSet('+2', '-2')][string]$Verdict = '+2',
    [string]$Reviewer = '版本维护及git管理员',
    [string]$Note = '',
    [string]$AcceptP2 = '',
    [switch]$Check,
    [string]$Base = 'test',
    [string]$Head = 'dev',
    [switch]$Status,
    [switch]$SelfTest,
    [switch]$AllowNoReport
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$LedgerRel = 'reviews/approvals.jsonl'

# ---------- 纯函数（自测直接调用） ----------
function Read-Ledger([string]$path) {
    if (-not (Test-Path $path)) { return @() }
    $lines = @(Get-Content $path -Encoding UTF8 | Where-Object { $_.Trim().Length -gt 0 })
    $out = @()
    foreach ($l in $lines) {
        try { $out += ($l | ConvertFrom-Json) } catch { }
    }
    return $out
}

function Get-Approval($entries, [string]$sha) {
    if (-not $entries -or $entries.Count -eq 0) { return $null }
    # 台账里存 7 位短 SHA；校验可能传完整 SHA。统一截到 7 位比较，避免长度不一致导致「签过却判未签」。
    $target = $sha.Trim().ToLower()
    if ($target.Length -lt 7) { return $null }
    $target = $target.Substring(0, 7)
    $best = $null
    foreach ($e in $entries) {
        if (-not $e) { continue }
        if ([string]$e.verdict -ne '+2') { continue }
        $s = ([string]$e.sha).Trim().ToLower()
        if ($s.Length -lt 7) { continue }
        if ($s.Substring(0, 7) -ne $target) { continue }
        if (-not $best) { $best = $e }
    }
    return $best
}

function Find-BatchReports([string]$reportDir, [string]$sha) {
    # 单提交 diff 超过 200k 字符必须分批复检；分批报告放在 batches/ 下，文件名带 -bN
    $dir = Join-Path $reportDir 'batches'
    if (-not (Test-Path $dir)) { return @() }
    $short = $sha
    if ($short.Length -gt 7) { $short = $short.Substring(0, 7) }
    return @(Get-ChildItem $dir -File -Filter ('*-' + $short + '-b*.md') -ErrorAction SilentlyContinue | Sort-Object Name)
}

function Get-BatchStats([string]$reportDir, [string]$sha) {
    $files = Find-BatchReports $reportDir $sha
    if ($files.Count -eq 0) { return @{ Count = 0; P1 = 0; P2 = 0; Ok = $false } }
    $p1 = 0; $p2 = 0; $ok = $true
    foreach ($f in $files) {
        $t = ''
        try { $t = [IO.File]::ReadAllText($f.FullName, [Text.Encoding]::UTF8) } catch { $ok = $false; continue }
        $st = Get-ReportStats $t
        $p1 += $st.P1; $p2 += $st.P2
        if (-not $st.Ok) { $ok = $false }
    }
    return @{ Count = $files.Count; P1 = $p1; P2 = $p2; Ok = $ok }
}

function Test-Approval($entries, [string]$sha) {
    return [bool](Get-Approval -entries $entries -sha $sha)
}

function Get-ReportStats([string]$text) {
    if ([string]::IsNullOrWhiteSpace($text)) { return @{ P1 = 0; P2 = 0; Ok = $false; Empty = $true } }
    $p1 = ([regex]::Matches($text, '(?m)^\|\s*P1\s*\|')).Count
    $p2 = ([regex]::Matches($text, '(?m)^\|\s*P2\s*\|')).Count
    $probe = $text.TrimStart([char[]]@(0xFEFF, 0x20, 0x09, 0x0D, 0x0A))
    $ok = $probe.StartsWith('# 代码评审报告')
    return @{ P1 = $p1; P2 = $p2; Ok = $ok; Empty = $false }
}

function Find-Report([string]$reportDir, [string]$sha) {
    if (-not (Test-Path $reportDir)) { return '' }
    $short = $sha
    if ($short.Length -gt 7) { $short = $short.Substring(0, 7) }
    $hit = @(Get-ChildItem $reportDir -File -Filter ('*-' + $short + '.md') -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    if ($hit.Count -eq 0) { return '' }
    return $hit[0].FullName
}

function Get-ReportShaMark([string]$text) {
    # 新报告末尾带 <!-- gta6-sha:<full> -->；旧报告没有标记，返回空串表示按文件名兼容
    if ([string]::IsNullOrWhiteSpace($text)) { return '' }
    $m = [regex]::Match($text, 'gta6-sha:\s*([0-9a-fA-F]{7,40})')
    if ($m.Success) { return $m.Groups[1].Value.ToLower() }
    return ''
}

function Test-ReportForSha([string]$path, [string]$sha) {
    if (-not $path) { return $false }
    $text = ''
    try { $text = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) } catch { return $false }
    $mark = Get-ReportShaMark $text
    # 没有 SHA 标记的旧报告一律不认：宁可用 -ForceReview 重跑，也不把签字绑到错的报告上
    if (-not $mark) { return $false }
    $target = $sha.Trim().ToLower()
    if ($target.Length -lt 7 -or $mark.Length -lt 7) { return $false }
    # 统一截 7 位比较：签发可能传短 SHA，报告里是完整 SHA
    return ($target.Substring(0, 7) -eq $mark.Substring(0, 7))
}

function Resolve-SignTarget([string[]]$candidates, [string]$reportDir) {
    # 依次尝试候选提交，返回第一个有「属于它自己的报告」的对象
    foreach ($c in $candidates) {
        if (-not $c) { continue }
        $r = Find-Report $reportDir $c
        if ($r -and (Test-ReportForSha $r $c)) { return @{ Sha = $c; Report = $r } }
    }
    return @{ Sha = $candidates[0]; Report = '' }
}

if ($SelfTest) {
    $fail = 0
    $tmp = Join-Path $env:TEMP ('gta6-sign-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    $led = Join-Path $tmp 'approvals.jsonl'
    $shaA = '6cb9586aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $shaB = '1234567bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
    $lines = @(
        ('{"time":"2026-12-12 20:10","sha":"' + $shaA.Substring(0, 7) + '","reviewer":"x","verdict":"+2","p2_accepted":1,"note":"P2 判定：平台假设"}'),
        ('{"time":"2026-12-12 20:11","sha":"' + $shaB.Substring(0, 7) + '","reviewer":"x","verdict":"-2","note":"bad"}')
    )
    [IO.File]::WriteAllText($led, ($lines -join [string][char]10), (New-Object Text.UTF8Encoding($false)))
    $entries = Read-Ledger $led
    if ($entries.Count -ne 2) { Write-Host '[selftest] 台账行数错'; $fail++ }
    if (-not (Test-Approval $entries $shaA)) { Write-Host '[selftest] 应识别 +2 通过但没识别'; $fail++ }
    if (Test-Approval $entries $shaB) { Write-Host '[selftest] -2 被当成 +2 放行'; $fail++ }
    if (Test-Approval $entries 'ffffffffffffffffffffffffffffffffffffffff') { Write-Host '[selftest] 无关 SHA 被放行'; $fail++ }
    if (Test-Approval -entries @() -sha $shaA) { Write-Host '[selftest] 空台账被放行'; $fail++ }
    # 反向匹配防线：台账存长 SHA、target 只有 7 位前缀，不能算命中
    $longRecord = @([pscustomobject]@{ sha = $shaA; verdict = '+2' })
    if (-not (Test-Approval -entries $longRecord -sha $shaA.Substring(0, 7))) { Write-Host '[selftest] 统一 7 位比较后长记录未识别'; $fail++ }
    if (-not (Test-Approval -entries $longRecord -sha $shaA)) { Write-Host '[selftest] 长记录同 SHA 未识别'; $fail++ }
    $ap = Get-Approval -entries $entries -sha $shaA
    if (-not $ap -or [int]$ap.p2_accepted -ne 1) { Write-Host '[selftest] 取不到 p2_accepted 记录'; $fail++ }

    $clean = "# 代码评审报告" + [char]10 + '| 级别 | 文件 | 片段 | 风险 |' + [char]10 + '|---|---|---|---|' + [char]10 + '| P4 | a.cs | 1 | 命名 |'
    $dirty = "# 代码评审报告" + [char]10 + '| 级别 | 文件 | 片段 | 风险 |' + [char]10 + '|---|---|---|---|' + [char]10 + '| P2 | b.cs | 9 | 状态错 |'
    $c = Get-ReportStats $clean
    $d = Get-ReportStats $dirty
    if ($c.P1 -ne 0 -or $c.P2 -ne 0 -or -not $c.Ok) { Write-Host '[selftest] 干净报告解析错'; $fail++ }
    if ($d.P2 -ne 1) { Write-Host '[selftest] P2 未识别'; $fail++ }
    if ((Get-ReportStats '').Ok) { Write-Host '[selftest] 空报告被判合格'; $fail++ }

    $rd = Join-Path $tmp 'ai-review'
    New-Item -ItemType Directory -Force -Path $rd | Out-Null
    $repFile = Join-Path $rd ('20261212-201500-' + $shaA.Substring(0, 7) + '.md')
    [IO.File]::WriteAllText($repFile, ($clean + [char]10 + '<!-- gta6-sha:' + $shaA + ' -->'), (New-Object Text.UTF8Encoding($false)))
    if (-not (Find-Report $rd $shaA)) { Write-Host '[selftest] 找不到 SHA 对应报告'; $fail++ }
    if ((Find-Report $rd '0000000')) { Write-Host '[selftest] 匹配到无关报告'; $fail++ }
    if (-not (Test-ReportForSha $repFile $shaA)) { Write-Host '[selftest] 报告与 SHA 标记不匹配未识别'; $fail++ }
    if ((Test-ReportForSha $repFile $shaB)) { Write-Host '[selftest] 报告被错配到别的 SHA'; $fail++ }
    $res = Resolve-SignTarget -candidates @('ffffffffffffff', $shaA) -reportDir $rd
    if ($res.Sha -ne $shaA) { Write-Host '[selftest] 候选回溯没找到正确提交'; $fail++ }

    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    if ($fail -eq 0) { Write-Host '[selftest] 通过（14 条）'; exit 0 }
    Write-Host ('[selftest] 失败 ' + $fail + ' 条')
    exit 1
}

Push-Location $Repo
$reportDir = Join-Path $Repo 'reports\ai-review'
$ledgerPath = Join-Path $Repo ($LedgerRel -replace '/', '\')

if ($Status) {
    $entries = Read-Ledger $ledgerPath
    Write-Host ('[sign] 台账 ' + $LedgerRel + ' 共 ' + $entries.Count + ' 条')
    $entries | Select-Object -Last 10 | ForEach-Object {
        Write-Host ('  ' + $_.time + '  ' + $_.sha + '  ' + $_.verdict + '  ' + $_.reviewer + '  +2P2=' + $_.p2_accepted + '  ' + $_.note)
    }
    Pop-Location
    exit 0
}

if ($Check) {
    $headSha = ''
    try { $headSha = (git rev-parse $Head 2>$null).Trim() } catch { }
    if (-not $headSha) { Write-Host ('[sign] 取不到 ' + $Head + ' 的提交号'); Pop-Location; exit 1 }

    # 候选顺序：merge 的被合入来源（第二父）→ 第一父 → HEAD 本身
    $cands = @($headSha)
    $parents = @((& git rev-list --parents -n 1 $headSha 2>$null) -split '\s+' | Where-Object { $_ })
    if ($parents.Count -ge 3) { $cands = @($parents[2]) + @($parents[1]) + @($headSha) }
    $pick = Resolve-SignTarget -candidates $cands -reportDir $reportDir
    $signSha = $pick.Sha
    $report = $pick.Report
    $entries = Read-Ledger $ledgerPath
    $appr = Get-Approval -entries $entries -sha $signSha
    $stats = @{ P1 = 0; P2 = 0; Ok = $false; Empty = $true }
    if ($report) { $stats = Get-ReportStats ([IO.File]::ReadAllText($report, [Text.Encoding]::UTF8)) }
    $reportName = '无'
    if ($report) { $reportName = Split-Path $report -Leaf }
    # 单提交 diff 超 200k 必须分批复检：主报告不存在时用该 SHA 的全部分批报告聚合判定
    $batchInfo = @{ Count = 0; P1 = 0; P2 = 0; Ok = $false }
    if (-not $report) {
        $batchInfo = Get-BatchStats $reportDir $signSha
        if ($batchInfo.Count -gt 0 -and $batchInfo.Ok) {
            $stats = @{ P1 = $batchInfo.P1; P2 = $batchInfo.P2; Ok = $true; Empty = $false }
            $reportName = '分批' + $batchInfo.Count + '份'
        }
    }
    $trace = ''
    if ($signSha -ne $headSha) { $trace = '（回溯到 ' + $signSha.Substring(0, 7) + '）' }
    Write-Host ('[sign] 待合入 ' + $Head + '=' + $headSha.Substring(0, 7) + $trace + '  +2=' + [bool]$appr + '  AI报告=' + $reportName + '  P1=' + $stats.P1 + ' P2=' + $stats.P2)
    Pop-Location

    if ($stats.Empty -or -not $stats.Ok) {
        if ($AllowNoReport) { Write-Host '[sign] 无可用 AI 报告（演练模式放行）'; exit 0 }
        Write-Host '[sign] 缺 AI 评审报告 → 不放行'; exit 7
    }
    if ($stats.P1 -gt 0) { Write-Host ('[sign] 报告有 P1=' + $stats.P1 + ' → 不放行（P1 不接受签字担责）'); exit 6 }
    if ($stats.P2 -gt 0) {
        # 签字绑定到「具体这一份报告」（SHA + 报告文件名），不靠 P2 条数——重跑评审条数会变
        $sameReport = ($appr -and ([string]$appr.report -eq $reportName))
        # 分批复检：报告名是聚合描述，签字只需绑定到这个 SHA 即可
        if (-not $sameReport -and $batchInfo.Count -gt 0) { $sameReport = [bool]$appr }
        if (-not $sameReport) {
            Write-Host ('[sign] 报告有 P2=' + $stats.P2 + '，台账里没有针对这份报告（' + $reportName + '）的担责签字 → 不放行')
            exit 6
        }
        Write-Host ('[sign] P2=' + $stats.P2 + ' 已由 ' + $appr.reviewer + ' 对报告 ' + $reportName + ' 签字担责：' + $appr.note)
    }
    if (-not $appr) { Write-Host '[sign] 缺 +2 复核签字 → 不放行'; exit 5 }
    Write-Host '[sign] 四道门已齐（构建/冒烟由 gate 负责，报告已核，+2 已签）'
    exit 0
}

# ---------- 签发 ----------
if (-not $Sha) {
    try { $Sha = (git rev-parse $Head 2>$null).Trim() } catch { }
}
if (-not $Sha) { Write-Host '[sign] 缺 -Sha（或 -Head 分支不存在）'; Pop-Location; exit 1 }
if ($Sha.Length -gt 7) { $shortSha = $Sha.Substring(0, 7) } else { $shortSha = $Sha }

$report = Find-Report $reportDir $Sha
if ($report -and -not (Test-ReportForSha $report $Sha)) { $report = '' }
$stats = @{ P1 = 0; P2 = 0; Ok = $false; Empty = $true }
if ($report) { $stats = Get-ReportStats ([IO.File]::ReadAllText($report, [Text.Encoding]::UTF8)) }
# 签发路径同样要认分批复检：单提交 diff 超 200k 截断时，报告只存在于 batches/
$batchSign = @{ Count = 0; P1 = 0; P2 = 0; Ok = $false }
if (-not $report) {
    $batchSign = Get-BatchStats $reportDir $Sha
    if ($batchSign.Count -gt 0 -and $batchSign.Ok) {
        $stats = @{ P1 = $batchSign.P1; P2 = $batchSign.P2; Ok = $true; Empty = $false }
    }
}

$p2Accepted = 0
if ($Verdict -eq '+2') {
    if ($stats.Empty -or -not $stats.Ok) {
        if (-not $AllowNoReport) {
            Write-Host ('[sign] 拒绝签发 +2：' + $shortSha + ' 没有有效 AI 评审报告（先跑 tools\ci\review.ps1）')
            Pop-Location
            exit 7
        }
        Write-Host '[sign] 警告：无 AI 报告仍签发（仅 -AllowNoReport 演练）'
    } else {
        if ($stats.P1 -gt 0) {
            Write-Host ('[sign] 拒绝签发 +2：报告有 P1=' + $stats.P1 + '，先修')
            Pop-Location
            exit 6
        }
        if ($stats.P2 -gt 0) {
            if (-not $AcceptP2) {
                Write-Host ('[sign] 报告有 P2=' + $stats.P2 + '：先修掉，或加 -AcceptP2 "判定理由" 签字担责')
                Pop-Location
                exit 6
            }
            if ($AcceptP2.Trim().Length -lt 10) {
                Write-Host '[sign] 拒绝：-AcceptP2 的判定理由太短（≥10 字，要写清为什么不是缺陷）'
                Pop-Location
                exit 6
            }
            $p2Accepted = $stats.P2
            if (-not $Note) { $Note = 'P2 判定：' + $AcceptP2.Trim() }
        }
    }
}

New-Item -ItemType Directory -Force -Path (Split-Path $ledgerPath -Parent) | Out-Null
$reportLeaf = ''
if ($report) { $reportLeaf = Split-Path $report -Leaf }
$escapeMark = ''
if ($AllowNoReport -and $Verdict -eq '+2') { $escapeMark = 'AllowNoReport' }
$entry = [ordered]@{
    time        = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
    sha         = $shortSha
    verdict     = $Verdict
    reviewer    = $Reviewer
    report      = $reportLeaf
    p1          = $stats.P1
    p2          = $stats.P2
    p2_accepted = $p2Accepted
    escape      = $escapeMark
    note        = $Note
}
$json = ($entry | ConvertTo-Json -Compress -Depth 4)
Add-Content -Path $ledgerPath -Value $json -Encoding UTF8
Write-Host ('[sign] 已记录 ' + $Verdict + ' ' + $shortSha + ' → ' + $LedgerRel)
if ($p2Accepted -gt 0) { Write-Host ('[sign] 已签字担责 P2=' + $p2Accepted) }
if ($Note) { Write-Host ('[sign] 备注：' + $Note) }
Pop-Location
exit 0
