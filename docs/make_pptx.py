# -*- coding: utf-8 -*-
from pptx import Presentation
from pptx.util import Inches, Pt, Emu
from pptx.dml.color import RGBColor
from pptx.enum.text import PP_ALIGN, MSO_ANCHOR
from pptx.enum.shapes import MSO_SHAPE

BG   = RGBColor(0x0E, 0x11, 0x16)
BG2  = RGBColor(0x15, 0x1A, 0x21)
TXT  = RGBColor(0xE9, 0xED, 0xF2)
MUT  = RGBColor(0x9A, 0xA4, 0xB2)
ACC  = RGBColor(0xFF, 0x5C, 0x39)
LINE = RGBColor(0x2A, 0x32, 0x3D)

prs = Presentation()
prs.slide_width = Inches(13.333)
prs.slide_height = Inches(7.5)
BLANK = prs.slide_layouts[6]
W = prs.slide_width
H = prs.slide_height


def bg(slide):
    r = slide.shapes.add_shape(MSO_SHAPE.RECTANGLE, 0, 0, W, H)
    r.fill.solid(); r.fill.fore_color.rgb = BG
    r.line.fill.background()
    r.shadow.inherit = False


def text(slide, s, x, y, w, h, size=18, color=TXT, bold=False, align=PP_ALIGN.LEFT, spacing=1.25):
    tb = slide.shapes.add_textbox(Inches(x), Inches(y), Inches(w), Inches(h))
    tf = tb.text_frame
    tf.word_wrap = True
    tf.margin_left = 0; tf.margin_right = 0; tf.margin_top = 0; tf.margin_bottom = 0
    p = tf.paragraphs[0]
    p.alignment = align
    p.line_spacing = spacing
    run = p.add_run(); run.text = s
    run.font.size = Pt(size); run.font.bold = bold
    run.font.color.rgb = color
    run.font.name = 'Microsoft YaHei'
    return tb


def bullets(slide, items, x, y, w, size=16, gap=10, color=TXT):
    tb = slide.shapes.add_textbox(Inches(x), Inches(y), Inches(w), Inches(4.6))
    tf = tb.text_frame; tf.word_wrap = True
    tf.margin_left = 0; tf.margin_top = 0
    for i, it in enumerate(items):
        p = tf.paragraphs[0] if i == 0 else tf.add_paragraph()
        p.line_spacing = 1.35
        p.space_after = Pt(gap)
        r = p.add_run(); r.text = '·  ' + it
        r.font.size = Pt(size); r.font.color.rgb = color; r.font.name = 'Microsoft YaHei'
    return tb


def rule(slide, x, y, w):
    ln = slide.shapes.add_shape(MSO_SHAPE.RECTANGLE, Inches(x), Inches(y), Inches(w), Emu(9525))
    ln.fill.solid(); ln.fill.fore_color.rgb = LINE; ln.line.fill.background(); ln.shadow.inherit = False


def head(slide, kicker, title):
    bg(slide)
    text(slide, kicker, 0.8, 0.55, 8, 0.4, 12, ACC, True)
    text(slide, title, 0.8, 0.9, 11.5, 0.9, 32, TXT, True)
    rule(slide, 0.8, 1.85, 11.7)


def table(slide, rows, x, y, w, col_w, size=12):
    shp = slide.shapes.add_table(len(rows), len(rows[0]), Inches(x), Inches(y), Inches(w), Inches(0.4 * len(rows)))
    tbl = shp.table
    for ci, cw in enumerate(col_w):
        tbl.columns[ci].width = Inches(cw)
    for ri, row in enumerate(rows):
        for ci, val in enumerate(row):
            cell = tbl.cell(ri, ci)
            cell.text = str(val)
            cell.margin_left = Inches(0.08); cell.margin_right = Inches(0.06)
            cell.margin_top = Inches(0.04); cell.margin_bottom = Inches(0.04)
            cell.fill.solid()
            cell.fill.fore_color.rgb = BG2 if ri else RGBColor(0x1C, 0x23, 0x2C)
            for p in cell.text_frame.paragraphs:
                p.line_spacing = 1.1
                for r in p.runs:
                    r.font.size = Pt(size)
                    r.font.name = 'Microsoft YaHei'
                    r.font.bold = (ri == 0)
                    r.font.color.rgb = MUT if ri == 0 else TXT
    return tbl


# 1 封面
s = prs.slides.add_slide(BLANK)
bg(s)
text(s, '工程交付说明', 0.9, 1.6, 8, 0.5, 14, ACC, True)
text(s, 'GTA6Box 客户端与更新服务', 0.9, 2.05, 11.4, 1.2, 44, TXT, True)
text(s, '一键安装 · 激活绑定 · 增量更新 · 双环境部署 · 全链路可观测', 0.9, 3.35, 11, 0.6, 18, MUT)
rule(s, 0.9, 4.25, 11.5)
text(s, '版本 2026.12.06.0427   |   服务端 FastAPI + SQLite   |   客户端 .NET 8 单文件', 0.9, 4.55, 11, 0.5, 14, MUT)
text(s, '2026-12-06', 0.9, 5.05, 6, 0.5, 14, MUT)

# 2 项目概览
s = prs.slides.add_slide(BLANK)
head(s, '01  项目概览', '一句话：用户装一个 exe，剩下的都不用管')
bullets(s, [
    '目标用户：约 1000 名非技术用户，双击安装即可进入游戏',
    '交付形态：单文件安装器（自解压 + 自动安装）+ 托盘客户端 + 远程版本服务',
    '核心能力：激活码绑定设备、运行环境增量更新、断点续传、失败自动回滚',
    '运维能力：后台设备/版本/激活码/权限/事件管理，双环境隔离，全链路埋点',
    '验收基线：全新机器从双击到可启动 ≤ 60 秒，首装下载 24.2 MB',
], 0.8, 2.1, 11.6, 17, 14)

# 3 系统架构
s = prs.slides.add_slide(BLANK)
head(s, '02  系统架构', '三层结构，边界清晰')
box = [
    ('客户端（Windows）', '单文件 exe / WinForms 托盘\n版本指针 · 校验 · 回滚\n启动器 / 解压 / 日志 / 上报', 0.8),
    ('分发层（Caddy）', '/gta6/* 线上 8767\n/gta6-dev/* 调试 8768\n/gta6box/* 官网与教程', 4.75),
    ('服务端（FastAPI）', 'manifest · 文件分发 · 槽位队列\n激活码 · 设备 · RBAC · 审计\nSQLite（WAL）', 8.7),
]
for title, body, x in box:
    r = s.shapes.add_shape(MSO_SHAPE.ROUNDED_RECTANGLE, Inches(x), Inches(2.15), Inches(3.7), Inches(2.5))
    r.fill.solid(); r.fill.fore_color.rgb = BG2
    r.line.color.rgb = LINE; r.shadow.inherit = False
    r.adjustments[0] = 0.06
    tf = r.text_frame; tf.word_wrap = True
    tf.margin_left = Inches(0.25); tf.margin_top = Inches(0.22)
    p = tf.paragraphs[0]; p.line_spacing = 1.2
    run = p.add_run(); run.text = title
    run.font.size = Pt(17); run.font.bold = True; run.font.color.rgb = TXT; run.font.name = 'Microsoft YaHei'
    p2 = tf.add_paragraph(); p2.line_spacing = 1.35
    r2 = p2.add_run(); r2.text = body
    r2.font.size = Pt(13); r2.font.color.rgb = MUT; r2.font.name = 'Microsoft YaHei'
text(s, '存储：/opt/gta6（线上）  /opt/gta6-staging（调试，文件硬链接复用、禁止删除）', 0.8, 5.05, 11.6, 0.5, 14, MUT)
text(s, '数据：SQLite WAL，单写多读；单槽下载队列保证带宽可控', 0.8, 5.5, 11.6, 0.5, 14, MUT)

# 4 客户端流程
s = prs.slides.add_slide(BLANK)
head(s, '03  客户端关键流程', '从双击到进入游戏')
rows = [
    ['阶段', '动作', '保障机制'],
    ['安装', '自解压到 D:\\ 或用户选择目录，写启动项与快捷方式', '已安装检测、静默升级'],
    ['激活', '输入激活码，绑定硬件指纹', '一码一机，后台可解绑迁移'],
    ['拉取', '按 manifest 增量下载，sha256 校验后原子切换', '断点续传、.part 保留、失败回滚'],
    ['补全', 'DLSS/Streamline 组件后台补齐（可选 67.7 MB）', '不阻塞启动，缺失自动重试'],
    ['启动', '调用包内 play.ps1 → darner.exe play', '路径无关、参数来自用户配置'],
    ['运行', '托盘常驻，60 秒确认启动成功/失败上报', '日志截取、兼容性聚合'],
]
table(s, rows, 0.8, 2.1, 11.7, [1.3, 6.3, 4.1], 12)

# 5 更新引擎
s = prs.slides.add_slide(BLANK)
head(s, '04  更新引擎', '增量、可验证、可回退')
bullets(s, [
    '清单驱动：manifest 描述每个文件的 size / sha256 / optional',
    '三级复用：同版本目录 → 上一版本硬链接 → 全量下载，尽量不重复传输',
    '原子切换：文件先落 .part，校验通过才 move 并切 current.txt',
    '失败回滚：写入 .pending + bootfail 计数，达到阈值自动切回上一版本',
    '体积优化：必需 24.2 MB + 可选 67.7 MB；剔除重复 darner.exe（-19.9 MB）',
    '版本号规范：客户端与运行环境强制同号，均为构建时间戳（分钟精度）',
], 0.8, 2.1, 11.6, 16, 12)

# 6 服务端能力
s = prs.slides.add_slide(BLANK)
head(s, '05  服务端能力', '接口、权限与审计')
rows = [
    ['模块', '内容'],
    ['版本与分发', 'manifest 生成、文件 Range 分发、槽位队列、灰度/全员发布'],
    ['设备与激活', '注册/激活、硬件指纹、解绑、停用、删除、诊断包'],
    ['账号与权限', '超级管理员 / 管理员 / 维护员，会话 token + PBKDF2 存储'],
    ['可观测', '上报事件流、失败原因聚合、显卡兼容性表、卸载统计'],
    ['内容', '官网 / 教程 / 后台三套页面，路径互相隔离'],
]
table(s, rows, 0.8, 2.1, 11.7, [2.1, 9.6], 13)

# 7 安全设计
s = prs.slides.add_slide(BLANK)
head(s, '06  安全与合规', '最小暴露面')
bullets(s, [
    '文件分发需设备鉴权（X-Device-Id + X-Device-Token），防止链接外泄',
    '写接口需 X-Admin-Token，无 token 直接 401；读接口开放但无敏感数据',
    '后台独立路径 + 角色分级，维护员只能看，管理员可发布，超管可清库',
    '密码 PBKDF2-SHA256（20 万次）存储，会话带有效期，前端 401 自动回登录页',
    '调试环境只读保护：禁止 prune 删除共享版本文件',
    '合规待办：GPL-3.0 组件随包附 LICENSE 与源码获取方式；代码签名待办',
], 0.8, 2.1, 11.6, 15, 11)

# 8 部署与运维
s = prs.slides.add_slide(BLANK)
head(s, '07  部署与双环境', '先调试，后线上')
rows = [
    ['项', '线上', '调试'],
    ['服务', 'systemd gta6', 'systemd gta6-staging'],
    ['端口', '8767', '8768'],
    ['入口', 'https://chuanpiao.ltd/gta6/*', 'https://chuanpiao.ltd/gta6-dev/*'],
    ['数据', '独立 SQLite', '独立 SQLite'],
    ['文件', '独立目录', '硬链接复用 + 只读保护'],
    ['部署脚本', 'tools/deploy-server.ps1', 'tools/deploy-staging.ps1'],
]
table(s, rows, 0.8, 2.1, 11.7, [2.0, 5.2, 4.5], 13)

# 9 验收结果
s = prs.slides.add_slide(BLANK)
head(s, '08  验收结果', '34 项检查，全部通过')
rows = [
    ['类别', '检查项', '结果'],
    ['服务端 / 教程', '健康检查、manifest 一致性、鉴权、RBAC、只读保护、官网与教程页面', '21 / 21'],
    ['客户端', '激活、增量拉取、耗时、版本指针、包内文件、脚本路径无关、卸载上报', '13 / 13'],
    ['性能', '全新目录首装耗时', '60 秒 / 24.2 MB'],
    ['一致性', '客户端版本 = 运行环境版本', '2026.12.06.0427'],
]
table(s, rows, 0.8, 2.1, 11.7, [2.3, 7.6, 1.8], 13)
text(s, '验证脚本：tools/verify-all.ps1、tools/verify-client.ps1（可重复执行，输出 PASS/FAIL 与 JSON 结果）', 0.8, 5.6, 11.7, 0.6, 13, MUT)

# 10 风险与路线
s = prs.slides.add_slide(BLANK)
head(s, '09  风险与下一步', '按影响排序')
rows = [
    ['优先级', '事项', '说明'],
    ['高', '真实硬件矩阵验证', '当前只在一台 NVIDIA 显卡跑通启动；AMD/Intel/旧驱动待覆盖'],
    ['高', '代码签名', '未签名会触发 SmartScreen，影响转化与信任'],
    ['中', 'GPL 合规材料', '随包附 LICENSE 与源码地址，避免分发争议'],
    ['中', '压测与灰度', '1000 人并发下载的槽位与带宽表现待压测'],
    ['低', '官方安装包同步', '网盘/官网需保持与线上同版本，避免多下 63 MB'],
]
table(s, rows, 0.8, 2.1, 11.7, [1.2, 3.6, 6.9], 12)

# 11 结束
s = prs.slides.add_slide(BLANK)
bg(s)
text(s, '交付物', 0.9, 1.5, 6, 0.5, 14, ACC, True)
text(s, '代码 · 服务 · 文档 · 验收脚本', 0.9, 1.95, 11, 1.0, 36, TXT, True)
rule(s, 0.9, 3.05, 11.5)
bullets(s, [
    '客户端：src/（.NET 8，单文件发布，版本时间戳）',
    '服务端：server/（FastAPI + SQLite，systemd 双环境）',
    '官网与教程：site/（/gta6box/ 与 /gta6box/guide）',
    '工具链：tools/（部署、上传、备份、验收脚本）',
], 0.9, 3.35, 11.5, 15, 12)

prs.save(r'D:\Apps\GTA6Box\docs\GTA6Box-工程说明.pptx')
print('pptx saved')
