Shader "EndfieldStudio/Tests/ConstantBufferColor"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            CBUFFER_START(ProbeColors)
                float4 unusedRow;
                uint4 bits;
            CBUFFER_END
            float4 frag(v2f_img input) : SV_Target { return asfloat(bits); }
            ENDHLSL
        }
    }
}
