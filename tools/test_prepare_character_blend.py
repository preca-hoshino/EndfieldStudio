"""Blender regression for renderer-specific shape-key action retargeting.

Run: blender --background --factory-startup --python tools/test_prepare_character_blend.py
"""

from pathlib import Path
from argparse import Namespace
import sys
import tempfile

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
from prepare_character_blend import bind_action, prepare, remember_shape_targets, target_slots
from validate_character_fbx import verify_file
from validate_prepared_blend import verify as verify_prepared


def mesh(name, parent=None):
    data = bpy.data.meshes.new(name)
    data.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
    obj = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(obj)
    obj.parent = parent
    obj.shape_key_add(name="Basis")
    obj.shape_key_add(name="Smile").value = 0
    return obj


def empty(name, parent=None):
    obj = bpy.data.objects.new(name, None)
    bpy.context.scene.collection.objects.link(obj)
    obj.parent = parent
    return obj


def animate(obj):
    smile = obj.data.shape_keys.key_blocks["Smile"]
    smile.value = 0
    smile.keyframe_insert(data_path="value", frame=1)
    smile.value = 0.75
    smile.keyframe_insert(data_path="value", frame=10)
    return obj.data.shape_keys.animation_data.action


bpy.ops.wm.read_factory_settings(use_empty=True)
root = empty("Root")
face_a, face_b = mesh("FaceA", root), mesh("FaceB", root)
source_root = empty("Root")
source_face = mesh("FaceB", source_root)
action = animate(source_face)
action.use_fake_user = True
targets = {}
remember_shape_targets([action], [source_face], [face_a, face_b], [], targets)
source_data = source_face.data
bpy.data.objects.remove(source_face, do_unlink=True)
bpy.data.meshes.remove(source_data)
bindings = target_slots(action, [root, face_a, face_b], targets)
assert len(bindings) == 1 and bindings[0]["target"] == face_b.data.shape_keys, bindings
bind_action(action, bindings[0])
bpy.context.scene.frame_set(10)
assert abs(face_b.data.shape_keys.key_blocks["Smile"].value - 0.75) < 1e-6
assert face_a.data.shape_keys.key_blocks["Smile"].value == 0

unknown = mesh("UnknownFace", source_root)
unknown_action = animate(unknown)
remember_shape_targets([unknown_action], [unknown], [face_a, face_b], [], targets)
assert not target_slots(unknown_action, [root, face_a, face_b], targets)

# Repeated renderer basenames require the original source hierarchy to resolve.
branch_a, branch_b = empty("BranchA", root), empty("BranchB", root)
duplicate_a, duplicate_b = mesh("Face", branch_a), mesh("Face", branch_b)
source_branch = empty("BranchB", source_root)
duplicate_source = mesh("Face", source_branch)
duplicate_action = animate(duplicate_source)
remember_shape_targets([duplicate_action], [duplicate_source], [duplicate_a, duplicate_b], [], targets)
bindings = target_slots(duplicate_action, [duplicate_a, duplicate_b], targets)
assert len(bindings) == 1 and bindings[0]["target"] == duplicate_b.data.shape_keys, bindings
print("PASS: renderer-specific morph actions survive temporary-mesh removal, shared-channel isolation, unknown-source rejection, and repeated-name hierarchy resolution")

# Exercise real FBX import: the importer may suffix Key/object names and splits
# object and shape-key action slots. Source identity must survive both imports.
with tempfile.TemporaryDirectory(prefix="endfield-blend-morph-") as directory:
    directory = Path(directory)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    root = empty("Root")
    face_a, face_b = mesh("FaceA", root), mesh("FaceB", root)
    for obj in [face_a, face_b]:
        obj.data.shape_keys.key_blocks["Smile"].data[0].co.z = 0.2
    bpy.ops.export_scene.fbx(filepath=str(directory / "main.fbx"), object_types={"EMPTY", "MESH"},
                             use_mesh_modifiers=False, bake_anim=False)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    root = empty("Root")
    source = mesh("FaceB", root)
    source.data.shape_keys.key_blocks["Smile"].data[0].co.z = 0.2
    animate(source)
    bpy.context.scene.frame_start = 1
    bpy.context.scene.frame_end = 10
    bpy.ops.export_scene.fbx(filepath=str(directory / "clip.fbx"), object_types={"EMPTY", "MESH"},
                             use_mesh_modifiers=False, bake_anim=True, bake_anim_use_all_actions=False,
                             bake_anim_use_nla_strips=False)
    report = prepare(Namespace(fbx=str(directory / "main.fbx"), out=str(directory / "test.blend"),
                               renderers=None, animation_fbx=[str(directory / "clip.fbx")], animation_dir=[],
                               preview_animation=None, bind_pose=False, lod=0))
    key_bindings = [binding for action in report["animations"] for binding in action["bindings"]
                    if binding["target_type"] == "KEY"]
    assert report["success"] and key_bindings and all(binding["target_name"] == "FaceB" for binding in key_bindings), report
    assert all(action["source_shape_bindings"] for action in report["animations"]
               if any(binding["target_type"] == "KEY" for binding in action["bindings"])), report
    print("PASS: real FBX shape actions retain source renderer identity during editable .blend preparation")
    verified = verify_file(directory / "main.fbx", Namespace(animation_fbx=[str(directory / "clip.fbx")],
        motion_actions=0, motion_frames=7, expect_skinned=False, expect_animation=True, expect_motion=False,
        expect_deformation=False, expect_morph_motion=True, blend=None))
    samples = verified["morph_sampling"]["results"]
    assert verified["success"] and samples, verified
    assert all(row["target"] == "FaceB" and row["meshes"] == ["FaceB"] and
               row["changed_channels"] > 0 and row["changed_vertices"] > 0
               for row in samples), verified
    print("PASS: Blender verifier proves source-specific shape values and evaluated morph vertices change without targeting FaceA")
    reopened = verify_prepared(Namespace(blend=str(directory / "test.blend"), decode_images=False,
        motion_actions=0, motion_frames=7, expect_motion=False, expect_deformation=False, expect_morph_motion=True))
    assert reopened["success"] and reopened["morph_sampling"]["results"], reopened
    assert all(row["target"] == "FaceB" and row["meshes"] == ["FaceB"] and
               row["changed_channels"] > 0 and row["changed_vertices"] > 0
               for row in reopened["morph_sampling"]["results"]), reopened
    print("PASS: saved .blend preserves exact source morph bindings, mesh inventory, and evaluated shape deformation after reopening")

    bpy.ops.wm.read_factory_settings(use_empty=True)
    root = empty("Root")
    source = mesh("UnknownFace", root)
    source.data.shape_keys.key_blocks["Smile"].data[0].co.z = 0.2
    animate(source)
    bpy.context.scene.frame_start = 1
    bpy.context.scene.frame_end = 10
    bpy.ops.export_scene.fbx(filepath=str(directory / "unknown.fbx"), object_types={"EMPTY", "MESH"},
                             use_mesh_modifiers=False, bake_anim=True, bake_anim_use_all_actions=False,
                             bake_anim_use_nla_strips=False)
    unknown_report = prepare(Namespace(fbx=str(directory / "main.fbx"), out=str(directory / "unknown.blend"),
        renderers=None, animation_fbx=[str(directory / "unknown.fbx")], animation_dir=[],
        preview_animation=None, bind_pose=False, lod=0))
    auxiliary = [obj for obj in bpy.context.scene.objects if "endfield_auxiliary_source_fbx" in obj]
    assert unknown_report["success"] and len(auxiliary) == 1, unknown_report
    assert auxiliary[0].name == "UnknownFace" and auxiliary[0].data.shape_keys is not None
    assert auxiliary[0]["endfield_auxiliary_source_hierarchy"] == "Root.001/UnknownFace"
    assert all(group.hide_viewport and group.hide_render for group in auxiliary[0].users_collection)
    assert not any(binding["target_type"] == "KEY" for action in unknown_report["animations"] for binding in action["bindings"])
    print("PASS: unknown source renderer retains hidden editable morph geometry and hierarchy despite shared channel names")
