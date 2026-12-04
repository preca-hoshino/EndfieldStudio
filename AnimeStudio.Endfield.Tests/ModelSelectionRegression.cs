using System.IO.Compression;
using System.Text.Json;
using AnimeStudio.Endfield;
using CliProgram = AnimeStudio.Endfield.Cli.Program;
using VfsFileInfo = AnimeStudio.Endfield.FileInfo;

internal static class ModelSelectionRegression
{
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "endfield-model-selection-regression-" + Guid.NewGuid().ToString("N"));
        string primary = Path.Combine(root, "update"), baseline = Path.Combine(root, "base");
        const string prefix = "Data/Bundles/Windows/";
        try
        {
            byte[] manifest;
            using (var stream = new MemoryStream())
            {
                using (var compressor = new BrotliStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                    compressor.Write(OriginalManifestDependencyRegression.FixtureBody());
                manifest = stream.ToArray();
            }
            void Index(string layer, BlockType block, UInt128 id, params VfsFileInfo[] files) =>
                VfsOverlayRegression.WriteIndex(layer, block, new ChunkInfo
                { Md5Name = id, ContentMd5 = id, Length = files.Max(file => file.Offset + file.Length), BlockType = block, Files = files.ToList() });
            VfsFileInfo Entry(string name, long offset = 0, long length = 1) => new()
            { FileName = prefix + name, Offset = offset, Length = length, FileDataMd5 = 100 };
            Index(primary, BlockType.BundleManifest, 99, Entry("manifest.hgmmap", length: manifest.Length));
            string latestManifest = VfsOverlayRegression.WritePhysicalChunk(primary, BlockType.BundleManifest, 99, manifest);
            // A stale base manifest is intentionally invalid; the update manifest
            // is the only authority for selected paths and dependency indexes.
            Index(baseline, BlockType.BundleManifest, 98, Entry("manifest.hgmmap"));
            VfsOverlayRegression.WritePhysicalChunk(baseline, BlockType.BundleManifest, 98, [9]);
            Index(primary, BlockType.Bundle, 42, Entry("main/root.ab"), Entry("main/material.ab", 1), Entry("main/texture.ab", 2));
            Index(primary, BlockType.InitialBundle, 43, Entry("initial/shared.ab"));
            VfsOverlayRegression.WritePhysicalChunk(baseline, BlockType.Bundle, 42, [11, 12, 13]);
            string shared = VfsOverlayRegression.WritePhysicalChunk(baseline, BlockType.InitialBundle, 43, [14]);
            string output = Path.Combine(root, "complete");
            int result = Invoke(primary, baseline, output, "assets/character/root\\.prefab");
            Check(result == 0, "model --list must resolve current manifest and base-only chunks without loading Unity or FBX");
            using (var json = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(output, "selection.json"))))
            {
                JsonElement row = json.RootElement;
                Check(row.GetProperty("matched_bundles").GetInt32() == 1 && row.GetProperty("total_bundles").GetInt32() == 4,
                    "CLI asset-path selection must include the complete direct dependency closure and exclude reverse dependents");
                Check(row.GetProperty("missing_bundles").GetArrayLength() == 0 && row.GetProperty("compressed_bytes").GetInt64() == 4,
                    "Selection must describe all required extents without missing chunks");
                JsonElement sources = row.GetProperty("sources");
                Check(sources.GetArrayLength() == 4 && sources.EnumerateArray().All(source =>
                    source.GetProperty("layer").GetString() == Path.Combine(baseline, "VFS")),
                    "Every selected source must identify the physical base layer while preserving current index entries");
            }
            Check(Directory.GetFiles(output).Length == 1, "List mode must write only the reviewable selection document");
            string vfxOutput = Path.Combine(root, "vfx");
            Check(Invoke(primary, baseline, vfxOutput, "assets/character/root\\.prefab", "vfx") == 0 &&
                File.ReadAllBytes(Path.Combine(vfxOutput, "selection.json")).SequenceEqual(File.ReadAllBytes(Path.Combine(output, "selection.json"))),
                "VFX list mode must use the same manifest closure and VFS overlay as model list mode");
            Check(Invoke(primary, baseline, vfxOutput, "assets/character/root\\.prefab", "vfx") == 2,
                "VFX must not overwrite an existing report");
            string baseManifest = VfsOverlayRegression.WritePhysicalChunk(baseline, BlockType.BundleManifest, 99, manifest);
            System.IO.File.Delete(latestManifest);
            Check(Invoke(primary, baseline, Path.Combine(root, "base-manifest"), "assets/character/root\\.prefab") == 0,
                "The latest manifest index must resolve its exact unchanged chunk from the base layer too");
            System.IO.File.Delete(shared);
            string missingOutput = Path.Combine(root, "missing");
            Check(Invoke(primary, baseline, missingOutput, "assets/character/root\\.prefab") == 2,
                "A missing required dependency must make model --list fail");
            using (var json = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(missingOutput, "selection.json"))))
                Check(json.RootElement.GetProperty("missing_bundles").EnumerateArray().Single().GetString() == "initial/shared.ab",
                    "Missing dependency reports must name the exact unavailable bundle");
            Check(Invoke(primary, baseline, Path.Combine(root, "unmatched"), "never-matches") == 2,
                "Unmatched asset-path selections cannot report success");
            System.IO.File.Delete(baseManifest);
            Check(Invoke(primary, baseline, Path.Combine(root, "missing-manifest"), "assets/character/root\\.prefab") == 2,
                "A missing latest manifest cannot be silently replaced with a stale same-path base manifest");
            Console.WriteLine("PASS: model --list current manifest selection, dependency closure, physical overlay sources, and missing-dependency failure");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static int Invoke(string primary, string baseline, string output, string pattern, string command = "model")
    {
        TextWriter previousOut = Console.Out, previousError = Console.Error;
        using var captured = new StringWriter();
        try
        {
            Console.SetOut(captured); Console.SetError(captured);
            return CliProgram.Main([command, "--vfs", primary, "--base-vfs", baseline, "--out", output,
                "--asset-path", pattern, "--list"]).GetAwaiter().GetResult();
        }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
