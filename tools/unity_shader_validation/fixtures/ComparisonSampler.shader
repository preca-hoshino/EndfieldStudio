Shader "EndfieldStudio/Diagnostics/ComparisonSampler" {
Properties { _MainTex ("Depth test values", 2D) = "white" {} }
SubShader { Pass {
    Cull Off ZWrite Off ZTest Always
    HLSLPROGRAM
    #pragma target 5.0
    #pragma only_renderers d3d11
    #pragma vertex vert
    #pragma fragment frag
    #include "UnityCG.cginc"
    Texture2D<float> _MainTex : register(t0);
    SamplerComparisonState probe_linear_clamp_compare_sampler : register(s2);
    float4 vert(float4 vertex : POSITION) : SV_Position { return UnityObjectToClipPos(vertex); }
    float4 frag(float4 position : SV_Position) : SV_Target {
        // Verify that the equality tests really see the intended depth endpoints.
        if (position.x < 2)
            return float4(_MainTex.Load(int3(0, 2, 0)) == 0 ? 0 : 1,
                          _MainTex.Load(int3(3, 2, 0)) == 1 ? 1 : 0, 0, 1);
        if (position.x >= 3 && position.x < 4)
            return float4(_MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(-0.125, 0.5), 0.5),
                          _MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(1.125, 0.5), 0.5), 0, 1);
        float passLow = _MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(0.5, 0.5), 0.25);
        float passHigh = _MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(0.5, 0.5), 0.75);
        // The split-depth fixture has exact endpoints at 0 and 1.
        float equalZero = _MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(0.125, 0.5), 0);
        float equalOne = _MainTex.SampleCmpLevelZero(probe_linear_clamp_compare_sampler, float2(0.875, 0.5), 1);
        return float4(passLow, passHigh, equalZero, equalOne);
    }
    ENDHLSL
}
Pass {
    Cull Off ZWrite On ZTest Always ColorMask 0
    HLSLPROGRAM
    #pragma target 5.0
    #pragma only_renderers d3d11
    #pragma vertex vert
    #pragma fragment depth
    #include "UnityCG.cginc"
    float4 vert(float4 vertex : POSITION) : SV_Position { return UnityObjectToClipPos(vertex); }
    float depth(float4 position : SV_Position) : SV_Depth { return position.x < 2 ? 0 : 1; }
    ENDHLSL
} }
}
