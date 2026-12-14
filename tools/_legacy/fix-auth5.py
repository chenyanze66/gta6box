
import re
p = r"D:\Apps\GTA6Box\server\app.py"
lines = open(p, encoding="utf-8").read().split("\n")

def sig_end(start):
    depth = 0; started = False
    for k in range(start, min(start + 25, len(lines))):
        for ch in lines[k]:
            if ch == "(":
                depth += 1; started = True
            elif ch == ")":
                depth -= 1
        if started and depth == 0:
            return k
    return start

fixed = 0
i = 0
while i < len(lines):
    if lines[i].lstrip().startswith("def "):
        end = sig_end(i)
        sig = "\n".join(lines[i:end+1])
        # 找函数体（到下一个 def/@app）
        j = end + 1
        body = []
        while j < len(lines) and not lines[j].lstrip().startswith("def ") and not lines[j].lstrip().startswith("@app"):
            body.append(lines[j]); j += 1
        bodytext = "\n".join(body)
        if "x_session" in bodytext and "x_session" not in sig:
            ln = lines[end]
            idx = ln.rfind(")")
            if idx >= 0:
                lines[end] = ln[:idx] + ", x_session: str | None = Header(default=None)" + ln[idx:]
                fixed += 1
    i += 1

open(p, "w", encoding="utf-8").write("\n".join(lines))
print("signatures fixed:", fixed)
