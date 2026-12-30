Shader "Anaglyph/Lasertag/Menu Scene Tint"
{
	SubShader
	{
		// Overlay sparks are part of the scene. The head fade and menu titles draw above it.
		Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Overlay+1" }
		Pass
		{
			Cull Off
			ZTest Always
			ZWrite Off
			Blend Zero SrcColor
			ColorMask RGB

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			CBUFFER_START(UnityPerMaterial)
				half4 _SceneTint;
			CBUFFER_END

			struct Attributes
			{
				uint vertexID : SV_VertexID;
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
				output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
				return output;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				return _SceneTint;
			}
			ENDHLSL
		}
	}
}
