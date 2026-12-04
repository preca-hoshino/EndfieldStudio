Shader "EndfieldStudio/Tests/StageBufferMesh"
{
    SubShader
    {
        Pass
        {
            Cull Off
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex vert
            #pragma fragment frag
            struct Varyings { float4 position : SV_POSITION; float2 color : TEXCOORD0; };
            #if defined(SHADER_STAGE_VERTEX)
            cbuffer EndfieldProbe_vertex_b0 : register(b0) { float4 vertexRows[1]; }
            Varyings vert(float3 position : POSITION)
            {
                Varyings o;
                o.position = float4(position, 1);
                o.color = vertexRows[0].xy;
                return o;
            }
            #elif defined(SHADER_STAGE_FRAGMENT)
            cbuffer EndfieldProbe_fragment_b0 : register(b0) { float4 fragmentRows[2]; }
            float4 frag(Varyings i) : SV_Target { return float4(i.color, fragmentRows[1].zw); }
            #endif
            ENDHLSL
        }
    }
}
