Shader "EndfieldStudio/Tests/MeshColor"
{
    SubShader
    {
        Pass
        {
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct Varyings { float4 position : SV_POSITION; float4 color : COLOR0; };
            Varyings vert(float3 pos : POSITION, float4 color : COLOR0, float4 uv : TEXCOORD4)
            {
                Varyings o;
                o.position = float4(pos, 1);
                o.color = float4(color.r, uv.xy, color.a);
                return o;
            }
            float4 frag(Varyings input) : SV_Target { return input.color; }
            ENDHLSL
        }
    }
}
