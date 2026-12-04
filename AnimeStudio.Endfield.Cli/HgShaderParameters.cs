using System.Buffers.Binary;
using System.Text;

namespace AnimeStudio.Endfield.Cli;

// Conservative parser based on endfield-animestudio's EndfieldShaderParameterRecord
// implementation, MIT, commit c461126; see LICENSE. Layout is inferred, not a
// published format. Only an exact, unique parse is reported as recognized.
internal static class HgShaderParameters
{
    internal sealed record Field(string Name, int Kind, int Rows, int Columns, int ArraySize, int Unknown, int ByteOffset);
    internal sealed record Buffer(string Name, int Size, IReadOnlyList<Field> Fields);
    internal sealed record Binding(string Name, int Index, int Type, uint PackedBinding, uint PackedInfo);
    internal sealed record DescriptorSet(string Name, int Id, int MaxBinding, IReadOnlyList<Binding> Bindings);
    // The semantics of these words are not yet proven; retain them verbatim.
    internal sealed record Resource(string Name, int Kind, uint[] Words);
    internal sealed record Parsed(int DescriptorOffset, int? ResourceOffset, IReadOnlyList<DescriptorSet> Sets,
        IReadOnlyList<Buffer> Buffers, IReadOnlyList<Resource> Resources);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Parsed? TryParse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 28 || bytes.Length > 4 * 1024 * 1024 || ReadWord(bytes, 0) != HgShaderRecord.EndfieldVersion) return null;
        Parsed? unique = null;
        for (int offset = 24; offset <= bytes.Length - 4; offset += 4)
        {
            int position = offset;
            if (!ReadInt(bytes, ref position, out int count) || count is <= 0 or > 32 ||
                !LooksLikeName(bytes, position) || !ReadSets(bytes, ref position, count, out var sets) || position != bytes.Length || sets.Sum(set => set.Bindings.Count) == 0)
                continue;
            if (unique is not null) return null; // ambiguous signatures must not be guessed
            unique = new(offset, null, sets, [], []);
        }
        if (unique is null) return null;
        List<Buffer>? buffers = null;
        List<Resource>? resources = null;
        int? resourceOffset = null;
        for (int boundary = 28; boundary <= unique.DescriptorOffset - 4; boundary += 4)
        {
            if (!ReadResources(bytes, boundary, unique.DescriptorOffset, out var candidateResources) || !ReadBuffers(bytes, boundary, out var candidate)) continue;
            if (buffers is not null) return unique; // descriptor metadata is still unambiguous
            buffers = candidate; resources = candidateResources; resourceOffset = boundary;
        }
        return unique with { Buffers = buffers ?? [], Resources = resources ?? [], ResourceOffset = resourceOffset };
    }

    private static bool ReadSets(ReadOnlySpan<byte> bytes, ref int p, int count, out List<DescriptorSet> sets)
    {
        sets = [];
        var ids = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            if (!ReadString(bytes, ref p, out string name) || !ReadInt(bytes, ref p, out int id) ||
                !ReadInt(bytes, ref p, out int n) || !ReadInt(bytes, ref p, out int max) ||
                id is < 0 or > 255 || !ids.Add(id) || n is < 0 or > 4096 || max is < -1 or > 65535) return false;
            var bindings = new List<Binding>(); var indices = new HashSet<int>();
            for (int j = 0; j < n; j++)
            {
                if (!ReadString(bytes, ref p, out string binding) || !ReadInt(bytes, ref p, out int index) ||
                    !ReadInt(bytes, ref p, out int type) || !ReadInt(bytes, ref p, out int packed) || !ReadInt(bytes, ref p, out int info) ||
                    index is < 0 or > 65535 || !indices.Add(index) || type is < 0 or > 9) return false;
                bindings.Add(new(binding, index, type, unchecked((uint)packed), unchecked((uint)info)));
            }
            if ((bindings.Count == 0 ? -1 : bindings.Max(x => x.Index)) != max) return false;
            sets.Add(new(name, id, max, bindings));
        }
        return true;
    }

    private static bool ReadBuffers(ReadOnlySpan<byte> bytes, int end, out List<Buffer> buffers)
    {
        buffers = []; int p = 24; var names = new HashSet<string>(StringComparer.Ordinal);
        while (p < end)
        {
            if (buffers.Count >= 256 || !ReadString(bytes, ref p, out string name) || !names.Add(name) ||
                !ReadInt(bytes, ref p, out int size) || !ReadInt(bytes, ref p, out int count) ||
                size is <= 0 or > 16777216 || count is < 0 or > 4096) return false;
            var fields = new List<Field>(); var fieldNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if (!ReadString(bytes, ref p, out string field) || !fieldNames.Add(field) ||
                    !ReadInt(bytes, ref p, out int kind) || !ReadInt(bytes, ref p, out int rows) ||
                    !ReadInt(bytes, ref p, out int cols) || !ReadInt(bytes, ref p, out int array) ||
                    !ReadInt(bytes, ref p, out int unknown) || !ReadInt(bytes, ref p, out int byteOffset) ||
                    kind is < 0 or > 16 || rows is <= 0 or > 16 || cols is <= 0 or > 16 ||
                    array is < 0 or > 65535 || byteOffset < 0 || byteOffset >= size) return false;
                fields.Add(new(field, kind, rows, cols, array, unknown, byteOffset));
            }
            if (!ReadInt(bytes, ref p, out int structs) || structs != 0 || p > end) return false;
            buffers.Add(new(name, size, fields));
        }
        return p == end && buffers.Count > 0;
    }

    private static bool ReadResources(ReadOnlySpan<byte> bytes, int start, int end, out List<Resource> resources)
    {
        resources = [];
        int p = start;
        if (!ReadInt(bytes, ref p, out int count) || count is < 0 or > 4096) return false;
        for (int i = 0; i < count; i++)
        {
            if (p + 4 > end || (ReadWord(bytes, p) != 0 && !LooksLikeName(bytes, p)) ||
                !ReadString(bytes, ref p, out string name, true) || !ReadInt(bytes, ref p, out int kind) ||
                (name.Length == 0 && kind != 4)) return false;
            int words = kind switch { 0 => 3, 1 or 2 or 4 => 2, _ => -1 };
            if (words < 0) return false;
            uint[] values = new uint[words];
            for (int j = 0; j < words; j++)
            {
                if (!ReadInt(bytes, ref p, out int value)) return false;
                values[j] = unchecked((uint)value);
            }
            resources.Add(new(name, kind, values));
        }
        return p == end;
    }

    private static bool LooksLikeName(ReadOnlySpan<byte> bytes, int p)
    {
        if (p < 0 || p > bytes.Length - 4) return false;
        int n = ReadWord(bytes, p);
        if (n <= 0 || n > 1024 || n > bytes.Length - p - 4) return false;
        byte first = bytes[p + 4];
        return first >= 0x80 || first == (byte)'_' || first is >= (byte)'A' and <= (byte)'Z' || first is >= (byte)'a' and <= (byte)'z';
    }

    private static bool ReadString(ReadOnlySpan<byte> bytes, ref int p, out string value, bool allowEmpty = false)
    {
        value = "";
        if (!ReadInt(bytes, ref p, out int n) || n < 0 || n > 1024 || n > bytes.Length - p) return false;
        try { value = Utf8.GetString(bytes.Slice(p, n)); } catch (DecoderFallbackException) { return false; }
        if ((!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Any(char.IsControl)) return false;
        p = (p + n + 3) & ~3;
        return p <= bytes.Length;
    }
    private static int ReadWord(ReadOnlySpan<byte> bytes, int p) => BinaryPrimitives.ReadInt32LittleEndian(bytes[p..]);
    private static bool ReadInt(ReadOnlySpan<byte> bytes, ref int p, out int value)
    {
        value = 0;
        if (p < 0 || p > bytes.Length - 4) return false;
        value = ReadWord(bytes, p); p += 4; return true;
    }
}
