"""Normalize binary FBX units without changing geometry, skinning or animation.

Only the two double properties at GlobalSettings/Properties70/P are patched.
Example: python tools/set_fbx_units.py --root ExtractedAssets/Characters --scale 100
"""

import argparse
import hashlib
import json
import math
import mmap
import os
from pathlib import Path
import shutil
import struct
import tempfile


MAGIC = b"Kaydara FBX Binary  \x00\x1a\x00"
TARGETS = {"UnitScaleFactor", "OriginalUnitScaleFactor"}


class FbxUnits:
    def __init__(self, data):
        self.data = data
        if len(data) < 27 or data[:23] != MAGIC:
            raise ValueError("Expected a binary FBX header")
        self.version = struct.unpack_from("<I", data, 23)[0]
        if not 6000 <= self.version <= 8000:
            raise ValueError(f"Unsupported FBX version {self.version}")
        self.wide = self.version >= 7500
        self.header_size = 25 if self.wide else 13
        self.visited = 0

    def require(self, offset, size, limit):
        if offset < 0 or size < 0 or offset > limit - size or limit > len(self.data):
            raise ValueError("FBX node/property exceeds its containing extent")

    def nodes(self, offset, limit):
        while offset < limit:
            self.require(offset, self.header_size, limit)
            if self.data[offset:offset + self.header_size] == bytes(self.header_size):
                return
            self.visited += 1
            if self.visited > 1_000_000:
                raise ValueError("FBX node count exceeds the read limit")
            end, count, length, name_size = struct.unpack_from("<QQQB" if self.wide else "<IIIB", self.data, offset)
            start = offset + self.header_size
            self.require(start, name_size, limit)
            name = self.data[start:start + name_size].decode("utf-8", errors="strict")
            properties = start + name_size
            self.require(properties, length, limit)
            children = properties + length
            if end <= offset or end < children or end > limit or count > 1_000_000:
                raise ValueError("Invalid FBX node dimensions")
            yield name, properties, count, children, end
            offset = end

    def properties(self, offset, count, limit):
        result = []
        widths = {"Y": ("h", 2), "C": ("?", 1), "I": ("i", 4), "F": ("f", 4),
                  "D": ("d", 8), "L": ("q", 8)}
        for _ in range(count):
            self.require(offset, 1, limit)
            kind = chr(self.data[offset])
            offset += 1
            value_offset = offset
            if kind in widths:
                code, width = widths[kind]
                self.require(offset, width, limit)
                value = struct.unpack_from("<" + code, self.data, offset)[0]
                offset += width
            elif kind in ("S", "R"):
                self.require(offset, 4, limit)
                size = struct.unpack_from("<I", self.data, offset)[0]
                offset += 4
                self.require(offset, size, limit)
                if kind == "S" and size > 1_000_000:
                    raise ValueError("FBX property string exceeds the read limit")
                value = self.data[offset:offset + size].decode("utf-8", errors="strict") if kind == "S" else None
                offset += size
            elif kind in "fdlibc":
                self.require(offset, 12, limit)
                _, encoding, size = struct.unpack_from("<III", self.data, offset)
                if encoding not in (0, 1):
                    raise ValueError("Invalid FBX array encoding")
                offset += 12
                self.require(offset, size, limit)
                offset += size
                value = None
            else:
                raise ValueError(f"Unknown FBX property type {kind!r}")
            result.append((kind, value, value_offset))
        if offset != limit:
            raise ValueError("FBX property list length does not match its declaration")
        return result

    def unit_properties(self):
        globals_nodes = [node for node in self.nodes(27, len(self.data)) if node[0] == "GlobalSettings"]
        if len(globals_nodes) != 1:
            raise ValueError("Expected exactly one top-level GlobalSettings node")
        parent = globals_nodes[0]
        tables = [node for node in self.nodes(parent[3], parent[4]) if node[0] == "Properties70"]
        if len(tables) != 1:
            raise ValueError("Expected GlobalSettings/Properties70")
        table = tables[0]
        found = {}
        for name, start, count, children, _ in self.nodes(table[3], table[4]):
            if name != "P":
                continue
            values = self.properties(start, count, children)
            if not values or values[0][0] != "S" or values[0][1] not in TARGETS:
                continue
            target = values[0][1]
            if target in found or len(values) != 5 or values[-1][0] != "D":
                raise ValueError(f"Unexpected or duplicate {target} property layout")
            value = values[-1][1]
            if not math.isfinite(value) or value <= 0:
                raise ValueError(f"Invalid {target} value {value}")
            found[target] = {"offset": values[-1][2], "value": value}
        if set(found) != TARGETS:
            raise ValueError("Both unit scale double properties are required")
        return found


def inspect(path):
    with path.open("rb") as source:
        if os.fstat(source.fileno()).st_size == 0:
            raise ValueError("Empty FBX file")
        with mmap.mmap(source.fileno(), 0, access=mmap.ACCESS_READ) as data:
            parser = FbxUnits(data)
            return {"file": str(path), "version": parser.version, "size": len(data),
                    "properties": parser.unit_properties()}


def unchanged_hash(path, offsets):
    """Hash every byte except the two explicitly authorized eight-byte doubles."""
    digest = hashlib.sha256()
    with path.open("rb") as source:
        position = 0
        for end in sorted(offsets) + [path.stat().st_size]:
            remaining = end - position
            while remaining:
                block = source.read(min(1024 * 1024, remaining))
                if not block:
                    raise ValueError("FBX changed while computing its preservation hash")
                digest.update(block)
                remaining -= len(block)
            if end != path.stat().st_size:
                source.seek(8, os.SEEK_CUR)
            position = source.tell()
    return digest.hexdigest()


def normalize(plan, scale, backup=False):
    if not math.isfinite(scale) or scale <= 0:
        raise ValueError("Unit scale must be finite and positive")
    path = Path(plan["file"])
    properties = plan["properties"]
    offsets = [value["offset"] for value in properties.values()]
    changed = any(value["value"] != scale for value in properties.values())
    result = dict(plan, changed=changed, unit_scale=scale)
    if not changed:
        return result
    before = unchanged_hash(path, offsets)
    temporary = None
    try:
        descriptor, temporary_name = tempfile.mkstemp(prefix=".fbx-units-", suffix=".tmp", dir=path.parent)
        temporary = Path(temporary_name)
        with os.fdopen(descriptor, "w+b") as output, path.open("rb") as source:
            shutil.copyfileobj(source, output, 1024 * 1024)
            for offset in offsets:
                output.seek(offset)
                output.write(struct.pack("<d", scale))
            output.flush()
            os.fsync(output.fileno())
        after = inspect(temporary)
        if after["size"] != plan["size"] or any(row["value"] != scale for row in after["properties"].values()):
            raise ValueError("Patched FBX did not retain its declared structure and requested units")
        if unchanged_hash(temporary, offsets) != before:
            raise ValueError("FBX bytes outside the unit doubles changed")
        if backup:
            backup_path = path.with_name(path.name + ".units-backup")
            with backup_path.open("xb") as output, path.open("rb") as source:
                shutil.copyfileobj(source, output, 1024 * 1024)
            result["backup"] = str(backup_path)
        os.replace(temporary, path)
        temporary = None
        result["unchanged_payload_sha256"] = before
        return result
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--root", type=Path, help="Recursively select FBX files beneath this explicit directory")
    selection.add_argument("--file", action="append", type=Path, help="Select an exact FBX file; may be repeated")
    parser.add_argument("--scale", type=float, default=100.0, help="FBX centimeters per source coordinate unit")
    parser.add_argument("--backup", action="store_true", help="Keep original .fbx.units-backup files; never overwrite backups")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    report = {"schema": 1, "requested_unit_scale": args.scale, "files": [], "errors": [], "success": False}
    try:
        if not math.isfinite(args.scale) or args.scale <= 0:
            raise ValueError("Unit scale must be finite and positive")
        if args.root is not None and not args.root.is_dir():
            raise ValueError("The explicit root directory does not exist")
        files = sorted(args.root.rglob("*.fbx")) if args.root is not None else args.file
        paths = sorted(set(path.absolute() for path in files))
        if not paths:
            raise ValueError("No FBX files were selected")
        if any(path.is_symlink() or not path.is_file() for path in paths):
            raise ValueError("FBX selection must contain existing regular files, without symlinks")
        if args.report is not None and args.report.absolute() in paths:
            raise ValueError("The JSON report cannot overwrite a selected FBX file")
        # Complete validation before changing the first file in a batch.
        plans = [inspect(path) for path in paths]
        if args.backup and any(Path(plan["file"] + ".units-backup").exists() and
                               any(row["value"] != args.scale for row in plan["properties"].values()) for plan in plans):
            raise ValueError("An original backup already exists; no files were changed")
        for plan in plans:
            report["files"].append(normalize(plan, args.scale, args.backup))
        report["success"] = True
    except (OSError, ValueError, struct.error) as exception:
        report["errors"].append(str(exception))
    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps({"success": report["success"], "files": len(report["files"]),
                      "changed": sum(row["changed"] for row in report["files"]), "errors": report["errors"]}))
    return 0 if report["success"] else 2


if __name__ == "__main__":
    raise SystemExit(main())
