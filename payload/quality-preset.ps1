param(
    [string]$DataRoot = '',
    [string]$Root = '',
    [int]$VramMb = 0,
    [int]$ScreenW = 1920,
    [int]$ScreenH = 1080,
    [string]$Fps = 'default',
    [switch]$Amd
)

# 画面预设：按显存分档，只补缺失项，不覆盖用户已调好的值
#   强制重写：环境变量 LARP_PRESET_OVERWRITE=1，或 options.ini 里 preset_overwrite = 1

# settings.ini 可能在 DataRoot 下，也可能在 <DataRoot>\<游戏ID>\ 下
$cfgFile = Join-Path $DataRoot 'settings.ini'
if (-not (Test-Path $cfgFile)) {
    $sub = Get-ChildItem $DataRoot -Directory -ErrorAction SilentlyContinue |
           Where-Object { Test-Path (Join-Path $_.FullName 'settings.ini') } |
           Select-Object -First 1
    if ($sub) { $cfgFile = Join-Path $sub.FullName 'settings.ini' }
}
if (-not (Test-Path $cfgFile)) { Write-Host 'settings.ini 不存在，跳过预设'; return }

$tiny = $VramMb -le 8192
$mid  = ($VramMb -gt 8192) -and ($VramMb -le 10240)
$high = $VramMb -gt 10240

$want = [ordered]@{
    resolution                = if ($high -and $ScreenW -ge 2560) { '2560x1440' } else { '1920x1080' }
    upscaler                  = if ($Amd) { 'fsr' } else { 'dlss' }
    upscaler_mode             = if ($high) { 'balanced' } elseif ($mid) { 'performance' } else { 'performance' }
    upscaler_sharpening       = '0.3'
    frame_generation          = if ($tiny -or $Amd) { '2x' } else { '3x' }
    frame_generator           = if ($tiny -or $Amd) { 'fsr' } else { 'dlss' }
    texture_quality           = if ($high) { 'medium' } else { 'low' }
    texture_streaming_quality = 'default'
    graphics_quality_preset   = '2'
    directional_shadow_quality = if ($high) { 'high' } else { 'medium' }
    local_shadow_quality      = if ($high) { 'high' } else { 'medium' }
    shadow_soft_shadows       = if ($high) { 'high' } else { 'medium' }
    rt_directional_shadows    = if ($high) { 'medium' } else { 'default' }
    rt_local_shadows          = 'default'
    rt_lod_light_shadows      = 'default'
    rt_dynamic_shadows        = 'default'
    reflection_quality        = 'low'
    grass_lod                 = if ($high) { '0.5' } else { '0.35' }
    object_detail_distance    = if ($high) { '0.5' } else { '0.35' }
    small_cull_threshold      = if ($high) { '2' } else { '4' }
    map_msaa                  = 'off'
}

$text = Get-Content $cfgFile -Raw

# 强制覆盖开关
$force = $env:LARP_PRESET_OVERWRITE -eq '1'
if (-not $force) {
    $optFile = Join-Path $Root 'options.ini'
    if (Test-Path $optFile) {
        foreach ($line in (Get-Content $optFile -ErrorAction SilentlyContinue)) {
            $kv = $line.Trim() -split '=', 2
            if ($kv.Count -eq 2 -and $kv[0].Trim() -eq 'preset_overwrite' -and $kv[1].Trim() -eq '1') { $force = $true; break }
        }
    }
}

$added = 0
$overwritten = 0

# 只处理第一个 [picture] 节：节内按行匹配/替换/补键，避免误改其它节的同名键或重复插入
$picMatch = [regex]::Match($text, '(?im)^[ \t]*\[picture\][ \t]*(?=\r?$)')
if ($picMatch.Success) {
    $bodyStart = $picMatch.Index + $picMatch.Length
    $sectionHeaderRe = [regex]'(?im)^[ \t]*\[[^\]\r\n]+\][ \t]*(?=\r?$)'
    $nextSection = $sectionHeaderRe.Match($text, $bodyStart)
    $bodyEnd = if ($nextSection.Success) { $nextSection.Index } else { $text.Length }
    $body = $text.Substring($bodyStart, $bodyEnd - $bodyStart)

    $wantLookup = @{}
    foreach ($k in $want.Keys) { $wantLookup[$k.ToLowerInvariant()] = $k }
    $present = @{}
    $frSeen = $false

    $lines = [regex]::Split($body, '(?<=\n)')
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if (-not $line) { continue }
        $content = $line
        $eol = ''
        if ($line.EndsWith("`r`n")) { $eol = "`r`n"; $content = $line.Substring(0, $line.Length - 2) }
        elseif ($line.EndsWith("`n")) { $eol = "`n"; $content = $line.Substring(0, $line.Length - 1) }

        if ($content -match '^[ \t]*([A-Za-z0-9_]+)[ \t]*=[ \t]*(.*)$') {
            $key = $Matches[1]
            $val = $Matches[2].Trim()
            $keyLower = $key.ToLowerInvariant()

            if ($keyLower -eq 'frame_rate') {
                # 历史非法值归一：引擎只认 default/30/40/60；只检查并改写节内第一处
                if (-not $frSeen) {
                    $frSeen = $true
                    if ($val -notin @('default', '30', '40', '60')) {
                        $lines[$i] = 'frame_rate = default' + $eol
                        Write-Host ('frame_rate 归一：非法值 ' + $val + ' -> default（引擎只接受 default/30/40/60）')
                    }
                }
                continue
            }

            if ($wantLookup.ContainsKey($keyLower)) {
                $canonical = $wantLookup[$keyLower]
                if (-not $present.ContainsKey($canonical)) {
                    $present[$canonical] = $true
                    if ($force) { $overwritten++ }
                }
                if ($force) { $lines[$i] = $canonical + ' = ' + $want[$canonical] + $eol }
            }
        }
    }

    $body = $lines -join ''
    $missing = @()
    foreach ($k in $want.Keys) {
        if (-not $present.ContainsKey($k)) { $missing += ($k + ' = ' + $want[$k]) }
    }
    if ($missing.Count -gt 0) {
        $defaultEol = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
        if ($body.StartsWith("`r`n")) {
            $body = "`r`n" + ($missing -join "`r`n") + "`r`n" + $body.Substring(2)
        } elseif ($body.StartsWith("`n")) {
            $body = "`n" + ($missing -join "`n") + "`n" + $body.Substring(1)
        } else {
            $body = $defaultEol + ($missing -join $defaultEol) + $body
        }
        $added = $missing.Count
    }

    $text = $text.Substring(0, $bodyStart) + $body + $text.Substring($bodyEnd)
}

Set-Content -Path $cfgFile -Value $text -Encoding UTF8 -NoNewline

Write-Host ('画质预设: 模式 ' + $want['upscaler_mode'] + ' / 纹理 ' + $want['texture_quality'] + ' / 帧生成 ' + $want['frame_generation'] + ' (' + $want['frame_generator'] + ')')
Write-Host ('预设写入: 新增 ' + $added + ' 项，覆盖 ' + $overwritten + ' 项' + $(if ($force) { '（强制模式）' } else { '（仅补缺失，保留用户设置）' }))