"""在 TouchDesigner 里搭好三个火柴人：左右是两位舞者，中间是由一位的上半身和另一位的下半身拼成的共同 avatar。

用法：在“Kinect 动捕”里点菜单“TouchDesigner → 复制搭建命令”，到 TouchDesigner 里打开菜单 Dialogs → Textport，粘贴，回车。
复制到的就是下面这一行，路径已经换成这个文件在你电脑上的位置：
    exec(open('这个文件的完整路径', encoding='utf-8').read())
搭好以后会出现教程，一页页点“下一步”，走完就不再出现。保存工程，以后直接打开工程就行，不用再运行；工程文件拷到别的电脑也能用。
再运行一次会重新搭一份，调过的参数会带过来，旧的那份停用留作备份。

Kinect 只负责数据：“Kinect 动捕”把关节位置用 OSC 发过来，整个人都在 TouchDesigner 里用圆柱和球建出来。
"""

FIGURES = r'''"""三个火柴人的全部计算：收到的关节位置 → 每根骨头（圆柱）、每个关节（球）、每块影子放在哪里、多大。

输出的每个采样是一个零件。通道名：b 骨头、j 关节球、s 影子；1、2 是用哪位舞者的材质；后面是位置 t、角度 r、大小 s。
"""
import math, re, socket, sys

JOINTS = ('hip_c', 'spine', 'neck', 'head', 'shoulder_l', 'elbow_l', 'wrist_l', 'hand_l', 'shoulder_r', 'elbow_r', 'wrist_r', 'hand_r',
          'hip_l', 'knee_l', 'ankle_l', 'foot_l', 'hip_r', 'knee_r', 'ankle_r', 'foot_r', 'shoulder_c', 'handtip_l', 'thumb_l', 'handtip_r', 'thumb_r')
# 骨头：从哪个关节到哪个关节，从胯部往外排
BONES = [(JOINTS.index(a), JOINTS.index(b)) for a, b in (
    ('hip_c', 'spine'), ('spine', 'shoulder_c'), ('shoulder_c', 'neck'), ('neck', 'head'),
    ('shoulder_c', 'shoulder_l'), ('shoulder_l', 'elbow_l'), ('elbow_l', 'wrist_l'), ('wrist_l', 'hand_l'), ('hand_l', 'handtip_l'), ('hand_l', 'thumb_l'),
    ('shoulder_c', 'shoulder_r'), ('shoulder_r', 'elbow_r'), ('elbow_r', 'wrist_r'), ('wrist_r', 'hand_r'), ('hand_r', 'handtip_r'), ('hand_r', 'thumb_r'),
    ('hip_c', 'hip_l'), ('hip_l', 'knee_l'), ('knee_l', 'ankle_l'), ('ankle_l', 'foot_l'),
    ('hip_c', 'hip_r'), ('hip_r', 'knee_r'), ('knee_r', 'ankle_r'), ('ankle_r', 'foot_r'))]
HEAD = JOINTS.index('head')
LEGS = {i for i, n in enumerate(JOINTS) if n.split('_')[0] in ('hip', 'knee', 'ankle', 'foot')}      # 下半身
FINE = {i for i, n in enumerate(JOINTS) if n.split('_')[0] in ('handtip', 'thumb')}                    # 手指画细一点
HOME = (-1.55, 1.55, 0.0)        # 一号、二号、中间那位站在哪里（米）
BONE, BALL = 0.032, 0.115        # 骨头和头的半径（米）
ROWS = 50                        # 每组最多多少个零件：自己的 25 个关节 + 中间那位的 25 个关节
MOVE = ('tx', 'ty', 'tz')
CHANNELS = [g + c for n in '12' for g, cs in (('b' + n + '_', MOVE + ('rx', 'rz', 'sx', 'sy')), ('j' + n + '_', MOVE + ('s',))) for c in cs] + ['s_' + c for c in MOVE + ('sx', 'sz')] + ['zero']


class Figure:
    """一个火柴人。pose 是现在画出来的姿势，每收到一帧就从 start 平滑走到 goal。"""
    def __init__(self):
        self.start = self.goal = self.pose = None
        self.seen = [False] * 25
        self.here, self.size = False, 0.0          # 在不在场；0 = 看不见，1 = 完全出现
        self.top = self.bottom = 1                 # 上半身、下半身用哪位舞者的材质


figures = [Figure(), Figure(), Figure()]
figures[1].top = figures[1].bottom = figures[2].bottom = 2
memory = {'where': {}, 'count': -1, 'looked': -9.0, 'address': '', 'asked': -99.0, 'frame': None, 'arrived': -9.0, 'gap': 1 / 30, 'time': None, 'rate': 0, 'tally': 0, 'since': 0.0}


def key(name):
    """/p1/head:tx、p1/head:tx、p1_head_tx 都当成同一个名字"""
    k = re.sub('[^a-z0-9]+', '_', name.lower()).strip('_')
    return k[:-1] if k[-1:] == '1' and k != 'p1' else k


def fetch(chop, now):
    """返回一个函数：给名字，得到现在的数值"""
    chans = chop.chans() if chop is not None else []
    if len(chans) != memory['count'] or now - memory['looked'] > 2:
        memory['count'], memory['looked'] = len(chans), now
        memory['where'] = {key(c.name): i for i, c in enumerate(chans)}
    where = memory['where']
    return lambda k, other=0.0: chans[where[k]].eval() if k in where else other


def level(x, y, z, w):
    """地面方程 → 把地面放平的函数：x 向右，y 离地多高，z 离传感器多远。四个 0 = 还不知道地面在哪里"""
    m = math.sqrt(x * x + y * y + z * z)
    if m < 0.5: x, y, z, w, m = 0.0, 1.0, 0.0, 1.0, 1.0
    x, y, z, w = x / m, y / m, z / m, w / m
    ax, ay, az = 1 - x * x, -x * y, -x * z
    n = math.sqrt(ax * ax + ay * ay + az * az)
    ax, ay, az = ax / n, ay / n, az / n
    bx, by, bz = ay * z - az * y, az * x - ax * z, ax * y - ay * x
    return lambda p: (p[0] * ax + p[1] * ay + p[2] * az, p[0] * x + p[1] * y + p[2] * z + w, p[0] * bx + p[1] * by + p[2] * bz)


def receive(get, now):
    """收到新的一帧：换掉每个火柴人要去的姿势"""
    memory['gap'] += 0.2 * (min(0.1, max(0.01, now - memory['arrived'])) - memory['gap'])
    memory['arrived'] = now
    memory['tally'] += 1
    flat = level(get('floor_x'), get('floor_y'), get('floor_z'), get('floor_w'))
    for i, f in enumerate(figures):
        p = 'p%d_' % (i + 1)
        f.here = get(p + 'active') > 0.5
        if not f.here: continue
        dx, dz = get(p + 'stage_tx', HOME[i]), get(p + 'stage_tz', -2.5)
        goal = []
        for k, n in enumerate(JOINTS):
            f.seen[k] = get(p + n + '_tracked') > 0.25
            x, y, z = flat([get(p + n + c) for c in ('_tx', '_ty', '_tz')])
            goal.append((x + dx, y, -(z + dz)))                                 # TouchDesigner 里 z 朝观众
        f.start, f.goal = (f.pose if f.size > 0 and f.pose else goal), goal
        if i == 2: f.top, f.bottom = (2 if get('p3_upper', 1) == 2 else 1), (1 if get('p3_lower', 2) == 1 else 2)


def between(a, b, u):
    """两个姿势之间：骨头转过去，长短不变形"""
    if u >= 1: return b
    pose = [None] * 25
    pose[0] = tuple(p + (q - p) * u for p, q in zip(a[0], b[0]))
    for i, j in BONES:
        v, w = [q - p for p, q in zip(a[i], a[j])], [q - p for p, q in zip(b[i], b[j])]
        m = [p + (q - p) * u for p, q in zip(v, w)]
        n, l, k = math.hypot(*m), math.hypot(*v), math.hypot(*w)
        s = (l + (k - l) * u) / n if n > 0.3 * max(l, k) and n > 0 else 1.0
        pose[j] = tuple(p + q * s for p, q in zip(pose[i], m))
    return pose


def step(get, now, smooth=1.0):
    """每一帧画面都走一步。get 见 fetch，now 是秒"""
    before = now if memory['time'] is None else memory['time']
    dt = min(0.1, max(0.0, now - before))
    memory['time'] = now
    n = get('frame', None)
    if n is not None and n != memory['frame']:
        memory['frame'] = n
        receive(get, max(before, now - 0.1))                # 算作上一帧画面刚画完就收到了，这一帧立刻开始动
    if now - memory['since'] >= 1:
        memory['rate'], memory['tally'], memory['since'] = memory['tally'] / (now - memory['since']), 0, now
    quiet = now - memory['arrived'] > 1                     # 程序关了、网线断了：火柴人退场，不要僵在台上
    span = memory['gap'] * smooth
    for i, f in enumerate(figures):
        if get('p%d_active' % (i + 1)) < 0.5: f.here = False                    # 程序停止发送时只说一声“没有人”，不算新的一帧
        f.size = min(1.0, max(0.0, f.size + (dt if f.here and not quiet else -dt) / 0.3))
        if f.goal: f.pose = between(f.start, f.goal, (now - memory['arrived']) / span if span > 0.001 else 1.0)


def parts(bone=1.0, head=1.0, spacing=1.0, mirror=True):
    """现在的姿势 → 每条通道的数值"""
    out = {c: [0.0] * ROWS for c in CHANNELS}
    side = 1.0 if mirror else -1.0
    for i, f in enumerate(figures):
        if f.size <= 0 or not f.pose: continue
        grow = f.size * f.size * (3 - 2 * f.size)
        push = HOME[i] * (spacing - 1)
        pose = [((x + push) * side, y, z) for x, y, z in f.pose]
        half = i == 2                                        # 中间那位排在后一半
        for r, (a, b) in enumerate(BONES):
            if not (f.seen[a] and f.seen[b]): continue
            g, r = 'b%d_' % (f.bottom if b in LEGS else f.top), r + 24 * half
            d = [q - p for p, q in zip(pose[a], pose[b])]
            n = math.hypot(*d)
            if n < 1e-4: continue
            for c, p, q in zip(MOVE, pose[a], pose[b]): out[g + c][r] = (p + q) / 2
            # 竖着的圆柱先绕 x 转、再绕 z 转，就能指向任何方向
            out[g + 'rx'][r] = math.degrees(math.asin(max(-1.0, min(1.0, d[2] / n))))
            out[g + 'rz'][r] = math.degrees(math.atan2(-d[0], d[1]))
            out[g + 'sx'][r] = BONE * bone * grow * (0.55 if b in FINE else 1.0)
            out[g + 'sy'][r] = n
        for k in range(25):
            if not f.seen[k]: continue
            g, r = 'j%d_' % (f.bottom if k in LEGS else f.top), k + 25 * half
            for c, p in zip(MOVE, pose[k]): out[g + c][r] = p
            out[g + 's'][r] = (BALL * head if k == HEAD else BONE * bone * (0.55 if k in FINE else 1.0)) * grow
        out['s_tx'][i], out['s_ty'][i], out['s_tz'][i] = pose[0][0], 0.001, pose[0][2]
        out['s_sx'][i], out['s_sz'][i] = 0.26 * grow, 0.17 * grow
    return out


def address(now):
    """这台电脑在局域网里的地址，另一台电脑上的“Kinect 动捕”要填它。只查本机的设置，不往外发任何东西"""
    if now - memory['asked'] > 10 or now < memory['asked']:
        memory['asked'], found = now, []
        for where in ('192.0.2.1', '224.0.0.251'):         # 开着代理软件时第一个查到的是假地址，第二个走真的网卡
            try:
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                    s.connect((where, 5353)); found.append(s.getsockname()[0])
            except OSError: pass
        if sys.platform == 'win32':
            try: found += socket.gethostbyname_ex(socket.gethostname())[2]
            except OSError: pass
        memory['address'] = next((a for a in found if re.match(r'(192\.168|10|172\.(1[6-9]|2\d|3[01]))\.', a)), '')
    return memory['address']


def status(now, port):
    if memory['frame'] is None or now - memory['arrived'] > 1:
        return False, '没有收到数据 No data on port %d' % port
    who = [n for n, f in zip(('一号 1', '二号 2', '中间 3'), figures) if f.here]
    return True, '%.0f 帧/秒 fps · %s' % (memory['rate'], '，'.join(who) if who else '画面里没有人 nobody')


def onCook(scriptOp):
    p, now = scriptOp.parent().par, absTime.seconds
    chop = scriptOp.inputs[0] if scriptOp.inputs else scriptOp.parent().op('osc')
    step(fetch(chop, now), now, p.Smooth.eval())
    rows = parts(p.Bone.eval(), p.Head.eval(), p.Spacing.eval(), bool(p.Mirror.eval()))
    scriptOp.clear()
    scriptOp.numSamples = ROWS
    for c in CHANNELS:
        scriptOp.appendChan(c).vals = rows[c]


def onGetCookLevel(scriptOp):
    return CookLevel.WHEN_USED           # 新数据之间也要平滑，所以每一帧画面都算


def onSetupParameters(scriptOp):
    return


def onPulse(par):
    return
'''

EVERY_FRAME = r'''"""每一帧画面开始时运行：推动火柴人往前走一步，每秒更新两次“状态”，管全屏窗口的开关和教程。"""
wanted = False          # 上一次“全屏投影”是不是开着
count = 0

PAGES = (
    ('三个火柴人 Three figures', '左右两个火柴人，就是两位舞者。\n中间那个是拼出来的：一个人的上半身，接另一个人的下半身。\n\n'
     'Left and right: the two dancers.\nMiddle: the upper body of one dancer on the legs of the other.'),
    ('让它们动起来 Data', '打开“Kinect 动捕”程序，火柴人就会跟着动。先开哪一个都可以。\n两个程序在两台电脑上时：两台连同一个网络，在那边“Kinect 动捕”的菜单\n“TouchDesigner → 接收地址和端口”里，填画面上写着的这台电脑的地址。\n这台电脑上的“Kinect 动捕”要关掉，两边同时发会打架。\nWindows 防火墙问要不要允许 TouchDesigner 时，点允许。还是收不到，\n就在 Windows 的网络设置里，把现在连着的网络改成“专用网络”。\n\n'
     'Start the Kinect app and the figures follow.\nOn two computers: enter the address shown in the picture in the Kinect app\nover there, quit the Kinect app here, let TouchDesigner through the firewall and set the network to Private.'),
    ('改样子 Look', '点一下 avatars 这个节点，右边出现“Avatars”那一页（没有就按 P）。\n颜色、粗细、头的大小、三人间距、镜像、镜头远近，都在那里拖。\n\n'
     'Select the avatars node. Colours, thickness, spacing, mirror and camera\nare on its "Avatars" parameter page (press P if you do not see it).'),
    ('全屏投影 Fullscreen', '“Avatars”页最下面：先选投到第几块屏幕（从 0 数），\n再打开“全屏投影”。按 Esc 关闭。\n\n'
     'At the bottom of the page: choose the display (counting from 0),\nthen switch on Fullscreen. Press Esc to close it.'),
    ('接着做效果 Effects', '选中 avatars 按 i 可以走进去，按 u 出来。里面的 out 就是最后的画面，\n从它后面接着做效果；想换质感，改 look1 和 look2。\n\n'
     'Press i to go inside, u to come back. "out" is the final picture:\ncontinue your effects from there. look1 and look2 are the materials.'),
    ('保存 Save', '现在按 Ctrl+S（Mac 按 Cmd+S）保存工程。以后直接打开工程就行，\n拷到别的电脑也能用。\n想再看一遍：打开“Avatars”页最下面的“看教程”。\n\n'
     'Save the project now (Ctrl+S, on a Mac Cmd+S). Next time just open it.\nTo see this again, switch on "Tutorial" at the bottom of the page.'))


def tutorial():
    """一页一页的教程。点“下一步”往后，走完或者跳过就结束"""
    i = 0
    while i < len(PAGES):
        last = i == len(PAGES) - 1
        turns = [('完成 Done' if last else '下一步 Next', 1)] + ([('上一步 Back', -1)] if i else []) + ([] if last else [('跳过 Skip', len(PAGES))])
        pick = ui.messageBox('教程 Tutorial %d / %d' % (i + 1, len(PAGES)), PAGES[i][0] + '\n\n' + PAGES[i][1], buttons=[t for t, _ in turns])
        i += turns[pick][1] if isinstance(pick, int) and 0 <= pick < len(turns) else len(PAGES)          # 直接关掉窗口也算跳过


def onFrameStart(frame=0):
    global wanted, count
    c = parent()
    op('figures').cook(force=True)
    full, window = bool(c.par.Fullscreen.eval()), op('window')
    if full != wanted:
        wanted = full
        (window.par.winopen if full else window.par.winclose).pulse()
        count = 0
    count += 1
    if c.par.Tutorial.eval():
        c.par.Tutorial = False                                    # 自动弹回去，下次打开工程不会再出现
        run(tutorial, delayFrames=1)
    if count % 30 == 0:
        if full and count >= 60 and not window.isOpen: c.par.Fullscreen = wanted = False        # 用 Esc 关掉的
        figures = op('figures').par.callbacks.eval().module
        good, text = figures.status(absTime.seconds, int(c.par.Port.eval()))
        if c.par.Status.eval() != text: c.par.Status = text
        hint = ''
        if not good and not full:
            here = figures.address(absTime.seconds)
            hint = text + '\n先打开“Kinect 动捕”，菜单里打开“实时发送骨架” Start the Kinect app first'
            if here: hint += '\n它在另一台电脑上时，接收地址填 %s On another computer: send to this address' % here
        if op('hint').par.text.eval() != hint: op('hint').par.text = hint
'''


def make(figures_code, every_frame_code):
    import sys
    import td

    odd = []                                    # 这个版本的 TouchDesigner 里没有的参数

    def par(o, name):
        try: return getattr(o.par, name)
        except Exception: return None

    def put(o, **values):
        """设参数。文字以 = 开头表示表达式"""
        for name, v in values.items():
            p = par(o, name)
            if p is None: odd.append(o.name + '.' + name); continue
            try:
                if isinstance(v, str) and v.startswith('='): p.expr = v[1:]
                else: p.val = v
            except Exception as e: odd.append('%s.%s（%s）' % (o.name, name, e))

    def link(o, name, *targets):
        """让一个参数指向别的节点：先用短名字，认不出来再用完整路径"""
        p = par(o, name)
        if p is None: odd.append(o.name + '.' + name); return
        want = sorted(t.path for t in targets)
        for names in ([t.name for t in targets], ['./' + t.name for t in targets], want):
            p.val = ' '.join(names)
            try: got = sorted(x.path for x in p.evalOPs())
            except Exception: got = [getattr(p.eval(), 'path', None)]
            if got == want: return

    def new(where, kind, name, x, y, comment=''):
        o = where.create(kind, name)
        o.nodeX, o.nodeY, o.comment = x, y, comment
        return o

    home = td.op('/project1') or td.root
    old, keep = home.op('avatars'), {}
    if old:                                     # 以前搭过：记下调过的参数，旧的停用、改名留着
        keep = {p.name: (p.mode, p.val, p.expr) for p in old.customPars if p.name != 'Status'}
        if old.op('osc'): put(old.op('osc'), active=False)
        if par(old, 'Fullscreen') is not None: old.par.Fullscreen = False
        n = 1
        while home.op('avatars_old%d' % n): n += 1
        old.name = 'avatars_old%d' % n
        old.allowCooking = False
        old.nodeY -= 200

    c = new(home, 'baseCOMP', 'avatars', 0, -300, '三个火柴人。参数在右边“Avatars”那一页')

    # ---- 可以调的参数 ----
    page = c.appendCustomPage('Avatars')

    def add(style, name, label, value, low=None, high=None):
        getattr(page, 'append' + style)(name, label=label)
        for i, end in enumerate('rgb' if style == 'RGB' else ('',)):
            p, v = getattr(c.par, name + end), value[i] if style == 'RGB' else value
            if low is not None: p.min, p.clampMin, p.normMin, p.normMax = low, True, low, high
            p.default = p.val = v

    add('Str', 'Status', '状态 Status', '')
    add('Int', 'Port', '接收端口 Port', 7000, 1024, 65535)
    add('RGB', 'Color1', '一号颜色 Color 1', (0.25, 0.76, 1.0))
    add('RGB', 'Color2', '二号颜色 Color 2', (1.0, 0.62, 0.22))
    add('RGB', 'Back', '背景颜色 Background', (0.0, 0.0, 0.0))
    add('Float', 'Bone', '身体粗细 Thickness', 1.0, 0.2, 4)
    add('Float', 'Head', '头的大小 Head size', 1.0, 0.2, 3)
    add('Float', 'Shade', '立体感 Shading', 0.6, 0, 1)
    add('Float', 'Spacing', '三人间距 Spacing', 1.0, 0, 2)
    add('Toggle', 'Mirror', '像照镜子 Mirror', True)
    add('Toggle', 'Shadow', '脚下影子 Shadow', True)
    add('Float', 'Smooth', '平滑 Smoothing', 1.0, 0, 3)
    add('Float', 'Camdist', '观众距离 Camera distance', 7.0, 2, 20)
    add('Float', 'Camheight', '观众高度 Camera height', 1.0, 0, 4)
    add('Float', 'Camfov', '横向视角 Field of view', 44.0, 10, 100)
    add('Int', 'Width', '画面宽 Width', 1280, 64, 1920)
    add('Int', 'Height', '画面高 Height', 720, 64, 1080)
    add('Int', 'Display', '投到第几块屏幕（从 0 数） Display', 0, 0, 4)
    add('Toggle', 'Fullscreen', '全屏投影（Esc 关闭） Fullscreen', False)
    add('Toggle', 'Tutorial', '看教程 Tutorial', not old)            # 第一次搭好后自动出现一遍
    for name, (mode, v, expr) in keep.items():
        p = par(c, name)
        if p is None: continue
        if str(mode).endswith('EXPRESSION'): p.expr = expr
        else: p.val = v
    put(c, Fullscreen=False)

    # ---- 数据 ----
    osc = new(c, 'oscinCHOP', 'osc', 0, 200, '从“Kinect 动捕”收骨架：p1、p2 两位舞者，p3 中间那位')
    put(osc, protocol='msging', port='=parent().par.Port.eval()', queued=False, stripsegments=0, active=True)
    figures = new(c, 'scriptCHOP', 'figures', 200, 200, '算出每个零件放在哪里、多大')
    code = figures.par.callbacks.eval()
    if code is None:
        code = new(c, 'textDAT', 'figures_callbacks', 200, 60)
        link(figures, 'callbacks', code)
    code.text = figures_code
    put(figures, timeslice=False)
    figures.setInputs([osc])

    # ---- 模型：同一根圆柱、同一个球，按上面的数据摆很多份 ----
    def look(name, x, color):
        """材质。立体感 0 = 纯色，1 = 只靠灯光"""
        m = new(c, 'phongMAT', name, x, -400, '想换质感就改这里')
        for i in 'rgb':
            v = 'parent().par.%s%s.eval()' % (color, i)
            put(m, **{'emit' + i: '=%s * (1 - parent().par.Shade.eval())' % v, 'diff' + i: '=%s * 1.15 * parent().par.Shade.eval()' % v,
                      'spec' + i: '=0.2 * parent().par.Shade.eval()', 'amb' + i: 0})
        put(m, shininess=40)
        return m

    def many(name, x, y, prefix, shape, scale, material, comment):
        g = new(c, 'geometryCOMP', name, x, y, comment)
        for o in list(g.children): o.destroy()
        s = shape(g)
        s.render = s.display = True
        g.render = g.display = True
        put(g, instancing=True, instancecountmode='oplength', instxord='srt', instrord='xyz')
        for n in ('instanceop', 'instancetop', 'instancerop', 'instancesop'): link(g, n, figures)
        turn = (prefix + 'rx', 'zero', prefix + 'rz') if prefix[0] == 'b' else ('zero',) * 3
        for k, names in (('t', [prefix + 't' + a for a in 'xyz']), ('r', turn), ('s', scale)):
            put(g, **{'instance' + k + a: n for a, n in zip('xyz', names)})
        link(g, 'material', material)
        return g

    def tube(g):
        s = new(g, 'tubeSOP', 'tube', 0, 0)
        put(s, type='mesh', orient='y', rad1=1, rad2=1, height=1, rows=2, cols=24, cap=False, normals=True, tx=0, ty=0, tz=0)
        return s

    def ball(g):
        s = new(g, 'sphereSOP', 'ball', 0, 0)
        put(s, type='mesh', radx=1, rady=1, radz=1, rows=24, cols=32, normals=True, tx=0, ty=0, tz=0)
        return s

    floor = new(c, 'constantMAT', 'floor', 800, -400, '影子的颜色')
    put(floor, **{'color' + i: '=parent().par.Back%s.eval() * 0.86 + 0.07' % i for i in 'rgb'})
    things = []
    for n in '12':
        x = 200 if n == '1' else 500
        m, who = look('look' + n, x, 'Color' + n), ('一号', '二号')[n == '2']
        b, j = 'b%s_' % n, 'j%s_' % n
        things.append(many('bones' + n, x, 0, b, tube, (b + 'sx', b + 'sy', b + 'sx'), m, who + '颜色的骨头'))
        things.append(many('joints' + n, x, -200, j, ball, (j + 's',) * 3, m, who + '颜色的关节和头'))
    shade = many('shadows', 800, 0, 's_', ball, ('s_sx', 's_ty', 's_sz'), floor, '脚下的影子')
    put(shade, render='=parent().par.Shadow.eval()')
    things.append(shade)

    # ---- 拍下来 ----
    cam = new(c, 'cameraCOMP', 'cam', 1100, 0, '观众的眼睛')
    put(cam, tx=0, ty='=parent().par.Camheight.eval()', tz='=parent().par.Camdist.eval()', rx=0, ry=0, rz=0,
        projection='perspective', viewanglemethod='horzfov', fov='=parent().par.Camfov.eval()')
    light = new(c, 'lightCOMP', 'light', 1100, -200, '灯，在观众左上方')
    put(light, lighttype='point', tx=-3, ty=4.5, tz=7, dimmer=1)
    render = new(c, 'renderTOP', 'render', 1400, 0, '画面')
    link(render, 'camera', cam); link(render, 'geometry', *things); link(render, 'lights', light)
    size = dict(outputresolution='custom', resolutionw='=parent().par.Width.eval()', resolutionh='=parent().par.Height.eval()')
    put(render, antialias='aa4', bgcolorr='=parent().par.Backr.eval()', bgcolorg='=parent().par.Backg.eval()', bgcolorb='=parent().par.Backb.eval()', bgcolora=1, **size)
    hint = new(c, 'textTOP', 'hint', 1400, -200, '没有数据时的提示')
    put(hint, text='', fontsizex=26, bgalpha=0, alignx='center', aligny='center', **size)
    if par(hint, 'font') is not None: put(hint, font='PingFang SC' if sys.platform == 'darwin' else 'Microsoft YaHei')
    over = new(c, 'overTOP', 'over', 1600, 0)
    over.setInputs([hint, render])
    out = new(c, 'outTOP', 'out', 1800, 0, '最后的画面，可以从这里接着做效果')
    out.setInputs([over])
    window = new(c, 'windowCOMP', 'window', 1800, -200, '投影窗口')
    link(window, 'winop', out)
    put(window, size='fill', borders=False, justifyoffsetto='specifydisplay', display='=parent().par.Display.eval()', closeescape=True, cursorvisible='nocursor')

    tick = new(c, 'executeDAT', 'every_frame', 0, 60, '每一帧画面推动一次')
    tick.text = every_frame_code
    put(tick, active=True, framestart=True)

    link(c, 'opviewer', out)
    c.viewer = out.viewer = True

    # ---- 当场检查一遍 ----
    figures.cook(force=True)
    trouble = []
    if figures.numChans < 20: trouble.append('figures 没有算出数据')
    try: trouble += [e for e in c.errors(recurse=True).split('\n') if e.strip()]
    except Exception: pass
    print('三个火柴人搭好了：' + c.path + '。选中它，参数在“Avatars”那一页。请保存工程（Ctrl+S，Mac 按 Cmd+S）。')
    if odd: print('这个版本的 TouchDesigner 不认识这些参数，已跳过：' + '，'.join(odd))
    if trouble: print('有问题，请把下面的文字发给我：\n' + '\n'.join(trouble))
    return c


avatars = make(FIGURES, EVERY_FRAME)
