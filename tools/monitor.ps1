# GTA6Box 服务端监控：每 30 秒采一次状态，写日志；发现异常打印 ALERT
param([int]$IntervalSec = 30, [int]$Rounds = 0, [string]$Log = 'E:\gta6-monitor.log')
$key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs'
$ssh = 'ssh -o ConnectTimeout=8 -o BatchMode=yes -i "' + $key + '" root@116.62.43.112'
$py = @'
import sys, os, time, json
sys.path.insert(0, '/opt/gta6')
os.environ['GTA6_DATA_DIR'] = '/opt/gta6/data'
os.environ['GTA6_FILES_DIR'] = '/opt/gta6/files'
import store
now = time.time(); latest = store._latest_version()
out = {'t': int(now), 'latest': latest}
with store.db() as c:
    s = c.execute('SELECT owner, last_progress, bytes_done, bytes_total FROM slot WHERE id=1').fetchone()
    out['slot'] = dict(s) if s else None
    out['head'] = store._queue_head(c, now, latest)
    rows = c.execute('SELECT id, payload_ver, app_running, last_seen, queued_at FROM devices').fetchall()
    out['devices'] = [{'id': r['id'], 'ver': r['payload_ver'], 'app': r['app_running'],
                       'age': int(now-(r['last_seen'] or 0)), 'queued': int(now-(r['queued_at'] or 0)) if r['queued_at'] else None} for r in rows]
print(json.dumps(out))
'@
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($py))
$i = 0
while ($true) {
    $i++
    $ts = (Get-Date).ToString('HH:mm:ss')
    try {
        $raw = ssh -o ConnectTimeout=8 -i $key root@116.62.43.112 ("echo " + $b64 + " | base64 -d > /tmp/m.py && cd /opt/gta6 && ./venv/bin/python /tmp/m.py 2>/dev/null | tail -1")
        $health = (curl.exe -s -o NUL -w '%{http_code}' --max-time 8 'https://chuanpiao.ltd/gta6/health')
        $errs = ssh -o ConnectTimeout=8 -i $key root@116.62.43.112 "journalctl -u gta6 --since '-2 min' --no-pager | grep -c ' 500 \| 502 ' || true"
        $line = ($raw | Out-String).Trim()
        $obj = $null
        try { $obj = $line | ConvertFrom-Json } catch { }
        $alert = @()
        if ($health -ne '200') { $alert += 'health=' + $health }
        if ($obj) {
            $idle = 0
            if (-not $obj.slot -or -not $obj.slot.owner) {
                $need = @($obj.devices | Where-Object { $_.ver -ne $obj.latest -and $_.age -lt 120 })
                if ($need.Count -gt 0) { $idle = 1 }
            }
            if ($idle -eq 1) { $alert += '名额空闲但有需求设备' }
            if ($obj.slot -and $obj.slot.last_progress) {
                $stall = [int]([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() - $obj.slot.last_progress)
                if ($stall -gt 240) { $alert += ('占用中 ' + $stall + 's 无进度') }
            }
        }
        if ([int]$errs -gt 3) { $alert += ('2 分钟内 ' + $errs + ' 个 5xx') }
        $suffix = if ($alert.Count -gt 0) { '  ALERT: ' + ($alert -join '; ') } else { '  ok' }
        $outLine = $ts + $suffix + '  ' + $line
        Add-Content -Path $Log -Value $outLine -Encoding UTF8
        Write-Output $outLine
    } catch {
        Add-Content -Path $Log -Value ($ts + '  ALERT: 采集失败 ' + $_.Exception.Message) -Encoding UTF8
        Write-Output ($ts + '  ALERT: 采集失败')
    }
    if ($Rounds -gt 0 -and $i -ge $Rounds) { break }
    Start-Sleep -Seconds $IntervalSec
}
