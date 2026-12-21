// Covers the whole view in _Color, passthrough included: the mesh's object-space x and y in [-0.5, 0.5] map to the screen's edges.
Shader "Anaglyph/Lasertag/Head Fade"
{
	Properties
	{
		_Color ("Color", Color) = (0, 0, 0, 0)
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "Queue" = "Overlay+100"
		}

		Pass
		{
			Tags
			{
				"LightMode" = "UniversalForward"
			}

			Cull Off
			ZWrite Off
			ZTest Always
			// alpha accumulates too, so the fade also hides passthrough composited beneath
			Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			struct Attributes
			{
				float4 positionOS : POSITION;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionHCS : SV_POSITION;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			CBUFFER_START(UnityPerMaterial)
				half4 _Color;
			CBUFFER_END

			Varyings vert(Attributes IN)
			{
				Varyings OUT;
				UNITY_SETUP_INSTANCE_ID(IN);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
				OUT.positionHCS = float4(IN.positionOS.xy * 2, UNITY_NEAR_CLIP_VALUE, 1);
				return OUT;
			}

			half4 frag(Varyings IN) : SV_Target
			{
				return _Color;
			}
			ENDHLSL
		}
	}
}
