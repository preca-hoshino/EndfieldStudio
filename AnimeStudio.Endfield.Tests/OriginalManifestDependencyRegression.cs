using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using AnimeStudio.Endfield.Cli;

internal static class OriginalManifestDependencyRegression
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        Fixture fixture = Build();
        var manifest = Load(fixture.Body);
        Check(manifest.GetDependencies("Data\\Bundles\\Windows\\MAIN\\root.ab")
            .SequenceEqual(new[] { "initial/shared.ab", "main/material.ab" }),
            "Direct dependencies resolve bundle indexes, prefixes and case without duplicates");
        string[] expected = ["initial/shared.ab", "main/material.ab", "main/root.ab", "main/texture.ab"];
        Check(manifest.GetDependencyClosure(["main/root.ab"]).SequenceEqual(expected),
            "Dependency traversal must include shared textures, terminate cycles, and exclude reverse dependents");
        Check(manifest.GetDependencyClosure(["MAIN/ROOT.AB", "main/material.ab", "main/root.ab"]).SequenceEqual(expected),
            "Canonical names and deterministic closure must not depend on root order, duplication or case");
        Check(manifest.GetDependencyClosure([]).Count == 0, "An empty root selection has no dependencies");
        Check(manifest.GetDependencies("main/unknown.ab").Count == 0, "Unknown direct-dependency lookup is empty");
        try { manifest.GetDependencyClosure(["main/unknown.ab"]); }
        catch (InvalidDataException) { goto UnknownRejected; }
        throw new InvalidOperationException("Unknown closure roots must fail rather than export an incomplete selection");
    UnknownRejected:
        Reject(fixture, body => Write(body, fixture.FirstArray, 6), "oversized dependency count");
        Reject(fixture, body => Write(body, fixture.FirstArray + 4, 5), "unknown dependency index");
        Reject(fixture, body => Write(body, fixture.BundleStart + 4 + 16, uint.MaxValue), "invalid dependency-array offset");
        Reject(fixture, body => Write(body, fixture.BundleStart + 4 + 16,
            (uint)(fixture.Body.Length - fixture.StringStart - 6)), "truncated dependency-array count");
        Reject(fixture, body => Write(body, fixture.BundleStart + 4 + 48 + 4, 0), "duplicate bundle names");
        Console.WriteLine("PASS: BundleManifest direct dependencies, transitive closure, reverse-reference exclusion, cycles, and corrupt graphs");
    }

    private static void Write(byte[] body, int at, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(at, 4), value);

    private static OriginalAssetManifest Load(byte[] body)
    {
        using var stream = new MemoryStream();
        using (var compressor = new BrotliStream(stream, CompressionLevel.Fastest, leaveOpen: true)) compressor.Write(body);
        stream.Position = 0;
        return OriginalAssetManifest.Load(stream);
    }

    private static void Reject(Fixture fixture, Action<byte[]> change, string reason)
    {
        byte[] body = (byte[])fixture.Body.Clone();
        change(body);
        try { _ = Load(body); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid manifest dependency graph was accepted: " + reason);
    }

    private sealed record Fixture(byte[] Body, int BundleStart, int StringStart, int FirstArray);

    internal static byte[] FixtureBody() => Build().Body;

    private static Fixture Build()
    {
        string[] names = ["main/root.ab", "main/material.ab", "initial/shared.ab", "main/texture.ab", "main/reverse.ab"];
        int[][] edges = [[1, 2, 1], [3], [3], [1], []];
        using var strings = new MemoryStream();
        using var stringWriter = new BinaryWriter(strings, Encoding.UTF8, leaveOpen: true);
        var nameOffsets = new List<int>();
        foreach (string name in names)
        {
            nameOffsets.Add((int)strings.Position);
            byte[] text = Encoding.Unicode.GetBytes(name);
            stringWriter.Write(text.Length); stringWriter.Write(text);
        }
        int ArrayRecord(params int[] indexes)
        {
            int offset = (int)strings.Position;
            stringWriter.Write(indexes.Length);
            foreach (int index in indexes) stringWriter.Write(index);
            stringWriter.Write((ushort)0);
            return offset;
        }
        int emptyArray = ArrayRecord();
        int reverseArray = ArrayRecord(4);
        int[] directArrays = edges.Select(ArrayRecord).ToArray();
        int pathOffset = (int)strings.Position;
        using (var path = new MemoryStream())
        {
            using (var compressed = new BrotliStream(path, CompressionLevel.Fastest, leaveOpen: true))
                compressed.Write(Encoding.Unicode.GetBytes("assets/character/root.prefab"));
            byte[] bytes = path.ToArray();
            stringWriter.Write(bytes.Length); stringWriter.Write(bytes);
        }
        using var assets = new MemoryStream();
        using var assetWriter = new BinaryWriter(assets, Encoding.UTF8, leaveOpen: true);
        assetWriter.Write(1); assetWriter.Write(12); assetWriter.Write(1);
        assetWriter.Write(123UL); assetWriter.Write(pathOffset); assetWriter.Write(0); assetWriter.Write(0L);
        using var bundles = new MemoryStream();
        using var bundleWriter = new BinaryWriter(bundles, Encoding.UTF8, leaveOpen: true);
        bundleWriter.Write(names.Length);
        for (int index = 0; index < names.Length; index++)
        {
            bundleWriter.Write(index); bundleWriter.Write(nameOffsets[index]);
            bundleWriter.Write(emptyArray); bundleWriter.Write(index == 0 ? reverseArray : emptyArray);
            bundleWriter.Write(directArrays[index]); bundleWriter.Write(new byte[28]);
        }
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        void Header(string text) { writer.Write(text.Length); writer.Write(Encoding.Unicode.GetBytes(text)); }
        int Section(byte[] bytes)
        {
            writer.Write(bytes.Length);
            int at = (int)output.Position;
            writer.Write(bytes);
            return at;
        }
        writer.Write(0xFF11FF11u); Header("version");
        writer.Write(0xF1F2F3F4u); Header("Windows"); Header("test");
        Section(assets.ToArray()); Section([]);
        int bundleStart = Section(bundles.ToArray());
        int stringStart = Section(strings.ToArray());
        writer.Write(0);
        return new(output.ToArray(), bundleStart, stringStart, stringStart + directArrays[0]);
    }
}
