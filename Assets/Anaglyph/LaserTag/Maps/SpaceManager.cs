using System;
using System.Collections.Generic;
using System.Threading;
using Anaglyph.LaserTag.MapEditor;
using Unity.Netcode;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR;
using Anaglyph.XR.VisualLocalization;
using UnityEngine;
using UnityEngine.XR;

namespace Anaglyph.LaserTag.Maps
{
	public enum SpaceRole { Offline, Host, Client }

	/// <summary>
	/// The scene component that owns the space and map currently shown, the space list,
	/// autosave and startup discovery. Its role follows the sync bus: offline and the host own
	/// the shown space and save it; a client renders the host's and cannot change it. Once a
	/// client is aligned in a host's space that has objects, it keeps a copy, in place of the
	/// space it had shown before joining.
	/// A map is saved while it has objects, and a space while the store keeps it (objects;
	/// any space in simulation): until then the shown space is not among
	/// <see cref="Spaces"/>. A shown space always shows one map: its most recently used, or a new empty one.
	/// <see cref="Space"/> and <see cref="Map"/> are the live documents, read-only to callers;
	/// every change goes through a command here.
	/// </summary>
	/// <remarks>Awake builds only what this component owns; wiring to other components waits for Start.</remarks>
	public sealed class SpaceManager : MonoBehaviour
	{
		public static SpaceManager Instance { get; private set; }
		[SerializeField] private ColocationManager colocationManager;
		[SerializeField] private MapObjectDatabase objectDatabase;
		[SerializeField] private float saveDebounceSeconds = 2f;

		/// <summary>The shown space, or its name.</summary>
		public static event Action SpaceChanged = delegate { };
		/// <summary>The shown map, or its name.</summary>
		public static event Action MapChanged = delegate { };
		/// <summary>The world frame was rebased: scans and visual maps measured in the old one are gone.</summary>
		public static event Action FrameChanged = delegate { };
		/// <summary>The space list or the presence results changed.</summary>
		public static event Action SpacesChanged = delegate { };

		private SpaceStore store;
		private readonly List<Space> spaces = new();
		// NonSerialized: a recompile's hot-reload restore would otherwise leave empty instances
		// here, not null, when play mode is entered without a scene reload
		[NonSerialized] private Space space;
		[NonSerialized] private Map map;
		private VisualMapPersistence visualMaps;
		private EnvScanPersistence envScans;
		private CancellationTokenSource lifetime;
		private CancellationTokenSource shown;
		private bool dirty, forceVisualSave, shuttingDown;
		private float saveDue;
		private const float VisualSaveCheckInterval = 10f;
		private float nextVisualSaveCheck;
		// a client shows the host's space; on disconnect it shows localSpace again: its own last
		// space, or the copy it kept of the host's
		private bool showingSessionSpace;
		private Space localSpace;
		// startup guessed localSpace and this headset never aligned in it: it may be another room, so it is not replaced
		private bool localSpaceIsUnconfirmedGuess;
		private bool sessionCopyPending, sessionCopyAligned, alignedAtDisconnect;
		private int sessionGeneration;
		// the host is replacing the session's map: objects are being retired and spawned
		private bool changingMap;
		private float changeStarted;
		private const float ChangeTimeout = 20f;
		// Edits to an automatic guess belong to the saved room only once it relocalizes.
		[NonSerialized] private Space beforeGuess;
		// a blank space startup fell back to, nothing done to it yet: a recognized place replaces it
		private string replaceableSpaceId;
		private const int MaxKeyframesToReplace = 150;

		public MapObjects Objects { get; private set; }
		public MapWalls Walls { get; private set; }
		public SpaceDiscovery Discovery { get; private set; }
		public SpaceSync Sync { get; private set; }
		public SpaceStore Store => store;

		/// <summary>The shown space; null until startup finds or makes one.</summary>
		public Space Space => space;
		/// <summary>The shown map; null only while no space is shown.</summary>
		public Map Map => map;
		/// <summary>Every saved space, most recently used first.</summary>
		public IReadOnlyList<Space> Spaces => spaces;
		public SpaceRole Role => !SyncBus.Active ? SpaceRole.Offline : SyncBus.IsAuthority ? SpaceRole.Host : SpaceRole.Client;
		/// <summary>The host is replacing the session's map; edits and readiness wait.</summary>
		public bool IsChangingMap => showingSessionSpace ? Sync.Header.changing : changingMap;
		public SpaceFrame Frame => space?.Frame ?? default;
		/// <summary>New each time a map is shown; edit requests from a previous showing are refused.</summary>
		public Guid MapRevision { get; private set; }

		private bool RoundInProgress => MatchReferee.State is MatchState.Playing or MatchState.Countdown;
		private static string L(string key) => MenuCopy.Get("Map", key);

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			Instance = null;
			SpaceChanged = delegate { };
			MapChanged = delegate { };
			FrameChanged = delegate { };
			SpacesChanged = delegate { };
		}

		private void Awake()
		{
			if (Instance != null && Instance != this)
			{
				Destroy(this);
				return;
			}
			Instance = this;
			lifetime = new CancellationTokenSource();
			store = new SpaceStore(SpaceStore.DefaultDirectory);
#if UNITY_EDITOR
			store.KeepsEverySpace = !XRSettings.enabled;
#endif
			spaces.AddRange(store.LoadAll());
			visualMaps = new VisualMapPersistence(store);
			envScans = new EnvScanPersistence(store);
			visualMaps.Relocalized += HandleRelocalized;
			Objects = new MapObjects(this, objectDatabase);
			Walls = new MapWalls(this);
			Discovery = new SpaceDiscovery(colocationManager, visualMaps);
			Sync = new SpaceSync(this);
		}

		private void Start()
		{
			UpdateFrameProtection();
			envScans.StartWatching();
			Objects.Register();
			Walls.Register();
			Sync.Register();
			if (colocationManager.VisualProvider) colocationManager.VisualProvider.PlaceUnfamiliar += OnPlaceUnfamiliar;
			SyncBus.Activated += OnBusActivated;
			SyncBus.Deactivated += OnBusDeactivated;
			SyncBus.AuthorityChanged += OnAuthorityChanged;
			MainXRRig.Recentered += OnRecentered;
			MatchReferee.StateChanged += HandleMatchStateChanged;
			colocationManager.AlignmentConfirmed += HandleAlignmentConfirmed;
			nextVisualSaveCheck = Time.time + VisualSaveCheckInterval;
			ReplaceWithRecognizedSpaces(lifetime.Token).RunUntilCancelled();
			Startup(lifetime.Token).RunUntilCancelled();
			// an operator hosts as soon as this exists, which is before it listens
			if (SyncBus.Active) OnBusActivated();
		}

		private void OnEnable()
		{
			if (!didStart) return;
			UpdateFrameProtection();
			envScans.StartWatching();
			MatchReferee.StateChanged += HandleMatchStateChanged;
			colocationManager.AlignmentConfirmed += HandleAlignmentConfirmed;
			HandleAlignmentConfirmed();
		}

		private void UpdateFrameProtection()
		{
			if (colocationManager.VisualProvider) colocationManager.VisualProvider.KeepFrame = RoundInProgress;
		}

		private void OnDisable()
		{
			MatchReferee.StateChanged -= HandleMatchStateChanged;
			if (didStart) colocationManager.AlignmentConfirmed -= HandleAlignmentConfirmed;
			if (Instance != this) return;
			visualMaps.CancelAutosave();
			envScans.StopWatching();
		}

		private void CancelAutosaves()
		{
			visualMaps.CancelAutosave();
			envScans.CancelAutosave();
		}

		private void HandleMatchStateChanged(MatchState state)
		{
			UpdateFrameProtection();
			if (state is MatchState.Countdown or MatchState.Playing) CancelAutosaves();
			// Let the round teardown and results UI finish their first frames.
			if (state is MatchState.RoundBreak or MatchState.NotPlaying)
				nextVisualSaveCheck = Time.time + 0.5f;
		}

		private void Update()
		{
			if (beforeGuess != null && !RoundInProgress && Role != SpaceRole.Client &&
				Discovery.GetPresence(space.id) == MapPresence.Elsewhere)
				OnRelocalizationFailed(space);
			if (dirty && Time.unscaledTime >= saveDue)
			{
				if (showingSessionSpace) KeepSessionSpace(forceVisualSave: false);
				else Save();
			}
			if (Time.time >= nextVisualSaveCheck)
			{
				nextVisualSaveCheck = Time.time + VisualSaveCheckInterval;
				if (showingSessionSpace)
				{
					if (!dirty) KeepSessionSpace(forceVisualSave: false);
				}
				else if (space != null && store.Keeps(space) && ColocationManager.HoldsSharedFrame)
					SaveVisualMap(false, false);
			}
			if (changingMap && (Objects.IsReplacementComplete || Time.unscaledTime - changeStarted >= ChangeTimeout))
			{
				changingMap = false;
				Publish();
			}
		}

		private void OnDestroy()
		{
			if (Instance != this) return;
			SaveOnShutdown();
			shown?.Cancel();
			lifetime.Cancel();
			if (colocationManager.VisualProvider) colocationManager.VisualProvider.PlaceUnfamiliar -= OnPlaceUnfamiliar;
			SyncBus.Activated -= OnBusActivated;
			SyncBus.Deactivated -= OnBusDeactivated;
			SyncBus.AuthorityChanged -= OnAuthorityChanged;
			MainXRRig.Recentered -= OnRecentered;
			Sync.Unregister();
			Walls.Unregister();
			Objects.Unregister();
			shown?.Dispose();
			lifetime.Dispose();
			Instance = null;
		}

		private void OnApplicationQuit() => SaveOnShutdown();

		private void SaveOnShutdown()
		{
			if (shuttingDown || Instance != this) return;
			shuttingDown = true;
			SaveSynchronously();
		}

		private void OnApplicationPause(bool paused)
		{
			if (paused && Instance == this && !shuttingDown) SaveSynchronously();
		}

		private void SaveSynchronously()
		{
			CancelAutosaves();
			if (showingSessionSpace)
			{
				KeepSessionSpace(forceVisualSave: true, synchronousVisual: true);
				return;
			}
			forceVisualSave = true;
			Save(synchronousVisual: true);
		}

		private void OnRecentered()
		{
			Discovery.Invalidate();
			colocationManager.TrackingOriginChanged();
			SpacesChanged.Invoke();
		}

		// ------- showing ---------------------------------------------

		private void RenewShownToken()
		{
			shown?.Cancel();
			shown?.Dispose();
			shown = new CancellationTokenSource();
		}

		private void Show(Space next, Map nextMap, bool guessed = false)
		{
			DiscardUnconfirmedGuess();
			ForgetShownMapIfEmpty();
			Space left = space;
			RenewShownToken();
			beforeGuess = guessed ? next?.Copy() : null;
			replaceableSpaceId = null;
			space = next;
			if (space != null) space.lastUsed = DateTime.UtcNow.Ticks;
			SetMap(nextMap);
			RestartAlignment();
			if (space != null && colocationManager.VisualProvider)
				colocationManager.VisualProvider.Note($"Space: showing {space.name} ({space.id.Substring(0, 8)}){(store.HasVisualMap(space.id) ? ", has a saved map" : ", no saved map")}");
			if (space != null) visualMaps.LoadAndRelocalize(space, shown.Token, OnRelocalizationFailed, loaded => loaded.id == beforeGuess?.id);
			SpaceChanged.Invoke();
			MapChanged.Invoke();
			if (left != null && left != space && !spaces.Contains(left)) Forget(left);
		}

		private void DiscardUnconfirmedGuess()
		{
			if (beforeGuess == null) return;
			int index = spaces.IndexOf(space);
			if (index >= 0)
			{
				spaces[index] = beforeGuess;
				spaces.Sort(ByLastUsed);
			}
			space = beforeGuess;
			map = null;
			beforeGuess = null;
		}

		private void RestartAlignment()
		{
			colocationManager.StopAlignment();
			visualMaps.Invalidate(changingFrame: true);
			// before alignment starts again: what was built in the old frame must not be there to relocalize against
			FrameChanged.Invoke();
			if (space != null) colocationManager.StartAlignment();
		}

		// a map left with nothing placed in it is not kept
		private void ForgetShownMapIfEmpty()
		{
			if (map != null && !map.HasObjects) space?.maps.Remove(map);
		}

		/// <summary>Erases everything saved of the space.</summary>
		private void Forget(Space target)
		{
			Discovery.Forget(target.id);
			store.Delete(target.id);
		}

		private void OnPlaceUnfamiliar()
		{
			if (space != null) OnRelocalizationFailed(space);
		}

		private void HandleRelocalized(Space restored)
		{
			if (restored != space || shown == null) return;
			if (beforeGuess != null)
			{
				beforeGuess = null;
				MarkDirty();
			}
			envScans.Restore(restored, shown.Token).RunUntilCancelled();
		}

		/// <summary>
		/// The shown space's map didn't relocalize: the headset is not in it. It is rejected for
		/// this room. A space startup only guessed at is backed out of, and startup guesses again;
		/// any other is replaced by a blank space, a host's session moving with it. Its map file is
		/// left as last saved, and nothing done during a guess is saved to it. A client shows the
		/// host's space whatever it sees, and a round is played out where it began.
		/// </summary>
		private void OnRelocalizationFailed(Space failed)
		{
			if (failed != space || showingSessionSpace) return;
			Discovery.Reject(failed.id);
			SpacesChanged.Invoke();
			if (Role == SpaceRole.Client || RoundInProgress) return;
			Debug.Log($"[{nameof(SpaceManager)}] space {failed.id} ({failed.name}) didn't relocalize: this room is not that space");
			if (colocationManager.VisualProvider) colocationManager.VisualProvider.Note($"Space: {failed.name} didn't relocalize, rejected for this room");
			dirty = false;
			bool guessed = beforeGuess != null;
			if (!guessed) store.Save(failed);
			if (guessed && Role == SpaceRole.Offline)
			{
				Show(null, null);
				Startup(lifetime.Token).RunUntilCancelled();
			}
			else ShowBlankSpace();
		}

		private void SetMap(Map next)
		{
			map = next ?? (space != null ? AddMap(space) : null);
			Walls.MapReplaced();
			if (map != null) map.lastUsed = DateTime.UtcNow.Ticks;
			MapRevision = Guid.NewGuid();
			if (Role == SpaceRole.Host)
			{
				changingMap = true;
				changeStarted = Time.unscaledTime;
			}
			Objects.Replace(map?.objects ?? new List<MapObjectRecord>());
		}

		private void ShowMap(Map next)
		{
			ForgetShownMapIfEmpty();
			SetMap(next);
			MapChanged.Invoke();
		}

		/// <summary>
		/// A client renders the host's space as the header describes it. A new space or frame
		/// starts alignment over; the same frame with new content is taken in place. The local
		/// space is saved once, before the first session space replaces it.
		/// </summary>
		internal void ShowSessionSpace(Space incoming, Guid mapRevision, bool changing)
		{
			if (Role != SpaceRole.Client) return;
			if (sessionCopyAligned && !StandsAlignedInSessionSpace) KeepSessionSpace(forceVisualSave: false);
			if (!showingSessionSpace)
			{
				// The host supplies the visual map even when the space and frame IDs match.
				shown?.Cancel();
				ForgetShownMapIfEmpty();
				Save();
				localSpaceIsUnconfirmedGuess = beforeGuess != null;
				DiscardUnconfirmedGuess();
				localSpace = space;
				Objects.RemoveLocalObjects();
				showingSessionSpace = true;
			}
			if (incoming == null)
			{
				if (space != null) ShowSession(null, null);
				return;
			}
			Map next = incoming.maps.Count > 0 ? incoming.maps[0] : null;
			if (space == null || space.id != incoming.id || space.frameId != incoming.frameId)
			{
				MapRevision = mapRevision;
				ShowSession(incoming, next);
				return;
			}
			bool mapChanged = map?.id != next?.id || MapRevision != mapRevision;
			// Even in the same frame, the saved copy must stay separate until alignment.
			if (space == localSpace)
			{
				RenewShownToken();
				visualMaps.Invalidate(changingFrame: true);
				incoming.matchSettings = space.matchSettings;
				space = incoming;
			}
			else
			{
				space.name = incoming.name;
				space.maps = incoming.maps;
			}
			map = next;
			Walls.MapReplaced();
			MapRevision = mapRevision;
			QueueSessionCopy();
			SpaceChanged.Invoke();
			if (mapChanged) MapChanged.Invoke();
		}

		private void QueueSessionCopy()
		{
			sessionCopyPending = space != null && space.HasPlacedObjects;
			sessionCopyAligned = false;
			HandleAlignmentConfirmed();
		}

		private void HandleAlignmentConfirmed()
		{
			if (!showingSessionSpace || !sessionCopyPending || !StandsAlignedInSessionSpace) return;
			// A disconnect can drop tracking before the pending layout is flushed.
			sessionCopyAligned = true;
			MarkDirty();
		}

		/// <summary>
		/// A client keeps the host's space once it has objects and this headset is aligned in it:
		/// the space file, and the visual map this headset mirrors, so the room is recognized
		/// alone later. The copy replaces the space this device showed before joining, which is
		/// deleted with everything saved of it.
		/// </summary>
		private void KeepSessionSpace(bool forceVisualSave, bool synchronousVisual = false)
		{
			if (!showingSessionSpace || space == null) return;
			bool aligned = StandsAlignedInSessionSpace;
			if (!space.HasPlacedObjects || (!sessionCopyAligned && !aligned))
			{
				// Only local preferences can be saved before alignment.
				if (!dirty) return;
				dirty = false;
				Space saved = FindSpace(space.id);
				if (saved == null) return;
				saved.matchSettings = space.matchSettings;
				if (!store.Save(saved)) MarkDirty();
				return;
			}
			if (dirty || sessionCopyPending)
			{
				dirty = false;
				Space kept = space.Copy();
				kept.lastUsed = DateTime.UtcNow.Ticks;
				kept.NoteAccessPoint(ConnectedAccessPoint.Id);
				if (!store.Save(kept))
				{
					MarkDirty();
					return;
				}
				sessionCopyPending = false;
				sessionCopyAligned = false;
				Space replaced = localSpaceIsUnconfirmedGuess ? null : localSpace;
				localSpaceIsUnconfirmedGuess = false;
				spaces.RemoveAll(saved => saved.id == kept.id || saved == replaced);
				spaces.Insert(0, kept);
				localSpace = kept;
				if (replaced != null && replaced.id != kept.id) Forget(replaced);
				SpacesChanged.Invoke();
			}
			if (aligned) SaveVisualMap(forceVisualSave, synchronousVisual);
		}

		private void ShowSession(Space next, Map nextMap)
		{
			if (dirty) KeepSessionSpace(forceVisualSave: false);
			dirty = false;
			if (next != null)
			{
				Space previous = space?.id == next.id ? space : FindSpace(next.id);
				if (previous != null) next.matchSettings = previous.matchSettings;
			}
			RenewShownToken();
			space = next;
			map = nextMap;
			Walls.MapReplaced();
			RestartAlignment();
			QueueSessionCopy();
			SpaceChanged.Invoke();
			MapChanged.Invoke();
		}

		private void Publish()
		{
			if (Role == SpaceRole.Host) Sync.Publish(space, map, MapRevision, changingMap);
		}

		// ------- saving ----------------------------------------------

		public void SetMatchSettings(MatchSettings settings)
		{
			if (space == null) return;
			space.matchSettings = settings;
			MarkDirty();
		}

		/// <summary>Writes the shown space soon, coalescing a burst of edits into one write.</summary>
		public void MarkDirty()
		{
			if (dirty) return;
			dirty = true;
			saveDue = Time.unscaledTime + saveDebounceSeconds;
		}

		/// <summary>An edit changed the scene's objects: they become the shown map, written soon. A client's edits are the host's to record.</summary>
		public void ObjectsEdited()
		{
			if (map == null || Role == SpaceRole.Client) return;
			replaceableSpaceId = null;
			map.objects = Objects.Capture();
			ListShownSpaceWhileSaved();
			MarkDirty();
		}

		/// <summary>An edit changed the shown map's walls, which live in the map itself: written soon, and shown to the session at once.</summary>
		public void WallsEdited()
		{
			if (map == null || Role == SpaceRole.Client) return;
			replaceableSpaceId = null;
			ListShownSpaceWhileSaved();
			MarkDirty();
			Publish();
		}

		/// <summary>Writes the space. A client never saves the host's space.</summary>
		public bool Save() => Save(synchronousVisual: false);

		// the outgoing space's visual map is written whatever the save interval says
		private void SaveBeforeLeaving()
		{
			forceVisualSave = true;
			Save();
		}

		private bool Save(bool synchronousVisual)
		{
			if (showingSessionSpace) return true;
			dirty = false;
			if (space == null) return true;
			if (beforeGuess != null)
			{
				forceVisualSave = false;
				Publish();
				return true;
			}
			if (ColocationManager.IsLocalized) space.NoteAccessPoint(ConnectedAccessPoint.Id);
			ListShownSpaceWhileSaved();
			if (!store.Save(space))
			{
				if (!shuttingDown) MarkDirty();
				return false;
			}
			if (store.Keeps(space)) SaveVisualMap(forceVisualSave || shuttingDown, synchronousVisual || shuttingDown);
			forceVisualSave = false;
			Publish();
			return true;
		}

		private void ListShownSpaceWhileSaved()
		{
			if (space == null || showingSessionSpace || beforeGuess != null) return;
			bool saved = store.Keeps(space);
			if (saved == spaces.Contains(space)) return;
			if (saved) spaces.Insert(0, space);
			else
			{
				spaces.Remove(space);
				visualMaps.Invalidate();
				envScans.CancelAutosave();
				Discovery.Forget(space.id);
			}
			SpacesChanged.Invoke();
		}

		private void SaveVisualMap(bool force, bool synchronous)
		{
			if (beforeGuess != null) return;
			if (!force && !synchronous && (!isActiveAndEnabled || RoundInProgress)) return;
			visualMaps.Save(space, force, synchronous, shown.Token);
			// A switch or pause keeps the last complete scan. A fresh GPU capture needs several frames.
			if (!force && !synchronous && visualMaps.CanSaveScan(space))
				envScans.Checkpoint(space, visualMaps.SaveInterval, shown.Token);
		}

		private bool ShownSpaceIsReplaceable => space != null && space.id == replaceableSpaceId &&
			Role == SpaceRole.Offline && !RoundInProgress && !showingSessionSpace && ColocationManager.IsLocalized;

		// one keyframe a second at most, and only while a fresh blank space is shown
		private async Awaitable ReplaceWithRecognizedSpaces(CancellationToken token)
		{
			VisualKeyframe scored = null;
			while (true)
			{
				await Awaitable.WaitForSecondsAsync(1f, token);
				VisualMap visualMap = VisualLocalizer.Instance ? VisualLocalizer.Instance.Map : null;
				if (!ShownSpaceIsReplaceable || visualMap == null || visualMap.Count == 0 || visualMap.Count > MaxKeyframesToReplace)
				{
					Discovery.StopRecognizing();
					continue;
				}

				VisualKeyframe newest = visualMap.Keyframes[visualMap.Count - 1];
				if (newest == scored) continue;
				scored = newest;
				Space shownWhenAsked = space;
				Space recognized = await Discovery.RecognizeAsync(spaces, space, newest);
				if (recognized != null && space == shownWhenAsked && ShownSpaceIsReplaceable) ReplaceShownSpace(recognized);
			}
		}

		// what the blank space mapped is a few keyframes of a place already saved. If the saved
		// map fails to relocalize, startup's back-out shows a blank space again
		private void ReplaceShownSpace(Space recognized)
		{
			Show(recognized, MostRecentMap(recognized), guessed: true);
			Discovery.StopRecognizing();
			spaces.Sort(ByLastUsed);
			SpacesChanged.Invoke();
			Save();
		}

		// ------- space commands --------------------------------------

		private Space FindSpace(string id) => spaces.Find(s => s.id == id);

		private string ManageBlocker() =>
			Role == SpaceRole.Client ? L("blocker.only-the-host-can-change-the-map") :
			RoundInProgress ? L("blocker.not-during-a-round") : null;

		public string LoadSpaceBlocker(string id)
		{
			string blocker = ManageBlocker();
			if (blocker != null) return blocker;
			if (FindSpace(id) == null) return L("blocker.map-is-missing");
			if (!HeadsetConfiguration.IsOperatorDevice && Discovery.GetPresence(id) == MapPresence.Elsewhere) return L("blocker.map-belongs-to-another-room");
			return null;
		}

		public bool LoadSpace(string id)
		{
			if (LoadSpaceBlocker(id) != null) return false;
			Space target = FindSpace(id);
			if (target == space) return true;
			SaveBeforeLeaving();
			Show(target, MostRecentMap(target));
			spaces.Sort(ByLastUsed);
			SpacesChanged.Invoke();
			return Save();
		}

		public string NewSpaceBlocker() => ManageBlocker();

		public bool NewSpace()
		{
			if (NewSpaceBlocker() != null) return false;
			SaveBeforeLeaving();
			ShowFreshSpace();
			SpacesChanged.Invoke();
			return Save();
		}

		private void ShowFreshSpace() => Show(Space.Create(GenerateSpaceName()), null);

		public string DeleteSpaceBlocker(string id) =>
			ManageBlocker() ?? (FindSpace(id) == null ? L("blocker.map-is-missing") : null);

		/// <summary>Deletes a space, its maps and its visual map. Deleting the shown space shows a fresh one.</summary>
		public bool DeleteSpace(string id)
		{
			if (DeleteSpaceBlocker(id) != null) return false;
			Space target = FindSpace(id);
			spaces.Remove(target);
			bool deletingShownSpace = target == space;
			if (deletingShownSpace) ShowFreshSpace();
			else Forget(target);
			bool deleted = store.Delete(id);
			SpacesChanged.Invoke();
			if (deletingShownSpace) Save();
			return deleted;
		}

		public string RenameSpaceBlocker() =>
			space == null ? L("space.load-first") : Role == SpaceRole.Client ? L("blocker.only-the-host-can-rename-the-map") : null;

		public bool RenameSpace(string name)
		{
			if (RenameSpaceBlocker() != null || string.IsNullOrWhiteSpace(name)) return false;
			replaceableSpaceId = null;
			space.name = TrimName(name);
			SpaceChanged.Invoke();
			SpacesChanged.Invoke();
			return Save();
		}

		// ------- map commands ----------------------------------------

		private Space OwnerOf(string mapId) => spaces.Find(s => s.FindMap(mapId) != null);

		public string LoadMapBlocker(string id)
		{
			string blocker = ManageBlocker();
			if (blocker != null) return blocker;
			Space owner = OwnerOf(id);
			if (owner == null) return L("blocker.map-is-missing");
			if (owner != space) return LoadSpaceBlocker(owner.id);
			return map?.id == id ? L("blocker.already-loaded") : null;
		}

		/// <summary>Shows a map, loading its space first when it belongs to another one.</summary>
		public bool LoadMap(string id)
		{
			if (LoadMapBlocker(id) != null) return false;
			Space owner = OwnerOf(id);
			if (owner != space)
			{
				SaveBeforeLeaving();
				Show(owner, owner.FindMap(id));
				spaces.Sort(ByLastUsed);
				SpacesChanged.Invoke();
			}
			else
			{
				Save();
				ShowMap(owner.FindMap(id));
			}
			return Save();
		}

		public string NewMapBlocker() => ManageBlocker() ?? (space == null ? L("space.load-first") : null);

		public bool NewMap()
		{
			if (NewMapBlocker() != null) return false;
			replaceableSpaceId = null;
			Save();
			ShowMap(AddMap(space));
			SpacesChanged.Invoke();
			return Save();
		}

		public bool DuplicateMap(string id)
		{
			if (NewMapBlocker() != null) return false;
			Map source = space.FindMap(id);
			if (source == null) return false;
			Save();
			Map copy = Map.Create(TrimName(source.name + " (copy)"));
			copy.objects.AddRange(source.objects);
			space.maps.Add(copy);
			ShowMap(copy);
			SpacesChanged.Invoke();
			return Save();
		}

		public string DeleteMapBlocker(string id) =>
			id == null ? L("blocker.no-map-selected") : ManageBlocker() ?? (OwnerOf(id) == null ? L("blocker.map-is-missing") : null);

		/// <summary>Deletes a saved map, and its space when nothing else keeps it. Deleting the shown map shows a new empty one.</summary>
		public bool DeleteMap(string id)
		{
			if (DeleteMapBlocker(id) != null) return false;
			Space owner = OwnerOf(id);
			Map target = owner.FindMap(id);
			owner.maps.Remove(target);
			if (target == map) ShowMap(null);
			bool saved;
			if (owner == space) saved = Save();
			else if (store.Keeps(owner)) saved = store.Save(owner);
			else
			{
				spaces.Remove(owner);
				Forget(owner);
				saved = store.Delete(owner.id);
			}
			SpacesChanged.Invoke();
			return saved;
		}

		public string RenameMapBlocker() =>
			map == null ? L("blocker.no-map-selected") : Role == SpaceRole.Client ? L("blocker.only-the-host-can-rename-the-map") : null;

		public bool RenameMap(string name)
		{
			if (RenameMapBlocker() != null || string.IsNullOrWhiteSpace(name)) return false;
			map.name = TrimName(name);
			MapChanged.Invoke();
			SpacesChanged.Invoke();
			return Save();
		}

		private Map AddMap(Space owner)
		{
			Map created = Map.Create(GenerateMapName(owner));
			owner.maps.Add(created);
			return created;
		}

		private static Map MostRecentMap(Space owner)
		{
			Map best = null;
			foreach (Map candidate in owner.maps)
				if (best == null || candidate.lastUsed > best.lastUsed) best = candidate;
			return best;
		}

		private static int ByLastUsed(Space a, Space b) =>
			a.lastUsed == b.lastUsed ? string.CompareOrdinal(a.id, b.id) : b.lastUsed.CompareTo(a.lastUsed);

		private static string TrimName(string name)
		{
			string trimmed = name.Trim();
			return trimmed.Substring(0, Mathf.Min(Space.MaxNameLength, trimmed.Length));
		}

		private string GenerateSpaceName()
		{
			int highest = 0;
			foreach (Space candidate in spaces)
				if (candidate.name != null && candidate.name.StartsWith(Space.GeneratedNamePrefix) && int.TryParse(candidate.name.Substring(Space.GeneratedNamePrefix.Length), out int n)) highest = Math.Max(highest, n);
			return $"{Space.GeneratedNamePrefix}{highest + 1}";
		}

		private string GenerateMapName(Space owner)
		{
			int highest = 0;
			foreach (Space candidate in spaces)
				foreach (Map existing in candidate.maps)
					if (existing.name != null && existing.name.StartsWith("Map ") && int.TryParse(existing.name.Substring(4), out int n)) highest = Math.Max(highest, n);
			return $"Map {highest + 1}";
		}

		// ------- sessions ---------------------------------------------

		private void OnBusActivated()
		{
			sessionGeneration++;
			alignedAtDisconnect = false;
			Discovery.Invalidate();
			Save();
			if (SyncBus.IsAuthority)
			{
				Objects.SpawnLocalObjects();
				Publish();
			}
			else localSpace = space; // the host's space arrives with its header
			SpacesChanged.Invoke();
			SpaceChanged.Invoke();
		}

		private void OnAuthorityChanged(bool authority)
		{
			if (authority)
			{
				Objects.SpawnLocalObjects();
				Publish();
			}
			SpaceChanged.Invoke();
		}

		private void OnBusDeactivated()
		{
			CancelAutosaves();
			sessionGeneration++;
			changingMap = false;
			// Offline authority ends the joiner's alignment watch during shutdown.
			alignedAtDisconnect = showingSessionSpace && colocationManager.HasConfirmedAlignment;
			KeepSessionSpace(forceVisualSave: true);
			sessionCopyPending = false;
			sessionCopyAligned = false;
			if (!showingSessionSpace) Save();
			RestoreAfterSession(sessionGeneration, lifetime.Token).RunUntilCancelled();
			SpaceChanged.Invoke();
			SpacesChanged.Invoke();
		}

		// once NGO has destroyed the session's objects: a client's own last space comes back,
		// and a host's map gets its objects back as local ones
		private async Awaitable RestoreAfterSession(int generation, CancellationToken token)
		{
			do
			{
				await Awaitable.NextFrameAsync(token);
				if (generation != sessionGeneration) return;
			}
			while (NetworkManager.Singleton && (NetworkManager.Singleton.IsListening || NetworkManager.Singleton.ShutdownInProgress));
			if (!showingSessionSpace)
			{
				Objects.Replace(map?.objects ?? new List<MapObjectRecord>());
				return;
			}
			showingSessionSpace = false;
			Space local = localSpace;
			bool guessed = localSpaceIsUnconfirmedGuess;
			localSpace = null;
			localSpaceIsUnconfirmedGuess = false;
			if (StandsAlignedInSessionSpace) KeepShowingSessionSpace(local);
			else
			{
				// the session's space is the host's: nothing of it is this device's to forget. What was
				// kept of it is local, shown next as this device's own
				space = null;
				map = null;
				Show(local, local != null ? MostRecentMap(local) : null, guessed);
			}
			Save();
			if (space == null) Startup(lifetime.Token).RunUntilCancelled();
		}

		private bool StandsAlignedInSessionSpace => space != null && (SyncBus.Active || alignedAtDisconnect) &&
			colocationManager.HasConfirmedAlignment;

		/// <summary>
		/// The session's space stays shown as this device's own, in the frame the headset stands
		/// aligned in: nothing realigns. <paramref name="local"/> is the copy kept of it, or the
		/// space shown before joining when the session's was not worth a file.
		/// </summary>
		private void KeepShowingSessionSpace(Space local)
		{
			bool kept = local != null && local.id == space.id && local.frameId == space.frameId;
			space = kept ? local : space.Copy();
			space.lastUsed = DateTime.UtcNow.Ticks;
			RenewShownToken();
			replaceableSpaceId = null;
			SetMap(MostRecentMap(space));
			SpaceChanged.Invoke();
			MapChanged.Invoke();
			if (local != null && local != space && !spaces.Contains(local)) Forget(local);
		}

		// ------- startup ---------------------------------------------

		// A healthy completed probe may reuse one blank space. A failed probe never means an empty room.
		private async Awaitable Startup(CancellationToken token)
		{
			if (HeadsetConfiguration.IsOperatorDevice)
			{
				if (space == null && Role != SpaceRole.Client) ShowLastOrNewSpace();
				return;
			}
#if UNITY_EDITOR
			if (MainXRRig.Instance && !XRSettings.enabled)
			{
				RestoreLastSpaceForSimulation();
				return;
			}
#endif
			while (!token.IsCancellationRequested && Role != SpaceRole.Client && space == null)
			{
				await ProbeAndLoad(token);
				if (space == null) await Awaitable.WaitForSecondsAsync(2f, token);
			}
		}

#if UNITY_EDITOR
		/// <summary>Simulation has no room to recognize: the last space, or a new one.</summary>
		public bool RestoreLastSpaceForSimulation()
		{
			if (!MainXRRig.Instance || XRSettings.enabled || SyncBus.Active || space != null) return true;
			return ShowLastOrNewSpace();
		}
#endif

		private bool ShowLastOrNewSpace() => spaces.Count > 0 ? LoadSpace(spaces[0].id) : NewSpace();

		private async Awaitable ProbeAndLoad(CancellationToken token)
		{
			if (Role == SpaceRole.Client || space != null || !ColocationManager.TrackingReady) return;
			ProbeResult result = await Discovery.ProbeAsync(spaces, token);
			SpacesChanged.Invoke();
			if (token.IsCancellationRequested || Role == SpaceRole.Client || space != null) return;
			switch (result.outcome)
			{
				case ProbeOutcome.Matches:
					if (LoadSpaceBlocker(result.best.id) == null) ReplaceShownSpace(result.best);
					return;
				case ProbeOutcome.NoMatches:
					if (NewSpaceBlocker() == null) ShowBlankSpace();
					return;
			}
		}

		/// <summary>The room is none of the saved spaces: shows a new one.</summary>
		private bool ShowBlankSpace()
		{
			ShowFreshSpace();
			replaceableSpaceId = space.id;
			SpacesChanged.Invoke();
			return Save();
		}

		/// <summary>Asks the room which saved spaces are here, for the picker. Offline only; a session's space is the host's.</summary>
		public async Awaitable ProbeSpaces(CancellationToken token = default)
		{
			if (Role != SpaceRole.Offline) return;
			await Discovery.ProbeAsync(spaces, token);
			SpacesChanged.Invoke();
		}

		public MapPresence GetSpacePresence(string id) => Discovery.GetPresence(id);
	}
}
