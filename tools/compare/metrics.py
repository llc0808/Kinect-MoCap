#!/usr/bin/env python3
"""比较两种骨架。用法：metrics.py <录制文件夹> <输出文件夹>
没有动作捕捉设备就没有真值，所以这里只算能客观判断的东西：骨头长短变不变、站着不动时抖不抖、
关节在不在身体轮廓里、有没有浮在身体表面前面、有没有乱跳和左右互换。轮廓用的是微软自己的人体分割。"""
import csv, json, math, os, struct, sys, zlib, glob
from statistics import median
R, O = sys.argv[1], sys.argv[2]
NAMES = ["骨盆","脊柱中","颈","头","左肩","左肘","左腕","左手","右肩","右肘","右腕","右手","左胯","左膝","左踝","左脚","右胯","右膝","右踝","右脚","脊柱上","左指尖","左拇指","右指尖","右拇指"]
BONES = {"上臂":[(4,5),(8,9)],"前臂":[(5,6),(9,10)],"大腿":[(12,13),(16,17)],"小腿":[(13,14),(17,18)],"肩宽":[(4,8)],"胯宽":[(12,16)],"脊柱":[(0,20)]}
W, H = 512, 424
def pct(v, q): v = sorted(v); return v[min(len(v) - 1, int(q * len(v)))] if v else float("nan")
def dist(a, b): return math.dist(a, b)
def load(path):
    out = {}
    for l in open(path, encoding="utf-8"):
        try: d = json.loads(l)
        except ValueError: continue
        if d.get("depthTicks") is None: continue
        bs = []
        for b in d["bodies"]:
            j = sorted(b["joints"], key=lambda x: x["j"])
            if len(j) == 25 and all(None not in x["p"] for x in j): bs.append((str(b["trackingId"]), [x["p"] for x in j], [x["s"] for x in j]))
        out[d["depthTicks"]] = bs
    return out
ours, seg = {}, {}
for p in sorted(glob.glob(os.path.join(O, "ours_*.jsonl"))):
    part = load(p); ours.update(part); seg.update(dict.fromkeys(part, p))
sdk = load(os.path.join(R, "sdk_bodies.jsonl"))
rows = list(csv.DictReader(open(os.path.join(R, "depth_index.csv"))))
when = {int(r["device_ticks"]): float(r["host_seconds"]) for r in rows}; at = {int(r["device_ticks"]): i for i, r in enumerate(rows)}
idx = {int(r["depth_ticks"]): (int(r["offset"]), int(r["bytes"])) for r in csv.DictReader(open(os.path.join(R, "bodyindex_index.csv")))}
ticks = sorted(t for t in ours if t in sdk and t in when)
if len(ticks) < 30: sys.exit("能对上的帧太少（%d），无法比较" % len(ticks))
# 深度镜头：优先用微软导出的每像素视线
rays = None; p = os.path.join(R, "sdk_rays.f32")
if os.path.exists(p): raw = open(p, "rb").read(); rays = struct.unpack("<%df" % (len(raw) // 4), raw)
cal = {}
for p in (os.path.join(R, "sdk_calibration.json"), os.path.join(R, "session.json")):
    if not cal and os.path.exists(p):
        d = json.load(open(p, encoding="utf-8")); cal = d.get("depth", {}) if "fx" in d.get("depth", {}) else d.get("calibration", {}).get("ir", {})
fx, fy, cx, cy = cal.get("fx") or 365.5, cal.get("fy") or 365.5, cal.get("cx") or 256.0, cal.get("cy") or 206.0
def pixel(p):
    x, y = p[0] / p[2], -p[1] / p[2]; u, v = x * fx + cx, y * fy + cy
    if rays:
        for _ in range(2):
            i, j = min(max(int(u + .5), 0), W - 1), min(max(int(v + .5), 0), H - 1); k = (j * W + i) * 2; rx, ry = rays[k], -rays[k + 1]
            if not (math.isfinite(rx) and math.isfinite(ry)): break
            u, v = i + (x - rx) * fx, j + (y - ry) * fy
    return u, v
fd, fz = open(os.path.join(R, "depth.u16"), "rb"), open(os.path.join(R, "bodyindex.z"), "rb")
class Score:
    def __init__(s): s.people = s.two = s.tracked = s.outside = s.checked = s.front = s.jump = s.flip = 0; s.len = {}; s.shake = []; s.prev = {}; s.moves = 0
def feed(s, t, bodies, depth, index, still, known):
    s.people += len(bodies); s.two += len(bodies) >= 2
    for bid, p, st in bodies:
        s.tracked += sum(x == 2 for x in st[:21])
        for name, pairs in BONES.items():
            for a, b in pairs:
                if st[a] == 2 and st[b] == 2: s.len.setdefault((bid, name, a), []).append(dist(p[a], p[b]))
        # 轮廓来自微软的分割：微软没认出这个人时，轮廓里没有他，这一项不算
        outlined = any(dist(q[20], p[20]) < .45 for q in known)
        for j in range(21):
            if not outlined or st[j] != 2 or p[j][2] < .4: continue
            u, v = pixel(p[j]); i, k = int(u + .5), int(v + .5)
            if not (3 <= i < W - 3 and 3 <= k < H - 3): continue
            s.checked += 1; near = [(k + dy) * W + i + dx for dy in (-2, 0, 2) for dx in (-2, 0, 2)]; mine = [q for q in near if index[q] != 255]
            if not mine: s.outside += 1; continue
            q = k * W + i; z = struct.unpack_from("<H", depth, q * 2)[0] / 1000
            if index[q] != 255 and z > 0 and p[j][2] < z - .015: s.front += 1
        h = s.prev.get(bid, [])
        if h and when[t] - h[-1][0] > .1: h = []
        if h:
            q = h[-1][1]; move = [p[0][c] - q[0][c] for c in range(3)]
            for j in range(1, 21):
                if st[j] == 2 and h[-1][2][j] == 2: s.moves += 1; s.jump += dist([p[j][c] - move[c] for c in range(3)], q[j]) > .30
            a, b = [p[8][c] - p[4][c] for c in range(3)], [q[8][c] - q[4][c] for c in range(3)]
            if sum(x * y for x, y in zip(a, b)) < -.3 * math.hypot(*a) * math.hypot(*b): s.flip += 1
        if len(h) >= 2 and still:
            for j in range(21):
                if st[j] == 2 and h[-1][2][j] == 2 and h[-2][2][j] == 2: s.shake.append(math.hypot(*[(p[j][c] - 2 * h[-1][1][j][c] + h[-2][1][j][c]) / 2 for c in range(3)]) * 1000)
        s.prev[bid] = (h + [(when[t], p, st)])[-2:]
A, B, gap, frames = Score(), Score(), [[] for _ in range(25)], 0
t0 = when[ticks[0]]; guided = when[ticks[-1]] - t0 > 80
for t in ticks:
    if t not in idx: continue
    fd.seek(at[t] * W * H * 2); depth = fd.read(W * H * 2); o, n = idx[t]; fz.seek(o); index = zlib.decompress(fz.read(n), -15)
    if len(depth) < W * H * 2 or len(index) != W * H: continue
    frames += 1; still = 7 < when[t] < 13.5 if guided else True
    # 我们的骨架是分几段算的，每段人物编号重新开始。微软的也按同样的段切开，否则它的骨长波动要按整段录制算，会吃亏
    known = [p for _, p, _ in sdk[t]]
    feed(A, t, [(seg[t] + b, p, st) for b, p, st in sdk[t]], depth, index, still, known); feed(B, t, ours[t], depth, index, still, known)
    for _, p, st in sdk[t]:
        if ours[t]:
            _, q, su = min(ours[t], key=lambda b: dist(b[1][20], p[20]) + dist(b[1][0], p[0]))
            if dist(q[20], p[20]) < .35:
                for j in range(25):
                    if st[j] == 2 and su[j] == 2: gap[j].append(dist(p[j], q[j]) * 100)
def wobble(s):
    v = [(sum((x - sum(l) / len(l)) ** 2 for x in l) / len(l)) ** .5 / median(l) * 100 for l in s.len.values() if len(l) > 30]
    return median(v) if v else float("nan")
def line(name, f, better, d=1): a, b = f(A), f(B); return "| %s | %.*f | %.*f | %s |" % (name, d, a, d, b, better)
T = ["# 两种骨架的对比", "", "录制：%s，两边都有结果的画面 %d 帧，%.0f 秒。" % (os.path.basename(os.path.normpath(R)), frames, when[ticks[-1]] - t0), "", "| 项目 | 微软 SDK | 我们的 | 说明 |", "|---|---|---|---|",
     line("平均每帧认出几人", lambda s: s.people / frames, "看实际有几人", 2), line("每人“确定看到”的关节（共 21 个）", lambda s: s.tracked / max(1, s.people), "越多越好"),
     line("骨头长度的波动 %", wobble, "越小越好，真人骨头不变长"), line("站着不动时的抖动 毫米（中位）" if guided else "整段的抖动 毫米（中位）", lambda s: pct(s.shake, .5), "越小越好", 2), line("抖动最厉害的 5% 毫米", lambda s: pct(s.shake, .95), "越小越好", 2),
     line("关节跑出身体轮廓 %", lambda s: 100 * s.outside / max(1, s.checked), "越小越好", 2), line("关节浮在身体表面前面 %", lambda s: 100 * s.front / max(1, s.checked), "越小越好，关节应在身体里", 2),
     line("突然乱跳（每万次）", lambda s: 1e4 * s.jump / max(1, s.moves), "越小越好", 2), line("左右突然互换（次）", lambda s: float(s.flip), "越小越好", 0), "",
     "两种骨架彼此相差（厘米，中位）：" + "、".join("%s %.1f" % (NAMES[j], median(g)) for j, g in enumerate(gap) if len(g) > 30), "", "没有动作捕捉设备就没有绝对真值；上面这些项目说明的是稳定和合理，不等于每个关节的绝对误差。"]
text = "\n".join(T); print(text); open(os.path.join(O, "对比结果.md"), "w", encoding="utf-8").write(text + "\n")
