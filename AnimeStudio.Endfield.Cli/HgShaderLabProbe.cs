using System.Text.RegularExpressions;

namespace AnimeStudio.Endfield.Cli;

// Only for compile probes of HLSLDecompiler output. Optional material state
// covers depth, culling and RT0 blend factors only; this is not an exporter.
internal static partial class HgShaderLabProbe
{
    internal enum SamplerOverride { LinearRepeat, LinearRepeatUClampV, LinearClampCompare, LinearClamp }

    internal sealed record TextureProperty(int Register, string Name, string Default);

    internal static TextureProperty[] FindTextureProperties(HgShaderProgram.BindingEvidence? evidence,
        IReadOnlyList<AnimeStudio.SerializedProperty>? properties)
    {
        var fragment = evidence?.Stages.SingleOrDefault(s => s.Stage == "fragment");
        if (fragment is null || properties is null) return [];
        var declared = properties.ToLookup(p => p.m_Name, StringComparer.Ordinal);
        var result = new List<TextureProperty>();
        foreach (var binding in fragment.Matches)
        {
            if (binding.Kind != "t" || binding.Candidates is not [{ Name: var name }]) continue;
            var rows = declared[name].Take(2).ToArray();
            if (rows is [{ m_Type: AnimeStudio.SerializedPropertyType.Texture, m_DefTexture: { m_TexDim: AnimeStudio.TextureDimension.Tex2D } texture }] &&
                texture.m_DefaultName is "white" or "black" or "gray" or "bump" or "red" or "linearGray")
                result.Add(new(binding.Register, name, texture.m_DefaultName));
        }
        return result.ToArray();
    }

    internal static string Translate(HgShaderProgram.Program program, HgMaterialProbeInput? material,
        IReadOnlyList<TextureProperty>? textures, out HgProbeConstantBuffers.Access[] bufferAccesses, IReadOnlyDictionary<int, SamplerOverride>? samplerOverrides = null)
    {
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
            System.Runtime.InteropServices.Architecture.X64)
            throw new PlatformNotSupportedException("Native shader compile probes require Windows x64");
        if (program.Stages.Count != 2 || program.Stages.Any(stage => stage.Encoding != "DXBC" ||
            stage.DxbcBindings?.Status != "partial_sm50" || stage.Bytes.Length > 2 * 1024 * 1024) ||
            program.Stages.Count(stage => stage.StageName == "vertex") != 1 ||
            program.Stages.Count(stage => stage.StageName == "fragment") != 1)
            throw new InvalidDataException("Compile probe requires exactly one bounded SM5.0 DXBC vertex/fragment pair");
        var fragmentInventory = program.Stages.Single(s => s.StageName == "fragment").DxbcBindings!;
        ValidateSamplerOverrides(fragmentInventory, samplerOverrides);
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "x64", "HLSLDecompiler.dll")))
            throw new NotSupportedException("Compile-probe decoder is not staged. Build locally with -p:EnableShaderCompileProbe=true");

        var slots = HgProbeConstantBuffers.Describe(program);
        string Decode(string stageName, out HgProbeConstantBuffers.Access[] accesses)
        {
            byte[] bytes = program.Stages.Single(s => s.StageName == stageName).Bytes;
            AnimeStudio.HLSLDecompiler.DecompileShader(bytes, bytes.Length, out string source);
            return HgProbeConstantBuffers.Rename(source, slots.Where(s => s.Stage == stageName).ToArray(), out accesses);
        }
        string vertex = Decode("vertex", out var vertexAccesses), fragment = Decode("fragment", out var fragmentAccesses);
        if (samplerOverrides?.Values.Contains(SamplerOverride.LinearClampCompare) == true)
            ValidateComparisonSamples(fragment, fragmentInventory, samplerOverrides);
        bufferAccesses = [..vertexAccesses, ..fragmentAccesses];
        return "// COMPILE PROBE ONLY: runtime bindings and complete render state are not recovered.\n" +
            (material is null ? AssembleCore(vertex, fragment, "", samplerOverrides: samplerOverrides) :
                AssembleWithMaterialState(vertex, fragment, material.State, textures, samplerOverrides));
    }

    internal static void ValidateSamplerOverrides(HgDxbcBindings.Inventory inventory,
        IReadOnlyDictionary<int, SamplerOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return;
        if (inventory.Status != "partial_sm50")
            throw new InvalidDataException("Sampler overrides require SM5.0 declaration evidence");
        var samplers = inventory.Bindings.Where(b => b.Kind == "s").ToLookup(b => b.Register);
        foreach (var (slot, mode) in overrides)
        {
            bool compare = mode == SamplerOverride.LinearClampCompare;
            uint control = compare ? 1u : 0u;
            if (samplers[slot].Take(2).ToArray() is not [{ DeclarationControl: var actual }] || actual != control)
                throw new InvalidDataException($"Fragment sampler override s{slot} requires one {(compare ? "comparison" : "default")}-mode DXBC declaration");
        }
    }

    internal static void ValidateComparisonSamples(string source, HgDxbcBindings.Inventory inventory,
        IReadOnlyDictionary<int, SamplerOverride> overrides)
    {
        if (source.Length > 2 * 1024 * 1024) throw new InvalidDataException("Stage text exceeds diagnostic budget");
        var compareSlots = overrides.Where(e => e.Value == SamplerOverride.LinearClampCompare).Select(e => e.Key).ToHashSet();
        if (inventory.Status != "partial_sm50" || inventory.ComparisonSamples is not { Count: > 0 } samples ||
            samples.Any(s => s.Operation != "sample_c_lz" || s.TextureSlot is null ||
                s.SamplerSlot is not int slot || !compareSlots.Contains(slot)) ||
            compareSlots.Any(slot => !samples.Any(s => s.SamplerSlot == slot)))
            throw new InvalidDataException("Comparison probe requires resolved sample_c_lz evidence for exactly the opted-in samplers");

        // Compare the static multiset, not dynamic execution or coordinate expressions.
        string code = Comments().Replace(source, " ");
        var decoded = SampleCall().Matches(code).Where(m => m.Groups["method"].Value == "SampleCmpLevelZero")
            .Select(m => (m.Groups["texture"].Value, m.Groups["sampler"].Value)).ToArray();
        var original = samples.Select(s => (FormattableString.Invariant($"t{s.TextureSlot}"),
            FormattableString.Invariant($"s{s.SamplerSlot}_s")));
        if (!decoded.Order().SequenceEqual(original.Order()))
            throw new InvalidDataException("Decoded comparison sample slots or counts disagree with DXBC");
        foreach (int texture in samples.Select(s => s.TextureSlot!.Value).Distinct())
            if (inventory.Bindings.Count(b => b.Kind == "t" && b.Register == texture &&
                b.ResourceForm == "typed" && b.DeclarationControl == 3) != 1) // D3D10_SB_RESOURCE_DIMENSION_TEXTURE2D
                throw new InvalidDataException($"Comparison probe requires DXBC Texture2D declaration for t{texture}");
    }

    internal static string Assemble(string vertex, string fragment) => AssembleCore(vertex, fragment, "");

    internal static string AssembleWithMaterialState(string vertex, string fragment,
        IReadOnlyDictionary<string, ShaderPassScalarState.Value> state, IReadOnlyList<TextureProperty>? textures = null, IReadOnlyDictionary<int, SamplerOverride>? samplerOverrides = null)
    {
        string Token(string key, params string[] tokens)
        {
            if (!state.TryGetValue(key, out var entry) ||
                entry is not { Status: "literal" or "material_override" or "shader_default", Number: double n } ||
                !double.IsFinite(n) || n != Math.Truncate(n) || n < 0 || n >= tokens.Length)
                throw new InvalidDataException($"Missing or unsupported compile-probe state: {key}");
            return tokens[(int)n];
        }
        string Blend(string field) => Token("rt0." + field, "Zero", "One", "DstColor", "SrcColor", "OneMinusDstColor",
            "SrcAlpha", "OneMinusSrcColor", "DstAlpha", "OneMinusDstAlpha", "SrcAlphaSaturate", "OneMinusSrcAlpha");

        string commands = "// Diagnostic subset: RT0 factors only; other target state is not reconstructed.\n" +
            $"ZTest {Token("zTest", "Off", "Never", "Less", "Equal", "LEqual", "Greater", "NotEqual", "GEqual", "Always")}\n" +
            $"ZWrite {Token("zWrite", "Off", "On")}\nCull {Token("culling", "Off", "Front", "Back")}\n" +
            $"Blend 0 {Blend("srcBlend")} {Blend("destBlend")}, {Blend("srcBlendAlpha")} {Blend("destBlendAlpha")}\n";
        return AssembleCore(vertex, fragment, commands, textures, samplerOverrides);
    }

    private static string AssembleCore(string vertex, string fragment, string commands, IReadOnlyList<TextureProperty>? textures = null,
        IReadOnlyDictionary<int, SamplerOverride>? samplerOverrides = null)
    {
        string properties = textures is { Count: > 0 } ? "Properties {\n" +
            string.Concat(textures.Select(t => $"    {t.Name} (\"{t.Name}\", 2D) = \"{t.Default}\" {{}}\n")) + "}\n" : "";
        return "Shader \"EndfieldStudio/Diagnostics/D3D11\" {\n" + properties + "SubShader { Pass {\n" + commands +
            "HLSLPROGRAM\n#pragma target 5.0\n#pragma only_renderers d3d11\n#pragma vertex main\n#pragma fragment main\n" +
            "#if defined(SHADER_STAGE_VERTEX)\n" + AdaptStage(vertex) + "\n#elif defined(SHADER_STAGE_FRAGMENT)\n" +
            AdaptStage(fragment, textures, samplerOverrides) + "\n#endif\nENDHLSL\n} } }\n";
    }

    private static string AdaptStage(string source, IReadOnlyList<TextureProperty>? textures = null,
        IReadOnlyDictionary<int, SamplerOverride>? samplerOverrides = null)
    {
        if (source.Length > 2 * 1024 * 1024) throw new InvalidDataException("Stage text exceeds diagnostic budget");
        // Preserve offsets for rewriting actual identifiers, not comment examples.
        string code = Comments().Replace(source, m => new string(m.Value.Select(c => c is '\n' or '\r' ? c : ' ').ToArray()));
        if (Entry().Matches(code).Count != 1 || ShaderLabDelimiter().IsMatch(code))
            throw new InvalidDataException("Expected one native HLSL stage entry point");

        var identifiers = Identifier().Matches(code).ToLookup(m => m.Value, StringComparer.Ordinal);
        var uses = SampleCall().Matches(code).ToLookup(m => m.Groups["sampler"].Value, StringComparer.Ordinal);
        var declaredTextures = Texture().Matches(code).ToLookup(m => m.Groups["name"].Value, StringComparer.Ordinal);
        var declarations = Sampler().Matches(code);
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        var changes = new List<(int Offset, string Name, string Replacement)>();
        var renamedTextures = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var texture in textures ?? [])
        {
            string name = $"t{texture.Register}";
            var declaration = declaredTextures[name].SingleOrDefault();
            if (declaration is null || declaration.Groups["form"].Value != "Texture2D" ||
                declaration.Groups["register"].Value != name || !PropertyIdentifier().IsMatch(texture.Name) ||
                texture.Default is not ("white" or "black" or "gray" or "bump" or "red" or "linearGray") ||
                identifiers.Contains(texture.Name) || !occupied.Add(texture.Name) || !renamedTextures.TryAdd(name, texture.Name))
                throw new InvalidDataException($"Unsupported or conflicting compile-probe texture property for {name}");
            changes.AddRange(identifiers[name].Where(m => m.Index != declaration.Groups["register"].Index)
                .Select(m => (m.Index, name, texture.Name)));
        }
        var applied = new HashSet<int>();
        foreach (Match declaration in declarations)
        {
            var name = declaration.Groups["name"].Value;
            var calls = uses[name].ToArray();
            string[] sampledTextures = calls.Select(m => m.Groups["texture"].Value).Distinct(StringComparer.Ordinal).ToArray();
            if (sampledTextures.Length == 0 || identifiers[name].Count() != calls.Length + 1 ||
                sampledTextures.Any(texture => declaredTextures[texture].Count() != 1))
                throw new InvalidDataException($"Cannot account for all uses of sampler {name} on declared textures in the compile probe");
            if (!int.TryParse(declaration.Groups["slot"].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int register) || register > 15 ||
                name != FormattableString.Invariant($"s{register}_s") || !applied.Add(register))
                throw new InvalidDataException($"Invalid or duplicate sampler register: {name}");
            bool comparison = declaration.Groups["type"].Value == "SamplerComparisonState";
            bool explicitComparison = samplerOverrides?.GetValueOrDefault(register) == SamplerOverride.LinearClampCompare;
            if (comparison != explicitComparison || calls.Any(c => (c.Groups["method"].Value == "SampleCmpLevelZero") != comparison) ||
                (comparison && (sampledTextures.Length != 1 || declaredTextures[sampledTextures[0]].Single().Groups["form"].Value != "Texture2D" ||
                    declaredTextures[sampledTextures[0]].Single().Groups["register"].Value != sampledTextures[0] ||
                    renamedTextures.ContainsKey(sampledTextures[0]))))
                throw new InvalidDataException($"Unsupported sampler declaration or comparison use in compile probe: {name}");
            string replacement;
            if (samplerOverrides?.TryGetValue(register, out var mode) == true)
            {
                string wrap = mode switch
                {
                    SamplerOverride.LinearRepeat => "repeat",
                    SamplerOverride.LinearRepeatUClampV => "repeatU_clampV",
                    SamplerOverride.LinearClampCompare => "clamp_compare",
                    SamplerOverride.LinearClamp => "clamp",
                    _ => throw new InvalidDataException("Unsupported sampler override"),
                };
                replacement = FormattableString.Invariant($"EndfieldProbe_s{register}_linear_{wrap}_sampler");
            }
            else
            {
                if (sampledTextures.Length != 1)
                    throw new InvalidDataException($"Sampler {name} is shared by {string.Join(", ", sampledTextures)}; an explicit sampler override is required");
                replacement = "sampler" + renamedTextures.GetValueOrDefault(sampledTextures[0], sampledTextures[0]);
            }
            if (identifiers.Contains(replacement) || !occupied.Add(replacement))
                throw new InvalidDataException($"Conflicting compile-probe sampler name {replacement}");
            changes.AddRange(identifiers[name].Select(m => (m.Index, name, replacement)));
        }
        if (SamplerType().Matches(code).Count != declarations.Count)
            throw new InvalidDataException("Unsupported sampler declaration in compile probe");

        if (samplerOverrides is not null && !applied.IsSupersetOf(samplerOverrides.Keys))
            throw new InvalidDataException("One or more requested fragment sampler registers are absent");

        var rewritten = new System.Text.StringBuilder(source);
        foreach (var change in changes.OrderByDescending(c => c.Offset))
            rewritten.Remove(change.Offset, change.Name.Length).Insert(change.Offset, change.Replacement);
        return rewritten.ToString();
    }

    [GeneratedRegex(@"//[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.NonBacktracking)]
    private static partial Regex Comments();
    [GeneratedRegex(@"\bvoid\s+main\s*\(", RegexOptions.NonBacktracking)]
    private static partial Regex Entry();
    [GeneratedRegex(@"\b(?:ENDHLSL|HLSLPROGRAM|ENDCG|CGPROGRAM)\b", RegexOptions.NonBacktracking)]
    private static partial Regex ShaderLabDelimiter();
    [GeneratedRegex(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.NonBacktracking)]
    private static partial Regex Identifier();
    [GeneratedRegex(@"\b(?<type>SamplerState|SamplerComparisonState)\s+(?<name>s[0-9]+_s)\s*:\s*register\s*\(\s*s(?<slot>[0-9]+)\s*\)\s*;", RegexOptions.NonBacktracking)]
    private static partial Regex Sampler();
    [GeneratedRegex(@"\b(?:SamplerState|SamplerComparisonState|sampler|sampler2D|samplerCUBE)\b", RegexOptions.NonBacktracking)]
    private static partial Regex SamplerType();
    [GeneratedRegex(@"\A_[A-Za-z][A-Za-z0-9_]*\z", RegexOptions.NonBacktracking)]
    private static partial Regex PropertyIdentifier();
    [GeneratedRegex(@"\b(?<form>Texture(?:1D|2D|3D|Cube)(?:Array)?)\s*(?:<[^;<>\r\n]+>\s*)?(?<name>t[0-9]+)\s*:\s*register\s*\(\s*(?<register>t[0-9]+)\s*\)\s*;", RegexOptions.NonBacktracking)]
    private static partial Regex Texture();
    [GeneratedRegex(@"\b(?<texture>t[0-9]+)\s*\.\s*(?<method>Sample|SampleBias|SampleLevel|SampleGrad|SampleCmpLevelZero)\s*\(\s*(?<sampler>s[0-9]+_s)\s*,", RegexOptions.NonBacktracking)]
    private static partial Regex SampleCall();
}
