# 提交前红线自检（把 P1/P2 挡在提交之前，不是等发版才发现）。
# 退出码 = BLOCK 条数（>0 即不许提交）。WARN 只提示，不拦。
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [switch]$Staged,
    [switch]$All,
    [string]$Message = '',
    [switch]$Release,
    [switch]$SelfTest,
    [switch]$Quiet
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$TextExt = @('.cs', '.ps1', '.psm1', '.py', '.js', '.ts', '.json', '.md', '.xaml', '.xml', '.csproj', '.sln', '.html', '.css', '.ini', '.cfg', '.yml', '.yaml', '.txt', '.bat', '.cmd', '.sh', '.sql')
$SensitivePattern = '(^|/)(\.env|\.secrets/|id_rsa|id_ed25519)|\.(key|pfx|pem|p12|db|db-wal|db-shm|snk)$'
$JunkPattern = '\.(log|tmp|bak|orig|rej)$|(^|/)Thumbs\.db$|(^|/)\.DS_Store$'
$BigFileMB = 20
# 视觉资源（ui设计师 统一管）：新增/替换必须先在 docs/视觉资源确认.md 登记 sha256 前 16 位
$VisualExt = @('.ico', '.png', '.jpg', '.jpeg', '.svg', '.ttf', '.otf', '.webp')
$VisualLedgerRel = 'docs/视觉资源确认.md'

function Get-VisualApprovals([string]$repoPath) {
    $map = @{}
    $ledger = Join-Path $repoPath ($VisualLedgerRel -replace '/', '\')
    if (-not (Test-Path $ledger)) { return $map }
    foreach ($line in (Get-Content $ledger -Encoding UTF8)) {
        $m = [regex]::Match($line, '([0-9a-fA-F]{16})')
        if ($m.Success) { $map[$m.Groups[1].Value.ToLower()] = $true }
    }
    return $map
}

function Split-Z([string]$raw) {
    # git -z 输出以 NUL 分隔；中文路径必须走这条路，否则会被加引号转义成非法路径
    if (-not $raw) { return @() }
    return @(($raw -split ([char]0)) | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
}

function Get-FileList([string]$repoPath, [switch]$onlyStaged, [switch]$includeWorktree) {
    # git 的 autocrlf 提示走 stderr，脚本 $ErrorActionPreference=Stop 会把它当异常，这里局部放开
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
    $out = New-Object System.Collections.ArrayList
    $staged = Split-Z ((& git -C $repoPath -c core.quotePath=false diff --cached --name-only --diff-filter=ACMR -z 2>$null) | Out-String)
    foreach ($f in $staged) { [void]$out.Add($f) }
    if (-not $onlyStaged) {
        $untracked = Split-Z ((& git -C $repoPath -c core.quotePath=false ls-files --others --exclude-standard -z 2>$null) | Out-String)
        foreach ($f in $untracked) { [void]$out.Add($f) }
    }
    if ($includeWorktree) {
        $mod = Split-Z ((& git -C $repoPath -c core.quotePath=false diff --name-only -z 2>$null) | Out-String)
        foreach ($f in $mod) { [void]$out.Add($f) }
    }
    return @($out | Sort-Object -Unique)
    } finally { $ErrorActionPreference = $prevEap }
}

function Invoke-Preflight([string]$repoPath, [string[]]$files, [string]$msg, [switch]$releaseCheck, [switch]$quiet, [hashtable]$visualMap = $null) {
    $block = New-Object System.Collections.ArrayList
    $warn = New-Object System.Collections.ArrayList

    # 1) 敏感文件
    foreach ($f in $files) {
        $norm = ($f -replace '\\', '/')
        if ($norm -match $SensitivePattern) { [void]$block.Add('敏感文件进提交：' + $f) }
        if ($norm -match $JunkPattern) { [void]$warn.Add('临时/垃圾文件：' + $f) }
    }

    # 2) 大文件 / 冲突标记 / 语法
    $parserErrors = 0
    foreach ($f in $files) {
        $full = Join-Path $repoPath $f
        if (-not (Test-Path $full)) { continue }
        $item = Get-Item $full -ErrorAction SilentlyContinue
        if (-not $item -or $item.PSIsContainer) { continue }
        if ($item.Length -gt ($BigFileMB * 1MB)) {
            [void]$block.Add('单文件超过 ' + $BigFileMB + 'MB（走发布链路）：' + $f + ' ' + [math]::Round($item.Length / 1MB, 1) + 'MB')
            continue
        }
        $ext = [IO.Path]::GetExtension($f).ToLower()
        # 视觉资源不看文本白名单，先于文本检查执行。
        # 只查会进源码树的资产：output/dist/tmp/reports/logs/data 是运行产物，不参与视觉确认；
        # 删除文件不在待提交清单里（diff 过滤 D），因此删除未入库资产天然放行。
        $fNorm = ($f -replace '\\', '/')
        if (($VisualExt -contains $ext) -and ($fNorm -notmatch '^(output|dist|tmp|reports|logs|data|node_modules)/')) {
            $vsha = (Get-FileHash $full -Algorithm SHA256).Hash.Substring(0, 16).ToLower()
            if (-not ($visualMap -and $visualMap.ContainsKey($vsha))) {
                [void]$block.Add('视觉资源未登记 ui 确认：' + $f + '（sha256前16=' + $vsha + '）→ 先登记到 ' + $VisualLedgerRel)
            }
        }
        if ($TextExt -notcontains $ext) { continue }

        $text = ''
        try { $text = [IO.File]::ReadAllText($full, [Text.Encoding]::UTF8) } catch { continue }

        if ($text -match '(?m)^<<<<<<< ') { [void]$block.Add('残留冲突标记：' + $f) }

        if ($ext -eq '.ps1' -or $ext -eq '.psm1') {
            $err = $null
            $null = [System.Management.Automation.Language.Parser]::ParseFile($full, [ref]$null, [ref]$err)
            if ($err -and $err.Count -gt 0) {
                $parserErrors++
                [void]$block.Add('PowerShell 语法错误：' + $f + '（首条：' + $err[0].Message + '）')
            }
            $bytes = [IO.File]::ReadAllBytes($full)
            $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
            # .ps1 一律要 UTF-8 BOM：PS 5.1 遇无 BOM 的中文脚本按 GBK 解码，直接语法崩。
            # 这坑踩过两次（play.ps1、smoke-shell-launch.ps1），改成机器拦，不靠记性。
            if (-not $hasBom) {
                [void]$block.Add('脚本缺 UTF-8 BOM（PS 5.1 会按 GBK 读成语法错）：' + $f + ' → 参考 tools\ci\check-bom.ps1 修复')
            }
        }


        if ($ext -eq '.py') {
            $py = Get-Command python -ErrorAction SilentlyContinue
            if ($py -and -not $quiet) {
                # 用 ast.parse 而不是 py_compile：py_compile 会往源码树写 __pycache__，检查不该留产物
                $pyCode = 'import ast,sys; ast.parse(open(sys.argv[1],encoding="utf-8").read())'
                $null = & python -c $pyCode $full 2>&1
                if ($LASTEXITCODE -ne 0) { [void]$block.Add('Python 语法错误：' + $f) }
            }
        }
    }

    # 3) 提交信息
    if ($PSBoundParameters.ContainsKey('msg') -or $msg -ne '') {
        $t = $msg.Trim()
        if ($t.Length -eq 0) { [void]$warn.Add('提交信息为空') }
        elseif ($t.Length -lt 8) { [void]$warn.Add('提交信息过短（写清楚改了什么 + 为什么）：' + $t) }
        elseif ($t -match '^(fix|update|upd|wip|test|修改|更新|提交|临时)[。.!！]?$') { [void]$warn.Add('提交信息无信息量：' + $t) }
    }

    # 4) 发版前：版本两处一致（payload/runtime.json 与 payload/play.ps1 头注释）
    if ($releaseCheck) {
        $rt = Join-Path $repoPath 'payload\runtime.json'
        $pl = Join-Path $repoPath 'payload\play.ps1'
        if (-not (Test-Path $rt)) { [void]$block.Add('发版前检查：找不到 payload\runtime.json') }
        if (-not (Test-Path $pl)) { [void]$block.Add('发版前检查：找不到 payload\play.ps1') }
        if ((Test-Path $rt) -and (Test-Path $pl)) {
            $ver = ''
            try { $ver = [string](([IO.File]::ReadAllText($rt, [Text.Encoding]::UTF8) | ConvertFrom-Json).version) } catch { }
            if (-not $ver) { [void]$block.Add('发版前检查：runtime.json 读不出 version') }
            else {
                $head = ''
                try { $head = (Get-Content $pl -TotalCount 20 -Encoding UTF8) -join [string][char]10 } catch { }
                if ($head -notmatch [regex]::Escape($ver)) {
                    [void]$block.Add('发版前检查：play.ps1 头注释没有 ' + $ver + '（runtime.json 与 play.ps1 版本不一致）')
                }
            }
        }
    }

    return @{ Block = @($block); Warn = @($warn) }
}

if ($SelfTest) {
    $fail = 0
    $tmp = Join-Path $env:TEMP ('gta6-pf-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path (Join-Path $tmp 'src') | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $tmp 'payload') | Out-Null
    # 干净文件
    [IO.File]::WriteAllText((Join-Path $tmp 'src\ok.ps1'), '$a = 1' + [char]10, (New-Object Text.UTF8Encoding($true)))
    # 冲突标记
    [IO.File]::WriteAllText((Join-Path $tmp 'src\bad.cs'), '<<<<<<< HEAD' + [char]10 + 'x' + [char]10, (New-Object Text.UTF8Encoding($false)))
    # 语法错
    [IO.File]::WriteAllText((Join-Path $tmp 'src\broken.ps1'), 'function f( {' + [char]10, (New-Object Text.UTF8Encoding($true)))
    # 敏感文件
    [IO.File]::WriteAllText((Join-Path $tmp '.env'), 'K=1' + [char]10, (New-Object Text.UTF8Encoding($false)))
    # 版本不一致
    [IO.File]::WriteAllText((Join-Path $tmp 'payload\runtime.json'), '{"version":"v1.3.0dev"}', (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $tmp 'payload\play.ps1'), '# larp v1.2.0dev' + [char]10, (New-Object Text.UTF8Encoding($true)))

    $r1 = Invoke-Preflight -repoPath $tmp -files @('src\ok.ps1') -msg 'fix: 修正空引用' -quiet
    if ($r1.Block.Count -ne 0) { Write-Host ('[selftest] 干净文件被拦：' + ($r1.Block -join '; ')); $fail++ }

    $r2 = Invoke-Preflight -repoPath $tmp -files @('src\bad.cs', 'src\broken.ps1', '.env') -msg 'x' -quiet
    if ($r2.Block.Count -lt 3) { Write-Host ('[selftest] 三类红线未全拦，实际 ' + $r2.Block.Count + ' 条'); $fail++ }
    if (-not ($r2.Block -match '冲突标记')) { Write-Host '[selftest] 未识别冲突标记'; $fail++ }
    if (-not ($r2.Block -match '语法错误')) { Write-Host '[selftest] 未识别 PS 语法错误'; $fail++ }
    if (-not ($r2.Block -match '敏感文件')) { Write-Host '[selftest] 未识别敏感文件'; $fail++ }
    if (-not ($r2.Warn -match '过短|无信息量')) { Write-Host '[selftest] 未提示提交信息问题'; $fail++ }

    $r3 = Invoke-Preflight -repoPath $tmp -files @('src\ok.ps1') -msg 'fix: 补测试' -releaseCheck -quiet
    # 视觉资源红线：未登记必拦，登记后放行
    $png = Join-Path $tmp 'src\icon.png'
    [IO.File]::WriteAllBytes($png, [byte[]](1..32))
    $r4 = Invoke-Preflight -repoPath $tmp -files @('src\icon.png') -msg 'fix: 换图标' -quiet -visualMap @{}
    if (-not ($r4.Block -match '视觉资源未登记')) { Write-Host '[selftest] 未登记视觉资源未被拦'; $fail++ }
    $vsha = (Get-FileHash $png -Algorithm SHA256).Hash.Substring(0, 16).ToLower()
    $r5 = Invoke-Preflight -repoPath $tmp -files @('src\icon.png') -msg 'fix: 换图标' -quiet -visualMap @{ $vsha = $true }
    if ($r5.Block.Count -ne 0) { Write-Host '[selftest] 已登记视觉资源被误拦'; $fail++ }
    if (-not ($r3.Block -match '版本不一致|没有 v1\.3\.0dev')) { Write-Host '[selftest] 未识别版本不一致'; $fail++ }

    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    if ($fail -eq 0) { Write-Host '[selftest] 通过（8 条）'; exit 0 }
    Write-Host ('[selftest] 失败 ' + $fail + ' 条')
    exit 1
}

Push-Location $Repo
$files = @(Get-FileList -repoPath $Repo -onlyStaged:([bool]$Staged) -includeWorktree:([bool]$All))
Pop-Location

if ($files.Count -eq 0) {
    Write-Host '[preflight] 没有待提交文件（暂存区为空）'
    exit 0
}

$visualMap = Get-VisualApprovals -repoPath $Repo
$res = Invoke-Preflight -repoPath $Repo -files $files -msg $Message -releaseCheck:([bool]$Release) -quiet:([bool]$Quiet) -visualMap $visualMap

Write-Host ('[preflight] 检查 ' + $files.Count + ' 个文件：BLOCK=' + $res.Block.Count + '  WARN=' + $res.Warn.Count)
foreach ($b in $res.Block) { Write-Host ('  [BLOCK] ' + $b) }
foreach ($w in $res.Warn) { Write-Host ('  [WARN ] ' + $w) }
if ($res.Block.Count -gt 0) {
    Write-Host '[preflight] 有红线未清 → 解决后再提交（不许带 P1/P2 进 dev）'
    exit $res.Block.Count
}
Write-Host '[preflight] 红线全清，可以提交'
exit 0
