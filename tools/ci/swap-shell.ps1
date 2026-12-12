# Swap the shell binary in place (same-name replacement), with backup, startup verification and rollback.
# This is the exact path every machine walks when the shell is rolled out, so it must not be hand-typed.
# WARNING: the startup check starts the shell binary, and that window can take the foreground.
# It has already interrupted the user once while they were gaming. Before running on a user
# machine: check Get-Process for GTA6Box / gta6box-shell* and for the game, and only run when
# nobody is actively using the machine. A "no foreground" launch was considered and rejected:
# the check must observe a real window, so hiding it would invalidate the result.
# Log is ASCII only (Notepad on this box reads files as GBK and shows garbage otherwise).
param(
    [string]$SourceExe = '',
    [string]$InstallRoot = 'D:\GTA6Box',
    [string]$MainExeName = 'GTA6Box.exe',
    [string]$Version = '',
    [string]$ExpectedSha256 = '',
    [int]$StartupTimeoutSec = 25,
    [int]$KeepBackups = 2,
    [int]$BackupMaxAgeDays = 7,
    [switch]$NoRollback,
    [switch]$KeepRunning,
    [switch]$DryRun,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
if (-not $SelfTest -and -not $SourceExe) { Write-Host '[swap] FAIL source_missing_param (-SourceExe)'; exit 1 }
$logDir = Join-Path $InstallRoot 'logs'
if (-not $DryRun) { New-Item -ItemType Directory -Force -Path $logDir | Out-Null }
$logPath = Join-Path $logDir 'swap-shell.log'

function Say([string]$msg) {
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $msg
    Write-Host $line
    if (-not $DryRun) { Add-Content -Path $logPath -Value $line -Encoding ASCII }
}

function Get-Sha([string]$path) { return (Get-FileHash $path -Algorithm SHA256).Hash.ToLower() }

function Get-State([string]$main) {
    $backDir = Join-Path $InstallRoot 'backup'
    $mainItem = Get-Item $main -ErrorAction SilentlyContinue
    $b = @()
    if (Test-Path $backDir) {
        $b = @(Get-ChildItem $backDir -File -Filter 'shell-*.exe' -ErrorAction SilentlyContinue |
            Sort-Object Name | ForEach-Object { $_.Name + '|' + $_.Length + '|' + $_.LastWriteTimeUtc.Ticks })
    }
    $pr = @(Get-Process -Name 'GTA6Box', 'gta6box-shell-wpf', 'gta6box-shell' -ErrorAction SilentlyContinue |
        Sort-Object Id | ForEach-Object { $_.ProcessName + ':' + $_.Id })
    return @{
        main_size  = if ($mainItem) { $mainItem.Length } else { -1 }
        main_time  = if ($mainItem) { $mainItem.LastWriteTimeUtc.Ticks } else { -1 }
        main_sha   = if ($mainItem) { (Get-FileHash $main -Algorithm SHA256).Hash } else { '' }
        backup     = ($b -join ';')
        processes  = ($pr -join ';')
    }
}

if ($SelfTest) {
    $mainT = Join-Path $InstallRoot $MainExeName
    if (-not (Test-Path $mainT)) { Write-Host '[selftest] 安装根缺主 exe，无法自测'; exit 1 }
    $fail = 0
    $before = Get-State $mainT
    & powershell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -SourceExe $mainT -InstallRoot $InstallRoot -MainExeName $MainExeName -DryRun -StartupTimeoutSec 1 | Out-Null
    $dryRc = $LASTEXITCODE
    $after = Get-State $mainT
    foreach ($k in @('main_size', 'main_time', 'main_sha', 'backup', 'processes')) {
        if ($before[$k] -ne $after[$k]) {
            Write-Host ('[selftest] DryRun 改动了 ' + $k + '：before=' + $before[$k] + ' after=' + $after[$k])
            $fail++
        }
    }
    Write-Host ('[selftest] dry_run_exit=' + $dryRc + ' main_unchanged=' + ($before.main_sha -eq $after.main_sha) +
        ' backup_unchanged=' + ($before.backup -eq $after.backup) + ' processes_unchanged=' + ($before.processes -eq $after.processes))
    if ($fail -eq 0) { Write-Host '[selftest] 通过（5 项零副作用）'; exit 0 }
    Write-Host ('[selftest] 失败 ' + $fail + ' 项')
    exit 1
}

Say ('[swap] source=' + $SourceExe)
Say ('[swap] install_root=' + $InstallRoot + ' main=' + $MainExeName + ' dry_run=' + [bool]$DryRun)

if (-not (Test-Path $SourceExe)) { Say '[swap] FAIL source_missing'; exit 1 }
if (-not (Test-Path $InstallRoot)) { Say '[swap] FAIL install_root_missing'; exit 1 }
$src = Get-Item $SourceExe
$mainPath = Join-Path $InstallRoot $MainExeName
if (-not (Test-Path $mainPath)) { Say '[swap] FAIL main_exe_missing'; exit 1 }

# 1) source sanity: PE header + optional sha256 pin
$fs = [IO.File]::OpenRead($SourceExe)
try {
    $hdr = New-Object byte[] 2
    $null = $fs.Read($hdr, 0, 2)
} finally { $fs.Dispose() }
if (-not ($hdr[0] -eq 0x4D -and $hdr[1] -eq 0x5A)) { Say '[swap] FAIL source_not_pe'; exit 1 }
$srcSha = Get-Sha $SourceExe
Say ('[swap] source_bytes=' + $src.Length + ' sha256=' + $srcSha)
if ($ExpectedSha256) {
    $want = $ExpectedSha256.Trim().ToLower()
    if ($srcSha -ne $want) { Say ('[swap] FAIL sha256_mismatch want=' + $want); exit 1 }
    Say '[swap] sha256_pinned=ok'
}

# 2) stop running shells (never touch the game process)
$stopNames = @('gta6box-shell-wpf', 'gta6box-shell', [IO.Path]::GetFileNameWithoutExtension($MainExeName))
foreach ($n in $stopNames) {
    $procs = @(Get-Process -Name $n -ErrorAction SilentlyContinue)
    foreach ($p in $procs) {
        Say ('[swap] stop pid=' + $p.Id + ' name=' + $p.ProcessName)
        if (-not $DryRun) { try { $p.CloseMainWindow() | Out-Null } catch { } }
    }
    if (-not $DryRun -and $procs.Count -gt 0) {
        Start-Sleep -Seconds 3
        foreach ($p in $procs) {
            $still = Get-Process -Id $p.Id -ErrorAction SilentlyContinue
            if ($still) { Say ('[swap] force_kill pid=' + $p.Id); Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        }
    }
}

# 3) backup current main exe (version + timestamp in the name)
$old = Get-Item $mainPath
$oldSha = Get-Sha $mainPath
$backupDir = Join-Path $InstallRoot 'backup'
if (-not $DryRun) { New-Item -ItemType Directory -Force -Path $backupDir | Out-Null }
if (-not $Version) { $Version = 'shell' }
$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
$backupPath = Join-Path $backupDir ('shell-' + $Version + '-' + $stamp + '.exe')
Say ('[swap] backup_from=' + $mainPath + ' bytes=' + $old.Length + ' sha256=' + $oldSha)
Say ('[swap] backup_to=' + $backupPath)
if (-not $DryRun) { Copy-Item -LiteralPath $mainPath -Destination $backupPath -Force }

# 4) atomic-ish replace: copy next to target, then Move. Any failure here must roll back,
#    otherwise the install root is left with the old exe plus a stray .new file.
$tempNew = $mainPath + '.new'
Say '[swap] copy_stage'
if (-not $DryRun) {
    try {
        Copy-Item -LiteralPath $SourceExe -Destination $tempNew -Force
        Move-Item -LiteralPath $tempNew -Destination $mainPath -Force
    } catch {
        Say ('[swap] FAIL replace_failed ' + $_.Exception.GetType().Name)
        if (Test-Path $tempNew) { Remove-Item -LiteralPath $tempNew -Force -ErrorAction SilentlyContinue; Say '[swap] cleaned temp_new' }
        # 回滚本身也会失败：不许吞异常，也不许在没恢复成功时打印 rolled_back
        try {
            Copy-Item -LiteralPath $backupPath -Destination $mainPath -Force -ErrorAction Stop
        } catch {
            Say ('[swap] FAIL rollback_copy_failed ' + $_.Exception.GetType().Name + ' backup=' + (Split-Path $backupPath -Leaf))
            Say '[swap] RESULT FAIL manual_restore_required'
            exit 3
        }
        $restoredSha = Get-Sha $mainPath
        if ($restoredSha -ne $oldSha) {
            Say ('[swap] FAIL rollback_sha_mismatch want=' + $oldSha + ' got=' + $restoredSha)
            Say '[swap] RESULT FAIL manual_restore_required'
            exit 3
        }
        Say ('[swap] rolled_back sha256=' + $restoredSha)
        exit 2
    }
    $newSha = Get-Sha $mainPath
    Say ('[swap] installed_bytes=' + (Get-Item $mainPath).Length + ' sha256=' + $newSha)
    if ($newSha -ne $srcSha) {
        Say '[swap] FAIL installed_sha_mismatch -> rollback'
        Copy-Item -LiteralPath $backupPath -Destination $mainPath -Force
        Say ('[swap] rolled_back sha256=' + (Get-Sha $mainPath))
        exit 1
    }
}

# 5) startup check: process must stay alive for StartupTimeoutSec
function Test-Startup([string]$exe) {
    if ($DryRun) { Say '[swap] dry_run skip_startup_check'; return $true }
    $p = Start-Process -FilePath $exe -WorkingDirectory $InstallRoot -PassThru
    Say ('[swap] started pid=' + $p.Id + ' wait=' + $StartupTimeoutSec + 's')
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSec)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 1
        $p.Refresh()
        if ($p.HasExited) { Say ('[swap] startup_exited code=' + $p.ExitCode); return $false }
    }
    $alive = -not $p.HasExited
    Say ('[swap] startup_alive=' + $alive + ' pid=' + $p.Id)
    if ($alive -and -not $KeepRunning) {
        # 自动化换壳不该留孤儿进程：验证通过后关掉，用户自己从桌面启动
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Say ('[swap] verified_proc_closed pid=' + $p.Id) } catch { }
    }
    return $alive
}

$ok = Test-Startup $mainPath
if (-not $ok) {
    if ($NoRollback) { Say '[swap] FAIL startup_failed no_rollback_flag -> left broken'; exit 2 }
    Say '[swap] rollback_begin'
    Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($MainExeName)) -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Copy-Item -LiteralPath $backupPath -Destination $mainPath -Force
    Say ('[swap] rollback_done sha256=' + (Get-Sha $mainPath))
    $restored = Test-Startup $mainPath
    Say ('[swap] rollback_startup_alive=' + $restored)
    exit 2
}

# 6) backup retention: keep newest N, drop files older than max age
$all = @(Get-ChildItem $backupDir -File -Filter 'shell-*.exe' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)
$cutoff = (Get-Date).AddDays(-$BackupMaxAgeDays)
$removed = 0
for ($i = 0; $i -lt $all.Count; $i++) {
    $f = $all[$i]
    $tooOld = $f.LastWriteTime -lt $cutoff
    $overQuota = $i -ge $KeepBackups
    if ($tooOld -or $overQuota) {
        Say ('[swap] remove_backup ' + $f.Name + ' age_days=' + [int]((Get-Date) - $f.LastWriteTime).TotalDays)
        if (-not $DryRun) { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue }
        $removed++
    }
}
Say ('[swap] backups_kept=' + [Math]::Min($KeepBackups, $all.Count) + ' removed=' + $removed)

# 7) install-root check runs on the success path by itself: nobody should have to remember it.
#    If it fails, the swap is not a success -> roll back.
$verify = Join-Path $PSScriptRoot 'verify-install.ps1'
if ((Test-Path $verify) -and -not $DryRun) {
    Say '[swap] verify_install_begin'
    & powershell -NoProfile -ExecutionPolicy Bypass -File $verify -Root $InstallRoot -MainExe $MainExeName | ForEach-Object { Say ('  ' + $_) }
    $vrc = $LASTEXITCODE
    Say ('[swap] verify_install_rc=' + $vrc)
    if ($vrc -ne 0) {
        Say '[swap] FAIL verify_install_failed -> rollback'
        Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($MainExeName)) -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        try {
            Copy-Item -LiteralPath $backupPath -Destination $mainPath -Force -ErrorAction Stop
        } catch {
            Say ('[swap] FAIL rollback_copy_failed ' + $_.Exception.GetType().Name)
            Say '[swap] RESULT FAIL manual_restore_required'
            exit 3
        }
        $restoredSha2 = Get-Sha $mainPath
        if ($restoredSha2 -ne $oldSha) {
            Say ('[swap] FAIL rollback_sha_mismatch want=' + $oldSha + ' got=' + $restoredSha2)
            Say '[swap] RESULT FAIL manual_restore_required'
            exit 3
        }
        Say ('[swap] rolled_back sha256=' + $restoredSha2)
        exit 4
    }
    Say '[swap] verify_install_ok'
}
Say '[swap] RESULT PASS'
exit 0
