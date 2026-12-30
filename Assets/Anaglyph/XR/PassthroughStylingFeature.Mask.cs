using System;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.CompositionLayers;
using UnityEngine.XR.OpenXR.NativeTypes;

namespace Anaglyph.XR
{
	/// <summary>Composites styled passthrough over natural room reconstruction through a stereo alpha mask.</summary>
	public sealed partial class PassthroughStylingFeature
	{
		private const string AlphaBlendExtension = "XR_FB_composition_layer_alpha_blend";
		private static readonly XrEndFrame endFrameHook = EndFrameWithMask;
		private static readonly IntPtr endFrameHookPointer = Marshal.GetFunctionPointerForDelegate(endFrameHook);
		private static XrEndFrame originalEndFrame;
		private static volatile PassthroughMask mask;
		// Unity assigns composition layer IDs from the low end. Late callbacks carry the retired ID.
		private static int nextMaskId = int.MaxValue;
		private static readonly OpenXRLayerUtility.StereoSwapchainCallbackDelegate swapchainCreated =
			HandleSwapchainCreated;
		private static readonly OpenXRLayerUtility.StereoRenderTextureIdsCallbackDelegate imagesAcquired =
			HandleImagesAcquired;

		public static bool MaskSubmitted => mask?.submitted == true;

		public static string MaskUnavailableReason
		{
			get
			{
				if (!OpenXRLayerProvider.isStarted) return "OpenXR composition layers are stopped";
				if (!IsColorLutSupported) return "passthrough LUTs are unavailable";
				if (!OpenXRRuntime.IsExtensionEnabled(AlphaBlendExtension)) return "layer alpha blending is unavailable";
				if (originalEndFrame == null || originalDestroyLayer == null) return "OpenXR layer hooks are unavailable";
				PassthroughMask current = mask;
				if (current == null) return "no passthrough background is available";
				if (current.failed) return "OpenXR rejected the layer";
				if (!current.created) return "the stereo swapchains are not ready";
				if (Interlocked.Read(ref current.images) == 0) return "no stereo mask images were acquired";
				if (!current.ready) return "Unity could not resolve the eye textures";
				return current.submissionIssue;
			}
		}

		public static bool TryGetPassthroughMask(int width, int height, out RenderTexture left, out RenderTexture right,
			out int layerId)
		{
			left = right = null;
			layerId = 0;
			if (!OpenXRLayerProvider.isStarted)
			{
				ClearPassthroughMask();
				return false;
			}

			lock (sync)
			{
				if (mask == null)
				{
					if (!IsColorLutSupported || originalEndFrame == null || originalDestroyLayer == null ||
						!OpenXRRuntime.IsExtensionEnabled(AlphaBlendExtension)) return false;

					foreach ((ulong handle, LayerState state) in layers)
					{
						if (!state.reconstruction) continue;
						mask = new PassthroughMask(nextMaskId--, handle, state.session, width, height);
						mask.Create(state.passthrough);
						break;
					}
				}
				if (mask == null || mask.failed || !mask.created) return false;
				layerId = mask.id;
				long images = Interlocked.Read(ref mask.images);
				left = OpenXRLayerUtility.FindRenderTexture(texId: (uint)images);
				right = OpenXRLayerUtility.FindRenderTexture(texId: (uint)(images >> 32));
				mask.ready = left != null && right != null;
				return mask.ready;
			}
		}

		[AOT.MonoPInvokeCallback(typeof(OpenXRLayerUtility.StereoSwapchainCallbackDelegate))]
		private static void HandleSwapchainCreated(int id, ulong left, ulong right)
		{
			PassthroughMask current = mask;
			if (current == null || current.id != id) return;
			current.left = left;
			current.right = right;
			current.created = left != 0 && right != 0;
		}

		public static void RequestPassthroughMaskImages()
		{
			PassthroughMask current = mask;
			if (current == null || !current.created || current.failed) return;
			OpenXRLayerUtility.RequestStereoRenderTextureIds(current.id, imagesAcquired);
		}

		[AOT.MonoPInvokeCallback(typeof(OpenXRLayerUtility.StereoRenderTextureIdsCallbackDelegate))]
		private static void HandleImagesAcquired(int id, uint left, uint right)
		{
			PassthroughMask current = mask;
			if (current == null || current.id != id) return;
			// Unity acquires on the graphics thread. Publish both eyes from the same acquisition together.
			Interlocked.Exchange(ref current.images, (long)right << 32 | left);
		}

		public static void ClearPassthroughMask()
		{
			lock (sync)
			{
				PassthroughMask previous = mask;
				if (previous == null) return;
				mask = null;
				lock (previous) previous.Dispose();
			}
		}

		protected override void OnSessionEnd(ulong xrSession) => ClearPassthroughMask();
		protected override void OnSessionDestroy(ulong xrSession) => ClearPassthroughMask();

		[AOT.MonoPInvokeCallback(typeof(XrEndFrame))]
		private static XrResult EndFrameWithMask(ulong session, ref FrameEndInfo frame)
		{
			PassthroughMask current = mask;
			if (current != null && current.session == session)
			{
				lock (current)
				{
					FrameEndInfo augmented = frame;
					if (current == mask && current.ready && !current.failed && current.Insert(ref augmented))
					{
						XrResult result = originalEndFrame(session, ref augmented);
						current.submitted = (int)result >= 0;
						if (!current.submitted)
						{
							current.failed = true;
							Debug.LogWarning($"Passthrough mask disabled after xrEndFrame returned {result}");
						}
						return result;
					}
					current.submitted = false;
				}
			}
			return originalEndFrame(session, ref frame);
		}

		/// <summary>Owns the two extra compositor layers and their native submission buffers.</summary>
		private sealed class PassthroughMask : IDisposable
		{
			public readonly int id;
			public readonly ulong styledLayer;
			public readonly ulong session;
			public ulong left;
			public ulong right;
			public long images;
			public volatile bool created;
			public volatile bool ready;
			public volatile bool submitted;
			public volatile bool failed;
			public volatile string submissionIssue = "no masked frame was submitted";

			private readonly XrExtent2Di extent;
			private ulong unstyled;
			private const int MaxLayers = 32;
			private static readonly int ViewSize = Marshal.SizeOf<ProjectionView>();
			private static readonly int BlendNextOffset = Marshal.OffsetOf<AlphaBlend>(nameof(AlphaBlend.next)).ToInt32();
			private readonly IntPtr views = Marshal.AllocHGlobal(2 * ViewSize);
			private readonly IntPtr tinted = Marshal.AllocHGlobal(Marshal.SizeOf<PassthroughComposition>());
			private readonly IntPtr projection = Marshal.AllocHGlobal(Marshal.SizeOf<Projection>());
			private readonly IntPtr natural = Marshal.AllocHGlobal(Marshal.SizeOf<PassthroughComposition>());
			private readonly IntPtr layerList = Marshal.AllocHGlobal(MaxLayers * IntPtr.Size);
			private readonly IntPtr clearAlpha = Blend(BlendFactor.One, BlendFactor.Zero, BlendFactor.Zero);
			private readonly IntPtr addThroughMask = Blend(BlendFactor.DestinationAlpha, BlendFactor.One, BlendFactor.One);

			public PassthroughMask(int id, ulong styledLayer, ulong session, int width, int height)
			{
				this.id = id;
				this.styledLayer = styledLayer;
				this.session = session;
				extent = new XrExtent2Di { Width = width, Height = height };
			}

			public void Create(ulong parent)
			{
				// Keep this reconstruction outside the styled layer registry.
				XrPassthroughLayerCreateInfo info = new()
				{
					type = (int)XrStructureType.PassthroughLayerCreateInfoFB,
					passthrough = parent,
					flags = 1,
					purpose = 0
				};
				XrResult result = originalCreateLayer(session, ref info, out ulong handle);
				if (result != XrResult.Success)
				{
					failed = true;
					Debug.LogWarning($"Could not create the masked passthrough layer ({result})");
					return;
				}
				unstyled = handle;
				Marshal.StructureToPtr(new PassthroughComposition
				{
					type = XrStructureType.CompositionLayerPassthroughFB,
					next = clearAlpha,
					flags = XrCompositionLayerFlags.SourceAlpha,
					layer = unstyled
				}, natural, false);

				OpenXRLayerUtility.CreateStereoSwapchain(id, new XrSwapchainCreateInfo
				{
					Type = (uint)XrStructureType.SwapchainCreateInfo,
					UsageFlags = (ulong)(XrSwapchainUsageFlags.XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT |
						XrSwapchainUsageFlags.XR_SWAPCHAIN_USAGE_SAMPLED_BIT),
					Format = OpenXRLayerUtility.GetDefaultColorFormat(),
					Width = (uint)extent.Width,
					Height = (uint)extent.Height,
					SampleCount = 1,
					FaceCount = 1,
					ArraySize = 1,
					MipCount = 1
				}, swapchainCreated);
			}

			public bool Insert(ref FrameEndInfo frame)
			{
				if (frame.layerCount > MaxLayers - 2)
				{
					submissionIssue = "the frame reached its layer limit";
					return false;
				}
				int count = 0;
				bool inserted = false;
				bool foundViews = false;
				for (int i = 0; i < frame.layerCount; i++)
				{
					IntPtr entry = Marshal.ReadIntPtr(frame.layers, i * IntPtr.Size);
					XrStructureType type = (XrStructureType)Marshal.ReadInt32(entry);
					if (!inserted && type == XrStructureType.CompositionLayerPassthroughFB &&
						CopyStyledLayer(Marshal.PtrToStructure<PassthroughComposition>(entry)))
					{
						Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, natural);
						Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, projection);
						Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, tinted);
						inserted = true;
						continue;
					}
					Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, entry);
					if (inserted && !foundViews && type == XrStructureType.CompositionLayerProjection)
						foundViews = CopyEyeViews(Marshal.PtrToStructure<Projection>(entry));
				}
				if (!foundViews)
				{
					submissionIssue = inserted ?
						"the stereo scene does not follow passthrough" : "the frame has no matching background";
					return false;
				}
				frame.layers = layerList;
				frame.layerCount = (uint)count;
				return true;
			}

			private bool CopyStyledLayer(PassthroughComposition layer)
			{
				if (layer.layer != styledLayer) return false;
				// Keep Unity's layer and extension chain intact outside this frame's submission.
				Marshal.WriteIntPtr(addThroughMask, BlendNextOffset, layer.next);
				layer.next = addThroughMask;
				layer.flags |= XrCompositionLayerFlags.SourceAlpha;
				Marshal.StructureToPtr(layer, tinted, false);
				return true;
			}

			private bool CopyEyeViews(Projection scene)
			{
				if (scene.viewCount != 2 || scene.views == IntPtr.Zero) return false;
				// Match the scene's final pose and field of view. Its depth and other extensions belong to the scene.
				for (int eye = 0; eye < 2; eye++)
				{
					ProjectionView view = Marshal.PtrToStructure<ProjectionView>(scene.views + eye * ViewSize);
					view.next = IntPtr.Zero;
					view.image = new XrSwapchainSubImage
					{
						Swapchain = eye == 0 ? left : right,
						ImageRect = new XrRect2Di { Extent = extent }
					};
					Marshal.StructureToPtr(view, views + eye * ViewSize, false);
				}
				scene.views = views;
				// Black over (natural RGB, 0) leaves (natural RGB * (1 - mask), mask).
				// The styled layer adds tinted RGB * mask and restores opaque alpha.
				scene.next = IntPtr.Zero;
				scene.flags = XrCompositionLayerFlags.SourceAlpha;
				Marshal.StructureToPtr(scene, projection, false);
				return true;
			}

			private static IntPtr Blend(BlendFactor source, BlendFactor destination, BlendFactor alpha)
			{
				IntPtr blend = Marshal.AllocHGlobal(Marshal.SizeOf<AlphaBlend>());
				Marshal.StructureToPtr(new AlphaBlend
				{
					type = XrStructureType.CompositionLayerAlphaBlendFB,
					sourceColor = source,
					destinationColor = destination,
					sourceAlpha = alpha,
					destinationAlpha = BlendFactor.Zero
				}, blend, false);
				return blend;
			}

			public void Dispose()
			{
				if (unstyled != 0)
				{
					OpenXRLayerUtility.ReleaseSwapchain(layerId: id);
					originalDestroyLayer(unstyled);
				}
				Marshal.FreeHGlobal(views);
				Marshal.FreeHGlobal(tinted);
				Marshal.FreeHGlobal(projection);
				Marshal.FreeHGlobal(natural);
				Marshal.FreeHGlobal(layerList);
				Marshal.FreeHGlobal(clearAlpha);
				Marshal.FreeHGlobal(addThroughMask);
			}
		}

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult XrEndFrame(ulong session, ref FrameEndInfo frame);

		[StructLayout(LayoutKind.Sequential)]
		private struct FrameEndInfo
		{
			public XrStructureType type;
			public IntPtr next;
			public long displayTime;
			public int environmentBlendMode;
			public uint layerCount;
			public IntPtr layers;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct PassthroughComposition
		{
			public XrStructureType type;
			public IntPtr next;
			public XrCompositionLayerFlags flags;
			public ulong space;
			public ulong layer;
		}

		private enum BlendFactor { Zero = 0, One = 1, DestinationAlpha = 4 }

		[StructLayout(LayoutKind.Sequential)]
		private struct AlphaBlend
		{
			public XrStructureType type;
			public IntPtr next;
			public BlendFactor sourceColor, destinationColor, sourceAlpha, destinationAlpha;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct Projection
		{
			public XrStructureType type;
			public IntPtr next;
			public XrCompositionLayerFlags flags;
			public ulong space;
			public uint viewCount;
			public IntPtr views;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct ProjectionView
		{
			public XrStructureType type;
			public IntPtr next;
			public XrPosef pose;
			public XrFovf fov;
			public XrSwapchainSubImage image;
		}
	}
}
