#!/usr/bin/env python3
"""Generates installer/assets/app.ico, a PLACEHOLDER application icon.

The icon is a plain blue rounded square with a white envelope outline. It is
produced entirely by this script (standard library only) so that no opaque
binary of unknown origin is committed. Replace app.ico with proper artwork
before a public release; the installer picks up whatever app.ico is present.

Usage:  python3 installer/assets/make-icon.py
"""
import os
import struct
import zlib

SIZES = (16, 24, 32, 48, 64, 256)
BLUE = (0x1F, 0x5F, 0xA8, 0xFF)
WHITE = (0xFF, 0xFF, 0xFF, 0xFF)
CLEAR = (0, 0, 0, 0)


def render(size):
    """Returns a list of rows, each a list of RGBA tuples."""
    s = float(size)
    radius = s * 0.18
    left, right = s * 0.20, s * 0.80
    top, bottom = s * 0.30, s * 0.70
    stroke = max(1.0, s * 0.055)
    rows = []
    for y in range(size):
        row = []
        for x in range(size):
            px, py = x + 0.5, y + 0.5
            # Rounded-square background.
            cx = min(max(px, radius), s - radius)
            cy = min(max(py, radius), s - radius)
            if (px - cx) ** 2 + (py - cy) ** 2 > radius ** 2:
                row.append(CLEAR)
                continue
            colour = BLUE
            if left <= px <= right and top <= py <= bottom:
                on_border = (px - left < stroke or right - px < stroke or
                             py - top < stroke or bottom - py < stroke)
                # Envelope flap: two diagonals meeting at the centre.
                mid_x = s / 2.0
                flap_depth = (bottom - top) * 0.55
                span = mid_x - left
                flap_y = top + flap_depth * (1.0 - abs(px - mid_x) / span)
                on_flap = abs(py - flap_y) < stroke * 0.75
                if on_border or on_flap:
                    colour = WHITE
            row.append(colour)
        rows.append(row)
    return rows


def png_bytes(rows):
    size = len(rows)
    raw = b"".join(b"\x00" + b"".join(bytes(p) for p in row) for row in rows)

    def chunk(kind, data):
        body = kind + data
        return (struct.pack(">I", len(data)) + body
                + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF))

    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9))
            + chunk(b"IEND", b""))


def bmp_bytes(rows):
    """32-bit BGRA DIB as stored in .ico files (XOR bitmap + 1-bit AND mask)."""
    size = len(rows)
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    xor = b"".join(
        b"".join(bytes((p[2], p[1], p[0], p[3])) for p in row)
        for row in reversed(rows))
    mask_row_len = ((size + 31) // 32) * 4
    and_mask = b""
    for row in reversed(rows):
        bits = bytearray(mask_row_len)
        for x, p in enumerate(row):
            if p[3] == 0:
                bits[x // 8] |= 0x80 >> (x % 8)
        and_mask += bytes(bits)
    return header + xor + and_mask


def main():
    images = []
    for size in SIZES:
        rows = render(size)
        images.append((size, png_bytes(rows) if size >= 256 else bmp_bytes(rows)))
    out = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    for size, data in images:
        dim = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for _, data in images:
        out += data
    target = os.path.join(os.path.dirname(os.path.abspath(__file__)), "app.ico")
    with open(target, "wb") as handle:
        handle.write(out)
    print("Wrote %s (%d bytes, sizes: %s)" % (target, len(out), ", ".join(str(s) for s in SIZES)))


if __name__ == "__main__":
    main()
