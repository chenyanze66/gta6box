# GTA6Box 启动脚本（VODKA 运行环境 / 全量替换版）
# 统一版本：由包内 runtime.json/BUILD.txt 的 GTA6Box 版本号标识，不再显示单独内核版本
# 客户端只传 -Exe；Series S/X、nv-profile、options.ini 都在这里自动处理。
param(
    [string]$Exe = '',
    [string]$GameDir = '',
    [switch]$SeriesS,
    [switch]$SeriesX,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$bin = Join-Path $root 'bin'
$vodka = Join-Path $bin 'vodka.exe'
if (-not (Test-Path $vodka)) { Write-Host ('找不到 vodka.exe（' + $bin + '）'); exit 1 }

if (-not $Exe) {
    if (-not $GameDir) { Write-Host '用法: play.ps1 -Exe <game_scarlett_master.exe>'; exit 1 }
    $Exe = Join-Path $GameDir 'game_scarlett_master.exe'
}
if (-not (Test-Path $Exe)) { Write-Host ('找不到游戏主程序：' + $Exe); exit 1 }
$game = (Resolve-Path (Split-Path -Parent $Exe)).Path
$gameFile = Join-Path $root 'game-dir.txt'
$old = if (Test-Path $gameFile) { (Get-Content $gameFile -TotalCount 1).Trim() } else { '' }
if ($old -ne $game) { $game | Set-Content -Encoding utf8 $gameFile; Write-Host ('游戏目录: ' + $game) }

$vramMb = 0
$vramSmi = 0
$vramReg = 0
$vramWmi = 0
try {
    if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) {
        $vramSmi = [int]((& nvidia-smi --query-gpu=memory.total --format=csv,noheader,nounits 2>$null | Select-Object -First 1).Trim())
        $vramMb = $vramSmi
    }
} catch { }
if ($vramMb -le 0) {
    try {
        $vc = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($vc -and $vc.AdapterRAM -gt 0) {
            $vramWmi = [int]([math]::Round($vc.AdapterRAM / 1MB))
            $vramMb = $vramWmi
        }
    } catch { }
}
# 档位：<=8G 用 Series S；8~10G 用 Series S 但提预算；>=10G 用 Series X（高保真）
$isNvidia = [bool](Get-Command nvidia-smi -ErrorAction SilentlyContinue)
# 12GB 及以上放开 60，其余锁 30（锁帧换帧时间稳定）
# AMD 卡在 Windows 上 WMI AdapterRAM 常只报 4GB（32 位溢出），改读注册表 64 位值
#region REG-VRAM
# 注册表显存：唯一入口，全程按 byte 比较、最后一次折算 MB。
# 历史 bug：原写法 if ($__q -gt $__regVram) { $__regVram = [int]($__q/1MB) } 是拿 byte 与已折算的 MB 比大小，
# 本机 512MB 集显(536870912 byte) 会"赢过" 12227MB 独显(12820938752 byte)，结果变成 512；
# 平时被 max(nvidia-smi, 注册表) 盖住，一旦 nvidia-smi 读不到，档位与预算就会按 512MB 走。
function Get-RegVramMb {
    param([object[]]$Adapters, [string]$Vendor = '')
    $bytes = [int64]0
    foreach ($a in $Adapters) {
        if ($null -eq $a) { continue }
        if ($Vendor) {
            $d = ''
            if ($a.Desc) { $d = [string]$a.Desc }
            if ($d -notmatch $Vendor) { continue }
        }
        $b = [int64]$a.Bytes
        if ($b -gt $bytes) { $bytes = $b }
    }
    if ($bytes -le 0) { return 0 }
    return [int]([math]::Round($bytes / 1MB))
}
#endregion REG-VRAM

# 收集注册表里的显示适配器（驱动名 + qwMemorySize 原始字节），供上面函数判定
$__adapters = @()
foreach ($__base in @('HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}', 'HKLM:\SYSTEM\CurrentControlSet\Control\Video')) {
    $__items = Get-ChildItem $__base -Recurse -Depth 2 -ErrorAction SilentlyContinue
    foreach ($__it in $__items) {
        $__q = (Get-ItemProperty $__it.PSPath -Name 'HardwareInformation.qwMemorySize' -ErrorAction SilentlyContinue).'HardwareInformation.qwMemorySize'
        if ($__q) {
            $__desc = ''
            try { $__desc = [string]((Get-ItemProperty $__it.PSPath -Name 'DriverDesc' -ErrorAction SilentlyContinue).DriverDesc) } catch { }
            $__adapters += [pscustomobject]@{ Desc = $__desc; Bytes = [int64]$__q }
        }
    }
}
# 档位/预算路径：全部适配器取最大。A 卡没有 nvidia-smi，这条路径必须包含别家卡，不能只认 NVIDIA
$__regVram = Get-RegVramMb -Adapters $__adapters
# 帧生成第二源：只认 NVIDIA 适配器（集显/别家卡不算第二源）
$vramReg = Get-RegVramMb -Adapters $__adapters -Vendor 'NVIDIA'
if ($__regVram -gt $vramMb) { $vramMb = $__regVram }
if ($vramMb -le 0) { $vramMb = 8192 }   # 全都读不到时按 8G 处理，避免误锁 30

# WMI AdapterRAM 是 32 位值，大显存会溢出成 4096 MB；只有“WMI 恰好 4096 且注册表没有 qwMemorySize 真实值”
# 才按溢出嫌疑抬到 12288。注册表有真实值时按真实值分档，WMI 读到其它值时也按实测值分档。
if (-not $isNvidia -and $vramWmi -eq 4096 -and $__regVram -le 0) { $vramMb = 12288 }

# === MFG 解锁器判据：架构 + 显存 + HAGS 三条件，任一不满足都不给 ===
# 内核事实（larp.exe 内嵌字符串）：LARP_MFG_UNLOCKER=1 在 Ada/Blackwell（RTX 40/50）是内置原生多倍帧生成，
# 不需要外挂 DLL；Turing/Ampere（RTX 20/30）必须外挂 mfg\winmm.dll，而它会 detour NGX，让 DLSS 超分报
# 0xBAD00004（帧生成与超分只能二选一）；Pascal 及更早没有 Tensor Core，任何解锁器都无解。
# 三条前置（2026-12-13 P0：Win10 + 8GB + 帧生成 三条件同时命中 → 0x887A0005 的推演）：
#   1) 架构必须是 40/50 系（Ada/Blackwell），否则内置解锁器根本不生效；
#   2) 显存必须 > 8192 MB：帧生成呈现链是 buffers=4、缓冲随倍数线性涨；档位表本来就把 8GB 锁在 2x，
#      解锁器在 8GB 上的唯一效果是把我们锁死的 3x/4x 重新打开，收益 0、风险不为 0；
#   3) 硬件加速 GPU 计划（HAGS）必须开着：帧生成的硬性要求（play.log 的 requirements 明写
#      "hardware GPU scheduling"），Win10 默认关闭；读不到 / 值为 1 / 其它 一律按"没开"处理。
#region MFG-DECISION
function Get-MfgUnlockerDecision {
    param([bool]$IsNvidia, [string]$ArchName, [string]$GpuName, [int]$VramMb = 0, [int]$VramSmi = 0, [int]$VramReg = 0, [bool]$HagsOn = $false)
    $arch = ''
    if ($ArchName) { $arch = $ArchName.Trim().ToLowerInvariant() }
    $name = ''
    if ($GpuName) { $name = $GpuName.Trim() }
    $verdict = ''
    if (-not $IsNvidia) { $verdict = 'off:not-nvidia' }
    elseif ($arch -match 'blackwell|ada') { $verdict = 'arch-ok' }
    elseif ($arch -match 'ampere|turing|volta') { $verdict = 'off:needs-external-dll-conflicts-with-dlss-sr' }
    elseif ($arch -match 'pascal|maxwell|kepler|fermi') { $verdict = 'off:no-tensor-cores' }
    else {
        # 拿不到架构字段时才退回型号判断；两边都认不出就按"不给"处理
        if ($name -match 'RTX\s*[45]0\d{2}') { $verdict = 'arch-ok' }
        elseif ($name -match 'RTX\s*[23]0\d{2}') { $verdict = 'off:needs-external-dll-byname' }
        elseif ($name -match 'RTX\s*A\d{4}') { $verdict = 'off:ampere-professional-byname' }
        elseif ($name -match 'GTX\s*1[06]\d{2}') { $verdict = 'off:no-tensor-cores-byname' }
        else { $verdict = 'off:unknown-arch' }
    }
    if ($verdict -eq 'arch-ok') {
        if ($VramSmi -le 0) { $verdict = 'off:vram-smi-absent' }
        elseif ($VramReg -le 0) { $verdict = 'off:vram-reg-absent' }
        elseif (($VramSmi -le 8192) -and ($VramReg -le 8192)) { $verdict = 'off:vram-le-8192' }
        elseif (($VramSmi -le 8192) -or ($VramReg -le 8192)) { $verdict = 'off:vram-src-split' }
        elseif (-not $HagsOn) { $verdict = 'off:hags-off' }
        else { $verdict = 'on:builtin-native' }
    }
    return [pscustomobject]@{
        Enable = $verdict.StartsWith('on:')
        Reason = $verdict
        Arch   = $arch
        Gpu    = $name
        VramMb = $VramMb
        VramSmi = $VramSmi
        VramReg = $VramReg
        HagsOn = $HagsOn
    }
}
#endregion MFG-DECISION

$nvArch = ''
$nvGpuName = ''
if ($isNvidia) {
    try {
        foreach ($__line in (& nvidia-smi -q 2>$null)) {
            if ($__line -match '^\s*Product Architecture\s*:\s*(.+)$') {
                if ($Matches[1].Trim() -ne 'N/A') { $nvArch = $Matches[1].Trim() }
            } elseif ($__line -match '^\s*Product Name\s*:\s*(.+)$' -and -not $nvGpuName) {
                $nvGpuName = $Matches[1].Trim()
            }
        }
    } catch { }
}
# --- 主机环境取证：HAGS / TdrDelay / gpu.txt 脏缓存，一律 ASCII、一行一项，方便 grep ---
# play.log 会被 Start-Process 的重定向截断（脚本自己的 Write-Host 不会进 play.log），
# 持久通道是 logs\host-env.log；游戏退出后再把同样几行追加到 play.log 末尾，
# 让壳上报的 launch_fail「play.log 尾 200 行」能带上。
$__logs = Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $__logs | Out-Null
$__envLog = Join-Path $__logs 'host-env.log'
$hagsRaw = $null
$hagsState = 'unknown'
$tdrRaw = $null
try {
    $__gd = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers' -ErrorAction Stop
    if ($null -ne $__gd.HwSchMode) { $hagsRaw = [int]$__gd.HwSchMode }
    if ($null -ne $__gd.TdrDelay) { $tdrRaw = $__gd.TdrDelay }
} catch { }
if ($null -ne $hagsRaw) { if ($hagsRaw -eq 2) { $hagsState = 'on' } else { $hagsState = 'off' } }
$hagsOn = ($hagsState -eq 'on')
$__stamp = Get-Date -Format 'yyyy-MM-ddTHH:mm:ss'
$__envLines = @()
$__envLines += ('[' + $__stamp + '] hags=' + $hagsState + ' (HwSchMode=' + $(if ($null -ne $hagsRaw) { $hagsRaw } else { 'absent' }) + ')')
$__envLines += ('[' + $__stamp + '] tdr_delay=' + $(if ($null -ne $tdrRaw) { $tdrRaw } else { 'absent' }))
$__bothGt = [string](($vramSmi -gt 8192) -and ($vramReg -gt 8192))
$__envLines += ('[' + $__stamp + '] vram_sources smi=' + $vramSmi + ' reg=' + $vramReg + ' both_gt_8192=' + $__bothGt + ' reg_scan_raw=' + $__regVram)

# gpu.txt 脏缓存诊断（A32：该文件永不失效，8151/8188 这些值被多台机器共用）——只读，不删不改用户文件
$__installRoot = Split-Path (Split-Path $root -Parent) -Parent
if (-not $__installRoot) { $__installRoot = Split-Path $root -Parent }
$__gpuTxt = Join-Path $__installRoot 'data\gpu.txt'
$__gpuTxtMtime = 'absent'
$__gpuTxtContent = 'absent'
if (Test-Path $__gpuTxt) {
    try {
        $__gpuTxtMtime = (Get-Item $__gpuTxt).LastWriteTime.ToString('yyyy-MM-ddTHH:mm:ss')
        $__gpuTxtContent = ((Get-Content $__gpuTxt -Raw -ErrorAction Stop) -replace "`r?`n", ' ').Trim()
    } catch { }
}
$__gpuDetected = $nvGpuName + '|' + $vramMb
$__gpuMatch = 'absent'
if ($__gpuTxtContent -ne 'absent') { $__gpuMatch = [string]($__gpuTxtContent -eq $__gpuDetected) }
$__envLines += ('[' + $__stamp + '] gpu_cache path=' + $__gpuTxt + ' mtime=' + $__gpuTxtMtime + ' content="' + $__gpuTxtContent + '" detected="' + $__gpuDetected + '" match=' + $__gpuMatch)

try { $__envLines | Add-Content -Path $__envLog -Encoding ascii -ErrorAction Stop } catch { }
foreach ($__envLine in $__envLines) { Write-Host $__envLine }

$mfg = Get-MfgUnlockerDecision -IsNvidia $isNvidia -ArchName $nvArch -GpuName $nvGpuName -VramMb $vramMb -VramSmi $vramSmi -VramReg $vramReg -HagsOn $hagsOn
Write-Host ('MFG_UNLOCKER: enable=' + $mfg.Enable + ' reason=' + $mfg.Reason + ' arch=' + $(if ($mfg.Arch) { $mfg.Arch } else { '-' }) + ' gpu=' + $(if ($mfg.Gpu) { $mfg.Gpu } else { '-' }) + ' vram=' + $mfg.VramMb + ' vram_smi=' + $mfg.VramSmi + ' vram_reg=' + $mfg.VramReg + ' hags=' + $mfg.HagsOn)

# 不锁帧：settings/options 写合法值 default（引擎只认 default/30/40/60）；LARP_FRAME_RATE 环境变量用 0 表示不设
$fpsCap = 'default'
$useS = ($vramMb -le 8192)
if ($SeriesS) { $useS = $true }
if ($SeriesX) { $useS = $false }

# 4) 存档与设置：两套内核（Darner / Larp）共用同一个目录，换内核不丢档
$dataRoot = Join-Path $env:LOCALAPPDATA 'GTA6Box\data\game'
New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null
if (-not (Get-ChildItem $dataRoot -Force | Select-Object -First 1)) {
    foreach ($src in @((Join-Path $env:LOCALAPPDATA 'darner\data'),
                       (Join-Path $env:LOCALAPPDATA 'GTA6Box\data\larp'),
                       (Join-Path $root 'data'))) {
        if (Test-Path $src) {
            Copy-Item (Join-Path $src '*') $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host ('已迁移历史存档: ' + $src)
            break
        }
    }
}
$env:LARP_DATA_DIR = $dataRoot
Write-Host ('存档目录: ' + $dataRoot)

# 每次启动前留一份存档压缩备份（每天一份，最多留 5 份）
try {
    $saves = Join-Path $dataRoot '7952987A'
    if (Test-Path $saves) {
        $size = (Get-ChildItem $saves -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        if ($size -gt 0) {
            $bkDir = Join-Path $env:LOCALAPPDATA 'GTA6Box\backups'
            New-Item -ItemType Directory -Force -Path $bkDir | Out-Null
            $stamp = Get-Date -Format 'yyyyMMdd'
            $bk = Join-Path $bkDir ('saves-' + $stamp + '.zip')
            if (-not (Test-Path $bk)) {
                Compress-Archive -Path (Join-Path $saves '*') -DestinationPath $bk -CompressionLevel Optimal -ErrorAction SilentlyContinue
                $all = Get-ChildItem $bkDir -Filter 'saves-*.zip' | Sort-Object Name -Descending
                if ($all.Count -gt 5) { $all | Select-Object -Skip 5 | Remove-Item -Force -ErrorAction SilentlyContinue }
                if (Test-Path $bk) { Write-Host ('存档已备份: ' + $bk) }
            }
        }
    }
} catch { Write-Host ('存档备份跳过: ' + $_.Exception.Message) }
$ini = Join-Path $root 'options.ini'
# 内存也参与分档：显存够但内存小的机器会被着色器编译打爆
$ramMb = 0
try {
    $cs = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
    if ($cs) { $ramMb = [int]($cs.TotalPhysicalMemory / 1MB) }
} catch { }

# 流送预算：不再手动压低。8 GB 及以下显存给 4096，其余交给官方自动值。
# 官方 v1.3.1-rc.3 说明：低于自动值会缺贴图并可能崩溃（0x80000003）。
# 流送预算：按官方 setup-and-quickstart.md 的显存分档
#   6 GB 及以下 1500 · 8-10 GB 2500 · 12 GB 3000 · 16 GB+ 默认自动
# 流送预算（stream_budget）：按官方 setup-and-quickstart.md 分档后 +8G 档微调
#   6 GB 及以下 1500 · 8-10 GB 2800（官方 2500，此处微调 +12%）· 12 GB 3000 · 16 GB+ 默认
#   判断是否合适：看 play.log 的 streamed memory refusals，几十万级即正常，千万级说明额度不够
$budget = if ($vramMb -le 0) { 'default' }
          elseif ($vramMb -le 6144) { '1500' }
          elseif ($vramMb -le 10240) { '2800' }
          elseif ($vramMb -le 12288) { '3200' }
          else { 'default' }

# 云端下发的启动参数（客户端心跳写入），有就覆盖自动档
$overrides = @{}
$ovFile = Join-Path $dataRoot 'launch-overrides.json'
if (Test-Path $ovFile) {
    # 注意：PowerShell 5.1 不支持 ConvertFrom-Json -AsHashtable，必须手动转
    try {
        $obj = Get-Content $ovFile -Raw | ConvertFrom-Json
        foreach ($p in $obj.PSObject.Properties) { $overrides[$p.Name] = $p.Value }
    } catch { $overrides = @{} }
}
if ($overrides['budget']) { $budget = [string]$overrides['budget'] }

# 帧率上限覆盖（launch-overrides.json 的顶层键 frame_rate）。
# 位置说明：必须在写 options.ini 和注入 LARP_FRAME_RATE 之前处理——env 会覆盖 settings.ini；
# 改 $fpsCap 才会同时反映到 options.ini 与启动环境（旧版 env_LARP_FRAME_RATE 死键不会参与）。
# settings/options 合法值：default / 30 / 40 / 60；default = 不限制（env 侧对应 0 = 不设）。
if ($null -ne $overrides['frame_rate']) {
    $__fr = [string]$overrides['frame_rate']
    if ($__fr -in @('default', '30', '40', '60')) { $fpsCap = $__fr }
    else { Write-Host ('忽略 launch-overrides 的 frame_rate=' + $__fr + '：只接受 default/30/40/60') }
}

$iniLines = @(
    '; GTA6Box auto-generated (frame cap + stream budget)',
    ('frame_rate = ' + $fpsCap),
    ('stream_budget = ' + $budget)
)
Set-Content -Path $ini -Value $iniLines -Encoding ascii

$heap = if ($vramMb -ge 10240) { 2048 } else { 1024 }
# 着色器堆按"显卡+堆大小"记一次就够，不跟版本走，避免每次升级都重弹 UAC
$heapMarkerDir = Join-Path $env:LOCALAPPDATA 'GTA6Box'
New-Item -ItemType Directory -Force -Path $heapMarkerDir | Out-Null
$globalMarker = Join-Path $heapMarkerDir ('nv-profile-' + $heap + '.done')
# 着色器预加载线程：按物理核心给，减少首次编译卡顿
$threads = [Math]::Max(2, [int]([Environment]::ProcessorCount / 2))
# 内存 ≤16 GB 的机器把编译并发压到 4，避免着色器编译把内存打满
if ($ramMb -gt 0 -and $ramMb -le 16384) { $threads = [Math]::Min(4, $threads) }
if ($overrides['threads']) { $threads = [int]$overrides['threads'] }
$env:LARP_PRELOAD_THREADS = [string]$threads
foreach ($k in $overrides.Keys) {
    if ($k -like 'env_*' -and $overrides[$k]) { Set-Item -Path ('Env:' + $k.Substring(4)) -Value ([string]$overrides[$k]) }
}
$marker = if (Test-Path $globalMarker) { $globalMarker } else { Join-Path $root ('.nv-profile-' + $heap) }
if (-not (Test-Path $marker) -and -not $DryRun) {
    Write-Host ('设置显卡着色器堆为 ' + $heap + ' MB（需要管理员，会弹一次 UAC）…')
    try {
        $p = Start-Process -FilePath $vodka -ArgumentList @('nvprofile') -Verb RunAs -PassThru -WindowStyle Hidden
try { $p | Wait-Process -Timeout 45 -ErrorAction Stop } catch { Write-Host '显卡堆设置未完成（可能是 UAC 没人点），跳过继续启动游戏' }
if (Test-Path $globalMarker) { } elseif ($p -and $p.HasExited -and $p.ExitCode -eq 0) { Set-Content -Path $globalMarker -Value ('heap=' + $heap) -Encoding ascii }
        if ($p.ExitCode -eq 0) { Set-Content -Path $marker -Value ('heap=' + $heap) -Encoding ascii; Write-Host '显卡配置完成' }
        else { Write-Host ('显卡配置失败（退出码 ' + $p.ExitCode + '）') }
    } catch { Write-Host ('显卡配置失败: ' + $_.Exception.Message) }
}


# 5) 画质预设：按显示器分辨率与显存分档（详见 quality-preset.ps1）
$screenW = 1920; $screenH = 1080
try {
    Add-Type -AssemblyName System.Windows.Forms
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    if ($b.Width -gt 0 -and $b.Height -gt 0) { $screenW = $b.Width; $screenH = $b.Height }
} catch { }
$preset = Join-Path $root 'quality-preset.ps1'
if (Test-Path $preset) { . $preset -DataRoot $dataRoot -Root $root -VramMb $vramMb -ScreenW $screenW -ScreenH $screenH -Amd:(-not $isNvidia) -Fps $fpsCap }

Write-Host ('显存: ' + $vramMb + ' MB  模式: Xbox Series ' + $(if ($useS) { 'S' } else { 'X' }))
Write-Host ('日志: ' + (Join-Path $root 'logs\play.log'))
if ($DryRun) { Write-Host 'DryRun：不启动游戏'; exit 0 }

# 6) 直接调 larp.exe（不经过 launch.ps1，才好控制帧率上限）
$title = $Exe
$cacheDir = $env:LARP_CACHE_DIR
if (-not $cacheDir) {
    # 着色器缓存放安装盘（约 25 GB），不占 C 盘；旧版在 %LOCALAPPDATA%，这里自动迁移一次
    $installRoot = Split-Path (Split-Path $root -Parent) -Parent
    if (-not $installRoot) { $installRoot = Split-Path $root -Parent }
    $cacheDir = Join-Path $installRoot 'cache\larp'
    $legacy = Join-Path $env:LOCALAPPDATA 'GTA6Box\cache\larp'
    if ((Test-Path $legacy) -and -not (Test-Path (Join-Path $cacheDir 'pipelines'))) {
        New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
        & robocopy $legacy $cacheDir /E /XC /XN /XO /NFL /NDL /NJH /NJS /NP | Out-Null
        Write-Host ('着色器缓存已从 C 盘迁移到: ' + $cacheDir)
    }
}
New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null

# 老用户缓存迁移：以前缓存在 payload 版本目录里，换到固定目录时别让它白编一遍
if (-not (Test-Path (Join-Path $cacheDir 'pipelines'))) {
    $legacyCache = Join-Path $root 'cache'
    if (Test-Path (Join-Path $legacyCache 'pipelines')) {
        Write-Host '迁移旧着色器缓存…'
        & robocopy $legacyCache $cacheDir /E /XC /XN /XO /NFL /NDL /NJH /NJS /NP | Out-Null
    }
}
$logs = Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $logs | Out-Null
$log = Join-Path $logs 'play.log'

$env:LARP_CACHE_DIR = $cacheDir
$env:LARP_DATA_DIR = $dataRoot
$env:LARP_DLSS_PATH = Join-Path $bin 'dlss'
$env:LARP_STREAMLINE_DIR = Join-Path $bin 'streamline'
$env:LARP_FSR_PATH = Join-Path $bin 'fsr'
$env:LARP_DS_TRIGGERS = '1'
$__groot = Split-Path (Split-Path $PSCommandPath -Parent) -Parent
$__pmf = Join-Path (Split-Path $__groot -Parent) 'data\prompt-mode.txt'
if (-not $env:LARP_PROMPTS -and (Test-Path $__pmf)) {
    $__v = (Get-Content $__pmf -Raw).Trim()
    if ($__v) { $env:LARP_PROMPTS = $__v }
}
if (-not $env:LARP_PROMPTS) { $env:LARP_PROMPTS = 'xbox' }
# 提示文字用键盘按键，不显示手柄图标（F10 里也能改）
# 帧率交给 settings.ini 的 frame_rate；LARP_FRAME_RATE 会覆盖它，不锁帧时按引擎约定写 0（不设上限）
# 锁帧时直接写 30/40/60；不再把设置里的 default 或历史非法值写进环境变量
$env:LARP_FRAME_RATE = if ($fpsCap -eq 'default') { '0' } else { [string]$fpsCap }
# 帧生成解锁器：判据在上面的 Get-MfgUnlockerDecision（按架构）。不给时必须清掉，
# 免得用户环境里残留旧值把 30 系的 DLSS 超分搞挂。
# VODKA 的 LARP_MFG_UNLOCKER 要的是 DLL 路径（不是 '1'）；DLL 随运行库放在 bin\mfg\（未安装或未启用则清掉环境变量）
$mfgDll = Join-Path $bin 'mfg\MFGUnlocker.dll'
if ($mfg.Enable -and (Test-Path $mfgDll)) { $env:LARP_MFG_UNLOCKER = $mfgDll }
else { Remove-Item Env:LARP_MFG_UNLOCKER -ErrorAction SilentlyContinue }

$vodkaArgs = @('run', ('"' + $title + '"'), '--execute')
if ($useS) { $vodkaArgs += @('--console', 'series-s') }
if ($budget -ne 'default') { $vodkaArgs += @('--stream-budget', $budget) }
$vodkaArgs += '--'
$vodkaArgs += '-skipToIIS'

Set-Location $root
$proc = Start-Process -FilePath $vodka -ArgumentList $vodkaArgs -NoNewWindow -PassThru -RedirectStandardOutput $log -RedirectStandardError ($log + '.err')
$null = $proc.Handle
$proc.WaitForExit()
if (Test-Path ($log + '.err')) { Get-Content ($log + '.err') | Add-Content $log; Remove-Item ($log + '.err') -Force -ErrorAction SilentlyContinue }
# 主机环境几行追加进 play.log 末尾：play.log 被重定向截断，脚本早期的 Write-Host 进不去，
# 但崩溃/关窗后这里仍会执行，所以尾 200 行能带上 hags / tdr_delay / gpu_cache
try { $__envLines | Add-Content -Path $log -Encoding ascii -ErrorAction Stop } catch { }

exit $proc.ExitCode

$launch = Join-Path $bin 'launch.ps1'
$argv = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$launch)
if ($useS) { $argv += '-SeriesS' }
& powershell @argv
exit $LASTEXITCODE
