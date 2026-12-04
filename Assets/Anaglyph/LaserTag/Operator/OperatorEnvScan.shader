Shader "Anaglyph/Operator/EnvScan"
{
	Properties
	{
		_ShadowColor ("Shadow Color", Color) = (0.18, 0.18, 0.20, 1)
		_HighlightColor ("Highlight Color", Color) = (0.58, 0.58, 0.62, 1)
		_FocusPoint ("Focus Point", Vector) = (0, 0, 0, 0)
		_FocusRadius ("Focus Radius", Float) = 1.0
		_FocusFeather ("Focus Feather", Float) = 0.6
		_DepthMargin ("Depth Margin", Float) = 0.25
		_DepthFade ("Depth Fade", Float) = 0.35
		_MinOpacity ("Min Opacity", Range(0, 1)) = 0.0
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "TransparentCutout"
			"RenderPipeline" = "UniversalPipeline"
			"Queue" = "AlphaTest"
		}

		HLSLINCLUDE
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

		CBUFFER_START(UnityPerMaterial)
			half4 _ShadowColor;
			half4 _HighlightColor;
			float4 _FocusPoint;
			float _FocusRadius;
			float _FocusFeather;
			float _DepthMargin;
			float _DepthFade;
			float _MinOpacity;
		CBUFFER_END

		static const float bayer4x4[16] = {
			 0.0 / 16.0,  8.0 / 16.0,  2.0 / 16.0, 10.0 / 16.0,
			12.0 / 16.0,  4.0 / 16.0, 14.0 / 16.0,  6.0 / 16.0,
			 3.0 / 16.0, 11.0 / 16.0,  1.0 / 16.0,  9.0 / 16.0,
			15.0 / 16.0,  7.0 / 16.0, 13.0 / 16.0,  5.0 / 16.0
		};

		float BayerThreshold(float2 pixelPos)
		{
			uint2 p = uint2(pixelPos) & 3u;
			return bayer4x4[p.y * 4u + p.x] + (0.5 / 16.0);
		}

		void ApplyFocusDither(float3 positionWS, float2 pixelPos)
		{
			float3 toFocus = _FocusPoint.xyz - _WorldSpaceCameraPos;
			float focusDist = length(toFocus);
			if (focusDist <= 0.001)
				return;

			float3 focusDir = toFocus / focusDist;
			float3 toFrag = positionWS - _WorldSpaceCameraPos;
			float fragDepth = dot(toFrag, focusDir);

			// Only dither geometry strictly in front of the focus point.
			float cutoffDepth = focusDist - _DepthMargin;
			if (fragDepth <= 0.001 || fragDepth >= cutoffDepth)
				return;

			float inFront = smoothstep(cutoffDepth, cutoffDepth - max(_DepthFade, 0.001), fragDepth);

			// Perspective-projected circular distance at the focus plane:
			// stays a true circle on screen regardless of viewport rect or aspect ratio.
			float3 perp = toFrag - focusDir * fragDepth;
			float projectedRadius = (length(perp) / fragDepth) * focusDist;

			float outsideCircle = smoothstep(_FocusRadius, _FocusRadius + max(_FocusFeather, 0.001), projectedRadius);
			float cutout = inFront * (1.0 - outsideCircle);
			float visibility = lerp(1.0, _MinOpacity, cutout);

			clip(visibility - BayerThreshold(pixelPos));
		}
		ENDHLSL

		Pass
		{
			Name "UniversalForward"
			Tags
			{
				"LightMode" = "UniversalForward"
			}

			Cull Back
			ZWrite On

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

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

				OUT.positionHCS = TransformObjectToHClip(IN.positionOS.xyz);
				OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
				return OUT;
			}

			half4 frag(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
				ApplyFocusDither(IN.positionWS, IN.positionHCS.xy);

				float3 dp1 = ddx(IN.positionWS);
				float3 dp2 = ddy(IN.positionWS);
				float3 normalWS = normalize(cross(dp2, dp1));

				// Neutral architectural shading in greyscale so walls, floors, and corners read clearly.
				float3 keyDir = normalize(float3(0.35, 0.85, 0.4));
				float ndotl = dot(normalWS, keyDir) * 0.5 + 0.5;
				float up = normalWS.y * 0.5 + 0.5;
				float shade = lerp(ndotl, up, 0.35);

				half3 color = lerp(_ShadowColor.rgb, _HighlightColor.rgb, shade);
				return half4(color, 1.0);
			}
			ENDHLSL
		}

		Pass
		{
			Name "DepthOnly"
			Tags
			{
				"LightMode" = "DepthOnly"
			}

			Cull Back
			ZWrite On
			ColorMask R

			HLSLPROGRAM
			#pragma vertex vertDepth
			#pragma fragment fragDepth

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

			Varyings vertDepth(Attributes IN)
			{
				Varyings OUT;
				UNITY_SETUP_INSTANCE_ID(IN);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

				OUT.positionHCS = TransformObjectToHClip(IN.positionOS.xyz);
				OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
				return OUT;
			}

			half fragDepth(Varyings IN) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
				ApplyFocusDither(IN.positionWS, IN.positionHCS.xy);
				return 0;
			}
			ENDHLSL
		}
	}
}
