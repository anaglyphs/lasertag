using System;
using Unity.XR.CompositionLayers.Services;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.XR.OpenXR.CompositionLayers;

namespace Anaglyph.XR.UILayers
{
	/// <summary>
	/// OpenXR 1.19 disposes its layer provider when the app pauses but leaves it subscribed to
	/// <see cref="Application.onBeforeRender"/>. After resume, that stopped provider keeps submitting
	/// every layer that was showing at the pause, for the rest of the session. This unsubscribes it.
	/// </summary>
	internal static class OpenXRLayerProviderPauseFix
	{
		private const string BeforeRenderMethodName = "HandleBeforeRender";

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Subscribe()
		{
			OpenXRLayerProvider.Stopped -= UnsubscribeStoppedProviderFromBeforeRender;
			OpenXRLayerProvider.Stopped += UnsubscribeStoppedProviderFromBeforeRender;
		}

		// runs inside Dispose, while the manager still holds the stopping provider
		private static void UnsubscribeStoppedProviderFromBeforeRender()
		{
			if (CompositionLayerManager.Instance?.LayerProvider is not OpenXRLayerProvider stoppingProvider)
				return;

			var handleBeforeRender = (UnityAction)Delegate.CreateDelegate(
				typeof(UnityAction), stoppingProvider, BeforeRenderMethodName, false, false);

			if (handleBeforeRender == null)
			{
				Debug.LogError($"{nameof(OpenXRLayerProviderPauseFix)}: {nameof(OpenXRLayerProvider)}.{BeforeRenderMethodName} not found; layers shown at an app pause may stay stuck.");
				return;
			}

			Application.onBeforeRender -= handleBeforeRender;
		}
	}
}
