# 暂停回放：程序每 0.25 秒只发一次帧号（姿势不变）→ 人必须一直在
import sys,json,io,contextlib,gzip
import os; sys.path.insert(0,os.path.dirname(os.path.abspath(__file__))); sys.dont_write_bytecode=True
import td
with contextlib.redirect_stdout(io.StringIO()): exec(open(td.SCRIPT,encoding='utf-8').read())
c=td.op('/project1/avatars'); osc=c.op('osc'); tick=c.op('every_frame').module; m=c.op('figures').par.callbacks.eval().module
rows=[json.loads(l) for l in gzip.open(os.path.join(td.HERE,'osc.jsonl.gz'),'rt')][40:80]
def frame(r,k=4):
    osc._ch=[td.Channel(k2[1:],[v]) for k2,v in r.items()]
    for _ in range(k): td.absTime.seconds+=1/60; tick.onFrameStart()
def snap(): return {ch.name:list(ch.vals) for ch in c.op('figures').chans()}
for r in rows: frame(r)
r=dict(rows[-1])
def bump(): r['/frame']=r['/frame']+1; frame(r,15)
for _ in range(4): bump()
a=snap(); lo=9; move=turn=0
for k in range(40):
    bump(); lo=min(lo,*[f.size for f in m.figures]); b=snap()
    for n in a:
        for x,y in zip(a[n],b[n]):
            d=abs(x-y)
            if n[-2:] in('rx','rz'): turn=max(turn,min(d%360,360-d%360))
            else: move=max(move,d)
print('暂停 10 秒：人的大小最小 %.2f 倍，零件最多移动 %.6f 米，最多转 %.4f 度'%(lo,move,turn),'状态',c.par.Status.eval())
assert lo>0.999 and move<1e-6 and turn<1e-3
