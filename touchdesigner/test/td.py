"""TouchDesigner 的仿真：只认官方文档里印着的参数名和菜单项，别的一律报错。只用来检查 avatars.py。"""
import json, os, re, types, sys
HERE=os.path.dirname(os.path.abspath(__file__)); SCRIPT=os.path.join(HERE,'..','avatars.py')
KIND={'oscinCHOP':'OSC In CHOP','scriptCHOP':'Script CHOP','textDAT':'Text DAT','executeDAT':'Execute DAT','geometryCOMP':'Geometry COMP','sphereSOP':'Sphere SOP','tubeSOP':'Tube SOP','phongMAT':'Phong MAT',
      'constantMAT':'Constant MAT','cameraCOMP':'Camera COMP','lightCOMP':'Light COMP','renderTOP':'Render TOP','outTOP':'Out TOP','windowCOMP':'Window COMP'}
NAMES,MENUS={},{}
for o in json.load(open(os.path.join(HERE,'parameters.json'),encoding='utf-8')):          # 从官方文档抄下来的参数名和菜单项
    NAMES.setdefault(o['operator'],set()).update(o['names'])
    for m in o['menus']: MENUS[(o['operator'],m['name'])]=m['tokens']
COMMON={'outputresolution','resolution','resolutionw','resolutionh'}
EXTRA={'textTOP':{'text','fontsizex','fontsizey','fontautosize','fontcolorr','fontcolorg','fontcolorb','fontalpha','bgcolorr','bgcolorg','bgcolorb','bgalpha','alignx','aligny','wordwrap'}|COMMON,'overTOP':set(COMMON),'baseCOMP':{'opviewer'}}
MENU2={('textTOP','alignx'):['left','center','right'],('textTOP','aligny'):['bottom','center','top']}
TOGGLES={'active','queued','timeslice','cap','normals','instancing','borders','closeescape','framestart','render'}
class ParMode:
    CONSTANT='ParMode.CONSTANT'; EXPRESSION='ParMode.EXPRESSION'
class Par:
    def __init__(s,owner,name,style='',label=''): s.owner,s.name,s.style,s.label=owner,name,style,label; s._v=0; s.expr=''; s.mode=ParMode.CONSTANT; s.pulses=0; s.default=0; s.min=0; s.max=1; s.normMin=0; s.normMax=1; s.clampMin=s.clampMax=False
    @property
    def val(s): return s._v
    @val.setter
    def val(s,v):
        k=(KIND.get(s.owner.opType,s.owner.opType),s.name); m=MENUS.get(k) or MENU2.get((s.owner.opType,s.name))
        if m and isinstance(v,str) and v not in m: raise ValueError(f'{k} 没有菜单项 {v}，只有 {m}')
        if s.name in TOGGLES and not isinstance(v,(bool,int)): raise ValueError(k)
        if s.clampMin and v<s.min: v=s.min
        s._v=v; s.mode=ParMode.CONSTANT
    def __setattr__(s,k,v):
        object.__setattr__(s,k,v)
        if k=='expr' and v: object.__setattr__(s,'mode',ParMode.EXPRESSION)
    def eval(s):
        if s.mode==ParMode.EXPRESSION:
            o=s.owner; return eval(s.expr,{'parent':lambda:o.parent(),'op':lambda n:o.parent().op(n),'absTime':absTime,'me':o})
        if s.name in OPPARS:
            if isinstance(s._v,OP): return s._v
            return s.owner._find(s._v) if s._v else None
        return s._v
    def evalOPs(s):
        if s.name not in OPPARS|{'geometry','lights','camera'}: raise RuntimeError('不是 OP 参数')
        return [x for x in (s.owner._find(n) for n in str(s._v).split()) if x]
    def pulse(s,*a): s.pulses+=1; s.owner._pulsed(s.name)
OPPARS={'instanceop','instancetop','instancerop','instancesop','material','callbacks','winop','opviewer'}
class Pars:
    def __init__(s,o): object.__setattr__(s,'_o',o); object.__setattr__(s,'_p',{})
    def __getattr__(s,n):
        o=s._o
        if n in s._p: return s._p[n]
        ok=EXTRA.get(o.opType) or NAMES.get(KIND.get(o.opType,''),set())
        if n in ok: s._p[n]=Par(o,n); return s._p[n]
        raise AttributeError(f'td.tdAttributeError: {o.opType} 没有参数 {n}')
    def __setattr__(s,n,v): getattr(s,n).val=v
class ParGroup: pass
class Page:
    def __init__(s,o): s.o=o
    def _add(s,names,style,label):
        for n in names:
            assert re.fullmatch('[A-Z][a-z0-9]*',n),n
            s.o.par._p[n]=Par(s.o,n,style,label); s.o._custom.append(n)
        return ParGroup()
    def appendStr(s,n,label=None,order=None,replace=True): return s._add([n],'Str',label)
    def appendInt(s,n,label=None,size=1,order=None,replace=True): return s._add([n],'Int',label)
    def appendFloat(s,n,label=None,size=1,order=None,replace=True): return s._add([n],'Float',label)
    def appendToggle(s,n,label=None,order=None,replace=True): return s._add([n],'Toggle',label)
    def appendRGB(s,n,label=None,order=None,replace=True): return s._add([n+c for c in 'rgb'],'RGB',label)
class Channel:
    def __init__(s,name,vals=()): s.name=name; s.vals=list(vals)
    def eval(s,i=None): return s.vals[-1 if i is None else i]
class OP:
    def __init__(s,parent,kind,name):
        s._parent,s.opType,s.name=parent,kind,name; s.children=[]; s.par=Pars(s); s.inputs=[]; s._custom=[]; s.text=''; s.comment=''; s.nodeX=s.nodeY=0; s.render=s.display=s.viewer=False; s.allowCooking=True; s._mod=None; s.isOpen=False; s._ch=[]; s.numSamples=1; s.cooks=0
        if kind=='geometryCOMP': OP(s,'torusSOP','torus1')
        if parent: parent.children.append(s)
        if kind=='scriptCHOP': d=OP(parent,'textDAT',name+'_callbacks'); s.par.callbacks.val=d.path
    @property
    def path(s): return '/' if not s._parent else (s._parent.path.rstrip('/')+'/'+s.name)
    def parent(s,n=1): return s._parent
    def op(s,p):
        if p.startswith('/'):
            o=root
            for x in p.strip('/').split('/'):
                if x: o=next((c for c in o.children if c.name==x),None)
                if o is None: return None
            return o
        if p.startswith('./'): p=p[2:]
        return next((c for c in s.children if c.name==p),None)
    def _find(s,n):
        n=str(n)
        if n.startswith('/'): return root.op(n)
        if n.startswith('./'): return s.op(n[2:])
        return s._parent.op(n)
    def create(s,kind,name=None,initialize=True):
        assert isinstance(kind,str) and (kind in KIND or kind in EXTRA),kind
        assert s.opType.endswith('COMP') or s is root
        while s.op(name): name=re.sub(r'\d*$',lambda m:str(int(m.group() or 0)+1),name,count=1)
        return OP(s,kind,name)
    def destroy(s): s._parent.children.remove(s)
    def setInputs(s,l): s.inputs=[x for x in l if x]
    def appendCustomPage(s,n): return Page(s)
    @property
    def customPars(s): return [s.par._p[n] for n in s._custom]
    @property
    def module(s):
        if s._mod is None or s._mod[0]!=s.text:
            m=types.ModuleType(s.name); m.__dict__.update(absTime=absTime,CookLevel=CookLevel,op=lambda n:s._parent.op(n),parent=lambda:s._parent,me=s,ui=ui,run=run); exec(compile(s.text,s.name,'exec'),m.__dict__); s._mod=(s.text,m)
        return s._mod[1]
    # CHOP
    def chans(s): return list(s._ch)
    @property
    def numChans(s): return len(s._ch)
    def clear(s): s._ch=[]
    def appendChan(s,n): c=Channel(n); s._ch.append(c); return c
    def cook(s,force=False,recurse=False,includeUtility=False):
        s.cooks+=1
        if s.opType=='scriptCHOP':
            s.par.callbacks.eval().module.onCook(s)
            for c in s._ch: assert len(c.vals)==s.numSamples and all(isinstance(v,float) and v==v for v in c.vals),(c.name,len(c.vals))
    def errors(s,recurse=False): return ''
    def _pulsed(s,n):
        if n=='winopen': s.isOpen=True
        if n=='winclose': s.isOpen=False
class ui:
    shown=[]; answers=[]
    @staticmethod
    def messageBox(title,message,buttons=['Ok']):
        ui.shown.append((title,message,list(buttons))); a=ui.answers.pop(0) if ui.answers else 0
        return a if isinstance(a,int) else [b.split(' ')[0] for b in buttons].index(a)
waiting=[]
def run(what,*args,endFrame=False,fromOP=None,asParameter=False,group=None,delayFrames=0,delayMilliSeconds=0,wallTime=False,delayRef=None): waiting.append(what)
def pump():
    w=waiting[:]; waiting.clear()
    for f in w: f()
class absTime: seconds=0.0; frame=0
class CookLevel: WHEN_USED='WHEN_USED'
root=OP(None,'root','')
OP(root,'baseCOMP','project1')
def op(p): return root.op(p) if p.startswith('/') else None
