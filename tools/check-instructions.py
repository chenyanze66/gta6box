import store, sqlite3, time
c = sqlite3.connect(store.DB_PATH)
c.row_factory = sqlite3.Row
rows = c.execute('SELECT id, device, kind, created_at, done_at FROM instructions ORDER BY id DESC LIMIT 15').fetchall()
now = time.time()
for r in rows:
    age = int(now - r['created_at'])
    done = '已处理' if r['done_at'] else '未处理'
    print(r['id'], r['device'], r['kind'], str(age) + 's前', done)
print('--- 该设备最近上报')
d = c.execute("SELECT id, client_ver, payload_ver, last_seen, diag_at FROM devices WHERE id='dev_c14904d689'").fetchone()
if d:
    print('last_seen', int(now - d['last_seen']), '秒前  diag_at', d['diag_at'], '  payload', d['payload_ver'])