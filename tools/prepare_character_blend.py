"""Prepare an editable Blender character scene while preserving every main asset.

Run through Blender, for example:
  blender --background --factory-startup --python tools/prepare_character_blend.py -- \
    --fbx ExtractedAssets/Characters/Si/character/model.fbx \
    --animation-dir ExtractedAssets/Characters/Si/character/animations \
    --out ExtractedAssets/Characters/Si/character.blend

Source renderers.json visibility is authoritative. Hiding other LOD collections
and shadow proxies is an explicitly recorded display choice inferred from names,
not a reconstruction of Unity's runtime LOD switching. Textures stay external and
use paths relative to the .blend. Custom shader slots remain in JSON properties
and Text blocks; the game shaders are not replaced with guessed Blender shaders.
"""

import argparse
import json
import math
from pathlib import Path
import re
import sys
import traceback

import bpy
from mathutils import Euler, Vector

sys.path.insert(0, str(Path(__file__).resolve().parent))
from validate_character_fbx import action_channels, curve_points


LOD_PATTERN = re.compile(r"(?:^|[_\-. ])lod[_\-. ]?(\d+)(?=$|[_\-. ])", re.IGNORECASE)
SHADOW_PATTERN = re.compile(r"shadow[_\-. ]?proxy", re.IGNORECASE)
BLENDER_SUFFIX = re.compile(r"\.\d{3}$")


def text_document(name, data):
    text = bpy.data.texts.new(name)
    text.from_string(json.dumps(data, ensure_ascii=False, indent=2))
    return text.name


def relative_path(path, output):
    return bpy.path.relpath(str(Path(path).resolve()), start=str(output.parent))


def object_path(obj):
    names = []
    visited = set()
    while obj is not None and obj not in visited:
        visited.add(obj)
        names.append(obj.name)
        obj = obj.parent
    return list(reversed(names))


def suffix_score(actual, expected):
    score = 0
    for left, right in zip(reversed(actual), reversed(expected)):
        if BLENDER_SUFFIX.sub("", left).casefold() != right.casefold():
            break
        score += 1
    return score


def match_renderer(obj, rows):
    """Match identities without merging same-basename renderers or Blender objects."""
    mesh_names = {obj.name, obj.data.name}
    candidates = [row for row in rows if row.get("mesh_name") in mesh_names]
    method = "exact_mesh_name"
    if not candidates:
        candidates = [row for row in rows if row.get("game_object_name") == obj.name]
        method = "exact_object_name"
    if not candidates:
        # Blender appends .001 when equal names coexist. The suffix alone cannot
        # establish identity; require corroborating hierarchy suffixes below.
        base_names = {BLENDER_SUFFIX.sub("", name) for name in mesh_names}
        candidates = [row for row in rows if row.get("mesh_name") in base_names or row.get("game_object_name") in base_names]
        method = "hierarchy_suffix"
    if len(candidates) == 1 and method != "hierarchy_suffix":
        return candidates[0], method, []
    if candidates:
        exact_objects = [row for row in candidates if row.get("game_object_name") == obj.name]
        if len(exact_objects) == 1:
            return exact_objects[0], "mesh_name_and_object_name", []
        scored = [(suffix_score(object_path(obj), row.get("hierarchy_path", "").split("/")), row) for row in candidates]
        highest = max(score for score, _ in scored)
        best = [row for score, row in scored if score == highest]
        if highest >= 2 and len(best) == 1:
            return best[0], "hierarchy_suffix", []
    return None, "ambiguous" if candidates else "unmatched", candidates


def collection(parent, name):
    result = bpy.data.collections.new(name)
    parent.children.link(result)
    return result


def move_object(obj, destination):
    for previous in list(obj.users_collection):
        previous.objects.unlink(obj)
    destination.objects.link(obj)


def slot_key(action, slot):
    return action, slot.handle if slot is not None else None


def shape_target(source, main_meshes, rows):
    """Resolve the source renderer before considering equal shape-channel names."""
    source_keys = set(source.data.shape_keys.key_blocks.keys())
    compatible = [obj for obj in main_meshes if obj.data.shape_keys is not None and
                  source_keys <= set(obj.data.shape_keys.key_blocks.keys())]
    if source in compatible:
        return source, "main_model_identity"
    row, _, _ = match_renderer(source, rows)
    if row:
        exact = [obj for obj in compatible if match_renderer(obj, rows)[0] == row]
        if len(exact) == 1:
            return exact[0], "source_renderer_identity"
    names = {BLENDER_SUFFIX.sub("", source.name), BLENDER_SUFFIX.sub("", source.data.name)}
    candidates = [obj for obj in compatible if names &
                  {BLENDER_SUFFIX.sub("", obj.name), BLENDER_SUFFIX.sub("", obj.data.name)}]
    if len(candidates) == 1:
        return candidates[0], "unique_source_mesh_name"
    scored = [(suffix_score(object_path(source), [BLENDER_SUFFIX.sub("", name) for name in object_path(obj)]), obj)
              for obj in candidates]
    highest = max((score for score, _ in scored), default=0)
    best = [obj for score, obj in scored if score == highest]
    if highest >= 2 and len(best) == 1:
        return best[0], "source_mesh_hierarchy"
    return None, "ambiguous_source_mesh" if candidates else "unmatched_source_mesh"


def remember_shape_targets(actions, source_objects, main_meshes, rows, result):
    """Capture actual Action-slot Key users while temporary FBX meshes exist."""
    source_meshes = [obj for obj in source_objects if obj.type == "MESH" and obj.data.shape_keys is not None]
    for action in actions:
        for slot, _ in action_channels(action):
            if slot is not None and slot.target_id_type != "KEY":
                continue
            users = set(slot.users()) if slot is not None and hasattr(slot, "users") else set()
            sources = []
            for obj in source_meshes:
                keys = obj.data.shape_keys
                animation = keys.animation_data
                if keys in users or (animation is not None and animation.action == action and
                                     (slot is None or animation.action_slot == slot)):
                    sources.append(obj)
            if not sources:
                continue
            entry = {"targets": [], "sources": []}
            for source in sources:
                target, method = shape_target(source, main_meshes, rows)
                entry["sources"].append({"object": source.name, "key": source.data.shape_keys.name,
                                         "hierarchy": "/".join(object_path(source)), "resolution": method,
                                         "target": target.name if target else None})
                if target and all(target.data.shape_keys != existing[0] for existing in entry["targets"]):
                    entry["targets"].append((target.data.shape_keys, target.name))
            result[slot_key(action, slot)] = entry


def target_slots(action, main_objects, shape_targets):
    bindings = []
    for slot, curves in action_channels(action):
        shape_source = shape_targets.get(slot_key(action, slot))
        kind = slot.target_id_type if slot is not None else "KEY" if shape_source else "OBJECT"
        if kind == "KEY":
            # A path such as key_blocks["Smile"].value identifies a channel, not
            # its renderer. Never broadcast it onto other same-named LOD shapes.
            possible = shape_source["targets"] if shape_source else []
        elif kind == "OBJECT":
            skeletal = any(curve.data_path.startswith("pose.bones[") for curve in curves)
            possible = [(obj, obj.name) for obj in main_objects if not skeletal or obj.type == "ARMATURE"]
        else:
            continue
        scored = []
        for target, name in possible:
            valid = 0
            for curve in curves:
                try:
                    target.path_resolve(curve.data_path)
                    valid += 1
                except (ValueError, KeyError, AttributeError):
                    pass
            if valid:
                scored.append((valid, target, name))
        if not scored:
            continue
        highest = max(item[0] for item in scored)
        best = [item for item in scored if item[0] == highest]
        # Multiple Key targets require actual source users, captured before the
        # temporary objects were removed. Other ambiguous targets stay unbound.
        if kind != "KEY" and len(best) != 1:
            continue
        for valid, target, name in best:
            bindings.append({"slot": slot, "target": target, "target_name": name,
                             "target_type": kind, "slot_identifier": slot.identifier if slot is not None else None,
                             "valid_curve_paths": valid, "source_curves": len(curves)})
    return bindings


def bind_action(action, binding):
    target = binding["target"]
    target.animation_data_create()
    target.animation_data.action = action
    if binding["slot"] is not None:
        target.animation_data.action_slot = binding["slot"]


def prepare(args):
    source = Path(args.fbx).resolve()
    output = Path(args.out).resolve()
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.fbx(filepath=str(source), use_anim=True)
    main_objects = list(bpy.context.scene.objects)
    main_meshes = [obj for obj in main_objects if obj.type == "MESH"]
    original_mesh_count = len(main_meshes)
    original_vertex_count = sum(len(obj.data.vertices) for obj in main_meshes)
    report = {"schema": 1, "source_fbx": str(source), "blend": str(output), "blender": bpy.app.version_string,
              "errors": [], "warnings": [], "assumptions": [], "meshes": [], "animations": [], "source_control_rigs": []}
    metadata_path = Path(args.renderers).resolve() if args.renderers else source.parent / "renderers.json"
    if args.renderers and not metadata_path.is_file():
        raise FileNotFoundError(f"Renderer metadata does not exist: {metadata_path}")
    rows = json.loads(metadata_path.read_text(encoding="utf-8-sig")) if metadata_path.is_file() else []
    if not isinstance(rows, list) or any(not isinstance(row, dict) for row in rows):
        raise ValueError("Renderer metadata must be an array of renderer objects")
    report["renderer_metadata"] = str(metadata_path) if rows else None
    if not rows:
        report["assumptions"].append("No renderers.json supplied; source active/enabled states are unknown. Imported visibility and name-inferred display grouping are used.")
    report["assumptions"].append(f"Names infer LOD membership. Only LOD {args.lod} and non-LOD meshes are shown by default; shadow-proxy collections are hidden. All objects remain editable.")
    report["assumptions"].append("Custom material slots and source shaders are retained as metadata. Blender's imported standard material is a preview of available FBX channels.")

    character = collection(bpy.context.scene.collection, source.parent.name)
    rig_collection = collection(character, "Rig and hierarchy")
    auxiliary = collection(character, "Animation sources - unmatched morph assets")
    auxiliary.hide_viewport = True
    auxiliary.hide_render = True
    groups = {}
    for obj in main_objects:
        if obj.type != "MESH":
            move_object(obj, rig_collection)
            continue
        original_visible = obj.visible_get()
        original_hidden = obj.hide_get()
        original_render_hidden = obj.hide_render
        row, method, candidates = match_renderer(obj, rows)
        ancestry = "/".join(object_path(obj))
        annotation = row.get("lod_annotation") if row else None
        match = LOD_PATTERN.search(ancestry)
        lod = int(annotation["inferred_level"]) if annotation else int(match.group(1)) if match else None
        shadow = bool(SHADOW_PATTERN.search(ancestry))
        group_name = "Shadow proxies" if shadow else f"LOD {lod}" if lod is not None else "Other meshes"
        hidden_group = shadow or (lod is not None and lod != args.lod)
        if group_name not in groups:
            groups[group_name] = collection(character, group_name)
            groups[group_name].hide_viewport = hidden_group
            groups[group_name].hide_render = hidden_group
        source_visible = row.get("effective_visible") if row else None
        if source_visible is None and candidates:
            possibilities = {candidate.get("effective_visible") for candidate in candidates}
            if len(possibilities) == 1:
                source_visible = possibilities.pop()
                method += "_unanimous_visibility"
            else:
                source_visible = False
                report["warnings"].append(f"Ambiguous renderer visibility for {obj.name}; hidden conservatively, with all candidates retained in custom properties.")
        if source_visible is None:
            source_visible = original_visible
        move_object(obj, groups[group_name])
        obj.hide_set(not source_visible)
        obj.hide_render = not source_visible
        obj["endfield_import_visible"] = original_visible
        obj["endfield_import_hidden"] = original_hidden
        obj["endfield_import_hide_render"] = original_render_hidden
        obj["endfield_source_visibility_known"] = bool(row or candidates)
        obj["endfield_source_effective_visible"] = bool(source_visible)
        obj["endfield_renderer_match"] = method
        obj["endfield_display_group"] = group_name
        obj["endfield_lod_inference_authoritative"] = False
        if row:
            obj["endfield_renderer_json"] = json.dumps(row, ensure_ascii=False)
            obj["endfield_source_hierarchy"] = row.get("hierarchy_path", "")
        elif candidates:
            obj["endfield_renderer_candidates_json"] = json.dumps(candidates, ensure_ascii=False)
        report["meshes"].append({"object": obj.name, "data": obj.data.name, "vertices": len(obj.data.vertices),
                                  "renderer_match": method, "source_hierarchy": row.get("hierarchy_path") if row else None,
                                  "source_effective_visible": bool(source_visible), "source_visibility_known": bool(row or candidates),
                                  "inferred_lod": lod, "shadow_proxy": shadow, "collection": group_name,
                                  "default_visible": bool(source_visible and not hidden_group)})
    report["metadata_matches"] = sum(bool(obj.get("endfield_renderer_json")) for obj in main_meshes)
    report["metadata_unmatched"] = original_mesh_count - report["metadata_matches"]
    if rows:
        report["renderer_text"] = text_document("Endfield source renderers.json", rows)

    material_path = source.parent / "materials.json"
    if material_path.is_file():
        materials = json.loads(material_path.read_text(encoding="utf-8-sig"))
        report["material_text"] = text_document("Endfield source materials.json", materials)
        material_documents = {}
        for document in materials:
            material_documents.setdefault(document["name"], []).append(document)
            for slot in document.get("texture_slots", []):
                if not slot.get("file"):
                    continue
                path = (source.parent / slot["file"]).resolve()
                if not path.is_file():
                    report["errors"].append(f"Missing texture: {path}")
                    continue
                image = bpy.data.images.load(str(path), check_existing=True)
                image.use_fake_user = True
        for material in bpy.data.materials:
            documents = material_documents.get(material.name, [])
            if documents:
                material["endfield_source_materials_json"] = json.dumps(documents, ensure_ascii=False)
        bpy.context.scene["endfield_materials_json"] = relative_path(material_path, output)

    animation_files = [Path(value).resolve() for value in args.animation_fbx]
    for directory in args.animation_dir:
        animation_files.extend(sorted(Path(directory).resolve().rglob("*.fbx")))
    # Equal basenames from different source folders remain distinct.
    animation_files = [path for path in dict.fromkeys(animation_files) if path != source]
    main_actions = set(bpy.data.actions)
    action_sources = {action: source for action in main_actions}
    shape_targets = {}
    remember_shape_targets(main_actions, main_objects, main_meshes, rows, shape_targets)
    for path in animation_files:
        previous_objects = set(bpy.data.objects)
        previous_actions = set(bpy.data.actions)
        bpy.ops.import_scene.fbx(filepath=str(path), use_anim=True)
        imported_actions = set(bpy.data.actions) - previous_actions
        imported_objects = set(bpy.data.objects) - previous_objects
        path_roles = {part.casefold() for part in path.parts}
        if path_roles & {"source-controls", "unresolved-transforms"}:
            # This folder is the exporter's explicit supplemental-asset role.
            # Virtual controls are source motion, not playable skeleton bones.
            # Keep their actual imported rig and native actions together.
            unresolved = "unresolved-transforms" in path_roles
            role = "unresolved_source_transforms" if unresolved else "virtual_facial_source_controls"
            controls = collection(character, "Animation sources - unresolved transforms" if unresolved else "Animation sources - virtual facial controls")
            controls.hide_viewport = True
            controls.hide_render = True
            for obj in imported_objects:
                obj["endfield_animation_role"] = role
                obj["endfield_auxiliary_source_fbx"] = relative_path(path, output)
                obj["endfield_auxiliary_source_hierarchy"] = "/".join(object_path(obj))
                move_object(obj, controls)
            for action in imported_actions:
                action.use_fake_user = True
                action["endfield_animation_role"] = role
                action["endfield_source_fbx"] = relative_path(path, output)
            report["source_control_rigs"].append({"source_fbx": str(path), "collection": controls.name, "role": role,
                "objects": sorted(obj.name for obj in imported_objects),
                "armatures": [{"object": obj.name, "bones": len(obj.data.bones)} for obj in sorted(imported_objects, key=lambda obj: obj.name) if obj.type == "ARMATURE"],
                "actions": sorted(action.name for action in imported_actions)})
            continue
        remember_shape_targets(imported_actions, imported_objects, main_meshes, rows, shape_targets)
        # Resolve while every imported ancestor still exists. Cleanup order is
        # arbitrary, so resolving after removing parents could lose identity.
        imported_shapes = {obj: (shape_target(obj, main_meshes, rows), "/".join(object_path(obj)))
                           for obj in imported_objects if obj.type == "MESH" and obj.data.shape_keys is not None}
        for action in imported_actions:
            action.use_fake_user = True
            action_sources[action] = path
        for obj in imported_objects:
            if obj.type == "MESH" and obj.data.shape_keys is not None:
                # Preserve unmatched morph geometry even if its animation cannot
                # be targeted to the main mesh. Its source FBX also remains intact.
                (matched, resolution), source_hierarchy = imported_shapes[obj]
                if matched is None:
                    matrix = obj.matrix_world.copy()
                    obj.parent = None
                    obj.matrix_world = matrix
                    for modifier in list(obj.modifiers):
                        if modifier.type == "ARMATURE":
                            obj.modifiers.remove(modifier)
                    move_object(obj, auxiliary)
                    obj["endfield_auxiliary_source_fbx"] = relative_path(path, output)
                    obj["endfield_auxiliary_source_hierarchy"] = source_hierarchy
                    obj["endfield_auxiliary_resolution"] = resolution
                    report["warnings"].append(f"Unmatched morph mesh {obj.name} retained in hidden animation-source collection")
                    continue
            data = obj.data
            kind = obj.type
            bpy.data.objects.remove(obj, do_unlink=True)
            if data is not None and data.users == 0 and kind in {"ARMATURE", "MESH"}:
                (bpy.data.armatures if kind == "ARMATURE" else bpy.data.meshes).remove(data)

    candidates = []
    for action, path in sorted(action_sources.items(), key=lambda pair: (str(pair[1]), pair[0].name)):
        action.use_fake_user = True
        action["endfield_source_fbx"] = relative_path(path, output)
        bindings = target_slots(action, main_objects, shape_targets)
        targets = [{key: value for key, value in binding.items() if key not in {"target", "slot"}} for binding in bindings]
        action["endfield_targets_json"] = json.dumps(targets, ensure_ascii=False)
        shape_sources = [source for (candidate, _), entry in shape_targets.items() if candidate == action
                         for source in entry["sources"]]
        report["animations"].append({"action": action.name, "source_fbx": str(path), "bindings": targets,
                                     "source_shape_bindings": shape_sources})
        if not bindings:
            report["warnings"].append(f"Action {action.name} has no unambiguous compatible main-model target; all curves remain preserved for manual binding.")
        candidates.append((action, bindings))
    preview_pattern = re.compile(args.preview_animation, re.IGNORECASE) if args.preview_animation else None
    preview = [(action, bindings) for action, bindings in candidates if bindings and
               (preview_pattern.search(action.name) if preview_pattern else re.search(r"idle|stand", action.name, re.IGNORECASE))]
    if preview_pattern and not preview:
        report["warnings"].append(f"No compatible action matches preview regex {args.preview_animation!r}; using the first compatible action.")
    if not preview:
        preview = [(action, bindings) for action, bindings in candidates if bindings]
    if preview and not args.bind_pose:
        action, bindings = preview[0]
        for binding in bindings:
            bind_action(action, binding)
        frames = [frame for _, curves in action_channels(action) for curve in curves for frame, _ in curve_points(curve) if math.isfinite(frame)]
        if frames:
            bpy.context.scene.frame_start = math.floor(min(frames))
            bpy.context.scene.frame_end = math.ceil(max(frames))
            bpy.context.scene.frame_set(bpy.context.scene.frame_start)
        report["preview_action"] = action.name
    else:
        report["preview_action"] = None

    image_rows = []
    for image in bpy.data.images:
        if image.source in {"GENERATED", "VIEWER"} or image.packed_file:
            continue
        path = Path(bpy.path.abspath(image.filepath, library=image.library)).resolve()
        image.filepath = relative_path(path, output)
        image_rows.append({"name": image.name, "file": image.filepath, "exists": path.is_file()})
    report["external_images"] = image_rows
    report["preserved"] = {"main_objects": len(main_objects), "main_meshes": original_mesh_count,
                           "main_vertices": original_vertex_count, "main_armatures": sum(obj.type == "ARMATURE" for obj in main_objects),
                           "actions": len(bpy.data.actions), "shape_key_meshes": sum(obj.data.shape_keys is not None for obj in main_meshes),
                           "source_control_armatures": sum(len(item["armatures"]) for item in report["source_control_rigs"]),
                           "source_control_actions": sum(len(item["actions"]) for item in report["source_control_rigs"])}
    report["visible"] = {"meshes": sum(row["default_visible"] for row in report["meshes"]),
                         "vertices": sum(row["vertices"] for row in report["meshes"] if row["default_visible"])}
    bpy.context.scene["endfield_source_fbx"] = relative_path(source, output)
    bpy.context.scene["endfield_visibility_policy"] = "Source active/enabled state; name-inferred LOD display choice, all assets preserved"
    bpy.context.view_layer.update()
    visible_meshes = [obj for obj in main_meshes if obj.visible_get()]
    if visible_meshes:
        corners = [obj.matrix_world @ Vector(corner) for obj in visible_meshes for corner in obj.bound_box]
        minimum = Vector(tuple(min(value[index] for value in corners) for index in range(3)))
        maximum = Vector(tuple(max(value[index] for value in corners) for index in range(3)))
        center, size = (minimum + maximum) / 2, max(maximum - minimum)
        for screen in bpy.data.screens:
            for area in screen.areas:
                if area.type == "VIEW_3D":
                    space = area.spaces.active
                    space.clip_start = max(1e-6, size / 10000)
                    space.clip_end = max(100, size * 100)
                    space.shading.type = "MATERIAL"
                    space.region_3d.view_location = center
                    space.region_3d.view_distance = max(0.01, size * 1.8)
                    space.region_3d.view_rotation = Euler((math.radians(75), 0, math.radians(20)), "XYZ").to_quaternion()
        bpy.ops.object.select_all(action="DESELECT")
        for obj in visible_meshes:
            obj.select_set(True)
        bpy.context.view_layer.objects.active = visible_meshes[0]
    if len([obj for obj in bpy.context.scene.objects if obj in main_objects and obj.type == "MESH"]) != original_mesh_count:
        report["errors"].append("Preparation changed the main mesh inventory")
    report["success"] = not report["errors"]
    text_document("Endfield preparation report.json", report)
    output.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=str(output), relative_remap=False)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fbx", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--report", help="Defaults to <blend stem>.prepared-report.json")
    parser.add_argument("--renderers", help="Defaults to renderers.json alongside the main FBX")
    parser.add_argument("--animation-fbx", action="append", default=[])
    parser.add_argument("--animation-dir", action="append", default=[])
    parser.add_argument("--preview-animation", help="Regex selecting the initially active action; defaults to an idle/stand action")
    parser.add_argument("--bind-pose", action="store_true", help="Keep the imported main model's initial pose")
    parser.add_argument("--lod", type=int, default=0, help="Name-inferred LOD collection shown by default")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else [])
    output = Path(args.out).resolve()
    if output.suffix.lower() != ".blend" or args.lod < 0:
        parser.error("--out must name a .blend file and --lod must be nonnegative")
    report_path = Path(args.report).resolve() if args.report else output.with_suffix(".prepared-report.json")
    if report_path.suffix.lower() != ".json":
        parser.error("--report must name a JSON file")
    try:
        report = prepare(args)
    except Exception:
        report = {"schema": 1, "source_fbx": str(Path(args.fbx).resolve()), "blend": str(output),
                  "success": False, "errors": [traceback.format_exc()]}
    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False), encoding="utf-8")
    print("BLEND_PREPARED", json.dumps({"success": report["success"], "blend": str(output), "report": str(report_path), "errors": report.get("errors", [])}))
    if not report["success"]:
        raise SystemExit(2)


if __name__ == "__main__":
    main()
