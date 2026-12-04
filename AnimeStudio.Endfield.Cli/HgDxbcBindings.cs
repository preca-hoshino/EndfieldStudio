using System.Buffers.Binary;

namespace AnimeStudio.Endfield.Cli;

// Partial SM5.0 declaration inventory. Register numbers are local to a stage;
// neither names nor Unity sampler filter/address modes are encoded here.
internal static class HgDxbcBindings
{
    internal sealed record Binding(string Kind, int Register, uint? ConstantBufferRows = null, uint? DeclarationControl = null,
        string? ResourceForm = null, uint? StructureStrideBytes = null);
    internal sealed record ComparisonSample(int WordOffset, string Operation, int? TextureSlot, int? SamplerSlot);
    internal sealed record Inventory(string Status, IReadOnlyList<Binding> Bindings,
        IReadOnlyList<ComparisonSample>? ComparisonSamples = null);

    internal static Inventory Read(ReadOnlySpan<byte> container)
    {
        var code = HgShaderRecord.ReadDxbcCode(container);
        if (code.Length < 8 || (Word(code, 0) & 0xffff) != 0x50)
            return new("unsupported_program", []);
        int words = code.Length / 4;
        if (code.Length % 4 != 0 || Word(code, 1) != words)
            return new("invalid_program_length", []);

        var bindings = new List<Binding>();
        var comparisonSamples = new List<ComparisonSample>();
        var seen = new HashSet<(string Kind, int Register)>();
        for (int i = 2; i < words;)
        {
            uint token = Word(code, i);
            uint opcode = token & 0x7ff;
            // CUSTOMDATA stores its full block length in the following word.
            uint length = opcode == 53 ? (i + 1 < words ? Word(code, i + 1) : 0u) : (token >> 24) & 0x7f;
            if (length < (opcode == 53 ? 2 : 1) || length > words - i)
                return new("invalid_instruction_length", []);

            if (opcode is 88 or 89 or 90 or 161 or 162)
            {
                // SM5.0 declaration layouts in Microsoft's d3d12TokenizedProgramFormat.hpp.
                bool cb = opcode == 89;
                string kind = cb ? "b" : opcode == 90 ? "s" : "t";
                uint operandType = cb ? 8u : opcode == 90 ? 6u : 7u;
                if (length != (opcode is 90 or 161 ? 3 : 4) || (token & 0x80000000) != 0)
                    return new("unsupported_declaration", []);
                uint operand = Word(code, i + 1);
                // Only immediate 32-bit indices, no extended operand.
                if ((operand >> 12) != ((cb ? 2u : 1u) << 8 | operandType))
                    return new("unsupported_declaration_operand", []);
                uint register = Word(code, i + 2);
                if (register > int.MaxValue || !seen.Add((kind, (int)register)))
                    return new("invalid_declaration_register", []);
                string? resourceForm = opcode switch { 88 => "typed", 161 => "raw", 162 => "structured", _ => null };
                uint? stride = opcode == 162 ? Word(code, i + 3) : null;
                if (stride is 0 || (stride.HasValue && stride.Value % 4 != 0))
                    return new("invalid_structure_stride", []);
                bindings.Add(new(kind, (int)register, cb ? Word(code, i + 3) : null, (token >> 11) & 0x1fff,
                    resourceForm, stride));
            }
            if (opcode is 70 or 71) // sample_c / sample_c_lz
            {
                var instruction = code.Slice(i * 4, (int)length * 4);
                var (texture, sampler) = ReadComparisonSlots(instruction);
                comparisonSamples.Add(new(i, opcode == 71 ? "sample_c_lz" : "sample_c", texture, sampler));
            }
            i += (int)length;
        }
        return new("partial_sm50", bindings, comparisonSamples);
    }

    private static (int? Texture, int? Sampler) ReadComparisonSlots(ReadOnlySpan<byte> instruction)
    {
        int count = instruction.Length / 4;
        int operand = 1;
        uint prefix = Word(instruction, 0);
        while ((prefix & 0x80000000) != 0)
        {
            if (operand >= count) return (null, null);
            prefix = Word(instruction, operand++);
        }

        // Only the observed five-operand form with direct 32-bit indices and
        // no operand extensions. Preserve other forms as unresolved evidence.
        if (count - operand != 10 ||
            !IsDirect(Word(instruction, operand), 0) || // temp destination
            !(IsDirect(Word(instruction, operand + 2), 0) || IsDirect(Word(instruction, operand + 2), 1)) ||
            !IsDirect(Word(instruction, operand + 4), 7) ||
            !IsDirect(Word(instruction, operand + 6), 6) ||
            !(IsDirect(Word(instruction, operand + 8), 0) || IsDirect(Word(instruction, operand + 8), 1)))
            return (null, null);
        uint texture = Word(instruction, operand + 5), sampler = Word(instruction, operand + 7);
        return texture <= 127 && sampler <= 15 ? ((int)texture, (int)sampler) : (null, null);

        static bool IsDirect(uint token, uint type) => (token >> 12) == (0x100 | type);
    }

    private static uint Word(ReadOnlySpan<byte> code, int index) => BinaryPrimitives.ReadUInt32LittleEndian(code[(index * 4)..]);
}
