using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// The local player's own state - health, life and respawn rules. It knows nothing
	/// about the networked avatar; LocalAvatarMirror owns that seam and feeds this.
	/// </summary>
	[DefaultExecutionOrder(-100)]
	public class MainPlayer : MonoBehaviour
	{
		private const float MaxHealth = MatchSettings.MaxHealth;
		private const float DesaturationLevels = 255;
		private const int FlashRednessLevels = 16;

		// todo move this into another component. this really doesn't belong here
		// private OVRPassthroughLayer passthroughLayer;
		public bool redDamagedVision = true;
		[SerializeField, Min(0.01f)] private float damageFlashDuration = 0.25f;
		[SerializeField, Range(0f, 1f)] private float damageFlashStrength = 0.75f;
		private float damageFlash;

		public static MainPlayer Instance { get; private set; }

		public float Health { get; private set; } = MaxHealth;
		public bool IsAlive { get; private set; } = true;
		public bool IsInFriendlyBase { get; private set; }
		public byte Team { get; private set; }

		/// <summary>Whether the participating player has a valid spatial presence in the match.</summary>
		public bool IsInPlay => hasSpatialPresence && !IsTeamlessDuringMatch;

		public bool CanFire => IsInPlay && IsAlive && !IsHeadInWall && MatchReferee.WeaponsAreLive;

		/// <summary>The player's head is in a virtual wall: they can neither see nor fire.</summary>
		public bool IsHeadInWall { get; set; }

		/// <summary>A player who has not joined a team sits out until they do.</summary>
		public bool IsTeamlessDuringMatch =>
			Team == 0 && MatchReferee.State != MatchState.NotPlaying;

		private bool hasSpatialPresence;

		public float LastDeathTime { get; private set; }

		public static event Action<ulong> Died = delegate { };
		public static event Action Respawned = delegate { };
		public static event Action Damaged = delegate { };
		public static event Action<byte> TeamChanged = delegate { };
		public static event Action<bool> FriendlyBaseChanged = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			Instance = null;
			Died = delegate { };
			Respawned = delegate { };
			Damaged = delegate { };
			TeamChanged = delegate { };
			FriendlyBaseChanged = delegate { };
		}

		private void Awake()
		{
			Instance = this;

			// passthroughLayer = FindFirstObjectByType<OVRPassthroughLayer>();
		}

		private void Start()
		{
			Subscribe();
			if (PassthroughStylingFeature.IsColorLutSupported)
				PassthroughStylingFeature.PrepareTintRampAsync(Color.white, Color.red, FlashRednessLevels,
					destroyCancellationToken).RunUntilCancelled();
		}

		private void OnEnable()
		{
			if (didStart)
				Subscribe();
		}

		private void Subscribe()
		{
			MatchReferee.StateChanged += HandleMatchStateChange;
			HandleMatchStateChange(MatchReferee.State);
		}

		private void OnDisable() => MatchReferee.StateChanged -= HandleMatchStateChange;

		private void OnDestroy()
		{
			if (Instance == this)
				Instance = null;
		}

		private void Update()
		{
			if (!IsInPlay)
			{
				ClearPassthroughEffects();
				return;
			}

			// health
			if (redDamagedVision)
			{
				float saturationLoss = 1f - Mathf.Clamp01(Health / MaxHealth);
				float flash = damageFlash * damageFlashStrength;

				// One blend toward a tinted grayscale: desaturate by health lost, then flash red on top
				float grayscaleAmount = 1f - (1f - flash) * (1f - saturationLoss);
				float flashRedness = grayscaleAmount > 0f ? flash / grayscaleAmount : 0f;

				grayscaleAmount = Mathf.Round(grayscaleAmount * DesaturationLevels) / DesaturationLevels;
				flashRedness = Mathf.Round(flashRedness * FlashRednessLevels) / FlashRednessLevels;

				PassthroughStylingFeature.SetStyle(
					tint: Color.Lerp(Color.white, Color.red, flashRedness),
					tintAmount: grayscaleAmount,
					newEdgeTint: new Color(1f, 0f, 0f, flash));

				damageFlash = Mathf.MoveTowards(damageFlash, 0f,
					Time.deltaTime / Mathf.Max(0.01f, damageFlashDuration));
			}
			else
			{
				ClearPassthroughEffects();
			}

			if (IsAlive) Health += MatchReferee.Settings.healthRegenPerSecond * Time.deltaTime;

			Health = Mathf.Clamp(Health, 0, MaxHealth);

			// respawn timer
			if (!IsAlive && MatchReferee.State != MatchState.RoundBreak)
			{
				MatchSettings settings = MatchReferee.Settings;
				float timeSinceDeath = Time.time - LastDeathTime;
				bool timeCheck = timeSinceDeath > settings.respawnSeconds;

				bool conditionCheck = settings.respawnCondition switch
				{
					RespawnCondition.InBases => IsInFriendlyBase,
					RespawnCondition.NextRound => false,
					_ => true,
				};

				if (timeCheck && conditionCheck)
					Respawn();
			}
		}

		private void HandleMatchStateChange(MatchState state)
		{
			if (state is MatchState.Mustering or MatchState.Countdown)
				Respawn();
		}

		public void SetInPlay(bool inPlay)
		{
			hasSpatialPresence = inPlay;

			if (inPlay)
				return;

			SetInFriendlyBase(false);
			ClearPassthroughEffects();
		}

		private readonly int[] grenadesSpent = new int[2];
		public int GrenadesSpent(Handedness hand) => grenadesSpent[(int)hand];
		public void SpendGrenade(Handedness hand) => grenadesSpent[(int)hand]++;
		public event Action GrenadesRefilled = delegate { };

		private void RefillGrenades()
		{
			Array.Clear(grenadesSpent, 0, grenadesSpent.Length);
			GrenadesRefilled.Invoke();
		}

		public void SetInFriendlyBase(bool inFriendlyBase)
		{
			if (IsInFriendlyBase == inFriendlyBase) return;
			IsInFriendlyBase = inFriendlyBase;
			if (inFriendlyBase) RefillGrenades();
			FriendlyBaseChanged.Invoke(inFriendlyBase);
		}

		public void SetTeam(byte team)
		{
			if (Team == team)
				return;

			Team = team;
			TeamChanged.Invoke(team);
		}

		public void Damage(float damage, ulong damagedBy)
		{
			Damaged.Invoke();
			float appliedDamage = MatchReferee.Settings.ApplyDamageMultiplier(damage);
			if (IsAlive && appliedDamage > 0f)
				damageFlash = 1f;
			Health -= appliedDamage;

			if (Health <= 0)
				Kill(damagedBy);
		}

		public void Kill(ulong killerId)
		{
			if (!IsAlive) return;

			IsAlive = false;
			Health = 0;
			LastDeathTime = Time.time;

			Died.Invoke(killerId);
		}

		public void Respawn()
		{
			Health = MaxHealth;
			RefillGrenades();
			ClearPassthroughEffects();
			if (IsAlive) return;

			IsAlive = true;
			Respawned.Invoke();
		}

		private void ClearPassthroughEffects()
		{
			damageFlash = 0f;
			PassthroughStylingFeature.ClearStyle();
		}
	}
}
