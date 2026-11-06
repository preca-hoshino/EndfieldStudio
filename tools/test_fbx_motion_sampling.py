"""Run with Blender --background --factory-startup --python this_file.py."""

from pathlib import Path
import sys

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
from validate_character_fbx import action_channels, motion_mesh_samples, sample_motion


bpy.ops.wm.read_factory_settings(use_empty=True)
bpy.ops.object.armature_add()
rig = bpy.context.object
rig.name = "SamplingRig"
bpy.ops.object.mode_set(mode="EDIT")
rig.data.edit_bones[0].name = "Body"
face_bone = rig.data.edit_bones.new("Face")
face_bone.head = (0, 1, 0)
face_bone.tail = (0, 2, 0)
bpy.ops.object.mode_set(mode="OBJECT")


def mesh(name, count, bone_name, rigid=False):
    data = bpy.data.meshes.new(name)
    data.from_pydata([(index / 100, 1, 0) for index in range(count)], [],
                     [(index, index + 1, index + 2) for index in range(0, count - 2, 3)])
    obj = bpy.data.objects.new(name, data)
    bpy.context.collection.objects.link(obj)
    if rigid:
        obj.parent = rig
        obj.parent_type = "BONE"
        obj.parent_bone = bone_name
    else:
        obj.vertex_groups.new(name=bone_name).add(list(range(count)), 1.0, "REPLACE")
        obj.modifiers.new("Skin", "ARMATURE").object = rig
    return obj


meshes = [mesh("LargeBody" + str(index), 600 + index * 300, "Body") for index in range(3)]
face = mesh("SmallAnimatedFace", 9, "Face")
rigid_face = mesh("SmallRigidEyelash", 3, "Face", rigid=True)
meshes.extend([face, rigid_face])
bone = rig.pose.bones["Face"]
for frame, value in [(1, 0), (10, 0.4)]:
    bone.location.x = value
    bone.keyframe_insert(data_path="location", frame=frame)
action = rig.animation_data.action
curves = [curve for _, channels in action_channels(action) for curve in channels]
selection = motion_mesh_samples(curves, rig, meshes)
assert selection[0][0] == face and selection[0][2] == 9, selection
assert selection[1][0] == rigid_face and selection[1][2] == 3, selection
result = sample_motion(action, [rig], 5, meshes)
assert result and result[0]["changed_bones"] == 1, result
assert result[0]["changed_vertices"] == 12, result
assert result[0]["animated_influence_vertices"][face.name] == 9, result
assert result[0]["animated_influence_vertices"][rigid_face.name] == 3, result
scale_root = bpy.data.objects.new("ScaleRoot", None)
bpy.context.collection.objects.link(scale_root)
for obj in [rig] + [obj for obj in meshes if obj.parent is None]:
    obj.parent = scale_root
scale_root.scale = (0.001, 0.001, 0.001)
bpy.context.view_layer.update()
scaled = sample_motion(action, [rig], 5, meshes)
assert scaled[0]["changed_vertices"] == 12, scaled
assert abs(scaled[0]["vertex_motion_tolerance"] / result[0]["vertex_motion_tolerance"] - 0.001) < 1e-6, scaled
print("PASS: facial bone sampling proves small weighted face and rigid eyelash deformation despite three larger stationary meshes")
print("PASS: world bounds and float precision define a scale-invariant deformation threshold")
