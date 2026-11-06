"""Original synthetic FBX geometry-verification regression, run with Blender."""

from pathlib import Path
import sys
from tempfile import TemporaryDirectory

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parent))
from validate_character_fbx import runtime_geometry_proof, verify_raw_triangle_cleanup


def main():
    with TemporaryDirectory(prefix="endfield-geometry-verifier-") as directory:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        mesh = bpy.data.meshes.new("OriginalSyntheticGeometry")
        # Two valid triangles, one exact duplicate, one repeated-index triangle.
        mesh.from_pydata([(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)], [],
                         [(0, 1, 2), (0, 2, 3), (0, 1, 2), (0, 0, 1)])
        obj = bpy.data.objects.new("OriginalSyntheticGeometry", mesh)
        bpy.context.scene.collection.objects.link(obj)
        path = Path(directory) / "model.fbx"
        bpy.ops.export_scene.fbx(filepath=str(path), bake_anim=False)
        bpy.ops.wm.read_factory_settings(use_empty=True)
        bpy.ops.import_scene.fbx(filepath=str(path))
        meshes = [obj for obj in bpy.context.scene.objects if obj.type == "MESH"]
        proof = verify_raw_triangle_cleanup(path, meshes, 4)
        assert proof["raw_triangles"] == 4 and proof["imported_triangles"] == 2, proof
        assert proof["degenerate_triangles"] == 1 and proof["duplicate_valid_triangle_vertex_sets"] == 1, proof
        assert proof["exact_importer_cleanup_proven"], proof
        wrong_expected = verify_raw_triangle_cleanup(path, meshes, 5)
        assert not wrong_expected["exact_importer_cleanup_proven"] and not wrong_expected["all_source_triangles_preserved_in_fbx"]
        meshes[0].data.clear_geometry()
        assert not verify_raw_triangle_cleanup(path, meshes, 4)["exact_importer_cleanup_proven"], "Actual missing valid geometry cannot pass as importer cleanup"
        expected = {"GeometrySource": "runtime_populated", "Meshes": 0}
        renderer = {"mesh_pointer_file_id": 0, "mesh_pointer_path_id": 0, "mesh_pointer_is_null": True, "mesh_resolved": False}
        assert runtime_geometry_proof(expected, [renderer])
        assert not runtime_geometry_proof({}, [renderer]) and not runtime_geometry_proof(expected, [])
        assert not runtime_geometry_proof(expected, [{"mesh_resolved": False}])
        assert not runtime_geometry_proof(expected, [{**renderer, "mesh_pointer_path_id": 123}])
        assert not runtime_geometry_proof(expected, [{**renderer, "mesh_resolved": True}])
        assert not runtime_geometry_proof({**expected, "Meshes": 1}, [renderer])
        print("PASS: exact duplicate/degenerate cleanup, source mismatch/valid-face loss rejection, and explicit zero-pointer runtime classification")


if __name__ == "__main__":
    main()
