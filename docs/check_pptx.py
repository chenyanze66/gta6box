from pptx import Presentation
p = Presentation(r'D:\Apps\GTA6Box\docs\GTA6Box-工程说明.pptx')
print('幻灯片数:', len(p.slides))
for i, s in enumerate(p.slides, 1):
    txt = []
    for sh in s.shapes:
        if sh.has_text_frame and sh.text_frame.text.strip():
            txt.append(sh.text_frame.text.strip().split('\n')[0][:40])
    print(i, '|', ' / '.join(txt[:3]))
