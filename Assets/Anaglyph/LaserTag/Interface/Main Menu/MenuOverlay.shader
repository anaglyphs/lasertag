Shader "Anaglyph/Lasertag/Menu Overlay"
{
	SubShader
	{
		Tags { "Queue" = "Overlay+101" "RenderType" = "Transparent" "isCustomUITKShader" = "true" }
		Pass
		{
			Cull Off
			ZTest Always
			ZWrite Off
			Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

			CGPROGRAM
			#pragma target 3.5
			#pragma vertex uie_std_vert
			#pragma fragment uie_std_frag
			#pragma multi_compile_instancing
			#pragma multi_compile_local _ _UIE_TEXTURE_SLOT_COUNT_1 _UIE_TEXTURE_SLOT_COUNT_2 _UIE_TEXTURE_SLOT_COUNT_4
			#include "Internal/UnityUIE.cginc"
			ENDCG
		}
	}
}
