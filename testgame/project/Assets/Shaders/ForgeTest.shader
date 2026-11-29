// Custom vertex/fragment shader with keywords, a cbuffer of mixed types, two textures and a GrabPass-free blend pass:
// what game-specific shaders look like to the converter.
Shader "Forge/Test"
{
    Properties
    {
        _MainTex ("Albedo", 2D) = "white" {}
        _Detail ("Detail", 2D) = "gray" {}
        _Tint ("Tint", Color) = (1, 0.6, 0.2, 1)
        _Wave ("Wave", Range(0, 1)) = 0.3
        [Toggle(FORGE_STRIPES)] _Stripes ("Stripes", Float) = 1
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #pragma shader_feature_local FORGE_STRIPES
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            sampler2D _MainTex, _Detail;
            float4 _MainTex_ST;
            fixed4 _Tint;
            float _Wave;
            float4x4 _Unused;
            struct appdata { float4 vertex : POSITION; float3 normal : NORMAL; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float3 n : TEXCOORD1; UNITY_FOG_COORDS(2) };
            v2f vert (appdata v)
            {
                UNITY_SETUP_INSTANCE_ID(v);
                v2f o;
                v.vertex.xyz += v.normal * sin(_Time.y * 2 + v.vertex.y * 6) * 0.05 * _Wave;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.n = UnityObjectToWorldNormal(v.normal);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }
            fixed4 frag (v2f i) : SV_Target
            {
                fixed4 c = tex2D(_MainTex, i.uv) * tex2D(_Detail, i.uv * 4) * 2 * _Tint;
                c.rgb *= 0.4 + 0.6 * saturate(dot(normalize(i.n), normalize(float3(0.3, 1, -0.4))));
            #ifdef FORGE_STRIPES
                c.rgb *= 0.75 + 0.25 * step(0.5, frac(i.uv.y * 8));
            #endif
                UNITY_APPLY_FOG(unity_FogColor, c);
                return c;
            }
            ENDCG
        }
    }
    Fallback "Diffuse"
}
