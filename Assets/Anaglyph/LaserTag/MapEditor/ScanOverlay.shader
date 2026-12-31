Shader "Anaglyph/Lasertag/Scan Overlay"
{
	Properties
	{
		_Opacity ("Opacity", Range(0, 1)) = 1
		_UnscannedColor ("Unscanned fallback", Color) = (0.53, 0.5, 1, 0.38)
		_GridOpacity ("Grid opacity", Range(0, 1)) = 0.16
		_GridSpacing ("Grid spacing (m)", Range(0.1, 1)) = 0.25
		_Border ("Border opacity", Range(0, 1)) = 0.58
		_BorderWidth ("Border width (px)", Range(1, 6)) = 2.5
	}

	SubShader
	{
		Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry+450" }
		Cull Back
		ZWrite On
		ZTest LEqual
		Blend Off

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

		float4x4 _ScanBorderVP[2];
		float4 _ScanOutlineSize;

		CBUFFER_START(UnityPerMaterial)
			half4 _UnscannedColor;
			half _Opacity, _GridOpacity, _Border;
			float _GridSpacing, _BorderWidth;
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
			float3 positionWS : TEXCOORD0;
			float4 borderCS : TEXCOORD1;
			half3 gridWeights : TEXCOORD2;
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
			float3 normal = TransformObjectToWorldNormal(input.normalOS, false);
			float3 weights = normal * normal;
			weights *= weights;
			output.gridWeights = weights / max(weights.x + weights.y + weights.z, 1e-8);
			return output;
		}

		struct FullscreenInput
		{
			uint id : SV_VertexID;
			UNITY_VERTEX_INPUT_INSTANCE_ID
		};

		struct PositionVaryings
		{
			float4 positionCS : SV_POSITION;
			UNITY_VERTEX_OUTPUT_STEREO
		};

		PositionVaryings FullscreenVert(FullscreenInput input)
		{
			PositionVaryings output;
			UNITY_SETUP_INSTANCE_ID(input);
			UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
			output.positionCS = GetFullScreenTriangleVertexPosition(input.id);
			return output;
		}

		ENDHLSL

		Pass
		{
			Name "ScanBorderDepth"
			Tags { "LightMode" = "ScanBorderDepth" }
			ColorMask 0

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex BorderVert
			#pragma fragment Depth
			#pragma multi_compile_instancing

			PositionVaryings BorderVert(Attributes input)
			{
				PositionVaryings output;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
				float3 positionWS = TransformObjectToWorld(input.positionOS);
				output.positionCS = mul(_ScanBorderVP[unity_StereoEyeIndex], float4(positionWS, 1));
				return output;
			}

			half4 Depth() : SV_Target { return 0; }
			ENDHLSL
		}

		Pass
		{
			Name "ScanOverlay"
			Tags { "LightMode" = "UniversalForward" }

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing

			TEXTURE2D_X_HALF(_ScanOutline);

			half InsideBorder(float4 borderCS)
			{
				float2 uv = borderCS.xy / borderCS.w * 0.5 + 0.5;
				#if UNITY_UV_STARTS_AT_TOP
					uv.y = 1 - uv.y;
				#endif
				half4 coverage = SAMPLE_TEXTURE2D_X_LOD(_ScanOutline, sampler_PointClamp, uv, 0);
				float2 quadrant = frac(uv * _ScanOutlineSize.zw);
				half2 row = quadrant.y < 0.5 ? coverage.xy : coverage.zw;
				return quadrant.x < 0.5 ? row.x : row.y;
			}

			half SurfaceGrid(float3 positionWS, half3 weights)
			{
				float3 cell = positionWS / _GridSpacing;
				float3 pixel = max(fwidth(cell), 1e-5);
				float3 edge = abs(frac(cell + 0.5) - 0.5);
				half3 lines = saturate((0.975h - (half3)(edge / pixel)) / 0.75h);
				lines *= saturate((0.23h - (half3)pixel) / 0.13h);
				return dot(max(lines.yzx, lines.zxy), weights);
			}

			half4 Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				float3 p = input.positionWS;
				float range = distance(p, _WorldSpaceCameraPos);
				half visibility = smoothstep(0.18, 0.5, range) * (1 - 0.8 * smoothstep(4, 10, range));

				half grid = _GridOpacity * SurfaceGrid(p, input.gridWeights);
				half alpha = max(grid, _Border * InsideBorder(input.borderCS)) * visibility * _Opacity;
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
				half tintMask = depth == UNITY_RAW_FAR_CLIP_VALUE ? 1 : 1 - _Opacity;
				return half4(0, 0, 0, tintMask);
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
			#pragma vertex FullscreenVert
			#pragma fragment BackgroundFrag
			#pragma multi_compile_instancing

			half4 BackgroundFrag() : SV_Target
			{
				half alpha = _UnscannedColor.a * _Opacity;
				return half4(_UnscannedColor.rgb * alpha, alpha);
			}
			ENDHLSL
		}

		Pass
		{
			Name "ScanOutline"
			Tags { "LightMode" = "ScanOutline" }
			Cull Off
			ZWrite Off
			ZTest Always

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex FullscreenVert
			#pragma fragment OutlineFrag
			#pragma multi_compile_instancing

			TEXTURE2D_X_FLOAT(_BlitTexture);

			float ScanDepth(float2 uv)
			{
				return SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_PointClamp, uv, 0).r;
			}

			float2 DepthThresholds(float depth)
			{
				bool perspective = IsPerspectiveProjection();
				float eyeDepth = perspective ? LinearEyeDepth(depth, _ZBufferParams) : LinearDepthToEyeDepth(depth);
				float2 meters = max(0.04, 0.015 * eyeDepth) * float2(1, 2.5);
				if (!perspective) return meters / (_ProjectionParams.z - _ProjectionParams.y);
				return meters / (abs(_ZBufferParams.z) * eyeDepth * (eyeDepth + meters));
			}

			half4 EdgeCoverage(float2 uv, float2 offset, float center, float2 thresholds)
			{
				float2 dx = float2(offset.x, 0);
				float2 dy = float2(0, offset.y);
				float4 drop = float4(ScanDepth(uv - dx), ScanDepth(uv + dx),
					ScanDepth(uv - dy), ScanDepth(uv + dy)) - center;
				#if UNITY_REVERSED_Z
					drop = -drop;
				#endif
				// Raw depth varies linearly across a plane. Cancel its slope using the opposite sample.
				drop += min(drop.yxwz, 0);
				// RGBA holds the four pixels of a 2x2 block so a one-pixel line stays one pixel wide.
				return smoothstep(thresholds.x, thresholds.y, max(drop.xyxy, drop.zzww));
			}

			half4 OutlineFrag(PositionVaryings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				float2 texel = _ScanOutlineSize.xy;
				float2 uv = input.positionCS.xy * texel;
				float center = ScanDepth(uv);
				UNITY_BRANCH if (center == UNITY_RAW_FAR_CLIP_VALUE) return 0;

				float2 thresholds = DepthThresholds(center);
				float whole = floor(_BorderWidth * 0.5);
				half extra = _BorderWidth - whole * 2;
				half4 inner = 0;
				UNITY_BRANCH if (whole > 0) inner = EdgeCoverage(uv, whole * texel, center, thresholds);
				half4 outer = inner;
				UNITY_BRANCH if (extra > 0) outer = EdgeCoverage(uv, (whole + 1) * texel, center, thresholds);

				// The nearer side of each pixel pair reaches the next depth texel one pixel earlier.
				return max(lerp(inner, outer, saturate(extra)), lerp(inner.wzyx, outer.wzyx, saturate(extra - 1)));
			}
			ENDHLSL
		}
	}
}
