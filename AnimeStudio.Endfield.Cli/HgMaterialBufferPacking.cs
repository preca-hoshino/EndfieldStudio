using System.Buffers.Binary;

namespace AnimeStudio.Endfield.Cli;

// Diagnostic packer for the inferred kind-0 scalar/vector layout. Unknown
// fields are reported rather than silently presented as recovered values.
internal static class HgMaterialBufferPacking
{
    internal sealed record FieldResult(string Name, int ByteOffset, string Status);
    internal sealed record ByteRange(int ByteOffset, int ByteLength);
    internal sealed record Result(byte[] Bytes, IReadOnlyList<FieldResult> Fields, IReadOnlyList<ByteRange> UnmappedZeroFill)
    {
        // Both lists are sorted by byte offset. Walk the ranges once.
        internal int[] FindUnmappedReads(IEnumerable<int> offsets)
        {
            var result = new List<int>();
            int i = 0;
            foreach (int offset in offsets)
            {
                while (i < UnmappedZeroFill.Count && offset >= UnmappedZeroFill[i].ByteOffset + UnmappedZeroFill[i].ByteLength) i++;
                if (i == UnmappedZeroFill.Count) break;
                if (offset >= UnmappedZeroFill[i].ByteOffset) result.Add(offset);
            }
            return result.ToArray();
        }
    }
    internal sealed record Input(HgProbeConstantBuffers.Slot Slot, Result Data, string LayoutStatus);

    internal static Input[] Prepare(HgShaderProgram.Program program, HgShaderProgram.BindingEvidence? evidence,
        HgMaterialProbeInput material, IReadOnlyList<HgShaderCommonBuffers.Scope> commonScopes)
    {
        if (evidence is null || evidence.Layouts.SingleOrDefault(b => b.Name == "UnityPerMaterial") is not { Fields.Count: > 0 } layout)
            return [];
        // The serialized program group can contain both actual DXBC stages.
        // Only supplement from a single referenced common material layout.
        var common = commonScopes.SelectMany(s => s.Buffers).Where(b => b.Name == layout.Name).Take(2).ToArray();
        var (effective, status) = common.Length == 1 ? Supplement(layout, common[0]) :
            (layout, common.Length == 0 ? "streamed_only" : "ambiguous_common_layout");
        var output = new List<Input>();
        foreach (var slot in HgProbeConstantBuffers.Describe(program))
        {
            var stage = evidence.Stages.SingleOrDefault(s => s.Stage == slot.Stage);
            var binding = stage?.Matches.SingleOrDefault(m => m.Kind == "b" && m.Register == slot.Register);
            if (binding?.Candidates is not [{ Name: "UnityPerMaterial" }]) continue;
            output.Add(new(slot, Pack(effective, checked((int)slot.Rows), material.BufferValues), status));
        }
        return output.ToArray();
    }

    internal static (HgShaderParameters.Buffer Layout, string Status) Supplement(
        HgShaderParameters.Buffer streamed, HgShaderCommonBuffers.Buffer common)
    {
        if (!common.IsPartial || common.Name != streamed.Name || common.Size <= 0 ||
            common.Size > streamed.Size || streamed.Size > 65536 || common.MatrixCount != 0 ||
            common.StructCount != 0 || common.Vectors.Length == 0)
            return (streamed, "unsupported_common_layout");

        var names = new HashSet<string>(StringComparer.Ordinal);
        var occupied = new bool[streamed.Size / 4];
        var fields = new List<HgShaderParameters.Field>();
        foreach (var field in streamed.Fields)
        {
            if (!IsSupported(field, streamed.Size) || !Claim(field)) return (streamed, "unsupported_streamed_layout");
        }
        foreach (var vector in common.Vectors)
        {
            if (string.IsNullOrWhiteSpace(vector.Name)) return (streamed, "unresolved_common_name");
            var field = new HgShaderParameters.Field(vector.Name, vector.Type, 1, vector.Dimension, vector.ArraySize, 0, vector.Index);
            if (!IsSupported(field, common.Size)) return (streamed, "unsupported_common_layout");
            if (!Claim(field)) return (streamed, "conflicting_common_layout");
        }
        return (streamed with { Fields = fields }, "inferred_streamed_plus_serialized_common");

        bool Claim(HgShaderParameters.Field field)
        {
            if (!names.Add(field.Name)) return false;
            int start = field.ByteOffset / 4;
            for (int i = start; i < start + field.Columns; i++)
            {
                if (occupied[i]) return false;
                occupied[i] = true;
            }
            fields.Add(field);
            return true;
        }
    }

    private static bool IsSupported(HgShaderParameters.Field field, int size) =>
        field.Kind == 0 && field.Rows == 1 && field.Columns is >= 1 and <= 4 &&
        field.ArraySize == 0 && field.Unknown == 0 && field.ByteOffset >= 0 && field.ByteOffset % 4 == 0 &&
        field.ByteOffset <= size - 4 * field.Columns && field.ByteOffset % 16 + 4 * field.Columns <= 16;

    internal static Result Pack(HgShaderParameters.Buffer layout, int rows,
        IReadOnlyDictionary<string, float[]> values)
    {
        if (rows is < 1 or > 4096 || layout.Size is < 1 or > 65536 || rows * 16 > layout.Size)
            throw new InvalidDataException("Invalid material buffer extent for the selected stage");

        var bytes = new byte[rows * 16];
        var occupied = new bool[layout.Size];
        var fields = new List<FieldResult>();
        foreach (var field in layout.Fields)
        {
            int offset = field.ByteOffset;
            if (!IsSupported(field, layout.Size))
                throw new InvalidDataException($"Unsupported material buffer field layout: {field.Name}");
            int width = field.Columns * 4;
            for (int i = offset; i < offset + width; i++)
            {
                if (occupied[i]) throw new InvalidDataException($"Overlapping material buffer field: {field.Name}");
                occupied[i] = true;
            }
            if (offset >= bytes.Length)
            {
                fields.Add(new(field.Name, offset, "outside_stage_extent"));
                continue;
            }
            if (!values.TryGetValue(field.Name, out var components))
            {
                fields.Add(new(field.Name, offset, "unresolved_zero_fill"));
                continue;
            }
            if (components.Length != field.Columns || components.Any(n => !float.IsFinite(n)))
                throw new InvalidDataException($"Invalid material buffer field value: {field.Name}");
            for (int c = 0; c < components.Length; c++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + c * 4), components[c]);
            fields.Add(new(field.Name, offset, "supplied"));
        }
        var unmapped = new List<ByteRange>();
        for (int i = 0; i < bytes.Length;)
        {
            if (occupied[i]) { i++; continue; }
            int start = i;
            while (i < bytes.Length && !occupied[i]) i++;
            unmapped.Add(new(start, i - start));
        }
        return new(bytes, fields, unmapped);
    }
}
