#!/usr/bin/env python3
"""Convert a top-down 32x32 RGBA8 D3D11 fixture readback to a linear PNG."""
import argparse
from pathlib import Path
import struct
import zlib


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--flip-y", action="store_true", help="Reverse row order to align a vertically mirrored fixture")
    args = parser.parse_args()
    with args.source.open("rb") as stream:
        data = stream.read(4097)
    if len(data) != 4096:
        parser.error("expected exactly 4096 RGBA bytes")
    rows = [b"\0" + data[i:i + 128] for i in range(0, 4096, 128)]
    if args.flip_y:
        rows.reverse()

    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))

    png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 32, 32, 8, 6, 0, 0, 0))
           + chunk(b"IDAT", zlib.compress(b"".join(rows))) + chunk(b"IEND", b""))
    with args.destination.open("xb") as stream:
        stream.write(png)


if __name__ == "__main__":
    main()
