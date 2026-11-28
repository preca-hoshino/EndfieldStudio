using System.Text.RegularExpressions;
using AnimeStudio;
using Newtonsoft.Json;
using UnityObject = AnimeStudio.Object;

namespace AnimeStudio.Endfield.Cli;

/// <summary>
/// Exports connected Unity hierarchies through the existing model converter and
/// FBX backend. The caller must load the selected bundles and their dependencies
/// into one processed AssetsManager before calling this service.
/// </summary>
public static class CharacterModelExporter
{
    private static readonly object FbxLock = new();

    public static CharacterModelExportReport Export(AssetsManager manager, string outputDirectory,
        string? rootPattern = null, bool splitAnimations = false, bool includeAnimations = true,
        string? animationPattern = null, IReadOnlySet<string>? rootSourceFiles = null,
        IReadOnlyList<CharacterModelAnimationRule>? animationRules = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);
        var filter = rootPattern == null ? null : new Regex(rootPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        var animationFilter = animationPattern == null ? null : new Regex(animationPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        if (animationRules is { Count: 0 })
            throw new ArgumentException("Animation rules must contain at least one root/animation pattern.", nameof(animationRules));
        var rules = animationRules?.Select(rule =>
        {
            if (string.IsNullOrWhiteSpace(rule.RootPattern) || string.IsNullOrWhiteSpace(rule.AnimationPattern))
                throw new ArgumentException("Each animation rule requires nonempty RootPattern and AnimationPattern.", nameof(animationRules));
            return (Root: new Regex(rule.RootPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)),
                Animation: new Regex(rule.AnimationPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)));
        }).ToArray();
        var rootSources = rootSourceFiles?.Select(Path.GetFullPath).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var objects = manager.assetsFileList.SelectMany(file => file.Objects).ToArray();
        var availableClips = objects.OfType<AnimationClip>().OrderBy(clip => clip.m_Name, StringComparer.Ordinal)
            .ThenBy(clip => clip.assetsFile.fileName, StringComparer.Ordinal).ThenBy(clip => clip.m_PathID).ToArray();
        var clips = includeAnimations ? availableClips.Where(clip =>
            (animationFilter == null || animationFilter.IsMatch(clip.m_Name)) &&
            (rules == null || rules.Any(rule => rule.Animation.IsMatch(clip.m_Name)))).ToArray() : Array.Empty<AnimationClip>();
        var report = new CharacterModelExportReport
        {
            SerializedFiles = manager.assetsFileList.Count,
            LoadedObjects = objects.Length,
            LoadedAnimationClips = availableClips.Length,
            SelectedAnimationClips = clips.Length,
            IncludeAnimations = includeAnimations,
            SplitAnimations = splitAnimations,
            AnimationPattern = animationPattern,
            AnimationRules = animationRules?.ToArray(),
            RootPattern = rootPattern,
            RootSourceFiles = rootSources?.OrderBy(path => path, StringComparer.Ordinal).ToArray(),
        };
        var selectedClips = clips.ToHashSet();
        foreach (var clip in availableClips)
            if (!selectedClips.Contains(clip))
                report.SkippedAnimations.Add(new CharacterAnimationSkipEntry
                {
                    Name = clip.m_Name,
                    SerializedFile = clip.assetsFile.fileName,
                    PathId = clip.m_PathID,
                    Reason = !includeAnimations ? "animations_disabled" :
                        animationFilter != null && !animationFilter.IsMatch(clip.m_Name) ? "name_pattern" : "root_animation_rules",
                });
        if (includeAnimations && animationPattern != null && clips.Length == 0)
            report.Errors.Add("No loaded AnimationClip matches the animation name pattern.");

        // Every mesh renderer contributes its highest available ancestor. This
        // includes static attachments and prefabs without an Animator component.
        var roots = new HashSet<GameObject>();
        foreach (var gameObject in objects.OfType<GameObject>())
        {
            if (gameObject.m_Transform == null ||
                (gameObject.m_SkinnedMeshRenderer == null && gameObject.m_MeshRenderer == null))
                continue;
            var transform = gameObject.m_Transform;
            var visited = new HashSet<Transform> { transform };
            while (transform.m_Father.TryGet(out var parent) && visited.Add(parent))
                transform = parent;
            if (transform.m_GameObject.TryGet(out var root) &&
                (rootSources == null || (!string.IsNullOrEmpty(root.assetsFile.originalPath) &&
                    rootSources.Contains(Path.GetFullPath(root.assetsFile.originalPath)))) &&
                (filter == null || filter.IsMatch(root.m_Name)))
                roots.Add(root);
        }

        var usedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.OrderBy(root => root.m_Name, StringComparer.Ordinal)
                     .ThenBy(root => root.assetsFile.fileName, StringComparer.Ordinal).ThenBy(root => root.m_PathID))
        {
            var folder = UniqueName(SafeName(root.m_Name), usedFolders);
            var rootDirectory = Path.Combine(outputDirectory, folder);
            Directory.CreateDirectory(rootDirectory);
            var entry = new CharacterModelExportEntry
            {
                Name = root.m_Name,
                SerializedFile = root.assetsFile.fileName,
                OriginalPath = root.assetsFile.originalPath,
                PathId = root.m_PathID,
                Directory = folder,
            };
            report.Models.Add(entry);
            var rootClips = rules == null ? clips : clips.Where(clip => rules.Any(rule =>
                rule.Root.IsMatch(root.m_Name) && rule.Animation.IsMatch(clip.m_Name))).ToArray();
            entry.SelectedAnimationClips = rootClips.Length;
            if (includeAnimations && rules != null && rules.Any(rule => rule.Root.IsMatch(root.m_Name)) && rootClips.Length == 0)
                entry.Errors.Add("No loaded AnimationClip matches the explicit animation rules for this model root.");
            var hierarchy = Descendants(root).ToArray();
            entry.HierarchyNodes = hierarchy.Length;
            InspectReferences(hierarchy, entry);
            var rendererMetadataPath = Path.Combine(rootDirectory, "renderers.json");
            WriteJson(rendererMetadataPath, CreateRendererDocuments(hierarchy));
            entry.RendererMetadataFile = Path.GetRelativePath(outputDirectory, rendererMetadataPath).Replace('\\', '/');
            var materials = new HashSet<Material>();
            var options = CreateOptions(manager.Game, materials, hierarchy);
            ModelConverter converted;
            try
            {
                // Explicit clips also work when the game attaches its animation
                // modules outside a conventional AnimatorController reference.
                converted = new ModelConverter(root, options, splitAnimations ? Array.Empty<AnimationClip>() : rootClips);
            }
            catch (Exception exception)
            {
                entry.Errors.Add($"Animation/model conversion failed: {exception}");
                try
                {
                    // Preserve a usable bind-pose model and make the animation
                    // failure visible, instead of losing the entire hierarchy.
                    materials.Clear();
                    converted = new ModelConverter(root, options, Array.Empty<AnimationClip>());
                }
                catch (Exception bindException)
                {
                    entry.Errors.Add($"Bind-pose conversion failed: {bindException}");
                    continue;
                }
            }

            bool runtimeGeometry = converted.MeshList.Count == 0 && HasOnlyNullMeshSources(hierarchy);
            if (runtimeGeometry)
            {
                entry.GeometrySource = "runtime_populated";
                foreach (var material in hierarchy.SelectMany(GetRenderers).SelectMany(renderer => renderer.m_Materials)
                             .Select(pointer => pointer.TryGet(out var value) ? value : null).OfType<Material>().Distinct())
                    converted.ConvertAdditionalMaterial(material);
            }
            entry.Meshes = converted.MeshList.Count;
            entry.Vertices = converted.MeshList.Sum(mesh => (long)mesh.VertexList.Count);
            entry.Triangles = converted.MeshList.Sum(mesh => mesh.SubmeshList.Sum(submesh => (long)submesh.FaceList.Count));
            entry.SkinnedMeshes = converted.MeshList.Count(mesh => mesh.BoneList?.Count > 0);
            entry.Bones = converted.MeshList.SelectMany(mesh => mesh.BoneList ?? new List<ImportedBone>())
                .Select(bone => bone.Path).Where(path => path != null).Distinct(StringComparer.Ordinal).Count();
            entry.BlendShapeChannels = converted.MorphList.Sum(morph => morph.Channels.Count);
            entry.Materials = converted.MaterialList.Count;
            entry.Textures = converted.TextureList.Count;
            entry.UnresolvedBoneBindings = converted.MeshList.Sum(mesh => mesh.BoneList?.Count(bone => bone.Path == null) ?? 0);
            if (!includeAnimations) converted.AnimationList.Clear();
            var cameraNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!splitAnimations)
                foreach (var animation in converted.AnimationList)
                {
                    var animationReport = DescribeAnimation(animation, converted);
                    var sourceClip = rootClips.FirstOrDefault(clip => clip.m_Name == animation.Name);
                    entry.Animations.Add(animationReport);
                    if (sourceClip != null)
                    {
                        AttachSourceBindingMetadata(sourceClip, animationReport);
                        if (animationReport.UnresolvedTracks > 0)
                            animationReport.UnresolvedTransformBindings = converted.GetUnresolvedAnimationBindings(sourceClip).ToList();
                        ExportCameraAnimation(sourceClip, animationReport, Path.Combine(rootDirectory, "animations"),
                            outputDirectory, UniqueName(SafeName(animation.Name), cameraNames));
                    }
                }
            if (entry.UnresolvedBoneBindings > 0)
                entry.Errors.Add($"{entry.UnresolvedBoneBindings} skin bind poses have no resolved skeleton bone.");
            if (entry.Meshes == 0 && !runtimeGeometry)
            {
                entry.Errors.Add("The selected hierarchy produced no renderable meshes.");
                WriteJson(Path.Combine(rootDirectory, "model-report.json"), entry);
                continue;
            }

            NormalizeTextureNames(converted);
            var decodedTextures = converted.TextureList.Select(texture => texture.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var material in converted.MaterialList)
                foreach (var texture in material.Textures ?? new List<ImportedMaterialTexture>())
                    if (!decodedTextures.Contains(texture.Name))
                        entry.Errors.Add($"Texture '{texture.Name}' referenced by material '{material.Name}' did not decode.");
            var materialDocuments = CreateMaterialDocuments(materials, converted);
            WriteJson(Path.Combine(rootDirectory, "materials.json"), materialDocuments);
            // Export every decoded slot, including custom masks, ramps, light
            // maps and face textures that FBX's standard material cannot bind.
            foreach (var texture in converted.TextureList)
                File.WriteAllBytes(Path.Combine(rootDirectory, texture.Name), texture.Data);
            try
            {
                var fbxPath = Path.Combine(rootDirectory, "model.fbx");
                var matchingAnimations = converted.AnimationList.Where(animation => animation.TrackList.Count > 0).ToList();
                entry.MainModelIncludesAnimations = !splitAnimations && matchingAnimations.Count > 0;
                ExportFbx(fbxPath, new ModelView(converted,
                    splitAnimations ? new List<ImportedKeyframedAnimation>() : matchingAnimations), true);
                entry.ModelFile = Path.GetRelativePath(outputDirectory, fbxPath).Replace('\\', '/');
            }
            catch (Exception exception)
            {
                entry.Errors.Add($"FBX export failed: {exception}");
            }
            if (splitAnimations)
                ExportAnimationsStreaming(converted, rootClips, rootDirectory, outputDirectory, entry);
            if (converted.SkeletalMorphConfiguration != null)
            {
                var configurationPath = Path.Combine(rootDirectory, "skeletal-morph.json");
                WriteJson(configurationPath, converted.SkeletalMorphConfiguration);
                entry.SkeletalMorphMetadataFile = Path.GetRelativePath(outputDirectory, configurationPath).Replace('\\', '/');
            }
            if (rootClips.Length > 0 && entry.Animations.All(animation => animation.Keyframes == 0 && animation.CameraAnimationFile == null))
                entry.Errors.Add("Loaded AnimationClips produced no keyframes targeting this hierarchy. Animation extraction is incomplete.");
            WriteJson(Path.Combine(rootDirectory, "model-report.json"), entry);
        }
        if (report.Models.Count == 0)
            report.Errors.Add("No processed model hierarchy matches the selection. Check root filtering and bundle dependencies.");
        WriteJson(Path.Combine(outputDirectory, "model-export-report.json"), report);
        return report;
    }

    private static CharacterAnimationExportEntry DescribeAnimation(ImportedKeyframedAnimation animation, ModelConverter model)
    {
        var nonemptyTracks = animation.TrackList.Where(track =>
            track.Translations.Count + track.Rotations.Count + track.Scalings.Count +
            (track.BlendShape?.Keyframes.Count ?? 0) > 0).ToArray();
        var sourceKeyframes = nonemptyTracks.Sum(CountKeyframes);
        var matchingTracks = nonemptyTracks.Where(track => track.Path != null &&
            model.RootFrame.FindFrameByPath(track.Path) != null).ToArray();
        foreach (var track in matchingTracks)
            if (track.BlendShape != null && !model.MorphList.Any(morph => morph.Path == track.Path &&
                    morph.Channels.Any(channel => channel.Name == track.BlendShape.ChannelName)))
                track.BlendShape = null;
        matchingTracks = matchingTracks.Where(track => CountKeyframes(track) > 0).ToArray();
        var matchedKeyframes = matchingTracks.Sum(CountKeyframes);
        var report = new CharacterAnimationExportEntry
        {
            Name = animation.Name,
            SampleRate = animation.SampleRate,
            SourceTracks = nonemptyTracks.Length,
            Tracks = matchingTracks.Length,
            UnresolvedTracks = nonemptyTracks.Length - matchingTracks.Length,
            SourceKeyframes = sourceKeyframes,
            Keyframes = matchedKeyframes,
            UnresolvedKeyframes = sourceKeyframes - matchedKeyframes,
            Duration = matchingTracks.SelectMany(TrackTimes).DefaultIfEmpty(0).Max(),
        };
        // Dependency sets can contain clips for attachment and cutscene rigs.
        // Count/export only tracks targeting the selected model hierarchy.
        animation.TrackList = matchingTracks.ToList();
        return report;
    }

    private static long CountKeyframes(ImportedAnimationKeyframedTrack track) =>
        (long)track.Translations.Count + track.Rotations.Count + track.Scalings.Count +
        (track.BlendShape?.Keyframes.Count ?? 0);

    private static void ExportAnimationsStreaming(ModelConverter model, AnimationClip[] clips,
        string rootDirectory, string outputDirectory, CharacterModelExportEntry entry)
    {
        var animationDirectory = Path.Combine(rootDirectory, "animations");
        Directory.CreateDirectory(animationDirectory);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < clips.Length; index++)
        {
            ExportSingleAnimation(model, clips[index], animationDirectory, outputDirectory, usedNames, entry);
            if ((index + 1) % 8 == 0)
            {
                Console.Error.WriteLine($"Animations {entry.Name}: {index + 1}/{clips.Length}");
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            }
        }
    }

    private static void ExportSingleAnimation(ModelConverter model, AnimationClip clip,
        string animationDirectory, string outputDirectory, HashSet<string> usedNames, CharacterModelExportEntry entry)
    {
        CharacterAnimationExportEntry? animationReport = null;
        try
        {
            var animation = model.ConvertSingleAnimation(clip);
            var unresolved = new UnresolvedTransformModel(model, animation);
            animationReport = DescribeAnimation(animation, model);
            AttachSourceBindingMetadata(clip, animationReport);
            if (animationReport.UnresolvedTracks > 0)
                animationReport.UnresolvedTransformBindings = model.GetUnresolvedAnimationBindings(clip).ToList();
            entry.Animations.Add(animationReport);
            var animationStem = UniqueName(SafeName(animation.Name), usedNames);
            ExportCameraAnimation(clip, animationReport, animationDirectory, outputDirectory, animationStem);
            if (unresolved.AnimationList[0].TrackList.Count > 0 && animationReport.CameraAnimationFile == null)
            {
                var unresolvedDirectory = Path.Combine(animationDirectory, "unresolved-transforms");
                Directory.CreateDirectory(unresolvedDirectory);
                var unresolvedPath = Path.Combine(unresolvedDirectory, animationStem + ".fbx");
                ExportFbx(unresolvedPath, unresolved, false, true);
                animationReport.UnresolvedTransformFile = Path.GetRelativePath(outputDirectory, unresolvedPath).Replace('\\', '/');
            }
            if (model.LastSkeletalMorphSourceControls != null)
            {
                var sourceControlsDirectory = Path.Combine(animationDirectory, "source-controls");
                Directory.CreateDirectory(sourceControlsDirectory);
                var sourceControlsPath = Path.Combine(sourceControlsDirectory, animationStem + ".fbx");
                ExportFbx(sourceControlsPath, model.LastSkeletalMorphSourceControls, false, true);
                animationReport.SourceControlFile = Path.GetRelativePath(outputDirectory, sourceControlsPath).Replace('\\', '/');
            }
            if (animationReport.Keyframes == 0) return;
            var animationPath = Path.Combine(animationDirectory, animationStem + ".fbx");
            var animationModel = new AnimationOnlyModel(model, animation);
            animationReport.IncludesMorphMeshes = animationModel.MeshList != null;
            ExportFbx(animationPath, animationModel, animationModel.MeshList != null, true);
            animationReport.File = Path.GetRelativePath(outputDirectory, animationPath).Replace('\\', '/');
        }
        catch (Exception exception)
        {
            if (animationReport == null)
            {
                animationReport = new CharacterAnimationExportEntry
                {
                    Name = clip.m_Name, SerializedFile = clip.assetsFile.fileName, PathId = clip.m_PathID,
                };
                AttachSourceBindingMetadata(clip, animationReport);
                entry.Animations.Add(animationReport);
            }
            animationReport.Error = exception.ToString();
            entry.Errors.Add($"Animation '{clip.m_Name}' failed: {exception.Message}");
        }
        finally
        {
            if (animationReport != null) animationReport.SkeletalMorphBake = model.LastSkeletalMorphBake;
            model.AnimationList.Clear();
        }
    }

    internal static void ExportCameraAnimation(AnimationClip clip, CharacterAnimationExportEntry report,
        string animationDirectory, string outputDirectory, string stem)
    {
        if (clip.m_ClipBindingConstant?.genericBindings.Any(binding => binding.typeID == ClassIDType.Camera) != true) return;
        string cameraPath = Path.Combine(animationDirectory, "cameras", stem + ".camera.json");
        var camera = EndfieldCameraAnimationExporter.Export(clip, cameraPath);
        report.CameraAnimationFile = Path.GetRelativePath(outputDirectory, cameraPath).Replace('\\', '/');
        report.CameraSampleCount = camera.Bindings.Sum(binding => (long)binding.Samples.Count * binding.Components);
        report.Duration = Math.Max(report.Duration, camera.Duration);
    }

    private static void AttachSourceBindingMetadata(AnimationClip clip, CharacterAnimationExportEntry report)
    {
        report.SerializedFile = clip.assetsFile.fileName;
        report.PathId = clip.m_PathID;
        var bindings = clip.m_ClipBindingConstant?.genericBindings;
        report.SourceBindingMetadataAvailable = bindings != null;
        if (bindings == null) return;
        report.TotalGenericBindings = bindings.Count;
        report.UnsupportedScalarBindings = bindings.Count(binding => binding.typeID != ClassIDType.Transform &&
            binding.typeID != ClassIDType.SkinnedMeshRenderer);
        report.SourceBindingClasses = bindings.GroupBy(binding => binding.typeID)
            .OrderBy(group => (int)group.Key).Select(group => new CharacterAnimationBindingSummary
            {
                ClassId = (int)group.Key,
                ClassName = group.Key.ToString(),
                Count = group.Count(),
                ExportSupport = group.Key == ClassIDType.Transform ? "transform" :
                    group.Key == ClassIDType.SkinnedMeshRenderer ? "blend_shape" : "not_exported_to_fbx",
                Attributes = group.GroupBy(binding => binding.attribute).OrderBy(attributes => attributes.Key)
                    .ToDictionary(attributes => attributes.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        attributes => attributes.Count()),
            }).ToList();
    }

    private static ModelConverter.Options CreateOptions(Game game, HashSet<Material> materials, IEnumerable<GameObject> hierarchy)
    {
        var slots = hierarchy.SelectMany(gameObject => GetRenderers(gameObject))
            .SelectMany(renderer => renderer.m_Materials)
            .Select(pointer => pointer.TryGet(out var material) ? material : null)
            .OfType<Material>();
        return CreateOptions(game, materials, slots);
    }

    internal static ModelConverter.Options CreateOptions(Game game, HashSet<Material> materials, IEnumerable<Material> sourceMaterials)
    {
        var slots = sourceMaterials.SelectMany(material => material.m_SavedProperties.m_TexEnvs)
            .Select(slot => slot.Key).Distinct(StringComparer.Ordinal);
        return new ModelConverter.Options
        {
            imageFormat = ImageFormat.Png,
            game = game,
            collectAnimations = false,
            exportMaterials = true,
            materials = materials,
            uvs = Enumerable.Range(0, 8).ToDictionary(index => $"UV{index}", _ => (true, 0)),
            texs = slots.ToDictionary(slot => slot, TextureDestination, StringComparer.Ordinal),
        };
    }

    private static int TextureDestination(string slot)
    {
        // Preserve all slots in materials.json; only known semantic names are
        // mapped into the limited standard Phong channels supported by FBX.
        var name = slot.TrimStart('_').ToLowerInvariant();
        // Unity's standard _BumpMap stores tangent-space normals, not height.
        if (name is "bumpmap" || name.Contains("normal", StringComparison.Ordinal)) return 1;
        if (name.Contains("specular", StringComparison.Ordinal)) return 2;
        if (name.Contains("bump", StringComparison.Ordinal)) return 3;
        return name is "maintex" or "basemap" or "basetex" or "basecolormap" or "basecolortex" or
            "basecolortexture" or "albedomap" or "albedotex" or "diffusemap" or "diffusetex" or
            "colormap" or "colortex" or "diffusetexture" ? 0 : -1;
    }

    private static IEnumerable<Renderer> GetRenderers(GameObject gameObject)
    {
        if (gameObject.m_SkinnedMeshRenderer != null) yield return gameObject.m_SkinnedMeshRenderer;
        if (gameObject.m_MeshRenderer != null) yield return gameObject.m_MeshRenderer;
    }

    private static object[] CreateRendererDocuments(IEnumerable<GameObject> hierarchy)
    {
        var result = new List<object>();
        foreach (var gameObject in hierarchy)
        {
            var ancestors = GetAncestors(gameObject);
            var path = string.Join('/', ancestors.AsEnumerable().Reverse().Select(item => item.m_Name));
            var effectiveActive = ancestors.All(item => item.m_IsActive);
            var lod = ancestors.Select(item => new
            {
                name = item.m_Name,
                match = Regex.Match(item.m_Name, @"(?:^|[_\-. ])lod[_\-. ]?(\d+)(?=$|[_\-. ])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)),
            }).FirstOrDefault(item => item.match.Success && int.TryParse(item.match.Groups[1].Value, out _));
            foreach (var renderer in GetRenderers(gameObject))
            {
                PPtr<Mesh>? meshPointer = renderer is SkinnedMeshRenderer skin
                    ? skin.m_Mesh : gameObject.m_MeshFilter?.m_Mesh;
                Mesh? mesh = null;
                meshPointer?.TryGet(out mesh);
                result.Add(new
                {
                    hierarchy_path = path,
                    game_object_name = gameObject.m_Name,
                    game_object_file = gameObject.assetsFile.fileName,
                    game_object_path_id = gameObject.m_PathID,
                    local_active = gameObject.m_IsActive,
                    effective_active = effectiveActive,
                    renderer_enabled = renderer.m_Enabled,
                    effective_visible = effectiveActive && renderer.m_Enabled,
                    renderer_type = renderer.type.ToString(),
                    renderer_file = renderer.assetsFile.fileName,
                    renderer_path_id = renderer.m_PathID,
                    mesh_name = mesh?.m_Name,
                    mesh_file = mesh?.assetsFile.fileName,
                    mesh_path_id = mesh?.m_PathID,
                    mesh_resolved = mesh != null,
                    mesh_pointer_file_id = meshPointer?.m_FileID,
                    mesh_pointer_path_id = meshPointer?.m_PathID,
                    mesh_pointer_is_null = meshPointer?.IsNull,
                    material_slots = renderer.m_Materials.Select((pointer, index) =>
                    {
                        var resolved = pointer.TryGet(out var material);
                        return new
                        {
                            index,
                            name = resolved ? material.m_Name : null,
                            serialized_file = resolved ? material.assetsFile.fileName : null,
                            file_id = pointer.m_FileID,
                            path_id = pointer.m_PathID,
                            resolved,
                        };
                    }).ToArray(),
                    lod_annotation = lod == null ? null : new
                    {
                        inferred_level = int.Parse(lod.match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                        matched_name = lod.name,
                        source = "hierarchy_name_only",
                        authoritative = false,
                    },
                });
            }
        }
        return result.ToArray();
    }

    private static List<GameObject> GetAncestors(GameObject gameObject)
    {
        var result = new List<GameObject>();
        var visited = new HashSet<GameObject>();
        var item = gameObject;
        while (visited.Add(item))
        {
            result.Add(item);
            if (item.m_Transform == null || !item.m_Transform.m_Father.TryGet(out var father) ||
                !father.m_GameObject.TryGet(out item)) break;
        }
        return result;
    }

    private static IEnumerable<GameObject> Descendants(GameObject root)
    {
        var pending = new Stack<GameObject>();
        var visited = new HashSet<GameObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var item = pending.Pop();
            if (!visited.Add(item)) continue;
            yield return item;
            if (item.m_Transform == null) continue;
            foreach (var pointer in item.m_Transform.m_Children)
                if (pointer.TryGet(out var child) && child.m_GameObject.TryGet(out var gameObject))
                    pending.Push(gameObject);
        }
    }

    private static void InspectReferences(IEnumerable<GameObject> hierarchy, CharacterModelExportEntry entry)
    {
        var materials = new HashSet<Material>();
        foreach (var gameObject in hierarchy)
        {
            foreach (var component in gameObject.m_Components)
                CheckReference(gameObject, "component", component, entry);
            if (gameObject.m_Transform != null)
                foreach (var child in gameObject.m_Transform.m_Children)
                    CheckReference(gameObject.m_Transform, "child", child, entry);
            foreach (var renderer in GetRenderers(gameObject))
            {
                entry.Renderers++;
                if (renderer is SkinnedMeshRenderer skin)
                {
                    CheckReference(skin, "mesh", skin.m_Mesh, entry);
                    foreach (var bone in skin.m_Bones)
                        CheckReference(skin, "bone", bone, entry);
                    if (skin.m_RootBone != null) CheckReference(skin, "root_bone", skin.m_RootBone, entry);
                }
                else if (gameObject.m_MeshFilter != null)
                    CheckReference(gameObject.m_MeshFilter, "mesh", gameObject.m_MeshFilter.m_Mesh, entry);
                foreach (var materialPointer in renderer.m_Materials)
                {
                    CheckReference(renderer, "material", materialPointer, entry);
                    if (materialPointer.TryGet(out var material)) materials.Add(material);
                }
            }
            if (gameObject.m_Animator != null)
            {
                CheckReference(gameObject.m_Animator, "avatar", gameObject.m_Animator.m_Avatar, entry);
                CheckReference(gameObject.m_Animator, "controller", gameObject.m_Animator.m_Controller, entry);
            }
        }
        foreach (var material in materials)
            foreach (var slot in material.m_SavedProperties.m_TexEnvs)
                CheckReference(material, "texture:" + slot.Key, slot.Value.m_Texture, entry);
    }

    private static void CheckReference<T>(UnityObject source, string role, PPtr<T> pointer,
        CharacterModelExportEntry entry) where T : UnityObject
    {
        if (pointer.IsNull || pointer.TryGet(out _)) return;
        var reference = new CharacterUnresolvedReference
        {
            SourceFile = source.assetsFile.fileName,
            SourcePathId = source.m_PathID,
            SourceType = source.type.ToString(),
            Role = role,
            FileId = pointer.m_FileID,
            PathId = pointer.m_PathID,
            ExternalFile = pointer.m_FileID > 0 && pointer.m_FileID <= source.assetsFile.m_Externals.Count
                ? source.assetsFile.m_Externals[pointer.m_FileID - 1].fileName : null,
        };
        // Colliders, LODGroups and gameplay behaviours may intentionally remain
        // generic Objects because no model exporter needs to decode them. Their
        // presence is distinct from an absent cross-bundle dependency.
        if (pointer.TryGet<UnityObject>(out var existing) && (role == "component" ||
            (role == "controller" && source.assetsFile.assetsManager.SkippedObjectTypes.Contains(existing.type))))
        {
            reference.TargetType = existing.type.ToString();
            entry.UnsupportedComponents.Add(reference);
        }
        else entry.UnresolvedReferences.Add(reference);
    }

    private static bool HasOnlyNullMeshSources(GameObject[] hierarchy)
    {
        var renderers = hierarchy.SelectMany(gameObject => GetRenderers(gameObject)
            .Select(renderer => (gameObject, renderer))).ToArray();
        return renderers.Length > 0 && renderers.All(item => item.renderer switch
        {
            SkinnedMeshRenderer skin => skin.m_Mesh.IsNull,
            MeshRenderer => item.gameObject.m_MeshFilter?.m_Mesh.IsNull == true,
            _ => false,
        });
    }

    internal static void NormalizeTextureNames(IImported converted)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var texture in converted.TextureList)
        {
            var original = texture.Name;
            texture.Name = UniqueName(SafeName(Path.GetFileNameWithoutExtension(original)), used) + ".png";
            names.Add(original, texture.Name);
        }
        foreach (var texture in converted.MaterialList.SelectMany(material => material.Textures ?? new List<ImportedMaterialTexture>()))
            if (names.TryGetValue(texture.Name, out var fileName)) texture.Name = fileName;
    }

    internal static object[] CreateMaterialDocuments(HashSet<Material> materials, IImported converted)
    {
        return materials.OrderBy(material => material.m_Name, StringComparer.Ordinal).Select(material =>
        {
            var importedMaterial = converted.MaterialList.FirstOrDefault(item => item.Name == material.m_Name);
            var importedTextures = importedMaterial?.Textures ?? new List<ImportedMaterialTexture>();
            var textureIndex = 0;
            var slots = material.m_SavedProperties.m_TexEnvs.Select(slot =>
            {
                var found = slot.Value.m_Texture.TryGet<Texture2D>(out var texture);
                var file = found && textureIndex < importedTextures.Count ? importedTextures[textureIndex++].Name : null;
                var decoded = file != null && converted.TextureList.Any(item => item.Name == file);
                return new
                {
                    slot = slot.Key,
                    file = decoded ? file : null,
                    texture_name = found ? texture.m_Name : null,
                    texture_file = found ? texture.assetsFile.fileName : null,
                    texture_path_id = slot.Value.m_Texture.m_PathID,
                    resolved = found,
                    decoded,
                    fbx_channel = TextureDestination(slot.Key),
                    scale = new[] { slot.Value.m_Scale.X, slot.Value.m_Scale.Y },
                    offset = new[] { slot.Value.m_Offset.X, slot.Value.m_Offset.Y },
                };
            }).ToArray();
            return (object)new
            {
                name = material.m_Name,
                serialized_file = material.assetsFile.fileName,
                path_id = material.m_PathID,
                shader = new { file_id = material.m_Shader.m_FileID, path_id = material.m_Shader.m_PathID,
                    name = material.m_Shader.TryGet(out var shader) ? shader.m_ParsedForm?.m_Name : null },
                material.m_ValidKeywords,
                material.m_InvalidKeywords,
                material.m_CustomRenderQueue,
                material.m_StringTagMap,
                material.m_DisabledShaderPasses,
                texture_slots = slots,
                floats = material.m_SavedProperties.m_Floats.Select(item => new { name = item.Key, value = item.Value }).ToArray(),
                integers = material.m_SavedProperties.m_Ints?.Select(item => new { name = item.Key, value = item.Value }).ToArray(),
                colors = material.m_SavedProperties.m_Colors.Select(item => new { name = item.Key,
                    value = new[] { item.Value.R, item.Value.G, item.Value.B, item.Value.A } }).ToArray(),
            };
        }).ToArray();
    }

    private static IEnumerable<float> TrackTimes(ImportedAnimationKeyframedTrack track) =>
        track.Translations.Select(key => key.time).Concat(track.Rotations.Select(key => key.time))
            .Concat(track.Scalings.Select(key => key.time))
            .Concat(track.BlendShape?.Keyframes.Select(key => key.time) ?? Enumerable.Empty<float>());

    internal static void ExportFbx(string path, IImported model, bool skins, bool castToBone = false)
    {
        // The inherited FBX exporter temporarily changes the process directory.
        lock (FbxLock)
        {
            var originalDirectory = Environment.CurrentDirectory;
            try
            {
                ModelExporter.ExportFbx(path, model, new Fbx.ExportOptions
                {
                    eulerFilter = true, filterPrecision = 0.25f, exportAllNodes = true,
                    exportSkins = skins, exportAnimations = true, exportBlendShape = true,
                    // FBX system units are centimeters per source unit. Unity
                    // coordinates use meters, so a source unit is 100 cm.
                    castToBone = castToBone, boneSize = 10, scaleFactor = 100, fbxVersion = 3, fbxFormat = 0,
                });
            }
            finally { Environment.CurrentDirectory = originalDirectory; }
        }
    }

    private static string SafeName(string name)
    {
        foreach (var character in Path.GetInvalidFileNameChars()) name = name.Replace(character, '_');
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) name = "unnamed";
        // FBX backend limits texture stems to 100 characters.
        return name.Length > 80 ? name[..80] : name;
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        for (var suffix = 2; ; suffix++)
        {
            var candidate = name + "_" + suffix;
            if (used.Add(candidate)) return candidate;
        }
    }

    private static void WriteJson(string path, object value) =>
        File.WriteAllText(path, JsonConvert.SerializeObject(value, Formatting.Indented,
            new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));

    private sealed class AnimationOnlyModel : IImported
    {
        public ImportedFrame RootFrame { get; }
        public List<ImportedMesh> MeshList { get; }
        public List<ImportedMaterial> MaterialList { get; } = new();
        public List<ImportedTexture> TextureList { get; } = new();
        public List<ImportedKeyframedAnimation> AnimationList { get; }
        public List<ImportedMorph> MorphList { get; }

        public AnimationOnlyModel(ModelConverter model, ImportedKeyframedAnimation animation)
        {
            RootFrame = model.RootFrame;
            AnimationList = new() { animation };
            var morphPaths = animation.TrackList.Where(track => track.BlendShape?.Keyframes.Count > 0)
                .Select(track => track.Path).ToHashSet(StringComparer.Ordinal);
            // FBX blendshape curves need a mesh with matching morph channels.
            // Include only those meshes, with no redundant texture copies; the
            // complete textured geometry remains in the bind-pose model.
            MeshList = morphPaths.Count == 0 ? null! : model.MeshList.Where(mesh => morphPaths.Contains(mesh.Path)).ToList();
            MorphList = model.MorphList.Where(morph => morphPaths.Contains(morph.Path)).ToList();
        }
    }

    private sealed class UnresolvedTransformModel : IImported
    {
        public ImportedFrame RootFrame { get; } = new() { Name = "UnresolvedSourceTransforms", LocalRotation = Quaternion.Zero, LocalScale = Vector3.One };
        public List<ImportedMesh> MeshList => null!;
        public List<ImportedMaterial> MaterialList { get; } = new();
        public List<ImportedTexture> TextureList { get; } = new();
        public List<ImportedMorph> MorphList { get; } = new();
        public List<ImportedKeyframedAnimation> AnimationList { get; }

        public UnresolvedTransformModel(ModelConverter model, ImportedKeyframedAnimation animation)
        {
            var motion = new ImportedKeyframedAnimation { Name = animation.Name + "_unresolved_transforms", SampleRate = animation.SampleRate, TrackList = new() };
            AnimationList = new() { motion };
            foreach (var track in animation.TrackList.Where(track => track.Path != null && model.RootFrame.FindFrameByPath(track.Path) == null))
            {
                if (track.Translations.Count + track.Rotations.Count + track.Scalings.Count == 0) continue;
                var frame = RootFrame;
                foreach (string name in track.Path.Split('/'))
                {
                    var child = frame.FindChild(name, false);
                    if (child == null)
                    {
                        child = new ImportedFrame { Name = name, LocalRotation = Quaternion.Zero, LocalScale = Vector3.One };
                        frame.AddChild(child);
                    }
                    frame = child;
                }
                var preserved = motion.FindTrack(frame.Path);
                preserved.Translations.AddRange(track.Translations);
                preserved.Rotations.AddRange(track.Rotations);
                preserved.Scalings.AddRange(track.Scalings);
            }
        }
    }

    private sealed class ModelView(ModelConverter model, List<ImportedKeyframedAnimation> animations) : IImported
    {
        public ImportedFrame RootFrame => model.RootFrame;
        public List<ImportedMesh> MeshList => model.MeshList;
        public List<ImportedMaterial> MaterialList => model.MaterialList;
        public List<ImportedTexture> TextureList => model.TextureList;
        public List<ImportedKeyframedAnimation> AnimationList => animations;
        public List<ImportedMorph> MorphList => model.MorphList;
    }
}

public sealed class CharacterModelExportReport
{
    public int Schema { get; init; } = 1;
    public bool SplitAnimations { get; set; }
    public int SerializedFiles { get; set; }
    public int LoadedObjects { get; set; }
    public int LoadedAnimationClips { get; set; }
    public int SelectedAnimationClips { get; set; }
    public bool IncludeAnimations { get; set; }
    public string? AnimationPattern { get; set; }
    public CharacterModelAnimationRule[]? AnimationRules { get; set; }
    public string? RootPattern { get; set; }
    public string[]? RootSourceFiles { get; set; }
    public List<CharacterAnimationSkipEntry> SkippedAnimations { get; } = new();
    public List<CharacterModelExportEntry> Models { get; } = new();
    public List<string> Errors { get; } = new();
    public bool Success => Models.Count > 0 && Errors.Count == 0 &&
        Models.All(model => model.ModelFile != null && model.Errors.Count == 0 && model.UnresolvedReferences.Count == 0);
}

public sealed class CharacterModelExportEntry
{
    public string Name { get; set; } = "";
    public string SerializedFile { get; set; } = "";
    public string? OriginalPath { get; set; }
    public long PathId { get; set; }
    public string Directory { get; set; } = "";
    public string? ModelFile { get; set; }
    public string? RendererMetadataFile { get; set; }
    public string? SkeletalMorphMetadataFile { get; set; }
    public bool MainModelIncludesAnimations { get; set; }
    public string GeometrySource { get; set; } = "serialized_mesh";
    public int SelectedAnimationClips { get; set; }
    public int HierarchyNodes { get; set; }
    public int Renderers { get; set; }
    public int Meshes { get; set; }
    public int SkinnedMeshes { get; set; }
    public int Bones { get; set; }
    public int UnresolvedBoneBindings { get; set; }
    public long Vertices { get; set; }
    public long Triangles { get; set; }
    public int BlendShapeChannels { get; set; }
    public int Materials { get; set; }
    public int Textures { get; set; }
    public List<CharacterAnimationExportEntry> Animations { get; } = new();
    public List<CharacterUnresolvedReference> UnresolvedReferences { get; } = new();
    public List<CharacterUnresolvedReference> UnsupportedComponents { get; } = new();
    public List<string> Errors { get; } = new();
}

public sealed class CharacterAnimationExportEntry
{
    public string Name { get; set; } = "";
    public string? File { get; set; }
    public string? SourceControlFile { get; set; }
    public string? CameraAnimationFile { get; set; }
    public string? UnresolvedTransformFile { get; set; }
    public long CameraSampleCount { get; set; }
    public List<ModelConverter.UnresolvedAnimationBinding> UnresolvedTransformBindings { get; set; } = [];
    public bool IncludesMorphMeshes { get; set; }
    public string? SerializedFile { get; set; }
    public long PathId { get; set; }
    public string? Error { get; set; }
    public EndfieldSkeletalMorphBakeReport? SkeletalMorphBake { get; set; }
    public float SampleRate { get; set; }
    public int Tracks { get; set; }
    public int SourceTracks { get; set; }
    public int UnresolvedTracks { get; set; }
    public long SourceKeyframes { get; set; }
    public long UnresolvedKeyframes { get; set; }
    public bool SourceBindingMetadataAvailable { get; set; }
    public int TotalGenericBindings { get; set; }
    public int UnsupportedScalarBindings { get; set; }
    public List<CharacterAnimationBindingSummary> SourceBindingClasses { get; set; } = new();
    public long Keyframes { get; set; }
    public float Duration { get; set; }
}

/// <summary>Explicit clip ownership for one or more model root names. Unmatched roots receive no clips.</summary>
public sealed class CharacterModelAnimationRule
{
    public string RootPattern { get; set; } = "";
    public string AnimationPattern { get; set; } = "";
}

public sealed class CharacterAnimationBindingSummary
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public int Count { get; set; }
    public string ExportSupport { get; set; } = "";
    public Dictionary<string, int> Attributes { get; set; } = new();
}

public sealed class CharacterAnimationSkipEntry
{
    public string Name { get; set; } = "";
    public string SerializedFile { get; set; } = "";
    public long PathId { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class CharacterUnresolvedReference
{
    public string SourceFile { get; set; } = "";
    public long SourcePathId { get; set; }
    public string SourceType { get; set; } = "";
    public string Role { get; set; } = "";
    public int FileId { get; set; }
    public long PathId { get; set; }
    public string? ExternalFile { get; set; }
    public string? TargetType { get; set; }
}
