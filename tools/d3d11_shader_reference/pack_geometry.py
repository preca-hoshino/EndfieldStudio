#!/usr/bin/env python3
"""Pack a Unity validation mesh into the 1432 native reference input layout."""
import argparse
import json
import math
from pathlib import Path
import struct


def pack(mesh):
    positions = mesh['positions']
    indices = mesh['triangles']
    if not 1 <= len(positions) <= 65536 or not 3 <= len(indices) <= 1048576 or len(indices) % 3:
        raise ValueError('invalid mesh extent')
    if any(type(i) is not int or not 0 <= i < len(positions) for i in indices):
        raise ValueError('invalid triangle index')
    channels = [mesh.get(key) for key in ('colors', 'uv0', 'uv1', 'uv4')]
    if any(c is not None and len(c) != len(positions) for c in channels):
        raise ValueError('invalid channel length')
    vertices = bytearray()
    for i, p in enumerate(positions):
        values = [p[k] for k in 'xyz']
        for channel in channels:
            values.extend([channel[i].get(k, 0) for k in 'xyzw'] if channel is not None else [0] * 4)
        if not all(math.isfinite(v) for v in values):
            raise ValueError('non-finite vertex data')
        # Fixed non-skinned fixture: no weights or bone indices.
        vertices.extend(struct.pack('<23f4I', *values, *([0] * 8)))
    return vertices, struct.pack(f'<{len(indices)}I', *indices)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('mesh', type=Path)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    try:
        with args.mesh.open('rb') as stream:
            source = stream.read(8 * 1024 * 1024 + 1)
        if len(source) > 8 * 1024 * 1024:
            raise ValueError('mesh JSON exceeds 8 MiB')
        vertices, indices = pack(json.loads(source))
        for name, data in [('vertices.bin', vertices), ('indices.bin', indices)]:
            with (args.directory / name).open('xb') as stream:
                stream.write(data)
    except (OSError, ValueError, TypeError, KeyError, OverflowError, struct.error) as error:
        parser.error(str(error))


if __name__ == '__main__':
    main()
