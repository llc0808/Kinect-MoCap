#!/usr/bin/env python3
"""画程序图标：深色圆角方块上三个火柴人（左蓝、中间上蓝下橙、右橙）。不用外部库。
用法：tools/make-icon.py    写出 windows/src/ui/icon.ico 和 app/icon.icns"""
import os, struct, subprocess, sys, tempfile, zlib
from multiprocessing import Pool
P = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BLUE, ORANGE = (64, 194, 255), (255, 158, 56)


def d2(px, py, a, b):
    dx, dy = b[0] - a[0], b[1] - a[1]
    t = max(0.0, min(1.0, ((px - a[0]) * dx + (py - a[1]) * dy) / (dx * dx + dy * dy)))
    return (a[0] + t * dx - px) ** 2 + (a[1] + t * dy - py) ** 2


def figure(cx, upper, lower, hands, feet):
    neck, hip, sh = (cx, 0.385), (cx, 0.585), (cx, 0.41)
    return [((cx, 0.285), None, upper), (neck, hip, upper)] + [(sh, (cx + x, y), upper) for x, y in hands] + [(hip, (cx + x, y), lower) for x, y in feet]


SHAPES = figure(0.215, BLUE, BLUE, [(-0.115, 0.235), (0.115, 0.235)], [(-0.075, 0.83), (0.075, 0.83)]) \
    + figure(0.5, BLUE, ORANGE, [(-0.125, 0.40), (0.125, 0.40)], [(-0.075, 0.83), (0.075, 0.83)]) \
    + figure(0.785, ORANGE, ORANGE, [(-0.11, 0.24), (0.12, 0.53)], [(-0.09, 0.82), (0.05, 0.835)])


def row(a):
    """一行像素，直通 alpha 的 BGRA。margin：四周留的空，corner：圆角（都以边长为 1）"""
    size, y0, margin, corner = a
    ss = 2 if size > 300 else 4
    r = max(0.026 * size, 0.95) / size
    out = bytearray()
    for x0 in range(size):
        s = [0, 0, 0, 0]
        for k in range(ss * ss):
            x = ((x0 + (k % ss + 0.5) / ss) / size - margin) / (1 - 2 * margin)
            y = ((y0 + (k // ss + 0.5) / ss) / size - margin) / (1 - 2 * margin)
            ex, ey = max(corner - x, x - 1 + corner, 0), max(corner - y, y - 1 + corner, 0)
            if ex * ex + ey * ey > corner * corner:
                continue
            c = (34 - 12 * y, 36 - 12 * y, 44 - 14 * y)
            for p, q, col in SHAPES:
                if (x - p[0]) ** 2 + (y - p[1]) ** 2 <= (0.06 + r * 0.15) ** 2 if q is None else d2(x, y, p, q) <= r * r:
                    c = col
            for i in range(3):
                s[i] += c[i]
            s[3] += 1
        out += bytes((round(s[2] / s[3]), round(s[1] / s[3]), round(s[0] / s[3]), round(255 * s[3] / (ss * ss)))) if s[3] else bytes(4)
    return bytes(out)


def png(size, rows):
    raw = b''.join(b'\0' + bytes(v for i in range(0, len(r), 4) for v in (r[i + 2], r[i + 1], r[i], r[i + 3])) for r in rows)
    ch = lambda t, d: struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d))
    return b'\x89PNG\r\n\x1a\n' + ch(b'IHDR', struct.pack('>IIBBBBB', size, size, 8, 6, 0, 0, 0)) + ch(b'IDAT', zlib.compress(raw, 9)) + ch(b'IEND', b'')


def dib(size, rows):
    """小尺寸在 .ico 里存成位图：自下而上，后面跟一层 1 位的透明"""
    mask = bytearray()
    for r in reversed(rows):
        bits = bytearray((size + 31) // 32 * 4)
        for x in range(size):
            if r[x * 4 + 3] == 0:
                bits[x // 8] |= 0x80 >> x % 8
        mask += bits
    body = b''.join(reversed(rows)) + bytes(mask)
    return struct.pack('<IiiHHIIiiII', 40, size, 2 * size, 1, 32, 0, len(body), 0, 0, 0, 0) + body


if __name__ == '__main__':
    with Pool() as pool:
        draw = lambda size, margin, corner: pool.map(row, [(size, y, margin, corner) for y in range(size)], 8)
        sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
        images = [png(n, draw(n, 0, 0.2)) if n == 256 else dib(n, draw(n, 0, 0.2)) for n in sizes]
        head, at = struct.pack('<HHH', 0, 1, len(sizes)), 6 + 16 * len(sizes)
        for n, d in zip(sizes, images):
            head += struct.pack('<BBBBHHII', n % 256, n % 256, 0, 0, 1, 32, len(d), at)
            at += len(d)
        open(P + '/windows/src/ui/icon.ico', 'wb').write(head + b''.join(images))
        # Mac：图标四周要留约 10% 的空
        with tempfile.TemporaryDirectory() as t:
            os.mkdir(t + '/icon.iconset')
            for n in (16, 32, 64, 128, 256, 512, 1024):
                data = png(n, draw(n, 0.0977, 0.225))
                for name in ('icon_%dx%d.png' % (n, n), 'icon_%dx%d@2x.png' % (n // 2, n // 2)):
                    if '64x64.' not in name and '1024x' not in name and '8x8@' not in name:
                        open(t + '/icon.iconset/' + name, 'wb').write(data)
            subprocess.run(['iconutil', '-c', 'icns', t + '/icon.iconset', '-o', P + '/app/icon.icns'], check=True)
    print('写好了 windows/src/ui/icon.ico 和 app/icon.icns')
