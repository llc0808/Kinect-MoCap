#!/usr/bin/env python3
"""检查说明文档：链接和标题对不对得上，图片在不在、有没有文字说明，有没有多余的图片。几秒钟，不联网。
  tools/check-docs.py [文件夹]      默认就是这个项目；网址只列出来有几个，不去打开"""
import html, os, re, sys, unicodedata
from urllib.parse import unquote
D = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SKIP = {'.git', 'recordings', 'calibration', 'research', 'licenses', 'local', 'node_modules', '__pycache__'}


def slug(t):          # GitHub 给标题起锚点的规则：小写，去掉标点，空格变成 -
    t = re.sub(r'<[^>]+>', '', re.sub(r'!?\[([^\]]*)\]\([^)]*\)', r'\1', t)).replace('`', '').strip().lower()
    return ''.join('-' if c == ' ' else c for c in t if c in ' -_' or c.isalnum() or unicodedata.category(c)[0] in 'LMN')


def prose(p):          # 代码块里的字不算
    return re.sub(r'^```.*?^```', '', open(p, encoding='utf-8').read(), flags=re.M | re.S)


def anchors(p):
    out = {}; names = []
    for t in re.findall(r'^#{1,6} (.+)$', prose(p), re.M):
        s = slug(t); n = out.get(s, 0); out[s] = n + 1; names.append(s + ('-%d' % n if n else ''))
    return set(names)


bad = links = sites = 0; used = set()
def wrong(p, t, why):
    global bad; bad += 1; print('✗ %s → %s　%s' % (os.path.relpath(p, D), t, why))


for r, ds, fs in os.walk(D):
    ds[:] = sorted(d for d in ds if d not in SKIP and not d.endswith('.app'))
    for f in sorted(fs):
        if not f.endswith('.md') or f.startswith('._'): continue
        p = os.path.join(r, f); s = prose(p)
        found = [(a, t, True) for a, t in re.findall(r'!\[([^\]]*)\]\(([^)\s]+)\)', s)] + [(None, t, False) for t in re.findall(r'(?<!!)\[(?:[^\[\]]|!\[[^\]]*\]\([^)]*\)|\[[^\]]*\])*\]\((<[^>]+>|(?:[^()\s]|\([^()]*\))+)\)', s)]
        for tag in re.findall(r'<(?:img|a|source)\b[^>]*>', s):
            m = re.search(r'\b(?:src|href|srcset)="([^"]*)"', tag); a = re.search(r'\balt="([^"]*)"', tag)
            if m: found.append((a and a[1], html.unescape(m[1]), tag.startswith('<img')))
        for alt, t, image in found:
            links += 1; t = t.strip('<>')
            if image and not (alt or '').strip(): wrong(p, t, '图片没有文字说明')
            if re.match(r'[a-z]+:', t): sites += 1; continue
            path, _, a = t.partition('#'); q = os.path.normpath(os.path.join(r, unquote(path))) if path else p
            if not os.path.exists(q): wrong(p, t, '文件不存在'); continue
            if image: used.add(q)
            if a and q.endswith('.md') and unquote(a) not in anchors(q): wrong(p, t, '没有这个标题')
images = os.path.join(D, 'docs', 'images')
for f in sorted(os.listdir(images)) if os.path.isdir(images) else []:
    if not f.startswith('.') and os.path.join(images, f) not in used: wrong(os.path.join(images, f), '', '没有哪一页用到这张图')
print('%d 个链接和图片（其中 %d 个是网址，没有打开），%s' % (links, sites, '都对得上' if not bad else '%d 个不对' % bad)); sys.exit(1 if bad else 0)
