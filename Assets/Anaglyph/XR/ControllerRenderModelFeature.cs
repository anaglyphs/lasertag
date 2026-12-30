using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.NativeTypes;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.XR.OpenXR.Features;
#endif

namespace Anaglyph.XR
{
	/// <summary>Loads the connected controllers' grip-space meshes from the OpenXR runtime on demand.</summary>
#if UNITY_EDITOR
	[OpenXRFeature(UiName = "Controller Render Models",
		BuildTargetGroups = new[] { BuildTargetGroup.Android, BuildTargetGroup.Standalone },
		Company = "Anaglyph",
		Desc = "Loads controller geometry from the headset.",
		Category = FeatureCategory.Feature,
		FeatureId = "com.anaglyph.xr.controller-render-models",
		OpenxrExtensionStrings = Extension,
		Version = "1.0.0")]
#endif
	public sealed class ControllerRenderModelFeature : OpenXRFeature
	{
		private const string Extension = "XR_FB_render_model";
		private static ControllerRenderModelFeature active;
		private readonly object sessionLock = new();
		private ulong session;
		private EnumeratePaths enumerate;
		private GetProperties getProperties;
		private LoadModel load;
		private Controller left;
		private Controller right;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => active = null;

		public static Mesh GetMesh(bool leftHand)
		{
			if (active == null) return null;
			Controller controller = leftHand ? active.left : active.right;
			if (controller.mesh == null && !controller.loading && Time.unscaledTime >= controller.retryAfter)
				active.LoadAsync(controller).RunUntilCancelled();
			return controller.mesh;
		}

		protected override bool OnInstanceCreate(ulong xrInstance)
		{
			if (!OpenXRRuntime.IsExtensionEnabled(Extension)) return true;
			GetProcAddr getProc = Marshal.GetDelegateForFunctionPointer<GetProcAddr>(xrGetInstanceProcAddr);
			enumerate = Resolve<EnumeratePaths>("xrEnumerateRenderModelPathsFB");
			getProperties = Resolve<GetProperties>("xrGetRenderModelPropertiesFB");
			load = Resolve<LoadModel>("xrLoadRenderModelFB");
			return true;

			T Resolve<T>(string name) where T : Delegate =>
				getProc(xrInstance, name, out IntPtr address) == XrResult.Success && address != IntPtr.Zero
					? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
		}

		protected override void OnSessionBegin(ulong xrSession)
		{
			if (enumerate == null || getProperties == null || load == null) return;
			lock (sessionLock) session = xrSession;
			left = new Controller(StringToPath("/model_fb/controller/left"));
			right = new Controller(StringToPath("/model_fb/controller/right"));
			InputDevices.deviceConnected += HandleDeviceChanged;
			InputDevices.deviceDisconnected += HandleDeviceChanged;
			active = this;
		}

		private void HandleDeviceChanged(InputDevice device)
		{
			// A disconnected input device can lose its handedness before the callback.
			if (!device.isValid)
			{
				left = left.Reset();
				right = right.Reset();
				return;
			}
			InputDeviceCharacteristics flags = device.characteristics;
			if ((flags & InputDeviceCharacteristics.Controller) == 0) return;
			if ((flags & InputDeviceCharacteristics.Left) != 0) left = left.Reset();
			if ((flags & InputDeviceCharacteristics.Right) != 0) right = right.Reset();
		}

		protected override void OnSessionEnd(ulong xrSession) => CloseSession();
		protected override void OnSessionDestroy(ulong xrSession) => CloseSession();

		private void CloseSession()
		{
			if (session == 0) return;
			InputDevices.deviceConnected -= HandleDeviceChanged;
			InputDevices.deviceDisconnected -= HandleDeviceChanged;
			active = null;
			// No worker can still be in xrLoadRenderModelFB when Unity destroys the native session.
			lock (sessionLock) session = 0;
			Destroy(left.mesh);
			Destroy(right.mesh);
			left = right = null;
		}

		protected override void OnInstanceDestroy(ulong xrInstance)
		{
			CloseSession();
			enumerate = null;
			getProperties = null;
			load = null;
		}

		private async Awaitable LoadAsync(Controller controller)
		{
			controller.loading = true;
			ulong currentSession = session;
			await Awaitable.BackgroundThreadAsync();
			byte[] bytes;
			lock (sessionLock)
				bytes = session == currentSession ? ReadModel(controller.path) : null;

			ControllerGeometry geometry = bytes == null ? null : ControllerGeometry.Decode(bytes);
			await Awaitable.MainThreadAsync();
			if (controller != left && controller != right) return;

			controller.loading = false;
			// A connected controller's model can become available after its input device.
			if (bytes == null) controller.retryAfter = Time.unscaledTime + 2f;
			else if (geometry == null) controller.retryAfter = float.PositiveInfinity;
			else controller.mesh = geometry.CreateMesh();
		}

		private unsafe byte[] ReadModel(ulong path)
		{
			if (path == 0 || enumerate(session, 0, out uint count, null) != XrResult.Success || count == 0 || count > 1024)
				return null;
			XrRenderModelPathInfoFB* paths = stackalloc XrRenderModelPathInfoFB[(int)count];
			for (int i = 0; i < count; i++)
				paths[i] = new XrRenderModelPathInfoFB { type = XrStructureType.RenderModelPathInfoFB };
			if (enumerate(session, count, out uint written, paths) != XrResult.Success || written > count) return null;
			int index = 0;
			while (index < written && paths[index].path != path) index++;
			if (index == written) return null;

			XrRenderModelCapabilitiesRequestFB capabilities = new()
			{
				type = XrStructureType.RenderModelCapabilitiesRequestFB,
				flags = 1 | 2 // Both single-mesh and multi-mesh glTF subsets.
			};
			XrRenderModelPropertiesFB properties = new()
			{
				type = XrStructureType.RenderModelPropertiesFB,
				next = (IntPtr)(&capabilities)
			};
			if (getProperties(session, path, ref properties) != XrResult.Success || properties.modelKey == 0) return null;

			XrRenderModelLoadInfoFB info = new() { type = XrStructureType.RenderModelLoadInfoFB, modelKey = properties.modelKey };
			XrRenderModelBufferFB buffer = new() { type = XrStructureType.RenderModelBufferFB };
			if (load(session, ref info, ref buffer) != XrResult.Success || buffer.count == 0 || buffer.count > 32 * 1024 * 1024)
				return null;
			byte[] bytes = new byte[buffer.count];
			fixed (byte* data = bytes)
			{
				buffer.capacity = buffer.count;
				buffer.buffer = data;
				return load(session, ref info, ref buffer) == XrResult.Success && buffer.count == bytes.Length ? bytes : null;
			}
		}

		/// <summary>Tracks one model request for the lifetime of a connected controller.</summary>
		private sealed class Controller
		{
			public readonly ulong path;
			public bool loading;
			public float retryAfter;
			public Mesh mesh;

			public Controller(ulong path) => this.path = path;

			public Controller Reset()
			{
				Destroy(mesh);
				return new Controller(path);
			}
		}

		private delegate XrResult GetProcAddr(ulong instance, [MarshalAs(UnmanagedType.LPStr)] string name, out IntPtr address);
		private unsafe delegate XrResult EnumeratePaths(ulong session, uint capacity, out uint count, XrRenderModelPathInfoFB* paths);
		private delegate XrResult GetProperties(ulong session, ulong path, ref XrRenderModelPropertiesFB properties);
		private delegate XrResult LoadModel(ulong session, ref XrRenderModelLoadInfoFB info, ref XrRenderModelBufferFB buffer);

		private struct XrRenderModelPathInfoFB
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong path;
		}

		private struct XrRenderModelCapabilitiesRequestFB
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong flags;
		}

		private unsafe struct XrRenderModelPropertiesFB
		{
			public XrStructureType type;
			public IntPtr next;
			public uint vendorId;
			public fixed byte modelName[64];
			public ulong modelKey;
			public uint modelVersion;
			public ulong flags;
		}

		private struct XrRenderModelLoadInfoFB
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong modelKey;
		}

		private unsafe struct XrRenderModelBufferFB
		{
			public XrStructureType type;
			public IntPtr next;
			public uint capacity;
			public uint count;
			public byte* buffer;
		}
	}
}
