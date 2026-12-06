
import re
p = r"D:\Apps\GTA6Box\server\app.py"
lines = open(p, encoding="utf-8").read().split("\n")

def is_def(ln):
    s = ln.lstrip()
    return s.startswith("def ") or s.startswith("async def ")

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

fixed = []
i = 0
while i < len(lines):
    if is_def(lines[i]):
        end = sig_end(i)
        sig = "\n".join(lines[i:end+1])
        j = end + 1
        body = []
        while j < len(lines) and not is_def(lines[j]) and not lines[j].lstrip().startswith("@app"):
            body.append(lines[j]); j += 1
        if "x_session" in "\n".join(body) and "x_session" not in sig:
            ln = lines[end]
            idx = ln.rfind(")")
            if idx >= 0:
                lines[end] = ln[:idx] + ", x_session: str | None = Header(default=None)" + ln[idx:]
                fixed.append(lines[i].strip()[:60])
    i += 1

open(p, "w", encoding="utf-8").write("\n".join(lines))
print("fixed:", len(fixed))
for f in fixed: print("  ", f)
