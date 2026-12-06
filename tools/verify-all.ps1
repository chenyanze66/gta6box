$ErrorActionPreference='Continue'
$results = @()
function Check($name, $ok, $detail) { $script:results += [pscustomobject]@{Item=$name; Ok=$ok; Detail=$detail}; if ($ok) { Write-Host ('PASS ' + $name + '  ' + $detail) } else { Write-Host ('FAIL ' + $name + '  ' + $detail) } }

# ---- 服务端 ----
$h1 = curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6/health'
Check '线上 health' ($h1 -eq '200') $h1
$h2 = curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6-dev/health'
Check '调试 health' ($h2 -eq '200') $h2
$m = curl.exe -s 'https://chuanpiao.ltd/gta6/api/latest' | ConvertFrom-Json
Check 'manifest 版本一致' ($m.latest -eq $m.client.version) ($m.latest + ' / ' + $m.client.version)
Check 'manifest 有可选文件' (@($m.files | Where-Object { $_.optional }).Count -gt 0) ('可选 ' + @($m.files | Where-Object { $_.optional }).Count + ' 个')
$unauth = curl.exe -s -o NUL -w '%{http_code}' -X POST 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/admin/prune'
Check '写接口无 token 拒绝' ($unauth -eq '401' -or $unauth -eq '403') $unauth
$tok = (ssh -i 'C:\Users\Administrator\.ssh\id_ed25519_ecs' root@116.62.43.112 'grep GTA6_ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
$stok = (ssh -i 'C:\Users\Administrator\.ssh\id_ed25519_ecs' root@116.62.43.112 'grep GTA6_ADMIN_TOKEN /opt/gta6-staging/.env | cut -d= -f2').Trim()
$o = curl.exe -s -H ('X-Admin-Token: ' + $tok) 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/overview' | ConvertFrom-Json
Check '后台概览可读' ($null -ne $o.devices) ('设备 ' + $o.devices + ' / 卸载 ' + $o.uninstalled)
Check '卸载统计字段存在' ($null -ne $o.uninstalled_7d) ('近7天 ' + $o.uninstalled_7d)
$c = curl.exe -s 'https://chuanpiao.ltd/gta6/api/compat' | ConvertFrom-Json
Check '兼容性接口可用' ($null -ne $c.items) ('条目 ' + @($c.items).Count)
$g1 = (curl.exe -s -H ('X-Admin-Token: ' + $tok) 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/admin/cleanup-guard')
Check '线上只读关闭' ($g1 -match 'false') $g1
$g2 = (curl.exe -s -H ('X-Admin-Token: ' + $stok) 'https://chuanpiao.ltd/gta6-dev/api/admin/cleanup-guard')
Check '调试只读开启' ($g2 -match 'true') $g2
Check '线上后台页面' ((curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6-ops-k7m3x9/') -eq '200') '200'
Check '调试后台页面' ((curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6-dev/ui') -eq '200') '200'

# ---- 教程 ----
$guideCode = curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6box/guide'
Check '教程页面可访问' ($guideCode -eq '200') $guideCode
$p = (curl.exe -s 'https://chuanpiao.ltd/gta6box/guide') -join "`n"
Check '教程正文够长' ($p.Length -gt 8000) ('字符 ' + $p.Length)
Check '教程含返回首页' ($p -match '返回首页') 'ok'
Check '教程含激活码章节' ($p -match '激活码') 'ok'
Check '教程含灵敏度章节' ($p -match '灵敏度') 'ok'
Check '教程配图1' ((curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6box/files/act.png') -eq '200') 'act.png'
Check '教程配图2' ((curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6box/files/panel.png') -eq '200') 'panel.png'
Check '官网首页' ((curl.exe -s -o NUL -w '%{http_code}' 'https://chuanpiao.ltd/gta6box/') -eq '200') '200'
Check '官网安装包' ((curl.exe -s -o NUL -w '%{http_code}' -I 'https://chuanpiao.ltd/gta6box/files/GTA6Box.exe') -eq '200') '200'

$results | ConvertTo-Json -Depth 3 | Set-Content 'E:\verify-server.json' -Encoding UTF8
Write-Host ''
Write-Host ('合计 ' + @($results).Count + ' 项，失败 ' + @($results | Where-Object { -not $_.Ok }).Count)