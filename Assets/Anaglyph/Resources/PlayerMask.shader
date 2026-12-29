Shader "Anaglyph/Player Mask"
{
	Properties
	{
		_MainTex ("Mask", 2D) = "black" {}
	}
	SubShader
	{
		Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" }
		Cull Off
		ZTest LEqual

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
		float4x4 agOcclusionVP[2];
		float3 _Center, _Right, _Down;
		half4 _Tint;
		TEXTURE2D(_MainTex);
		SAMPLER(sampler_MainTex);

		struct Attributes
		{
			uint vertexID : SV_VertexID;
			UNITY_VERTEX_INPUT_INSTANCE_ID
		};

		struct Varyings
		{
			float4 positionCS : SV_POSITION;
			float2 uv : TEXCOORD0;
			UNITY_VERTEX_OUTPUT_STEREO
		};

		Varyings Plane(Attributes input, bool depth)
		{
			Varyings output;
			UNITY_SETUP_INSTANCE_ID(input);
			UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
			uint id = input.vertexID;
			output.uv = float2(id == 1 || id == 2 || id == 4, id == 2 || id == 4 || id == 5);
			float3 world = _Center + (output.uv.x - 0.5) * _Right + (output.uv.y - 0.5) * _Down;
			output.positionCS = depth ? mul(agOcclusionVP[unity_StereoEyeIndex], float4(world, 1)) : TransformWorldToHClip(world);
			return output;
		}

		Varyings DepthVertex(Attributes input) { return Plane(input, true); }
		Varyings PreviewVertex(Attributes input) { return Plane(input, false); }

		half4 Fragment(Varyings input) : SV_Target
		{
			UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
			half coverage = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv).r;
			clip(coverage - 0.5);
			return half4(_Tint.rgb, _Tint.a * coverage);
		}
		ENDHLSL

		Pass
		{
			Tags { "LightMode" = "MaskedOcclusion" }
			ZWrite On
			ColorMask 0
			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex DepthVertex
			#pragma fragment Fragment
			ENDHLSL
		}
		Pass
		{
			Tags { "LightMode" = "SRPDefaultUnlit" }
			ZWrite Off
			Blend SrcAlpha OneMinusSrcAlpha
			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex PreviewVertex
			#pragma fragment Fragment
			ENDHLSL
		}
	}
}
