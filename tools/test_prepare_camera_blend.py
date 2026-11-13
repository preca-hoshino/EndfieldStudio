"""Original fixtures for native camera conversion, playback and saved .blend data.

Run: blender --background --factory-startup --python tools/test_prepare_camera_blend.py
"""

import copy
import json
from pathlib import Path
import sys
import tempfile

import bpy
from mathutils import Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from prepare_camera_blend import checked_document, import_camera_document, verify_camera_mapping, export_camera_fbx, verify_camera_fbx, camera_fbx_path


def fixture(name, rate):
    def binding(class_id, attribute, values, meaning=None):
        return {"ClassId": class_id, "ClassName": {4: "Transform", 20: "Camera", 95: "Animator"}[class_id],
                "PathHash": 0, "Attribute": attribute, "Components": len(values[0]), "Property": meaning,
                "Samples": [{"Time": index / 2, "Values": value} for index, value in enumerate(values)]}
    return {"Schema": 1, "Name": name, "SampleRate": rate, "Duration": 1,
            "Bindings": [binding(4, 1, [[1, 2, 3], [2.5, 3.5, 4.5], [4, 5, 6]]),
                         binding(4, 2, [[0, 0, 0, 1], [0, 0.35355339, 0, 0.85355339], [0, 0.70710678, 0, 0.70710678]]),
                         binding(20, 3138646591, [[40], [50], [60]], "vertical_field_of_view_degrees"),
                         binding(95, 12345, [[7], [7], [7]])],
            "SourceScalarData": {"Fixture": "Original synthetic curves; no game data"}}


def reject(document):
    try:
        checked_document(document)
    except ValueError:
        return
    raise AssertionError("Malformed camera fixture unexpectedly accepted")


def main():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.context.scene.render.fps = 60
    mappings = [import_camera_document(fixture("OriginalCamera30", 30), frame_rate=60),
                import_camera_document(fixture("OriginalCamera60", 60), frame_rate=60)]
    bpy.context.scene.frame_set(1)
    bpy.context.view_layer.update()
    for mapping in mappings:
        root = bpy.data.objects[mapping["objects"]["0"]]
        camera = bpy.data.objects[mapping["cameras"]["0"]]
        assert (root.location - Vector((-1, -3, 2))).length < 1e-6, "Character-FBX coordinate mapping must match camera positions"
        forward = camera.matrix_world.to_quaternion() @ Vector((0, 0, -1))
        up = camera.matrix_world.to_quaternion() @ Vector((0, 1, 0))
        assert (forward - Vector((0, -1, 0))).length < 1e-6 and (up - Vector((0, 0, 1))).length < 1e-6, "Unity +Z camera forward and +Y up must match native Blender optical axes"
        assert mapping["unknown_properties"] == [{"class_id": 95, "attribute": 12345, "path_hash": 0, "preserved_as_custom_property": True}], "Unknown typed scalar curves must remain editable without assigning an invented meaning"
    bpy.context.scene.frame_set(31)
    for mapping in mappings:
        root = bpy.data.objects[mapping["objects"]["0"]]
        assert (root.location - Vector((-2.5, -4.5, 3.5))).length < 1e-6, "Mixed source frame rates must use a common scene time base"
    metadata = bpy.data.texts.new("camera-regression.json")
    metadata.from_string(json.dumps(mappings))
    with tempfile.TemporaryDirectory(prefix="endfield-camera-") as folder:
        source_root = Path(folder) / "sources"
        first = camera_fbx_path(source_root / "rig-a" / "motion.camera.json", Path(folder) / "fbx", source_root)
        second = camera_fbx_path(source_root / "rig-b" / "motion.camera.json", Path(folder) / "fbx", source_root)
        assert first != second and first.relative_to(Path(folder) / "fbx") == Path("rig-a") / "motion.camera.fbx", "Equal camera basenames on different model roots must retain their relative source identity"
        output = Path(folder) / "original-cameras.blend"
        bpy.ops.wm.save_as_mainfile(filepath=str(output))
        bpy.ops.wm.open_mainfile(filepath=str(output))
        saved_mappings = json.loads(bpy.data.texts["camera-regression.json"].as_string())
        for mapping in saved_mappings:
            report = verify_camera_mapping(mapping)
            assert report["success"] and report["varying_camera_motion"], report
            embedded = json.loads(bpy.data.texts[mapping["source_json_text"]].as_string())
            assert embedded["SourceScalarData"]["Fixture"] == "Original synthetic curves; no game data", "Raw source curve metadata must survive saving"
            fbx = Path(folder) / (mapping["name"] + ".fbx")
            export_camera_fbx(mapping, fbx)
            roundtrip = verify_camera_fbx(mapping, fbx)
            assert roundtrip["success"], roundtrip
    bad = fixture("BadNoCamera", 60)
    bad["Bindings"] = [binding for binding in bad["Bindings"] if binding["ClassId"] != 20]
    reject(bad)
    bad = fixture("BadDuplicateBinding", 60)
    bad["Bindings"].append(copy.deepcopy(bad["Bindings"][0]))
    reject(bad)
    bad = fixture("BadNonfinite", 60)
    bad["Bindings"][0]["Samples"][0]["Values"][0] = float("nan")
    reject(bad)
    bad = fixture("BadTimes", 60)
    bad["Bindings"][0]["Samples"][1]["Time"] = 0
    reject(bad)
    print("PASS: native camera position/optical axes, vertical-FOV lens actions, unknown scalar preservation, mixed frame rates, saved-blend replay and invalid-source rejection")


if __name__ == "__main__":
    main()
