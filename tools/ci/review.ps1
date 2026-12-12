# 流水线第 3 步：AI 复检（独立评审 agent，DeepSeek API）。
# 规则：报告里出现 P1 或 P2 即打回；API 不可用视为失败（不放行）。
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [string]$Base = 'dev',
    [string]$Head = 'HEAD',
    [switch]$AllowMissingKey,
    [switch]$SelfTest,
    [switch]$AllowMock,
    [switch]$ForceReview,
    [string[]]$Paths = @(),
    [string]$BatchTag = '',
    [ValidateSet('full','product')][string]$Scope = 'full',
    [ValidateSet('strict','severity','block-p1')][string]$Policy = 'strict'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

function Test-Report([string]$text) {
    $p1 = ([regex]::Matches($text, '(?m)^\|\s*P1\s*\|')).Count
    $p2 = ([regex]::Matches($text, '(?m)^\|\s*P2\s*\|')).Count
    $ok = $text.TrimStart().StartsWith('# 代码评审报告')
    return @{ P1 = $p1; P2 = $p2; Ok = $ok }
}

if ($SelfTest) {
    $clean = "# 代码评审报告" + [char]10 + "## 问题列表：" + [char]10 + "| 级别 | 文件名 | 代码片段 | 风险点/建议内容 |" + [char]10 + "|------|--------|----------|----------------|" + [char]10 + "| P4 | a.cs | 第1行 | 命名建议 |"
    $bad   = "# 代码评审报告" + [char]10 + "## 问题列表：" + [char]10 + "| 级别 | 文件名 | 代码片段 | 风险点/建议内容 |" + [char]10 + "|------|--------|----------|----------------|" + [char]10 + "| P1 | b.cs | 第9行 | 空引用崩溃 |"
    $a = Test-Report $clean
    $b = Test-Report $bad
    Write-Host ('[selftest] 干净报告 P1=' + $a.P1 + ' P2=' + $a.P2 + ' 格式=' + $a.Ok)
    Write-Host ('[selftest] 坏报告   P1=' + $b.P1 + ' P2=' + $b.P2 + ' 格式=' + $b.Ok)
    if ($a.P1 -eq 0 -and $a.P2 -eq 0 -and $a.Ok -and $b.P1 -eq 1) { Write-Host '[selftest] 通过'; exit 0 }
    Write-Host '[selftest] 失败'; exit 1
}

$key = $env:DEEPSEEK_API_KEY
if (-not $key) {
    # 也可以把 key 放在这个文件里（不进仓库），省得每次配环境变量
    $keyFile = Join-Path $Repo '.secrets\deepseek.key'
    if (Test-Path $keyFile) { $key = ([IO.File]::ReadAllText($keyFile)).Trim() }
}
if (-not $key) {
    if ($AllowMissingKey) { Write-Host '[review] 没有 DEEPSEEK_API_KEY，跳过（仅本地演练）'; exit 0 }
    Write-Host '[review] 缺少 DEEPSEEK_API_KEY，无法评审 → 按失败处理'
    exit 4
}
$baseUrl = if ($env:DEEPSEEK_BASE) { $env:DEEPSEEK_BASE } else { 'https://api.deepseek.com' }
$model = if ($env:DEEPSEEK_MODEL) { $env:DEEPSEEK_MODEL } else { 'deepseek-chat' }

Push-Location $Repo
$pathSpec = @()
if ($Scope -eq 'product') { $pathSpec = @('--', 'src', 'server', 'site', 'docs') }
if ($Paths.Count -gt 0) { $pathSpec = @('--') + $Paths }
$diff = git diff ($Base + '...' + $Head) @pathSpec 2>&1 | Out-String
$stat = git diff --stat ($Base + '...' + $Head) @pathSpec 2>&1 | Out-String
$headSha = (git rev-parse --short $Head).Trim()
$headFull = (git rev-parse $Head).Trim()
Pop-Location

if ($Scope -eq 'product') { $user += '评审范围：仅产品代码（src/server/site/docs）；tools/ci 等基建不在本次范围。' }
if ([string]::IsNullOrWhiteSpace($diff)) {
    Write-Host ('[review] ' + $Base + '..' + $Head + ' 没有差异，视为通过')
    exit 0
}
if ($diff.Length -gt 200000) { $diff = $diff.Substring(0, 200000) + "`n...(diff 过长已截断)" }

$files = @(($stat -split "`n") | Where-Object { $_ -match '\|' }).Count
$added = ([regex]::Matches($diff, '(?m)^\+(?!\+\+)')).Count
$removed = ([regex]::Matches($diff, '(?m)^-(?!--)')).Count
$now = (Get-Date).ToString('yyyy-MM-dd HH:mm')

$user = @()
$user += '## 评审上下文信息'
$user += ('当前时间：' + $now)
$user += '评审策略：深度评审'
$user += ('变更文件数：' + $files)
$user += ('增加行数：' + $added)
$user += ('删除行数：' + $removed)
$user += ('总修改行数：' + ($added + $removed))
$user += ''
$user += '评审对象说明：以下 diff 是「待合入的变更」，即 ' + $Head + ' 相对 ' + $Base + ' 的新提交。'
$user += 'diff 基线用 ' + $Base + ' 是刻意为之（' + $Head + ' 领先 ' + $Base + '），不是参数写反。'
$user += ''
$user += ('## 待评审的 git diff（' + $Base + '...' + $Head + '，' + $headSha + '）')
$user += '```diff'
$user += $diff
$user += '```'
if ($Policy -eq 'severity') {
    $user += ''
    $user += '## 本项目级别约定（覆盖技能默认定义）'
    $user += 'P1 仅用于：崩溃、数据丢失、安全漏洞、协议/兼容性破坏。'
    $user += 'P2 仅用于：功能错误但不崩溃、日志/状态错误导致误判、资源泄漏。'
    $user += '风格、命名、注释、防御性建议、可读性一律 P3/P4。'
    $user += ''
    $user += '## 定级证据要求'
    $user += '定 P1 必须能给出可验证的证据：编译错误、可直接推导的空引用调用链、或已存在的失败测试。'
    $user += '仅凭“可能/如果/疑似”推断的问题，一律标为“需验证”并定 P3，不要定 P1/P2。'
    $user += '不要把格式、缩进、括号风格当作 P1/P2。'
}
$userText = $user -join [string][char]10

$promptFile = Join-Path $Repo 'tools\ci\review-prompt.md'
if (-not (Test-Path $promptFile)) { Write-Host '[review] 找不到 review-prompt.md'; exit 4 }
$system = [IO.File]::ReadAllText($promptFile, [Text.Encoding]::UTF8)
$rulesFile = Join-Path $Repo 'tools\ci\review-rules.md'
if (Test-Path $rulesFile) {
    # 项目规矩优先于技能默认规则
    $system = [IO.File]::ReadAllText($rulesFile, [Text.Encoding]::UTF8) + [Environment]::NewLine + '---' + [Environment]::NewLine + $system
}

$body = @{
    model = $model
    messages = @(
        @{ role = 'system'; content = $system },
        @{ role = 'user'; content = $userText }
    )
    temperature = 0
    stream = $false
} | ConvertTo-Json -Depth 6 -Compress

Write-Host ('[review] 提交评审：' + $model + ' / ' + $files + ' 文件 / +' + $added + ' -' + $removed)
# 同一提交已有带 SHA 标记的报告时复用：不重复消耗 token，也不让重跑评审换掉已签字的报告
$reuseReport = ''
if (-not $ForceReview) {
    $reuseDir = Join-Path $Repo 'reports\ai-review'
    if ($headFull -and (Test-Path $reuseDir)) {
        $hits = @(Get-ChildItem $reuseDir -File -Filter ('*-' + $headSha + '.md') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)
        foreach ($h in $hits) {
            $probe = ''
            try { $probe = [IO.File]::ReadAllText($h.FullName, [Text.Encoding]::UTF8) } catch { }
            if ($probe -match ('gta6-sha:\s*' + [regex]::Escape($headFull))) { $reuseReport = $h.FullName; break }
        }
    }
}
if ($reuseReport) {
    Write-Host ('[review] 同一提交已有报告，复用：' + (Split-Path $reuseReport -Leaf))
    $text = [IO.File]::ReadAllText($reuseReport, [Text.Encoding]::UTF8)
} else {
    try {
        $wr = Invoke-WebRequest -Method Post -Uri ($baseUrl.TrimEnd('/') + '/chat/completions') `
            -Headers @{ Authorization = ('Bearer ' + $key) } -ContentType 'application/json; charset=utf-8' `
            -Body ([Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 600 -UseBasicParsing
        $isLocal = $baseUrl -match '://(127\.0\.0\.1|localhost)(:\d+)?'
        $flagged = [bool]$wr.Headers['X-Mock-Server']
        if (($isLocal -or $flagged) -and -not $AllowMock) {
            Write-Host '[review] 目标是本地地址或响应标记为假评审服务，生产路径拒绝使用（自测请加 -AllowMock）'
            exit 4
        }
        $rawBytes = $wr.RawContentStream.ToArray()
        $rawText = [Text.Encoding]::UTF8.GetString($rawBytes)
        $resp = $rawText | ConvertFrom-Json
    } catch {
        Write-Host ('[review] API 调用失败：' + $_.Exception.Message)
        exit 4
    }
    $text = $resp.choices[0].message.content
}


$reportDir = Join-Path $Repo 'reports\ai-review'
if ($BatchTag) { $reportDir = Join-Path $reportDir 'batches' }
New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
if ($reuseReport) {
    $reportPath = $reuseReport
    Write-Host ('[review] 复用报告：' + (Split-Path $reportPath -Leaf))
} else {
    $reportPath = Join-Path $reportDir ((Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + $headSha + $BatchTag + '.md')
    if ($headFull) { $text = $text + [char]10 + '<!-- gta6-sha:' + $headFull + ' -->' + [char]10 }
    [IO.File]::WriteAllText($reportPath, $text, [Text.Encoding]::UTF8)
    Write-Host ('[review] 报告：' + $reportPath)
}


$usage = $null
if ($resp) { $usage = $resp.usage }
if ($usage) { Write-Host ('[review] token：入 ' + $usage.prompt_tokens + ' / 出 ' + $usage.completion_tokens) }

$p1 = ([regex]::Matches($text, '(?m)^\|\s*P1\s*\|')).Count
$p2 = ([regex]::Matches($text, '(?m)^\|\s*P2\s*\|')).Count
$trimChars = [char[]]@(0xFEFF, 0x20, 0x09, 0x0D, 0x0A)
$probe = $text.TrimStart($trimChars)
$hasHeader = $probe.StartsWith('# 代码评审报告')

Write-Host ('[review] P1=' + $p1 + '  P2=' + $p2)
if ($p2 -gt 0) {
    $debt = Join-Path $Repo 'reports\ai-review\tech-debt.md'
    $newItem = (Get-Date -Format 'yyyy-MM-dd HH:mm') + '  ' + $headSha + '  P2=' + $p2 + '  报告=' + (Split-Path $reportPath -Leaf)
    try { Add-Content -Path $debt -Value $newItem -Encoding UTF8 } catch { }
}
if (-not $hasHeader) { Write-Host '[review] 返回内容不是标准报告格式 → 打回'; exit 3 }
if ($Policy -eq 'block-p1') {
    if ($p1 -gt 0) { Write-Host '[review] 存在 P1 → 打回'; exit 3 }
    Write-Host '[review] P1=0，P2 已记录到 tech-debt，按 block-p1 策略放行'
    exit 0
}
if ($p1 -gt 0 -or $p2 -gt 0) { Write-Host '[review] 存在 P1/P2 → 打回'; exit 3 }
Write-Host '[review] 通过'
exit 0
