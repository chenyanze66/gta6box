
import re
p = r"D:\Apps\GTA6Box\server\app.py"
text = open(p, encoding="utf-8").read()
lines = text.split("\n")

FRAG = ", x_session: str | None = Header(default=None)"

# 1) 清掉误插到非 def 行里的片段
fixed = 0
for i, ln in enumerate(lines):
    if FRAG in ln and not ln.lstrip().startswith("def "):
        if "def " not in ln:
            lines[i] = ln.replace(FRAG, "")
            fixed += 1
print("cleaned", fixed, "bogus insertions")

# 2) 找出所有 require_admin(..., x_session, ...) 调用，给所在函数补参数
def find_sig_end(start):
    depth = 0
    started = False
    for k in range(start, min(start + 20, len(lines))):
        for ch in lines[k]:
            if ch == "(":
                depth += 1
                started = True
            elif ch == ")":
                depth -= 1
        if started and depth == 0:
            return k
    return start

fixed2 = 0
i = 0
while i < len(lines):
    if "require_admin(x_admin_token, x_session" in lines[i]:
        j = i
        while j >= 0 and not lines[j].lstrip().startswith("def "):
            j -= 1
        if j >= 0:
            end = find_sig_end(j)
            sig = "\n".join(lines[j:end+1])
            if "x_session" not in sig:
                ln = lines[end]
                idx = ln.rfind(")")
                if idx >= 0:
                    lines[end] = ln[:idx] + ", x_session: str | None = Header(default=None)" + ln[idx:]
                    fixed2 += 1
    i += 1
print("sig fixed", fixed2)

open(p, "w", encoding="utf-8").write("\n".join(lines))
