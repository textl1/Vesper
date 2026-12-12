# Делает src\Jarvis.App\vesper.ico: тёмный круг + циановые кольца (дизайн из make_icon.py в Jarvis-App).
# Чистый stdlib (без PIL): рисует 256x256 с суперсемплированием, PNG пишет вручную.
import os
import struct
import zlib

CYAN = (39, 199, 255, 255)
DARK = (12, 18, 30, 255)
TRANSPARENT = (0, 0, 0, 0)


def draw256():
    size = 256
    px = []
    ss = 4  # суперсемплирование 4x4
    for y in range(size):
        row = []
        for x in range(size):
            r = g = b = a = 0
            for sy in range(ss):
                for sx in range(ss):
                    cx = x + (sx + 0.5) / ss - size / 2
                    cy = y + (sy + 0.5) / ss - size / 2
                    dist = (cx * cx + cy * cy) ** 0.5
                    if 108 <= dist <= 116 or 42 <= dist <= 54 or dist <= 20:
                        c = CYAN
                    elif dist <= 116:
                        c = DARK
                    else:
                        c = TRANSPARENT
                    r += c[0]; g += c[1]; b += c[2]; a += c[3]
            n = ss * ss
            row.append((r // n, g // n, b // n, a // n))
        px.append(row)
    return px


def resize(px, dst):
    src = len(px)
    step = src / dst
    out = []
    for y in range(dst):
        row = []
        y0, y1 = int(y * step), max(int((y + 1) * step), int(y * step) + 1)
        for x in range(dst):
            x0, x1 = int(x * step), max(int((x + 1) * step), int(x * step) + 1)
            r = g = b = a = cnt = 0
            for yy in range(y0, min(y1, src)):
                for xx in range(x0, min(x1, src)):
                    c = px[yy][xx]
                    r += c[0]; g += c[1]; b += c[2]; a += c[3]; cnt += 1
            row.append((r // cnt, g // cnt, b // cnt, a // cnt))
        out.append(row)
    return out


def png_bytes(px):
    h = len(px)
    w = len(px[0])
    raw = b""
    for row in px:
        raw += b"\x00" + b"".join(bytes(p) for p in row)

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    out = os.path.join(root, "src", "Jarvis.App", "vesper.ico")
    big = draw256()
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = []
    for s in sizes:
        img = big if s == 256 else resize(big, s)
        images.append((s, png_bytes(img)))
    offset = 6 + 16 * len(images)
    blob = struct.pack("<HHH", 0, 1, len(images))
    for s, data in images:
        wh = 0 if s >= 256 else s
        blob += struct.pack("<BBBBHHII", wh, wh, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for _, data in images:
        blob += data
    with open(out, "wb") as f:
        f.write(blob)
    print("vesper.ico готов:", out, len(blob), "байт")


if __name__ == "__main__":
    main()
