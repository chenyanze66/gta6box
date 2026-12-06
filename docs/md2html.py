# -*- coding: utf-8 -*-
import re, html, pathlib

src = pathlib.Path(r'D:\Apps\GTA6Box\docs\GTA6Box-工程文档.md').read_text(encoding='utf-8')
lines = src.split('\n')
out = []
in_code = False
code_buf = []
list_open = [False]

def close_list():
    if list_open[0]:
        out.append('</ul>')
        list_open[0] = False

def inline(s):
    s = html.escape(s, quote=False)
    s = re.sub(r'`([^`]+)`', r'<code>\1</code>', s)
    s = re.sub(r'\*\*([^*]+)\*\*', r'<strong>\1</strong>', s)
    return s

i = 0
while i < len(lines):
    ln = lines[i]
    if ln.startswith('```'):
        if not in_code:
            in_code = True; code_buf = []
        else:
            in_code = False
            out.append('<pre><code>' + html.escape('\n'.join(code_buf)) + '</code></pre>')
        i += 1; continue
    if in_code:
        code_buf.append(ln); i += 1; continue
    if re.match(r'^\|', ln) and i + 1 < len(lines) and re.match(r'^\|[\s\-:|]+\|', lines[i+1]):
        close_list()
        header = [c.strip() for c in ln.strip().strip('|').split('|')]
        rows = []
        i += 2
        while i < len(lines) and lines[i].startswith('|'):
            rows.append([c.strip() for c in lines[i].strip().strip('|').split('|')])
            i += 1
        out.append('<table><thead><tr>' + ''.join('<th>' + inline(h) + '</th>' for h in header) + '</tr></thead><tbody>')
        for r in rows:
            out.append('<tr>' + ''.join('<td>' + inline(c) + '</td>' for c in r) + '</tr>')
        out.append('</tbody></table>')
        continue
    if ln.startswith('#'):
        close_list()
        m = re.match(r'^(#{1,4})\s+(.*)$', ln)
        if m:
            lvl = len(m.group(1))
            out.append('<h%d>%s</h%d>' % (lvl, inline(m.group(2)), lvl))
        i += 1; continue
    if ln.startswith('- '):
        if not list_open[0]:
            out.append('<ul>'); list_open[0] = True
        out.append('<li>' + inline(ln[2:]) + '</li>')
        i += 1; continue
    if ln.strip() == '---':
        close_list(); out.append('<hr>'); i += 1; continue
    if not ln.strip():
        close_list(); i += 1; continue
    if re.match(r'^\d+\.\s', ln):
        close_list()
        items = []
        while i < len(lines) and re.match(r'^\d+\.\s', lines[i]):
            items.append(re.sub(r'^\d+\.\s', '', lines[i]))
            i += 1
        out.append('<ol>' + ''.join('<li>' + inline(x) + '</li>' for x in items) + '</ol>')
        continue
    close_list()
    out.append('<p>' + inline(ln) + '</p>')
    i += 1

close_list()

css = '''
* { box-sizing: border-box; }
body { margin: 0; background: #fff; color: #1b1f24; font: 15px/1.75 "Noto Sans SC", "Microsoft YaHei", sans-serif; }
.page { max-width: 860px; margin: 0 auto; padding: 48px 40px 80px; }
h1 { font-size: 30px; margin: 0 0 8px; }
h2 { font-size: 21px; margin: 40px 0 12px; padding-top: 14px; border-top: 1px solid #e8ebef; }
h3 { font-size: 17px; margin: 26px 0 8px; }
code { font-family: Consolas, monospace; font-size: 13px; background: #f3f5f8; padding: 1px 5px; border-radius: 4px; }
pre { background: #0f1216; color: #d7dee8; padding: 16px 18px; border-radius: 8px; overflow: auto; font-size: 13px; line-height: 1.6; }
pre code { background: none; padding: 0; color: inherit; }
table { width: 100%; border-collapse: collapse; margin: 16px 0 8px; font-size: 14px; }
th, td { text-align: left; padding: 9px 12px; border-bottom: 1px solid #e8ebef; vertical-align: top; }
th { background: #f7f9fb; font-weight: 600; color: #46505c; }
hr { border: 0; border-top: 1px solid #e8ebef; margin: 34px 0; }
ul, ol { padding-left: 22px; }
li { margin: 4px 0; }
@page { size: A4; margin: 16mm 14mm; }
h2, h3 { break-after: avoid; }
table, pre { break-inside: avoid; }
'''

doc = ('<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>GTA6Box 工程说明</title>'
       '<style>' + css + '</style></head><body><div class="page">' + '\n'.join(out) + '</div></body></html>')
pathlib.Path(r'D:\Apps\GTA6Box\docs\GTA6Box-工程文档.html').write_text(doc, encoding='utf-8')
print('html saved', len(doc))