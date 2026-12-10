Shader "Anaglyph/Lasertag/Explosion Flame"
{
	Properties
	{
		_Brightness ("Brightness", Range(0, 20)) = 6
		_Whiteness ("White-Hot Core", Range(0, 2)) = 0.6
		_Turbulence ("Turbulence", Range(0, 2)) = 0.9
		_NoiseScale ("Noise Scale", Range(0.5, 8)) = 2.6
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent"
		}

		Pass
		{
			Tags
			{
				"LightMode" = "UniversalForward"
			}

			Cull Off
			ZTest LEqual
			ZWrite Off
			Blend One OneMinusSrcAlpha

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include_with_pragmas "Assets/Anaglyph/XR/DepthKit/Occlusion/DepthKitEnvironmentOcclusion.hlsl"

			// particle vertex streams: Position, Color, UV, AgePercent, StableRandom.x
			struct Attributes
			{
				float4 positionOS : POSITION;
				half4 color : COLOR;
				float4 uvAgeSeed : TEXCOORD0;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionHCS : SV_POSITION;
				float3 positionWS : TEXCOORD0;
				float4 quadAgeSeed : TEXCOORD1; // xy = -1..1 across the quad, z = age 0..1, w = seed
				half4 color : COLOR;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			CBUFFER_START(UnityPerMaterial)
				float _Brightness;
				float _Whiteness;
				float _Turbulence;
				float _NoiseScale;
			CBUFFER_END

			Varyings vert(Attributes IN)
			{
				Varyings OUT;

				UNITY_SETUP_INSTANCE_ID(IN);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

				OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
				OUT.positionHCS = TransformWorldToHClip(OUT.positionWS);
				OUT.quadAgeSeed = float4(IN.uvAgeSeed.xy * 2 - 1, IN.uvAgeSeed.zw);
				OUT.color = IN.color;

				return OUT;
			}

			float Hash(float2 p)
			{
				return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453);
			}

			float ValueNoise(float2 p)
			{
				const float2 i = floor(p);
				const float2 f = frac(p);
				const float2 u = f * f * (3 - 2 * f);
				return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), u.x),
					lerp(Hash(i + float2(0, 1)), Hash(i + float2(1, 1)), u.x), u.y);
			}

			half4 frag(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				const float2 q = IN.quadAgeSeed.xy;
				const float age = IN.quadAgeSeed.z;
				const float2 seedOffset = IN.quadAgeSeed.w * float2(53.1, 91.7);

				// licks of flame: the edge is pushed in and out by noise that churns as it ages
				const float2 p = q * _NoiseScale + seedOffset;
				const float n = ValueNoise(p + age * 3) * 0.65 + ValueNoise(p * 2.3 - age * 5) * 0.35;
				const float r = length(q) * (1 + _Turbulence * (n - 0.35));

				// burns out from the edge inward as it ages
				const float body = saturate(1 - r) * saturate(1 - r * age * 1.5);
				const float heat = body * body * (1 - age * age) * IN.color.a;

				float occlusion;
				agEnvOcclusion_float(IN.positionWS, occlusion);

				const float emission = heat * _Brightness * occlusion;
				const half3 spectrum = IN.color.rgb + _Whiteness * heat;
				return half4(1 - exp(-emission * spectrum), 0);
			}

			ENDHLSL
		}
	}
}
