using System.Security.Cryptography;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Evidence index for later ShaderLab reconstruction. It preserves exact player
// group and platform identities; it does not guess stage or keyword mappings.
internal static class HgShaderIndex
{
    internal sealed record Record(int Platform, int Index, uint Segment, uint Offset, uint Length,
        int Version, int Kind, string[] Keywords, string Hash, IReadOnlyList<Snippet> Snippets,
        HgShaderParameters.Parsed? Parameters);
    internal sealed record Snippet(int Offset, int Length, string Encoding, string? Stage, string Hash);
    internal sealed record Variant(int SubShader, int Lod, int Pass, string SerializedStage, int Group, int Index,
        uint BlobIndex, uint? ParameterIndex, int GpuType, ushort[] KeywordIndices);
    internal sealed record Index(IReadOnlyList<Record> Records, IReadOnlyList<Variant> Variants);

    internal static Index Build(AS.Shader shader, AS.SubShaderBlob blob, Stream resource, long budget)
    {
        var records = new List<Record>();
        HgShaderSegments.Read(blob, resource, budget, (platform, index, range, data) =>
        {
            var parsed = HgShaderRecord.Parse(data);
            var snippets = new List<Snippet>(parsed.Snippets.Count);
            foreach (var snippet in parsed.Snippets)
            {
                var bytes = data.Slice(checked(parsed.PayloadOffset + snippet.Offset), snippet.Length);
                snippets.Add(new(snippet.Offset, snippet.Length, snippet.Encoding, snippet.Stage,
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
            }
            var parameters = parsed.Kind is HgShaderRecord.D3D11 or HgShaderRecord.SpirV ? null : HgShaderParameters.TryParse(data);
            records.Add(new(platform, index, range.segment, range.offset, range.length, parsed.Version, parsed.Kind,
                parsed.Keywords, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), snippets, parameters));
        });
        var variants = CollectVariants(shader);
        return new(records.OrderBy(row => row.Platform).ThenBy(row => row.Index).ToArray(), variants);
    }

    internal static IReadOnlyList<Variant> CollectVariants(AS.Shader shader)
    {
        var output = new List<Variant>();
        var subs = shader.m_ParsedForm?.m_SubShaders;
        if (subs is null) return output;
        for (int s = 0; s < subs.Count; s++)
        {
            var sub = subs[s];
            if (sub.m_Passes is not { } passes) continue;
            for (int p = 0; p < passes.Count; p++)
            {
                var pass = passes[p];
                Add(pass.progVertex, "vertex"); Add(pass.progFragment, "fragment");
                Add(pass.progGeometry, "geometry"); Add(pass.progHull, "hull");
                Add(pass.progDomain, "domain"); Add(pass.progRayTracing, "raytracing");
                void Add(AS.SerializedProgram? program, string stage)
                {
                    if (program?.m_PlayerSubPrograms is not { } groups) return;
                    for (int g = 0; g < groups.Count; g++)
                    for (int i = 0; i < groups[g].Count; i++)
                    {
                        var item = groups[g][i];
                        uint? parameter = program.m_ParameterBlobIndices is { } parameters &&
                            g < parameters.Length && parameters[g] is { } row && i < row.Length ? row[i] : null;
                        output.Add(new(s, sub.m_LOD, p, stage, g, i, item.m_BlobIndex, parameter,
                            (int)item.m_GpuProgramType, item.m_KeywordIndices ?? []));
                    }
                }
            }
        }
        return output;
    }
}
