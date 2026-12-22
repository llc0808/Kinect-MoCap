#!/usr/bin/env python3
"""用标注过的画面给两种骨架打分。用法：labels.py <标注.json> <labels_main 的输出.jsonl> [接着写进哪个 .md]
每张画面由两位 AI 标注员各自在彩色照片上点出关节。误差 = 骨架投到照片上以后离标注点多远，按人的距离换算成厘米。
half 为 test 的画面从没用来调过参数。"""
import json, math, sys
from statistics import median
L = json.load(open(sys.argv[1])); FX = 1081.37; got = {}
for l in open(sys.argv[2], encoding="utf-8"): d = json.loads(l); got[d["n"], d["kind"]] = d.get("p")
SEG = {"arm": ["shoulder", "elbow", "wrist", "tip"], "leg": ["hip", "knee", "ankle", "toe"]}
SIDES = (("a", "b", "arm"), ("c", "d", "leg")); JOINT = {"arm": [[4, 5, 6, 21], [8, 9, 10, 23]], "leg": [[12, 13, 14, 15], [16, 17, 18, 19]]}
def far(n): return next((got[n, k][20][2] for k in ("sdk", "ours") if got.get((n, k)) and got[n, k][20]), 2.5)
def cm(n, a, b): return math.dist(a[:2], b[:2]) / FX * far(n) * 100
def merge(n, A, B):
    """两份标注合成一份：先对好左右肢体再取平均；相差 12 厘米以上的点不用"""
    out = {}
    def pair(name, p, q):
        if p and q:
            d = cm(n, p, q); apart.append(d)
            if d < 12: out[name] = ((p[0] + q[0]) / 2, (p[1] + q[1]) / 2)
    for x, y, kind in SIDES:
        def cost(sw): return sum(min(40, cm(n, A[s + "_" + j], B[t + "_" + j])) for s, t in (((x, y), (y, x)) if sw else ((x, x), (y, y))) for j in SEG[kind] if s + "_" + j in A and t + "_" + j in B)
        sw = cost(True) < cost(False) - 5
        for s, t in (((x, y), (y, x)) if sw else ((x, x), (y, y))):
            for j in SEG[kind]: pair(s + "_" + j, A.get(s + "_" + j), B.get(t + "_" + j))
    for j in ("head", "neck"): pair(j, A.get(j), B.get(j))
    return out
apart = []; truth = [merge(n, *l["points"][:2]) for n, l in enumerate(L)]
def errors(kind, use):
    e = {}
    for n in use:
        p, t = got.get((n, kind)), truth[n]
        for name, j in (("head", 3), ("neck", 20)):
            if name in t: e.setdefault(name, []).append(cm(n, p[j], t[name]) if p and p[j] else None)
        for x, y, limb in SIDES:                          # 标注不分左右：两种对法里取总误差小的
            def err(i, s, k):
                g = t.get((x, y)[i] + "_" + SEG[limb][k])
                return None if not g else (cm(n, p[JOINT[limb][s][k]], g) if p and p[JOINT[limb][s][k]] else math.inf)
            def total(sw): return sum(min(40, 25 if v == math.inf else v) for i in (0, 1) for k in range(4) for v in [err(i, 1 - i if sw else i, k)] if v is not None)
            sw = total(True) < total(False)
            for i in (0, 1):
                for k in range(4):
                    v = err(i, 1 - i if sw else i, k)
                    if v is not None: e.setdefault(SEG[limb][k], []).append(None if v == math.inf else v)
    return e
def pct(v, q): v = sorted(v); return v[min(len(v) - 1, int(len(v) * q))]
def show(v): v = [x for x in v if x is not None]; return "%.1f / %.1f" % (median(v), pct(v, .9)) if v else "没有"
NAMES = [("head", "头"), ("neck", "颈根"), ("shoulder", "肩"), ("elbow", "肘"), ("wrist", "腕"), ("knee", "膝"), ("ankle", "踝")]; REST = [("tip", "指尖"), ("toe", "脚尖"), ("hip", "胯")]
allof, test = list(range(len(L))), [n for n, l in enumerate(L) if l["half"] == "test"]
a, b = errors("sdk", allof), errors("ours", allof); at, bt = errors("sdk", test), errors("ours", test)
def total(e): return [x for k, _ in NAMES for x in e.get(k, [])]
T = ["", "## 和标注过的画面比", "", "%d 张画面，每张由两位 AI 标注员各自在照片上点出关节。误差是骨架投到照片上以后离标注点多远（厘米），看不出前后方向的误差。" % len(L), "", "| 关节 | 微软 SDK 中位 / 90% 以内 | 我们的 中位 / 90% 以内 |", "|---|---|---|"]
T += ["| %s | %s | %s |" % (zh, show(a.get(k, [])), show(b.get(k, []))) for k, zh in NAMES]
T += ["| **以上合计** | **%s** | **%s** |" % (show(total(a)), show(total(b))), "| 合计，只算没用来调过参数的 %d 张 | %s | %s |" % (len(test), show(total(at)), show(total(bt)))]
T += ["| %s（不计入合计） | %s | %s |" % (zh, show(a.get(k, [])), show(b.get(k, []))) for k, zh in REST]
T += ["", "两位标注员自己也相差 %.1f 厘米（中位）。胯的标注点和骨架里“胯”的定义不同，两边都会偏大，所以不计入合计。" % median(apart)]
text = "\n".join(T); print(text)
if len(sys.argv) > 3: open(sys.argv[3], "a", encoding="utf-8").write(text + "\n")
