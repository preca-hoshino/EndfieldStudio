using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Serialized Unity common parameters are separate from the HG streamed layouts.
// Preserve their original indices without assuming they are byte offsets.
internal static class HgShaderCommonBuffers
{
    internal sealed record Vector(string? Name, int NameIndex, int Index, int ArraySize, int Type, int Dimension);
    internal sealed record Buffer(string? Name, int NameIndex, int Size, bool IsPartial, Vector[] Vectors, int MatrixCount, int StructCount);
    internal sealed record Sampler(int BindPoint, uint PackedState);
    internal sealed record Texture(string? Name, int NameIndex, int Index, int SamplerIndex, int SamplerSpace, int Dimension);
    internal sealed record Scope(int SubShader, int Pass, string SerializedStage, Buffer[] Buffers)
    {
        public Sampler[] Samplers { get; init; } = [];
        public Texture[] Textures { get; init; } = [];
    }

    internal static Scope[] Collect(AS.Shader shader, IReadOnlyList<HgShaderIndex.Variant> references) => references
        .Select(r => (r.SubShader, r.Pass, r.SerializedStage)).Distinct().Select(r =>
        {
            var pass = shader.m_ParsedForm.m_SubShaders[r.SubShader].m_Passes[r.Pass];
            var program = r.SerializedStage switch
            {
                "vertex" => pass.progVertex,
                "fragment" => pass.progFragment,
                "geometry" => pass.progGeometry,
                "hull" => pass.progHull,
                "domain" => pass.progDomain,
                "raytracing" => pass.progRayTracing,
                _ => throw new InvalidDataException($"Unknown serialized stage: {r.SerializedStage}")
            };
            var names = pass.m_NameIndices.ToLookup(n => n.Value, n => n.Key);
            string? Name(int index)
            {
                var candidates = names[index].Distinct(StringComparer.Ordinal).Take(2).ToArray();
                return candidates.Length == 1 ? candidates[0] : null;
            }
            var common = program?.m_CommonParameters;
            return new Scope(r.SubShader, r.Pass, r.SerializedStage,
                (common?.m_ConstantBuffers ?? []).Select(b => new Buffer(
                    Name(b.m_NameIndex), b.m_NameIndex, b.m_Size, b.m_IsPartialCB,
                    b.m_VectorParams.Select(v => new Vector(Name(v.m_NameIndex), v.m_NameIndex,
                        v.m_Index, v.m_ArraySize, v.m_Type, v.m_Dim)).ToArray(),
                    b.m_MatrixParams.Count, b.m_StructParams?.Count ?? 0)).ToArray())
            {
                Samplers = (common?.m_Samplers ?? []).Select(s => new Sampler(s.bindPoint, s.sampler)).ToArray(),
                Textures = (common?.m_TextureParams ?? []).Select(t => new Texture(Name(t.m_NameIndex), t.m_NameIndex,
                    t.m_Index, t.m_SamplerIndex, t.m_SamplerSpace, t.m_Dim)).ToArray(),
            };
        }).ToArray();
}
