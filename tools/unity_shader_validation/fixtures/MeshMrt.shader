Shader "EndfieldStudio/Tests/MeshMrt"
{
    SubShader
    {
        Pass
        {
            Cull Off
            HLSLPROGRAM
            #pragma target 4.0
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float3 position : POSITION) : SV_POSITION { return float4(position, 1); }
            void frag(out float4 color : SV_Target0, out float4 secondary : SV_Target1)
            {
                color = float4(0.25, 0.5, 0.75, 1);
                secondary = float4(0.75, 0.25, 0.5, 1);
            }
            ENDHLSL
        }
    }
}
