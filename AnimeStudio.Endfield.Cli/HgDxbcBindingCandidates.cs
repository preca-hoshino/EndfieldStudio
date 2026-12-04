namespace AnimeStudio.Endfield.Cli;

// Diagnostic only: the VFXBaseV2 samples suggest PackedBinding byte 3 is
// the vertex slot and byte 2 the fragment slot, with FF denoting absence.
// A declaration match supports this hypothesis but is not proof of identity.
internal static class HgDxbcBindingCandidates
{
    internal sealed record Candidate(string Set, int SetId, string Name, int DescriptorIndex, uint PackedBinding, uint PackedInfo, string? SamplerStateEvidence);
    internal sealed record Match(string Kind, int Register, string Status, Candidate[] Candidates);

    internal static Candidate Describe(HgShaderParameters.DescriptorSet set, HgShaderParameters.Binding binding) =>
        new(set.Name, set.Id, binding.Name, binding.Index, binding.PackedBinding, binding.PackedInfo,
            binding.Type == 0 ? HgSamplerStateEvidence.Classify(set.Name, binding.Name, binding.PackedInfo) : null);

    internal static IReadOnlyList<Match> Compare(string? stage, HgDxbcBindings.Inventory? inventory,
        HgShaderParameters.Parsed parameters)
    {
        int shift = stage switch { "vertex" => 24, "fragment" => 16, _ => -1 };
        if (shift < 0 || inventory?.Status != "partial_sm50") return [];

        var slots = parameters.Sets.SelectMany(set => set.Bindings.Select(row => (set, row)))
            .ToLookup(x => (x.row.Type, Slot: (byte)(x.row.PackedBinding >> shift)));
        var sizes = parameters.Buffers.ToDictionary(b => b.Name, b => b.Size, StringComparer.Ordinal);
        return inventory.Bindings.Select(binding =>
        {
            int type = binding.Kind switch
            {
                "b" => 6, "s" => 0, "t" when binding.ResourceForm == "typed" => 2,
                "t" when binding.ResourceForm is "raw" or "structured" => 7, _ => -1,
            };
            if (type < 0 || binding.Register >= byte.MaxValue) return new Match(binding.Kind, binding.Register, "unsupported", []);
            var candidates = slots[(type, (byte)binding.Register)]
                .Where(x => !binding.ConstantBufferRows.HasValue || !sizes.TryGetValue(x.row.Name, out int bytes) ||
                    bytes >= (long)binding.ConstantBufferRows.Value * 16)
                .Select(x => Describe(x.set, x.row)).ToArray();
            return new Match(binding.Kind, binding.Register, candidates.Length switch
            {
                0 => "no_candidate", 1 => "single_candidate", _ => "ambiguous",
            }, candidates);
        }).ToArray();
    }
}
