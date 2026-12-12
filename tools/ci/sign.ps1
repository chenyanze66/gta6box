# 版本维护复核（+2）：签发与校验。
# 铁律：签发 +2 必须绑定同 SHA 的 AI 评审报告，且报告 P1=P2=0；校验不通过一律不放行。
# 台账：reviews/approvals.jsonl（一行一条签核记录，可追溯谁在哪个 SHA 上放的）
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [string]$Sha = '',
    [ValidateSet('+2', '-2')][string]$Verdict = '+2',
    [string]$Reviewer = '版本维护及git管理员',
    [string]$Note = '',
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

function Test-Approval($entries, [string]$sha) {
    if (-not $entries -or $entries.Count -eq 0) { return $false }
    $target = $sha.Trim().ToLower()
    foreach ($e in $entries) {
        if (-not $e) { continue }
        if ([string]$e.verdict -ne '+2') { continue }
        $s = ([string]$e.sha).Trim().ToLower()
        if ($s.Length -lt 7) { continue }
        # 短 SHA 前缀匹配（7 位以上）
        if ($target.StartsWith($s) -or $s.StartsWith($target)) { return $true }
    }
    return $false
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

if ($SelfTest) {
    $fail = 0
    $tmp = Join-Path $env:TEMP ('gta6-sign-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    $led = Join-Path $tmp 'approvals.jsonl'
    $shaA = '6cb9586aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $shaB = '1234567bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
    $lines = @(
        ('{"time":"2026-12-12 20:10","sha":"' + $shaA.Substring(0, 7) + '","reviewer":"x","verdict":"+2","note":"ok"}'),
        ('{"time":"2026-12-12 20:11","sha":"' + $shaB.Substring(0, 7) + '","reviewer":"x","verdict":"-2","note":"bad"}')
    )
    [IO.File]::WriteAllText($led, ($lines -join [string][char]10), (New-Object Text.UTF8Encoding($false)))
    $entries = Read-Ledger $led
    if ($entries.Count -ne 2) { Write-Host '[selftest] 台账行数错'; $fail++ }
    if (-not (Test-Approval $entries $shaA)) { Write-Host '[selftest] 应识别 +2 通过但没识别'; $fail++ }
    if (Test-Approval $entries $shaB) { Write-Host '[selftest] -2 被当成 +2 放行'; $fail++ }
    if (Test-Approval $entries 'ffffffffffffffffffffffffffffffffffffffff') { Write-Host '[selftest] 无关 SHA 被放行'; $fail++ }
    if ((Test-Approval @() $shaA)) { Write-Host '[selftest] 空台账被放行'; $fail++ }

    $clean = "# 代码评审报告" + [char]10 + '| 级别 | 文件 | 片段 | 风险 |' + [char]10 + '|---|---|---|---|' + [char]10 + '| P4 | a.cs | 1 | 命名 |'
    $dirty = "# 代码评审报告" + [char]10 + '| 级别 | 文件 | 片段 | 风险 |' + [char]10 + '|---|---|---|---|' + [char]10 + '| P2 | b.cs | 9 | 状态错 |'
    $c = Get-ReportStats $clean
    $d = Get-ReportStats $dirty
    if ($c.P1 -ne 0 -or $c.P2 -ne 0 -or -not $c.Ok) { Write-Host '[selftest] 干净报告解析错'; $fail++ }
    if ($d.P2 -ne 1) { Write-Host '[selftest] P2 未识别'; $fail++ }
    if ((Get-ReportStats '').Ok) { Write-Host '[selftest] 空报告被判合格'; $fail++ }

    $rd = Join-Path $tmp 'ai-review'
    New-Item -ItemType Directory -Force -Path $rd | Out-Null
    [IO.File]::WriteAllText((Join-Path $rd '20261212-201500-abcdef1.md'), $clean, (New-Object Text.UTF8Encoding($false)))
    $found = Find-Report $rd 'abcdef1deadbeefdeadbeefdeadbeefdeadbeef'
    if (-not $found) { Write-Host '[selftest] 找不到 SHA 对应报告'; $fail++ }
    if ((Find-Report $rd '0000000')) { Write-Host '[selftest] 匹配到无关报告'; $fail++ }

    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    if ($fail -eq 0) { Write-Host '[selftest] 通过（8 条）'; exit 0 }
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
        Write-Host ('  ' + $_.time + '  ' + $_.sha + '  ' + $_.verdict + '  ' + $_.reviewer + '  ' + $_.note)
    }
    Pop-Location
    exit 0
}

if ($Check) {
    $headSha = ''
    try { $headSha = (git rev-parse $Head 2>$null).Trim() } catch { }
    if (-not $headSha) { Write-Host ('[sign] 取不到 ' + $Head + ' 的提交号'); Pop-Location; exit 1 }
    $entries = Read-Ledger $ledgerPath
    $signed = Test-Approval $entries $headSha
    $report = Find-Report $reportDir $headSha
    $stats = @{ P1 = 0; P2 = 0; Ok = $false; Empty = $true }
    if ($report) { $stats = Get-ReportStats ([IO.File]::ReadAllText($report, [Text.Encoding]::UTF8)) }
    $reportName = '无'
    if ($report) { $reportName = Split-Path $report -Leaf }
    Write-Host ('[sign] 待合入 ' + $Head + '=' + $headSha.Substring(0, 7) + '  +2=' + $signed + '  AI报告=' + $reportName + '  P1=' + $stats.P1 + ' P2=' + $stats.P2)
    Pop-Location
    if ($stats.Empty -or -not $stats.Ok) {
        if ($AllowNoReport) { Write-Host '[sign] 无可用 AI 报告（演练模式放行）'; exit 0 }
        Write-Host '[sign] 缺 AI 评审报告 → 不放行'; exit 7
    }
    if ($stats.P1 -gt 0 -or $stats.P2 -gt 0) { Write-Host ('[sign] AI 报告仍有 P1=' + $stats.P1 + ' P2=' + $stats.P2 + ' → 不放行'); exit 6 }
    if (-not $signed) { Write-Host '[sign] 缺 +2 复核签字 → 不放行'; exit 5 }
    Write-Host '[sign] 四道门已齐（构建/冒烟由 gate 负责，AI 报告干净，+2 已签）'
    exit 0
}

# ---------- 签发 ----------
if (-not $Sha) {
    try { $Sha = (git rev-parse $Head 2>$null).Trim() } catch { }
}
if (-not $Sha) { Write-Host '[sign] 缺 -Sha（或 -Head 分支不存在）'; Pop-Location; exit 1 }
if ($Sha.Length -gt 7) { $shortSha = $Sha.Substring(0, 7) } else { $shortSha = $Sha }

$report = Find-Report $reportDir $Sha
$stats = @{ P1 = 0; P2 = 0; Ok = $false; Empty = $true }
if ($report) { $stats = Get-ReportStats ([IO.File]::ReadAllText($report, [Text.Encoding]::UTF8)) }

if ($Verdict -eq '+2') {
    if ($stats.Empty -or -not $stats.Ok) {
        if (-not $AllowNoReport) {
            Write-Host ('[sign] 拒绝签发 +2：' + $shortSha + ' 没有有效 AI 评审报告（先跑 tools\ci\review.ps1）')
            Pop-Location
            exit 7
        }
        Write-Host '[sign] 警告：无 AI 报告仍签发（仅 -AllowNoReport 演练）'
    } elseif ($stats.P1 -gt 0 -or $stats.P2 -gt 0) {
        Write-Host ('[sign] 拒绝签发 +2：报告仍有 P1=' + $stats.P1 + ' P2=' + $stats.P2 + '，先解决再提交')
        Pop-Location
        exit 6
    }
}

New-Item -ItemType Directory -Force -Path (Split-Path $ledgerPath -Parent) | Out-Null
$reportLeaf = ''
if ($report) { $reportLeaf = Split-Path $report -Leaf }
$entry = [ordered]@{
    time     = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
    sha      = $shortSha
    verdict  = $Verdict
    reviewer = $Reviewer
    report   = $reportLeaf
    p1       = $stats.P1
    p2       = $stats.P2
    note     = $Note
}
$json = ($entry | ConvertTo-Json -Compress -Depth 4)
Add-Content -Path $ledgerPath -Value $json -Encoding UTF8
Write-Host ('[sign] 已记录 ' + $Verdict + ' ' + $shortSha + ' → ' + $LedgerRel)
if ($Note) { Write-Host ('[sign] 备注：' + $Note) }
Pop-Location
exit 0
