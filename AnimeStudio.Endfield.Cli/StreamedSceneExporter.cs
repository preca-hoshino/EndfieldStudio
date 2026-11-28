using NumericsMatrix = System.Numerics.Matrix4x4;
using System.Text.Json;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

internal static class StreamedSceneExporter
{
    public static AS.Object? ResolveAsset(IEnumerable<AS.SerializedFile> sources, string path)
    {
        string[] parts = path.Split("##", 2, StringSplitOptions.None);
        var files = sources.ToArray();
        var matches = files.SelectMany(file => file.Objects.OfType<AS.AssetBundle>())
            .SelectMany(bundle => bundle.m_Container)
            .Where(item => string.Equals(item.Key, path, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Value.asset.TryGet(out var asset) ? asset : null)
            .Where(asset => parts.Length == 2 ? asset is AS.Mesh : asset is AS.Material)
            .Distinct().ToArray();
        if (matches.Length != 0) return matches.Length == 1 ? matches[0] : null;
        // Imported FBX sub-assets may have only an owning container entry. Fall
        // back by exact object name, scoped to the manifest-selected bundle.
        string name = parts.Length == 2 ? parts[1] : Path.GetFileNameWithoutExtension(path);
        matches = files.SelectMany(file => file.Objects.OfType<AS.NamedObject>())
            .Where(asset => (parts.Length == 2 ? asset is AS.Mesh : asset is AS.Material) &&
                string.Equals(asset.m_Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static void Export(string scene, string output, string scratch, Program.OriginalOutput destination, AS.Game game,
        (string Chunk, ScenePlacement Placement)[] placements, Dictionary<ulong, string> paths, Dictionary<ulong, AS.Object?> resolved)
    {
        var materials = resolved.Values.OfType<AS.Material>().ToHashSet();
        var options = CharacterModelExporter.CreateOptions(game, new HashSet<AS.Material>(), materials);
        var model = new ModelConverter(scene, new List<AS.GameObject>(), options, Array.Empty<AS.AnimationClip>());
        model.RootFrame.LocalRotation = new AS.Quaternion(0, 0, 0, 1);
        var errors = resolved.Where(item => item.Value is null)
            .Select(item => $"Unresolved Unity object: {item.Key:x16} {paths[item.Key]}").ToList();
        var documents = new List<object>();
        foreach (var group in placements.GroupBy(row => row.Chunk))
        {
            var chunk = new AS.ImportedFrame { Name = group.Key, LocalRotation = new AS.Quaternion(0, 0, 0, 1), LocalScale = AS.Vector3.One };
            model.RootFrame.AddChild(chunk);
            foreach (var (_, placement) in group)
            {
                try
                {
                    var frame = CreateFrame(placement);
                    chunk.AddChild(frame);
                    foreach (var meshDraws in placement.Draws.GroupBy(draw => draw.Mesh))
                    {
                        if (meshDraws.Key == 0) throw new InvalidDataException("LOD0 draw has no mesh reference");
                        if (resolved.GetValueOrDefault(meshDraws.Key) is not AS.Mesh mesh) continue;
                        var meshFrame = new AS.ImportedFrame { Name = $"{mesh.m_Name.Replace('/', '_')}_{meshDraws.Key:x16}",
                            LocalRotation = new AS.Quaternion(0, 0, 0, 1), LocalScale = AS.Vector3.One };
                        frame.AddChild(meshFrame);
                        model.MeshList.Add(ConvertMesh(mesh, meshFrame.Path, meshDraws.ToArray(), key =>
                            resolved.GetValueOrDefault(key) is AS.Material material ? model.ConvertAdditionalMaterial(material).Name : null));
                    }
                    documents.Add(new { chunk = group.Key, id = placement.Id, name = placement.Name, node = frame.Name,
                        world_matrix = MatrixValues(placement.World), draws = placement.Draws.Select(draw => new
                        { mesh = paths.GetValueOrDefault(draw.Mesh), material = paths.GetValueOrDefault(draw.Material), submesh = draw.Submesh }) });
                }
                catch (InvalidDataException ex) { errors.Add($"{group.Key}/{placement.Name}: {ex.Message}"); }
            }
        }
        CharacterModelExporter.NormalizeTextureNames(model);
        var decodedTextures = model.TextureList.Select(texture => texture.Name).ToHashSet(StringComparer.Ordinal);
        var missingTextures = model.MaterialList.SelectMany(material => material.Textures)
            .Where(texture => !decodedTextures.Contains(texture.Name)).Select(texture => texture.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        destination.Write("scene-report.json", "scene:report", stream => JsonSerializer.Serialize(stream, new
        {
            schema = 1, scene_id = scene, placements = documents, meshes = model.MeshList.Count,
            submeshes = model.MeshList.Sum(mesh => mesh.SubmeshList.Count),
            triangles = model.MeshList.Sum(mesh => mesh.SubmeshList.Sum(submesh => (long)submesh.FaceList.Count)),
            materials = model.MaterialList.Count, textures = model.TextureList.Count, missing_textures = missingTextures, errors,
        }, Program.OriginalJson));
        if (errors.Count != 0 || model.MeshList.Count == 0)
            throw new InvalidDataException("Scene geometry conversion failed; see scene-report.json");
        destination.Write("materials.json", "scene:materials", stream => JsonSerializer.Serialize(stream,
            CharacterModelExporter.CreateMaterialDocuments(materials, model), Program.OriginalJson));
        foreach (var texture in model.TextureList)
            destination.Write(texture.Name, "scene:texture:" + texture.Name, stream => stream.Write(texture.Data));
        string temporaryFbx = Path.Combine(scratch, "scene.fbx");
        CharacterModelExporter.ExportFbx(temporaryFbx, model, skins: false);
        destination.Write("scene.fbx", "scene:fbx", stream =>
        {
            using var fbx = File.OpenRead(temporaryFbx);
            fbx.CopyTo(stream);
        });
        Console.WriteLine($"Scene FBX: {Path.Combine(output, "scene.fbx")} ({model.MeshList.Count} mesh instances, {missingTextures.Length} textures failed to decode)");
    }

    internal static float[] MatrixValues(NumericsMatrix m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24,
        m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    internal static AS.ImportedFrame CreateFrame(ScenePlacement placement)
    {
        var mirror = NumericsMatrix.CreateScale(-1, 1, 1);
        NumericsMatrix world = mirror * placement.World * mirror;
        if (!NumericsMatrix.Decompose(world, out var scale, out var rotation, out var translation))
            throw new InvalidDataException("Scene matrix cannot be represented as FBX TRS");
        NumericsMatrix recomposed = NumericsMatrix.CreateScale(scale) * NumericsMatrix.CreateFromQuaternion(rotation) * NumericsMatrix.CreateTranslation(translation);
        if (MatrixValues(world).Zip(MatrixValues(recomposed)).Any(pair => Math.Abs(pair.First - pair.Second) > 0.0001f))
            throw new InvalidDataException("Scene matrix contains shear that FBX TRS cannot preserve");
        return new AS.ImportedFrame
        {
            Name = $"{placement.Id:x8}_{placement.Name.Replace('/', '_')}",
            LocalPosition = new AS.Vector3(translation.X, translation.Y, translation.Z),
            LocalScale = new AS.Vector3(scale.X, scale.Y, scale.Z),
            LocalRotation = new AS.Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W),
        };
    }

    private static AS.ImportedMesh ConvertMesh(AS.Mesh mesh, string path, SceneDraw[] draws, Func<ulong, string?> materialName)
    {
        int count = mesh.m_VertexCount;
        if (count <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length % count != 0 || mesh.m_Vertices.Length / count is not (3 or 4))
            throw new InvalidDataException($"Invalid vertex buffer for {mesh.m_Name}");
        int positions = mesh.m_Vertices.Length / count;
        int normals = mesh.m_Normals?.Length / count ?? 0;
        bool hasNormals = normals is 3 or 4 && mesh.m_Normals!.Length == count * normals;
        var uv = Enumerable.Range(0, 8).Select(mesh.GetUV).ToArray();
        var uvStride = uv.Select(values => values is { Length: > 0 } && values.Length % count == 0 && values.Length / count is >= 2 and <= 4 ? values.Length / count : 0).ToArray();
        var tangents = mesh.m_Tangents;
        var colors = mesh.m_Colors;
        var converted = new AS.ImportedMesh { Path = path, VertexList = new(count), SubmeshList = new(draws.Length),
            hasNormal = hasNormals, hasUV = uvStride.Select(stride => stride != 0).ToArray(), uvType = new int[8],
            hasTangent = tangents?.Length == count * 4, hasColor = colors?.Length == count * 4 || colors?.Length == count * 3 };
        for (int i = 0; i < count; i++)
        {
            var vertex = new AS.ImportedVertex { Vertex = new AS.Vector3(-mesh.m_Vertices[i * positions], mesh.m_Vertices[i * positions + 1], mesh.m_Vertices[i * positions + 2]), UV = new float[8][] };
            if (hasNormals) vertex.Normal = new AS.Vector3(-mesh.m_Normals![i * normals], mesh.m_Normals[i * normals + 1], mesh.m_Normals[i * normals + 2]);
            if (converted.hasTangent)
                vertex.Tangent = new AS.Vector4(-tangents![i * 4], tangents[i * 4 + 1], tangents[i * 4 + 2], -tangents[i * 4 + 3]);
            if (converted.hasColor)
            {
                int stride = colors!.Length / count, start = i * stride;
                vertex.Color = new AS.Color(colors[start], colors[start + 1], colors[start + 2], stride == 4 ? colors[start + 3] : 1);
            }
            for (int j = 0; j < uv.Length; j++)
                if (uvStride[j] != 0) vertex.UV[j] = [uv[j][i * uvStride[j]], uv[j][i * uvStride[j] + 1]];
            converted.VertexList.Add(vertex);
        }
        if (mesh.m_SubMeshes.Sum(submesh => (long)submesh.indexCount) != mesh.m_Indices.Count)
            throw new InvalidDataException($"Submesh ranges do not cover mesh {mesh.m_Name}");
        foreach (var draw in draws)
        {
            if (draw.Submesh >= mesh.m_SubMeshes.Count) throw new InvalidDataException($"Missing submesh {draw.Submesh} of {mesh.m_Name}");
            var submesh = mesh.m_SubMeshes[draw.Submesh];
            int start = (int)mesh.m_SubMeshes.Take(draw.Submesh).Sum(sub => (long)sub.indexCount);
            int indices = checked((int)submesh.indexCount);
            if (indices % 3 != 0) throw new InvalidDataException($"Incomplete triangles in {mesh.m_Name}");
            int Index(int i)
            {
                ulong result = (ulong)mesh.m_Indices[i] + submesh.baseVertex;
                return result < (ulong)count ? (int)result : throw new InvalidDataException($"Triangle index out of bounds in {mesh.m_Name}");
            }
            var result = new AS.ImportedSubmesh { Material = materialName(draw.Material), FaceList = new(indices / 3) };
            for (int i = start; i < start + indices; i += 3)
                result.FaceList.Add(new AS.ImportedFace { VertexIndices = [Index(i + 2), Index(i + 1), Index(i)] });
            converted.SubmeshList.Add(result);
        }
        return converted;
    }
}
