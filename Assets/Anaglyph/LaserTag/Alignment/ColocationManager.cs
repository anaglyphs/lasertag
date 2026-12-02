using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.Permissions;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.SharedSpaces.AprilTags;
using Anaglyph.XR.SharedSpaces.SharedAnchors;
using UnityEngine;
using SpaceManager = Anaglyph.LaserTag.Maps.SpaceManager;
using SpaceAlignment = Anaglyph.LaserTag.Maps.SpaceAlignment;
using Space = Anaglyph.LaserTag.Maps.Space;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// Runs one colocation provider at a time through the <see cref="Colocator"/>. Which
	/// method runs is the map layer's decision (<see cref="Maps.SpaceAlignment"/>); this
	/// component switches sources, tracks the alignment state and the tracking generation.
	/// </summary>
	/// <remarks>Awake touches only this component's own fields, so dependents can wire up in Start.</remarks>
	public class ColocationManager : MonoBehaviour, ITagTrackingGate, IInternetAccess
	{
		public static ColocationManager Instance { get; private set; }

		[Serializable]
		public enum ColocationMethod
		{
			MetaSharedAnchor = 0,
			AprilTag = 1,
			// 2 and 3 were the system frame and the separate two-tag method, 4 was scan
			// registration; saved spaces migrate them (see MigrateLegacyMethod)
			Visual = 5
		}

		public static bool IsValidMethod(ColocationMethod method) => method is ColocationMethod.MetaSharedAnchor
			or ColocationMethod.AprilTag or ColocationMethod.Visual;

		/// <summary>Maps the retired values onto their replacements: system frame and two-tag onto AprilTag, scan registration onto visual.</summary>
		public static ColocationMethod MigrateLegacyMethod(ColocationMethod method) => (int)method switch
		{
			2 or 3 => ColocationMethod.AprilTag,
			4 => ColocationMethod.Visual,
			_ => method
		};

		/// <summary>AprilTag alignment without registered tags runs in two-tag mode, which saves no references.</summary>
		public static bool IsTwoTagMode(ColocationMethod method, Space space) =>
			method == ColocationMethod.AprilTag && (space == null || !space.HasTags);

		/// <summary><see cref="UsesSavedReferences(ColocationMethod)"/>, less AprilTag's two-tag mode.</summary>
		public static bool UsesSavedReferences(ColocationMethod method, Space space) =>
			UsesSavedReferences(method) && !IsTwoTagMode(method, space);

		/// <summary>
		/// Aligns to references a space keeps: anchors, tags, or its saved visual map. The
		/// space's frame is then the same from one session to the next, and references of
		/// different kinds share it.
		/// </summary>
		public static bool UsesSavedReferences(ColocationMethod method) =>
			UsesNativeReferences(method) || method == ColocationMethod.Visual;

		/// <summary><see cref="UsesNativeReferences(ColocationMethod)"/>, less AprilTag's two-tag mode.</summary>
		public static bool UsesNativeReferences(ColocationMethod method, Space space) =>
			UsesNativeReferences(method) && !IsTwoTagMode(method, space);

		/// <summary>
		/// Aligns to references the headset observes (anchors, tags), which the map layer
		/// authors and hands over between methods. A visual map is the provider's own.
		/// </summary>
		public static bool UsesNativeReferences(ColocationMethod method) =>
			method is ColocationMethod.MetaSharedAnchor or ColocationMethod.AprilTag;

		/// <summary>A native-reference method the space has no references for falls back to the kind it has.</summary>
		public static ColocationMethod CompatibleMethod(ColocationMethod requested, bool hasTags, bool hasAnchors)
		{
			if (!UsesNativeReferences(requested)) return requested;
			if (!hasTags && hasAnchors) return ColocationMethod.MetaSharedAnchor;
			if (hasTags && !hasAnchors) return ColocationMethod.AprilTag;
			return requested;
		}

		/// <summary>
		/// The rig is in the shown space's frame: the colocator's fit holds, head tracking is
		/// live, and the space's saved references agree with the fit where the method has any.
		/// The same alone or in a session; peers localized in the same space are colocated
		/// </summary>
		public static bool IsLocalized { get; private set; }

		/// <summary>
		/// What this device holds of the shown space is in its frame: a localized headset, or an
		/// operator, which has no rig to be anywhere else and holds only what headsets sent in it.
		/// </summary>
		public static bool HoldsSharedFrame => IsLocalized || HeadsetConfiguration.IsOperatorDevice;
		public static event Action<bool> LocalizedChanged = delegate { };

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
			Instance != null && Instance.ActiveProvider is VisualColocationConstraintProvider visual && visual.AlignmentUnconfirmed;

		[SerializeField] private Colocator colocator;
		[SerializeField] private SpatialAnchorColocationConstraintProvider spatialAnchorColocationProvider;
		[SerializeField] private AprilTagColocationConstraintProvider aprilTagColocationProvider;
		[SerializeField] private VisualColocationConstraintProvider visualProvider;
		private const float InternetCheckSeconds = 2f;
		private readonly SyncVariable<bool> authorityHasInternet = new("colocation.authorityHasInternet", true);
		private float nextInternetCheck;
		private readonly SyncVariable<bool> authoritySharesAnchors = new("colocation.authoritySharesAnchors", true);
		private bool authorityWasOffline;
		private bool authoritySharedNoAnchors;
		private bool applicationPaused;
		private ColocationAlignmentState previousAlignmentState;
		private readonly List<ColocationConstraint> scratch = new();

		/// <summary>The method whose provider is the colocator's source.</summary>
		public ColocationMethod ActiveMethod { get; private set; }

		public event Action SourceChanged = delegate { };
		public IColocationConstraintProvider ActiveProvider => colocator.Provider;
		public bool UsingTagProvider => ActiveProvider != null && ActiveMethod == ColocationMethod.AprilTag;
		public bool UsingAnchorProvider => ActiveProvider != null && ActiveMethod == ColocationMethod.MetaSharedAnchor;

		/// <summary>The tag provider itself is the source, which it only is in two-tag mode.</summary>
		public bool UsingTwoTagMode => ActiveMethod == ColocationMethod.AprilTag &&
			ReferenceEquals(ActiveProvider, aprilTagColocationProvider) && aprilTagColocationProvider.TwoTagMode;

		public bool UsingVisualProvider => ActiveProvider != null && ActiveMethod == ColocationMethod.Visual;

		public VisualColocationConstraintProvider VisualProvider => visualProvider;
		public SpatialAnchorColocationConstraintProvider AnchorProvider => spatialAnchorColocationProvider;
		public AprilTagColocationConstraintProvider TagProvider => aprilTagColocationProvider;
		public FitAgreement Agreement => colocator.Agreement;
		public ColocationAlignmentState AlignmentState => colocator.AlignmentState;

		/// <summary>Counts up whenever poses measured before stop meaning the same place: recenter, pause, alignment lost.</summary>
		public int TrackingGeneration { get; private set; }

		// two-tag mode aligns to a pair of tags, not to the space's saved references. The
		// visual provider's constraints are its own alignment: a fit is agreement
		private bool FitAgreesWithSavedReferences => !UsesSavedReferences(ActiveMethod) || UsingTwoTagMode ||
		                                             ActiveProvider != null && ActiveProvider.IsAvailable &&
		                                             (ActiveMethod == ColocationMethod.Visual ||
		                                              Agreement.constraintCount > 0 && Agreement.meanAgrees &&
		                                              Agreement.agreeingCount >= Math.Min(Agreement.constraintCount, 2));

		public int CountRealizableReferences()
		{
			if (ActiveProvider == null || !ActiveProvider.IsAvailable) return 0;
			if (ActiveProvider is VisualColocationConstraintProvider) return 1;
			scratch.Clear();
			ActiveProvider.GetColocationConstraints(scratch);
			return scratch.Count;
		}

		public IColocationConstraintProvider GetProvider(ColocationMethod method) => method switch
		{
			ColocationMethod.MetaSharedAnchor => spatialAnchorColocationProvider,
			ColocationMethod.AprilTag => aprilTagColocationProvider,
			ColocationMethod.Visual => visualProvider,
			_ => null
		};

		public void ActivateMethod(ColocationMethod method, bool preserveAlignment = false) =>
			ActivateSource(GetProvider(method), method, preserveAlignment);

		public void ActivateSource(IColocationConstraintProvider source, ColocationMethod method, bool preserveAlignment)
		{
			ActiveMethod = method;
			// The map layer realizes registered tags through the tag provider's own anchors, so
			// the provider is the source itself only when there are none: two-tag mode. Decided
			// here, not per frame, so tags registered while it aligns don't swap its frame
			aprilTagColocationProvider.TwoTagMode = ReferenceEquals(source, aprilTagColocationProvider) &&
				aprilTagColocationProvider.RegisteredTags.Count == 0;

			if (preserveAlignment && source != null) colocator.Handoff(source);
			else
			{
				colocator.SetProvider(source);
				colocator.StartColocation();
			}

			OnStateChanged(colocator.AlignmentState);
			SourceChanged.Invoke();
		}

		public void TrackingOriginChanged()
		{
			TrackingGeneration++;
			aprilTagColocationProvider.ResetPairReferences();
			colocator.InvalidateTracking();
		}

		public void InvalidateAlignment()
		{
			TrackingGeneration++;
			aprilTagColocationProvider.ResetPairReferences();
			colocator.StopColocation();
			RefreshLocalized();
		}

		/// <summary>No space is shown: nothing to align to.</summary>
		public void ClearProvider()
		{
			colocator.SetProvider(null);
			RefreshLocalized();
		}

		bool ITagTrackingGate.TrackingReady =>
			!applicationPaused && AppFocus.IsFocused && PlayerHeadsetStatus.HeadTrackingReady;

		bool IInternetAccess.HasInternet =>
			NetworkConnectivityTest.GetNetworkState() == NetworkState.FullInternet;

		private void Awake()
		{
			Instance = this;
			aprilTagColocationProvider.TrackingGate = this;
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
			colocator.SetProvider(null);
			if (Instance == this)
			{
				Instance = null;
				IsLocalized = false;
			}
		}

		private void OnApplicationFocus(bool focused)
		{
			if (AppFocus.IsLoss(focused)) TrackingOriginChanged();
		}

		private void OnApplicationPause(bool paused)
		{
			applicationPaused = paused;
			if (paused) TrackingOriginChanged();
		}

		private void OnStateChanged(ColocationAlignmentState state)
		{
			// ActivateSource also refreshes this status when the source is unchanged.
			// Such refreshes must not discard a partially scanned pair between maps.
			if (state != previousAlignmentState &&
			    state is ColocationAlignmentState.Lost or ColocationAlignmentState.Stopped)
				aprilTagColocationProvider.ResetPairReferences();
			previousAlignmentState = state;
			if (state != ColocationAlignmentState.Localized)
			{
				TrackingGeneration++;
				spatialAnchorColocationProvider.InvalidateLocalFrame();
			}

			RefreshLocalized();
		}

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
			                 SpaceAlignment.TrackingReady && FitAgreesWithSavedReferences;
			if (IsLocalized == localized) return;
			IsLocalized = localized;
			LocalizedChanged.Invoke(localized);
		}

		public void SetTagDetectionOverride(bool on) => aprilTagColocationProvider.SetDetectionOverride(on);
	}
}
