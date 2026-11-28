using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeStudio.Endfield;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

internal static partial class Program
{
    private static int RunScene(string[] args)
    {
        string? vfs = null, baseVfs = null, output = null, scene = null;
        bool list = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--vfs": vfs = RequireValue(args, ref i, arg); break;
                case "--base-vfs": baseVfs = RequireValue(args, ref i, arg); break;
                case "--out": output = RequireValue(args, ref i, arg); break;
                case "--scene-id": scene = RequireValue(args, ref i, arg); break;
                case "--list": list = true; break;
                default: throw new ArgumentException($"Unknown scene argument: {arg}");
            }
        }
        if (vfs is null || output is null || scene is null || !Regex.IsMatch(scene, @"\A[a-zA-Z0-9_-]{1,128}\z"))
            throw new ArgumentException("scene requires --vfs, --out and a valid --scene-id");
        if (!list && (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess))
            throw new PlatformNotSupportedException("The bundled FBX exporter currently requires Windows x64");

        output = Path.GetFullPath(output);
        var destination = new OriginalOutput(output);
        var layers = new List<VfsLoader> { new(vfs, Keys.ChaCha20Key) };
        if (baseVfs is not null) layers.Add(new(baseVfs, Keys.ChaCha20Key));
        var index = VfsOverlay.SelectSources(layers, [BlockType.Streaming, BlockType.ExtendData, BlockType.BundleManifest]);
        string prefix = $"Streaming/Data/Streaming/PC/{scene}/Streaming/InitChunkData_";
        // Count from the authoritative index too: overlay resolution omits missing chunks.
        var names = layers.Select(layer => layer.TryLoadBlockInfo(BlockType.Streaming, out var block) ? block : null)
            .FirstOrDefault(block => block != null)?.Chunks.SelectMany(chunk => chunk.Files)
            .Select(file => "Streaming/" + file.FileName.Replace('\\', '/'))
            .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && path.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToArray() ?? [];
        if (names.Length == 0) throw new InvalidDataException($"No PC init chunks for scene {scene}");
        VfsSource Required(string identity) => index.TryGetValue(identity, out var source) ? source :
            throw new FileNotFoundException($"Scene input missing: {identity}");
        var placements = names.SelectMany(name => StreamedSceneChunk.Read(ReadSceneSource(Required(name), 128 * 1024 * 1024))
            .Select(placement => (Chunk: Path.GetFileNameWithoutExtension(name)["InitChunkData_".Length..], Placement: placement))).ToArray();
        if (placements.Length == 0) throw new InvalidDataException($"No supported static render placements for scene {scene}");
        var keys = placements.SelectMany(row => row.Placement.Draws).SelectMany(draw => new[] { draw.Mesh, draw.Material }).ToHashSet();

        string scratch = Path.Combine(Path.GetTempPath(), "endfield-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var manager = new AS.AssetsManager { Game = AS.GameManager.GetGame(AS.GameType.ArknightsEndfield),
            Silent = true, ThrowOnLoadError = true, PerFileAllocBudgetBytes = 512L * 1024 * 1024 };
        manager.SkippedObjectTypes.UnionWith([AS.ClassIDType.AnimatorController, AS.ClassIDType.AnimatorOverrideController]);
        try
        {
            using var catalog = new FileStream(Path.Combine(scratch, "paths.bin"), FileMode.CreateNew, FileAccess.ReadWrite);
            ExtractSceneSource(Required("ExtendData/Data/ExtendData/Main/StringPathHash.bin"), catalog);
            var paths = StreamedScenePaths.Resolve(catalog, keys);
            var wanted = paths.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sourcesByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bundleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in index.Values.Where(item => item.Block == BlockType.BundleManifest && item.File.FileName.EndsWith(".hgmmap", StringComparison.OrdinalIgnoreCase)))
            {
                using var stream = new MemoryStream(ReadSceneSource(input, 256 * 1024 * 1024), writable: false);
                var manifest = OriginalAssetManifest.Load(stream);
                var seeds = new List<string>();
                foreach (var (bundle, assets) in manifest.PathsByBundle)
                {
                    foreach (string path in assets.Where(wanted.Contains))
                    {
                        if (!sourcesByPath.TryAdd(path, bundle) && !string.Equals(sourcesByPath[path], bundle, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Multiple bundles for scene asset {path}");
                        seeds.Add(bundle);
                    }
                }
                bundleNames.UnionWith(manifest.GetDependencyClosure(seeds));
            }
            string[] missingPaths = wanted.Except(sourcesByPath.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            string[] missingHashes = keys.Where(key => key != 0 && !paths.ContainsKey(key)).Order().Select(key => $"{key:x16}").ToArray();
            var bundles = VfsOverlay.SelectSources(layers, [BlockType.Bundle, BlockType.InitialBundle]).Values
                .Where(source => bundleNames.Contains(ModelBundleName(source.File.FileName)))
                .ToDictionary(source => ModelBundleName(source.File.FileName), StringComparer.OrdinalIgnoreCase);
            string[] missingBundles = bundleNames.Except(bundles.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            destination.Write("selection.json", "scene:selection", stream => JsonSerializer.Serialize(stream, new
            {
                schema = 1, scene_id = scene, chunks = names, placements = placements.Length,
                lod0_draws = placements.Sum(row => row.Placement.Draws.Length),
                bundles = bundleNames.Order(StringComparer.Ordinal), missing_bundles = missingBundles,
                missing_hashes = missingHashes, missing_paths = missingPaths,
                assets = paths.OrderBy(item => item.Key).ToDictionary(item => $"{item.Key:x16}", item => item.Value),
            }, OriginalJson));
            if (missingHashes.Length + missingPaths.Length + missingBundles.Length != 0)
                throw new InvalidDataException("Scene has unresolved asset inputs; see selection.json");
            Console.WriteLine($"scene selection: {names.Length} chunks, {placements.Length} placements, {bundles.Count} bundles");
            if (list) return 0;

            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, source) in bundles.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                string path = Path.Combine(scratch, $"{files.Count:D5}_{Path.GetFileName(name)}");
                using (var stream = File.Create(path)) ExtractSceneSource(source, stream);
                files.Add(name, path);
            }
            manager.LoadFiles(files.Values.ToArray());
            var bundleFiles = manager.assetsFileList.Where(file => file.originalPath != null)
                .ToLookup(file => Path.GetFullPath(file.originalPath), StringComparer.OrdinalIgnoreCase);
            var resolved = paths.ToDictionary(item => item.Key, item => StreamedSceneExporter.ResolveAsset(
                bundleFiles[files[sourcesByPath[item.Value]]], item.Value));
            StreamedSceneExporter.Export(scene, output, scratch, destination, manager.Game, placements, paths, resolved);
            return 0;
        }
        finally
        {
            manager.Clear();
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static byte[] ReadSceneSource(VfsSource source, int maximum)
    {
        if (source.File.Length > maximum) throw new InvalidDataException($"Scene input exceeds size limit: {source.Identity}");
        using var stream = new MemoryStream((int)source.File.Length);
        ExtractSceneSource(source, stream);
        return stream.ToArray();
    }

    private static void ExtractSceneSource(VfsSource source, Stream stream) =>
        OriginalExtract(source.Loader, new(source.Block, source.Chunk, source.File), stream);
}
