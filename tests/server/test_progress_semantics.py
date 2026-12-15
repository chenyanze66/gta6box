# -*- coding: utf-8 -*-
"""服务端 store.progress 语义回归（临时库，不碰真实数据）。用法: python tests/server/test_progress_semantics.py"""
import os
import sys
import tempfile
import time

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
tmp = tempfile.mkdtemp(prefix='gta6-store-test-')
os.environ['GTA6_DATA_DIR'] = os.path.join(tmp, 'data')
os.environ['GTA6_FILES_DIR'] = os.path.join(tmp, 'files')
sys.path.insert(0, os.path.join(REPO, 'server'))
import store  # noqa: E402

store.init()
with store.db() as c:
    c.execute('UPDATE slot SET owner=?, lease=?, acquired_at=?, expires_at=?, last_progress=?, bytes_done=?, bytes_total=? WHERE id=1',
              ('dev1', 'L1', 100.0, 1100.0, 100.0, 10, 100))

def slot():
    with store.db() as c:
        return dict(c.execute('SELECT * FROM slot WHERE id=1').fetchone())

ok = True
def check(cond, name, detail=''):
    global ok
    print(('PASS ' if cond else 'FAIL ') + name + (' ' + str(detail) if detail else ''))
    ok = ok and cond

# 1) 无增长探活：不得刷新 last_progress / expires_at / bytes
r = store.progress('dev1', 'L1', 10, 100); s = slot()
check(r.get('ok') is True and r.get('revoked') is not True
      and s['last_progress'] == 100.0 and s['expires_at'] == 1100.0 and s['bytes_done'] == 10,
      'no-growth probe does not refresh last_progress/expires_at/bytes', (r, s['last_progress'], s['bytes_done']))
# 2) 有增长：刷新
before = time.time(); r = store.progress('dev1', 'L1', 20, 100); s = slot()
check(r.get('ok') is True and s['last_progress'] >= before and s['expires_at'] >= before + 599 and s['bytes_done'] == 20,
      'growth refreshes last_progress/expires_at/bytes', (r, s['last_progress'], s['bytes_done']))
# 3) 旧客户端 0/1 阶段上报（done 更小）：不回退 bytes、不刷新 last_progress
lp = s['last_progress']; time.sleep(0.01); r = store.progress('dev1', 'L1', 0, 1); s = slot()
check(r.get('ok') is True and s['last_progress'] == lp and s['bytes_done'] == 20 and s['bytes_total'] == 100,
      'legacy 0/1 report does not regress bytes nor refresh last_progress', (r, s['last_progress'], s['bytes_done'], s['bytes_total']))
# 4) 租约不符 → revoked
r = store.progress('dev1', 'NOT-MINE', 30, 100)
check(r.get('revoked') is True, 'wrong lease -> revoked', r)
# 5) preempt 清掉租约后旧持有者看到 revoked
with store.db() as c:
    c.execute('UPDATE slot SET owner=NULL, lease=NULL, expires_at=NULL WHERE id=1')
r = store.progress('dev1', 'L1', 30, 100)
check(r.get('revoked') is True, 'after preempt -> revoked', r)
# 6) api_claim 的 granted 响应带 lease_probe（纯源码/行为快速核对，不启动服务）
app_src = open(os.path.join(REPO, 'server', 'app.py'), encoding='utf-8').read()
claim_fn = app_src[app_src.find('def api_claim'):]
check('lease_probe' in claim_fn[:claim_fn.find('def ', 1) if claim_fn.find('def ', 1) > 0 else len(claim_fn)], 'api_claim sets lease_probe capability', '')

print('SERVER PROGRESS TEST: ' + ('PASS' if ok else 'FAIL'))
sys.exit(0 if ok else 1)