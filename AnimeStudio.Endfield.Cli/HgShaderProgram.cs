using System.Security.Cryptography;
using AS = AnimeStudio;

namespace AnimeStudio.Endfield.Cli;

// Exact bytecode capture for a selected platform/blob. Translation, binding
// recovery and Unity ShaderLab generation are separate, incomplete stages.
internal static class HgShaderProgram
{
    internal sealed record Stage(string Encoding, string? StageName, byte[] Bytes, string Sha256, HgDxbcBindings.Inventory? DxbcBindings);
    internal sealed record Program(int Platform, int BlobIndex, string[] Keywords, IReadOnlyList<Stage> Stages);

    internal sealed record StageCandidates(string Stage, IReadOnlyList<HgDxbcBindingCandidates.Match> Matches);
    internal sealed record BindingEvidence(uint ParameterIndex, IReadOnlyList<StageCandidates> Stages)
    {
        public IReadOnlyList<HgShaderTextureSamplerLinks.Link> TextureSamplerLinks { get; init; } = [];

        [System.Text.Json.Serialization.JsonIgnore]
        internal IReadOnlyList<HgShaderParameters.Buffer> Layouts { get; init; } = [];
    }

    internal static HgShaderIndex.Variant[] FindVariantReferences(AS.Shader shader, int lod, Program program)
    {
        // Identify the record kind from the captured bytes' encoding, not the
        // serialized stage or a hard-coded platform array index.
        if (shader.platforms is not { } platforms || (uint)program.Platform >= (uint)platforms.Length || program.Stages.Count == 0) return [];
        int kind = platforms[program.Platform] switch
        {
            AS.ShaderCompilerPlatform.D3D11 when program.Stages.All(s => s.Encoding == "DXBC") => HgShaderRecord.D3D11,
            AS.ShaderCompilerPlatform.Vulkan when program.Stages.All(s => s.Encoding == "SMOL-V") => HgShaderRecord.SpirV,
            _ => -1,
        };
        return kind < 0 ? [] : HgShaderIndex.CollectVariants(shader)
            .Where(v => v.Lod == lod && v.BlobIndex == program.BlobIndex && v.GpuType == kind).ToArray();
    }

    internal static BindingEvidence? CompareBindings(AS.Shader shader, AS.SubShaderBlob blob, Stream resource, long budget, Program program, IReadOnlyList<HgShaderIndex.Variant> references)
    {
        if (shader.platforms is not { } platforms || program.Platform >= platforms.Length ||
            platforms[program.Platform] != AS.ShaderCompilerPlatform.D3D11 || program.Stages.Any(s => s.Encoding != "DXBC")) return null;
        var indices = references
            .Select(v => v.ParameterIndex).Distinct().Take(2).ToArray();
        if (indices.Length != 1 || indices[0] is not uint index || index >= blob.m_HgPlatforms[program.Platform].ranges.Length) return null;
        HgShaderParameters.Parsed? parameters = null;
        HgShaderSegments.Read(blob, resource, budget, (_, _, _, data) =>
        {
            var parsed = HgShaderRecord.Parse(data);
            if (parsed.Kind is not (HgShaderRecord.D3D11 or HgShaderRecord.SpirV)) parameters = HgShaderParameters.TryParse(data);
        }, (p, i) => p == program.Platform && i == index);
        if (parameters is null) return null;
        return new(index, program.Stages.Where(s => s.StageName is "vertex" or "fragment")
            .Select(s => new StageCandidates(s.StageName!, HgDxbcBindingCandidates.Compare(s.StageName, s.DxbcBindings, parameters))).ToArray()) { Layouts = parameters.Buffers, TextureSamplerLinks = HgShaderTextureSamplerLinks.Collect(parameters) };
    }

    internal static Program Extract(AS.SubShaderBlob blob, Stream resource, long budget, int platform, int blobIndex)
    {
        if (platform < 0 || blobIndex < 0 || blob.m_HgPlatforms is null || platform >= blob.m_HgPlatforms.Length ||
            blob.m_HgPlatforms[platform].ranges is not { } ranges || blobIndex >= ranges.Length)
            throw new ArgumentOutOfRangeException(nameof(blobIndex), "Unknown shader platform or blob index");
        Program? result = null;
        HgShaderSegments.Read(blob, resource, budget, (p, i, _, data) =>
        {
            var parsed = HgShaderRecord.Parse(data);
            if (parsed.Kind is not (HgShaderRecord.D3D11 or HgShaderRecord.SpirV))
                throw new InvalidDataException("Selected record is not a GPU program");
            long total = 0;
            foreach (var snippet in parsed.Snippets)
            {
                total = checked(total + snippet.Length);
                if (total > budget / 2) throw new InvalidDataException("Shader program snippets exceed retained-byte budget");
            }
            var stages = new List<Stage>(parsed.Snippets.Count);
            foreach (var snippet in parsed.Snippets)
            {
                byte[] bytes = data.Slice(checked(parsed.PayloadOffset + snippet.Offset), snippet.Length).ToArray();
                stages.Add(new(snippet.Encoding, snippet.Stage, bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    snippet.Encoding == "DXBC" ? HgDxbcBindings.Read(bytes) : null));
            }
            result = new(p, i, parsed.Keywords, stages);
        }, (p, i) => p == platform && i == blobIndex);
        return result ?? throw new InvalidDataException("Selected shader program was not found in resource");
    }
}
