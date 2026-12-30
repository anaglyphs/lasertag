Shader "Anaglyph/Lasertag/DepthLight"
{
	SubShader
	{
		Tags { "RenderPipeline" = "UniversalPipeline" }

		// Pass 0: lights the depth map at depth resolution, one slice per eye through
		// single-pass stereo, walking the Forward+ clusters of the eye that sees each texel
		Pass
		{
			Name "DepthLightIrradiance"
			ZWrite Off
			ZTest Always
			Cull Off

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing
			#pragma multi_compile _ _CLUSTER_LIGHT_LOOP
			#pragma multi_compile _ _LIGHT_LAYERS

			#define _RECEIVE_SHADOWS_OFF 1
			// No probe atlas in this pass, so ClusterNext can use a single word on mobile.
			#define _REFLECTION_PROBE_ATLAS_KEYWORD_DECLARED 1
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
			#include "Assets/Anaglyph/XR/DepthKit/DepthKit.hlsl"

			// the depth map's pose lags the render pose and the composite's guess at the
			// surface adds parallax, so texels just outside the eye can still be sampled
			#define CAMERA_UV_MARGIN 0.1

			float4x4 _DepthClipToWorld[2];
			float4x4 _DepthLightWorldToCameraClip[2];
			float2 _DepthLightTexelSize;
			float _DepthLightMaxLights;
			uint _EnvironmentRenderingLayers;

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

			#if USE_CLUSTER_LIGHT_LOOP
			#ifndef LoadZBin
			#define LoadZBin(index) Select4(asuint(urp_ZBins[(index) / 4]), (index) % 4)
			#define LoadTileWord(index) Select4(asuint(urp_Tiles[(index) / 4]), (index) % 4)
			#endif

			// ClusterInit for a pass outside the camera: it takes the view explicitly, where
			// ClusterInit reads the bound camera, stereo eye and foveation. Must track
			// Clustering.hlsl. cameraUV is y-up, matching TilingJob's rows
			ClusterIterator DepthLightClusterInit(float2 cameraUV, float viewZ, uint view)
			{
				ClusterIterator state = (ClusterIterator)0;

				uint2 tileCount = uint2(URP_FP_TILE_COUNT_X, URP_FP_TILE_COUNT / URP_FP_TILE_COUNT_X);
				uint2 tileCoord = min(uint2(saturate(cameraUV) * URP_FP_TILE_SCALE), tileCount - 1);
				uint tileIndex = tileCoord.y * URP_FP_TILE_COUNT_X + tileCoord.x + URP_FP_TILE_COUNT * view;
				state.tileWordsOffset = tileIndex * URP_FP_WORDS_PER_TILE;

				int zBin = (int)(log2(viewZ) * URP_FP_ZBIN_SCALE + URP_FP_ZBIN_OFFSET);
				uint zBinIndex = min((uint)max(zBin, 0), URP_FP_ZBIN_COUNT - 1) + URP_FP_ZBIN_COUNT * view;
				uint zBinOffset = zBinIndex * (2 + URP_FP_WORDS_PER_TILE);
				state.zBinWordsOffset = zBinOffset + 2;

				// header 0 spans the lights; header 1 would be the reflection probes
				uint header = LoadZBin(zBinOffset);
				#if MAX_LIGHTS_PER_TILE > 32 || CLUSTER_HAS_REFLECTION_PROBES
				state.entityIndexNextMax = header;
				#else
				if (URP_FP_WORDS_PER_TILE > 0)
				{
					state.tileMask =
						LoadTileWord(state.tileWordsOffset) & LoadZBin(state.zBinWordsOffset) &
						(0xFFFFFFFFu << (header & 0x1F)) & (0xFFFFFFFFu >> (31 - (header >> 16)));
				}
				#endif
				return state;
			}
			#endif

			half4 Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				#if !USE_CLUSTER_LIGHT_LOOP
				return 0;
				#else
				int eye = unity_StereoEyeIndex;
				int2 texel = int2(input.positionCS.xy);

				float depth = agDepthTex.Load(int4(texel, eye, 0));
				if (!agDepthIsKnown(depth)) return 0;

				float2 depthUV = (texel + 0.5) * _DepthLightTexelSize;
				float4 worldH = mul(_DepthClipToWorld[eye], agDepthNDCtoHCS(float3(depthUV, depth)));
				float3 positionWS = worldH.xyz / worldH.w;

				// w is the distance along the view axis, which is what the Z bins index
				float4 cameraClip = mul(_DepthLightWorldToCameraClip[eye], float4(positionWS, 1));
				if (!(cameraClip.w > 0)) return 0;
				float2 cameraUV = cameraClip.xy / cameraClip.w * 0.5 + 0.5;
				if (any(abs(cameraUV - 0.5) > 0.5 + CAMERA_UV_MARGIN)) return 0;

				ClusterIterator cluster = DepthLightClusterInit(cameraUV, cameraClip.w, (uint)eye);
				uint maxLights = (uint)_DepthLightMaxLights;
				uint lightIndex;
				UNITY_BRANCH if (maxLights == 0 || !ClusterNext(cluster, lightIndex)) return 0;

				float3 normalWS = agDepthNormalTex.Load(int4(texel, eye, 0)).xyz;
				if (!(dot(normalWS, normalWS) > 0)) return 0;
				normalWS = normalize(normalWS);

				half3 lighting = 0;
				uint evaluated = 0;
				[loop] do
				{
					lightIndex += URP_FP_DIRECTIONAL_LIGHTS_COUNT;
					#if defined(_LIGHT_LAYERS)
					if (!IsMatchingLightLayer(asuint(_AdditionalLightsLayerMasks[lightIndex]), _EnvironmentRenderingLayers)) continue;
					#endif

					Light light = GetAdditionalPerObjectLight(lightIndex, positionWS);
					lighting += LightingLambert(light.color * light.distanceAttenuation, light.direction, normalWS);
					evaluated++;
				}
				while (evaluated < maxLights && ClusterNext(cluster, lightIndex));
				return half4(lighting, 1);
				#endif
			}
			ENDHLSL
		}

		// One mask pixel covers 8x8 irradiance texels plus a one-texel border for bilinear filtering.
		Pass
		{
			Name "DepthLightCoverage"
			ZWrite Off
			ZTest Always
			Cull Off

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "Assets/Anaglyph/XR/DepthKit/DepthKit.hlsl"

			Texture2DArray<float4> _DepthLightIrradiance;
			float4 _DepthLightGrid; // xy: quad count, zw: quad size in depth UVs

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

			float Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
				// Irradiance is nonnegative, so one bilinear sample tests all four texels.
				float2 startUV = floor(input.positionCS.xy) * (0.5 * _DepthLightGrid.zw);
				float2 stepUV = _DepthLightGrid.zw / 8;
				float3 centre = _DepthLightIrradiance.SampleLevel(agBilinearClampSampler,
					float3(startUV + 2 * stepUV, unity_StereoEyeIndex), 0).rgb;
				UNITY_BRANCH if (any(centre > 0)) return 1;

				float3 peak = 0;
				[unroll] for (int y = 0; y < 5; y++)
				[unroll] for (int x = 0; x < 5; x++)
				{
					if (x == 2 && y == 2) continue;
					float2 uv = startUV + float2(x, y) * stepUV;
					peak = max(peak, _DepthLightIrradiance.SampleLevel(agBilinearClampSampler, float3(uv, unity_StereoEyeIndex), 0).rgb);
				}
				return any(peak > 0) ? 1 : 0;
			}
			ENDHLSL
		}

		// Blend under virtual content according to the passthrough still visible in each pixel.
		Pass
		{
			Name "DepthLightComposite"
			ZWrite Off
			ZTest Always
			Cull Off
			Blend OneMinusDstAlpha One
			ColorMask RGB

			HLSLPROGRAM
			#pragma target 4.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_instancing
			#include_with_pragmas "Packages/com.unity.render-pipelines.core/ShaderLibrary/FoveatedRenderingKeywords.hlsl"

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/FoveatedRendering.hlsl"
			#include "Assets/Anaglyph/XR/DepthKit/DepthKit.hlsl"

			Texture2DArray<half4> _DepthLightIrradiance;
			Texture2DArray<float> _DepthLightCoverage;
			float4 _DepthLightGrid;

			struct Attributes
			{
				uint vertexID : SV_VertexID;
				UNITY_VERTEX_INPUT_INSTANCE_ID
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float2 depthUV : TEXCOORD0;
				UNITY_VERTEX_OUTPUT_STEREO
			};

			Varyings Vert(Attributes input)
			{
				Varyings output = (Varyings)0;
				UNITY_SETUP_INSTANCE_ID(input);
				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

				static const float2 corners[6] =
				{
					float2(0, 0), float2(1, 0), float2(1, 1),
					float2(0, 0), float2(1, 1), float2(0, 1)
				};

				int eye = unity_StereoEyeIndex;
				uint tileIndex = input.vertexID / 6;
				uint columns = (uint)_DepthLightGrid.x;
				uint2 tile = uint2(tileIndex % columns, tileIndex / columns);

				// The quad centre samples all four mask cells in a single lookup.
				float2 maskUV = (tile + 0.5) / _DepthLightGrid.xy;
				if (_DepthLightCoverage.SampleLevel(agBilinearClampSampler, float3(maskUV, eye), 0) == 0)
				{
					output.positionCS = float4(2, 2, 0, 1);
					return output;
				}

				output.depthUV = min((tile + corners[input.vertexID % 6]) * _DepthLightGrid.zw, 1);

				// Project the depth tile onto the eye's z = -1 plane. Keeping the ray
				// intersection homogeneous gives perspective-correct UVs across the quad.
				float3 ray = mul(agDepthProjInv[eye], float4(output.depthUV * 2 - 1, 0, 1)).xyz;
				float3 rayWS = mul((float3x3)agDepthViewInv[eye], ray);
				float3 rayVS = mul((float3x3)UNITY_MATRIX_V, rayWS);
				float3 originVS = mul(UNITY_MATRIX_V, float4(agDepthEyePos(eye), 1)).xyz;
				float planeDistance = 1 + originVS.z;
				float w = planeDistance >= 0 ? -rayVS.z : rayVS.z;
				float2 xy = originVS.xy * w + rayVS.xy * abs(planeDistance);
				output.positionCS = mul(UNITY_MATRIX_P, float4(xy, -w, w));
				output.positionCS.z = 0.5 * output.positionCS.w;
				return output;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

				int eye = unity_StereoEyeIndex;
				float2 depthUV = input.depthUV;
				#if defined(SUPPORTS_FOVEATED_RENDERING_NON_UNIFORM_RASTER)
				UNITY_BRANCH if (_FOVEATED_RENDERING_NON_UNIFORM_RASTER)
				{
					float2 renderUV = input.positionCS.xy / GetScaledScreenParams().xy;
					float2 linearUV = FoveatedRemapNonUniformToLinear(renderUV);
					float3 cameraWS = GetCameraPositionWS();
					float3 viewRayWS = ComputeWorldSpacePosition(linearUV, UNITY_NEAR_CLIP_VALUE, UNITY_MATRIX_I_VP) - cameraWS;
					float3 guessedSurfaceWS = cameraWS + viewRayWS / dot(viewRayWS, GetViewForwardDir());
					float4 depthClip = agDepthWorldToHCS(guessedSurfaceWS, eye);
					if (!(depthClip.w > 0)) discard;
					depthUV = agDepthHCStoNDC(depthClip).xy;
					if (any(depthUV != saturate(depthUV))) discard;
				}
				#endif

				half3 lighting = _DepthLightIrradiance.SampleLevel(agBilinearClampSampler, float3(depthUV, eye), 0).rgb;
				if (!any(lighting > 0)) discard;
				return half4(lighting, 0);
			}
			ENDHLSL
		}

		// Zeroes alpha under a camera image drawn opaque into the eye buffer, marking it
		// all passthrough before virtual objects write their coverage
		Pass
		{
			Name "DepthLightPassthroughAlpha"
			ZWrite Off
			ZTest Always
			Cull Off
			ColorMask A

			HLSLPROGRAM
			#pragma vertex Vert
			#pragma fragment Frag

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

			float4 Vert(uint vertexID : SV_VertexID) : SV_POSITION
			{
				return GetFullScreenTriangleVertexPosition(vertexID);
			}

			half4 Frag() : SV_Target
			{
				return 0;
			}
			ENDHLSL
		}
	}
}
