#!/usr/bin/env python3
"""查看“Kinect 动捕”发出的骨架数据。TouchDesigner 收不到数据时用它排查：这里能收到，说明程序在正常发送。

用法：python3 osc-monitor.py [端口，默认 7000] [--seconds 秒数] [--dump 文件.jsonl]
注意：同一个端口同一时间只能由一个程序接收，先关掉 TouchDesigner 里的 OSC In，或者换一个端口。
"""
import argparse, json, socket, struct, time


def messages(data):
    """逐条解出 (地址, 数值)。"""
    if data[:8] == b"#bundle\0":
        i = 16
        while i + 4 <= len(data):
            n = struct.unpack(">i", data[i:i + 4])[0]
            yield from messages(data[i + 4:i + 4 + n])
            i += 4 + n
        return
    end = data.index(b"\0")
    address, i = data[:end].decode(), (end + 4) & ~3
    end = data.index(b"\0", i)
    tags, i = data[i + 1:end].decode(), (end + 4) & ~3
    for t in tags:
        yield address, struct.unpack({"f": ">f", "i": ">i"}[t], data[i:i + 4])[0]
        i += 4


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("port", nargs="?", type=int, default=7000)
    a.add_argument("--seconds", type=float, default=0, help="运行多久后退出，0 = 一直运行")
    a.add_argument("--dump", help="把每一帧的全部通道写成 jsonl")
    o = a.parse_args()
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 21)
    s.bind(("", o.port)); s.settimeout(0.5)
    out = open(o.dump, "w") if o.dump else None
    now, last, frames, packets, size, biggest = {}, None, 0, 0, 0, 0
    begin = shown = time.time()
    print(f"正在监听端口 {o.port}…", flush=True)
    while not o.seconds or time.time() - begin < o.seconds:
        try:
            data, _ = s.recvfrom(65536)
        except socket.timeout:
            data = b""
        if data:
            packets += 1; size += len(data); biggest = max(biggest, len(data))
            new = dict(messages(data)); now.update(new)
            if new.get("/frame", last) != last:       # 每帧最后一个包。没有画面时也会来一声“没有人”，帧号不变，不算
                frames += 1; last = new["/frame"]
                if out: out.write(json.dumps(now) + "\n")
        t = time.time()
        if t - shown > 1:
            g = lambda k: now.get(k, 0)
            print(f"{frames / (t - shown):5.1f} 帧/秒  {len(now)} 个通道  {packets} 包  最大 {biggest} 字节  {size / 1024 / (t - shown):.0f} KB/秒  "
                  f"模式 {g('/ratio/dancers'):.0f}:{g('/ratio/avatars'):.0f}  在场 {g('/p1/active'):.0f}{g('/p2/active'):.0f}{g('/p3/active'):.0f}  "
                  f"p1 头部 ({g('/p1/head:tx'):.2f}, {g('/p1/head:ty'):.2f}, {g('/p1/head:tz'):.2f}) 米" if now else "还没有收到数据", flush=True)
            frames = packets = size = 0; shown = t
    if out: out.close()


if __name__ == "__main__":
    try: main()
    except KeyboardInterrupt: pass
