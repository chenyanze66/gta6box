# 守夜人：每隔 N 秒检查 origin/dev 是否领先 origin/test，领先就跑门禁并合并。
# 用法：tools\ci\watch.ps1            （前台跑）
#       tools\ci\install-task.ps1     （注册成登录自启，后台跑）
param(
    [string]$Repo = '',
    [int]$IntervalSec = 60
    ,[switch]$Once
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }
$logDir = Join-Path $Repo 'reports\ci'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir 'watch.log'
function Say([string]$m) {
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $m
    Add-Content -Path $log -Value $line -Encoding UTF8
    Write-Host $line
}
Say ('守夜人启动，每 ' + $IntervalSec + ' 秒检查一次')
$rc = 0
$failStreak = 0
while ($true) {
    $sleep = $IntervalSec
    try {
        Push-Location $Repo
        git fetch origin --quiet 2>$null
        $fetchRc = $LASTEXITCODE
        if ($fetchRc -ne 0) {
            Pop-Location
            $failStreak++
            Say ('git fetch 失败（退出码 ' + $fetchRc + '），第 ' + $failStreak + ' 次')
            $sleep = [Math]::Min(600, $IntervalSec * [Math]::Pow(2, [Math]::Min($failStreak, 4)))
            Start-Sleep -Seconds $sleep
            continue
        }
        $ahead = @(git rev-list 'origin/test..origin/dev' 2>$null)
        $revRc = $LASTEXITCODE
        Pop-Location
        if ($revRc -ne 0) {
            $failStreak++
            Say ('git rev-list 失败（退出码 ' + $revRc + '），第 ' + $failStreak + ' 次')
            $sleep = [Math]::Min(600, $IntervalSec * [Math]::Pow(2, [Math]::Min($failStreak, 4)))
        } elseif ($ahead.Count -eq 0) {
            if ($Once) { Say '没有待合并的提交'; exit 0 }
            $failStreak = 0
        } else {
            Say ('发现 dev 领先 test ' + $ahead.Count + ' 个提交，开始跑门禁')
            $ErrorActionPreference = 'Continue'
            $gateScript = Join-Path $Repo 'tools\ci\gate.ps1'
            $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $gateScript -Repo $Repo -Push 2>&1
            $rc = $LASTEXITCODE
            $ErrorActionPreference = 'Stop'
            foreach ($outLine in $out) { Add-Content -Path $log -Value ('        ' + $outLine) -Encoding UTF8 }
            Say ('门禁退出码 ' + $rc)
            if ($rc -eq 0) { $failStreak = 0 } else { $failStreak++ }
            if ($Once) { exit $rc }
            if ($failStreak -ge 5) {
                $sleep = 600
                Say ('连续失败 ' + $failStreak + ' 次，退避到 ' + $sleep + ' 秒后再试')
            }
        }
    } catch { Say ('异常: ' + $_.Exception.Message); $failStreak++ }
    Start-Sleep -Seconds $sleep
}
