using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AS = AnimeStudio;
using Archive = AnimeStudio.Endfield.Cli.ShaderArchive;
using CliProgram = AnimeStudio.Endfield.Cli.Program;

internal static class ShaderArchiveRegression
{
    public static void Run()
    {
        var streamed = (AS.Shader)RuntimeHelpers.GetUninitializedObject(typeof(AS.Shader));
        streamed.m_Name = "streamed fixture";
        streamed.m_EnableShaderLODStreaming = true;
        var blob = (AS.SubShaderBlob)RuntimeHelpers.GetUninitializedObject(typeof(AS.SubShaderBlob));
        blob.m_ShaderLOD = 600;
        blob.m_CompressedBlob = Encoding.ASCII.GetBytes("HGSCLRU\x01");
        blob.m_Offsets = [[0, 10]];
        blob.m_CompressedLengths = [[10, 15]];
        blob.m_DecompressedLengths = [[100, 200]];
        streamed.subShaderBlobs = [blob];
        // A parsed form and a marker must not be confused with compiled code.
        streamed.m_ParsedForm = (AS.SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(AS.SerializedShader));
        streamed.m_ParsedForm.m_Name = "streamed fixture";
        var result = Archive.Convert(streamed, 512 * 1024 * 1024);
        Check(result.Status == "unsupported" && result.Text is null, "Streamed data must not be presented as shader source");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Archive.Describe(streamed, result), CliProgram.OriginalJson));
        var metadata = json.RootElement;
        var entry = metadata.GetProperty("subshader_blobs")[0];
        Check(metadata.GetProperty("name").GetString() == "streamed fixture" &&
            entry.GetProperty("small_blob_hex").GetString() == "484753434C525501" &&
            entry.GetProperty("offsets")[0][1].GetInt32() == 10 &&
            metadata.GetProperty("conversion_status").GetString() == "unsupported", "Shader index and conversion state must survive JSON output");

        var legacy = (AS.Shader)RuntimeHelpers.GetUninitializedObject(typeof(AS.Shader));
        legacy.m_Script = Encoding.UTF8.GetBytes("Shader fixture");
        var converted = Archive.Convert(legacy, 512 * 1024 * 1024);
        Check(converted.Status == "diagnostic" && converted.Text!.Contains("Shader fixture") && converted.Text.Contains("not* a valid shader"),
            "Legacy shader text must retain the converter's diagnostic warning");
        legacy.platformInfos = [];
        Check(Archive.Convert(legacy, 512 * 1024 * 1024).Status == "unsupported", "Unsupported platformInfos must not produce empty success");
        TestHgBlob();
        TestHgSegments();
        TestHgRecords();
        TestHgVariantIndex();
        TestMaterialVariantCandidates();
        TestMaterialProbeInput();
        TestPassScalarState();
        TestHgParameters();
        TestShaderLabProbe();
        TestProbeBufferNames();
        TestMaterialBufferPacking();
        TestDxbcBindings();
        TestSamplerOverrideDeclarations();
        TestComparisonEvidence();
        TestBindingCandidates();
        TestTextureSamplerLinks();
        Console.WriteLine("PASS: shader streaming marker, chunk index, honest conversion state and legacy diagnostic text");
    }

    private static void TestBindingCandidates()
    {
        var parameters = new AnimeStudio.Endfield.Cli.HgShaderParameters.Parsed(0, null,
            [new("Global", 0, 4, [new("Draw", 0, 6, 0x01ffff03, 0),
                new("Material", 1, 6, 0xff01ff03, 0), new("TooSmall", 2, 6, 0xff01ff03, 0),
                new("First", 3, 2, 0xff00ff03, 0), new("Second", 4, 2, 0xff00ff03, 0)])],
            [new("Draw", 32, []), new("Material", 64, []), new("TooSmall", 16, [])], []);
        var inventory = new AnimeStudio.Endfield.Cli.HgDxbcBindings.Inventory("partial_sm50",
            [new("b", 1, 2), new("t", 0, ResourceForm: "typed"), new("s", 0)]);
        var vertex = AnimeStudio.Endfield.Cli.HgDxbcBindingCandidates.Compare("vertex", inventory, parameters);
        var fragment = AnimeStudio.Endfield.Cli.HgDxbcBindingCandidates.Compare("fragment", inventory, parameters);
        Check(vertex[0].Candidates.Single().Name == "Draw" && vertex[1].Status == "no_candidate" &&
            fragment[0].Candidates.Single().Name == "Material" && fragment[1].Status == "ambiguous" &&
            fragment[2].Status == "no_candidate", "Binding candidates must preserve stage, type, size rejection and ambiguity");
    }

    private static void TestTextureSamplerLinks()
    {
        var parameters = new AnimeStudio.Endfield.Cli.HgShaderParameters.Parsed(0, null,
            [new("PerMaterial", 1, 8, [new("_MainTex", 8, 2, 0xff00ff02, 0),
                new("_MainTex", 4, 0, 0xff01ff02, 0x0001ffff), new("_Other", 5, 0, 0xff02ff02, 0)])], [],
            [new("_MainTex", 0, [0x89010008, 0x09010004, 4]),
                new("_MainTex", 0, [0x89010008, uint.MaxValue, 4]),
                new("_MainTex", 0, [0x89010008, 0x09010005, 4]),
                new("_MainTex", 0, [0x89000008, 0x09010004, 4])]);
        var links = AnimeStudio.Endfield.Cli.HgShaderTextureSamplerLinks.Collect(parameters);
        Check(AnimeStudio.Endfield.Cli.HgSamplerStateEvidence.Classify("Global", "s_linear_repeat_sampler", 0x00010001) == "observed_named_global_pattern" &&
            AnimeStudio.Endfield.Cli.HgSamplerStateEvidence.Classify("Global", "s_linear_repeat_sampler", 0x00010055) == "unclassified",
            "Global sampler classification must require the observed name and word combination");
        Check(links[0] is { Status: "inferred_named_sampler_link", TextureDescriptor.DescriptorIndex: 8,
            SamplerDescriptor: { DescriptorIndex: 4, PackedInfo: 0x0001ffff, SamplerStateEvidence: "per_material_sentinel" } } &&
            links[1] is { Status: "no_named_sampler_link", SamplerDescriptor: null } &&
            links[2] is { Status: "unresolved_sampler_descriptor", SamplerDescriptor: null } &&
            links[3] is { Status: "unresolved_texture_descriptor", SamplerDescriptor: null },
            "Resource words must resolve by set, index, type and name without treating absent links as a sampler state");
    }

    private static void TestDxbcBindings()
    {
        uint[] words = [0x50, 36, 0x04000059, 0x208e46, 3, 29,
            0x0300085a, 0x106000, 2, 0x04001858, 0x107000, 1, 0x5555,
            0x030000a1, 0x107000, 2, 0x040000a2, 0x107000, 0, 16,
            53, 2, 0x8d000047, 0x800000c2, 0x155543, 0x100082, 1,
            0x100046, 14, 0x107006, 1, 0x106000, 2, 0x10003a, 2, 0x0100003e];
        byte[] container = new byte[44 + words.Length * 4];
        "DXBC"u8.CopyTo(container); "SHEX"u8.CopyTo(container.AsSpan(36));
        void Put(int offset, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(offset), value);
        Put(24, (uint)container.Length); Put(28, 1); Put(32, 36); Put(40, (uint)(words.Length * 4));
        for (int i = 0; i < words.Length; i++) Put(44 + i * 4, words[i]);
        var inventory = AnimeStudio.Endfield.Cli.HgDxbcBindings.Read(container);
        Check(inventory.Status == "partial_sm50" && inventory.Bindings.Select(b => (b.Kind, b.Register))
            .SequenceEqual(new[] { ("b", 3), ("s", 2), ("t", 1), ("t", 2), ("t", 0) }) &&
            inventory.Bindings[0].ConstantBufferRows == 29 && inventory.Bindings[1].DeclarationControl == 1 &&
            inventory.Bindings[2].ResourceForm == "typed" && inventory.Bindings[3].ResourceForm == "raw" &&
            inventory.Bindings[4].ResourceForm == "structured" && inventory.Bindings[4].StructureStrideBytes == 16,
            "SM5 inventory must preserve register, resource form, structure stride, constant buffer extent and sampler control");
        Check(inventory.ComparisonSamples is [{ WordOffset: 22, Operation: "sample_c_lz", TextureSlot: 1, SamplerSlot: 2 }],
            "Comparison instruction must preserve source offset and direct resource/sampler slots");
        Put(44 + 31 * 4, 0x806000); // Unsupported sampler indexing.
        Check(AnimeStudio.Endfield.Cli.HgDxbcBindings.Read(container).ComparisonSamples is
            [{ WordOffset: 22, Operation: "sample_c_lz", TextureSlot: null, SamplerSlot: null }],
            "Unresolved operands must not disappear or be guessed");
        Put(44 + 31 * 4, 0x106000);
        Put(44 + 19 * 4, 3);
        Check(AnimeStudio.Endfield.Cli.HgDxbcBindings.Read(container) is { Status: "invalid_structure_stride", Bindings.Count: 0 },
            "Unaligned structured resource stride must fail closed");
        Put(44 + 19 * 4, 16);
        Put(44 + 18 * 4, 1);
        Check(AnimeStudio.Endfield.Cli.HgDxbcBindings.Read(container) is { Status: "invalid_declaration_register", Bindings.Count: 0 },
            "Typed and structured resources cannot share the same stage-local t register");
        Put(44 + 18 * 4, 0);
        Put(44 + 21 * 4, uint.MaxValue);
        var invalid = AnimeStudio.Endfield.Cli.HgDxbcBindings.Read(container);
        Check(invalid.Status == "invalid_instruction_length" && invalid.Bindings.Count == 0,
            "Truncated custom data must not leave a trusted binding inventory");
    }

    private static void TestSamplerOverrideDeclarations()
    {
        var overrides = new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
        {
            [2] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearRepeatUClampV,
        };
        var valid = new AnimeStudio.Endfield.Cli.HgDxbcBindings.Inventory("partial_sm50", [new("s", 2, DeclarationControl: 0)]);
        AnimeStudio.Endfield.Cli.HgShaderLabProbe.ValidateSamplerOverrides(valid, overrides);
        var comparison = new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
        { [2] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearClampCompare };
        AnimeStudio.Endfield.Cli.HgShaderLabProbe.ValidateSamplerOverrides(
            valid with { Bindings = [new("s", 2, DeclarationControl: 1)] }, comparison);
        try
        {
            AnimeStudio.Endfield.Cli.HgShaderLabProbe.ValidateSamplerOverrides(valid, comparison);
            throw new Exception("Comparison override accepted a default-mode DXBC declaration");
        }
        catch (InvalidDataException) { }
        foreach (var invalid in new[]
        {
            valid with { Bindings = [new("s", 2, DeclarationControl: 1)] },
            valid with { Bindings = [new("s", 2, DeclarationControl: 2)] },
            valid with { Bindings = [new("t", 2, DeclarationControl: 0)] },
            valid with { Bindings = [valid.Bindings[0], valid.Bindings[0]] },
            valid with { Status = "unsupported_program" },
        })
        {
            try
            {
                AnimeStudio.Endfield.Cli.HgShaderLabProbe.ValidateSamplerOverrides(invalid, overrides);
                throw new Exception("Sampler override accepted incompatible bytecode declaration evidence");
            }
            catch (InvalidDataException) { }
        }
    }

    private static void TestComparisonEvidence()
    {
        const string source = "t4.SampleCmpLevelZero(s2_s, uv, d); t4.SampleCmpLevelZero(s2_s, uv, e);";
        var overrides = new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
        { [2] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearClampCompare };
        var inventory = new AnimeStudio.Endfield.Cli.HgDxbcBindings.Inventory("partial_sm50",
            [new("t", 4, DeclarationControl: 3, ResourceForm: "typed")],
            [new(22, "sample_c_lz", 4, 2), new(35, "sample_c_lz", 4, 2)]);
        void Validate(string code, AnimeStudio.Endfield.Cli.HgDxbcBindings.Inventory evidence) =>
            AnimeStudio.Endfield.Cli.HgShaderLabProbe.ValidateComparisonSamples(code, evidence, overrides);
        Validate(source + " // t9.SampleCmpLevelZero(s1_s, uv, e);", inventory);
        foreach (string changed in new[] { source.Replace("t4", "t5"), source.Replace("s2_s", "s1_s"),
            source + source, source[..source.IndexOf(';')], source.Replace("SampleCmpLevelZero", "SampleCmp") })
        {
            try { Validate(changed, inventory); throw new Exception("Comparison HLSL disagreement was accepted"); }
            catch (InvalidDataException) { }
        }
        foreach (var changed in new[] { inventory with { ComparisonSamples = [] },
            inventory with { ComparisonSamples = [new(22, "sample_c_lz", null, null)] },
            inventory with { ComparisonSamples = [new(22, "sample_c", 4, 2), new(35, "sample_c_lz", 4, 2)] },
            inventory with { Bindings = [new("t", 4, DeclarationControl: 8, ResourceForm: "typed")] } })
        {
            try { Validate(source, changed); throw new Exception("Incompatible comparison DXBC evidence was accepted"); }
            catch (InvalidDataException) { }
        }
    }

    private static void TestMaterialBufferPacking()
    {
        var layout = new AnimeStudio.Endfield.Cli.HgShaderParameters.Buffer("UnityPerMaterial", 48,
            [new("_Scalar", 0, 1, 1, 0, 0, 4), new("_Tex_ST", 0, 1, 4, 0, 0, 16), new("_Late", 0, 1, 1, 0, 0, 40)]);
        var values = new Dictionary<string, float[]> { ["_Scalar"] = [-1.5f], ["_Tex_ST"] = [2, 3, 0.25f, -0.5f] };
        var packed = AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Pack(layout, 2, values);
        float At(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(packed.Bytes.AsSpan(offset));
        Check(packed.Bytes.Length == 32 && At(0) == 0 && At(4) == -1.5f && At(24) == 0.25f && At(28) == -0.5f &&
            packed.Fields[2].Status == "outside_stage_extent", "Material buffer bytes must preserve field offsets and stage bounds");
        Check(packed.UnmappedZeroFill.Select(r => (r.ByteOffset, r.ByteLength)).SequenceEqual(new[] { (0, 4), (8, 8) }),
            "Unmapped spans must be reported separately from fields");
        var full = AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Pack(layout, 3, values);
        Check(full.UnmappedZeroFill.Select(r => (r.ByteOffset, r.ByteLength)).SequenceEqual(new[] { (0, 4), (8, 8), (32, 8), (44, 4) }),
            "A known missing field must not be counted as an unmapped span");
        Check(full.Fields[2].Status == "unresolved_zero_fill" && full.Bytes.AsSpan(40, 4).SequenceEqual(new byte[4]),
            "Missing material values must be explicitly recorded as diagnostic zero fills");
        var common = new AnimeStudio.Endfield.Cli.HgShaderCommonBuffers.Buffer("UnityPerMaterial", 2, 16, true,
            [new("_Tint", 10, 8, 0, 0, 2)], 0, 0);
        var merged = AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Supplement(layout, common);
        values["_Tint"] = [0.5f, 2f];
        var combined = AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Pack(merged.Layout, 2, values);
        Check(merged.Status == "inferred_streamed_plus_serialized_common" &&
            System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(combined.Bytes.AsSpan(8)) == 0.5f &&
            combined.UnmappedZeroFill.Select(r => (r.ByteOffset, r.ByteLength)).SequenceEqual(new[] { (0, 4) }),
            "Common fields must supplement streamed gaps and preserve the streamed buffer extent");
        var rejected = AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Supplement(layout,
            common with { Vectors = [common.Vectors[0], common.Vectors[0] with { Name = "_Conflict", Index = 4 }] });
        Check(rejected.Status == "conflicting_common_layout" && ReferenceEquals(rejected.Layout, layout),
            "An overlapping common field must reject the entire supplement");
        var overlap = layout with { Fields = [layout.Fields[0], layout.Fields[0] with { Name = "_Other" }] };
        try
        {
            AnimeStudio.Endfield.Cli.HgMaterialBufferPacking.Pack(overlap, 2, values);
            throw new Exception("Overlapping material buffer fields were accepted");
        }
        catch (InvalidDataException) { }
    }

    private static void TestProbeBufferNames()
    {
        const string input = "// cb0[0].z\ncbuffer cb0 : register(b0) { float4 cb0[2]; }\nfloat4 Read(int i) { return cb0[1] + cb0[0].xyxy + cb0[i]; }";
        var slot = new AnimeStudio.Endfield.Cli.HgProbeConstantBuffers.Slot("vertex", 0, 2, "EndfieldProbe_vertex_b0");
        string result = AnimeStudio.Endfield.Cli.HgProbeConstantBuffers.Rename(input, [slot], out var accesses);
        Check(accesses.Single().HasUnclassifiedAccess && accesses.Single().StaticByteOffsets.SequenceEqual(new[] { 0, 4, 16, 20, 24, 28 }),
            "Static access evidence must respect swizzles and ignore comments and declarations");
        Check(result.Contains("// cb0[0].z\ncbuffer EndfieldProbe_vertex_b0 : register(b0)") &&
            result.Contains("float4 EndfieldProbe_vertex_b0_rows[2]") && result.Contains("return EndfieldProbe_vertex_b0_rows[1]"),
            "Buffer and array symbols must be renamed without changing the register or comments");
        try
        {
            AnimeStudio.Endfield.Cli.HgProbeConstantBuffers.Rename(input, [slot with { Rows = 3 }]);
            throw new Exception("Mismatched native buffer declaration was accepted");
        }
        catch (InvalidDataException) { }
    }

    private static void TestShaderLabProbe()
    {
        const string vertex = "void main() {}";
        var materialState = new Dictionary<string, AnimeStudio.Endfield.Cli.ShaderPassScalarState.Value>
        {
            ["zTest"] = new("material_override", "_ZTest", 4),
            ["zWrite"] = new("material_override", "_ZWrite", 0),
            ["culling"] = new("material_override", "_CullMode", 2),
            ["rt0.srcBlend"] = new("literal", null, 1),
            ["rt0.destBlend"] = new("literal", null, 10),
            ["rt0.srcBlendAlpha"] = new("literal", null, 1),
            ["rt0.destBlendAlpha"] = new("literal", null, 0),
        };
        string withState = AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, vertex, materialState);
        Check(withState.Contains("ZTest LEqual\nZWrite Off\nCull Back\nBlend 0 One OneMinusSrcAlpha, One Zero\n"),
            "Probe should emit valid ShaderLab for resolved material state");
        materialState["zWrite"] = new("unknown_property", "_ZWrite", null);
        try
        {
            AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, vertex, materialState);
            throw new Exception("Unresolved material state was accepted");
        }
        catch (InvalidDataException) { }
        const string fragment = """
            Texture2D<float4> t1 : register(t1);
            SamplerState s0_s : register(s0);
            // s0_s should not be rewritten here.
            void main() { float4 p = t1.SampleLevel(s0_s, float2(0, 0), 0); }
            """;
        string Assemble(string pixel) => AnimeStudio.Endfield.Cli.HgShaderLabProbe.Assemble(vertex, pixel);
        string shader = Assemble(fragment);
        materialState["zWrite"] = new("literal", null, 0);
        string named = AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, fragment, materialState,
            [new(1, "_MainTex", "white")]);
        Check(named.Contains("_MainTex (\"_MainTex\", 2D) = \"white\"") &&
            named.Contains("Texture2D<float4> _MainTex : register(t1);") &&
            named.Contains("_MainTex.SampleLevel(sampler_MainTex,"),
            "Named texture probe must expose the property without changing its DXBC register");
        string explicitSampler = AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, fragment, materialState,
            [new(1, "_MainTex", "white")], new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride> { [0] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearRepeat });
        string mixedSampler = AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, fragment, materialState,
            samplerOverrides: new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride> { [0] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearRepeatUClampV });
        Check(mixedSampler.Contains("SamplerState EndfieldProbe_s0_linear_repeatU_clampV_sampler : register(s0);") &&
            mixedSampler.Contains("SampleLevel(EndfieldProbe_s0_linear_repeatU_clampV_sampler,"),
            "Mixed-axis override must preserve the original sampler register and update the sample call");
        Check(explicitSampler.Contains("SamplerState EndfieldProbe_s0_linear_repeat_sampler : register(s0);") &&
            explicitSampler.Contains("_MainTex.SampleLevel(EndfieldProbe_s0_linear_repeat_sampler,") &&
            explicitSampler.Contains("// s0_s should not be rewritten here."), "Explicit sampler must preserve register and comments");
        try
        {
            AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(vertex, fragment, materialState,
                samplerOverrides: new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride> { [1] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearRepeatUClampV });
            throw new Exception("An absent sampler override was accepted");
        }
        catch (InvalidDataException) { }
        Check(shader.Contains("SHADER_STAGE_VERTEX") && shader.Contains("SHADER_STAGE_FRAGMENT") &&
            shader.Contains("SamplerState samplert1 : register(s0);") && shader.Contains("SampleLevel(samplert1,") &&
            shader.Contains("// s0_s should not be rewritten here."), "Probe must preserve register, stages and comments");
        var comparisonOverrides = new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
        { [0] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearClampCompare };
        string WithComparison(string pixel) => AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(
            vertex, pixel, materialState, samplerOverrides: comparisonOverrides);
        string comparisonSource = fragment.Replace("SamplerState", "SamplerComparisonState").Replace("SampleLevel", "SampleCmpLevelZero");
        string comparisonShader = WithComparison(comparisonSource);
        Check(comparisonShader.Contains("SamplerComparisonState EndfieldProbe_s0_linear_clamp_compare_sampler : register(s0);") &&
            comparisonShader.Contains("t1.SampleCmpLevelZero(EndfieldProbe_s0_linear_clamp_compare_sampler,"),
            "Comparison override must preserve the resource, sampler register and comparison operation");
        try { Assemble(comparisonSource); throw new Exception("Implicit comparison sampler accepted"); }
        catch (InvalidDataException) { }
        foreach (string unsupportedComparison in new[]
        {
            fragment,
            comparisonSource.Replace("SampleCmpLevelZero", "Sample"),
            comparisonSource.Replace("Texture2D", "Texture2DArray"),
            comparisonSource.Replace("register(t1)", "register(t2)"),
        })
        {
            try { WithComparison(unsupportedComparison); throw new Exception("Unsupported comparison sampler accepted"); }
            catch (InvalidDataException) { }
        }
        const string secondTexture = "Texture2D<float4> t2 : register(t2);\n";
        string shared = secondTexture + fragment.Replace("float4 p =", "t2.Sample(s0_s, float2(0, 0)); float4 p =");
        string WithExplicitSampler(string pixel) => AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(
            vertex, pixel, materialState, samplerOverrides: new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
            { [0] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearRepeat });
        string explicitShared = WithExplicitSampler(shared);
        Check(explicitShared.Contains("t2.Sample(EndfieldProbe_s0_linear_repeat_sampler,") &&
            explicitShared.Contains("t1.SampleLevel(EndfieldProbe_s0_linear_repeat_sampler,") &&
            explicitShared.Contains("SamplerState EndfieldProbe_s0_linear_repeat_sampler : register(s0);"),
            "A shared sampler may be explicitly configured without cloning its register");
        string explicitClamp = AnimeStudio.Endfield.Cli.HgShaderLabProbe.AssembleWithMaterialState(
            vertex, shared, materialState, samplerOverrides: new Dictionary<int, AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride>
            { [0] = AnimeStudio.Endfield.Cli.HgShaderLabProbe.SamplerOverride.LinearClamp });
        Check(explicitClamp.Contains("t2.Sample(EndfieldProbe_s0_linear_clamp_sampler,") &&
            explicitClamp.Contains("t1.SampleLevel(EndfieldProbe_s0_linear_clamp_sampler,") &&
            explicitClamp.Contains("SamplerState EndfieldProbe_s0_linear_clamp_sampler : register(s0);"),
            "A shared ordinary clamp sampler must preserve its register and all known calls");
        foreach (string unsupportedOverride in new[]
        {
            shared.Replace(secondTexture, ""),
            shared.Replace("float4 p =", "UseSampler(s0_s); float4 p ="),
            shared.Replace("SamplerState", "SamplerComparisonState"),
        })
        {
            try { WithExplicitSampler(unsupportedOverride); throw new Exception("Explicit override accepted an unsupported use"); }
            catch (InvalidDataException) { }
        }
        foreach (string unsupported in new[]
        {
            shared,
            fragment.Replace("Texture2D<float4> t1 : register(t1);", ""),
            fragment.Replace("SamplerState", "SamplerComparisonState"),
            fragment.Replace("register(s0)", "register(s1)"),
            fragment.Replace("// s0_s", "float samplert1; // s0_s"),
            fragment.Replace("void main()", "void other()"),
        })
        {
            try { Assemble(unsupported); throw new Exception("Invalid compile probe source was accepted"); }
            catch (InvalidDataException) { }
        }
    }

    private static void TestHgBlob()
    {
        byte[] Fixture(int markerVersion = 1, int segment = 0, int rangeLength = 8, int streamSize = 8)
        {
            using var memory = new MemoryStream();
            using var writer = new BinaryWriter(memory, Encoding.UTF8, true);
            writer.Write(600); writer.Write(8); writer.Write(Encoding.ASCII.GetBytes("HGSCLRU")); writer.Write((byte)markerVersion);
            void Array2(uint value) { writer.Write(1); writer.Write(1); writer.Write(value); }
            Array2(0); Array2(8); Array2(16);
            writer.Write(1); writer.Write(0); writer.Write(1);
            writer.Write(2); writer.Write(rangeLength); writer.Write(segment);
            writer.Write(0L); writer.Write(streamSize);
            var path = Encoding.UTF8.GetBytes("test.resS"); writer.Write(path.Length); writer.Write(path);
            while ((memory.Position & 3) != 0) writer.Write((byte)0);
            return memory.ToArray();
        }
        AS.SubShaderBlob Parse(byte[] bytes)
        {
            var file = (AS.SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(AS.SerializedFile));
            file.version = [2021, 3, 34, 0];
            file.header = new AS.SerializedFileHeader { m_Version = AS.SerializedFileFormatVersion.LargeFilesSupport };
            using var stream = new MemoryStream(bytes);
            using var reader = new AS.EndianBinaryReader(stream, AS.EndianType.LittleEndian);
            var info = new AS.ObjectInfo { byteStart = 0, byteSize = (uint)bytes.Length };
            var obj = new AS.ObjectReader(reader, file, info, new AS.Game(AS.GameType.ArknightsEndfield, "fixture"));
            return new AS.SubShaderBlob(obj);
        }
        var blob = Parse(Fixture());
        Check(blob.m_HgPlatforms[0].ranges[0].offset == 2 && blob.m_HgStreamData.path == "test.resS" && blob.m_HgStreamData.size == 8,
            "HGSCLRU range and external resource must be parsed");
        void Reject(byte[] bytes)
        {
            try { Parse(bytes); throw new Exception("Malformed HGSCLRU was accepted"); }
            catch (InvalidDataException) { }
            catch (EndOfStreamException) { }
        }
        Reject(Fixture(markerVersion: 2)); Reject(Fixture(segment: 1)); Reject(Fixture(rangeLength: 15)); Reject(Fixture(streamSize: 7));
        Reject(Fixture()[..60]);
    }

    internal static void TestInstalledSegments(string metadataPath, string resourcePath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(metadataPath));
        var json = doc.RootElement.GetProperty("subshader_blobs")[0];
        var blob = (AS.SubShaderBlob)RuntimeHelpers.GetUninitializedObject(typeof(AS.SubShaderBlob));
        blob.m_Offsets = JsonSerializer.Deserialize<uint[][]>(json.GetProperty("offsets"))!;
        blob.m_CompressedLengths = JsonSerializer.Deserialize<uint[][]>(json.GetProperty("compressed_lengths"))!;
        blob.m_DecompressedLengths = JsonSerializer.Deserialize<uint[][]>(json.GetProperty("decompressed_lengths"))!;
        blob.m_HgPlatforms = JsonSerializer.Deserialize<AS.HgShaderPlatform[]>(json.GetProperty("program_ranges"), CliProgram.OriginalJson)!;
        var resource = json.GetProperty("resource");
        blob.m_HgStreamData = (AS.StreamingInfo)RuntimeHelpers.GetUninitializedObject(typeof(AS.StreamingInfo));
        blob.m_HgStreamData.offset = resource.GetProperty("offset").GetInt64();
        blob.m_HgStreamData.size = resource.GetProperty("size").GetUInt32();
        blob.m_HgStreamData.path = resource.GetProperty("path").GetString()!;
        using var stream = File.OpenRead(resourcePath);
        int records = 0, dxbc = 0, spirv = 0, opaque = 0;
        AnimeStudio.Endfield.Cli.HgShaderSegments.Read(blob, stream, 128L * 1024 * 1024, (platform, index, range, data) =>
        {
            records++;
            var record = AnimeStudio.Endfield.Cli.HgShaderRecord.Parse(data);
            if (record.Kind == AnimeStudio.Endfield.Cli.HgShaderRecord.D3D11) dxbc += record.Snippets.Count;
            else if (record.Kind == AnimeStudio.Endfield.Cli.HgShaderRecord.SpirV) spirv += record.Snippets.Count;
            else opaque++;
        });
        Check(records > 0 && dxbc > 0 && spirv > 0, "Installed sample must expose parsed DXBC and SMOL-V shader records");
        Console.WriteLine($"PASS: installed HGSCLRU records={records}, DXBC snippets={dxbc}, SMOL-V snippets={spirv}, opaque={opaque}");
    }

    private static void TestHgParameters()
    {
        byte[] Fixture()
        {
            using var memory = new MemoryStream();
            using var writer = new BinaryWriter(memory, Encoding.UTF8, true);
            void Name(string value)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes);
                while ((memory.Position & 3) != 0) writer.Write((byte)0);
            }
            writer.Write(0x0c11ffe2); writer.Write(6); writer.Write(new byte[16]);
            Name("Globals"); writer.Write(64); writer.Write(1);
            Name("_Color"); writer.Write(1); writer.Write(1); writer.Write(4); writer.Write(0); writer.Write(0); writer.Write(16);
            writer.Write(0); // struct count
            writer.Write(1); Name("_MainTex"); writer.Write(0); writer.Write(1); writer.Write(2); writer.Write(3);
            writer.Write(1); Name("PerMaterial"); writer.Write(1); writer.Write(1); writer.Write(4);
            Name("_MainTex"); writer.Write(4); writer.Write(2); writer.Write(unchecked((int)0xff00ff00)); writer.Write(42);
            return memory.ToArray();
        }
        byte[] bytes = Fixture();
        var parsed = AnimeStudio.Endfield.Cli.HgShaderParameters.TryParse(bytes);
        Check(parsed is not null && parsed.Sets.Single().Bindings.Single().Name == "_MainTex" &&
            parsed.Buffers.Single().Fields.Single().ByteOffset == 16 && parsed.ResourceOffset.HasValue &&
            parsed.Resources.Single().Name == "_MainTex" && parsed.Resources.Single().Kind == 0 &&
            parsed.Resources.Single().Words.SequenceEqual(new uint[] { 1, 2, 3 }),
            "Parameter record must retain uniquely parsed descriptors, buffers and offsets");
        Check(AnimeStudio.Endfield.Cli.HgShaderParameters.TryParse(bytes[..^4]) is null, "Truncated descriptors must not produce a guessed match");
        byte[] broken = (byte[])bytes.Clone(); BitConverter.GetBytes(-1).CopyTo(broken, 24);
        var incomplete = AnimeStudio.Endfield.Cli.HgShaderParameters.TryParse(broken);
        Check(incomplete is not null && incomplete.ResourceOffset is null && incomplete.Buffers.Count == 0 && incomplete.Resources.Count == 0,
            "Invalid buffer data must not invalidate an independently exact descriptor table or invent buffers");
    }

    private static void TestPassScalarState()
    {
        T Fake<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        AS.SerializedShaderFloatValue Field(string name, float value)
        {
            var field = Fake<AS.SerializedShaderFloatValue>(); field.name = name; field.val = value; return field;
        }
        var state = Fake<AS.SerializedShaderState>();
        state.zWrite = Field("_ZWrite", 0);
        state.zTest = Field("", 4);
        state.culling = Field("_Unknown", 0);
        var property = Fake<AS.SerializedProperty>();
        property.m_Name = "_ZWrite"; property.m_Type = AS.SerializedPropertyType.Float; property.m_DefValue = [1];
        var material = Fake<AS.UnityPropertySheet>();
        material.m_Floats = [new("_ZWrite", 0)];
        var defaults = AnimeStudio.Endfield.Cli.ShaderPassScalarState.Resolve(state, [property]);
        var resolved = AnimeStudio.Endfield.Cli.ShaderPassScalarState.Resolve(state, [property], material);
        Check(defaults["zWrite"] is { Status: "shader_default", Number: 1 } &&
            resolved["zWrite"] is { Status: "material_override", Number: 0 } &&
            resolved["zTest"] is { Status: "literal", Number: 4 } &&
            resolved["culling"] is { Status: "unknown_property", Number: null },
            "State resolution must distinguish a property default, an override, a literal and a missing value");
        material.m_Floats.Add(new("_ZWrite", 1));
        Check(AnimeStudio.Endfield.Cli.ShaderPassScalarState.Resolve(state, [property], material)["zWrite"]
            is { Status: "ambiguous_override", Number: null }, "Conflicting material values must not resolve");
    }

    private static void TestMaterialProbeInput()
    {
        const long shaderId = 9007199254740993;
        var program = new AnimeStudio.Endfield.Cli.HgShaderProgram.Program(0, 12, ["_TEX", "HG_ENABLE_MV"], []);
        var reference = new AnimeStudio.Endfield.Cli.HgShaderIndex.Variant(0, 600, 0, "vertex", 3, 0, 12, 5, 33, [0]);
        const string sidecar = """
            {"type":"Material","id":{"SerializedFile":"material.assets","PathId":"9"},"name":"Fixture",
             "details":{"shader":{"Target":{"SerializedFile":"shader.assets","PathId":"9007199254740993"}},
             "m_ValidKeywords":["_TEX"],"scalar_pass_states":[{"subshader":0,"lod":600,"pass":0,
             "values":{"zWrite":{"Status":"material_override","Property":"_ZWrite","Number":0}}}]}}
            """;
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, sidecar);
            var input = AnimeStudio.Endfield.Cli.HgMaterialProbeInput.Read(path, "shader.assets", shaderId, program, [reference]);
            Check(input.PathId == "9" && input.State["zWrite"] is { Status: "material_override", Number: 0 },
                "Explicit sidecar must preserve material identity and resolved state");
            void Reject(string file, long id, AnimeStudio.Endfield.Cli.HgShaderProgram.Program pair,
                params AnimeStudio.Endfield.Cli.HgShaderIndex.Variant[] references)
            {
                try
                {
                    AnimeStudio.Endfield.Cli.HgMaterialProbeInput.Read(path, file, id, pair, references);
                    throw new Exception("Unrelated or ambiguous material sidecar was accepted");
                }
                catch (InvalidDataException) { }
            }
            Reject("other.assets", shaderId, program, reference);
            Reject("shader.assets", shaderId - 1, program, reference);
            Reject("shader.assets", shaderId, program with { Keywords = [] }, reference);
            Reject("shader.assets", shaderId, program, reference with { Lod = 300 });
            Reject("shader.assets", shaderId, program, reference, reference with { Pass = 1 });
        }
        finally { File.Delete(path); }
    }

    private static void TestMaterialVariantCandidates()
    {
        string[] names = ["_TEX", "HG_ENABLE_MV", "_FOG"];
        var row = new AnimeStudio.Endfield.Cli.HgShaderIndex.Variant(0, 600, 0, "vertex", 3, 0, 12, 5, 33, [0, 1]);
        var tied = row with { BlobIndex = 13, KeywordIndices = [0, 2] };
        var exact = row with { BlobIndex = 14, KeywordIndices = [0] };
        var result = AnimeStudio.Endfield.Cli.HgMaterialVariants.Compare(names,
            [row, tied, exact with { GpuType = 25 }], ["_TEX"]).Single();
        Check(result.Status == "requires_extra_keywords" && result.Candidates.Length == 2 &&
            result.Candidates[0].ExtraKeywords.SequenceEqual(["HG_ENABLE_MV"]), "Do not discard tied candidates or use another GPU type");
        result = AnimeStudio.Endfield.Cli.HgMaterialVariants.Compare(names, [row, exact], ["_TEX"]).Single();
        Check(result.Status == "exact_keyword_set" && result.Candidates.Single().Variant.BlobIndex == 14, "Exact set ranks first");
        result = AnimeStudio.Endfield.Cli.HgMaterialVariants.Compare(names, [row, tied with { KeywordIndices = [5] }], ["_TEX"]).Single();
        Check(result.Status == "incomplete_keyword_table" && result.InvalidRows == 1, "Invalid indices must remain visible");
    }

    private static void TestHgVariantIndex()
    {
        T Fake<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        var shader = Fake<AS.Shader>();
        shader.m_ParsedForm = Fake<AS.SerializedShader>();
        var sub = Fake<AS.SerializedSubShader>(); sub.m_LOD = 600;
        var pass = Fake<AS.SerializedPass>();
        var program = Fake<AS.SerializedProgram>();
        var a = Fake<AS.SerializedPlayerSubProgram>(); a.m_BlobIndex = 7; a.m_KeywordIndices = [2, 4]; a.m_GpuProgramType = (AS.ShaderGpuProgramType)33;
        var b = Fake<AS.SerializedPlayerSubProgram>(); b.m_BlobIndex = 8; b.m_KeywordIndices = []; b.m_GpuProgramType = (AS.ShaderGpuProgramType)25;
        program.m_PlayerSubPrograms = [[], [a, b]]; program.m_ParameterBlobIndices = [[], [3, 4]];
        pass.progVertex = program; sub.m_Passes = [pass]; shader.m_ParsedForm.m_SubShaders = [sub];
        var rows = AnimeStudio.Endfield.Cli.HgShaderIndex.CollectVariants(shader);
        Check(rows.Count == 2 && rows[0].Group == 1 && rows[0].BlobIndex == 7 && rows[0].ParameterIndex == 3 &&
            rows[0].KeywordIndices.SequenceEqual(new ushort[] { 2, 4 }) && rows[0].SerializedStage == "vertex" && rows[1].GpuType == 25,
            "Variant index must retain exact groups, keywords, parameter and platform type without guessing");
        shader.platforms = [AS.ShaderCompilerPlatform.D3D11, AS.ShaderCompilerPlatform.Vulkan];
        var selected = new AnimeStudio.Endfield.Cli.HgShaderProgram.Program(0, 7, [], [new("DXBC", "fragment", [], "", null)]);
        var references = AnimeStudio.Endfield.Cli.HgShaderProgram.FindVariantReferences(shader, 600, selected);
        Check(references.Length == 1 && references[0].BlobIndex == 7 && references[0].SerializedStage == "vertex",
            "Program reference must preserve serialized stage even if actual bytecode is fragment");
        Check(AnimeStudio.Endfield.Cli.HgShaderProgram.FindVariantReferences(shader, 200, selected).Length == 0 &&
            AnimeStudio.Endfield.Cli.HgShaderProgram.FindVariantReferences(shader, 600, selected with { Platform = 1 }).Length == 0,
            "Program references must reject a different LOD or mismatched platform");
        pass.m_NameIndices = [new("_MainTex", 3), new("_AmbiguousA", 4), new("_AmbiguousB", 4)];
        program.m_CommonParameters = Fake<AS.SerializedProgramParameters>();
        var sampler = Fake<AS.SamplerParameter>(); sampler.sampler = 0x10001; sampler.bindPoint = 2;
        var texture = Fake<AS.TextureParameter>(); texture.m_NameIndex = 3; texture.m_Index = 7; texture.m_SamplerIndex = 2;
        var ambiguousTexture = Fake<AS.TextureParameter>(); ambiguousTexture.m_NameIndex = 4; ambiguousTexture.m_SamplerIndex = -1;
        program.m_CommonParameters.m_Samplers = [sampler];
        program.m_CommonParameters.m_TextureParams = [texture, ambiguousTexture];
        var scope = AnimeStudio.Endfield.Cli.HgShaderCommonBuffers.Collect(shader, references).Single();
        Check(scope.SerializedStage == "vertex" && scope.Samplers is [{ BindPoint: 2, PackedState: 0x10001 }] &&
            scope.Textures is [{ Name: "_MainTex", Index: 7, SamplerIndex: 2 }, { Name: null, NameIndex: 4, SamplerIndex: -1 }],
            "Common sampler and texture metadata must preserve raw values, serialized scope and ambiguous names");
        pass.m_State = Fake<AS.SerializedShaderState>();
        pass.m_State.zWrite = Fake<AS.SerializedShaderFloatValue>();
        pass.m_State.zWrite.name = "_ZWrite";
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Archive.Describe(shader, new(null, "unsupported", null)), CliProgram.OriginalJson));
        Check(json.RootElement.GetProperty("subshaders")[0].GetProperty("passes")[0].GetProperty("serialized_state")
            .GetProperty("zWrite").GetProperty("name").GetString() == "_ZWrite", "Pass metadata must retain a property-backed render state");
    }

    private static void TestHgRecords()
    {
        byte[] dxbc = new byte[48];
        "DXBC"u8.CopyTo(dxbc); BitConverter.GetBytes(dxbc.Length).CopyTo(dxbc, 24);
        BitConverter.GetBytes(1).CopyTo(dxbc, 28); BitConverter.GetBytes(36).CopyTo(dxbc, 32);
        "SHEX"u8.CopyTo(dxbc.AsSpan(36)); BitConverter.GetBytes(4).CopyTo(dxbc, 40);
        BitConverter.GetBytes(0x10050).CopyTo(dxbc, 44);
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, true))
        {
            writer.Write(0x0c11ffe2); writer.Write(33); writer.Write(new byte[16]); writer.Write(1);
            writer.Write(3); writer.Write(Encoding.ASCII.GetBytes("ABC")); writer.Write((byte)0);
            writer.Write(12 + dxbc.Length); writer.Write(0); writer.Write(12); writer.Write(dxbc.Length); writer.Write(dxbc);
        }
        byte[] record = memory.ToArray();
        var parsed = AnimeStudio.Endfield.Cli.HgShaderRecord.Parse(record);
        Check(parsed.Keywords.SequenceEqual(["ABC"]) && parsed.Snippets.Single().Stage == "vertex" &&
            parsed.Snippets.Single().Offset == 12, "Shader record must recover keywords and stage-specific DXBC bounds");
        using (var compressor = new ZstdSharp.Compressor())
        {
            byte[] packed = compressor.Wrap(record).ToArray();
            var info = (AS.StreamingInfo)RuntimeHelpers.GetUninitializedObject(typeof(AS.StreamingInfo)); info.path = "test.resS"; info.size = (uint)packed.Length;
            var blob = (AS.SubShaderBlob)RuntimeHelpers.GetUninitializedObject(typeof(AS.SubShaderBlob));
            blob.m_HgStreamData = info; blob.m_Offsets = [[0]]; blob.m_CompressedLengths = [[(uint)packed.Length]];
            blob.m_DecompressedLengths = [[(uint)record.Length]];
            blob.m_HgPlatforms = [new AS.HgShaderPlatform { ranges = [new AS.HgShaderRange { length = (uint)record.Length }] }];
            using var stream = new MemoryStream(packed);
            var extracted = AnimeStudio.Endfield.Cli.HgShaderProgram.Extract(blob, stream, 10000, 0, 0);
            Check(extracted.Keywords.SequenceEqual(["ABC"]) && extracted.Stages.Single().Bytes.SequenceEqual(dxbc) &&
                extracted.Stages.Single().StageName == "vertex", "Selected extraction must preserve exact GPU stage bytes and metadata");
            try { AnimeStudio.Endfield.Cli.HgShaderProgram.Extract(blob, stream, 10000, 1, 0); throw new Exception("Invalid selection accepted"); }
            catch (ArgumentOutOfRangeException) { }
        }
        void Reject(byte[] bytes)
        {
            try { AnimeStudio.Endfield.Cli.HgShaderRecord.Parse(bytes); throw new Exception("Malformed shader record was accepted"); }
            catch (InvalidDataException) { }
        }
        Reject(record[..30]);
        byte[] bad = (byte[])record.Clone(); BitConverter.GetBytes(int.MaxValue).CopyTo(bad, 28); Reject(bad);
        bad = (byte[])record.Clone(); BitConverter.GetBytes(5000).CopyTo(bad, parsed.PayloadOffset + 8); Reject(bad);
    }

    private static void TestHgSegments()
    {
        byte[] plain = Encoding.ASCII.GetBytes("prefix-record-suffix");
        using var compressor = new ZstdSharp.Compressor();
        byte[] compressed = compressor.Wrap(plain).ToArray();
        var streamInfo = (AS.StreamingInfo)RuntimeHelpers.GetUninitializedObject(typeof(AS.StreamingInfo));
        streamInfo.offset = 3;
        streamInfo.size = (uint)compressed.Length;
        streamInfo.path = "fixture.resS";
        var blob = (AS.SubShaderBlob)RuntimeHelpers.GetUninitializedObject(typeof(AS.SubShaderBlob));
        blob.m_HgStreamData = streamInfo;
        blob.m_Offsets = [[0]];
        blob.m_CompressedLengths = [[(uint)compressed.Length]];
        blob.m_DecompressedLengths = [[(uint)plain.Length]];
        blob.m_HgPlatforms = [new AS.HgShaderPlatform { ranges = [new AS.HgShaderRange { offset = 7, length = 6, segment = 0 }] }];
        using var source = new MemoryStream(new byte[3].Concat(compressed).ToArray());
        source.Position = 1;
        int visited = 0;
        AnimeStudio.Endfield.Cli.HgShaderSegments.Read(blob, source, 1024, (platform, index, range, data) =>
        {
            Check(platform == 0 && index == 0 && Encoding.ASCII.GetString(data) == "record", "Zstandard records must use segment-relative offsets");
            visited++;
        });
        Check(visited == 1 && source.Position == 1, "Segment reader must restore stream position");
        void Reject(Action action)
        {
            try { action(); throw new Exception("Invalid shader segment was accepted"); }
            catch (InvalidDataException) { }
        }
        Reject(() => AnimeStudio.Endfield.Cli.HgShaderSegments.Read(blob, source, 1, (_, _, _, _) => { }));
        blob.m_HgPlatforms[0].ranges[0].length = 100;
        Reject(() => AnimeStudio.Endfield.Cli.HgShaderSegments.Read(blob, source, 1024, (_, _, _, _) => { }));
        blob.m_HgPlatforms[0].ranges[0].length = 6;
        streamInfo.size++;
        Reject(() => AnimeStudio.Endfield.Cli.HgShaderSegments.Read(blob, source, 1024, (_, _, _, _) => { }));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
