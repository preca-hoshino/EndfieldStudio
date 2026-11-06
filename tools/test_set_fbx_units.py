"""Standard-library regressions; add --blender PATH for a real import check."""

import argparse
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from set_fbx_units import MAGIC, inspect, normalize, unchanged_hash


def string(value):
    data = value.encode()
    return b"S" + struct.pack("<I", len(data)) + data


def fixture(version=7400, missing=False, invalid=False):
    wide = version >= 7500
    width = 25 if wide else 13

    def node(name, properties=(), children=()):
        return name, properties, children

    def emit(item, offset):
        name, properties, children = item
        name = name.encode()
        payload = b"".join(properties)
        start = offset + width + len(name) + len(payload)
        nested = b""
        for child in children:
            data = emit(child, start + len(nested))
            nested += data
        if children:
            nested += bytes(width)
        end = start + len(nested)
        return struct.pack("<QQQB" if wide else "<IIIB", end, len(properties), len(payload), len(name)) + name + payload + nested

    def prop(name, value):
        return node("P", (string(name), string("double"), string("Number"), string(""), b"D" + struct.pack("<d", value)))

    properties = [prop("UnitScaleFactor", float("nan") if invalid else 1)]
    if not missing:
        properties.append(prop("OriginalUnitScaleFactor", 1))
    roots = [node("GlobalSettings", children=[node("Properties70", children=properties)]),
             node("Objects", children=[node("Properties70", children=[prop("UnitScaleFactor", 123)])])]
    data = MAGIC + struct.pack("<I", version)
    for root in roots:
        data += emit(root, len(data))
    return data + bytes(width) + b"unchanged footer and unrelated payload"


class UnitTests(unittest.TestCase):
    def test_exact_double_patch_and_idempotency(self):
        for version in (7300, 7400, 7500):
            with self.subTest(version=version), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "test.fbx"
                original = fixture(version)
                path.write_bytes(original)
                plan = inspect(path)
                offsets = [row["offset"] for row in plan["properties"].values()]
                result = normalize(plan, 100, backup=True)
                changed = path.read_bytes()
                self.assertTrue(result["changed"])
                self.assertEqual(path.with_name("test.fbx.units-backup").read_bytes(), original)
                for index, (before, after) in enumerate(zip(original, changed)):
                    if all(not offset <= index < offset + 8 for offset in offsets):
                        self.assertEqual(before, after)
                self.assertEqual(unchanged_hash(path, offsets), result["unchanged_payload_sha256"])
                self.assertFalse(normalize(inspect(path), 100)["changed"])
                self.assertEqual(path.read_bytes(), changed)

    def test_reject_malformed_without_mutation(self):
        for data in (b"", fixture(missing=True), fixture(invalid=True), fixture()[:-90],
                     fixture()[:27] + bytes([255]) * 13):
            with self.subTest(size=len(data)), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "bad.fbx"
                path.write_bytes(data)
                with self.assertRaises((ValueError, struct.error)):
                    inspect(path)
                self.assertEqual(path.read_bytes(), data)

    def test_batch_preflight_leaves_valid_file_unchanged(self):
        with tempfile.TemporaryDirectory() as directory:
            valid, bad = Path(directory) / "a.fbx", Path(directory) / "z.fbx"
            valid.write_bytes(fixture())
            bad.write_bytes(fixture(missing=True))
            result = subprocess.run([sys.executable, str(Path(__file__).with_name("set_fbx_units.py")),
                                     "--root", directory], capture_output=True, text=True)
            self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
            self.assertEqual(valid.read_bytes(), fixture())


def blender_check(directory):
    import bpy
    from mathutils import Vector

    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.object.armature_add()
    rig = bpy.context.object
    rig.name = "UnitRig"
    bone = rig.pose.bones[0]
    for frame, value in ((1, 0), (10, 0.4)):
        bone.location.x = value
        bone.keyframe_insert(data_path="location", frame=frame)
    mesh = bpy.data.meshes.new("UnitTriangle")
    mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 0, 2)], [], [(0, 1, 2)])
    obj = bpy.data.objects.new("UnitTriangle", mesh)
    bpy.context.collection.objects.link(obj)
    obj.vertex_groups.new(name=bone.name).add([0, 1, 2], 1.0, "REPLACE")
    obj.modifiers.new("Skin", "ARMATURE").object = rig
    bpy.context.scene.frame_start, bpy.context.scene.frame_end = 1, 10
    path = directory / "units.fbx"
    bpy.ops.export_scene.fbx(filepath=str(path), object_types={"ARMATURE", "MESH"},
                             bake_anim=True, bake_anim_use_all_actions=False,
                             bake_anim_use_nla_strips=False, add_leaf_bones=False)
    normalize(inspect(path), 1)
    baseline = inspect(path)
    offsets = [row["offset"] for row in baseline["properties"].values()]
    payload_hash = unchanged_hash(path, offsets)

    def imported():
        bpy.ops.wm.read_factory_settings(use_empty=True)
        bpy.ops.import_scene.fbx(filepath=str(path))
        bpy.context.scene.frame_set(1)
        bpy.context.view_layer.update()
        meshes = [item for item in bpy.context.scene.objects if item.type == "MESH"]
        rigs = [item for item in bpy.context.scene.objects if item.type == "ARMATURE"]
        points = [item.matrix_world @ Vector(point) for item in meshes for point in item.bound_box]
        extent = [max(point[axis] for point in points) - min(point[axis] for point in points) for axis in range(3)]
        curves = []
        for action in bpy.data.actions:
            for layer in action.layers:
                for strip in layer.strips:
                    for bag in strip.channelbags:
                        curves.extend(bag.fcurves)
        return {"extent": extent, "vertices": sum(len(item.data.vertices) for item in meshes),
                "polygons": sum(len(item.data.polygons) for item in meshes),
                "weights": [[(group.group, round(group.weight, 8)) for group in vertex.groups]
                            for item in meshes for vertex in item.data.vertices],
                "bones": [[(bone.name, bone.parent.name if bone.parent else None) for bone in item.data.bones] for item in rigs],
                "curves": sorted((curve.data_path, curve.array_index, len(curve.keyframe_points)) for curve in curves)}

    before = imported()
    normalized = normalize(inspect(path), 100)
    after = imported()
    assert payload_hash == unchanged_hash(path, offsets) == normalized["unchanged_payload_sha256"]
    for key in ("vertices", "polygons", "weights", "bones", "curves"):
        assert before[key] == after[key], (key, before[key], after[key])
    ratios = [end / start for start, end in zip(before["extent"], after["extent"]) if start > 1e-8]
    assert ratios and all(abs(value - 100) < 1e-3 for value in ratios), (before, after, ratios)
    assert before["curves"] and before["weights"] and before["bones"]
    result = {"success": True, "before": before, "after": after, "extent_ratios": ratios,
              "unchanged_payload_sha256": payload_hash}
    (directory / "result.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("PASS: real Blender imports scale world bounds by 100 and preserve FBX payload, topology, skin weights, bone hierarchy, and animation key counts")


if __name__ == "__main__":
    if "--blender-child" in sys.argv:
        blender_check(Path(sys.argv[sys.argv.index("--blender-child") + 1]))
    else:
        parser = argparse.ArgumentParser(description=__doc__)
        parser.add_argument("--blender", type=Path)
        parser.add_argument("--out", type=Path)
        args = parser.parse_args()
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(UnitTests)
        if not unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful():
            raise SystemExit(1)
        if args.blender:
            with tempfile.TemporaryDirectory(prefix="endfield-fbx-units-") as temporary:
                directory = args.out or Path(temporary)
                directory.mkdir(parents=True, exist_ok=True)
                completed = subprocess.run([str(args.blender), "--background", "--factory-startup", "--python-exit-code", "1",
                                            "--python", str(Path(__file__).resolve()), "--", "--blender-child", str(directory)])
                raise SystemExit(completed.returncode)
