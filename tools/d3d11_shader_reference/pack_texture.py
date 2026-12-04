#!/usr/bin/env python3
"""Pack a PNG as width/height (LE uint32) and bottom-first linear RGBA8 rows."""
import argparse
from pathlib import Path
import struct

from PIL import Image


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('destination', type=Path)
    args = parser.parse_args()
    with Image.open(args.source, formats=['PNG']) as source:
        if not (1 <= source.width <= 2048 and 1 <= source.height <= 2048):
            parser.error('texture extent must be within 2048×2048')
        data = source.convert('RGBA').transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes()
        with args.destination.open('xb') as stream:
            stream.write(struct.pack('<II', *source.size))
            stream.write(data)


if __name__ == '__main__':
    main()
