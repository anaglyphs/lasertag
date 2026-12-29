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
				Varyings OUT = (Varyings)0;

				// also sets unity_StereoEyeIndex under single-pass instanced, which
				// _WorldSpaceCameraPos indexes, so it must run before reading O
				UNITY_SETUP_INSTANCE_ID(IN);
				// writes the SV_RenderTargetArrayIndex that UNITY_VERTEX_OUTPUT_STEREO
				// declares; d3d11 rejects the shader if it is left unwritten
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
				
				const float4x4 M = UNITY_MATRIX_M; // laser transform
				const float3 centre = M._m03_m13_m23; // laser pos
				const float3 O = _WorldSpaceCameraPos; // camera pos
				const float3 D = normalize(M._m02_m12_m22); // laser direction
				const float R = length(M._m00_m10_m20) * 0.5f; // glow radius
				const float L = max(length(M._m02_m12_m22) - 2.0f * R, 0.0f); // length
				// At zero length the exposure is zero, even with the eye inside the proxy.
				if (L == 0)
				{
					OUT.positionHCS = float4(2, 2, 0, 1);
					return OUT;
				}
				const float3 w = centre - O; // camera to laser center

				// The two cap equators sit at local Z = ±0.25. Their axial offsets
				// are packed at half scale so the transform bounds enclose the glow.
				const float capSide = IN.positionOS.z > 0 ? 1.0f : -1.0f;
				const float capOffset = (4.0f * IN.positionOS.z - capSide) * R;
				const float axialPosition = capSide * (0.5f * L) + capOffset;
				const float3 P = TransformObjectToWorld(float3(IN.positionOS.xy, 0)) + D * axialPosition;
				OUT.positionHCS = TransformWorldToHClip(P);
				OUT.viewVec = P - O;
				OUT.occlusionUVAndW = float3(agOcclusionUVTimesW(P), OUT.positionHCS.w);
				OUT.dirLen = float4(D.xyz, L);
				const GlowShape shape = MakeGlowShape(_CoreRadius, _GlowRadius, R, LineGlowProfilePower);
				OUT.centerKernelSq = float4(w, Sq(shape.kernelRadius));
				// A shot starts and drains at zero length. Fade the last kernel diameter.
				const float strength = saturate(0.5f * L / shape.kernelRadius);
				const float exposure = strength * shape.exposure / max(1 - shape.profileAtBound, 1e-6);
				const float invBoundSq = rcp(Sq(R) + Sq(shape.kernelRadius));
				OUT.exposureAndInvBoundSq = float4(exposure * LaserSpectrum(shape, _Color.rgb), invBoundSq);
				
				return OUT;
			}

			float ClosestLaserDistanceSq(float3 viewDir, float3 toCentre, float3 axis, float halfLength, out float glowDist)
			{
				const float alignment = dot(axis, viewDir);
				const float centreDist = dot(toCentre, viewDir);
				const float3 centreOffset = toCentre - centreDist * viewDir;
				const float3 axisOffset = axis - alignment * viewDir;
				const float axisOffsetSq = dot(axisOffset, axisOffset);

				// End-on, use the nearer end for occlusion.
				const float alongLaser = axisOffsetSq < 1e-4 ? -halfLength * sign(alignment)
					: clamp(-dot(centreOffset, axisOffset) / axisOffsetSq, -halfLength, halfLength);
				glowDist = max(centreDist + alongLaser * alignment, 0.001f);
				const float3 offset = centreOffset + alongLaser * axisOffset;
				return dot(offset, offset);
			}

			float ShareInFrontOfSurface(float surfaceToGlow, float widthSq, float boundFade)
			{
				// Normalize the fade so it ends where the ray leaves the glow radius.
				const float scaleSq = (Sq(surfaceToGlow) + widthSq) * boundFade;
				float t = saturate(1 - abs(surfaceToGlow) * rsqrt(max(scaleSq, 1e-12)));
				UNITY_BRANCH if (t == 0) return surfaceToGlow < 0 ? 0 : 1;
				// The smaller share is (acos(x) - x sqrt(1 - x²)) / π, x = 1 - t.
				float tail = t * sqrt(t) * (0.60021088 - t * (0.08879007 + t * 0.01142081));
				return surfaceToGlow < 0 ? tail : 1 - tail;
			}

			half4 frag(Varyings IN, out float depth : SV_Depth) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);

				const float3 viewDir = normalize(IN.viewVec);
				float glowDist;
				const float distanceSq = ClosestLaserDistanceSq(viewDir, IN.centerKernelSq.xyz,
					IN.dirLen.xyz, 0.5f * IN.dirLen.w, glowDist);

				const float kernelSq = IN.centerKernelSq.w;
				const float widthSq = distanceSq + kernelSq;
				const float boundFade = saturate(1 - widthSq * IN.exposureAndInvBoundSq.w);
				float glow = (kernelSq / widthSq) * boundFade;

				const float inverseW = rcp(IN.occlusionUVAndW.z);
				const float2 rayDepth = agRayDepthParams(IN.positionHCS.z, inverseW, IN.viewVec);
				depth = agDeviceDepthAtDistance(rayDepth, viewDir, glowDist);
				const float envDist = agEnvDistanceOnRay(rayDepth, IN.occlusionUVAndW.xy * inverseW, viewDir);
				glow *= ShareInFrontOfSurface(envDist - glowDist, widthSq, boundFade);

				return half4(1 - exp(-glow * IN.exposureAndInvBoundSq.rgb), 0);
			}
			
			ENDHLSL
		}
	}
}
