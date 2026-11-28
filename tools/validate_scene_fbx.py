"""Run with Blender: blender -b --python-exit-code 1 -P tools/validate_scene_fbx.py -- <export-dir>."""

import json
import sys
from pathlib import Path

import bpy
from io_scene_fbx.parse_fbx import parse
from mathutils import Matrix


def children(element, tag):
    return [child for child in element.elems if child.id == tag]


def prop(element, tag):
    item, = children(element, tag)
    return item.props[0]


def material_assignments(root):
    objects, = children(root, b"Objects")
    connections, = children(root, b"Connections")
    models = {obj.props[0] for obj in children(objects, b"Model")}
    material_names = {obj.props[0]: obj.props[1].split(b"\0\1")[0].decode("utf-8")
                      for obj in children(objects, b"Material")}
    geometry_ids = {obj.props[0] for obj in children(objects, b"Geometry") if obj.props[2] == b"Mesh"}
    mesh_models, model_materials = {}, {}
    for connection in children(connections, b"C"):
        kind, source, target, *_ = connection.props
        if kind != b"OO" or target not in models:
            continue
        if source in material_names:
            model_materials.setdefault(target, []).append(material_names[source])
        elif source in geometry_ids:
            mesh_models.setdefault(source, []).append(target)

    for geometry in children(objects, b"Geometry"):
        uid, raw_name, kind = geometry.props
        if kind != b"Mesh":
            continue
        name = raw_name.split(b"\0\1")[0].decode("utf-8")
        polygon_count = sum(i < 0 for i in prop(geometry, b"PolygonVertexIndex"))
        for model in mesh_models[uid]:
            names = model_materials.get(model, [])
            if not names or not polygon_count:
                continue
            layer, = (layer for layer in children(geometry, b"Layer") if layer.props[0] == 0)
            refs = [prop(ref, b"TypedIndex") for ref in children(layer, b"LayerElement")
                    if prop(ref, b"Type") == b"LayerElementMaterial"]
            assert len(refs) == 1, (name, "layer 0 has no unique material mapping")
            mapping, = (mapping for mapping in children(geometry, b"LayerElementMaterial")
                        if mapping.props[0] == refs[0])
            mode = prop(mapping, b"MappingInformationType")
            assert mode in (b"ByPolygon", b"AllSame"), (name, "invalid material mapping", mode)
            assert prop(mapping, b"ReferenceInformationType") == b"IndexToDirect", name
            slots = children(mapping, b"Materials")
            assert len(slots) == 1, (name, "missing polygon material indices")
            indices = slots[0].props[0]
            assert len(indices) == (polygon_count if mode == b"ByPolygon" else 1), (name, polygon_count, len(indices))
            assert all(0 <= index < len(names) for index in indices), (name, "material index out of range")
            yield name, [names[index] for index in indices]


def validate(directory):
    report = json.loads((directory / "scene-report.json").read_text(encoding="utf-8"))
    assert not report["errors"], report["errors"]
    fbx = directory / "scene.fbx"
    root, _ = parse(str(fbx))
    assignments = list(material_assignments(root))
    objects, = children(root, b"Objects")
    raw_faces = unique_faces = 0
    for obj in objects.elems:
        if obj.id != b"Geometry" or obj.props[2] != b"Mesh":
            continue
        values = next(element.props[0] for element in obj.elems if element.id == b"PolygonVertexIndex")
        assert len(values) % 3 == 0
        faces = set()
        for a, b, c in zip(values[::3], values[1::3], values[2::3]):
            assert a >= 0 and b >= 0 and c < 0
            faces.add(tuple(sorted((a, b, -c - 1))))
        raw_faces += len(values) // 3
        unique_faces += len(faces)
    assert raw_faces == report["triangles"], (raw_faces, report["triangles"])
    texture_references = [element.props[0].decode("utf-8") for obj in objects.elems if obj.id == b"Texture"
                          for element in obj.elems if element.id == b"RelativeFilename"]
    for name in texture_references:
        assert Path(name).name == name and (directory / name).is_file(), name

    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.fbx(filepath=str(fbx), use_image_search=False)
    meshes = [obj for obj in bpy.context.scene.objects if obj.type == "MESH"]
    assert len(meshes) == report["meshes"], (len(meshes), report["meshes"])
    imported_faces = sum(len(obj.data.polygons) for obj in meshes)
    # Blender's mesh validation removes identical faces even if the FBX retains them.
    assert imported_faces == unique_faces, (imported_faces, unique_faces)
    mirror = Matrix.Diagonal((-1, 1, 1, 1))
    axis = Matrix(((1, 0, 0, 0), (0, 0, -1, 0), (0, 1, 0, 0), (0, 0, 0, 1)))
    for placement in report["placements"]:
        chunk = next(obj for obj in bpy.context.scene.objects if obj.name == placement["chunk"])
        prefix = f"{placement['id']:08x}_"
        node, = (obj for obj in chunk.children if obj.name.startswith(prefix))
        values = placement["world_matrix"]
        unity = Matrix([values[i:i + 4] for i in range(0, 16, 4)]).transposed()
        expected = axis @ mirror @ unity @ mirror
        error = max(abs(node.matrix_world[i][j] - expected[i][j]) for i in range(4) for j in range(4))
        assert error < 0.001, (placement["name"], error)
    print(f"PASS: {len(meshes)} meshes, {len(assignments)} material mappings, "
          f"{len(report['placements'])} world placements, {raw_faces} FBX triangles, "
          f"{imported_faces} after Blender removes duplicates")


def validate_fixture(fbx):
    root, _ = parse(str(fbx))
    expected = {f"UV{count}Fixture": count for count in (1, 2, 4)}
    assignments = list(material_assignments(root))
    assert sorted(assignments) == [(name, ["First", "Second"]) for name in sorted(expected)], assignments
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.fbx(filepath=str(fbx), use_image_search=False)
    meshes = {obj.name: obj.data for obj in bpy.context.scene.objects if obj.type == "MESH"}
    assert meshes.keys() == expected.keys(), sorted(meshes)
    for name, mesh in meshes.items():
        assert len(mesh.uv_layers) == expected[name], name
        assert [mesh.materials[poly.material_index].name for poly in mesh.polygons] == ["First", "Second"], name
    assert len(meshes["UV4Fixture"].color_attributes) == 1, "UV4Fixture lost vertex colors"
    print("PASS: raw FBX and Blender preserve polygon materials across one, two, and four UV sets")


if __name__ == "__main__":
    args = sys.argv[sys.argv.index("--") + 1:]
    if len(args) == 2 and args[0] == "--fixture":
        validate_fixture(Path(args[1]).resolve())
    elif len(args) == 1:
        validate(Path(args[0]).resolve())
    else:
        raise SystemExit("Usage: validate_scene_fbx.py -- <export-dir> | --fixture <fixture.fbx>")
