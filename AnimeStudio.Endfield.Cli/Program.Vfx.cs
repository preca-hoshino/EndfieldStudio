using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using SixLabors.ImageSharp;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

internal static partial class Program
{
    internal sealed record VfxBundleSource(string Identity, string[] MatchedPaths);
    private sealed record VfxId(string SerializedFile, string PathId);
    private sealed record VfxReference(int FileId, string PathId, string? ExternalFile, VfxId? Target, string? TargetType, bool TargetArchived);
    private sealed record VfxUnresolvedReference(VfxId Owner, string OwnerType, string OwnerName, VfxReference Reference);

    internal static int ExportVfxAssets(AS.AssetsManager manager, IReadOnlyDictionary<string, VfxBundleSource> sources,
        OriginalOutput output, long budget)
    {
        var archive = new VfxArchive(sources, output, budget);
        var matches = new List<object>();
        var errors = new List<string>();
        var found = new HashSet<(string Bundle, string Path)>();
        var entries = new HashSet<(string Bundle, string Path, AS.Object Asset)>();
        var bundles = manager.assetsFileList.SelectMany(file => file.Objects).OfType<AS.AssetBundle>();
        foreach (var bundle in bundles)
        {
            if (!sources.TryGetValue(bundle.assetsFile.originalPath, out var source) || source.MatchedPaths.Length == 0) continue;
            var selected = source.MatchedPaths.Select(NormalizeVfxPath).ToHashSet(StringComparer.Ordinal);
            foreach (var item in bundle.m_Container)
            {
                string path = NormalizeVfxPath(item.Key);
                if (!selected.Contains(path)) continue;
                if (!item.Value.asset.TryGet(out var root) || !IsVfxObject(root)) continue;
                if (!entries.Add((source.Identity, path, root))) continue;
                found.Add((source.Identity, path));
                int start = item.Value.preloadIndex, count = item.Value.preloadSize;
                if (start < 0 || count < 0 || (long)start + count > bundle.m_PreloadTable.Count)
                    throw new InvalidDataException($"Invalid VFX preload range for {path}");
                archive.Add(root);
                var preload = new List<VfxReference>();
                for (int i = start; i < start + count; i++) preload.Add(archive.Reference(bundle, bundle.m_PreloadTable[i]));
                matches.Add(new { path, bundle = source.Identity, type = root.type.ToString(), root = VfxIdentity(root), preload });
            }
        }
        foreach (var source in sources.Values)
            foreach (string path in source.MatchedPaths)
                if (!found.Contains((source.Identity, NormalizeVfxPath(path))))
                    errors.Add($"No supported asset in the bundle container for {source.Identity}: {path}");
        archive.WritePending();
        bool success = matches.Count > 0 && errors.Count == 0 && archive.Errors.Count == 0;
        output.Write("vfx-report.json", "vfx:report", stream => JsonSerializer.Serialize(stream, new
        {
            schema = 1, success, roots = matches, objects = archive.Rows,
            class_counts = archive.Rows.GroupBy(row => row.Type).OrderBy(group => group.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count()),
            warnings = archive.Warnings, errors = errors.Concat(archive.Errors),
            unresolved_references = archive.UnresolvedReferences.OrderBy(row => row.Owner.SerializedFile, StringComparer.Ordinal)
                .ThenBy(row => row.Owner.PathId, StringComparer.Ordinal).ThenBy(row => row.Reference.FileId)
                .ThenBy(row => row.Reference.PathId, StringComparer.Ordinal),
            runtime_simulated = false,
            coordinates = "Transforms and auxiliary mesh data use source Unity coordinates (meters, quaternion XYZW). OBJ vertices and winding use the regular mirrored Endfield OBJ export.",
        }, new JsonSerializerOptions(OriginalJson) { WriteIndented = true }));
        Console.WriteLine($"VFX archive: {matches.Count} source assets, {archive.Rows.Count} objects, {archive.UnresolvedReferences.Count} unresolved references; success={success}");
        return success ? 0 : 2;
    }

    private static string NormalizeVfxPath(string path) => path.Replace('\\', '/').ToLowerInvariant();

    private static VfxId VfxIdentity(AS.Object asset) => new(asset.assetsFile.fileName, asset.m_PathID.ToString(CultureInfo.InvariantCulture));

    private static bool IsVfxObject(AS.Object? asset) => asset is AS.GameObject or AS.Transform or AS.Renderer or
        AS.MeshFilter or AS.Animator or AS.Animation or AS.Mesh or AS.Material or AS.Texture2D or AS.AnimationClip or
        AS.Shader or AS.MonoBehaviour or AS.MonoScript || asset?.type is
            AS.ClassIDType.ParticleSystem or AS.ClassIDType.ParticleSystemRenderer or AS.ClassIDType.TrailRenderer or
            AS.ClassIDType.LineRenderer or AS.ClassIDType.LODGroup or AS.ClassIDType.Light or AS.ClassIDType.VisualEffect or
            AS.ClassIDType.VisualEffectAsset or AS.ClassIDType.GPUParticleSystemAsset or AS.ClassIDType.GPUParticleSystemRenderer;

    private sealed record VfxObjectRow(VfxId Id, string Type, string Name, string? SourceBundle, string MetadataFile,
        string? PayloadFile, string? RawFile);

    private sealed class VfxArchive(IReadOnlyDictionary<string, VfxBundleSource> sources, OriginalOutput output, long budget)
    {
        private readonly Dictionary<VfxId, AS.Object> seen = new();
        private readonly Queue<AS.Object> pending = new();
        private readonly Dictionary<VfxId, IReadOnlyList<HgShaderIndex.Variant>> shaderVariants = new();
        public List<VfxObjectRow> Rows { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> Errors { get; } = [];
        public HashSet<VfxUnresolvedReference> UnresolvedReferences { get; } = [];

        public void Add(AS.Object asset)
        {
            if (!IsVfxObject(asset)) return;
            var id = VfxIdentity(asset);
            if (seen.TryAdd(id, asset)) pending.Enqueue(asset);
            else if (!ReferenceEquals(seen[id], asset)) throw new InvalidDataException($"Ambiguous VFX object identity: {id}");
        }

        public VfxReference Reference<T>(AS.Object owner, AS.PPtr<T> pointer) where T : AS.Object => Reference(owner, pointer, out _);

        private VfxReference Reference<T>(AS.Object owner, AS.PPtr<T> pointer, out AS.Object? target) where T : AS.Object
        {
            target = null;
            if (!pointer.IsNull && pointer.TryGet<AS.Object>(out var resolved))
            {
                target = resolved;
                Add(resolved);
            }
            string? external = pointer.m_FileID > 0 && pointer.m_FileID <= owner.assetsFile.m_Externals.Count
                ? owner.assetsFile.m_Externals[pointer.m_FileID - 1].pathName : null;
            var reference = new VfxReference(pointer.m_FileID, pointer.m_PathID.ToString(CultureInfo.InvariantCulture), external,
                target is null ? null : VfxIdentity(target), target?.type.ToString(), IsVfxObject(target));
            if (!pointer.IsNull && target is null)
                UnresolvedReferences.Add(new(VfxIdentity(owner), owner.type.ToString(), owner.Name, reference));
            return reference;
        }

        public void WritePending()
        {
            while (pending.TryDequeue(out var asset)) Write(asset);
        }

        private void Write(AS.Object asset)
        {
            VfxId id = VfxIdentity(asset);
            string key = $"{id.SerializedFile}:{id.PathId}";
            string type = asset.type.ToString();
            string basis = $"objects/{OriginalSegment(id.SerializedFile)}/{id.PathId}";
            string name = asset.Name;
            string payloadBasis = string.IsNullOrEmpty(name) ? basis : basis + "_" + OriginalSegment(name.Length > 64 ? name[..64] : name);
            string? raw = null, payload = null, decodeError = null;
            object? details = null;
            try
            {
                // Keep exact source bytes for runtime objects and shader/clip input.
                // Textures use decoded images; their original resource extents remain in the metadata.
                if (asset is not (AS.Texture2D or AS.GameObject or AS.Transform))
                    raw = output.Write(basis + ".raw", key + ":raw", stream =>
                    {
                        long previous = asset.reader.Position;
                        try
                        {
                            asset.reader.Reset();
                            CopyOriginalRange(asset.reader.BaseStream, stream, asset.byteSize);
                        }
                        finally { asset.reader.Position = previous; }
                    });
                if (asset is AS.Texture2D texture && (texture.m_Width > 0 || texture.m_Height > 0))
                {
                    if (texture.m_Width <= 0 || texture.m_Height <= 0 || (long)texture.m_Width * texture.m_Height > budget / 16)
                        throw new InvalidDataException("Texture dimensions exceed the decode budget");
                    using var image = AS.Texture2DExtensions.ConvertToImage(texture, flip: true)
                        ?? throw new InvalidDataException("Texture decoder returned no image");
                    payload = output.Write(payloadBasis + ".png", key + ":png", stream => image.SaveAsPng(stream));
                }
                if (asset is AS.Mesh mesh && OriginalMeshRawOnlyReason(mesh) is null)
                    payload = output.Write(payloadBasis + ".obj", key + ":obj", stream => WriteOriginalMesh(mesh, stream));
                if (asset is AS.Shader shader)
                {
                    var conversion = ShaderArchive.Convert(shader, budget);
                    if (conversion.Text is not null)
                        payload = output.Write(payloadBasis + ".shader.txt", key + ":shader", stream =>
                        {
                            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true);
                            writer.Write(conversion.Text);
                        });
                    else Warnings.Add($"Shader {key}: {conversion.Status}: {conversion.Reason}");
                    details = ShaderArchive.Describe(shader, conversion);
                }
                else details = Details(asset);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
            {
                decodeError = exception.Message;
                // A missing TypeTree is a known Unity deployment option. Raw
                // bytes still preserve the object; all other failures are explicit.
                if (raw is not null && asset.serializedType?.m_Type?.m_Nodes is not { Count: > 0 } && IsRuntimeComponent(asset))
                    Warnings.Add($"{type} {key}: raw only (no TypeTree)");
                else Errors.Add($"{type} {key}: {decodeError}");
            }
            string? bundle = sources.GetValueOrDefault(asset.assetsFile.originalPath)?.Identity;
            string metadata = output.Write(basis + ".json", key + ":metadata", stream => JsonSerializer.Serialize(stream, new
            {
                id, type, name, source_bundle = bundle, unity_version = asset.assetsFile.unityVersion,
                source_offset = asset.reader?.byteStart, source_size = asset.byteSize,
                payload_file = payload, raw_file = raw, decode_error = decodeError, details,
            }, OriginalJson));
            Rows.Add(new(id, type, name, bundle, metadata, payload, raw));
        }

        private static bool IsRuntimeComponent(AS.Object asset) => asset is not (AS.GameObject or AS.Transform or AS.Renderer or
            AS.MeshFilter or AS.Animator or AS.Animation or AS.Mesh or AS.Material or AS.Texture2D or AS.AnimationClip or AS.Shader or AS.MonoScript);

        private object Details(AS.Object asset) => asset switch
        {
            AS.GameObject gameObject => new
            {
                gameObject.m_IsActive, gameObject.m_Layer,
                transform = gameObject.m_Transform is { } t ? VfxIdentity(t) : null,
                components = gameObject.m_Components.Select(pointer => Reference(asset, pointer)).ToArray(),
            },
            AS.Transform transform => new
            {
                game_object = Reference(asset, transform.m_GameObject), parent = Reference(asset, transform.m_Father),
                children = transform.m_Children.Select(pointer => Reference(asset, pointer)).ToArray(),
                transform.m_LocalPosition, transform.m_LocalRotation, transform.m_LocalScale,
            },
            AS.MeshFilter filter => new { game_object = Reference(asset, filter.m_GameObject), mesh = Reference(asset, filter.m_Mesh) },
            AS.Renderer renderer => new
            {
                game_object = Reference(asset, renderer.m_GameObject), renderer.m_Enabled, renderer.m_SortingOrder,
                materials = renderer.m_Materials.Select(pointer => Reference(asset, pointer)).ToArray(),
                mesh = renderer is AS.SkinnedMeshRenderer skin ? Reference(asset, skin.m_Mesh) : null,
            },
            AS.Animator animator => new { animator.m_HasTransformHierarchy, avatar = Reference(asset, animator.m_Avatar), controller = Reference(asset, animator.m_Controller) },
            AS.Animation animation => new { game_object = Reference(asset, animation.m_GameObject), clips = animation.m_Animations.Select(pointer => Reference(asset, pointer)).ToArray() },
            AS.Mesh mesh => new
            {
                mesh.m_VertexCount, triangles = mesh.m_Indices.Count / 3, raw_only_reason = OriginalMeshRawOnlyReason(mesh),
                mesh.m_UV0, mesh.m_UV1, mesh.m_UV2, mesh.m_UV3, mesh.m_UV4, mesh.m_UV5, mesh.m_UV6, mesh.m_UV7, mesh.m_Colors, mesh.m_Tangents,
            },
            AS.Texture2D texture => new { texture.m_Width, texture.m_Height, texture.m_TextureFormat, texture.m_TextureSettings, texture.m_StreamData },
            AS.Material material => MaterialDetails(material),
            AS.MonoScript script => new { script.m_ClassName, script.m_Namespace, script.m_AssemblyName },
            AS.AnimationClip clip => ClipDetails(clip),
            _ => RuntimeDetails(asset),
        };

        private object MaterialDetails(AS.Material material)
        {
            var shader = Reference(material, material.m_Shader, out var target);
            var parsed = (target as AS.Shader)?.m_ParsedForm;
            var sheet = material.m_SavedProperties;
            var scalarStates = parsed?.m_SubShaders?.SelectMany((sub, s) =>
                sub.m_Passes.Select((pass, p) => new
                {
                    subshader = s, pass = p, lod = sub.m_LOD, name = pass.m_Name,
                    values = pass.m_State is { } state ? ShaderPassScalarState.Resolve(state, parsed.m_PropInfo?.m_Props, sheet) : null,
                })).ToArray();
            HgMaterialVariants.Pass[]? candidates = null;
            if (target is AS.Shader resolved && parsed?.m_KeywordNames is { } names &&
                resolved.platforms?.Contains(AS.ShaderCompilerPlatform.D3D11) == true)
            {
                var id = VfxIdentity(resolved);
                if (!shaderVariants.TryGetValue(id, out var variants))
                    shaderVariants.Add(id, variants = HgShaderIndex.CollectVariants(resolved));
                candidates = HgMaterialVariants.Compare(names, variants, material.m_ValidKeywords ?? []);
            }
            return new
            {
                shader, material.m_ValidKeywords, material.m_InvalidKeywords,
                material.m_CustomRenderQueue, material.m_StringTagMap, material.m_DisabledShaderPasses,
                scalar_pass_states = scalarStates,
                d3d11_keyword_candidates = candidates,
                floats = sheet.m_Floats.Select(pair => new { name = pair.Key, value = pair.Value }),
                integers = sheet.m_Ints?.Select(pair => new { name = pair.Key, value = pair.Value }),
                colors = sheet.m_Colors.Select(pair => new { name = pair.Key, value = new[] { pair.Value.R, pair.Value.G, pair.Value.B, pair.Value.A } }),
                textures = sheet.m_TexEnvs.Select(pair => new { slot = pair.Key,
                    reference = Reference(material, pair.Value.m_Texture), scale = pair.Value.m_Scale, offset = pair.Value.m_Offset }).ToArray(),
            };
        }

        private object ClipDetails(AS.AnimationClip clip)
        {
            var bindings = clip.m_ClipBindingConstant;
            var source = clip.m_MuscleClip?.m_Clip;
            return new
            {
                clip.m_SampleRate, clip.m_WrapMode, clip.m_Legacy, clip.m_MuscleClip?.m_StartTime, clip.m_MuscleClip?.m_StopTime,
                bindings = bindings?.genericBindings.Select(binding => new { binding.path, binding.attribute, binding.typeID,
                    binding.customType, binding.isIntCurve, binding.isPPtrCurve, script = Reference(clip, binding.script) }).ToArray(),
                pointer_mapping = bindings?.pptrCurveMapping.Select(pointer => Reference(clip, pointer)).ToArray(),
                rotation_curves = clip.m_RotationCurves, compressed_rotation_curves = clip.m_CompressedRotationCurves,
                euler_curves = clip.m_EulerCurves, position_curves = clip.m_PositionCurves, scale_curves = clip.m_ScaleCurves,
                float_curves = clip.m_FloatCurves?.Select(curve => new { curve.path, curve.attribute, curve.classID, curve.flags,
                    curve.curve, script = Reference(clip, curve.script) }).ToArray(),
                pointer_curves = clip.m_PPtrCurves?.Select(curve => new { curve.path, curve.attribute, curve.classID, curve.flags,
                    keys = curve.curve.Select(key => new { key.time, value = Reference(clip, key.value) }).ToArray(),
                    script = Reference(clip, curve.script) }).ToArray(),
                streamed = source is null ? null : new { source.m_StreamedClip.curveCount, words = source.m_StreamedClip.data },
                dense = source is null ? null : new { source.m_DenseClip.m_FrameCount, source.m_DenseClip.m_CurveCount,
                    source.m_DenseClip.m_SampleRate, source.m_DenseClip.m_BeginTime, source.m_DenseClip.m_SampleArray },
                constant = source?.m_ConstantClip?.data,
                acl_source = AS.EndfieldAclDecoder.HasData(clip), clip.m_StreamData,
                events = clip.m_Events.Select(item => new { item.time, item.functionName, item.data,
                    item.floatParameter, item.intParameter, item.messageOptions, item.hashCodeType,
                    reference = Reference(clip, item.objectReferenceParameter) }).ToArray(),
            };
        }

        private object RuntimeDetails(AS.Object asset)
        {
            var tree = AS.ManagedReferenceTypeTreeReader.Read(asset);
            var references = new List<object>();
            void Visit(object? value, string member)
            {
                if (value is OrderedDictionary fields)
                {
                    if (fields["m_PathID"] is long pathId && fields["m_FileID"] is int fileId)
                    {
                        if (pathId != 0) references.Add(new { member, reference = Reference(asset, new AS.PPtr<AS.Object>(fileId, pathId, asset.assetsFile)) });
                        return;
                    }
                    foreach (string field in fields.Keys) Visit(fields[field], member.Length == 0 ? field : member + "." + field);
                }
                else if (value is object[] items)
                    for (int i = 0; i < items.Length; i++) Visit(items[i], $"{member}[{i}]");
            }
            Visit(tree, "");
            return new { script = (asset as AS.MonoBehaviour)?.m_Script.Name, tree, references };
        }
    }
}
