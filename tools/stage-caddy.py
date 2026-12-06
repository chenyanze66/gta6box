import re, shutil, io
p = '/opt/memory-sync/memory-sync-2g/Caddyfile'
shutil.copy(p, p + '.bak-gta6dev')
s = open(p, encoding='utf-8').read()
if '/gta6-dev/' in s:
    print('already present')
else:
    anchor = '    # 后台控制台（独立路径，和前台/接口分开）'
    block = '''    # 调试环境（systemd gta6-staging -> 8768），不影响 /gta6/*
    handle_path /gta6-dev/* {
        request_body {
            max_size 2147483648
        }
        reverse_proxy 172.18.0.1:8768
    }

'''
    assert anchor in s, 'anchor not found'
    s = s.replace(anchor, block + anchor, 1)
    open(p, 'w', encoding='utf-8').write(s)
    print('inserted')