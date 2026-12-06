# 守夜人：每隔 N 秒检查 origin/dev 是否领先 origin/test，领先就跑门禁并合并。
# 用法：tools\ci\watch.ps1            （前台跑）
#       tools\ci\install-task.ps1     （注册成登录自启，后台跑）
param(
    [string]$Repo = 'D:\Apps\GTA6Box',
    [int]$IntervalSec = 60,
    [switch]$Once
)
$ErrorActionPreference = 'Stop'
$logDir = Join-Path $Repo 'reports\ci'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir 'watch.log'
function Say([string]$m) {
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $m
    Add-Content -Path $log -Value $line -Encoding UTF8
    Write-Host $line
}
Say ('守夜人启动，每 ' + $IntervalSec + ' 秒检查一次')
while ($true) {
    try {
        Push-Location $Repo
        git fetch origin --quiet 2>$null
        $ahead = @(git rev-list 'origin/test..origin/dev' 2>$null)
        Pop-Location
        if ($ahead.Count -eq 0) {
            if ($Once) { Say '没有待合并的提交'; exit 0 }
            Start-Sleep -Seconds $IntervalSec
            continue
        }
        Say ('发现 dev 领先 test ' + $ahead.Count + ' 个提交，开始跑门禁')
        $ErrorActionPreference = 'Continue'
        $gateScript = Join-Path $Repo 'tools\ci\gate.ps1'
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $gateScript -Repo $Repo -Push 2>&1
        $rc = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        foreach ($line2 in $out) { Add-Content -Path $log -Value ('        ' + $line2) -Encoding UTF8 }
        Say ('门禁退出码 ' + $rc)
    } catch { Say ('异常: ' + $_.Exception.Message) }
    if ($Once) { exit $rc }
    Start-Sleep -Seconds $IntervalSec
}