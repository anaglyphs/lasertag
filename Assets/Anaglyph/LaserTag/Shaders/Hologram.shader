// Additive hologram that lights only each pixel's nearest surface, so overlapping faces never
// stack. The first pass writes depth; the second adds color only where a fragment matches it.
// One material runs both passes per renderer, which only keeps a mesh from stacking on itself;
// across meshes, all depth must draw first: give a second material only the depth pass
// (Material.SetShaderPassEnabled) and an earlier queue. Queued after other transparents, since
// its depth would hide those drawn behind it.
Shader "Anaglyph/Lasertag/Hologram"
{
	Properties
	{
		_BaseColor ("Color (alpha scales brightness)", Color) = (0, 1, 1, 0.5)
		_Fill ("Fill", Range(0, 1)) = 0.15
		_Rim ("Rim", Range(0, 4)) = 1
		_RimPower ("Rim Power", Range(0.5, 8)) = 3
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
			half _Rim;
			half _RimPower;
		CBUFFER_END

		// shared by both passes: the color pass's equal depth test needs identical positions
		Varyings vert(Attributes IN)
		{
			Varyings OUT;

			// also sets unity_StereoEyeIndex, which _WorldSpaceCameraPos indexes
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
			Blend One One

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			#include_with_pragmas "Assets/Anaglyph/XR/DepthKit/Occlusion/DepthKitEnvironmentOcclusion.hlsl"

			half4 frag(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				float3 towardEye = normalize(_WorldSpaceCameraPos - IN.positionWS);
				half facing = saturate(abs(dot(normalize(IN.normalWS), towardEye)));
				half glow = _Fill + _Rim * pow(1 - facing, _RimPower);

				// faded here, not cut in the depth pass, or faces behind an occluded one would show
				float occlusion;
				agEnvOcclusion_float(IN.positionWS, occlusion);

				return half4(_BaseColor.rgb * (_BaseColor.a * glow * occlusion), 0);
			}
			ENDHLSL
		}
	}
}
