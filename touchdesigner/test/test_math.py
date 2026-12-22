"""用一段 OSC 数据（osc.jsonl.gz，程序自带的虚拟舞者，三个人都在，每秒 15 帧）检查 figures 的计算：按官方文档的公式（先缩放、再 Rz*Ry*Rx、再平移）还原圆柱两端，和关节位置比。"""
import sys, json, math, re, time, gzip
import os; sys.path.insert(0,os.path.dirname(os.path.abspath(__file__))); sys.dont_write_bytecode=True
import td, io, contextlib
src=open(td.SCRIPT,encoding='utf-8').read()
with contextlib.redirect_stdout(io.StringIO()): exec(src)
c=td.op('/project1/avatars'); osc=c.op('osc'); fig=c.op('figures'); m=fig.par.callbacks.eval().module; tick=c.op('every_frame').module
STYLE=sys.argv[1] if len(sys.argv)>1 else 'slash'          # 通道名的四种写法都要认得：slash lead under num
def name(a):
    a=a.lstrip('/')
    return {'slash':a,'lead':'/'+a,'under':re.sub('[^A-Za-z0-9]','_',a),'num':a+'1'}[STYLE]
rows=[json.loads(l) for l in gzip.open(os.path.join(td.HERE,'osc.jsonl.gz'),'rt')]
def rot(rx,ry,rz):
    a,b,g=map(math.radians,(rx,ry,rz)); ca,sa,cb,sb,cg,sg=math.cos(a),math.sin(a),math.cos(b),math.sin(b),math.cos(g),math.sin(g)
    X=[[1,0,0],[0,ca,-sa],[0,sa,ca]]; Y=[[cb,0,sb],[0,1,0],[-sb,0,cb]]; Z=[[cg,-sg,0],[sg,cg,0],[0,0,1]]
    mul=lambda A,B:[[sum(A[i][k]*B[k][j] for k in range(3)) for j in range(3)] for i in range(3)]
    return mul(Z,mul(Y,X))
def ends(ch,g,i):
    v=lambda n: ch[c.op('bones'+g).par._p['instance'+n].val][i]
    R=rot(v('rx'),v('ry'),v('rz')); T=[v('tx'),v('ty'),v('tz')]; h=v('sy')/2
    return [[T[k]+R[k][1]*s*h for k in range(3)] for s in (-1,1)]
worst=0; n=0; lens={}; t0=0; used=0
for fi,r in enumerate(rows):
    osc._ch=[td.Channel(name(k),[v]) for k,v in r.items()]
    for sub in range(4):                          # 60 帧画面 / 15 帧数据
        td.absTime.seconds=fi/15+sub/60; td.absTime.frame+=1
        a=time.perf_counter(); tick.onFrameStart(td.absTime.frame); used+=time.perf_counter()-a; t0+=1
    # 到了这一帧数据的终点？再走一大步，让平滑走完
    td.absTime.seconds=fi/15+0.0665; fig.cook(force=True)
    ch={x.name:x.vals for x in fig.chans()}
    g=lambda k:r['/'+k]
    fx,fy,fz,fw=[g('floor/'+k) for k in 'xyzw']; q=math.sqrt(fx*fx+fy*fy+fz*fz)
    if q<0.5: fx,fy,fz,fw,q=0,1,0,1,1
    Y=[fx/q,fy/q,fz/q]; X=[1-Y[0]*Y[0],-Y[0]*Y[1],-Y[0]*Y[2]]; l=math.sqrt(sum(x*x for x in X)); X=[x/l for x in X]; Z=[X[1]*Y[2]-X[2]*Y[1],X[2]*Y[0]-X[0]*Y[2],X[0]*Y[1]-X[1]*Y[0]]
    for p in range(3):
        if g(f'p{p+1}/active')<0.5: continue
        P={}
        for j in m.JOINTS:
            v=[g(f'p{p+1}/{j}:t{a}') for a in 'xyz']; P[j]=[sum(a*b for a,b in zip(v,X))+g(f'p{p+1}/stage:tx'),sum(a*b for a,b in zip(v,Y))+fw/q,-(sum(a*b for a,b in zip(v,Z))+g(f'p{p+1}/stage:tz'))]
        for bi,(a,b) in enumerate(m.BONES):
            grp=p+1 if p<2 else int(g('p3/lower') if m.JOINTS[b].split('_')[0] in('hip','knee','ankle','foot') else g('p3/upper'))
            i=bi+(24 if p==2 else 0); r_=ch[f'b{grp}_sx'][i]
            if r_<=0: continue
            e=ends(ch,str(grp),i); d=max(math.dist(e[0],P[m.JOINTS[a]]),math.dist(e[1],P[m.JOINTS[b]])); worst=max(worst,d); n+=1
            other=ch[f'b{3-grp}_sx'][i]
            assert not other or p<2,(fi,p,bi)
print(STYLE,'骨头',n,'两端与关节最大误差 %.4f 毫米'%(worst*1000),'每帧画面 %.2f 毫秒'%(used/t0*1000),'状态：',c.par.Status.eval(),'提示：',repr(c.op('hint').par.text.eval()),'通道',len(fig.chans()))
# 断线：1 秒后退场
for k in range(120): td.absTime.seconds+=1/60; tick.onFrameStart()
ch={x.name:x.vals for x in fig.chans()}; print('断线 2 秒后还看得见的零件',sum(v>0 for k in ch if k.endswith('_sx') or k.endswith('_s') for v in ch[k]),c.par.Status.eval(),repr(c.op('hint').par.text.eval())[:40])
assert worst<1e-6 and n>1000 and '没有收到数据' in c.par.Status.eval()
