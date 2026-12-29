Shader "Hidden/Anaglyph/Scan Coverage"
{
	Properties
	{
		_Opacity ("Opacity", Range(0, 1)) = 1
		_UnscannedColor ("Unscanned fallback", Color) = (0.53, 0.5, 1, 0.38)
	}

	SubShader
	{
		Tags { "RenderPipeline" = "UniversalPipeline" }
		ZWrite Off
		ZTest Always
		Cull Off
		Blend Off

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

		CBUFFER_START(UnityPerMaterial)
			half4 _UnscannedColor;
			half _Opacity;
		CBUFFER_END

		TEXTURE2D_ARRAY_FLOAT(_BlitTexture);
		float4 _BlitScaleBias;

		float2 CoverageUV(uint id)
		{
			return GetFullScreenTriangleTexCoord(id) * _BlitScaleBias.xy + _BlitScaleBias.zw;
		}

		half Coverage(float2 uv, float eye)
		{
			return SAMPLE_TEXTURE2D_ARRAY_LOD(_BlitTexture, sampler_PointClamp, uv, eye, 0).r;
		}
		ENDHLSL

		Pass
		{
			Name "ScanCoverage"
			Tags { "LightMode" = "ScanCoverage" }
			Cull Back

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing

			float4x4 _ScanCoverageVP[2];

			struct Attributes
			{
				float3 positionOS : POSITION;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings Vert(Attributes input)
			{
				Varyings output;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				float3 positionWS = TransformObjectToWorld(input.positionOS);
				output.positionCS = mul(_ScanCoverageVP[unity_StereoEyeIndex], float4(positionWS, 1));
				return output;
			}

			half Frag() : SV_Target { return 1; }
			ENDHLSL
		}

		Pass
		{
			Name "ScanMask"
			Tags { "LightMode" = "ScanMask" }

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex MaskVert
			#pragma fragment MaskFrag

			float _BlitTexArraySlice;

			float4 MaskVert(uint id : SV_VertexID, out float2 uv : TEXCOORD0) : SV_POSITION
			{
				uv = CoverageUV(id);
				return GetFullScreenTriangleVertexPosition(id);
			}

			half4 MaskFrag(float2 uv : TEXCOORD0) : SV_Target
			{
				return half4(0, 0, 0, Coverage(uv, _BlitTexArraySlice) * _Opacity);
			}
			ENDHLSL
		}

		Pass
		{
			Name "UnscannedBackground"
			Tags { "LightMode" = "UnscannedBackground" }
			Blend OneMinusDstAlpha One

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex BackgroundVert
			#pragma fragment BackgroundFrag
			#pragma multi_compile_instancing

			struct BackgroundInput
			{
				uint id : SV_VertexID;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float2 uv : TEXCOORD0;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings BackgroundVert(BackgroundInput input)
			{
				Varyings output;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				output.positionCS = GetFullScreenTriangleVertexPosition(input.id);
				output.uv = CoverageUV(input.id);
				return output;
			}

			half4 BackgroundFrag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				half alpha = _UnscannedColor.a * _Opacity * (1 - Coverage(input.uv, unity_StereoEyeIndex));
				return half4(_UnscannedColor.rgb * alpha, alpha);
			}
			ENDHLSL
		}
	}
}
