// Copies a camera frame into the model's input texture and resizes it
// Project is in Linear color space so the GPU decodes sRGB textures to linear
// Shader re-encodes it to sRGB so the image isn't darkened
Shader "Hidden/HaloVision/SegmenterInput"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag

            #include "UnityCG.cginc"
            
            sampler2D _MainTex;

            float4 frag (v2f_img i) : SV_Target
            {
                float4 color = tex2D(_MainTex, i.uv);
            #if !defined(UNITY_COLORSPACE_GAMMA)
                color.rgb = LinearToGammaSpace(color.rgb);
            #endif
                return color;
            }
            ENDCG
        }
    }
}
