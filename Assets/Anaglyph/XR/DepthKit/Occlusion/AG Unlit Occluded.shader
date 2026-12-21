// Flat color, faded where the scanned environment is in front of it. Alpha-blended by default;
// additive with Destination Blend at One and Source Alpha Blend at Zero, which leaves the target's
// alpha alone so passthrough behind is not darkened.
Shader "Anaglyph/AR Occlusion/AG Unlit Occluded"
{
	Properties
	{
		_BaseColor ("Color", Color) = (1, 1, 1, 1)
		[Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
		[Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Destination Blend", Float) = 10
		[Enum(UnityEngine.Rendering.BlendMode)] _SrcAlphaBlend ("Source Alpha Blend", Float) = 5
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent"
		}

		Pass
		{
			Tags { "LightMode" = "UniversalForward" }

			Cull [_Cull]
			ZWrite Off
			Blend SrcAlpha [_DstBlend], [_SrcAlphaBlend] [_DstBlend]

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma multi_compile_instancing

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include_with_pragmas "Assets/Anaglyph/XR/DepthKit/Occlusion/DepthKitEnvironmentOcclusion.hlsl"

			CBUFFER_START(UnityPerMaterial)
				half4 _BaseColor;
			CBUFFER_END

			struct Attributes
			{
				float4 positionOS : POSITION;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionHCS : SV_POSITION;
				float3 positionWS : TEXCOORD0;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings vert(Attributes IN)
			{
				Varyings OUT;
				UNITY_SETUP_INSTANCE_ID(IN);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

				OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
				OUT.positionHCS = TransformWorldToHClip(OUT.positionWS);
				return OUT;
			}

			half4 frag(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				float occlusion;
				agEnvOcclusion_float(IN.positionWS, occlusion);
				return half4(_BaseColor.rgb, _BaseColor.a * occlusion);
			}
			ENDHLSL
		}
	}
}
