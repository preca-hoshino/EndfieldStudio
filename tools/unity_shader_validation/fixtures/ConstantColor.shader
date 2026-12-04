Shader "EndfieldStudio/Tests/ConstantColor"
{
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 vert(float4 position : POSITION) : SV_POSITION { return UnityObjectToClipPos(position); }
            float4 frag() : SV_Target { return float4(0.25, 0.5, 0.75, 1.0); }
            ENDHLSL
        }
    }
}
