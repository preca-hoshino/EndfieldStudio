namespace AnimeStudio.Endfield;

/// <summary>A logical VFS file and the physical layer containing its chunk.</summary>
public sealed record VfsSource(VfsLoader Loader, BlockType Block, ChunkInfo Chunk, FileInfo File)
{
    public string Identity => $"{Block}/{File.FileName.Replace('\\', '/')}";
}

/// <summary>
/// Resolves complete update indexes whose unchanged chunks remain in the base
/// installation. Index priority and physical chunk location are independent:
/// the newest file offsets, encryption and content identity remain authoritative.
/// </summary>
public static class VfsOverlay
{
    /// <summary>
    /// Returns available sources keyed by Block/virtual_path. Layers are newest
    /// first. An unavailable latest source is omitted; callers must check their
    /// required selection against the result before publishing an export.
    /// Malformed present indexes and duplicate paths within one layer fail.
    /// </summary>
    public static IReadOnlyDictionary<string, VfsSource> SelectSources(
        IReadOnlyList<VfsLoader> layers, IEnumerable<BlockType> blocks)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(blocks);
        if (layers.Count == 0) throw new ArgumentException("At least one VFS layer is required", nameof(layers));
        if (layers.Any(layer => layer is null)) throw new ArgumentException("A VFS layer cannot be null", nameof(layers));
        var indexed = new Dictionary<string, List<VfsSource>>(StringComparer.OrdinalIgnoreCase);
        foreach (BlockType block in blocks.Distinct())
        foreach (VfsLoader layer in layers)
        {
            if (!layer.TryLoadBlockInfo(block, out var info)) continue;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChunkInfo chunk in info.Chunks)
            foreach (FileInfo file in chunk.Files)
            {
                if (file.FileName.EndsWith('/') || file.FileName.EndsWith('\\')) continue;
                if (string.IsNullOrEmpty(file.FileName)) throw new InvalidDataException($"Unnamed VFS entry in {block}");
                var source = new VfsSource(layer, block, chunk, file);
                if (!seen.Add(source.Identity))
                    throw new InvalidDataException($"Duplicate VFS source in {layer.VfsPath}: {source.Identity}");
                if (!indexed.TryGetValue(source.Identity, out var versions)) indexed.Add(source.Identity, versions = new());
                versions.Add(source);
            }
        }

        var chunks = new Dictionary<(VfsLoader Layer, BlockType Block, string Name), long>();
        VfsSource? Locate(VfsSource source)
        {
            if (source.File.Offset < 0 || source.File.Length < 0)
                throw new InvalidDataException($"Invalid VFS file range: {source.Identity}");
            string chunkName = source.Chunk.FileName();
            foreach (VfsLoader layer in layers)
            {
                var key = (layer, source.Block, chunkName);
                if (!chunks.TryGetValue(key, out long length))
                {
                    var physical = new System.IO.FileInfo(Path.Combine(layer.VfsPath, BlockHashes.GetDirName(source.Block), chunkName));
                    length = physical.Exists ? physical.Length : -1;
                    chunks.Add(key, length);
                }
                if (length >= source.File.Length && source.File.Offset <= length - source.File.Length)
                    return source with { Loader = layer };
            }
            return null;
        }

        var resolved = new Dictionary<string, VfsSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in indexed)
        {
            VfsSource newest = pair.Value[0];
            VfsSource? source = Locate(newest);
            if (source is null && newest.File.FileDataMd5 != 0)
            {
                foreach (VfsSource older in pair.Value.Skip(1))
                {
                    // An identical path can refer to a changed asset after an
                    // update. Only an equal content hash and extent can fall back.
                    if (older.File.FileDataMd5 != newest.File.FileDataMd5 || older.File.Length != newest.File.Length) continue;
                    source = Locate(older);
                    if (source is not null) break;
                }
            }
            if (source is not null) resolved.Add(pair.Key, source);
        }
        return resolved;
    }
}
