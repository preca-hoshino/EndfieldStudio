using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeStudio.Endfield;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

internal static partial class Program
{
    private static int RunModelOrVfx(string command, string[] args)
    {
        bool effects = command == "vfx";
        string? vfs = null, baseVfs = null, output = null, assetPattern = null, rootPattern = null, scratchParent = null;
        string? animationPattern = null, modelPattern = null, animationRulesPath = null;
        bool list = false, keepBundles = false, splitAnimations = false, includeAnimations = true;
        int threads = Math.Min(Environment.ProcessorCount, 8), memoryGb = 32;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--vfs": vfs = RequireValue(args, ref i, arg); break;
                case "--base-vfs": baseVfs = RequireValue(args, ref i, arg); break;
                case "--out": output = RequireValue(args, ref i, arg); break;
                case "--asset-path": assetPattern = RequireValue(args, ref i, arg); break;
                case "--root-name" when !effects: rootPattern = RequireValue(args, ref i, arg); break;
                case "--model-path" when !effects: modelPattern = RequireValue(args, ref i, arg); break;
                case "--animation-name" when !effects: animationPattern = RequireValue(args, ref i, arg); break;
                case "--animation-rules" when !effects: animationRulesPath = RequireValue(args, ref i, arg); break;
                case "--scratch": scratchParent = RequireValue(args, ref i, arg); break;
                case "--threads": threads = int.Parse(RequireValue(args, ref i, arg)); break;
                case "--max-memory-gb": memoryGb = int.Parse(RequireValue(args, ref i, arg)); break;
                case "--list": list = true; break;
                case "--keep-bundles": keepBundles = true; break;
                case "--split-animations" when !effects: splitAnimations = true; break;
                case "--no-animations" when !effects: includeAnimations = false; break;
                default: throw new ArgumentException($"Unknown {command} argument: {arg}");
            }
        }
        if (vfs is null || output is null || assetPattern is null)
            throw new ArgumentException($"{command} requires --vfs, --out and --asset-path");
        if (threads < 1 || threads > 128 || memoryGb < 1 || memoryGb > 1024)
            throw new ArgumentException($"Invalid {command} thread count or memory budget");
        var animationRules = animationRulesPath == null ? null :
            JsonSerializer.Deserialize<List<CharacterModelAnimationRule>>(File.ReadAllText(animationRulesPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new ArgumentException("Animation rules must be a JSON array of RootPattern/AnimationPattern objects");
        if (!includeAnimations && animationRules != null)
            throw new ArgumentException("--animation-rules cannot be combined with --no-animations");
        var pattern = new Regex(assetPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        if (rootPattern is not null) _ = new Regex(rootPattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        if (animationPattern is not null) _ = new Regex(animationPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        var modelRegex = modelPattern is null ? null : new Regex(modelPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        output = Path.GetFullPath(output);
        if (effects && Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new IOException($"VFX output directory is not empty: {output}");
        var destination = new OriginalOutput(output);
        var loader = new VfsLoader(vfs, Keys.ChaCha20Key);
        var layers = new List<VfsLoader> { loader };
        if (baseVfs is not null) layers.Add(new VfsLoader(baseVfs, Keys.ChaCha20Key));
        var manifests = new List<OriginalAssetManifest>();
        foreach (var source in VfsOverlay.SelectSources(layers, new[] { BlockType.BundleManifest }).Values
                     .Where(source => source.File.FileName.EndsWith(".hgmmap", StringComparison.OrdinalIgnoreCase)))
        {
            using var data = new MemoryStream();
            OriginalExtract(source.Loader, new(source.Block, source.Chunk, source.File), data);
            data.Position = 0;
            manifests.Add(OriginalAssetManifest.Load(data));
        }
        if (manifests.Count == 0) throw new InvalidDataException($"No BundleManifest available for {command} dependency selection");

        var seeds = new SortedDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modelBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in manifests)
        {
            var roots = new List<string>();
            foreach (var pair in manifest.PathsByBundle)
            {
                bool modelMatch = modelRegex is not null && pair.Value.Any(path => modelRegex.IsMatch(path));
                if (modelMatch) modelBundles.Add(pair.Key);
                string[] matches = pair.Value.Where(path => pattern.IsMatch(path)).ToArray();
                if (matches.Length == 0 && !modelMatch) continue;
                seeds[pair.Key] = matches;
                roots.Add(pair.Key);
            }
            selected.UnionWith(manifest.GetDependencyClosure(roots));
        }
        if (seeds.Count == 0) throw new InvalidDataException("No asset paths match --asset-path");
        if (modelRegex is not null && modelBundles.Count == 0) throw new InvalidDataException("No asset paths match --model-path");
        var available = new Dictionary<string, (VfsLoader Loader, OriginalSource Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in VfsOverlay.SelectSources(layers, new[] { BlockType.Bundle, BlockType.InitialBundle }).Values)
        {
            string name = ModelBundleName(candidate.File.FileName);
            if (!selected.Contains(name)) continue;
            if (!available.TryAdd(name, (candidate.Loader, new(candidate.Block, candidate.Chunk, candidate.File))))
                throw new InvalidDataException($"Ambiguous VFS {command} bundle: {name}");
        }
        string[] missing = selected.Except(available.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var sources = available.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray();
        destination.Write("selection.json", command + ":selection", stream => JsonSerializer.Serialize(stream, new
        {
            schema = 1, asset_pattern = assetPattern, root_pattern = rootPattern, model_pattern = modelPattern,
            animation_pattern = animationPattern, model_bundles = modelBundles.Order(StringComparer.Ordinal),
            matched_bundles = seeds.Count, total_bundles = selected.Count,
            compressed_bytes = sources.Sum(source => source.Source.File.Length),
            roots = seeds, missing_bundles = missing,
            sources = sources.Select(source => new { source = source.Source.Identity, bytes = source.Source.File.Length,
                layer = source.Loader.VfsPath, seed = seeds.ContainsKey(ModelBundleName(source.Source.File.FileName)) }),
        }, OriginalJson));
        Console.WriteLine($"{command} selection: {seeds.Count} matched bundles, {selected.Count} including dependencies, {sources.Sum(source => source.Source.File.Length) / 1048576.0:F1} MiB");
        Console.WriteLine($"Selection: {Path.Combine(output, "selection.json")}");
        if (missing.Length > 0) throw new FileNotFoundException($"{command} dependency bundles are absent from this VFS: " + string.Join(", ", missing.Take(20)));
        if (list) return 0;
        if (!effects && (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess))
            throw new PlatformNotSupportedException("The bundled FBX exporter currently requires Windows x64");

        string scratch = Path.GetFullPath(Path.Combine(scratchParent ?? Path.GetTempPath(), $"endfield-{command}-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(scratch);
        long budget = (long)memoryGb * 1024 * 1024 * 1024;
        var manager = new AS.AssetsManager
        {
            Game = AS.GameManager.GetGame(AS.GameType.ArknightsEndfield), Silent = true,
            SkipProcess = false, ThrowOnLoadError = true, PerFileAllocBudgetBytes = budget,
        };
        // Endfield custom controllers are engine state machines. Explicit clip
        // conversion needs Animator/Avatar, not controller deserialization.
        manager.SkippedObjectTypes.UnionWith(new[] { AS.ClassIDType.AnimatorController, AS.ClassIDType.AnimatorOverrideController });
        try
        {
            Console.WriteLine($"Preparing {sources.Length} bundles in {scratch}");
            var paths = new string[sources.Length];
            int completed = 0;
            Parallel.For(0, sources.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, index =>
            {
                var source = sources[index].Source;
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Identity)))[..16];
                string path = Path.Combine(scratch, hash + "_" + Path.GetFileName(source.File.FileName));
                using (var stream = File.Create(path)) OriginalExtract(sources[index].Loader, source, stream);
                paths[index] = path;
                int done = Interlocked.Increment(ref completed);
                if (done % 100 == 0 || done == sources.Length) Console.WriteLine($"Prepared {done}/{sources.Length}");
            });
            Console.WriteLine($"Reading {command} objects and resolving cross-bundle references...");
            manager.LoadFiles(paths);
            Console.WriteLine($"Loaded {manager.assetsFileList.Count} serialized files, {manager.assetsFileList.Sum(file => file.Objects.Count)} objects");
            var requiredTypes = new HashSet<int>
            {
                (int)AS.ClassIDType.GameObject, (int)AS.ClassIDType.Transform, (int)AS.ClassIDType.Mesh,
                (int)AS.ClassIDType.SkinnedMeshRenderer, (int)AS.ClassIDType.MeshRenderer,
                (int)AS.ClassIDType.MeshFilter, (int)AS.ClassIDType.Animator, (int)AS.ClassIDType.Avatar,
                (int)AS.ClassIDType.Material, (int)AS.ClassIDType.Texture2D, (int)AS.ClassIDType.AnimationClip,
            };
            if (effects) requiredTypes.UnionWith([(int)AS.ClassIDType.AssetBundle, (int)AS.ClassIDType.MonoBehaviour]);
            var failedObjects = manager.assetsFileList.SelectMany(file => file.m_Objects
                .Where(info => requiredTypes.Contains(info.classID) && !file.ObjectsDic.ContainsKey(info.m_PathID))
                .Select(info => new { serialized_file = file.fileName, path_id = info.m_PathID,
                    type = ((AS.ClassIDType)info.classID).ToString() })).ToArray();
            destination.Write("load-report.json", command + ":load", stream => JsonSerializer.Serialize(stream, new
            {
                serialized_files = manager.assetsFileList.Count,
                metadata_only_types = manager.SkippedObjectTypes.Select(type => type.ToString()).Order(StringComparer.Ordinal).ToArray(),
                classes = manager.assetsFileList.SelectMany(file => file.Objects).GroupBy(obj => obj.type.ToString())
                    .OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count()),
                failed_required_objects = failedObjects,
            }, OriginalJson));
            if (failedObjects.Length > 0)
                throw new InvalidDataException($"{failedObjects.Length} required {command} objects failed to parse; see load-report.json");
            if (effects)
            {
                var byStagedPath = sources.Select((source, index) => (source.Source, Path: paths[index]))
                    .ToDictionary(pair => pair.Path, pair => new VfxBundleSource(pair.Source.Identity,
                        seeds.GetValueOrDefault(ModelBundleName(pair.Source.File.FileName)) ?? []), StringComparer.OrdinalIgnoreCase);
                int result = ExportVfxAssets(manager, byStagedPath, destination, budget);
                Console.WriteLine($"VFX report: {Path.Combine(output, "vfx-report.json")}");
                return result;
            }
            HashSet<string>? rootSourceFiles = modelRegex is null ? null : sources.Select((source, index) => (source, index))
                .Where(item => modelBundles.Contains(ModelBundleName(item.source.Source.File.FileName)))
                .Select(item => Path.GetFullPath(paths[item.index])).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var report = CharacterModelExporter.Export(manager, output, rootPattern, splitAnimations, includeAnimations,
                animationPattern, rootSourceFiles, animationRules);
            destination.Write("model-report.json", "model:report", stream => JsonSerializer.Serialize(stream, report, OriginalJson));
            Console.WriteLine($"Model report: {Path.Combine(output, "model-report.json")}");
            Console.WriteLine($"Exported {report.Models.Count} model hierarchies; success={report.Success}");
            return report.Success ? 0 : 2;
        }
        finally
        {
            manager.Clear();
            // Only the unique directory created by this invocation can be removed.
            if (!keepBundles && Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            else if (keepBundles) Console.WriteLine($"Retained debugging bundles: {scratch}");
        }
    }

    private static string ModelBundleName(string name)
    {
        const string prefix = "Data/Bundles/Windows/";
        name = name.Replace('\\', '/');
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
    }
}
