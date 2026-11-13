"""Reopen a prepared character and verify its preserved inventory and motion.

Run using Blender, for example:
  blender --background --factory-startup --python tools/validate_prepared_blend.py -- \
    --blend ExtractedAssets/Characters/Si/character/Si.blend --out verification.json \
    --expect-motion --expect-deformation

This reads the saved .blend in a fresh scene. It does not save changes to the
input. Motion is evaluated on the saved original rig and visible meshes; the
report records the bounded sampling scope instead of implying every frame passed.
"""

import argparse
import json
from pathlib import Path
import sys
import traceback

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
from validate_character_fbx import action_channels, readable_image, sample_motion, sample_morph_motion, summarize_action


def saved_shape_targets(actions, meshes, prepared, report):
    """Use saved renderer identities, never equal channel names, for Key actions."""
    result = {}
    by_name = {obj.name: obj for obj in meshes}
    animations = {row["action"]: row for row in prepared.get("animations", [])}
    for action in actions:
        bindings = json.loads(action.get("endfield_targets_json", "[]"))
        key_slots = [slot for slot, _ in action_channels(action) if slot is not None and slot.target_id_type == "KEY"]
        for binding in bindings:
            if binding.get("target_type") != "KEY":
                continue
            mesh = by_name.get(binding["target_name"])
            if mesh is None or mesh.data.shape_keys is None:
                report["errors"].append(f"Saved morph target is missing: {action.name} -> {binding['target_name']}")
                continue
            identifier = binding.get("slot_identifier")
            candidates = [slot for slot in key_slots if slot.identifier == identifier] if identifier else key_slots
            if len(candidates) != 1:
                report["errors"].append(f"Saved morph slot is ambiguous: {action.name} -> {binding['target_name']}")
                continue
            slot = candidates[0]
            entry = result.setdefault((action, slot.handle), {"targets": [], "sources": []})
            if all(target != mesh.data.shape_keys for target, _ in entry["targets"]):
                entry["targets"].append((mesh.data.shape_keys, mesh.name))
            entry["sources"].extend(source for source in animations.get(action.name, {}).get("source_shape_bindings", [])
                                    if source.get("target") == mesh.name)
        if key_slots and not any(candidate == action for candidate, _ in result):
            report["warnings"].append(f"Saved Key action has no exact recorded mesh target: {action.name}")
    return result


def preparation_report():
    for text in bpy.data.texts:
        if text.name.startswith("Endfield preparation report.json"):
            return json.loads(text.as_string())
    raise ValueError("The saved scene does not contain an Endfield preparation report")


def verify(args):
    path = Path(args.blend).resolve()
    bpy.ops.wm.open_mainfile(filepath=str(path))
    prepared = preparation_report()
    meshes = [obj for obj in bpy.context.scene.objects if obj.type == "MESH" and "endfield_display_group" in obj]
    visible = [obj for obj in meshes if obj.visible_get()]
    source_roles = {"virtual_facial_source_controls", "unresolved_source_transforms"}
    rigs = [obj for obj in bpy.context.scene.objects if obj.type == "ARMATURE" and obj.get("endfield_animation_role") not in source_roles]
    auxiliary_rigs = [obj for obj in bpy.context.scene.objects if obj.type == "ARMATURE" and obj.get("endfield_animation_role") in source_roles]
    actions = sorted(bpy.data.actions, key=lambda action: action.name)
    report = {"schema": 1, "blend": str(path), "blender": bpy.app.version_string,
              "errors": [], "warnings": [], "source_fbx": bpy.context.scene.get("endfield_source_fbx")}
    report["inventory"] = {"main_meshes": len(meshes), "main_vertices": sum(len(obj.data.vertices) for obj in meshes),
                           "main_armatures": len(rigs), "actions": len(actions),
                           "shape_key_meshes": sum(obj.data.shape_keys is not None for obj in meshes)}
    if "source_control_armatures" in prepared["preserved"]:
        report["inventory"]["source_control_armatures"] = len(auxiliary_rigs)
        report["inventory"]["source_control_actions"] = sum(action.get("endfield_animation_role") in source_roles for action in actions)
    report["inventory_comparison"] = {}
    for key, actual in report["inventory"].items():
        expected = prepared["preserved"].get(key)
        report["inventory_comparison"][key] = {"expected": expected, "actual": actual, "equal": actual == expected}
        if expected != actual:
            report["errors"].append(f"Saved inventory differs for {key}: expected {expected}, found {actual}")
    report["visible"] = {"meshes": len(visible), "vertices": sum(len(obj.data.vertices) for obj in visible),
                         "names": [obj.name for obj in visible]}
    for key in ("meshes", "vertices"):
        if report["visible"][key] != prepared["visible"][key]:
            report["errors"].append(f"Default visible {key} changed after save/reopen")
    report["source_hidden"] = [obj.name for obj in meshes if obj.get("endfield_source_visibility_known") and
                               not obj.get("endfield_source_effective_visible")]
    for obj in visible:
        if obj.name in report["source_hidden"]:
            report["errors"].append(f"Source-hidden renderer became visible: {obj.name}")
    report["collections"] = [{"name": item.name, "meshes": sum(obj.type == "MESH" for obj in item.objects),
                              "hide_viewport": item.hide_viewport, "hide_render": item.hide_render}
                             for item in bpy.data.collections]
    image_paths = set()
    report["images"] = []
    for image in bpy.data.images:
        if image.source in {"GENERATED", "VIEWER"} or image.packed_file:
            continue
        resolved = Path(bpy.path.abspath(image.filepath, library=image.library)).resolve()
        row = {"name": image.name, "file": image.filepath, "exists": resolved.is_file(),
               "relative": image.filepath.startswith("//")}
        report["images"].append(row)
        image_paths.add(resolved)
        if not row["exists"] or not row["relative"]:
            report["errors"].append(f"Saved texture path is missing or absolute: {image.filepath}")
    report["decoded_images"] = [readable_image(image_path) for image_path in sorted(image_paths)] if args.decode_images else []
    if any(not row["decoded"] for row in report["decoded_images"]):
        report["errors"].append("A saved texture failed Blender image decoding")
    summaries = [summarize_action(action) for action in actions]
    report["actions"] = summaries
    if any(row["nonfinite_points"] for row in summaries):
        report["errors"].append("Saved animation has nonfinite keyframes")
    varying = [action for action, summary in zip(actions, summaries) if summary["varying_curves"] and action.get("endfield_animation_role") not in source_roles]
    tested = varying if args.motion_actions == 0 else varying[:args.motion_actions]
    report["motion_sampling"] = {"varying_actions": len(varying), "tested_actions": len(tested),
                                 "samples_per_action": args.motion_frames,
                                 "mesh_scope": "Three largest visible meshes linked to the original rig, up to 32 vertices each",
                                 "results": [row for action in tested for row in sample_motion(action, rigs, args.motion_frames, visible)]}
    motion = report["motion_sampling"]["results"]
    if any(row["nonfinite_transforms"] or row["nonfinite_deformation"] for row in motion):
        report["errors"].append("Saved scene evaluation produced nonfinite bone or vertex coordinates")
    if args.expect_motion and not any(row["changed_bones"] for row in motion):
        report["errors"].append("Expected original-rig bone motion after reopening")
    if args.expect_deformation and not any(row["changed_vertices"] for row in motion):
        report["errors"].append("Expected visible mesh deformation after reopening")
    shape_targets = saved_shape_targets(tested, meshes, prepared, report)
    report["morph_sampling"] = {"samples_per_action": args.motion_frames,
                                "mesh_scope": "Exact saved source-renderer targets; shape-only evaluation with armature modifiers temporarily disabled",
                                "results": [row for action in tested for row in sample_morph_motion(action, shape_targets, args.motion_frames, meshes)]}
    morph = report["morph_sampling"]["results"]
    if any(row["nonfinite_values"] or row["nonfinite_vertices"] for row in morph):
        report["errors"].append("Saved morph evaluation produced nonfinite channel values or vertex coordinates")
    if args.expect_morph_motion and not any(row["changed_channels"] and row["changed_vertices"] for row in morph):
        report["errors"].append("Expected exact-target shape channels and vertices to change after reopening")
    control_results = []
    report["source_control_rigs"] = prepared.get("source_control_rigs", [])
    for source in report["source_control_rigs"]:
        role = source.get("role", "virtual_facial_source_controls")
        control_collection = bpy.data.collections.get(source["collection"])
        if control_collection is None or not control_collection.hide_viewport or not control_collection.hide_render:
            report["errors"].append(f"Supplemental source-control collection is missing or no longer hidden: {source['collection']}")
        objects = [bpy.data.objects.get(name) for name in source["objects"]]
        if any(obj is None or obj.get("endfield_animation_role") != role for obj in objects):
            report["errors"].append(f"Supplemental source-control objects or role metadata changed: {source['source_fbx']}")
        source_rigs = []
        for expected in source["armatures"]:
            rig = bpy.data.objects.get(expected["object"])
            if rig is None or rig.type != "ARMATURE" or len(rig.data.bones) != expected["bones"]:
                report["errors"].append(f"Supplemental source-control rig inventory changed: {expected['object']}")
            else:
                source_rigs.append(rig)
        source_actions = [bpy.data.actions.get(name) for name in source["actions"]]
        if any(action is None or action.get("endfield_animation_role") != role for action in source_actions):
            report["errors"].append(f"Supplemental source-control action inventory changed: {source['source_fbx']}")
        if control_collection is None:
            continue
        collection_hidden = control_collection.hide_viewport
        object_states = [(obj, obj.hide_get(), obj.hide_viewport) for obj in objects if obj is not None]
        try:
            control_collection.hide_viewport = False
            for obj, _, _ in object_states:
                obj.hide_set(False)
                obj.hide_viewport = False
            source_actions = [action for action in source_actions if action is not None and summarize_action(action)["varying_curves"]]
            if args.motion_actions:
                source_actions = source_actions[:args.motion_actions]
            control_results.extend(row for action in source_actions for row in sample_motion(action, source_rigs, args.motion_frames, []))
        finally:
            for obj, hidden, viewport_hidden in object_states:
                obj.hide_set(hidden)
                obj.hide_viewport = viewport_hidden
            control_collection.hide_viewport = collection_hidden
    report["source_control_motion_sampling"] = {"scope": "Exact retained supplemental rig and source actions; never applied to the main character skeleton",
                                                 "samples_per_action": args.motion_frames, "results": control_results}
    if any(row["nonfinite_transforms"] for row in control_results):
        report["errors"].append("Supplemental source-control motion produced nonfinite transforms")
    report["success"] = not report["errors"]
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--blend", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--motion-frames", type=int, default=3)
    parser.add_argument("--motion-actions", type=int, default=0, help="0 checks every varying action")
    parser.add_argument("--decode-images", action="store_true", help="Force full Blender decoding of every unique image")
    parser.add_argument("--expect-motion", action="store_true")
    parser.add_argument("--expect-deformation", action="store_true")
    parser.add_argument("--expect-morph-motion", action="store_true")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else [])
    if args.motion_frames < 2 or args.motion_actions < 0:
        parser.error("motion-frames must be at least 2 and motion-actions must be nonnegative")
    if Path(args.blend).suffix.lower() != ".blend" or Path(args.out).suffix.lower() != ".json":
        parser.error("--blend must name a .blend file and --out a JSON file")
    if Path(args.out).resolve() == Path(args.blend).resolve():
        parser.error("The report must not replace the input blend")
    try:
        report = verify(args)
    except Exception:
        report = {"schema": 1, "blend": str(Path(args.blend).resolve()), "success": False,
                  "errors": [traceback.format_exc()]}
    output = Path(args.out).resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False), encoding="utf-8")
    print("BLEND_VERIFY", json.dumps({"success": report["success"], "report": str(output), "errors": report["errors"]}))
    if not report["success"]:
        raise SystemExit(2)


if __name__ == "__main__":
    main()
