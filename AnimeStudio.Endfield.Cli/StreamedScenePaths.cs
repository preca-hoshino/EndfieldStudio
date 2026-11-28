using System.Buffers.Binary;
using System.Text;

namespace AnimeStudio.Endfield.Cli;

internal static class StreamedScenePaths
{
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    public static Dictionary<ulong, string> Resolve(Stream catalog, HashSet<ulong> keys)
    {
        using var reader = new BinaryReader(catalog, Encoding.UTF8, leaveOpen: true);
        if (catalog.Length < 16) throw new InvalidDataException("Truncated StringPathHash header");
        catalog.Position = 0;
        uint stringBase = reader.ReadUInt32();
        uint count = reader.ReadUInt32();
        if (stringBase > catalog.Length)
            throw new InvalidDataException($"Invalid StringPathHash table size: {stringBase} in a {catalog.Length}-byte catalog");
        // Newer builds put an 8-byte lookup bucket per record before the 16-byte hash records.
        if (stringBase == 8 + 24L * count)
            catalog.Position = 8 + 8L * count;
        else if (stringBase >= 16 && (stringBase & 15) == 0)
            catalog.Position = 16;
        else
            throw new InvalidDataException($"Unsupported StringPathHash layout: string offset {stringBase}, header count {count}");
        var offsets = new List<(ulong Key, long Offset)>();
        byte[] buffer = new byte[64 * 1024];
        while (catalog.Position < stringBase)
        {
            int size = (int)Math.Min(buffer.Length, stringBase - catalog.Position);
            catalog.ReadExactly(buffer.AsSpan(0, size));
            for (int at = 0; at < size; at += 16)
            {
                ulong key = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(at));
                if (key != 0 && keys.Contains(key))
                    offsets.Add((key, stringBase + (long)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(at + 8))));
            }
        }
        var result = new Dictionary<ulong, string>();
        foreach (var (key, offset) in offsets.OrderBy(row => row.Offset))
        {
            if (offset > catalog.Length - 4) throw new InvalidDataException("Invalid StringPathHash string offset");
            catalog.Position = offset;
            uint size = reader.ReadUInt32();
            if (size == 0 || (size & 1) != 0 || size > 64 * 1024 || size > catalog.Length - catalog.Position)
                throw new InvalidDataException("Invalid StringPathHash string size");
            string path = Utf16.GetString(reader.ReadBytes((int)size)).TrimEnd('\0').Replace('\\', '/');
            if (!result.TryAdd(key, path) && !string.Equals(result[key], path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Ambiguous scene asset path for {key:x16}");
        }
        return result;
    }
}
