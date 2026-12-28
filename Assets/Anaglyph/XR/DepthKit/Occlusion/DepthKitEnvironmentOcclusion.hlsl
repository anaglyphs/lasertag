#include "../DepthKit.hlsl"

#pragma target 4.5

Texture2DArray<float> agOcclusionTex;


// the per-eye view-projection agOcclusionTex is rasterized with, set by
// DepthKitEnvironmentOcclusionFeature: GL.GetGPUProjectionMatrix(proj, true) * view.
// Explicit rather than whatever the current pass has bound, because outside XR Unity
// y-flips the bound projection per render target
float4x4 agOcclusionVP[2];

// xy: 1 / size, zw: size
float4 agOcclusionTexSize;
float agOcclusionDepthSoftness;

// unset globals read zero, so this is false on cameras whose renderer lacks the occlusion feature
bool agOcclusionRendered()
{
	return agOcclusionTexSize.z > 0;
}

#define AG_UNOCCLUDED_DISTANCE 1e5

// The occlusion pass uses its own render-target orientation. Interpolate clip W
// alongside this numerator because fragment SV_Position.w varies by backend.
float2 agOcclusionUVTimesW(float4 clip)
{
	#if UNITY_UV_STARTS_AT_TOP
	clip.y = -clip.y;
	#endif
	return (clip.xy + clip.w) * 0.5;
}

float2 agOcclusionUVTimesW(float3 positionWS)
{
	return agOcclusionUVTimesW(mul(agOcclusionVP[unity_StereoEyeIndex], float4(positionWS, 1)));
}

// xy: agOcclusionTex uv, z: device depth comparable with its texels
float3 agOcclusionUVDepth(float3 positionWS, uint eye)
{
	float4 clip = mul(agOcclusionVP[eye], float4(positionWS, 1));
	float3 uvDepth = float3(agOcclusionUVTimesW(clip), clip.z) / clip.w;
	#if !UNITY_REVERSED_Z
	uvDepth.z = uvDepth.z * 0.5 + 0.5; // OpenGL clip z [-1,1] -> depth [0,1]
	#endif
	return uvDepth;
}

#define NEAR_CUTOFF 5

// 0 = hidden, 1 = visible. Feathers across occluder edges with a bilinear-weighted
// 4x4 texel box, and along depth over agOcclusionDepthSoftness meters
float agSoftEnvOcclusion(float3 positionWS, uint eye)
{
	if (!agOcclusionRendered()) return 1;

	float3 uvDepth = agOcclusionUVDepth(positionWS, eye);

	// signed device-depth span of the softness at this distance; the sign absorbs the Z direction
	float3 towardEye = normalize(_WorldSpaceCameraPos - positionWS);
	float rampWidth = agOcclusionUVDepth(positionWS + towardEye * agOcclusionDepthSoftness, eye).z - uvDepth.z;

	float2 texel = uvDepth.xy * agOcclusionTexSize.zw - 0.5;
	float2 baseTexel = floor(texel);
	float2 f = texel - baseTexel;
	float4 wx = float4(1 - f.x, 1, 1, f.x);
	float4 wy = float4(1 - f.y, 1, 1, f.y);

	float visibility = 0;
	[unroll] for (int gy = 0; gy < 2; gy++)
	[unroll] for (int gx = 0; gx < 2; gx++)
	{
		float2 gatherUV = (baseTexel + float2(gx, gy) * 2) * agOcclusionTexSize.xy;
		float4 occluderDepth = agOcclusionTex.Gather(agPointClampSampler, float3(gatherUV, eye));
		float4 texelVisibility = saturate((uvDepth.z - occluderDepth) / rampWidth + 0.5);
		// Gather order: x=(-u,+v) y=(+u,+v) z=(+u,-v) w=(-u,-v)
		float4 weights = float4(wx[gx * 2] * wy[gy * 2 + 1], wx[gx * 2 + 1] * wy[gy * 2 + 1],
		                        wx[gx * 2 + 1] * wy[gy * 2], wx[gx * 2] * wy[gy * 2]);
		visibility += dot(texelVisibility, weights);
	}
	return visibility / 9;
}

void agEnvOcclusion_float(float3 WorldPos, out float OutValue)
{
	#if SHADERGRAPH_PREVIEW
	OutValue = 1.0;
	#else
	OutValue = agSoftEnvOcclusion(WorldPos, unity_StereoEyeIndex);
	#endif
}

void agEnvOcclusion_half(float3 WorldPos, out float OutValue)
{
	agEnvOcclusion_float(WorldPos, OutValue);
}

// distance along a ray from the eye to the occluding surface.
// Reads the far plane's distance where nothing was rasterized
void agEnvSurfaceDistance_float(float3 EyePos, float3 RayDir, out float OutDistance)
{
	if (!agOcclusionRendered())
	{
		OutDistance = AG_UNOCCLUDED_DISTANCE;
		return;
	}

	uint eye = unity_StereoEyeIndex;
	float2 uv = agOcclusionUVDepth(EyePos + RayDir, eye).xy;
	float depth = agOcclusionTex.SampleLevel(agPointClampSampler, float3(uv, eye), 0);

	// solves depth = clip.z / clip.w for clip = eyeClip + distance * dirClip
	float4 eyeClip = mul(agOcclusionVP[eye], float4(EyePos, 1));
	float4 dirClip = mul(agOcclusionVP[eye], float4(RayDir, 0));
	OutDistance = (eyeClip.z - depth * eyeClip.w) / (depth * dirClip.w - dirClip.z);
}

// In perspective, device depth along this ray is x + y / distance.
// Recover x from the proxy depth so oblique near planes work too.
float2 agRayDepthParams(float deviceDepth, float inverseW, float3 viewVec)
{
	float offset = UNITY_MATRIX_P._m23 * inverseW;
	#if !UNITY_REVERSED_Z
	offset *= 0.5;
	#endif
	return float2(deviceDepth - offset, offset * length(viewVec));
}

float agDeviceDepthAtDistance(float2 rayDepth, float3 viewDir, float distanceAlongRay)
{
	if (IsPerspectiveProjection())
		return saturate(rayDepth.x + rayDepth.y / distanceAlongRay);

	float4 clip = TransformWorldToHClip(_WorldSpaceCameraPos + viewDir * distanceAlongRay);
	float depth = clip.z / clip.w;
	#if !UNITY_REVERSED_Z
	depth = depth * 0.5 + 0.5;
	#endif
	return saturate(depth);
}

float agEnvDistanceOnRay(float2 rayDepth, float2 uv, float3 viewDir)
{
	if (!agOcclusionRendered()) return AG_UNOCCLUDED_DISTANCE;

	if (IsPerspectiveProjection())
	{
		float depth = agOcclusionTex.SampleLevel(agPointClampSampler, float3(uv, unity_StereoEyeIndex), 0);
		if (depth == UNITY_RAW_FAR_CLIP_VALUE) return AG_UNOCCLUDED_DISTANCE;
		return rayDepth.y / (depth - rayDepth.x);
	}

	float distanceAlongRay;
	agEnvSurfaceDistance_float(_WorldSpaceCameraPos, viewDir, distanceAlongRay);
	return distanceAlongRay;
}
