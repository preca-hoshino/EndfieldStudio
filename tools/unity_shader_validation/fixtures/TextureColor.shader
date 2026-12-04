Shader "EndfieldStudio/Tests/TextureColor"
{
    Properties { _MainTex ("Color input", 2D) = "white" {} }
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            float4 frag(v2f_img input) : SV_Target { return tex2D(_MainTex, input.uv); }
            ENDHLSL
        }
    }
}
