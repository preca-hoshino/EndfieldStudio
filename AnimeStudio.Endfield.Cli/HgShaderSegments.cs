using AS = AnimeStudio;
using ZstdSharp;

namespace AnimeStudio.Endfield.Cli;

// HGSCLRU v1 segment layout informed by endfield-animestudio commit
// 167dcc2f56aa50c3ec9f408fa841bffe37ff40dc (MIT). See LICENSE.
// This layer only exposes decoded records; it does not claim source recovery.
internal static class HgShaderSegments
{
    internal delegate void RecordVisitor(int platform, int index, AS.HgShaderRange range, ReadOnlySpan<byte> data);
    private const long MaxSegmentBytes = 64L * 1024 * 1024;

    internal static void Read(AS.SubShaderBlob blob, Stream source, long memoryBudget, RecordVisitor visitor,
        Func<int, int, bool>? select = null)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(visitor);
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("Shader resource must be readable and seekable", nameof(source));
        var info = blob.m_HgStreamData ?? throw new InvalidDataException("Missing HGSCLRU resource reference");
        var platforms = blob.m_HgPlatforms ?? throw new InvalidDataException("Missing HGSCLRU range tables");
        if (blob.m_Offsets is null || blob.m_CompressedLengths is null || blob.m_DecompressedLengths is null ||
            platforms.Length != blob.m_Offsets.Length || platforms.Length != blob.m_CompressedLengths.Length || platforms.Length != blob.m_DecompressedLengths.Length)
            throw new InvalidDataException("HGSCLRU platform table dimensions differ");
        if (info.offset < 0 || info.offset > source.Length || info.size > source.Length - info.offset)
            throw new InvalidDataException("HGSCLRU resource extent exceeds stream");
        if (memoryBudget <= 0) throw new ArgumentOutOfRangeException(nameof(memoryBudget));

        long previous = source.Position;
        try
        {
            using var decoder = new Decompressor();
            for (int platformIndex = 0; platformIndex < platforms.Length; platformIndex++)
            {
                var offsets = blob.m_Offsets[platformIndex];
                var compressed = blob.m_CompressedLengths[platformIndex];
                var decoded = blob.m_DecompressedLengths[platformIndex];
                var ranges = platforms[platformIndex]?.ranges;
                if (offsets is null || compressed is null || decoded is null || ranges is null || offsets.Length != compressed.Length || offsets.Length != decoded.Length)
                    throw new InvalidDataException("HGSCLRU segment table dimensions differ");
                var perSegment = new List<int>[offsets.Length];
                for (int i = 0; i < ranges.Length; i++)
                {
                    var range = ranges[i] ?? throw new InvalidDataException("Null HGSCLRU range");
                    if (range.segment >= decoded.Length || (long)range.offset + range.length > decoded[range.segment])
                        throw new InvalidDataException("HGSCLRU record exceeds segment");
                    if (select is null || select(platformIndex, i))
                        (perSegment[range.segment] ??= []).Add(i);
                }
                for (int segment = 0; segment < offsets.Length; segment++)
                {
                    long compressedSize = compressed[segment], decodedSize = decoded[segment];
                    if ((long)offsets[segment] + compressedSize > info.size)
                        throw new InvalidDataException("HGSCLRU compressed segment exceeds resource");
                    if (perSegment[segment] is null && select is not null) continue;
                    if (compressedSize == 0 && decodedSize == 0 && perSegment[segment] is null) continue;
                    if (compressedSize <= 0 || decodedSize <= 0 || compressedSize > MaxSegmentBytes || decodedSize > MaxSegmentBytes ||
                        compressedSize + decodedSize > memoryBudget)
                        throw new InvalidDataException("HGSCLRU segment exceeds decode budget or has invalid size");
                    byte[] input = new byte[(int)compressedSize];
                    byte[] output = new byte[(int)decodedSize];
                    source.Position = checked(info.offset + offsets[segment]);
                    source.ReadExactly(input);
                    if (input.Length < 4 || input[0] != 0x28 || input[1] != 0xb5 || input[2] != 0x2f || input[3] != 0xfd)
                        throw new NotSupportedException("Unsupported HGSCLRU segment compression (expected Zstandard)");
                    int written = decoder.Unwrap(input, output);
                    if (written != output.Length) throw new InvalidDataException("HGSCLRU decompressed length mismatch");
                    if (perSegment[segment] is not { } indices) continue;
                    foreach (int index in indices)
                    {
                        var range = ranges[index];
                        visitor(platformIndex, index, range, output.AsSpan(checked((int)range.offset), checked((int)range.length)));
                    }
                }
            }
        }
        finally { source.Position = previous; }
    }
}
