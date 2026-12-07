# 编译原生探针（迷你客户端）
param([string]$Out = 'D:\Apps\GTA6Box\dist\GTA6Box-Setup.exe')
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'probe-build.log'
Push-Location $PSScriptRoot
try {
    $inner = 'call "D:\VS2022BuildTools\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 -no_logo && cl /nologo /O2 /MT /EHsc /utf-8 /c probe.cpp && rc /nologo /fo probe.res probe.rc && link /nologo /SUBSYSTEM:WINDOWS /OUT:"' + $Out + '" probe.obj probe.res user32.lib gdi32.lib shell32.lib ole32.lib advapi32.lib winhttp.lib dxgi.lib comctl32.lib bcrypt.lib gdiplus.lib uuid.lib'
    $p = Start-Process cmd.exe -ArgumentList @('/c', $inner) -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError ($log + '.err')
    $p.WaitForExit(240000) | Out-Null
    if ($p.ExitCode -ne 0) { Get-Content $log -Tail 25; Get-Content ($log + '.err') -Tail 15; throw "编译失败，退出码 $($p.ExitCode)" }
} finally { Pop-Location }
Write-Host ('已生成: ' + $Out + '  ' + [math]::Round((Get-Item $Out).Length/1KB,0) + ' KB')
