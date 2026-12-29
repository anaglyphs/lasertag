Shader "Anaglyph/Lasertag/Controller Occluder"
{
	Properties
	{
		[HideInInspector] _CameraLeft ("Left camera", 2D) = "black" {}
		[HideInInspector] _CameraRight ("Right camera", 2D) = "black" {}
		[HideInInspector] _HasPair ("Stereo pair available", Float) = 0
	}

	SubShader
	{
		// Draw after opaque geometry and immediately before world-space UI.
		Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent-1" }
		Pass
		{
			Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
			ZWrite On
			ZTest LEqual

			HLSLPROGRAM
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			TEXTURE2D(_CameraLeft);
			SAMPLER(sampler_CameraLeft);
			TEXTURE2D(_CameraRight);
			SAMPLER(sampler_CameraRight);
			CBUFFER_START(UnityPerMaterial)
				float4x4 _ModelToLens[2];
				float4 _Intrinsics[2];
				float _HasPair;
			CBUFFER_END

			struct Attributes
			{
				float3 positionOS : POSITION;
				float3 normalOS : NORMAL;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float3 lensPosition : TEXCOORD0;
				half3 lensNormal : TEXCOORD1;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings Vert(Attributes input)
			{
				Varyings output;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				output.positionCS = TransformObjectToHClip(input.positionOS);
				float4x4 modelToLens = _ModelToLens[unity_StereoEyeIndex];
				output.lensPosition = mul(modelToLens, float4(input.positionOS, 1)).xyz;
				output.lensNormal = mul((float3x3)modelToLens, input.normalOS);
				return output;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				// Transparent fragments still occlude the controller callouts.
				if (_HasPair == 0 || input.lensPosition.z <= 0) return 0;
				float4 k = _Intrinsics[unity_StereoEyeIndex];
				float2 uv = k.zw + k.xy * input.lensPosition.xy / input.lensPosition.z;
				float2 edge = min(uv, 1 - uv);
				float facing = dot(normalize(input.lensNormal), -normalize(input.lensPosition));
				half coverage = smoothstep(0.0, 0.25, facing) * saturate(min(edge.x, edge.y) * 64);
				UNITY_BRANCH if (unity_StereoEyeIndex == 0)
					return half4(SAMPLE_TEXTURE2D_LOD(_CameraLeft, sampler_CameraLeft, uv, 0).rgb, coverage);
				return half4(SAMPLE_TEXTURE2D_LOD(_CameraRight, sampler_CameraRight, uv, 0).rgb, coverage);
			}
			ENDHLSL
		}
	}
}
