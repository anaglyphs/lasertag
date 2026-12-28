Shader "Anaglyph/Lasertag/Laser"
{
	Properties
	{
		_Color ("Color", Color) = (1, 0, 0, 1)
		_CoreRadius ("Core Radius (fraction of mesh radius)", Range(0, 1)) = 0.05
		_GlowRadius ("Glow Radius (fraction of mesh radius)", Range(0, 0.95)) = 0.6
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent"
		}

		Pass
		{
			Tags
			{
				"LightMode" = "UniversalForward"
			}

			// each pixel has exactly one back face whether the eye is inside or
			// outside the proxy, and each eye may be on a different side of it.
			// frag does the depth test at the glow, not on this far side
			Cull Front
			ZTest LEqual
			ZWrite Off
			Blend One OneMinusSrcAlpha

			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "LaserExposure.hlsl"
			#include_with_pragmas "Assets/Anaglyph/XR/DepthKit/Occlusion/DepthKitEnvironmentOcclusion.hlsl"

			CBUFFER_START(UnityPerMaterial)
				half4 _Color;
				float _CoreRadius;
				float _GlowRadius;
			CBUFFER_END

			struct Attributes
			{
				float4 positionOS : POSITION;
				float3 normalOS : NORMAL;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionHCS : SV_POSITION;
				float3 viewVec : TEXCOORD0; // not normalized. P - O
				nointerpolation float4 dirLen : TEXCOORD1; // xyz = D, w = L
				nointerpolation float4 centerKernelSq : TEXCOORD2;
				nointerpolation float4 exposureAndInvBoundSq : TEXCOORD3;
				float3 occlusionUVAndW : TEXCOORD4;
				
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings vert(Attributes IN)
			{
				Varyings OUT;

				// also sets unity_StereoEyeIndex under single-pass instanced, which
				// _WorldSpaceCameraPos indexes, so it must run before reading O
				UNITY_SETUP_INSTANCE_ID(IN);
				// writes the SV_RenderTargetArrayIndex that UNITY_VERTEX_OUTPUT_STEREO
				// declares; d3d11 rejects the shader if it is left unwritten
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
				
				const float3 P = TransformObjectToWorld(IN.positionOS.xyz); // surface pos
				OUT.positionHCS = TransformWorldToHClip(P);

				const float4x4 M = UNITY_MATRIX_M; // laser transform
				const float3 centre = M._m03_m13_m23; // laser pos
				const float3 O = _WorldSpaceCameraPos; // camera pos
				const float3 D = normalize(M._m02_m12_m22); // laser direction
				const float R = length(M._m00_m10_m20) * 0.5f; // glow radius
				const float L = max(length(M._m02_m12_m22) - 2.0f * R, 0.0f); // length
				const float3 w = centre - O; // camera to laser center
				
				OUT.viewVec = float3(P - O);
				OUT.occlusionUVAndW = float3(agOcclusionUVTimesW(P), OUT.positionHCS.w);
				OUT.dirLen = float4(D.xyz, L);
				const GlowShape shape = MakeGlowShape(_CoreRadius, _GlowRadius, R, LineGlowProfilePower);
				OUT.centerKernelSq = float4(w, Sq(shape.kernelRadius));
				const float invBoundSq = rcp(Sq(R) + Sq(shape.kernelRadius));
				OUT.exposureAndInvBoundSq = float4(shape.exposure * LaserSpectrum(shape, _Color.rgb), invBoundSq);
				
				return OUT;
			}

			// w = laser centre - O, so s runs from -L/2 (tail) to +L/2 (head).
			// Point kernel 1/(r² + eps²)²: integrated along the view ray it is
			// π/(2 q^3/2) with q = h² + eps², so a line falls off as 1/h² sideways.
			// The softer 1/r² kernel only falls off as ln(L/h), which fills the
			// whole proxy instead of reading as a line.
			// Returns glow scaled so the centre of a long laser seen side-on is 1,
			// hMinSq is the squared distance to the segment at glowDist along the ray.
			float LaserGlow(float3 v, float3 w, float3 D, float L, float epsSq, out float hMinSq, out float glowDist)
			{
				float Dv = dot(D, v);
				float centerDist = dot(w, v);
				float3 wAcrossView = w - centerDist * v;
				float a = 1 - Dv * Dv;
				float b = 2 * dot(wAcrossView, D);
				float c0 = dot(wAcrossView, wAcrossView);
				float c = c0 + epsSq;
				// End-on, the nearest end is the first thing the ray meets.
				float sMin = a < 1e-4 ? -0.5 * L * sign(Dv) : clamp(-b / (2 * a), -0.5 * L, 0.5 * L);
				hMinSq = max(a * sMin * sMin + b * sMin + c0, 0);
				glowDist = max(centerDist + sMin * Dv, 0.001f);

				// ∫-L/2..L/2 ds / q^3/2, q = a s² + b s + c
				if (a < 1e-4)
					return 0.5 * epsSq * L * rsqrt(c) / c;

				float lineToRay = dot(w, cross(D, v));
				float delta = max(4 * (a * epsSq + lineToRay * lineToRay), 1e-20);
				float q0 = 0.25 * a * L * L - 0.5 * b * L + c;
				float q1 = 0.25 * a * L * L + 0.5 * b * L + c;
				float F0 = (-a * L + b) * rsqrt(q0);
				float F1 = ( a * L + b) * rsqrt(q1);
				return epsSq * (F1 - F0) / delta;
			}

			float ShareInFrontOfSurface(float surfaceToGlow, float widthSq, float boundFade)
			{
				// Normalize the fade so it ends where the ray leaves the glow radius.
				const float scaleSq = (Sq(surfaceToGlow) + widthSq) * boundFade;
				float t = saturate(1 - abs(surfaceToGlow) * rsqrt(max(scaleSq, 1e-12)));
				// The smaller share is (acos(x) - x sqrt(1 - x²)) / π, x = 1 - t.
				float tail = t * sqrt(t) * (0.60021088 - t * (0.08879007 + t * 0.01142081));
				return surfaceToGlow < 0 ? tail : 1 - tail;
			}

			half4 frag(Varyings IN, out float depth : SV_Depth) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				const float3 viewVec = IN.viewVec;
				const float3 v = normalize(viewVec);
				const float3 D = IN.dirLen.xyz;
				const float L = IN.dirLen.w;
				const float3 w = IN.centerKernelSq.xyz;
				const float epsSq = IN.centerKernelSq.w;
				float hMinSq, glowDist;
				float glow = LaserGlow(v, w, D, L, epsSq, hMinSq, glowDist);

				const float inverseW = rcp(IN.occlusionUVAndW.z);
				const float2 rayDepth = agRayDepthParams(IN.positionHCS.z, inverseW, IN.viewVec);
				depth = agDeviceDepthAtDistance(rayDepth, v, glowDist);
				const float widthSq = hMinSq + epsSq;
				const float boundFade = saturate(1 - widthSq * IN.exposureAndInvBoundSq.w);
				UNITY_BRANCH if (boundFade <= 0)
					return 0;
				const float bound = epsSq * IN.exposureAndInvBoundSq.w;
				glow *= epsSq * boundFade / max(epsSq * (1 - bound), 1e-6 * widthSq);

				const float envDist = agEnvDistanceOnRay(rayDepth, IN.occlusionUVAndW.xy * inverseW, v);
				glow *= ShareInFrontOfSurface(envDist - glowDist, widthSq, boundFade);

				return half4(1 - exp(-glow * IN.exposureAndInvBoundSq.rgb), 0);
			}
			
			ENDHLSL
		}
	}
}
