# 守夜人：检查 origin/dev 是否领先 origin/test，领先就跑门禁。
# 默认只检查不推送；确认自动合并推送加 -EnablePush；同一提交仅在已合并后跳过（-Force 强制重跑）。
param(
    [string]$Repo = '',
    [int]$IntervalSec = 60,
    [switch]$EnablePush,
    [switch]$Force,
    [switch]$Once
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
if ($Repo -match '[&^%!]') { throw ('仓库路径含不安全字符: ' + $Repo) }
$logDir = Join-Path $Repo 'reports\ci'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir 'watch.log'
$stampFile = Join-Path $logDir 'last-checked.txt'
function Say([string]$m) {
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $m
    Add-Content -Path $log -Value $line -Encoding UTF8
    Write-Host $line
}
function Backoff([int]$streak) {
    return [int][Math]::Min(600, $IntervalSec * [Math]::Pow(2, [Math]::Min($streak, 4)))
}
function Read-Stamp() {
    try { if (Test-Path $stampFile) { return ([IO.File]::ReadAllText($stampFile)).Trim() } } catch { }
    return ''
}
$modeText = if ($EnablePush) { '启用' } else { '禁用' }
Say ('守夜人启动，每 ' + $IntervalSec + ' 秒检查一次，推送=' + $modeText)
$rc = 0
$failStreak = 0
while ($true) {
    $sleep = $IntervalSec
    try {
        Push-Location $Repo
        git fetch origin --quiet 2>$null
        $fetchRc = $LASTEXITCODE
        $ahead = @()
        $revRc = 0
        $headSha = ''
        if ($fetchRc -eq 0) {
            $ahead = @(git rev-list 'origin/test..origin/dev' 2>$null)
            $revRc = $LASTEXITCODE
            $headSha = (git rev-parse 'origin/dev').Trim()
        }
        Pop-Location
        if ($fetchRc -ne 0) {
            $failStreak++
            Say ('git fetch 失败（退出码 ' + $fetchRc + '），第 ' + $failStreak + ' 次')
            $sleep = Backoff $failStreak
        } elseif ($revRc -ne 0) {
            $failStreak++
            Say ('git rev-list 失败（退出码 ' + $revRc + '），第 ' + $failStreak + ' 次')
            $sleep = Backoff $failStreak
        } elseif ($ahead.Count -eq 0) {
            $failStreak = 0
            if ($Once) { Say '没有待合并的提交'; exit 0 }
        } else {
            $stamp = Read-Stamp
            if (-not $Force -and $stamp -eq ($headSha + '|merged')) {
                $failStreak = 0
                if ($Once) { Say ('同一批提交已合入过（' + $headSha.Substring(0,7) + '），跳过'); exit 0 }
                Start-Sleep -Seconds $IntervalSec
                continue
            }
            Say ('发现 dev 领先 test ' + $ahead.Count + ' 个提交，开始跑门禁')
            $outFile = Join-Path $logDir 'last-gate.out'
            $errFile = Join-Path $logDir 'last-gate.err'
            $gateScript = Join-Path $Repo 'tools\ci\gate.ps1'
            $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $gateScript + '"'), '-Repo', ('"' + $Repo + '"'), '-Scope', 'product', '-Policy', 'block-p1')
            if (-not $EnablePush) { $argList += '-NoMerge' }
            if ($EnablePush) { $argList += '-Push' }
            $proc = Start-Process powershell -ArgumentList $argList -Wait -PassThru -WindowStyle Hidden -RedirectStandardOutput $outFile -RedirectStandardError $errFile
            $rc = $proc.ExitCode
            $outText = [string](Get-Content $outFile -Raw -ErrorAction SilentlyContinue)
            $errText = [string](Get-Content $errFile -Raw -ErrorAction SilentlyContinue)
            foreach ($outLine in (($outText + [Environment]::NewLine + $errText) -split '\r?\n')) {
                if ($outLine.Trim().Length -gt 0) { Add-Content -Path $log -Value ('        ' + $outLine) -Encoding UTF8 }
            }
            $stampValue = if ($rc -eq 0 -and $EnablePush) { $headSha + '|merged' } else { $headSha + '|checked' }
            try { [IO.File]::WriteAllText($stampFile, $stampValue) } catch { }
            Say ('门禁退出码 ' + $rc)
            if ($rc -eq 0) { $failStreak = 0 } else { $failStreak++ }
            if ($Once) { exit $rc }
            if ($failStreak -ge 5) { $sleep = 600; Say ('连续失败 ' + $failStreak + ' 次，退避到 600 秒') }
        }
    } catch { Say ('异常: ' + $_.Exception.Message); $failStreak++ }
    Start-Sleep -Seconds ([int]$sleep)
}
