#!/usr/bin/env python3
"""开发用：把 Mac 版的零件测试（app/test）重跑一遍，和 app/test/expected 里上次认可的结果逐行比较，大约两分钟。
  tools/test-mac.py <录制文件夹>              只读这份录制；app/test/expected 是用作者的录制存的，换了录制先用 --accept 存自己的标准
  tools/test-mac.py <录制文件夹> --accept     看过没有问题，把这次的结果存成新的标准
环境变量 ONLY="osc rest" 只跑名字里带这些字的
骨架线索来自系统的 Vision，换了 macOS 版本以后结果会变一点，要自己看变好还是变坏。
  tools/test-mac.py <录制文件夹> --app        再把做好的“Kinect 动捕.app”自检一遍（按键、按钮、菜单、录制、教程），多两分钟；这时别碰键盘鼠标"""
import difflib, json, os, re, subprocess, sys, tempfile, time
from concurrent.futures import ThreadPoolExecutor
P = os.path.dirname(os.path.dirname(os.path.abspath(__file__))); B = os.path.expanduser('~/Library/Caches/Kinect-MoCap/build/'); W = P + '/app/test/expected/'
R = os.path.abspath(sys.argv[1]); accept = '--accept' in sys.argv; temp = tempfile.TemporaryDirectory(prefix='kinect-mac-'); T = temp.name
for d in ('crowd', 'ratio', 'views', 'dance', 'ok', 'ticks'): os.mkdir(T + '/' + d)
jobs = {
    'track_normal': ['track', 'normal'], 'track_cross': ['track', 'crossing'], 'sides_real': ['sides', 'real', R, '200'], 'sides_late': ['sides', 'late'], 'sides_late_cross': ['sides', 'late', 'crossing'],
    'crowd4': ['crowd', T + '/crowd', '4'], 'crowd6': ['crowd', T + '/crowd', '6'], 'assoc_a': ['assoc', '0', '60'], 'assoc_b': ['assoc', '115', '165'],
    'nodepth': ['nodepth'], 'hands': ['hands'], 'avatar': ['avatar'], 'lead': ['lead'], 'fixes': ['fixes'], 'ratio1': ['ratio', T + '/ratio', '1'], 'ratio2': ['ratio', T + '/ratio', '2'],
    'views2': ['views', T + '/views', '2'], 'views1': ['views', T + '/views', '1'], 'rest': ['rest'], 'osc': ['osc', '7198', T + '/osc.txt'], 'dance': ['dance', T + '/dance'], 'lr': ['lr', R, '620', '660'],
    'thumb': ['thumb', '9', '17'], 'thumb_cross': ['thumb', '30', '36', 'crossing'], 'thumb_real': ['thumb', R, '1038', '1381']}
late = {'rec': (['rec', T + '/ok', '4'], ['error: nil', 'paused stays true', 'seek pos 1.0', '暂停后走一帧 true 退一帧 true']), 'disk': (['disk', T + '/ok', '5'], ['错误 无 视频 正常', 'complete = 1', '能打开'])}          # 看时间的单独跑，没有固定答案，但是这些话一定要有
if subprocess.run([P + '/tools/dev-probe.sh', 'core']).returncode: sys.exit(1)
for n in sorted({c[0] for c in jobs.values()} | set(late) | {'ticks'}):
    if subprocess.run([P + '/tools/dev-probe.sh', 'build', '%s/app/test/%s_main.swift' % (P, n)]).returncode: sys.exit('编译失败 ' + n)


def plain(s):          # 去掉每次都不一样的耗时和临时路径
    s = re.sub(r'(median|p95|中位|最大|平均)( *)[\d.]+(?= *(ms|毫秒|微秒|p95|floor|,|$))', r'\1\2…', s.replace(T, '<临时>'), flags=re.M)
    return re.sub(r'收到 \d+ 包', '收到 … 包', re.sub(r'[\d.]+ 秒后', '… 秒后', re.sub(r'p95 [\d.]+', 'p95 …', s)))


def run(n, c):
    t = time.time()
    try: r = subprocess.run([B + c[0] + '_main'] + c[1:], env=dict(os.environ, KINECT_MOCAP_SHADERS=P + '/app/Shaders'), capture_output=True, text=True, timeout=180); out, code = r.stdout + r.stderr, r.returncode
    except subprocess.TimeoutExpired: out, code = '', '超时'
    return n, code, time.time() - t, plain('\n'.join(l for l in out.split('\n') if 'FBBA' not in l))


only = os.environ.get('ONLY', '').split()
if only:
    jobs = {k: v for k, v in jobs.items() if any(w in k for w in only)}; late = {k: v for k, v in late.items() if any(w in k for w in only)}
bad = 0
def judge(n, code, used, out, must=None):
    global bad; f = W + n + '.txt'; diff = []; fixed = must is None
    if must: diff = ['- 应该有：' + w for w in must if w not in out]
    elif fixed and accept: os.makedirs(W, exist_ok=True); open(f, 'w', encoding='utf-8').write(out)
    elif fixed and not os.path.exists(f): diff = ['还没有存过标准结果。看过没有问题，就加 --accept 存下来：'] + out.strip().split('\n')
    elif fixed: diff = [l for l in difflib.unified_diff(plain(open(f, encoding='utf-8').read()).split('\n'), out.split('\n'), lineterm='', n=0) if l[:1] in '+-' and l[:3] not in ('+++', '---')]
    ok = code == 0 and not diff; bad += not ok
    print('%s %-17s %3.0f 秒　%s' % ('✓' if ok else '✗', n, used, '退出码 %s' % code if code else '和标准不同：' if diff else out.strip().split('\n')[-1][:130]), flush=True)
    for l in diff[:6]: print('      ' + l[:200])


with ThreadPoolExecutor(3) as p:
    for r in p.map(lambda n: run(n, jobs[n]), jobs): judge(*r)
for n in late: judge(*run(n, late[n][0]), must=late[n][1])
made = sorted(d for d in os.listdir(T + '/ok') if os.path.exists(T + '/ok/' + d + '/depth.u16'))
if made: judge(*run('ticks', ['ticks', T + '/ok/' + made[0], T + '/ticks/rec']), must=['没配上 0，配错 0'])
if '--app' in sys.argv:
    t = time.time(); d = T + '/app'; os.mkdir(d); log = ''
    try: code = subprocess.run([P + '/Kinect 动捕.app/Contents/MacOS/KinectMoCap', '--demo', '--check', d, '--drive'], capture_output=True, timeout=400).returncode
    except subprocess.TimeoutExpired: code = '超时'
    if os.path.exists(d + '/drive.txt'): log = open(d + '/drive.txt', encoding='utf-8').read()
    for l in log.split('\n'):
        if l[:1] == '✗' or '没测' in l: print('      ' + l[:200])
    last = max((x for x in os.listdir(d + '/recordings') if x[:1] != '.'), default='') if os.path.isdir(d + '/recordings') else ''          # 正在录的时候退出的那一份
    whole = bool(last) and json.load(open('%s/recordings/%s/session.json' % (d, last), encoding='utf-8')).get('complete') is True
    said = [l for l in log.split('\n') if '项正常' in l or '项不对' in l] or ['没有写出结果']
    judge('app', code, time.time() - t, said[0] + ('，录到一半退出也存完整了' if whole else '，录到一半退出的那份不完整'), must=['项正常', '也存完整了'])
print('全部通过' if not bad else '%d 项不对' % bad); sys.exit(1 if bad else 0)
