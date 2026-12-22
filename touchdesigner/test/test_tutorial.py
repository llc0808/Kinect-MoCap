# 教程：第一次搭好出现一遍，走完不再出现；再搭一份也不出现；手动打开能再看；上一步、跳过、直接关窗口都对
import sys,io,contextlib
import os; sys.path.insert(0,os.path.dirname(os.path.abspath(__file__))); sys.dont_write_bytecode=True
import td
src=open(td.SCRIPT,encoding='utf-8').read()
def build():
    with contextlib.redirect_stdout(io.StringIO()): exec(src,{})
    return td.op('/project1/avatars')
def frames(c,n=40):
    m=c.op('every_frame').module
    for _ in range(n): td.absTime.seconds+=1/60; td.pump(); m.onFrameStart()
def look(c,*answers):
    td.ui.shown.clear(); td.ui.answers[:]=answers; frames(c); return [t for t,_,_ in td.ui.shown]
c=build(); a=look(c); print('第一次搭好',a); assert a==['教程 Tutorial %d / 6'%i for i in range(1,7)]
for t,m,b in td.ui.shown: print(t,b); print('   '+m.replace('\n','\n   '))
assert td.ui.shown[0][2]==['下一步 Next','跳过 Skip'] and td.ui.shown[2][2]==['下一步 Next','上一步 Back','跳过 Skip'] and td.ui.shown[5][2]==['完成 Done','上一步 Back']
assert not c.par.Tutorial.eval() and look(c)==[]; print('走完以后不再出现：对')
c.par.Tutorial=True; a=look(c,'下一步','上一步','下一步','跳过'); print('手动打开，后退，跳过',a); assert [x.split()[2] for x in a]==['1','2','1','2'] and look(c)==[]
c.par.Tutorial=True; assert len(look(c,-1))==1; print('直接关掉窗口也算跳过：对')
d=build(); assert d is not c and look(d)==[]; print('再搭一份不会又弹出来：对')
print('最长一行', max(sum(2 if ord(x)>255 else 1 for x in l) for _,m,_ in td.ui.shown or [(0,'',0)] for l in m.split('\n')) if td.ui.shown else '-')
# 没有数据时画面上写着这台电脑的地址；宽度放得下
import re
h=c.op('hint').par.text.eval(); print('提示：'+re.sub(r'\d+\.\d+\.\d+\.\d+','a.b.c.d',h).replace('\n','\n      '))
assert '没有收到数据' in h and (re.search(r'地址填 \d+\.\d+\.\d+\.\d+ ',h) or '地址' not in h)
print('最宽一行约 %d 像素（画面宽 1280）'%max(sum(26 if ord(x)>255 else 14 for x in l) for l in h.split('\n')))
