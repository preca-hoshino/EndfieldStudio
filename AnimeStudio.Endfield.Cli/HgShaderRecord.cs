using System.Buffers.Binary;
using System.Text;

namespace AnimeStudio.Endfield.Cli;

// Record header and payload table informed by MIT-licensed endfield-animestudio
// commit 167dcc2f56aa50c3ec9f408fa841bffe37ff40dc. These are compiled programs,
// not recovered source; unknown record kinds are retained as opaque.
internal static class HgShaderRecord
{
    internal const int EndfieldVersion = 0x0c11ffe2;
    internal const int D3D11 = 33, SpirV = 25;
    internal sealed record Snippet(int Offset, int Length, string Encoding, string? Stage);
    internal sealed record Parsed(int Version, int Kind, string[] Keywords, int PayloadOffset, int PayloadLength, IReadOnlyList<Snippet> Snippets);

    internal static Parsed Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24) throw new InvalidDataException("Shader record header truncated");
        int version = BinaryPrimitives.ReadInt32LittleEndian(data);
        int kind = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (version != EndfieldVersion) throw new NotSupportedException($"Unknown shader record version 0x{version:X8}");
        if (kind is not (D3D11 or SpirV)) return new(version, kind, [], 0, data.Length, []);
        int position = 24;
        int count = ReadInt(data, ref position);
        if (count < 0 || count > 1024) throw new InvalidDataException("Invalid shader keyword count");
        string[] keywords = new string[count];
        var utf8 = new UTF8Encoding(false, true);
        for (int i = 0; i < count; i++)
        {
            int length = ReadInt(data, ref position);
            if (length < 0 || length > data.Length - position) throw new InvalidDataException("Shader keyword exceeds record");
            try { keywords[i] = utf8.GetString(data.Slice(position, length)); }
            catch (DecoderFallbackException exception) { throw new InvalidDataException("Shader keyword is not valid UTF-8", exception); }
            position = checked(position + length);
            position = checked((position + 3) & ~3);
            if (position > data.Length) throw new InvalidDataException("Shader keyword alignment exceeds record");
        }
        int payloadLength = ReadInt(data, ref position);
        if (payloadLength < 0 || payloadLength > data.Length - position) throw new InvalidDataException("Shader payload exceeds record");
        var payload = data.Slice(position, payloadLength);
        var snippets = ParseSnippets(payload, kind);
        return new(version, kind, keywords, position, payloadLength, snippets);
    }

    private static IReadOnlyList<Snippet> ParseSnippets(ReadOnlySpan<byte> payload, int kind)
    {
        if (payload.Length < 4) throw new InvalidDataException("Shader payload header truncated");
        var output = new List<Snippet>();
        int endOfTable = payload.Length;
        for (int cursor = 4; cursor <= payload.Length - 8 && cursor < endOfTable; cursor += 8)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(payload[cursor..]);
            int length = BinaryPrimitives.ReadInt32LittleEndian(payload[(cursor + 4)..]);
            if (offset == 0 && length == 0) break;
            if (offset < cursor + 8 || length <= 0 || offset > payload.Length || length > payload.Length - offset)
                throw new InvalidDataException("Invalid shader payload entry bounds");
            endOfTable = Math.Min(endOfTable, offset);
            if (cursor + 8 > endOfTable) throw new InvalidDataException("Shader payload entries overlap data");
            var bytes = payload.Slice(offset, length);
            if (kind == D3D11)
            {
                string? stage = ReadDxbcStage(bytes);
                output.Add(new(offset, length, "DXBC", stage));
            }
            else
            {
                if (bytes.Length < 4 || !bytes[..4].SequenceEqual("LOMS"u8)) throw new NotSupportedException("Unknown SPIR-V payload encoding");
                output.Add(new(offset, length, "SMOL-V", null));
            }
        }
        if (output.Count == 0) throw new InvalidDataException("Shader payload contains no program snippets");
        return output;
    }

    private static string? ReadDxbcStage(ReadOnlySpan<byte> bytes)
    {
        var program = ReadDxbcCode(bytes);
        if (program.IsEmpty) return null;
        return (BinaryPrimitives.ReadUInt32LittleEndian(program) >> 16) switch
        {
            0 => "fragment", 1 => "vertex", 2 => "geometry", 3 => "hull", 4 => "domain", 5 => "compute", _ => null,
        };
    }

    internal static ReadOnlySpan<byte> ReadDxbcCode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 32 || !bytes[..4].SequenceEqual("DXBC"u8)) throw new InvalidDataException("Invalid DXBC header");
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]) != bytes.Length) throw new InvalidDataException("Invalid DXBC container size");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]);
        if (count > (bytes.Length - 32) / 4) throw new InvalidDataException("Invalid DXBC chunk count");
        int tableEnd = 32 + checked((int)count * 4);
        for (int i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(32 + i * 4)..]);
            if (offset < tableEnd || offset > bytes.Length - 8) throw new InvalidDataException("Invalid DXBC chunk offset");
            var chunk = bytes[(int)offset..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (size > chunk.Length - 8) throw new InvalidDataException("Invalid DXBC chunk size");
            if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
            {
                if (size < 4) throw new InvalidDataException("Truncated DXBC program token");
                return chunk.Slice(8, (int)size);
            }
        }
        return default;
    }

    private static int ReadInt(ReadOnlySpan<byte> data, ref int position)
    {
        if (position < 0 || position > data.Length - 4) throw new InvalidDataException("Shader record truncated");
        int value = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
        position += 4;
        return value;
    }
}
