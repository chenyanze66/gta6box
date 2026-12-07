# 清理卡住/中断的解压：杀掉 unrar，释放文件句柄，可选删除半成品
# 用法：
#   tools\cleanup-extract.ps1                      只杀进程
#   tools\cleanup-extract.ps1 -Target D:\GTA6\extracted   杀进程并删除半成品
param([string]$Target)
$ErrorActionPreference = 'Continue'

Write-Host '[1/3] 结束 unrar 进程'
$killed = 0
foreach ($name in @('UnRAR','unrar','WinRAR')) {
    Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        try { $_.Kill($true); $killed++; Write-Host ('  已结束 ' + $_.ProcessName + ' pid=' + $_.Id) } catch { }
    }
}
if ($killed -eq 0) { Write-Host '  没有在跑的 unrar' }

Write-Host '[2/3] 清理 PID 记录'
$pidFile = Join-Path $env:LOCALAPPDATA 'GTA6Box\extract.pid'
if (Test-Path $pidFile) {
    $p = (Get-Content $pidFile -Raw).Trim()
    if ($p -match '^\d+$') {
        try { $proc = Get-Process -Id ([int]$p) -ErrorAction Stop; $proc.Kill($true); Write-Host ('  已结束残留进程 pid=' + $p) } catch { }
    }
    Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
    Write-Host '  已删除 extract.pid'
} else { Write-Host '  没有 PID 记录' }

if ($Target) {
    Write-Host ('[3/3] 删除半成品: ' + $Target)
    if (Test-Path $Target) {
        for ($i = 1; $i -le 5; $i++) {
            try {
                Get-ChildItem $Target -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.Attributes = 'Normal' }
                Remove-Item $Target -Recurse -Force -ErrorAction Stop
                Write-Host '  已删除'
                break
            } catch {
                Write-Host ('  第 ' + $i + ' 次失败: ' + $_.Exception.Message)
                Start-Sleep -Seconds 2
            }
        }
    } else { Write-Host '  目录不存在' }
} else {
    Write-Host '[3/3] 未指定 -Target，保留已解出的文件（下次启动会续着覆盖重解）'
    Write-Host '      要释放空间请加：-Target <解压目录>'
}

Write-Host ''
Write-Host '完成。如果文件仍然删不掉，说明还有别的进程占着（杀毒、资源管理器预览、Everything 索引），关掉它们再试。'
