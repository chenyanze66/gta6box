param(
    [Parameter(Mandatory)][string]$DataRoot,
    [Parameter(Mandatory)][string]$Root,
    [int]$VramMb = 0,
    [int]$ScreenW = 1920,
    [int]$ScreenH = 1080,
    [switch]$Amd,
    [int]$Fps = 30
)

# 画质预设：1080p + 低纹理，但阴影给到 medium（低阴影会出现方块状锯齿）
$cfgDir = Join-Path $DataRoot '7952987A'
New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
$cfgFile = Join-Path $cfgDir 'settings.ini'
if (-not (Test-Path $cfgFile)) {
    $payloadCfg = Join-Path $Root 'data\7952987A\settings.ini'
    if (Test-Path $payloadCfg) { Copy-Item $payloadCfg $cfgFile -Force }
}
if (-not (Test-Path $cfgFile)) { Write-Host '画质预设：没有 settings.ini，跳过'; return }

$tiny = $VramMb -le 8192
$mid = ($VramMb -gt 8192) -and ($VramMb -le 10240)
$high = $VramMb -gt 10240
$want = [ordered]@{
    resolution                   = if ($high -and $ScreenW -ge 2560) { '2560x1440' } else { '1920x1080' }
    frame_rate                   = [string]$Fps
    upscaler                     = if ($Amd) { 'fsr' } else { 'dlss' }
    upscaler_mode                = 'performance'
    texture_quality              = 'low'
    texture_streaming_quality    = 'low'
    graphics_quality_preset      = '2'
    directional_shadow_quality   = 'high'
    local_shadow_quality         = 'high'
    shadow_soft_shadows          = 'high'
    # Larp 的非光追阴影有黑框/方块伪影，开光追太阳阴影可消除（10GB+ 才给）
    rt_directional_shadows       = if ($high) { 'medium' } else { 'default' }
    rt_local_shadows             = 'default'
    # 方块阴影/暗斑：补全其余光追阴影开关，并抬高屏幕空间与高度阴影
    rt_lod_light_shadows         = 'default'
    rt_dynamic_shadows           = 'default'
    directional_screen_space_shadow_quality = if ($high) { 'high' } else { 'default' }
    world_height_shadow_quality  = if ($high) { 'high' } else { 'default' }
    # v1.2.0 的帧生成在本机实测不生成帧、反而抖动，默认关闭
    frame_generation             = if ($Amd) { '2x' } else { '3x' }
    shadow_alpha_shadow_quality  = if ($high) { 'high' } else { 'medium' }
    reflection_quality           = 'low'
    grass_lod                    = '0.5'
}
$text = Get-Content $cfgFile -Raw
foreach ($k in $want.Keys) {
    $pattern = '(?m)^' + [regex]::Escape($k) + ' = .*$'
    if ($text -match $pattern) {
        $text = [regex]::Replace($text, $pattern, ($k + ' = ' + $want[$k]))
    } elseif ($text -match '(?m)^\[picture\]') {
        $text = [regex]::Replace($text, '(?m)^(\[picture\])', ('$1' + [Environment]::NewLine + $k + ' = ' + $want[$k]), 1)
    }
}
Set-Content -Path $cfgFile -Value $text -Encoding UTF8 -NoNewline
Write-Host ('画质预设: 1920x1080 / ' + $want['upscaler_mode'] + ' / 纹理 ' + $want['texture_quality'] + ' / 阴影 ' + $want['directional_shadow_quality'])
