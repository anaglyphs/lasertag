Shader "Anaglyph/Lasertag/Scan Overlay"
{
	Properties
	{
		_Opacity ("Opacity", Range(0, 1)) = 1
		_UnscannedColor ("Unscanned fallback", Color) = (0.53, 0.5, 1, 0.38)
		_Contour ("Contour opacity", Range(0, 1)) = 0.32
		_Dots ("Dot opacity", Range(0, 1)) = 0.46
		_Border ("Border opacity", Range(0, 1)) = 0.58
		_BorderWidth ("Border width (px)", Range(1, 6)) = 2.5
		_Spacing ("Contour spacing (m)", Range(0.1, 0.5)) = 0.2
	}

	SubShader
	{
		// DepthKit gathers occluders from opaque UniversalForward passes.
		Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry+450" }
		Cull Back
		ZWrite On
		ZTest LEqual
		Blend Off

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

		float4x4 _ScanBorderVP[2];

		CBUFFER_START(UnityPerMaterial)
			half4 _UnscannedColor;
			half _Opacity, _Contour, _Dots, _Border;
			float _Spacing, _BorderWidth;
		CBUFFER_END

		struct Attributes
		{
			float3 positionOS : POSITION;
			UNITY_VERTEX_INPUT_INSTANCE_ID
		};

		struct Varyings
		{
			float4 positionCS : SV_POSITION;
			float3 positionWS : TEXCOORD0;
			float4 borderCS : TEXCOORD1;
			UNITY_VERTEX_OUTPUT_STEREO
		};

		Varyings Vert(Attributes input)
		{
			Varyings output;
			UNITY_SETUP_INSTANCE_ID(input);
			UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
			output.positionWS = TransformObjectToWorld(input.positionOS);
			output.positionCS = TransformWorldToHClip(output.positionWS);
			output.borderCS = mul(_ScanBorderVP[unity_StereoEyeIndex], float4(output.positionWS, 1));
			return output;
		}

		ENDHLSL

		Pass
		{
			Tags { "LightMode" = "ScanBorderDepth" }
			ColorMask 0

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex BorderVert
			#pragma fragment Depth
			#pragma multi_compile_instancing

			Varyings BorderVert(Attributes input)
			{
				Varyings output = Vert(input);
				output.positionCS = output.borderCS;
				return output;
			}

			half4 Depth() : SV_Target { return 0; }
			ENDHLSL
		}

		Pass
		{
			Tags { "LightMode" = "UniversalForward" }

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing

			TEXTURE2D_X_FLOAT(_ScanBorderDepth);

			float EyeDepth(float depth)
			{
				return IsPerspectiveProjection() ? LinearEyeDepth(depth, _ZBufferParams) : LinearDepthToEyeDepth(depth);
			}

			float ScanDepth(float2 uv)
			{
				float depth = SAMPLE_TEXTURE2D_X_LOD(_ScanBorderDepth, sampler_PointClamp, uv, 0).r;
				return EyeDepth(depth);
			}

			half InsideBorder(float4 borderCS)
			{
				float3 ndc = borderCS.xyz / borderCS.w;
				float2 uv = ndc.xy * 0.5 + 0.5;
				#if UNITY_UV_STARTS_AT_TOP
					uv.y = 1 - uv.y;
				#endif
				#if !UNITY_REVERSED_Z
					ndc.z = ndc.z * 0.5 + 0.5;
				#endif
				float2 stepUV = _BorderWidth / GetScaledScreenParams().xy;
				float center = EyeDepth(ndc.z);
				float farX = max(ScanDepth(uv + float2(stepUV.x, 0)), ScanDepth(uv - float2(stepUV.x, 0)));
				float farY = max(ScanDepth(uv + float2(0, stepUV.y)), ScanDepth(uv - float2(0, stepUV.y)));

				// Allow for the surface slope and half a texel of point-sampling error.
				float2 slope = abs(float2(ddx(center), ddy(center)));
				float2 drop = float2(farX, farY) - center - (_BorderWidth + 1) * slope;
				float threshold = max(0.04, 0.015 * center);
				return smoothstep(threshold, threshold * 2.5, max(drop.x, drop.y));
			}

			half4 Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				float3 p = input.positionWS;
				float range = distance(p, _WorldSpaceCameraPos);
				half visibility = smoothstep(0.18, 0.5, range) * (1 - 0.8 * smoothstep(4, 10, range));

				// World coordinates keep the pattern continuous across chunks and remeshing.
				float3 normal = normalize(cross(ddy(p), ddx(p)));
				half upright = 1 - smoothstep(0.55, 0.93, abs(normal.y));
				float height = abs(frac(p.y / _Spacing + 0.5) - 0.5) * _Spacing;
				float bandAA = max(0.001, 0.5 * fwidth(p.y));
				half band = 1 - smoothstep(0.004 - bandAA, 0.004 + bandAA, height);
				band *= saturate(0.006 / bandAA);

				float pitch = 2 * _Spacing;
				float2 cell = (frac(p.xz / pitch + 0.5) - 0.5) * pitch;
				float radius = length(cell);
				float dotAA = max(0.001, 0.5 * fwidth(radius));
				half spot = 1 - smoothstep(0.012 - dotAA, 0.012 + dotAA, radius);
				spot *= saturate(0.012 / dotAA);

				half pattern = lerp(_Dots * spot, _Contour * band, upright);
				half alpha = max(pattern, _Border * InsideBorder(input.borderCS)) * visibility * _Opacity;
				// Only the closest surface contributes premultiplied color to passthrough.
				return half4(alpha, alpha, alpha, alpha);
			}
			ENDHLSL
		}

		Pass
		{
			Name "ScanMask"
			Tags { "LightMode" = "ScanMask" }
			Cull Off
			ZWrite Off
			ZTest Always

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex MaskVert
			#pragma fragment MaskFrag

			TEXTURE2D_ARRAY_FLOAT(_BlitTexture);
			float4 _BlitScaleBias;
			float _BlitTexArraySlice;

			float4 MaskVert(uint id : SV_VertexID, out float2 uv : TEXCOORD0) : SV_POSITION
			{
				uv = GetFullScreenTriangleTexCoord(id) * _BlitScaleBias.xy + _BlitScaleBias.zw;
				return GetFullScreenTriangleVertexPosition(id);
			}

			half4 MaskFrag(float2 uv : TEXCOORD0) : SV_Target
			{
				float depth = SAMPLE_TEXTURE2D_ARRAY_LOD(_BlitTexture, sampler_PointClamp, uv, _BlitTexArraySlice, 0).r;
				return half4(0, 0, 0, depth == UNITY_RAW_FAR_CLIP_VALUE ? 0 : _Opacity);
			}
			ENDHLSL
		}

		Pass
		{
			Name "UnscannedBackground"
			Tags { "LightMode" = "UnscannedBackground" }
			Cull Off
			ZWrite Off
			ZTest Always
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

			Varyings BackgroundVert(BackgroundInput input)
			{
				Varyings output = (Varyings)0;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				output.positionCS = GetFullScreenTriangleVertexPosition(input.id);
				return output;
			}

			half4 BackgroundFrag() : SV_Target
			{
				half alpha = _UnscannedColor.a * _Opacity;
				return half4(_UnscannedColor.rgb * alpha, alpha);
			}
			ENDHLSL
		}
	}
}
