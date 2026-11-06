using System.IO.Hashing;
using System.Text;
using AnimeStudio.Endfield;
using VfsFileInfo = AnimeStudio.Endfield.FileInfo;

internal static class VfsOverlayRegression
{
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "endfield-overlay-regression-" + Guid.NewGuid().ToString("N"));
        string primary = Path.Combine(root, "update"), baseline = Path.Combine(root, "base");
        var layers = new[] { new VfsLoader(primary, Keys.ChaCha20Key), new VfsLoader(baseline, Keys.ChaCha20Key) };
        const string path = "Data/Bundles/Windows/main/hero.ab", identity = "Bundle/" + path;
        var updated = Entry(path, offset: 3, length: 2, hash: 100);
        var older = Entry(path, offset: 1, length: 2, hash: 99);
        try
        {
            Index(primary, Chunk(42, updated));
            Index(baseline, Chunk(11, older));
            // Only the base installation has the exact chunk referenced by the
            // update index, and its base index deliberately describes stale data.
            string shared = PhysicalChunk(baseline, 42, [0, 0, 0, 21, 22]);
            var sources = VfsOverlay.SelectSources(layers, [BlockType.Bundle, BlockType.InitialBundle]);
            VfsSource source = sources[identity];
            Check(ReferenceEquals(source.Loader, layers[1]) && source.Chunk.Md5Name == 42 && source.File.Offset == 3,
                "A base physical chunk must keep the update index offsets rather than stale base metadata");
            Check(Read(source).SequenceEqual(new byte[] { 21, 22 }), "Cross-layer chunk lookup must read exact latest bytes");
            Check(sources.ContainsKey(identity.ToUpperInvariant()), "Overlay source identities normalize case");

            string local = PhysicalChunk(primary, 42, [0, 0, 0, 31, 32]);
            source = VfsOverlay.SelectSources(layers, [BlockType.Bundle])[identity];
            Check(ReferenceEquals(source.Loader, layers[0]) && Read(source).SequenceEqual(new byte[] { 31, 32 }),
                "The first physical layer must win when the same exact chunk exists in both layers");
            System.IO.File.WriteAllBytes(local, new byte[4]);
            source = VfsOverlay.SelectSources(layers, [BlockType.Bundle])[identity];
            Check(ReferenceEquals(source.Loader, layers[1]) && Read(source).SequenceEqual(new byte[] { 21, 22 }),
                "A truncated local chunk must not override a base chunk containing the complete latest file range");
            System.IO.File.Delete(local);
            System.IO.File.Delete(shared);
            PhysicalChunk(baseline, 11, [0, 41, 42]);
            Check(!VfsOverlay.SelectSources(layers, [BlockType.Bundle]).ContainsKey(identity),
                "A same-name stale base file with a different content hash must never replace unavailable latest bytes");

            Index(primary, Chunk(42, Entry(path, offset: 3, length: 2, hash: 0)));
            Index(baseline, Chunk(11, Entry(path, offset: 1, length: 2, hash: 0)));
            Check(!VfsOverlay.SelectSources(layers, [BlockType.Bundle]).ContainsKey(identity),
                "Two absent zero hashes do not prove that a same-name older file has the latest content");
            Index(primary, Chunk(42, updated));

            Index(baseline, Chunk(11, Entry(path, offset: 1, length: 1, hash: 100)));
            Check(!VfsOverlay.SelectSources(layers, [BlockType.Bundle]).ContainsKey(identity),
                "Matching content hash without matching file length cannot authorize fallback");
            Index(baseline, Chunk(11, Entry(path, offset: 1, length: 2, hash: 100)));
            source = VfsOverlay.SelectSources(layers, [BlockType.Bundle])[identity];
            Check(source.Chunk.Md5Name == 11 && source.File.Offset == 1 && Read(source).SequenceEqual(new byte[] { 41, 42 }),
                "Identical content repacked into an older available chunk may use that chunk's own offsets");

            Index(primary, Chunk(42, updated), Chunk(43, updated));
            Reject(() => VfsOverlay.SelectSources(layers, [BlockType.Bundle]), "Duplicate paths in one layer must fail");
            string indexPath = Path.Combine(layers[0].VfsPath, BlockHashes.GetDirName(BlockType.Bundle), BlockHashes.GetDirName(BlockType.Bundle) + ".blc");
            System.IO.File.WriteAllBytes(indexPath, new byte[13]);
            Reject(() => VfsOverlay.SelectSources(layers, [BlockType.Bundle]), "Malformed update indexes cannot fall back to stale base indexes");
            Console.WriteLine("PASS: VFS overlay update priority, exact base chunk lookup, authoritative offsets, hash/length fallback, and missing/corrupt sources");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }

    private static byte[] Read(VfsSource source) => source.Loader.ExtractFileToBytes(source.Block, source.Chunk, source.File);

    private static VfsFileInfo Entry(string path, long offset, long length, UInt128 hash) => new()
    { FileName = path, Offset = offset, Length = length, FileDataMd5 = hash, BlockType = BlockType.Bundle };

    private static ChunkInfo Chunk(UInt128 id, params VfsFileInfo[] files) => new()
    { Md5Name = id, ContentMd5 = id, Length = files.Max(file => file.Offset + file.Length), BlockType = BlockType.Bundle, Files = files.ToList() };

    private static string PhysicalChunk(string layer, UInt128 id, byte[] bytes)
        => WritePhysicalChunk(layer, BlockType.Bundle, id, bytes);

    internal static string WritePhysicalChunk(string layer, BlockType block, UInt128 id, byte[] bytes)
    {
        string folder = Path.Combine(layer, "VFS", BlockHashes.GetDirName(block));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, new ChunkInfo { Md5Name = id }.FileName());
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Index(string layer, params ChunkInfo[] chunks)
        => WriteIndex(layer, BlockType.Bundle, chunks);

    internal static void WriteIndex(string layer, BlockType block, params ChunkInfo[] chunks)
    {
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true);
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((ushort)bytes.Length); writer.Write(bytes); }
        void U128(UInt128 value) { writer.Write((ulong)value); writer.Write((ulong)(value >> 64)); }
        writer.Write(4); writer.Write(1); Text(block.ToString()); writer.Write(0L);
        writer.Write(chunks.Sum(chunk => chunk.Files.Count)); writer.Write(chunks.Sum(chunk => chunk.Length));
        writer.Write((byte)block); writer.Write(chunks.Length);
        foreach (ChunkInfo chunk in chunks)
        {
            U128(chunk.Md5Name); U128(chunk.ContentMd5); writer.Write(chunk.Length); writer.Write((byte)block);
            writer.Write(0); writer.Write(chunk.Files.Count);
            foreach (VfsFileInfo file in chunk.Files)
            {
                Text(file.FileName); writer.Write(0L); U128(chunk.Md5Name); U128(file.FileDataMd5);
                writer.Write(file.Offset); writer.Write(file.Length); writer.Write((byte)block);
                writer.Write(false); writer.Write(0);
            }
        }
        writer.Write(Crc32.HashToUInt32(payload.ToArray()));
        byte[] encrypted = payload.ToArray();
        byte[] nonce = new byte[12];
        new ChaCha20(Keys.ChaCha20Key, nonce, 1).ApplyKeystream(encrypted);
        string folder = Path.Combine(layer, "VFS", BlockHashes.GetDirName(block));
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes(Path.Combine(folder, BlockHashes.GetDirName(block) + ".blc"), nonce.Concat(encrypted).ToArray());
    }
}
