"""Draws WinBlip's icons (a speech bubble on a blue tile) with no dependencies.

    python scripts/make-icons.py

Writes src/WinBlip/Assets/winblip.ico and winblip-unread.ico (same, with a badge).
"""
import math, struct, zlib, os

def render(size, badge):
    ss = 4                                  # supersample for smooth edges
    n = size * ss
    out = bytearray(size * size * 4)
    acc = [[0.0, 0.0, 0.0, 0.0] for _ in range(size * size)]

    def rrect(x, y, x0, y0, x1, y1, r):
        cx = min(max(x, x0 + r), x1 - r); cy = min(max(y, y0 + r), y1 - r)
        return (x - cx) ** 2 + (y - cy) ** 2 <= r * r

    for py in range(n):
        for px in range(n):
            x = (px + 0.5) / n; y = (py + 0.5) / n
            col = None
            if rrect(x, y, 0.03, 0.03, 0.97, 0.97, 0.22):
                t = y
                col = (int(64 + (10 - 64) * t), int(160 + (110 - 160) * t), int(255 + (240 - 255) * t), 255)
                # bubble body + tail
                body = rrect(x, y, 0.20, 0.24, 0.80, 0.66, 0.20)
                tail = (0.30 <= x <= 0.48) and (0.60 <= y <= 0.80) and (y - 0.60) <= (0.48 - x) * 1.25 + 0.02 and x >= 0.30 + (y - 0.62) * 0.15
                if body or tail:
                    col = (255, 255, 255, 255)
            if badge:
                d = math.hypot(x - 0.76, y - 0.24)
                if d <= 0.22: col = (255, 255, 255, 255) if d > 0.17 else (255, 59, 48, 255)
            if col:
                a = acc[(py // ss) * size + (px // ss)]
                a[0] += col[0]; a[1] += col[1]; a[2] += col[2]; a[3] += 1
    for i, a in enumerate(acc):
        if a[3]:
            out[i*4:i*4+4] = bytes((int(a[0]/a[3]), int(a[1]/a[3]), int(a[2]/a[3]), int(255 * a[3] / (ss*ss))))
    return bytes(out)

def png(size, rgba):
    def chunk(t, d): return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)
    raw = b"".join(b"\x00" + rgba[y*size*4:(y+1)*size*4] for y in range(size))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")

def ico(path, badge):
    sizes = [16, 20, 24, 32, 48, 64, 256]
    images = [png(s, render(s, badge)) for s in sizes]
    head = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    entries = b""
    for s, img in zip(sizes, images):
        entries += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(img), offset)
        offset += len(img)
    with open(path, "wb") as f: f.write(head + entries + b"".join(images))

here = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "WinBlip", "Assets")
ico(os.path.join(here, "winblip.ico"), False)
ico(os.path.join(here, "winblip-unread.ico"), True)
print("icons written")
