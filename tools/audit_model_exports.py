"""Audit completed model exports with Python's standard library.

Checks aggregate reports, referenced binary FBX files and complete PNG chunk CRCs.
This does not replace importing models and evaluating deformation in a DCC app.
Optional --hashes [CSV] streams SHA-256 hashes for FBX/PNG/BLEND/JSON deliverables.
"""

import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import zlib


def export_files(root):
    for directory, folders, files in os.walk(root):
        if "_work" not in root.parts:
            folders[:] = [folder for folder in folders if folder != "_work"]
        for name in files:
            yield Path(directory) / name


def check_png(path):
    with path.open("rb") as stream:
        if stream.read(8) != b"\x89PNG\r\n\x1a\n":
            raise ValueError("invalid PNG signature")
        chunks, width, height, has_data = 0, None, None, False
        while True:
            header = stream.read(8)
            if len(header) != 8:
                raise ValueError("truncated PNG chunk header or missing IEND")
            length, kind = struct.unpack(">I4s", header)
            if length > 0x7fffffff or (kind == b"IHDR" and length != 13) or (chunks == 0 and kind != b"IHDR"):
                raise ValueError("invalid PNG chunk dimensions/header")
            remaining, checksum, prefix = length, zlib.crc32(kind), b""
            while remaining:
                block = stream.read(min(remaining, 1024 * 1024))
                if not block:
                    raise ValueError("truncated PNG chunk payload")
                if kind == b"IHDR":
                    prefix += block
                checksum = zlib.crc32(block, checksum)
                remaining -= len(block)
            trailer = stream.read(4)
            if len(trailer) != 4 or struct.unpack(">I", trailer)[0] != checksum & 0xffffffff:
                raise ValueError(f"invalid PNG {kind!r} chunk CRC")
            chunks += 1
            if kind == b"IHDR":
                width, height = struct.unpack(">II", prefix[:8])
                if not width or not height:
                    raise ValueError("PNG has zero width or height")
            has_data |= kind == b"IDAT"
            if kind == b"IEND":
                if length or not has_data or stream.read(1):
                    raise ValueError("invalid PNG ending or missing image data")
                return {"width": width, "height": height, "chunks": chunks}


def audit(root, files):
    result = {"schema": 1, "root": str(root), "scope": "report references, binary FBX headers, PNG signatures/chunk CRCs; no DCC import",
              "aggregate_reports": [], "models": [], "non_fbx_animations": [], "unresolved_animations": [],
              "source_binding_classes": {}, "pngs": [], "errors": []}
    totals = {name: 0 for name in ["models", "animation_entries", "animation_fbx", "supplemental_fbx", "camera_documents", "Meshes", "SkinnedMeshes", "Vertices", "Triangles", "Bones", "Materials", "Textures"]}
    checked_fbx = {}

    def error(context, message):
        result["errors"].append({"context": context, "error": str(message)})

    def reported_errors(value, context):
        for issue in value.get("Errors", []):
            error(context, issue)
        if value.get("Error"):
            error(context, value["Error"])

    def fbx(base, reference, context):
        path = (base / reference).resolve()
        if not path.is_relative_to(base.resolve()):
            error(context, "FBX reference escapes its aggregate export directory")
            return False
        if path in checked_fbx:
            return checked_fbx[path]
        try:
            with path.open("rb") as stream:
                header = stream.read(27)
            if len(header) != 27 or header[:23] != b"Kaydara FBX Binary  \x00\x1a\x00":
                raise ValueError("missing binary FBX header")
            checked_fbx[path] = True
        except (OSError, ValueError) as exception:
            error(context, f"{path}: {exception}")
            checked_fbx[path] = False
        return checked_fbx[path]

    for path in files:
        if path.name != "model-report.json":
            continue
        try:
            report = json.loads(path.read_text(encoding="utf-8-sig"))
            if not isinstance(report, dict) or "Models" not in report:
                continue
            result["aggregate_reports"].append(str(path))
            if report.get("Success") is not True:
                error(str(path), "aggregate report is not successful")
            reported_errors(report, str(path))
            for model in report["Models"]:
                name = model.get("Name", "unnamed")
                context = f"{path}: {name}"
                reported_errors(model, context)
                totals["models"] += 1
                for field in totals.keys() - {"models", "animation_entries", "animation_fbx", "supplemental_fbx", "camera_documents"}:
                    totals[field] += model.get(field, 0)
                reference = model.get("ModelFile")
                if not reference:
                    error(context, "model has no ModelFile reference")
                else:
                    fbx(path.parent, reference, context)
                result["models"].append({"name": name, "report": str(path), "file": reference,
                                         "animations": len(model.get("Animations", []))})
                for animation in model.get("Animations", []):
                    clip = animation.get("Name", "unnamed")
                    reported_errors(animation, f"{context}: {clip}")
                    totals["animation_entries"] += 1
                    for binding in animation.get("SourceBindingClasses", []):
                        key = f"{binding.get('ClassId')}:{binding.get('ClassName')}:{binding.get('ExportSupport')}"
                        result["source_binding_classes"][key] = result["source_binding_classes"].get(key, 0) + binding.get("Count", 0)
                    if animation.get("UnresolvedTracks", 0) or animation.get("UnresolvedKeyframes", 0):
                        result["unresolved_animations"].append({"model": name, "name": clip,
                            "tracks": animation.get("UnresolvedTracks", 0), "keyframes": animation.get("UnresolvedKeyframes", 0)})
                    reference = animation.get("File")
                    reasons = ([] if animation.get("Keyframes", 0) > 0 else ["zero_exported_keyframes"]) + ([] if reference else ["no_fbx_file"])
                    if reasons:
                        result["non_fbx_animations"].append({"model": name, "name": clip, "reasons": reasons,
                            "keyframes": animation.get("Keyframes", 0), "source_keyframes": animation.get("SourceKeyframes"),
                            "tracks": animation.get("Tracks", 0), "unresolved_tracks": animation.get("UnresolvedTracks", 0),
                            "source_binding_classes": animation.get("SourceBindingClasses", []),
                            "unsupported_scalar_bindings": animation.get("UnsupportedScalarBindings", 0), "file": reference})
                    if reference and fbx(path.parent, reference, f"{context}: {clip}"):
                        totals["animation_fbx"] += 1
                    for field in ("SourceControlFile", "UnresolvedTransformFile"):
                        if animation.get(field) and fbx(path.parent, animation[field], f"{context}: {clip}: {field}"):
                            totals["supplemental_fbx"] += 1
                    camera_reference = animation.get("CameraAnimationFile")
                    if camera_reference:
                        camera_path = (path.parent / camera_reference).resolve()
                        if not camera_path.is_relative_to(path.parent.resolve()):
                            error(context, "Camera reference escapes its aggregate export directory")
                        else:
                            camera = json.loads(camera_path.read_text(encoding="utf-8-sig"))
                            if camera.get("Name") != clip or not any(binding.get("ClassId") == 20 for binding in camera.get("Bindings", [])):
                                error(context, f"Invalid typed camera document: {camera_path}")
                            else:
                                totals["camera_documents"] += 1
                    if report.get("SplitAnimations"):
                        if (animation.get("SkeletalMorphBake") or {}).get("NonWeightControlChannels") and not animation.get("SourceControlFile"):
                            error(f"{context}: {clip}", "Non-weight facial Y/Z controls have no supplemental source-control FBX")
                        if animation.get("UnresolvedKeyframes", 0) and not (camera_reference or animation.get("UnresolvedTransformFile")):
                            error(f"{context}: {clip}", "Unmatched transform keyframes have no preserved source motion asset")
                        if any(binding.get("ClassId") == 20 for binding in animation.get("SourceBindingClasses", [])) and not camera_reference:
                            error(f"{context}: {clip}", "Typed Camera binding has no camera document")
                    if report.get("SplitAnimations") and not (reference or camera_reference or animation.get("UnresolvedTransformFile")):
                        error(f"{context}: {clip}", "Selected split animation has no exported motion asset")
                    if report.get("SplitAnimations") and animation.get("Keyframes", 0) > 0 and not reference:
                        error(f"{context}: {clip}", "Matched bone keyframes have no animation FBX")
        except (OSError, ValueError, TypeError) as exception:
            error(str(path), exception)
    if not result["aggregate_reports"]:
        error(str(root), "no aggregate model-report.json containing Models was found")
    for path in files:
        if path.suffix.lower() == ".png":
            try:
                result["pngs"].append({"file": str(path), **check_png(path)})
            except (OSError, ValueError, struct.error) as exception:
                error(str(path), exception)
        elif path.name == "camera-verification.json":
            try:
                camera_report = json.loads(path.read_text(encoding="utf-8-sig"))
                if not camera_report.get("success") or not camera_report.get("reopened_saved_blend"):
                    error(str(path), "Camera saved-scene or FBX roundtrip verification failed")
                for row in camera_report.get("fbx_files", []):
                    fbx(root, os.path.relpath(row["file"], root), str(path))
                    if not row.get("success"):
                        error(str(path), "Camera FBX source-time roundtrip failed")
            except (OSError, ValueError, TypeError, KeyError) as exception:
                error(str(path), exception)
    result["totals"] = {**totals, "binary_fbx_checked": sum(checked_fbx.values()), "pngs_crc_checked": len(result["pngs"]),
                        "non_fbx_animation_entries": len(result["non_fbx_animations"])}
    result["success"] = not result["errors"]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", required=True, type=Path, help="Completed export directory; nested RelatedModels is included")
    parser.add_argument("--out", required=True, type=Path, help="JSON audit report")
    parser.add_argument("--hashes", nargs="?", const="", help="Write SHA-256 CSV, optionally choosing its path")
    args = parser.parse_args()
    root, output = args.root.resolve(), args.out.resolve()
    if not root.is_dir():
        parser.error("--root must be an existing export directory")
    files = sorted(export_files(root))
    report = audit(root, files)
    if args.hashes is not None:
        hashes = Path(args.hashes).resolve() if args.hashes else output.with_suffix(".sha256.csv")
        hashes.parent.mkdir(parents=True, exist_ok=True)
        with hashes.open("w", newline="", encoding="utf-8-sig") as stream:
            writer = csv.writer(stream)
            writer.writerow(["sha256", "bytes", "path"])
            count = 0
            for path in files:
                if path in {output, hashes} or path.suffix.lower() not in {".fbx", ".png", ".blend", ".json", ".md"}:
                    continue
                with path.open("rb") as source:
                    digest = hashlib.file_digest(source, "sha256").hexdigest()
                writer.writerow([digest, path.stat().st_size, path.relative_to(root).as_posix()])
                count += 1
        report["hashes"] = {"csv": str(hashes), "files": count}
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False), encoding="utf-8")
    print(json.dumps({"success": report["success"], "totals": report["totals"], "errors": len(report["errors"]), "report": str(output)}))
    return 0 if report["success"] else 2


if __name__ == "__main__":
    sys.exit(main())
