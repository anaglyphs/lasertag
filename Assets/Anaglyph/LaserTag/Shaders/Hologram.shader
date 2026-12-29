// A hologram lights only each pixel's nearest surface, so overlapping faces never stack.
// The first pass writes depth; the second adds color only where a fragment matches it.
// One material runs both passes per renderer, which only keeps a mesh from stacking on itself;
// across meshes, all depth must draw first: give a second material only the depth pass
// (Material.SetShaderPassEnabled) and an earlier queue. Queued after other transparents, since
// its depth would hide those drawn behind it.
Shader "Anaglyph/Lasertag/Hologram"
{
	Properties
	{
		_BaseColor ("Color (alpha scales brightness)", Color) = (0, 1, 1, 0.5)
		_Fill ("Fill", Range(0, 1)) = 1
		_Opacity ("Preview opacity (0 for pure additive)", Range(0, 1)) = 0
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent+50"
		}

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

		struct Attributes
		{
			float4 positionOS : POSITION;
			float3 normalOS : NORMAL;
			UNITY_VERTEX_INPUT_INSTANCE_ID
		};

		struct Varyings
		{
			float4 positionHCS : SV_POSITION;
			float3 positionWS : TEXCOORD0;
			float3 normalWS : TEXCOORD1;
			UNITY_VERTEX_OUTPUT_STEREO
		};

		CBUFFER_START(UnityPerMaterial)
			half4 _BaseColor;
			half _Fill;
			half _Opacity;
		CBUFFER_END

		// shared by both passes: the color pass's equal depth test needs identical positions
		Varyings vert(Attributes IN)
		{
			Varyings OUT;

			UNITY_SETUP_INSTANCE_ID(IN);
			UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

			OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
			OUT.positionHCS = TransformWorldToHClip(OUT.positionWS);
			OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);

			return OUT;
		}
		ENDHLSL

		Pass
		{
			Name "HologramDepth"
			// drawn before UniversalForward for the same renderer
			Tags { "LightMode" = "SRPDefaultUnlit" }

			Cull Back
			ZWrite On
			ZTest LEqual
			ColorMask 0

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			half4 frag(Varyings IN) : SV_Target
			{
				return 0;
			}
			ENDHLSL
		}

		Pass
		{
			Name "HologramColor"
			Tags { "LightMode" = "UniversalForward" }

			Cull Back
			ZWrite Off
			ZTest Equal
			Blend One OneMinusSrcAlpha

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			#include_with_pragmas "Assets/Anaglyph/XR/DepthKit/Occlusion/DepthKitEnvironmentOcclusion.hlsl"

			half4 frag(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				half intensity = _Fill * _BaseColor.a;
				if (_Opacity > 0)
				{
					half shade = 0.79h + 0.21h * dot(SafeNormalize(IN.normalWS), half3(0.36h, 0.8h, 0.48h));
					// Fade the 8 cm bands before they become too fine to resolve.
					float y = IN.positionWS.y * 12.5;
					float width = max(fwidth(y), 0.0001);
					float band = 1 - smoothstep(0.045 - width * 0.5, 0.045 + width * 0.5, abs(frac(y + 0.5) - 0.5));
					intensity *= shade + 0.2h * band * (1 - smoothstep(0.18, 0.48, width));
				}

				// faded here, not cut in the depth pass, or faces behind an occluded one would show
				float occlusion;
				agEnvOcclusion_float(IN.positionWS, occlusion);

				return half4(_BaseColor.rgb * intensity, _Opacity) * occlusion;
			}
			ENDHLSL
		}
	}
}
