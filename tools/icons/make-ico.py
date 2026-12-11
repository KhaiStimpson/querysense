"""Builds an .ico from PNG files without re-encoding them (each image is stored as PNG data).

Usage: python tools/icons/make-ico.py OUT.ico IN-16.png IN-32.png IN-48.png IN-256.png
The Sagaro standard (section 11) builds product .ico files from the 16, 32, 48 and 256 px PNGs in
sagaro-site/brand/icons, using the -small variants at 16 and 32 px.
"""
import struct
import sys


def png_size(data: bytes) -> tuple[int, int]:
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("not a PNG")
    return struct.unpack(">II", data[16:24])


def main(out: str, inputs: list[str]) -> None:
    images = [open(p, "rb").read() for p in inputs]
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    for data in images:
        w, h = png_size(data)
        entries += struct.pack("<BBBBHHII", w % 256, h % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    with open(out, "wb") as f:
        f.write(header + entries + b"".join(images))


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2:])
