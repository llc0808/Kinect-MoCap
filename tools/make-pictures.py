#!/usr/bin/env python3
"""做说明文档里的图，写进 docs/images。画面都来自程序自带的虚拟舞者，没有真人。
用法：tools/make-pictures.py [词…]      只做名字里带这些词的图；不写就做动图以外的全部，大约半分钟
      tools/make-pictures.py three-avatars      首页最上面的动图，也是半分钟
先运行 tools/build.sh。还要有 ffmpeg，和一个 Chromium 内核的浏览器（BROWSER=路径；默认用 Playwright 的，没有就用 Google Chrome）。
windows.png 不在这里做：它是自检（.github/workflows/selftest.yml）在云端的真 Windows 上拍的屏幕。"""
import concurrent.futures, functools, glob, html, math, os, re, shutil, subprocess, sys, tempfile

P = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = f"{P}/docs/images"
APP = f"{P}/Kinect 动捕.app/Contents/MacOS/KinectMoCap"
MOMENT = 5.2                                    # 大部分图用同一个瞬间：一位举着双手，另一位踢腿
CALM = 14.6                                     # 没有人踢腿，三个人分得开
BLUE, ORANGE, INK, DIM, FAINT, BACK = "#40C2FF", "#FF9E38", "#EDEFF2", "#A3ACB8", "#2A2E35", "#080809"
T = tempfile.mkdtemp(prefix="pictures-")
WANT = sys.argv[1:]


def want(*names): return not WANT or any(w in n for w in WANT for n in names)
def run(*a, **k): return subprocess.run([str(x) for x in a], check=True, **k)
def ff(*a): run("ffmpeg", "-v", "error", "-y", *a)


# ---------- 程序画的画面 ----------

def views(names):
    """名字 → pictures_main 的参数，一次全部渲染"""
    run(f"{P}/tools/dev-probe.sh", f"{P}/app/test/pictures_main.swift", T, *[f"{n}={a}" for n, a in names.items()], stdout=subprocess.DEVNULL)


def window(name, *args):
    """打开程序，存一张窗口的截图（每个点两个像素）。返回截图和自检写下的内容"""
    d = f"{T}/{name}"; os.makedirs(d, exist_ok=True)
    run("perl", "-e", "alarm 60; exec @ARGV", APP, "--check", d, *args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return f"{d}/check.png", open(f"{d}/check.txt", encoding="utf-8").read()


# ---------- 自己画的示意图 ----------

def browser():
    for b in [os.environ.get("BROWSER", "")] + sorted(glob.glob(os.path.expanduser("~/Library/Caches/ms-playwright/chromium_headless_shell-*/*/chrome-headless-shell"))) + ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"]:
        if b and os.path.exists(b): return b
    sys.exit("没有找到 Chromium 内核的浏览器，用 BROWSER=路径 指定一个")


STYLE = f"""*{{margin:0;padding:0}} body{{background:transparent}} svg{{display:block;font-family:system-ui,-apple-system,"PingFang SC",sans-serif}}
text{{fill:{INK};font-size:15px}} .d{{fill:{DIM}}} .b{{font-weight:600}} .t{{font-size:17px;font-weight:600}} .s{{font-size:14px}} .m{{text-anchor:middle}} .e{{text-anchor:end}}
.line{{stroke:{DIM};stroke-width:1.5;fill:none}}"""


def draw(name, w, h, body):
    """一张深色卡片，四角透明，放在浅色和深色的网页上都行"""
    page = f"{T}/{name}.html"
    open(page, "w", encoding="utf-8").write(f'<!doctype html><meta charset="utf-8"><style>{STYLE}</style><svg width="{w}" height="{h}" viewBox="0 0 {w} {h}" xmlns="http://www.w3.org/2000/svg">'
        f'<defs><clipPath id="card"><rect x=".5" y=".5" width="{w - 1}" height="{h - 1}" rx="14"/></clipPath>'
        f'<marker id="to" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="9" markerHeight="9" markerUnits="userSpaceOnUse" orient="auto-start-reverse"><path d="M0,0L10,5L0,10z" fill="context-stroke"/></marker></defs>'
        f'<rect width="{w}" height="{h}" rx="14" fill="{BACK}"/><g clip-path="url(#card)">{body}</g><rect x=".75" y=".75" width="{w - 1.5}" height="{h - 1.5}" rx="13.5" fill="none" stroke="#fff" stroke-opacity=".16" stroke-width="1.5"/></svg>'
        '<script>for (const g of document.querySelectorAll("g.after")) { const b = g.previousElementSibling.getBBox(); g.setAttribute("transform", `translate(${b.x + b.width + 12},0)`) }</script>')
    run(browser(), "--headless", "--disable-gpu", "--hide-scrollbars", f"--user-data-dir={T}/profile-{name}", "--force-device-scale-factor=2", "--default-background-color=00000000",
        f"--window-size={w},{h}", f"--screenshot={OUT}/{name}.png", "file://" + page, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def text(x, y, s, c="", more=""): return f'<text x="{x}" y="{y}" class="{c}" {more}>{html.escape(s)}</text>'
def lines(x, y, ss, c="", step=20): return "".join(text(x, y + i * step, s, c) for i, s in enumerate(ss))
def arrow(d, color=DIM, more=""): return f'<path d="{d}" fill="none" stroke="{color}" stroke-width="2" marker-end="url(#to)" {more}/>'
def box(x, y, w, h, more=""): return f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="10" fill="#15181D" stroke="{FAINT}" {more}/>'


def person(x, foot, tall, color, legs=None, arms=0.10):
    """小火柴人，脚在 foot，身高 tall 像素。legs：下半身的颜色，不写就和上半身一样。arms：手离身体多远（占身高）"""
    t = tall
    return (f'<g stroke="{color}" stroke-width="{max(3, t * .035):.1f}" stroke-linecap="round" stroke-linejoin="round" fill="none"><path d="M{x},{foot - t * .84:.1f}V{foot - t * .5:.1f}'
            f'M{x - t * arms:.1f},{foot - t * .48:.1f}L{x - t * .075:.1f},{foot - t * .77:.1f}H{x + t * .075:.1f}L{x + t * arms:.1f},{foot - t * .48:.1f}"/><path stroke="{legs or color}" d="M{x - t * .07:.1f},{foot}L{x - t * .045:.1f},{foot - t * .5:.1f}H{x + t * .045:.1f}L{x + t * .07:.1f},{foot}"/></g>'
            f'<circle cx="{x}" cy="{foot - t * .92:.1f}" r="{t * .075:.1f}" fill="{color}"/>')


def concept(lang):
    """第三个人是怎么来的：画面是程序渲染的，这里只加标注"""
    zh = lang == "zh"; k = 1000 / 1920; dy = -40
    X, Y = (lambda x: round(x * k, 1)), (lambda y: round(y * k + dy, 1))
    def frame(x0, y0, x1, y1, c): return f'<rect x="{X(x0)}" y="{Y(y0)}" width="{(x1 - x0) * k:.1f}" height="{(y1 - y0) * k:.1f}" rx="12" fill="{c}" fill-opacity=".07" stroke="{c}" stroke-width="1.5" stroke-dasharray="6 5"/>'
    s = f'<image href="{T}/trio.png" x="0" y="{dy}" width="1000" height="562.5"/>'
    s += frame(345, 128, 645, 572, BLUE) + arrow(f"M{X(658)},{Y(400)}H{X(893)}", BLUE)
    s += frame(1200, 578, 1600, 902, ORANGE) + arrow(f"M{X(1187)},{Y(820)}H{X(1052)}", ORANGE)
    s += text(X(330), Y(340), "上半身" if zh else "upper body", "b e") + text(X(1615), Y(750), "下半身" if zh else "lower body", "b")
    names = [("舞者一的 avatar", "整个人跟着舞者一"), ("共同 avatar", "上半身跟舞者一，下半身跟舞者二"), ("舞者二的 avatar", "整个人跟着舞者二")] if zh else \
        [("Dancer 1's avatar", "follows dancer 1"), ("Shared avatar", "upper body: dancer 1, lower body: dancer 2"), ("Dancer 2's avatar", "follows dancer 2")]
    for x, (a, b) in zip((435, 954, 1490), names): s += text(X(x), 462, a, "t m") + text(X(x), 485, b, "s d m")
    return 1000, 508, s


def flow(lang):
    zh = lang == "zh"; y = 62
    s = '<defs><clipPath id="p1"><rect x="25" y="62" width="250" height="188" rx="10"/></clipPath><clipPath id="p2"><rect x="365" y="62" width="300" height="188" rx="10"/></clipPath></defs>'
    s += text(150, 38, "Kinect v2", "t m") + f'<g clip-path="url(#p1)"><image href="{T}/plain.png" x="-91" y="49" width="420" height="236.25"/></g>'
    s += text(515, 38, "Kinect 动捕" if zh else "Kinect-MoCap", "t m") + f'<g clip-path="url(#p2)"><image href="{T}/trio.png" x="321" y="56" width="346" height="194.6"/></g>'
    for x, w in ((25, 250), (365, 300)): s += f'<rect x="{x}" y="{y}" width="{w}" height="188" rx="10" fill="none" stroke="#fff" stroke-opacity=".18"/>'
    s += lines(150, 278, ["看着两位舞者", "彩色、深度、红外"] if zh else ["watches the two dancers", "colour, depth, infrared"], "s d m")
    s += lines(515, 278, ["Mac 版或 Windows 版", "算出两人的骨架，拼出共同 avatar"] if zh else ["on a Mac or a Windows PC", "tracks both dancers, builds the shared avatar"], "s d m")
    s += arrow("M285,156H354") + text(319, 144, "USB 3.0", "s d m")
    icons = ['<path d="M0,0H34V22H0zM17,22V29M9,29H25"/>', '<path d="M0,4V27H34V7H15L12,2H0z"/>', '<path d="M6,6H20V20H6zM14,14H34V28H14z"/>']
    rows = [("屏幕或投影", ["三个火柴人，可以全屏"]), ("录制文件夹", ["彩色、深度、红外、人体分割", "和骨架，以后能回放"]), ("TouchDesigner", ["三副骨架，实时", "OSC，端口 7000"])] if zh else \
        [("Screen or projector", ["three avatars, full screen"]), ("Recording folder", ["colour, depth, infrared", "and skeletons, for playback"]), ("TouchDesigner", ["three skeletons, live", "OSC, port 7000"])]
    for i, ((a, b), ic) in enumerate(zip(rows, icons)):
        top = 22 + i * 98; mid = top + 42
        s += box(742, top, 236, 84) + f'<g transform="translate(757,{mid - 14})" class="line">{ic}</g>'
        n = 1 + len(b); y0 = mid + 5 - (n - 1) * 10
        s += text(804, y0, a, "b") + "".join(text(804, y0 + 20 + j * 18, t, "d", 'style="font-size:12.5px"') for j, t in enumerate(b))
        s += arrow(f"M675,156C708,156 700,{mid} 733,{mid}")
    return 1000, 322, s


def setup(lang):
    zh = lang == "zh"
    s = text(28, 36, "一、接线" if zh else "1. Cables", "t")
    # 接线
    s += (f'<g transform="translate(70,74)"><rect width="150" height="34" rx="7" fill="#E9ECEF"/><circle cx="32" cy="17" r="9" fill="#22262C"/><circle cx="32" cy="17" r="4" fill="#59616C"/><circle cx="66" cy="17" r="4.5" fill="#59616C"/><circle cx="84" cy="17" r="4.5" fill="#59616C"/><circle cx="102" cy="17" r="4.5" fill="#59616C"/><path d="M58,34h34l6,12H52z" fill="#AEB6BF"/></g>')
    s += text(145, 146, "Kinect v2", "b m")
    s += arrow("M232,91H398") + text(315, 80, "Kinect 自带的线" if zh else "the Kinect's own cable", "s d m")
    s += '<g transform="translate(410,72)"><rect width="110" height="38" rx="8" fill="#343A43" stroke="#59616C"/><circle cx="18" cy="19" r="3.5" fill="#7BD88F"/></g>' + text(476, 96, "转接盒" if zh else "adapter", "b m")
    s += arrow("M465,150V120") + text(465, 170, "插电源" if zh else "wall power", "s d m")
    s += arrow("M532,91H748") + text(640, 80, "USB 3.0 线，直接插电脑" if zh else "USB 3.0, no hub or dock", "s d m")
    s += '<g transform="translate(766,58)" stroke="#AEB6BF" stroke-width="2" fill="#15181D"><rect x="14" width="112" height="70" rx="5"/><path d="M0,76H140L132,86H8z" fill="#343A43"/></g>' + person(808, 122, 46, BLUE) + person(836, 122, 44, BLUE, ORANGE) + person(864, 122, 42, ORANGE)
    s += text(836, 170, "电脑" if zh else "computer", "b m")
    s += f'<path d="M0,196H1000M590,196V520" stroke="{FAINT}" stroke-width="1.5"/>'
    # 侧面，按比例：一米 104 像素；深度相机上下约 60 度，这里朝下 5 度
    m, x0, g = 104, 118, 462; up, down = math.radians(25), math.radians(35); far = 4.45
    kx, ky = x0 + 12, g - m
    s += '<defs><clipPath id="side"><rect x="1" y="197" width="588" height="265"/></clipPath></defs>'
    s += f'<path clip-path="url(#side)" d="M{kx},{ky}L{kx + far * m},{ky - far * m * math.tan(up):.1f}V{ky + far * m * math.tan(down):.1f}z" fill="#8FB7D6" fill-opacity=".13"/>'
    s += text(28, 230, "二、Kinect 放多高、人站多远" if zh else "2. Height and distance", "t")
    s += f'<path d="M28,{g}H562" class="line"/><path d="M{x0},{g}V{ky + 8}" stroke="#59616C" stroke-width="5"/>'
    s += f'<g transform="translate({x0},{ky}) rotate(5)"><rect x="-16" y="-9" width="28" height="17" rx="4" fill="#E9ECEF"/><circle cx="10" cy="0" r="5" fill="#22262C"/></g>'
    s += text(x0 - 14, g - m * .5 + 5, "约 1 米" if zh else "about 1 m", "s e") + text(x0 + 2, ky - 22, "稍微朝下" if zh else "tilted down a little", "s d m")
    a, b = x0 + 2.5 * m, x0 + 3.5 * m
    s += f'<rect x="{a}" y="{g - 3}" width="{b - a}" height="6" rx="3" fill="{INK}"/>' + person((a + b) / 2 + 9, g - 3, 1.68 * m, ORANGE) + person((a + b) / 2 - 5, g - 3, 1.76 * m, BLUE)         # 侧面看，并排站的两个人是叠在一起的
    s += text((a + b) / 2, g + 26, "离 Kinect 2.5 到 3.5 米" if zh else "2.5 to 3.5 m from the Kinect", "m") + text((a + b) / 2, g + 46, "脚也要拍得到" if zh else "feet must be in view", "s d m")
    # 从上面看，按比例：一米 60 像素；左右约 70 度
    m, cx, cy = 58, 795, 262; h = math.radians(35); far = 3.95
    s += text(610, 230, "三、两个人并排站" if zh else "3. Side by side", "t")
    s += f'<path d="M{cx},{cy}L{cx - far * m * math.tan(h):.1f},{cy + far * m}H{cx + far * m * math.tan(h):.1f}z" fill="#8FB7D6" fill-opacity=".13"/>'
    w1, w2 = 2.5 * m * math.tan(h), 3.5 * m * math.tan(h)
    s += f'<path d="M{cx - w1:.1f},{cy + 2.5 * m}H{cx + w1:.1f}L{cx + w2:.1f},{cy + 3.5 * m}H{cx - w2:.1f}z" fill="#fff" fill-opacity=".10"/>'
    s += f'<rect x="{cx - 26}" y="{cy - 12}" width="52" height="14" rx="4" fill="#E9ECEF"/>' + text(cx + 38, cy + 1, "Kinect", "s d")
    for x, c in ((cx - 48, BLUE), (cx + 48, ORANGE)):
        y = cy + 3 * m; s += f'<ellipse cx="{x}" cy="{y}" rx="19" ry="8" fill="{c}" fill-opacity=".55"/><circle cx="{x}" cy="{y - 1}" r="7.5" fill="{c}"/>'
    s += f'<path d="M{cx - w1 + 3:.1f},{cy + 2.5 * m - 9}H{cx + w1 - 3:.1f}" class="line" marker-start="url(#to)" marker-end="url(#to)"/>' + text(cx, cy + 2.5 * m - 17, "约 3.5 米宽" if zh else "about 3.5 m wide", "s m")
    s += text(cx, g + 46, "不要一前一后互相挡住" if zh else "not one behind the other", "s d m")
    return 1000, 528, s


@functools.lru_cache
def bar_window(): return window("bar", "--demo", "--view", "0", "--ratio", "2:3", "--seconds", "4")


def controls(lang):
    zh = lang == "zh"; png, note = bar_window()
    bar = [float(v) for v in re.search(r"^bar=\(([^)]*)\)", note, re.M).group(1).split(",")]
    at = [[int(v) for v in c.split(",")] for c in re.search(r"controls=(\S+)", note).group(1).split(";")]
    wide, tall = (float(v) for v in re.search(r"window=\(([\d.]+), ([\d.]+)\)", note).groups())
    assert len(at) == 9, "按钮的个数变了，下面的说明也要跟着改"
    k = 952 / bar[2]; x0, y0 = 24, 54
    s = f'<defs><clipPath id="bar"><rect x="{x0}" y="{y0}" width="952" height="{bar[3] * k:.1f}" rx="10"/></clipPath></defs><g clip-path="url(#bar)"><image href="{png}" x="{x0 - bar[0] * k:.2f}" y="{y0 - (tall - bar[1] - bar[3]) * k:.2f}" width="{wide * k:.2f}" height="{tall * k:.2f}"/></g>'
    items = [("录制", "开始或停止，录的时候照常看画面", "R"), ("比例", "1:1、1:2、2:3", "Q W E"), ("上下互换", "换另一位舞者出上半身", "S"), ("画面", "三个火柴人、总览、骨骼、彩色……", "0–9"), ("骨骼", "在画面上叠加或隐藏骨骼", "B"),
             ("镜像", "左右翻转画面", "M"), ("回放", "打开以前的录制", ""), ("回到实时", "回到 Kinect 的画面", ""), ("全屏", "再按一次或按 Esc 退出", "F")] if zh else \
        [("Record", "start or stop; the live view goes on", "R"), ("Ratio", "1:1, 1:2 or 2:3", "Q W E"), ("Swap", "the other dancer moves the upper body", "S"), ("View", "avatars, overview, skeletons, colour …", "0–9"), ("Skeleton", "draw skeletons on top of the picture", "B"),
         ("Mirror", "flip the picture left to right", "M"), ("Play back", "open an earlier recording", ""), ("Live", "back to the Kinect", ""), ("Full screen", "press again or Esc to leave", "F")]
    for i, (c, (a, b, key)) in enumerate(zip(at, items)):
        x = x0 + (c[0] + c[2] / 2 - bar[0]) * k
        s += f'<path d="M{x:.1f},39V{y0 + (bar[1] + bar[3] - c[1] - c[3]) * k:.1f}" stroke="{DIM}" stroke-width="1.5"/><circle cx="{x:.1f}" cy="28" r="11.5" fill="{INK}"/><text x="{x:.1f}" y="33" class="m b" style="fill:{BACK};font-size:14px">{i + 1}</text>'
        col, line = i % 3, i // 3; X = 26 + col * 322; Y = 132 + line * 56
        s += f'<circle cx="{X + 11.5}" cy="{Y}" r="11.5" fill="{INK}"/><text x="{X + 11.5}" y="{Y + 5}" class="m b" style="fill:{BACK};font-size:14px">{i + 1}</text>' + text(X + 33, Y + 5, a, "b")
        kx = 0; s += '<g class="after">'
        for q in key.split():
            w = 24 if len(q) == 1 else 40
            s += f'<rect x="{kx:.1f}" y="{Y - 11}" width="{w}" height="22" rx="5" fill="#22262C" stroke="#59616C"/><text x="{kx + w / 2:.1f}" y="{Y + 5}" class="m" style="font-size:13px">{q}</text>'; kx += w + 5
        s += "</g>"
        s += text(X + 33, Y + 27, b, "d", 'style="font-size:13.5px"')
    return 1000, 292, s


def measured():
    """每个关节的中位误差，直接取自 docs/技术说明.md 的“测量结果”，图和文字永远一致"""
    t = open(f"{P}/docs/技术说明.md", encoding="utf-8").read(); t = t[t.index("## 测量结果"):]
    out = {}
    for name in ("全部 58 张", "头", "颈根", "肩", "肘", "腕", "膝", "踝"):
        out[name] = [float(v) for v in re.search(rf"^\| {name} \| ([\d.]+) / [\d.]+ \| ([\d.]+) / [\d.]+ \| ([\d.]+) / [\d.]+ \|$", t, re.M).groups()]
    for name in ("指尖", "脚尖", "胯"): out[name] = [float(v) for v in re.search(rf"{name} ([\d.]+) / ([\d.]+) / ([\d.]+)", t).groups()]
    return out


GRAY, AQUA, VIOLET = "#A3ACB8", "#00A888", "#9887EF"      # 图表专用，和蓝橙两位舞者区分开；后两个用色觉检查脚本验证过，微软用空心圈


def chart(lang):
    zh = lang == "zh"; d = measured()
    en = {"全部 58 张": "All joints", "头": "Head", "颈根": "Neck base", "肩": "Shoulders", "肘": "Elbows", "腕": "Wrists", "膝": "Knees", "踝": "Ankles", "指尖": "Fingertips", "脚尖": "Toes", "胯": "Hips"}
    left, right, top = 150, 956, 114; most = 11; X = lambda v: left + (right - left) * v / most
    def mark(kind, x, y):
        if kind == 0: return f'<circle cx="{x:.1f}" cy="{y}" r="6" fill="{BACK}" stroke="{BACK}" stroke-width="6"/><circle cx="{x:.1f}" cy="{y}" r="5" fill="{BACK}" stroke="{GRAY}" stroke-width="2"/>'
        if kind == 1: return f'<circle cx="{x:.1f}" cy="{y}" r="6" fill="{AQUA}" stroke="{BACK}" stroke-width="2"/>'
        return f'<path d="M{x:.1f},{y - 7.5}l7.5,7.5l-7.5,7.5l-7.5,-7.5z" fill="{VIOLET}" stroke="{BACK}" stroke-width="2"/>'
    s = text(28, 38, "骨架离照片上标出的关节有多远" if zh else "How far the skeleton is from the joints marked on the photos", "t")
    s += text(28, 61, "单位厘米，越靠左越准。图上是中位数：一半的误差比它小。" if zh else "Centimetres; further left is better. Medians: half of the errors are smaller than this.", "s d")
    a, b, c = ["微软 Kinect SDK 2.0", "Mac 版", "Windows 版"] if zh else ["Microsoft Kinect SDK 2.0", "Mac version", "Windows version"]
    s += mark(0, 35, 86) + text(49, 91, a, "s") + '<g class="after">' + mark(1, 19, 86) + text(33, 91, b, "s") + '<g class="after">' + mark(2, 19, 86) + text(33, 91, c, "s") + "</g></g>"
    rows = list(d); ys = {}; y = top + 31
    for i, n in enumerate(rows):
        if i == 1: y += 10
        if i == 8: y += 44
        ys[n] = y; y += 29
    bottom = y - 8
    for v in range(0, most + 1, 2): s += f'<path d="M{X(v):.1f},{top}V{bottom}" stroke="{FAINT}"/>' + text(f"{X(v):.1f}", bottom + 20, str(v), "s d m")
    s += text(right, bottom + 20, "厘米" if zh else "cm", "s d e")
    s += text(28, ys["指尖"] - 26, "下面三项不算在“全部关节”里。胯偏大，是因为标注的点和骨架里“胯”的定义不同。" if zh else "Not included in “All joints”. Hips are far off because the marked point and the skeleton's hip joint are defined differently.", "s d", f'style="paint-order:stroke;stroke:{BACK};stroke-width:6px"')
    for i, n in enumerate(rows):
        y, v = ys[n], d[n]
        if i == 0: s += f'<rect x="16" y="{y - 29}" width="968" height="44" rx="7" fill="#fff" fill-opacity=".055"/>'
        s += text(left - 18, y + 5, ("全部关节" if n.startswith("全部") else n) if zh else en[n], "e" + (" b" if i == 0 else ""))
        s += f'<path d="M{X(min(v)):.1f},{y}H{X(max(v)):.1f}" stroke="#59616C" stroke-width="2"/>'
        close = abs(v[1] - v[2]) < .18                     # 两个点几乎一样时上下错开，不互相盖住
        for kind in (0, 2, 1): s += mark(kind, X(v[kind]), y + (0 if not close or not kind else -6 if kind == 1 else 6))
        if i == 0:      # 只在总数这一行写数字，别的看刻度
            s += "".join(text(f"{X(q):.1f}", y - 12, f"{q:.1f}", "s b m") for q in v)
    return 1000, bottom + 40, s


# ---------- 徽标 ----------

def badge(name, left, right, color):
    """小徽标，文字宽度固定，任何电脑上看都一样"""
    size = lambda s: sum(11 if ord(c) > 255 else 6.6 for c in s)
    a, b = size(left) + 14, size(right) + 14
    open(f"{OUT}/{name}.svg", "w", encoding="utf-8").write(
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{a + b:.0f}" height="22" viewBox="0 0 {a + b:.0f} 22" role="img" aria-label="{left}：{right}"><title>{left}：{right}</title><clipPath id="r"><rect width="{a + b:.0f}" height="22" rx="4"/></clipPath>'
        f'<g clip-path="url(#r)"><path fill="#3B4048" d="M0,0h{a:.1f}v22H0z"/><path fill="{color}" d="M{a:.1f},0h{b + 1:.1f}v22H{a:.1f}z"/></g>'
        f'<g fill="#fff" font-family="-apple-system,\'Segoe UI\',\'PingFang SC\',\'Microsoft YaHei\',\'Noto Sans CJK SC\',sans-serif" font-size="11.5" text-anchor="middle"><text x="{a / 2:.1f}" y="15.2" textLength="{a - 14:.1f}">{left}</text>'
        f'<text x="{a + b / 2:.1f}" y="15.2" textLength="{b - 14:.1f}">{right}</text></g></svg>\n')


def main():
    os.makedirs(OUT, exist_ok=True); m = MOMENT
    if want("badge"):
        v = open(f"{P}/VERSION", encoding="utf-8").read().strip()
        for lang in ("", ".en"):
            zh = not lang
            badge("badge-version" + lang, "版本" if zh else "version", v + (" 测试版" if zh else " beta"), "#1976B8")
        badge("badge-mac", "macOS", "14+ · M1+", "#4A5260"); badge("badge-windows", "Windows", "10 / 11 · x64", "#4A5260"); badge("badge-kinect", "Kinect", "v2", "#A85B12"); badge("badge-osc", "TouchDesigner", "OSC", "#4A5260")
    if want("icon"): run("sips", "-s", "format", "png", "-Z", "256", f"{P}/app/icon.icns", "--out", f"{OUT}/icon.png", stdout=subprocess.DEVNULL)

    tiles = {"color": 5, "depth": 6, "infrared": 7, "index": 8, "sticks": 4, "3d": 9}
    need = {"trio": f"{m},0", "plain": f"{m},5,nostick", "overview": f"{m},1", "ratio-1-1": f"{m},0,0", "ratio-1-2": f"{m},0,1", "ratio-2-3": f"{m},0,2"}
    need.update({f"view-{n}": f"{CALM if n == 'sticks' else m},{i}" for n, i in tiles.items()})
    if want("how-it-works", "data-flow", "overview", *[f"view-{n}" for n in tiles], "ratio-1-1", "ratio-1-2", "ratio-2-3"): views(need)
    jobs = []
    pool = concurrent.futures.ThreadPoolExecutor(4)
    def do(name, f):
        if want(name): jobs.append(pool.submit(f))
    do("overview", lambda: ff("-i", f"{T}/overview.png", "-vf", "scale=1600:-2:flags=lanczos", "-q:v", "3", f"{OUT}/overview.jpg"))
    def people():
        views({"people": f"{CALM},2,nostick"}); ff("-i", f"{T}/people.png", "-vf", "crop=1600:900:120:60,scale=1280:-2:flags=lanczos", "-q:v", "3", f"{OUT}/people.jpg")
    do("people", people)
    def gif():            # 正好一遍舞（15.3 秒，每两帧取一帧，按真实速度放），头尾相接
        views({f"g{i:03d}": f"{(102 + i * 2) / 30:.4f},0" for i in range(229)})
        ff("-framerate", "15", "-i", f"{T}/g%03d.png", "-vf", "crop=1920:930:0:60,scale=880:-2:flags=lanczos,split[a][b];[a]palettegen=max_colors=48[p];[b][p]paletteuse=dither=none", f"{OUT}/three-avatars.gif")
    if "three-avatars" in WANT: jobs.append(pool.submit(gif))
    for n in tiles: do(f"view-{n}", lambda n=n: ff("-i", f"{T}/view-{n}.png", "-vf", "crop=1302:1080:309:0,scale=720:-2:flags=lanczos", "-q:v", "3", f"{OUT}/view-{n}.jpg"))
    for r in ("1-1", "1-2", "2-3"): do(f"ratio-{r}", lambda r=r: ff("-i", f"{T}/ratio-{r}.png", "-vf", "crop=1600:900:270:90,scale=800:-2:flags=lanczos", f"{OUT}/ratio-{r}.png"))
    if want("controls"): bar_window()
    for lang in ("zh", "en"):
        for name, f in (("how-it-works", concept), ("data-flow", flow), ("setup", setup), ("controls", controls), ("accuracy", chart)):
            do(name, lambda lang=lang, name=name, f=f: draw(name + ("" if lang == "zh" else ".en"), *f(lang)))
    def tutorial(): ff("-i", window("tutorial", "--demo", "--tutorial", "4", "--seconds", "5")[0], "-vf", "scale=1600:-2:flags=lanczos", f"{OUT}/tutorial.png")
    do("tutorial", tutorial)
    def playback():       # 先录一段演示，再回放它
        window("rec", "--demo", "--record", "--seconds", "14"); d = glob.glob(f"{T}/rec/recordings/*/")[0]
        ff("-i", window("play", "--play", d, "--view", "1", "--seconds", "7")[0], "-vf", "scale=1600:-2:flags=lanczos", "-q:v", "3", f"{OUT}/playback.jpg")
    do("playback", playback)
    for j in jobs: j.result()
    print("写进了", OUT)


try: main()
finally: shutil.rmtree(T, ignore_errors=True)
