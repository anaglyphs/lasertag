Shader "Anaglyph/Lasertag/Controller Occluder"
{
	Properties
	{
		[HideInInspector] _CameraCrop ("Camera crop", 2D) = "black" {}
		[HideInInspector] _CropIntrinsics ("Crop intrinsics", Vector) = (0, 0, 0, 0)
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

			TEXTURE2D(_CameraCrop);
			SAMPLER(sampler_CameraCrop);
			CBUFFER_START(UnityPerMaterial)
				float4x4 _ModelToLens;
				float4 _CropIntrinsics;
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
				output.lensPosition = mul(_ModelToLens, float4(input.positionOS, 1)).xyz;
				output.lensNormal = mul((float3x3)_ModelToLens, input.normalOS);
				return output;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				// Transparent fragments still occlude the controller callouts.
				if (_CropIntrinsics.x <= 0 || input.lensPosition.z <= 0) return 0;
				float2 uv = _CropIntrinsics.zw + _CropIntrinsics.xy * input.lensPosition.xy / input.lensPosition.z;
				float2 edge = min(uv, 1 - uv);
				float facing = dot(normalize(input.lensNormal), -normalize(input.lensPosition));
				half coverage = smoothstep(0.0, 0.25, facing) * saturate(min(edge.x, edge.y) * 64);
				return half4(SAMPLE_TEXTURE2D(_CameraCrop, sampler_CameraCrop, uv).rgb, coverage);
			}
			ENDHLSL
		}
	}
}
