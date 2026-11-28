#!/usr/bin/env python3
"""Draws the application icon (blue rounded square with a small network tree) as PNG and multi-size ICO."""
import pathlib
import struct
import zlib

NODES = [(0.5, 0.27, 0.12), (0.24, 0.73, 0.11), (0.5, 0.73, 0.11), (0.76, 0.73, 0.11)]


def white(u, v):
    if any(abs(u - cx) <= r and abs(v - cy) <= r * 0.85 for cx, cy, r in NODES):
        return True
    w = 0.028
    return (
        (abs(u - 0.5) <= w and 0.27 <= v <= 0.73)
        or (abs(v - 0.50) <= w and 0.24 - w <= u <= 0.76 + w)
        or ((abs(u - 0.24) <= w or abs(u - 0.76) <= w) and 0.50 <= v <= 0.73)
    )


def png(size):
    pixels = bytearray()
    radius = size * 0.22
    samples = 4
    for y in range(size):
        pixels.append(0)
        for x in range(size):
            r = g = b = hits = 0
            for j in range(samples):
                for i in range(samples):
                    fx, fy = x + (i + 0.5) / samples, y + (j + 0.5) / samples
                    cx = min(max(fx, radius), size - radius)
                    cy = min(max(fy, radius), size - radius)
                    if (fx - cx) ** 2 + (fy - cy) ** 2 > radius * radius:
                        continue
                    hits += 1
                    if white(fx / size, fy / size):
                        r, g, b = r + 255, g + 255, b + 255
                    else:
                        t = fy / size
                        r, g, b = r + int(10 + 10 * t), g + int(120 - 30 * t), b + int(215 - 45 * t)
            if hits:
                pixels += bytes((r // hits, g // hits, b // hits, 255 * hits // (samples * samples)))
            else:
                pixels += bytes(4)

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(bytes(pixels), 9)) + chunk(b"IEND", b"")


def main():
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = [png(s) for s in sizes]
    icon = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    for size, data in zip(sizes, images):
        icon += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    icon += b"".join(images)
    assets = pathlib.Path(__file__).resolve().parent.parent / "src" / "FieldNetworkAssistant.App" / "Assets"
    assets.mkdir(parents=True, exist_ok=True)
    (assets / "app.ico").write_bytes(icon)
    (assets / "app.png").write_bytes(images[-1])
    print(f"{assets / 'app.ico'}: {len(icon)} bytes")


if __name__ == "__main__":
    main()
