using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Compare serialized material keywords with D3D11 player rows. A closest
// superset is evidence, not a decision about runtime/global keywords.
internal static class HgMaterialVariants
{
    internal sealed record Candidate(HgShaderIndex.Variant Variant, string[] ExtraKeywords);
    internal sealed record Pass(int SubShader, int Lod, int PassIndex, string SerializedStage,
        string Status, int InvalidRows, Candidate[] Candidates);

    internal static Pass[] Compare(string[]? names, IEnumerable<HgShaderIndex.Variant> variants, IEnumerable<string> enabled)
    {
        if (names is null) return [];
        var required = enabled.ToHashSet(StringComparer.Ordinal);
        return variants.Where(v => v.GpuType == HgShaderRecord.D3D11)
            .GroupBy(v => (v.SubShader, v.Lod, v.Pass, v.SerializedStage)).Select(group =>
            {
                var best = new List<Candidate>();
                int minimum = int.MaxValue, invalid = 0;
                foreach (var variant in group)
                {
                    if (variant.KeywordIndices.Any(i => i >= names.Length || string.IsNullOrEmpty(names[i])))
                    {
                        invalid++;
                        continue;
                    }
                    var keywords = variant.KeywordIndices.Select(i => names[i]).ToHashSet(StringComparer.Ordinal);
                    if (!required.IsSubsetOf(keywords)) continue;
                    keywords.ExceptWith(required);
                    if (keywords.Count > minimum) continue;
                    if (keywords.Count < minimum) { best.Clear(); minimum = keywords.Count; }
                    best.Add(new(variant, keywords.Order(StringComparer.Ordinal).ToArray()));
                }
                string status = invalid != 0 ? "incomplete_keyword_table" : best.Count == 0 ? "no_candidate" :
                    minimum == 0 ? "exact_keyword_set" : "requires_extra_keywords";
                return new Pass(group.Key.SubShader, group.Key.Lod, group.Key.Pass, group.Key.SerializedStage, status, invalid, best.ToArray());
            }).ToArray();
    }
}
