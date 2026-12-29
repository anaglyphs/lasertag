using System;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.Permissions;
using Anaglyph.XR.SharedSpaces;
using UnityEngine;
using SpaceManager = Anaglyph.LaserTag.Maps.SpaceManager;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// Starts and stops visual alignment through the <see cref="Colocator"/> as the map layer
	/// shows spaces, and tracks whether the rig stands in the shown space's frame.
	/// </summary>
	/// <remarks>Awake touches only this component's own fields, so dependents can wire up in Start.</remarks>
	[DefaultExecutionOrder(-900)]
	public class ColocationManager : MonoBehaviour, IInternetAccess
	{
		public static ColocationManager Instance { get; private set; }

		/// <summary>
		/// The rig is in the shown space's frame: the colocator's fit holds and head tracking is
		/// live. The same alone or in a session; peers localized in the same space are colocated
		/// </summary>
		public static bool IsLocalized { get; private set; }

		/// <summary>
		/// What this device holds of the shown space is in its frame: a localized headset, or an
		/// operator, which has no rig to be anywhere else and holds only what headsets sent in it.
		/// </summary>
		public static bool HoldsSharedFrame => IsLocalized || HeadsetConfiguration.IsOperatorDevice;
		public static event Action<bool> LocalizedChanged = delegate { };

		/// <summary>The headset is focused and head-tracked: its frame means something.</summary>
		public static bool TrackingReady => (Instance == null || !Instance.paused) && AppFocus.IsFocused && PlayerHeadsetStatus.HeadTrackingReady;

		/// <summary>
		/// In a session whose authority has told this device it can't reach the internet: it
		/// can share no anchor, so a <see cref="CameraLessHeadset"/> here has nothing to align by.
		/// </summary>
		public static bool AuthorityIsOffline =>
			Instance != null && SyncBus.Active && !SyncBus.IsAuthority && !Instance.authorityHasInternet.Value;
		/// <summary>
		/// In a session whose authority has told this device it shares no anchors: it is not a
		/// Quest, and a <see cref="CameraLessHeadset"/> here can never align.
		/// </summary>
		public static bool AuthoritySharesNoAnchors =>
			Instance != null && SyncBus.Active && !SyncBus.IsAuthority && !Instance.authoritySharesAnchors.Value;
		/// <summary><see cref="AuthorityIsOffline"/> or <see cref="AuthoritySharesNoAnchors"/> changed.</summary>
		public static event Action AuthorityAnchorSharingChanged = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			Instance = null;
			IsLocalized = false;
			LocalizedChanged = delegate { };
			AuthorityAnchorSharingChanged = delegate { };
		}

		/// <summary>Colocated, but on an alignment still being tested: what this headset would share with the others should wait.</summary>
		public static bool AlignmentUnconfirmed =>
			Instance != null && Instance.visualProvider.AlignmentUnconfirmed;

		/// <summary>What the player can do to help this headset find where it is, while it looks.</summary>
		public static AlignmentHint AlignmentHint =>
			Instance != null ? Instance.visualProvider.Hint : AlignmentHint.None;

		[SerializeField] private Colocator colocator;
		[SerializeField] private VisualColocationConstraintProvider visualProvider;
		private const float InternetCheckSeconds = 2f;
		private readonly SyncVariable<bool> authorityHasInternet = new("colocation.authorityHasInternet", true);
		private float nextInternetCheck;
		private readonly SyncVariable<bool> authoritySharesAnchors = new("colocation.authoritySharesAnchors", true);
		private bool paused, trackingInterrupted;
		private bool wasConfirmed;
		private bool authorityWasOffline;
		private bool authoritySharedNoAnchors;

		public VisualColocationConstraintProvider VisualProvider => visualProvider;
		public ColocationAlignmentState AlignmentState => colocator.AlignmentState;
		public FitAgreement Agreement => colocator.Agreement;

		/// <summary>The rig is localized and any provisional visual match has been confirmed.</summary>
		public bool HasConfirmedAlignment => IsLocalized && (!visualProvider ||
			visualProvider.Alignment.CurrentPhase == CanonAlignment.Phase.Aligned && !visualProvider.AlignmentUnconfirmed);
		public event Action AlignmentConfirmed = delegate { };

		/// <summary>A space is shown: the rig looks for its frame.</summary>
		public void StartAlignment() => colocator.StartColocation();

		public void TrackingOriginChanged() => colocator.InvalidateTracking();

		/// <summary>The frame the rig was aligned to is gone, or no space is shown: nothing to align to.</summary>
		public void StopAlignment()
		{
			colocator.StopColocation();
			RefreshLocalized();
		}

		bool IInternetAccess.HasInternet =>
			NetworkConnectivityTest.GetNetworkState() == NetworkState.FullInternet;

		private void Awake()
		{
			Instance = this;
			visualProvider.InternetAccess = this;
			colocator.StateChanged += OnStateChanged;
			authorityHasInternet.Register();
			authoritySharesAnchors.Register();
		}

		// the visual map's frame is the space's: gone when the space's frame changes
		private void Start() => SpaceManager.FrameChanged += visualProvider.ClearMap;

		private void OnDestroy()
		{
			SpaceManager.FrameChanged -= visualProvider.ClearMap;
			colocator.StateChanged -= OnStateChanged;
			authorityHasInternet.Unregister();
			authoritySharesAnchors.Unregister();
			colocator.StopColocation();
			if (Instance == this)
			{
				Instance = null;
				IsLocalized = false;
			}
		}

		private void OnApplicationFocus(bool focused)
		{
			if (AppFocus.IsLoss(focused)) trackingInterrupted = true;
		}

		private void OnApplicationPause(bool paused)
		{
			this.paused = paused;
			if (paused) trackingInterrupted = true;
		}

		private void Update()
		{
			// Pause and resume can arrive without a frame between them. Let pause saves finish first.
			bool ready = HeadsetConfiguration.IsOperatorDevice || TrackingReady;
			if ((trackingInterrupted || !ready) && visualProvider.TrackingReady && !HeadsetConfiguration.IsOperatorDevice)
			{
				TrackingOriginChanged();
				visualProvider.TrackingReady = false;
			}
			trackingInterrupted = false;
			visualProvider.TrackingReady = ready;
		}

		private void OnStateChanged(ColocationAlignmentState state) => RefreshLocalized();

		// tracking and agreement change without the colocator's state changing
		private void LateUpdate()
		{
			RefreshLocalized();
			RefreshAuthorityAnchorSharing();
		}

		private void RefreshAuthorityAnchorSharing()
		{
			if (SyncBus.Active && SyncBus.IsAuthority && Time.unscaledTime >= nextInternetCheck)
			{
				nextInternetCheck = Time.unscaledTime + InternetCheckSeconds;
				authorityHasInternet.Value = ((IInternetAccess)this).HasInternet;
				// an operator shares none itself: the headset standing in for it does
				authoritySharesAnchors.Value = HeadsetConfiguration.IsOperatorDevice || !Anaglyph.XR.HandheldAR.IsActive &&
					MetaPermissionChecks.CheckSharedSpatialAnchors().support == CapabilitySupport.Supported;
			}

			if (authorityWasOffline == AuthorityIsOffline && authoritySharedNoAnchors == AuthoritySharesNoAnchors) return;
			authorityWasOffline = AuthorityIsOffline;
			authoritySharedNoAnchors = AuthoritySharesNoAnchors;
			AuthorityAnchorSharingChanged.Invoke();
		}

		private void RefreshLocalized()
		{
			bool localized = colocator.AlignmentState == ColocationAlignmentState.Localized &&
			                 SpaceManager.Instance != null && SpaceManager.Instance.Space != null &&
			                 TrackingReady;
			if (IsLocalized != localized)
			{
				IsLocalized = localized;
				LocalizedChanged.Invoke(localized);
			}

			// The visual watch can confirm a match without changing the tracking state.
			bool confirmed = HasConfirmedAlignment;
			if (wasConfirmed == confirmed) return;
			wasConfirmed = confirmed;
			if (confirmed) AlignmentConfirmed.Invoke();
		}
	}
}
