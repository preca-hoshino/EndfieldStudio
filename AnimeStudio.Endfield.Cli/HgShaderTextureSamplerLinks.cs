namespace AnimeStudio.Endfield.Cli;

// Inferred descriptor references, not D3D11 sampler state. Resolve only when
// set ID, descriptor index, type and name all agree with the resource row.
internal static class HgShaderTextureSamplerLinks
{
    internal sealed record Link(string Texture, uint TextureWord, uint SamplerWord, string Status,
        HgDxbcBindingCandidates.Candidate? TextureDescriptor, HgDxbcBindingCandidates.Candidate? SamplerDescriptor);

    internal static Link[] Collect(HgShaderParameters.Parsed parameters)
    {
        var descriptors = parameters.Sets.SelectMany(set => set.Bindings.Select(binding => (set, binding)))
            .ToLookup(row => (row.set.Id, row.binding.Index));
        HgDxbcBindingCandidates.Candidate? Resolve(uint word, int type, string name)
        {
            var rows = descriptors[((int)((word >> 16) & 0xff), (int)(word & 0xffff))].Take(2).ToArray();
            if (rows is not [{ binding: { } binding, set: { } set }] || binding.Type != type || binding.Name != name)
                return null;
            return HgDxbcBindingCandidates.Describe(set, binding);
        }

        return parameters.Resources.Where(r => r.Kind == 0 && r.Words.Length == 3).Select(r =>
        {
            uint textureWord = r.Words[0], samplerWord = r.Words[1];
            var texture = Resolve(textureWord, 2, r.Name);
            var sampler = texture is null || samplerWord == uint.MaxValue ? null : Resolve(samplerWord, 0, r.Name);
            return new Link(r.Name, textureWord, samplerWord,
                texture is null ? "unresolved_texture_descriptor" : samplerWord == uint.MaxValue ? "no_named_sampler_link" :
                sampler is null ? "unresolved_sampler_descriptor" : "inferred_named_sampler_link", texture, sampler);
        }).ToArray();
    }
}
