Shader "Hidden/Anaglyph/EnvScanMask"
{
	// renders invisible mask renderers from the depth sensor's viewpoint.
	// writes each texel's nearest distance from the depth eye, so the scanner
	// can refuse to integrate anything at a greater distance
	SubShader
	{
		Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" }

		Pass
		{
			Name "EnvScanMask"
			Tags { "LightMode" = "EnvScanMask" }

			Cull Off
			ZTest Always
			ZWrite Off
			BlendOp Min
			Blend One One

			// Entries and exits cancel in any draw order, even across overlapping masks.
			Stencil
			{
				Comp Always
				PassFront DecrWrap
				PassBack IncrWrap
			}

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			// set by EnvScanner. the view projection is passed explicitly rather than
			// through unity's camera matrices, which belong to whichever camera last rendered
			float4x4 _EnvMaskViewProj; // GPU-adjusted depth sensor view projection
			float3 _EnvMaskEyePos;

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float3 worldPos : TEXCOORD0;
			};

			Varyings vert(float3 positionOS : POSITION)
			{
				Varyings output;
				output.worldPos = TransformObjectToWorld(positionOS);
				output.positionCS = mul(_EnvMaskViewProj, float4(output.worldPos, 1));
				// Every crossing in front of the eye counts, including those outside the depth range.
				output.positionCS.z = 0.5 * output.positionCS.w;
				return output;
			}

			float frag(Varyings input) : SV_Target
			{
				return distance(input.worldPos, _EnvMaskEyePos);
			}
			ENDHLSL
		}

		Pass
		{
			Name "InsideMask"
			Tags { "LightMode" = "InsideMask" }
			Cull Off
			ZTest Always
			ZWrite Off

			// An unmatched exit means the ray started inside a mask.
			Stencil
			{
				Ref 0
				Comp NotEqual
			}

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			float4 vert(uint vertexID : SV_VertexID) : SV_POSITION
			{
				return GetFullScreenTriangleVertexPosition(vertexID);
			}

			float frag() : SV_Target
			{
				return 0;
			}
			ENDHLSL
		}

		Pass
		{
			Name "Preview"
			Tags { "LightMode" = "SRPDefaultUnlit" }
			Cull Front
			ZWrite Off
			Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			struct Attributes
			{
				float3 positionOS : POSITION;
				float3 normalOS : NORMAL;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				half opacity : TEXCOORD0;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings vert(Attributes input)
			{
				Varyings output;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				float3 worldPos = TransformObjectToWorld(input.positionOS);
				float3 normal = TransformObjectToWorldNormal(input.normalOS);
				float facing = saturate(abs(dot(normal, GetWorldSpaceNormalizeViewDir(worldPos))));
				output.positionCS = TransformWorldToHClip(worldPos);
				output.opacity = lerp(0.7, 0.15, facing);
				return output;
			}

			half4 frag(Varyings input) : SV_Target
			{
				return half4(0, 0.85, 1, input.opacity);
			}
			ENDHLSL
		}
	}
}
