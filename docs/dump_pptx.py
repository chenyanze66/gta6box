from pptx import Presentation
p = Presentation(r'D:\Apps\GTA6Box\docs\GTA6Box-工程说明.pptx')
for i, s in enumerate(p.slides, 1):
    texts = []
    for sh in s.shapes:
        if sh.has_text_frame and sh.text_frame.text.strip():
            texts.append(sh.text_frame.text.strip().replace('\n', ' | '))
        if sh.has_table:
            rows = len(sh.table.rows)
            texts.append('[table %d rows]' % rows)
    joined = ' ;; '.join(texts)
    print(i, '::', joined[:220])