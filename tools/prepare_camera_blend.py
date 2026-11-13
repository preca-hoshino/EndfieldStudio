"""Create editable Blender cameras from decoded Unity camera animation sidecars.

Run with Blender's Python. For example:
  blender --background --factory-startup --python tools/prepare_camera_blend.py -- \
    --camera-dir ExtractedAssets/Characters/Si/CameraAnimations --out cameras.blend \
    --report cameras-verification.json --expect-motion

Every clip keeps its own camera rig and actions. Source bindings and raw scalar
curves remain embedded as JSON. Camera FOV is Unity's vertical angle in degrees;
Blender receives a vertical sensor and an animated focal length. Coordinates use
the same X reflection and Y-up to Z-up rotation as the character FBX pipeline.
Runtime camera anchors and unknown parent relationships are recorded, not guessed.
"""

import argparse
import json
import math
from pathlib import Path
import sys
import traceback

import bpy
from mathutils import Matrix, Quaternion, Vector


# Unity -> exported character FBX: reflect X. FBX Y-up/+Z-forward -> Blender:
# rotate +90 degrees around X. This matches the existing character FBX import.
UNITY_TO_BLENDER = Matrix(((-1.0, 0.0, 0.0), (0.0, 0.0, -1.0), (0.0, 1.0, 0.0)))
CAMERA_LOCAL_AXES = (UNITY_TO_BLENDER @ Matrix.Diagonal((1.0, 1.0, -1.0))).to_quaternion()


def converted_quaternion(values):
    x, y, z, w = values
    source = Quaternion((w, x, y, z))
    if source.magnitude < 1e-12:
        raise ValueError("Zero Unity camera quaternion")
    source.normalize()
    return (UNITY_TO_BLENDER @ source.to_matrix() @ UNITY_TO_BLENDER.transposed()).to_quaternion()


def new_action(target, name):
    action = bpy.data.actions.new(name)
    action.use_fake_user = True
    target.animation_data_create()
    target.animation_data.action = action
    return action


def linear_keys(action):
    for layer in getattr(action, "layers", ()):
        for strip in layer.strips:
            for bag in getattr(strip, "channelbags", ()):
                for curve in bag.fcurves:
                    for key in curve.keyframe_points:
                        key.interpolation = "LINEAR"
    for curve in getattr(action, "fcurves", ()):
        for key in curve.keyframe_points:
            key.interpolation = "LINEAR"


def checked_document(document):
    if document.get("Schema") != 1:
        raise ValueError("Unsupported decoded camera schema")
    rate, duration = document["SampleRate"], document["Duration"]
    if not math.isfinite(rate) or not 0 < rate <= 1000 or not math.isfinite(duration) or duration < 0:
        raise ValueError("Invalid camera sample grid")
    bindings = document.get("Bindings", [])
    if not any(binding["ClassId"] == 20 for binding in bindings):
        raise ValueError("Document contains no Camera binding")
    identities = [(binding["ClassId"], binding["PathHash"], binding["Attribute"]) for binding in bindings]
    if len(set(identities)) != len(identities):
        raise ValueError("Ambiguous duplicate camera binding identity")
    for binding in bindings:
        samples = binding.get("Samples", [])
        if not samples or len(samples) > 1_000_001:
            raise ValueError("Missing or oversized camera binding samples")
        previous = -math.inf
        for sample in samples:
            time, values = sample["Time"], sample["Values"]
            if not math.isfinite(time) or time < 0 or time > duration + 1e-4 or time <= previous:
                raise ValueError("Camera sample times are invalid or unordered")
            if len(values) != binding["Components"] or not all(math.isfinite(value) for value in values):
                raise ValueError("Camera sample components are invalid")
            previous = time
    return document


def import_camera_document(document, source_path=None, frame_rate=None):
    checked_document(document)
    name = document["Name"]
    rate = float(frame_rate if frame_rate is not None else document["SampleRate"])
    collection = bpy.data.collections.new(name)
    bpy.context.scene.collection.children.link(collection)
    raw = bpy.data.texts.new(name + ".camera.json")
    raw.from_string(json.dumps(document, ensure_ascii=False, indent=2))
    collection["endfield_camera_source_json"] = raw.name
    if source_path:
        collection["endfield_camera_source_file"] = str(source_path)
    objects, cameras, actions = {}, {}, []
    bindings = document["Bindings"]
    for path_hash in sorted({binding["PathHash"] for binding in bindings}):
        obj = bpy.data.objects.new(name + "_root" if path_hash == 0 else name + f"_path_{path_hash:08x}", None)
        collection.objects.link(obj)
        obj.rotation_mode = "QUATERNION"
        obj["unity_path_hash"] = str(path_hash)
        obj["unity_binding_space"] = "local; runtime anchor not inferred"
        objects[path_hash] = obj
        actions.append(new_action(obj, name + f"_transform_{path_hash:08x}"))
    for path_hash in sorted({binding["PathHash"] for binding in bindings if binding["ClassId"] == 20}):
        data = bpy.data.cameras.new(name + f"_camera_{path_hash:08x}")
        data.sensor_fit = "VERTICAL"
        data.sensor_height = 24.0
        data.clip_start, data.clip_end = 0.01, 10000.0
        obj = bpy.data.objects.new(data.name, data)
        collection.objects.link(obj)
        obj.parent = objects[path_hash]
        obj.rotation_mode = "QUATERNION"
        obj.rotation_quaternion = CAMERA_LOCAL_AXES
        obj["unity_path_hash"] = str(path_hash)
        obj["camera_clip_planes_note"] = "Display defaults; source animation does not specify clipping planes"
        cameras[path_hash] = obj
        actions.append(new_action(data, name + f"_camera_properties_{path_hash:08x}"))
    unsupported = []
    for binding in bindings:
        target = objects[binding["PathHash"]]
        camera = cameras.get(binding["PathHash"])
        class_id, attribute = binding["ClassId"], binding["Attribute"]
        previous_rotation = None
        for sample in binding["Samples"]:
            frame = 1.0 + sample["Time"] * rate
            values = sample["Values"]
            if class_id == 4 and attribute == 1:
                target.location = UNITY_TO_BLENDER @ Vector(values)
                target.keyframe_insert("location", frame=frame)
            elif class_id == 4 and attribute == 2:
                rotation = converted_quaternion(values)
                if previous_rotation is not None and rotation.dot(previous_rotation) < 0:
                    rotation.negate()
                target.rotation_quaternion = rotation
                previous_rotation = rotation.copy()
                target.keyframe_insert("rotation_quaternion", frame=frame)
            elif class_id == 4 and attribute == 3:
                target.scale = values[0], values[2], values[1]
                target.keyframe_insert("scale", frame=frame)
            elif class_id == 20 and binding.get("Property") == "vertical_field_of_view_degrees":
                fov = float(values[0])
                if not 0 < fov < 180:
                    raise ValueError("Vertical field of view is outside (0,180) degrees")
                lens = camera.data.sensor_height / (2 * math.tan(math.radians(fov) / 2))
                camera.data.lens = lens
                if abs(camera.data.lens - lens) > 1e-4:
                    raise ValueError("FOV cannot be represented within Blender camera lens limits")
                camera.data["unity_vertical_fov_degrees"] = fov
                camera.data.keyframe_insert("lens", frame=frame)
                camera.data.keyframe_insert('["unity_vertical_fov_degrees"]', frame=frame)
            else:
                # Unknown scalar properties stay typed and editable, without
                # assigning an unproven Blender property meaning.
                for component, value in enumerate(values):
                    key = f"unity_class_{class_id}_attribute_{attribute}_component_{component}"
                    target[key] = value
                    target.keyframe_insert(f'["{key}"]', frame=frame)
        if not (class_id == 4 and attribute in (1, 2, 3)) and not (class_id == 20 and binding.get("Property") == "vertical_field_of_view_degrees"):
            unsupported.append({"class_id": class_id, "attribute": attribute, "path_hash": binding["PathHash"], "preserved_as_custom_property": True})
    for action in actions:
        linear_keys(action)
    mapping = {"name": name, "source_json_text": raw.name, "sample_rate": rate, "source_sample_rate": document["SampleRate"],
               "duration": document["Duration"], "collection": collection.name,
               "objects": {str(key): value.name for key, value in objects.items()},
               "cameras": {str(key): value.name for key, value in cameras.items()},
               "actions": [action.name for action in actions], "unknown_properties": unsupported,
               "unresolved_parenting_hashes": [key for key in objects if key != 0]}
    if bpy.context.scene.camera is None and cameras:
        bpy.context.scene.camera = next(iter(cameras.values()))
    return mapping


def verify_camera_mapping(mapping, sample_count=7):
    document = json.loads(bpy.data.texts[mapping["source_json_text"]].as_string())
    rate = mapping["sample_rate"]
    results, errors = [], []
    varying = False
    for binding in document["Bindings"]:
        samples = binding["Samples"]
        indices = sorted({round(index * (len(samples) - 1) / max(1, sample_count - 1)) for index in range(sample_count)})
        source_variation = max((max(sample["Values"][component] for sample in samples) - min(sample["Values"][component] for sample in samples)
                                for component in range(binding["Components"])), default=0)
        if binding["ClassId"] in (4, 20):
            varying = varying or source_variation > 1e-6
        maximum_error = 0.0
        for index in indices:
            sample = samples[index]
            frame = 1.0 + sample["Time"] * rate
            bpy.context.scene.frame_set(int(frame), subframe=frame - int(frame))
            bpy.context.view_layer.update()
            target = bpy.data.objects[mapping["objects"][str(binding["PathHash"])]]
            class_id, attribute, values = binding["ClassId"], binding["Attribute"], sample["Values"]
            if class_id == 4 and attribute == 1:
                error = (target.location - UNITY_TO_BLENDER @ Vector(values)).length
            elif class_id == 4 and attribute == 2:
                error = 1.0 - abs(target.rotation_quaternion.normalized().dot(converted_quaternion(values)))
            elif class_id == 4 and attribute == 3:
                error = (target.scale - Vector((values[0], values[2], values[1]))).length
            elif class_id == 20 and binding.get("Property") == "vertical_field_of_view_degrees":
                camera = bpy.data.objects[mapping["cameras"][str(binding["PathHash"])]]
                error = abs(math.degrees(camera.data.angle_y) - values[0])
            else:
                error = max(abs(target[f"unity_class_{class_id}_attribute_{attribute}_component_{component}"] - value) for component, value in enumerate(values))
            maximum_error = max(maximum_error, error)
        tolerance = 1e-4
        if not math.isfinite(maximum_error) or maximum_error > tolerance:
            errors.append(f"Camera binding {binding['ClassName']}:{binding['PathHash']}:{binding['Attribute']} evaluation error {maximum_error}")
        results.append({"class_id": binding["ClassId"], "path_hash": binding["PathHash"], "attribute": binding["Attribute"],
                        "samples_checked": len(indices), "maximum_error": maximum_error, "source_variation": source_variation})
    return {"name": mapping["name"], "cameras": len(mapping["cameras"]), "varying_camera_motion": varying,
            "binding_results": results, "errors": errors, "success": not errors}


def export_camera_fbx(mapping, path):
    scene = bpy.context.scene
    previous_range = scene.frame_start, scene.frame_end
    try:
        scene.frame_start = 1
        scene.frame_end = math.ceil(1 + mapping["duration"] * mapping["sample_rate"])
        bpy.ops.object.select_all(action="DESELECT")
        collection = bpy.data.collections[mapping["collection"]]
        for obj in collection.objects:
            obj.select_set(True)
        path.parent.mkdir(parents=True, exist_ok=True)
        bpy.ops.export_scene.fbx(filepath=str(path.resolve()), use_selection=True,
                                 object_types={"EMPTY", "CAMERA"}, add_leaf_bones=False,
                                 bake_anim=True, bake_anim_use_all_actions=False,
                                 bake_anim_use_nla_strips=False, bake_anim_simplify_factor=0,
                                 use_custom_props=True)
    finally:
        scene.frame_start, scene.frame_end = previous_range


def camera_fbx_path(source, output, source_root=None):
    relative = source.resolve().relative_to(source_root.resolve()) if source_root else Path(source.name)
    return (output / relative).with_suffix(".fbx")


def verify_camera_fbx(mapping, path, sample_count=7):
    document = json.loads(bpy.data.texts[mapping["source_json_text"]].as_string())
    existing = set(bpy.data.objects)
    bpy.ops.import_scene.fbx(filepath=str(path.resolve()), anim_offset=0)
    imported = set(bpy.data.objects) - existing
    errors, results = [], []
    try:
        for path_hash, original_name in mapping["cameras"].items():
            matches = [obj for obj in imported if obj.type == "CAMERA" and obj.get("unity_path_hash") == path_hash]
            if len(matches) != 1:
                errors.append(f"Expected one reimported camera for path {path_hash}, found {len(matches)}")
                continue
            target, original = matches[0], bpy.data.objects[original_name]
            camera_bindings = [binding for binding in document["Bindings"] if str(binding["PathHash"]) == path_hash]
            frames = set()
            for binding in camera_bindings:
                samples = binding["Samples"]
                for index in range(sample_count):
                    sample = samples[round(index * (len(samples) - 1) / max(1, sample_count - 1))]
                    frames.add(1 + sample["Time"] * mapping["sample_rate"])
            maximum_position = maximum_rotation = maximum_fov = 0.0
            for frame in sorted(frames):
                bpy.context.scene.frame_set(int(frame), subframe=frame - int(frame))
                bpy.context.view_layer.update()
                position_error = (target.matrix_world.translation - original.matrix_world.translation).length
                rotation_error = 1 - abs(target.matrix_world.to_quaternion().dot(original.matrix_world.to_quaternion()))
                fov_error = abs(math.degrees(target.data.angle_y - original.data.angle_y))
                maximum_position = max(maximum_position, position_error)
                maximum_rotation = max(maximum_rotation, rotation_error)
                maximum_fov = max(maximum_fov, fov_error)
            # FBX bakes integer frames. Source samples can contain tiny fractional
            # endpoint offsets; verify at their actual times, not rounded frames.
            if maximum_position > 1e-3 or maximum_rotation > 1e-5 or maximum_fov > 1e-3:
                errors.append(f"Camera FBX roundtrip exceeded tolerances for path {path_hash}")
            results.append({"path_hash": path_hash, "samples_checked": len(frames),
                            "maximum_position_error_meters": maximum_position,
                            "maximum_rotation_dot_error": maximum_rotation,
                            "maximum_vertical_fov_error_degrees": maximum_fov})
    finally:
        for obj in imported:
            data = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if isinstance(data, bpy.types.Camera) and data.users == 0:
                bpy.data.cameras.remove(data)
    return {"file": str(path.resolve()), "cameras": results, "errors": errors, "success": bool(results) and not errors}


def main():
    arguments = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--camera-json", type=Path, action="append", default=[])
    parser.add_argument("--camera-dir", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--fbx-dir", type=Path, help="Also export one FBX per camera clip and verify reimported motion")
    parser.add_argument("--expect-motion", action="store_true")
    args = parser.parse_args(arguments)
    if args.out.suffix.lower() != ".blend" or args.report.suffix.lower() != ".json":
        parser.error("--out must name a .blend file and --report a JSON file")
    paths = list(args.camera_json)
    if args.camera_dir:
        paths.extend(path for path in args.camera_dir.rglob("*.json") if path.resolve() != args.report.resolve())
    paths = sorted(set(path.resolve() for path in paths))
    if args.report.resolve() in paths:
        parser.error("The report must not replace a source camera document")
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mappings, skipped, errors, documents = [], [], [], []
    for path in paths:
        try:
            document = json.loads(path.read_text(encoding="utf-8-sig"))
            if not isinstance(document, dict) or "Bindings" not in document or "SampleRate" not in document:
                skipped.append(str(path))
                continue
            checked_document(document)
            documents.append((path, document))
        except Exception as exception:
            errors.append({"file": str(path), "error": str(exception), "traceback": traceback.format_exc()})
    rate = max((float(document["SampleRate"]) for _, document in documents), default=60)
    for path, document in documents:
        try:
            mappings.append(import_camera_document(document, path, rate))
        except Exception as exception:
            errors.append({"file": str(path), "error": str(exception), "traceback": traceback.format_exc()})
    if not mappings:
        errors.append({"error": "No decoded camera documents imported"})
    rate = max((mapping["sample_rate"] for mapping in mappings), default=60)
    bpy.context.scene.render.fps = int(round(rate))
    bpy.context.scene.render.fps_base = int(round(rate)) / rate
    bpy.context.scene.frame_start = 1
    bpy.context.scene.frame_end = max((math.ceil(1 + mapping["duration"] * mapping["sample_rate"]) for mapping in mappings), default=1)
    metadata = bpy.data.texts.new("endfield-camera-import.json")
    metadata.from_string(json.dumps({"schema": 1, "mappings": mappings}, ensure_ascii=False, indent=2))
    metadata_name = metadata.name
    args.out.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=str(args.out.resolve()))
    # Reopen the saved deliverable and evaluate actual actions, camera lens and
    # transforms. Verification therefore covers persistence and animation slots.
    bpy.ops.wm.open_mainfile(filepath=str(args.out.resolve()))
    stored = json.loads(bpy.data.texts[metadata_name].as_string())
    results = [verify_camera_mapping(mapping) for mapping in stored["mappings"]]
    fbx_results = []
    if args.fbx_dir:
        for mapping in stored["mappings"]:
            try:
                source_path = Path(bpy.data.collections[mapping["collection"]]["endfield_camera_source_file"])
                fbx_path = camera_fbx_path(source_path, args.fbx_dir, args.camera_dir)
                if any(Path(result["file"]).resolve() == fbx_path.resolve() for result in fbx_results):
                    raise ValueError(f"Camera FBX name collision: {fbx_path}")
                export_camera_fbx(mapping, fbx_path)
                fbx_results.append(verify_camera_fbx(mapping, fbx_path))
            except Exception as exception:
                errors.append({"camera": mapping["name"], "error": str(exception), "traceback": traceback.format_exc()})
    if args.expect_motion:
        for result in results:
            if not result["varying_camera_motion"]:
                result["errors"].append("Expected changing camera Transform or FOV values")
                result["success"] = False
    report = {"schema": 1, "blender": bpy.app.version_string, "blend": str(args.out.resolve()),
              "coordinate_conversion": [list(row) for row in UNITY_TO_BLENDER],
              "scope": "Decoded local camera motion and vertical FOV; game runtime anchors and display clipping planes are not reconstructed.",
              "sampling": "Source frame rate; original streamed cubic coefficients and dense/constant values remain embedded in source JSON.",
              "reopened_saved_blend": True, "mappings": stored["mappings"], "files": results, "fbx_files": fbx_results, "skipped_json": skipped,
              "errors": errors, "success": not errors and bool(results) and all(result["success"] for result in results + fbx_results)}
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print("CAMERA_BLEND_REPORT " + json.dumps({"file": str(args.report), "success": report["success"], "cameras": sum(result["cameras"] for result in results)}))
    if not report["success"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
