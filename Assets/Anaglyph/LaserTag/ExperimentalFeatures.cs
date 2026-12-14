using System;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.VariableObjects;
using UnityEngine;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// Whether work-in-progress features are available. In a session the host's setting applies to
	/// everyone; outside one, this headset's own setting does.
	/// </summary>
	public sealed class ExperimentalFeatures : MonoBehaviour
	{
		[SerializeField] private BoolObject hostSetting;

		private static readonly SyncVariable<bool> sessionEnabled = new("lasertag.experimentalFeatures");
		private static ExperimentalFeatures instance;
		private static bool lastEnabled;

		public static bool Enabled => SyncBus.Active
			? sessionEnabled.Value
			: instance != null && instance.hostSetting.Value;

		public static event Action<bool> Changed = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Init()
		{
			instance = null;
			lastEnabled = false;
			Changed = delegate { };
		}

		private void Awake()
		{
			instance = this;
			sessionEnabled.AcceptedRequests = SyncEndpoint.RequestSource.Nobody;
			sessionEnabled.Register();
			sessionEnabled.Changed += OnSessionValueChanged;
			hostSetting.Changed += OnHostSettingChanged;
			SyncBus.Activated += Publish;
			SyncBus.Deactivated += NotifyIfChanged;
			SyncBus.AuthorityChanged += OnAuthorityChanged;
			Publish();
		}

		private void OnDestroy()
		{
			sessionEnabled.Changed -= OnSessionValueChanged;
			sessionEnabled.Unregister();
			hostSetting.Changed -= OnHostSettingChanged;
			SyncBus.Activated -= Publish;
			SyncBus.Deactivated -= NotifyIfChanged;
			SyncBus.AuthorityChanged -= OnAuthorityChanged;
			if (instance == this) instance = null;
		}

		private void OnHostSettingChanged(bool enabled) => Publish();

		private void OnSessionValueChanged(bool old, bool enabled) => NotifyIfChanged();

		private void OnAuthorityChanged(bool isAuthority)
		{
			if (isAuthority) Publish();
		}

		private void Publish()
		{
			if (SyncBus.Active && SyncBus.IsAuthority)
				sessionEnabled.Value = hostSetting.Value;
			NotifyIfChanged();
		}

		private static void NotifyIfChanged()
		{
			bool enabled = Enabled;
			if (enabled == lastEnabled) return;
			lastEnabled = enabled;
			Changed.Invoke(enabled);
		}
	}
}
