"""Verify exported characters by importing them in Blender, without changing inputs.

Example (run with Blender's Python, not a standalone Python interpreter):
  blender --background --factory-startup --python tools/validate_character_fbx.py -- \
    --fbx ExtractedAssets/Si/character/model.fbx --out ExtractedAssets/Si/blender-check.json \
    --expect-skinned --expect-animation --expect-motion --blend ExtractedAssets/Si/character.blend

Directories passed to --fbx are searched recursively. Each file is imported into a
fresh scene. Blender 4.4+ layered action slots and older action curves are supported.
The JSON records what was checked, including the bounded motion sampling scope.
"""

import argparse
from collections import Counter
import json
import math
from pathlib import Path
import re
import sys
import traceback

import bpy


def action_channels(action):
    """Return (slot, curves) groups without assuming legacy Action.fcurves exists."""
    groups = []
    for layer in getattr(action, "layers", ()):
        for strip in layer.strips:
            for bag in getattr(strip, "channelbags", ()):
                slot = next((slot for slot in action.slots if slot.handle == bag.slot_handle), None)
                groups.append((slot, list(bag.fcurves)))
    if not groups:
        curves = list(getattr(action, "fcurves", ()))
        if curves:
            groups.append((None, curves))
    return groups


def curve_points(curve):
    points = list(curve.keyframe_points) + list(curve.sampled_points)
    return [(float(point.co[0]), float(point.co[1])) for point in points]


def summarize_action(action):
    channels = action_channels(action)
    curves = [curve for _, group in channels for curve in group]
    points = [point for curve in curves for point in curve_points(curve)]
    frames = [frame for frame, _ in points if math.isfinite(frame)]
    varying = 0
    for curve in curves:
        values = [value for _, value in curve_points(curve) if math.isfinite(value)]
        varying += bool(values and max(values) - min(values) > 1e-7)
    return {
        "name": action.name,
        "slots": len(getattr(action, "slots", ())),
        "curves": len(curves),
        "keyframes": len(points),
        "varying_curves": varying,
        "frame_range": [min(frames), max(frames)] if frames else None,
        "nonfinite_points": sum(not math.isfinite(frame) or not math.isfinite(value) for frame, value in points),
    }


def readable_image(path):
    image = None
    try:
        image = bpy.data.images.load(str(path), check_existing=False)
        # Reading pixels forces Blender's actual image decoder, beyond a header check.
        pixel = [float(value) for value in image.pixels[:4]]
        width, height = image.size
        success = width > 0 and height > 0 and bool(pixel) and all(math.isfinite(value) for value in pixel)
        return {"path": str(path), "width": width, "height": height, "decoded": success}
    except Exception as exception:
        return {"path": str(path), "decoded": False, "error": str(exception)}
    finally:
        if image is not None:
            bpy.data.images.remove(image)


def verify_raw_triangle_cleanup(path, meshes, expected):
    """Prove exact importer cleanup from the preserved binary FBX index arrays."""
    from io_scene_fbx import parse_fbx

    root, version = parse_fbx.parse(str(path))
    objects = next(element for element in root.elems if element.id == b"Objects")
    rows = []
    for geometry in objects.elems:
        if geometry.id != b"Geometry":
            continue
        indices = next((element.props[0] for element in geometry.elems if element.id == b"PolygonVertexIndex"), None)
        if indices is None:
            continue
        name = geometry.props[1].split(b"\0", 1)[0].decode("utf-8", errors="strict")
        polygons, face = [], []
        for index in indices:
            face.append(-index - 1 if index < 0 else index)
            if index < 0:
                polygons.append(face)
                face = []
        if face:
            raise ValueError(f"Unterminated raw FBX polygon: {name}")
        triangles_only = all(len(face) == 3 for face in polygons)
        degenerate = sum(len(set(face)) < 3 for face in polygons)
        valid = Counter(tuple(sorted(face)) for face in polygons if len(set(face)) >= 3)
        duplicates = sum(count - 1 for count in valid.values())
        matches = [obj for obj in meshes if obj.data.name == name or obj.name == name]
        imported = matches[0] if len(matches) == 1 else None
        if imported is not None:
            imported.data.calc_loop_triangles()
        row = {"geometry": name, "raw_polygons": len(polygons),
               "raw_triangles": sum(max(0, len(face) - 2) for face in polygons),
               "all_polygons_are_triangles": triangles_only,
               "degenerate_triangles": degenerate, "duplicate_valid_triangle_vertex_sets": duplicates,
               "expected_unique_valid_triangles": len(valid),
               "imported_object": imported.name if imported is not None else None,
               "imported_triangles": len(imported.data.loop_triangles) if imported is not None else None}
        row["exact_cleanup_match"] = triangles_only and imported is not None and row["imported_triangles"] == len(valid)
        rows.append(row)
    raw_triangles = sum(row["raw_triangles"] for row in rows)
    imported_triangles = sum(len(obj.data.loop_triangles) for obj in meshes)
    removed = sum(row["degenerate_triangles"] + row["duplicate_valid_triangle_vertex_sets"] for row in rows)
    proven = bool(rows) and len(rows) == len(meshes) and all(row["exact_cleanup_match"] for row in rows) and \
        raw_triangles == expected and imported_triangles == raw_triangles - removed
    return {"fbx_version": version, "raw_triangles": raw_triangles, "imported_triangles": imported_triangles,
            "degenerate_triangles": sum(row["degenerate_triangles"] for row in rows),
            "duplicate_valid_triangle_vertex_sets": sum(row["duplicate_valid_triangle_vertex_sets"] for row in rows),
            "all_source_triangles_preserved_in_fbx": raw_triangles == expected,
            "exact_importer_cleanup_proven": proven, "geometries": rows}


def runtime_geometry_proof(expected, renderers):
    """A runtime placeholder is explicit source metadata, never missing geometry."""
    return expected.get("GeometrySource") == "runtime_populated" and expected.get("Meshes") == 0 and \
        isinstance(renderers, list) and bool(renderers) and all(
            isinstance(row, dict) and row.get("mesh_pointer_file_id") == 0 and
            row.get("mesh_pointer_path_id") == 0 and row.get("mesh_pointer_is_null") is True and
            row.get("mesh_resolved") is False for row in renderers)


def motion_mesh_samples(curves, rig, meshes):
    """Sample vertices actually influenced by the clip's animated bone paths."""
    animated = set()
    named = set()
    for curve in curves:
        match = re.match(r'^pose\.bones\[("(?:\\.|[^"\\])*")\]', curve.data_path)
        if not match:
            continue
        name = json.loads(match.group(1))
        named.add(name)
        values = [value for _, value in curve_points(curve) if math.isfinite(value)]
        if values and max(values) - min(values) > 1e-7:
            animated.add(name)
    animated = animated or named
    # Child bones and rigid bone children inherit their ancestor's movement.
    affected = set(animated)
    for name in animated:
        bone = rig.data.bones.get(name)
        if bone is not None:
            affected.update(child.name for child in bone.children_recursive)
    candidates = []
    for obj in meshes:
        modified = any(modifier.type == "ARMATURE" and modifier.object == rig for modifier in obj.modifiers)
        rigid = obj.parent == rig and obj.parent_type == "BONE"
        if not modified and not rigid:
            continue
        groups = {group.index for group in obj.vertex_groups if group.name in affected}
        eligible = [vertex.index for vertex in obj.data.vertices if
                    (rigid and obj.parent_bone in affected) or
                    any(weight.group in groups and weight.weight > 1e-7 for weight in vertex.groups)]
        candidates.append((obj, eligible))
    candidates.sort(key=lambda pair: (len(pair[1]), len(pair[0].data.vertices)), reverse=True)
    selection = []
    for obj, eligible in candidates[:3]:
        available = eligible or list(range(len(obj.data.vertices)))
        indexes = sorted(set(available[round(index * (len(available) - 1) / 31)]
                             for index in range(32))) if available else []
        selection.append((obj, indexes, len(eligible)))
    return selection


def sample_motion(action, armatures, sample_count, meshes):
    result = []
    from mathutils import Vector
    bpy.context.view_layer.update()
    bounds = [tuple(obj.matrix_world @ Vector(corner)) for obj in meshes for corner in obj.bound_box]
    minimum = [min(point[axis] for point in bounds) for axis in range(3)] if bounds else [0.0] * 3
    maximum = [max(point[axis] for point in bounds) for axis in range(3)] if bounds else [0.0] * 3
    diagonal = math.sqrt(sum((high - low) ** 2 for low, high in zip(minimum, maximum)))
    # Blender vertex/matrix storage uses single precision. Require motion above
    # both one millionth of the imported model's size and several float ULPs at
    # its world position, so centimetre/meter imports use the same relative test.
    precision_floor = max((abs(value) for point in bounds for value in point), default=0.0) * 2 ** -20
    vertex_tolerance = max(diagonal * 1e-6, precision_floor, 1e-12)
    for slot, curves in action_channels(action):
        if slot is not None and slot.target_id_type != "OBJECT":
            continue
        frames = [frame for curve in curves for frame, _ in curve_points(curve) if math.isfinite(frame)]
        if not frames:
            continue
        first, last = min(frames), max(frames)
        samples = sorted(set(first + (last - first) * index / max(1, sample_count - 1) for index in range(sample_count)))
        # Include genuine key times as well as evenly spaced frames, so short or
        # nonuniform motion cannot be missed solely by the sampling grid.
        unique_keys = sorted(set(frames))
        if len(unique_keys) > 1:
            samples.append(unique_keys[len(unique_keys) // 2])
        samples = sorted(set(samples))
        for rig in armatures:
            valid_paths = 0
            for curve in curves:
                try:
                    rig.path_resolve(curve.data_path)
                    valid_paths += 1
                except (ValueError, KeyError, AttributeError):
                    pass
            if not valid_paths:
                continue
            rig.animation_data_create()
            previous_action = rig.animation_data.action
            previous_slot = getattr(rig.animation_data, "action_slot", None)
            mesh_samples = motion_mesh_samples(curves, rig, meshes)
            try:
                rig.animation_data.action = action
                if slot is not None:
                    rig.animation_data.action_slot = slot
                baseline = None
                changed = set()
                maximum_delta = 0.0
                baseline_vertices = None
                changed_vertices = set()
                maximum_vertex_distance = 0.0
                nonfinite = False
                nonfinite_deformation = False
                for frame in samples:
                    whole = math.floor(frame)
                    bpy.context.scene.frame_set(whole, subframe=frame - whole)
                    bpy.context.view_layer.update()
                    evaluated = rig.evaluated_get(bpy.context.evaluated_depsgraph_get())
                    matrices = {
                        bone.name: tuple(value for row in (evaluated.matrix_world @ bone.matrix) for value in row)
                        for bone in evaluated.pose.bones
                    }
                    nonfinite |= any(not math.isfinite(value) for values in matrices.values() for value in values)
                    if baseline is None:
                        baseline = matrices
                    else:
                        for name, values in matrices.items():
                            if not all(math.isfinite(value) for value in values + baseline[name]):
                                continue
                            difference = max(abs(a - b) for a, b in zip(values, baseline[name]))
                            maximum_delta = max(maximum_delta, difference)
                            if difference > 1e-5:
                                changed.add(name)
                    vertices = {}
                    for obj, indexes, _ in mesh_samples:
                        evaluated_mesh = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
                        for index in indexes:
                            vertices[(obj.name, index)] = tuple(evaluated_mesh.matrix_world @ evaluated_mesh.data.vertices[index].co)
                    nonfinite_deformation |= any(not math.isfinite(value) for values in vertices.values() for value in values)
                    if baseline_vertices is None:
                        baseline_vertices = vertices
                    else:
                        for key, values in vertices.items():
                            if not all(math.isfinite(value) for value in values + baseline_vertices[key]):
                                continue
                            distance = math.sqrt(sum((a - b) ** 2 for a, b in zip(values, baseline_vertices[key])))
                            maximum_vertex_distance = max(maximum_vertex_distance, distance)
                            if distance > vertex_tolerance:
                                changed_vertices.add(key)
                result.append({
                    "action": action.name, "armature": rig.name,
                    "slot": slot.identifier if slot is not None else None,
                    "valid_curve_paths": valid_paths, "sampled_frames": samples,
                    "changed_bones": len(changed), "changed_bone_names": sorted(changed),
                    "maximum_matrix_delta": maximum_delta, "nonfinite_transforms": nonfinite,
                    "deformation_meshes": [obj.name for obj, _, _ in mesh_samples],
                    "deformation_sampling": "vertices weighted to animated bones or their descendants",
                    "animated_influence_vertices": {obj.name: count for obj, _, count in mesh_samples},
                    "sampled_vertices": len(baseline_vertices or {}), "changed_vertices": len(changed_vertices),
                    "maximum_vertex_distance": maximum_vertex_distance,
                    "vertex_motion_tolerance": vertex_tolerance,
                    "model_world_bounds": {"minimum": minimum, "maximum": maximum, "diagonal": diagonal},
                    "nonfinite_deformation": nonfinite_deformation,
                })
            finally:
                rig.animation_data.action = previous_action
                if previous_action is not None and previous_slot is not None:
                    rig.animation_data.action_slot = previous_slot
    return result


def sample_morph_motion(action, shape_targets, sample_count, meshes):
    """Evaluate only actual source-renderer Key targets, with bone motion disabled."""
    # Delaying this import keeps the preparer's existing imports of our action
    # helpers acyclic while sharing its renderer identity resolution.
    from prepare_character_blend import slot_key

    result = []
    for slot, curves in action_channels(action):
        source = shape_targets.get(slot_key(action, slot))
        if source is None:
            continue
        frames = [frame for curve in curves for frame, _ in curve_points(curve) if math.isfinite(frame)]
        if not frames:
            continue
        first, last = min(frames), max(frames)
        samples = sorted(set(first + (last - first) * index / max(1, sample_count - 1) for index in range(sample_count)))
        keys_at = sorted(set(frames))
        if len(keys_at) > 1:
            samples = sorted(set(samples + [keys_at[len(keys_at) // 2]]))
        for keys, target_name in source["targets"]:
            target_meshes = [obj for obj in meshes if obj.data.shape_keys == keys]
            valid_curves = []
            animated_blocks = []
            for curve in curves:
                try:
                    keys.path_resolve(curve.data_path)
                    valid_curves.append(curve)
                    if curve.data_path.startswith("key_blocks[") and curve.data_path.endswith(".value"):
                        block = keys.path_resolve(curve.data_path[:-len(".value")])
                        if block not in animated_blocks:
                            animated_blocks.append(block)
                except (ValueError, KeyError, AttributeError):
                    pass
            if not valid_curves or not target_meshes:
                continue

            # Uniform sampling can miss a small mouth/eyelid region. Also include
            # vertices with the largest source deltas in the animated shapes.
            indexes_by_mesh = {}
            basis = keys.reference_key
            affected = {}
            for block in animated_blocks:
                for index, (point, reference) in enumerate(zip(block.data, basis.data)):
                    distance = (point.co - reference.co).length_squared
                    if distance > affected.get(index, 0.0):
                        affected[index] = distance
            affected_indexes = sorted(affected, key=affected.get, reverse=True)[:32]
            for obj in target_meshes:
                count = len(obj.data.vertices)
                indexes = {round(index * (count - 1) / 31) for index in range(32)} if count else set()
                indexes.update(index for index in affected_indexes if index < count)
                indexes_by_mesh[obj] = sorted(indexes)

            keys.animation_data_create()
            previous_action = keys.animation_data.action
            previous_slot = getattr(keys.animation_data, "action_slot", None)
            previous_values = [(block, block.value) for block in keys.key_blocks]
            modifiers = [(modifier, modifier.show_viewport) for obj in target_meshes for modifier in obj.modifiers
                         if modifier.type == "ARMATURE"]
            try:
                for modifier, _ in modifiers:
                    modifier.show_viewport = False
                keys.animation_data.action = action
                if slot is not None:
                    keys.animation_data.action_slot = slot
                baseline_values = None
                baseline_vertices = None
                changed_channels = set()
                changed_vertices = set()
                maximum_value_delta = 0.0
                maximum_vertex_distance = 0.0
                nonfinite_values = False
                nonfinite_vertices = False
                for frame in samples:
                    whole = math.floor(frame)
                    bpy.context.scene.frame_set(whole, subframe=frame - whole)
                    bpy.context.view_layer.update()
                    values = {block.name: float(block.value) for block in keys.key_blocks}
                    nonfinite_values |= any(not math.isfinite(value) for value in values.values())
                    if baseline_values is None:
                        baseline_values = values
                    else:
                        for name, value in values.items():
                            if math.isfinite(value) and math.isfinite(baseline_values[name]):
                                difference = abs(value - baseline_values[name])
                                maximum_value_delta = max(maximum_value_delta, difference)
                                if difference > 1e-7:
                                    changed_channels.add(name)
                    vertices = {}
                    for obj in target_meshes:
                        evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
                        for index in indexes_by_mesh[obj]:
                            vertices[(obj.name, index)] = tuple(evaluated.data.vertices[index].co)
                    nonfinite_vertices |= any(not math.isfinite(value) for vertex in vertices.values() for value in vertex)
                    if baseline_vertices is None:
                        baseline_vertices = vertices
                    else:
                        for key, vertex in vertices.items():
                            if not all(math.isfinite(value) for value in vertex + baseline_vertices[key]):
                                continue
                            distance = math.sqrt(sum((a - b) ** 2 for a, b in zip(vertex, baseline_vertices[key])))
                            maximum_vertex_distance = max(maximum_vertex_distance, distance)
                            if distance > 1e-7:
                                changed_vertices.add(key)
                result.append({
                    "action": action.name, "key": keys.name, "target": target_name,
                    "meshes": [obj.name for obj in target_meshes],
                    "slot": slot.identifier if slot is not None else None,
                    "source_bindings": source["sources"], "valid_curve_paths": len(valid_curves),
                    "sampled_frames": samples, "changed_channels": len(changed_channels),
                    "changed_channel_names": sorted(changed_channels), "maximum_value_delta": maximum_value_delta,
                    "sampled_vertices": len(baseline_vertices or {}), "changed_vertices": len(changed_vertices),
                    "maximum_vertex_distance": maximum_vertex_distance,
                    "nonfinite_values": nonfinite_values, "nonfinite_vertices": nonfinite_vertices,
                    "vertex_space": "mesh_local", "armature_modifiers_disabled": True,
                })
            finally:
                keys.animation_data.action = previous_action
                if previous_action is not None and previous_slot is not None:
                    keys.animation_data.action_slot = previous_slot
                for block, value in previous_values:
                    block.value = value
                for modifier, enabled in modifiers:
                    modifier.show_viewport = enabled
                bpy.context.view_layer.update()
    return result


def verify_file(path, args):
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from prepare_character_blend import remember_shape_targets, slot_key

    bpy.ops.wm.read_factory_settings(use_empty=True)
    result = {"file": str(path), "errors": [], "warnings": []}
    bpy.ops.import_scene.fbx(filepath=str(path), use_anim=True)
    meshes = [obj for obj in bpy.context.scene.objects if obj.type == "MESH"]
    armatures = [obj for obj in bpy.context.scene.objects if obj.type == "ARMATURE"]
    expected_path = path.parent / "model-report.json"
    expected = json.loads(expected_path.read_text(encoding="utf-8-sig")) if path.name.lower() == "model.fbx" and expected_path.is_file() else {}
    renderer_path = path.parent / "renderers.json"
    renderers = json.loads(renderer_path.read_text(encoding="utf-8-sig")) if renderer_path.is_file() else []
    runtime_placeholder = runtime_geometry_proof(expected, renderers)
    if runtime_placeholder:
        result["geometry_source"] = "runtime_populated"
        result["geometry_scope"] = "Hierarchy and source material assets only; all source renderer mesh pointers are explicitly null. No source mesh geometry exists in this prefab."
        result["runtime_geometry_source_proof"] = {"renderer_count": len(renderers), "all_mesh_pointers_explicitly_zero": True}
        if meshes:
            result["errors"].append("An explicitly meshless runtime placeholder unexpectedly imported mesh geometry")
    mesh_rows = []
    for obj in meshes:
        mesh = obj.data
        rigs = [modifier.object for modifier in obj.modifiers if modifier.type == "ARMATURE" and modifier.object is not None]
        has_armature_modifier = bool(rigs)
        rigid_parent = obj.parent if obj.parent_type == "BONE" and obj.parent is not None and obj.parent.type == "ARMATURE" \
            and obj.parent_bone in obj.parent.data.bones else None
        if rigid_parent is not None and rigid_parent not in rigs:
            rigs.append(rigid_parent)
        bone_names = {bone.name for rig in rigs for bone in rig.data.bones}
        bone_group_indexes = {group.index for group in obj.vertex_groups if group.name in bone_names}
        weighted = sum(any(group.group in bone_group_indexes and group.weight > 0 for group in vertex.groups) for vertex in mesh.vertices)
        mesh.calc_loop_triangles()
        row = {
            "name": obj.name, "vertices": len(mesh.vertices), "polygons": len(mesh.polygons),
            "triangles": len(mesh.loop_triangles), "uv_layers": [layer.name for layer in mesh.uv_layers],
            "material_slots": len(obj.material_slots), "armatures": [rig.name for rig in rigs],
            "skin_binding": "armature_modifier" if has_armature_modifier else "rigid_bone_parent" if rigid_parent is not None else None,
            "parent": obj.parent.name if obj.parent else None, "parent_type": obj.parent_type,
            "parent_bone": obj.parent_bone or None, "visible": obj.visible_get(), "hide_render": obj.hide_render,
            "bone_vertex_groups": len(bone_group_indexes), "weighted_vertices": weighted,
            "unweighted_vertices": len(mesh.vertices) - weighted if has_armature_modifier else None,
            "blendshape_channels": max(0, len(mesh.shape_keys.key_blocks) - 1) if mesh.shape_keys else 0,
            "nonfinite_vertices": sum(not all(math.isfinite(value) for value in vertex.co) for vertex in mesh.vertices),
        }
        mesh_rows.append(row)
        if row["nonfinite_vertices"]:
            result["errors"].append(f"Mesh {obj.name} contains nonfinite coordinates")
        if len(mesh.vertices) and not mesh.uv_layers:
            result["warnings"].append(f"Mesh {obj.name} has no UV layer")
        if has_armature_modifier and len(mesh.vertices) and not weighted:
            result["errors"].append(f"Skinned mesh {obj.name} has no weights targeting its linked armature")
        if has_armature_modifier and row["unweighted_vertices"]:
            result["warnings"].append(f"Skinned mesh {obj.name} has {row['unweighted_vertices']} unweighted vertices")
    result["meshes"] = mesh_rows
    result["armatures"] = [{"name": rig.name, "bones": len(rig.data.bones), "deform_bones": sum(bone.use_deform for bone in rig.data.bones)} for rig in armatures]
    result["totals"] = {
        "meshes": len(meshes), "vertices": sum(row["vertices"] for row in mesh_rows),
        "triangles": sum(row["triangles"] for row in mesh_rows),
        "skinned_meshes": sum(bool(row["armatures"]) for row in mesh_rows),
        "armature_deformed_meshes": sum(row["skin_binding"] == "armature_modifier" for row in mesh_rows),
        "rigid_bone_attached_meshes": sum(row["skin_binding"] == "rigid_bone_parent" for row in mesh_rows),
        "weighted_vertices": sum(row["weighted_vertices"] for row in mesh_rows),
        "bones": sum(len(rig.data.bones) for rig in armatures),
        "materials": len(bpy.data.materials), "blendshape_channels": sum(row["blendshape_channels"] for row in mesh_rows),
    }

    image_paths = set()
    image_rows = []
    for image in list(bpy.data.images):
        if image.source in {"GENERATED", "VIEWER"}:
            continue
        if image.packed_file:
            image_rows.append({"name": image.name, "packed": True, "decoded": bool(image.pixels[:4])})
            continue
        image_path = Path(bpy.path.abspath(image.filepath, library=image.library)).resolve()
        image_paths.add(image_path)
    sidecar = path.parent / "materials.json"
    if sidecar.is_file():
        materials = json.loads(sidecar.read_text(encoding="utf-8-sig"))
        result["material_sidecar"] = {"path": str(sidecar), "materials": len(materials), "texture_slots": 0}
        for material in materials:
            for slot in material.get("texture_slots", []):
                if not slot.get("texture_path_id"):
                    continue
                result["material_sidecar"]["texture_slots"] += 1
                if slot.get("file"):
                    image_paths.add((path.parent / slot["file"]).resolve())
                else:
                    result["errors"].append(f"Material {material.get('name')} slot {slot.get('slot')} has an unresolved texture")
    for image_path in sorted(image_paths):
        image_rows.append(readable_image(image_path))
    result["images"] = image_rows
    for image in image_rows:
        if not image["decoded"]:
            result["errors"].append(f"Texture failed Blender image decode: {image.get('path', image.get('name'))}")

    renderer_path = path.parent / "renderers.json"
    renderer_rows = json.loads(renderer_path.read_text(encoding="utf-8-sig")) if renderer_path.is_file() else []
    shape_targets = {}
    remember_shape_targets(set(bpy.data.actions), list(bpy.context.scene.objects), meshes, renderer_rows, shape_targets)
    result["animation_imports"] = []
    for animation_file in args.animation_fbx:
        animation_file = Path(animation_file).resolve()
        previous_objects = set(bpy.data.objects)
        previous_actions = set(bpy.data.actions)
        bpy.ops.import_scene.fbx(filepath=str(animation_file), use_anim=True)
        imported_actions = set(bpy.data.actions) - previous_actions
        for action in imported_actions:
            action.use_fake_user = True
        imported_objects = set(bpy.data.objects) - previous_objects
        remember_shape_targets(imported_actions, imported_objects, meshes, renderer_rows, shape_targets)
        result["animation_imports"].append({"file": str(animation_file), "actions": sorted(action.name for action in imported_actions),
                                            "temporary_objects": len(imported_objects)})
        for obj in imported_objects:
            bpy.data.objects.remove(obj, do_unlink=True)
    actions = sorted(bpy.data.actions, key=lambda action: action.name)
    summaries = [summarize_action(action) for action in actions]
    result["actions"] = summaries
    if any(action["nonfinite_points"] for action in summaries):
        result["errors"].append("Animation curves contain nonfinite time or value coordinates")
    moving = [action for action, summary in zip(actions, summaries) if summary["varying_curves"]]
    sampled = moving if args.motion_actions == 0 else moving[:args.motion_actions]
    result["motion_sampling"] = {
        "varying_actions": len(moving), "tested_actions": len(sampled),
        "maximum_actions": args.motion_actions, "samples_per_action": args.motion_frames,
        "results": [row for action in sampled for row in sample_motion(action, armatures, args.motion_frames, meshes)],
    }
    morph_results = [row for action in sampled for row in sample_morph_motion(action, shape_targets, args.motion_frames, meshes)]
    result["morph_sampling"] = {
        "tested_actions": len({row["action"] for row in morph_results}), "maximum_actions": args.motion_actions,
        "samples_per_action": args.motion_frames,
        "results": morph_results,
        "source_bindings": [{"action": action.name, "slot_handle": slot_handle, **source}
                            for (action, slot_handle), entry in shape_targets.items() for source in entry["sources"]],
    }
    for action in actions:
        for slot, curves in action_channels(action):
            if slot is not None and slot.target_id_type == "KEY" and any(curve_points(curve) for curve in curves):
                entry = shape_targets.get(slot_key(action, slot))
                if entry is None or not entry["targets"] or any(source["target"] is None for source in entry["sources"]):
                    result["errors"].append(f"Shape action {action.name} slot {slot.identifier} has no unambiguous main-model mesh target")
    if any(row["nonfinite_transforms"] for row in result["motion_sampling"]["results"]):
        result["errors"].append("Evaluated armature poses contain nonfinite transforms")
    if any(row["nonfinite_deformation"] for row in result["motion_sampling"]["results"]):
        result["errors"].append("Evaluated skinned vertices contain nonfinite coordinates")
    if any(row["nonfinite_values"] or row["nonfinite_vertices"] for row in result["morph_sampling"]["results"]):
        result["errors"].append("Evaluated shape keys or morph vertices contain nonfinite coordinates")
    if not meshes and not armatures and not any(action["keyframes"] for action in summaries) and not runtime_placeholder:
        result["errors"].append("Imported FBX contains no mesh, armature or animation keyframes")
    if args.expect_skinned and (not armatures or not result["totals"]["weighted_vertices"]):
        result["errors"].append("Expected a weighted mesh linked to an armature")
    if args.expect_animation and not any(action["keyframes"] for action in summaries):
        result["errors"].append("Expected imported animation keyframes")
    if args.expect_motion and not any(row["changed_bones"] for row in result["motion_sampling"]["results"]):
        result["errors"].append("Expected bone transforms to change while evaluating imported animation")
    if args.expect_deformation and not any(row["changed_vertices"] for row in result["motion_sampling"]["results"]):
        result["errors"].append("Expected evaluated skinned mesh vertices to move with imported animation")
    if getattr(args, "expect_morph_motion", False) and not any(row["changed_channels"] and row["changed_vertices"]
                                                             for row in result["morph_sampling"]["results"]):
        result["errors"].append("Expected shape-key values and evaluated morph mesh vertices to change with imported animation")

    if expected:
        comparisons = {}
        for exported, imported in [("Meshes", "meshes"), ("Vertices", "vertices"), ("Triangles", "triangles"), ("SkinnedMeshes", "skinned_meshes")]:
            if exported in expected:
                comparisons[exported] = {"exported": expected[exported], "imported": result["totals"][imported], "equal": expected[exported] == result["totals"][imported]}
                if not comparisons[exported]["equal"]:
                    explained = False
                    if exported == "Triangles":
                        try:
                            proof = verify_raw_triangle_cleanup(path, meshes, expected[exported])
                            result["raw_fbx_triangle_comparison"] = proof
                            explained = proof["exact_importer_cleanup_proven"]
                        except Exception as exception:
                            result["raw_fbx_triangle_comparison"] = {"exact_importer_cleanup_proven": False, "error": str(exception)}
                        comparisons[exported]["exact_importer_cleanup_proven"] = explained
                        if explained:
                            result["warnings"].append(f"Blender removed {proof['degenerate_triangles']} degenerate and {proof['duplicate_valid_triangle_vertex_sets']} duplicate triangles; the binary FBX preserves all {proof['raw_triangles']} source triangles. Exact per-geometry index counts explain the difference.")
                    if not explained:
                        result["errors"].append(f"FBX import {exported} count differs from export report")
        result["export_report_comparison"] = comparisons
    if args.blend:
        destination = Path(args.blend).resolve()
        destination.parent.mkdir(parents=True, exist_ok=True)
        bpy.ops.wm.save_as_mainfile(filepath=str(destination))
        result["blend_file"] = str(destination)
    result["success"] = not result["errors"]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fbx", action="append", required=True, help="FBX file or directory; may be repeated")
    parser.add_argument("--animation-fbx", action="append", default=[], help="Import a clip's actions onto each main model's existing rig; may be repeated")
    parser.add_argument("--out", required=True, help="JSON verification report")
    parser.add_argument("--blend", help="Optional .blend output; requires one FBX input")
    parser.add_argument("--expect-skinned", action="store_true")
    parser.add_argument("--expect-animation", action="store_true")
    parser.add_argument("--expect-motion", action="store_true")
    parser.add_argument("--expect-deformation", action="store_true")
    parser.add_argument("--expect-morph-motion", action="store_true", help="Require changing source-matched shape keys and actual morph mesh deformation")
    parser.add_argument("--motion-actions", type=int, default=8, help="Maximum varying actions evaluated; 0 checks all")
    parser.add_argument("--motion-frames", type=int, default=7, help="Sampled times per action, plus its middle key time")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else [])
    if args.motion_actions < 0 or args.motion_frames < 2:
        parser.error("motion-actions must be nonnegative and motion-frames must be at least 2")
    files = sorted({path.resolve() for value in args.fbx for path in (
        Path(value).rglob("*.fbx") if Path(value).is_dir() else [Path(value)])})
    if not files:
        parser.error("No FBX files selected")
    if args.blend and len(files) != 1:
        parser.error("--blend requires exactly one FBX input")
    if Path(args.out).suffix.lower() != ".json":
        parser.error("--out must name a JSON report")
    if args.blend and Path(args.blend).suffix.lower() != ".blend":
        parser.error("--blend must name a .blend file")
    report = {"schema": 1, "blender": bpy.app.version_string, "files": []}
    for path in files:
        try:
            row = verify_file(path, args)
        except Exception:
            row = {"file": str(path), "success": False, "errors": [traceback.format_exc()]}
        report["files"].append(row)
        print("FBX_VERIFY", json.dumps({"file": str(path), "success": row["success"], "errors": row.get("errors", [])}))
    report["success"] = all(row["success"] for row in report["files"])
    output = Path(args.out).resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2, allow_nan=False), encoding="utf-8")
    print("FBX_VERIFY_REPORT", str(output), "success=" + str(report["success"]))
    if not report["success"]:
        raise SystemExit(2)


if __name__ == "__main__":
    main()
