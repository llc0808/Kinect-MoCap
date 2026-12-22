import sys, json
import os; sys.path.insert(0,os.path.dirname(os.path.abspath(__file__))); sys.dont_write_bytecode=True
import td
src=open(td.SCRIPT,encoding='utf-8').read()
import io, contextlib; said=io.StringIO()          # 搭建时说的话。认不出的参数和有错的节点只会在这里提一句，不会报错，所以最后要检查
with contextlib.redirect_stdout(said): exec(src)
c=td.op('/project1/avatars'); print([o.name for o in c.children])
for g in ('bones1','joints1','bones2','joints2','shadows'):
    o=c.op(g); p=o.par._p; print(g,{k:(v.val if v.mode==td.ParMode.CONSTANT else '='+v.expr) for k,v in p.items()},[x.name for x in o.children])
for n in ('render','window','cam','light','look1','floor','hint','osc','figures','every_frame'):
    o=c.op(n); print(n,{k:(v.val if v.mode==td.ParMode.CONSTANT else round(v.eval(),3)) for k,v in o.par._p.items()},[i.name for i in o.inputs])
# 从别的函数里运行、再运行一次：参数带过来
c.par.Port=7100; c.par.Color1r=0.5; c.par.Bone.expr='1+1'
def inner(): exec(src)
with contextlib.redirect_stdout(said): inner()
n=td.op('/project1/avatars'); print('重搭',n is not c,n.par.Port.eval(),n.par.Color1r.eval(),n.par.Bone.eval(),[x.name for x in td.op('/project1').children],'旧的停用',c.allowCooking,c.op('osc').par.active.eval())
with contextlib.redirect_stdout(said): inner()
print([x.name for x in td.op('/project1').children])
print(said.getvalue()); assert '不认识' not in said.getvalue() and '有问题' not in said.getvalue(), '搭建时有话要说，见上面'
assert n.par.Port.eval()==7100 and n.par.Color1r.eval()==0.5 and n.par.Bone.eval()==2 and not c.allowCooking
