# 用 python 自己的 json 读骨架文件，和 C# 回放读出来的逐个比较（按 float32 的二进制）
import json, struct, sys
def nan(h): return 'nan' if (int.from_bytes(bytes.fromhex(h), 'little') & 0x7fffffff) > 0x7f800000 else h
def bits(v): return nan(struct.pack('<f', float('nan') if v is None else float(v)).hex())
def mine(h): return nan(struct.pack('<I', int(h, 16)).hex())
src, ours, mac = sys.argv[1], sys.argv[2], len(sys.argv) > 3
lines = [json.loads(l) for l in open(src, encoding='utf-8') if l.endswith('\n')]
if not mac: byticks = {}
for l in lines:
    if not mac: byticks.setdefault(l['depthTicks'], l)
rows = []
if mac:
    import csv
    dep = list(csv.reader(open(sys.argv[3])))[1:]
bad = checked = frames = 0
cur = None
def expect_for(ticks, idx):
    if not mac: return byticks.get(ticks)
    t = float(dep[idx][3]); best = None
    for l in lines:
        if abs(l['t'] - t) < 1:
            lt = l['depthTicks'] if l['depthTicks'] is not None else l['colorTicks']
            g = abs((lt - ticks + 2**31) % 2**32 - 2**31)
            if best is None or g < best[0]: best = (g, l)
    return best[1] if best and best[0] <= 400 else None
out = [l.split() for l in open(ours)]
k = 0
while k < len(out):
    f = out[k]; assert f[0] == 'F'; i, ticks, floor, n = int(f[1]), int(f[2]), f[3], int(f[4]); k += 1; frames += 1
    e = expect_for(ticks, i)
    people = [] if e is None else [b for b in e['bodies'] if b.get('role') != 'shared']
    if len(people) != n: bad += 1; print('人数不同', i, len(people), n)
    if e is not None:
        fl = e['floor']; want = '-' if fl is None or all(v == 0 for v in fl) else ','.join(bits(v) for v in fl)
        got = '-' if floor == '-' else ','.join(mine(h) for h in floor.split(','))
        if want != got: bad += 1; print('地面不同', i)
    for b in people:
        h = out[k]; k += 1
        tid = int(b['trackingId']) % 2**64
        exp = [str(tid), str(b['bodyIndex']), str(b['handLeft']), str(1 if b['handLeftConfidence'] >= 0.5 else 0), str(b['handRight']), str(1 if b['handRightConfidence'] >= 0.5 else 0), bits(b['lean'][0]), bits(b['lean'][1]), str(b['clippedEdges'])]
        got = h[1:7] + [mine(h[7]), mine(h[8]), h[9]]
        if exp != got: bad += 1; print('人不同', i, exp, got)
        for j in b['joints']:
            r = out[k]; k += 1; checked += 1
            p = j['p']; flat = any(v is None for v in p)
            ex = [str(j['j']), str(0 if flat else j['s'])] + [bits(v) for v in (([None] * 3) if flat else p) + j['q']]
            gt = r[1:3] + [mine(x) for x in r[3:]]
            if ex != gt: bad += 1; print('关节不同', i, ex, gt) if bad < 10 else None
print(f'python 核对 {frames} 帧、{checked} 个关节：{"全部相同" if bad == 0 else str(bad) + " 处不同"}')
sys.exit(0 if bad == 0 and checked > 0 else 1)
