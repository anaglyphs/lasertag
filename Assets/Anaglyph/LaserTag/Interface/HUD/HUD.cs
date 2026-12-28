using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Operator;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.XR.Input;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.UILayers;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.XR;

namespace Anaglyph.LaserTag.Interface.HUD
{
	/// <summary>
	/// Head-locked HUD. At most one message is on screen at a time; which one is
	/// decided in <see cref="ResolveMessage"/>. Everything is polled from match,
	/// player and netcode state, so there is no subscription or activation
	/// bookkeeping to keep in sync.
	/// </summary>
	[DefaultExecutionOrder(9999)]
	public class HUD : MonoBehaviour
	{
		private const string Table = "HUDMenu";

		private const float ResultsSeconds = 5;
		private const float ReadyFlashSeconds = 1;
		private const float GoSeconds = 1.5f;

		private const int NoCountdown = -1;
		private const int GoCountdown = 0;

		private enum Style
		{
			None,
			Status,
			Death,
			Countdown,
			Results
		}

		private static readonly string[] StyleClasses =
		{
			null,
			null,
			"message--death",
			"message--countdown",
			null
		};

		/// <summary>
		/// Text described by a localization key, a number, or both (the key
		/// formatted with the number), so it can be compared every frame and
		/// only resolved to a string when it changes. The default is no text.
		/// </summary>
		private readonly struct Text : IEquatable<Text>
		{
			private readonly string key;
			private readonly bool hasNumber;
			private readonly float number;

			private Text(string key, bool hasNumber, float number)
			{
				this.key = key;
				this.hasNumber = hasNumber;
				this.number = number;
			}

			public static Text Key(string key) => new(key, false, 0);
			public static Text Formatted(string key, float number) => new(key, true, number);
			public static Text Number(int number) => new(null, true, number);

			public bool IsNone => key == null && !hasNumber;

			public string Resolve()
			{
				if (key == null)
					return hasNumber ? Mathf.RoundToInt(number).ToString() : "";

				return hasNumber
					? MenuCopy.Format(Table, key, number)
					: MenuCopy.Get(Table, key);
			}

			public bool Equals(Text other) =>
				key == other.key && hasNumber == other.hasNumber && number.Equals(other.number);
		}

		private readonly struct Message
		{
			public readonly Style Style;
			public readonly Text Headline;
			public readonly Text Detail;
			public readonly bool HeadlineFlashing;
			public readonly bool DetailFlashing;

			public Message(Style style, Text headline = default, Text detail = default,
				bool headlineFlashing = false, bool detailFlashing = false)
			{
				HeadlineFlashing = headlineFlashing;
				Style = style;
				Headline = headline;
				Detail = detail;
				DetailFlashing = detailFlashing;
			}

			public static readonly Message None = new(Style.None);
		}

		private MainMenuController menu;
		private VisualElement messageHUD;
		private FlashingLabel headline;
		private FlashingLabel detail;

		private VisualElement resultsHUD;
		private Label resultsTitle;
		private Label resultsRoundLabel;
		private Label[] resultsScores;

		private Style shownStyle;
		private Text? shownHeadline;
		private Text? shownDetail;
		private string shownResultsTitleKey;
		private int shownRound;
		private readonly int[] shownScores = new int[Teams.NumTeams];

		private MatchState lastMatchState;
		private bool wasReady;
		private float resultsHideTime;
		private float readyHideTime;

		private readonly StaticMenuLocalization staticCopy = new();

		private void Start()
		{
			menu = transform.root.GetComponentInChildren<MainMenuController>(true);
			BindStaticCopy();
		}

		private void BindStaticCopy() => staticCopy.Bind(GetComponentInParent<UIDocument>(true).rootVisualElement);

		private void OnEnable()
		{
			if (didStart) BindStaticCopy();
			MenuCopy.Changed += InvalidateShownText;

			messageHUD = HUDElement.Require<VisualElement>(this, "message-hud");
			headline = HUDElement.Require<FlashingLabel>(this, "message-headline");
			detail = HUDElement.Require<FlashingLabel>(this, "message-detail");

			resultsHUD = HUDElement.Require<VisualElement>(this, "results-hud");
			resultsTitle = HUDElement.Require<Label>(this, "results-title");
			resultsRoundLabel = HUDElement.Require<Label>(this, "results-round-label");
			resultsScores = new Label[Teams.NumTeams];
			resultsScores[1] = HUDElement.Require<Label>(this, "results-red-score");
			resultsScores[2] = HUDElement.Require<Label>(this, "results-blue-score");

			lastMatchState = MatchReferee.State;
			wasReady = IsReady();
			resultsHideTime = 0;
			readyHideTime = 0;

			ShowStyle(Style.None);
			InvalidateShownText();
		}

		private void OnDisable()
		{
			staticCopy.Dispose();
			MenuCopy.Changed -= InvalidateShownText;
			ShowStyle(Style.None);
		}

		private void Update()
		{
			TrackResults();
			TrackReadyFlash();

			Message message = ResolveMessage();

			if (message.Style != shownStyle)
				ShowStyle(message.Style);

			if (message.Style == Style.None) return;
			if (message.Style == Style.Results)
			{
				RefreshResults();
				return;
			}

			SetText(headline, ref shownHeadline, message.Headline);
			SetText(detail, ref shownDetail, message.Detail);
			headline.Flashing = message.HeadlineFlashing;
			detail.Flashing = message.DetailFlashing;
		}

		// A round or match ends the moment play stops. Results then hold the
		// screen for their own duration, which outlasts nothing else.
		private void TrackResults()
		{
			MatchState state = MatchReferee.State;

			if (state != lastMatchState)
			{
				if (lastMatchState == MatchState.Playing)
					resultsHideTime = Time.time + ResultsSeconds;
				else if (state == MatchState.Countdown || state == MatchState.Playing)
					resultsHideTime = 0;

				lastMatchState = state;
			}
		}

		private void TrackReadyFlash()
		{
			bool ready = IsReady();

			if (ready && !wasReady)
				readyHideTime = Time.time + ReadyFlashSeconds;

			wasReady = ready;
		}

		private Message ResolveMessage()
		{
			// connecting and aligning block play, so they outrank everything
			if (NetcodeManagement.State == NetcodeState.Connecting && menu != null && menu.SessionVisible && !menu.OnCompanionScreen)
				return Message.None;

			string connectionKey = GetBlockingConnectionKey();
			if (connectionKey != null)
				return new Message(Style.Status, Text.Key(connectionKey),
					connectionKey == AligningKey ? AlignmentHintText(ColocationManager.AlignmentHint) : default);
			if (Time.time < resultsHideTime) return new Message(Style.Results);

			// bare hands cannot hold weapons, so without a controller the player cannot play
			if (AreControllersMissing())
				return new Message(Style.Status, Text.Key("no-controllers.headline"), headlineFlashing: true);

			// a teamless player cannot play or respawn, so this outranks death
			if (MainPlayer.Instance != null)
			{
				if (MainPlayer.Instance.IsTeamlessDuringMatch)
					return new Message(Style.Status, Text.Key("teamless.prompt"), headlineFlashing: true);
				if (!MainPlayer.Instance.IsAlive)
					return GetDeathMessage();
			}

			int countdown = GetCountdown();
			if (countdown != NoCountdown)
				return new Message(Style.Countdown,
					countdown == GoCountdown ? Text.Key("countdown.go") : Text.Number(countdown));

			if (MatchReferee.State == MatchState.Mustering)
				return new Message(Style.Status, Text.Key("muster.prompt"), headlineFlashing: true);

			if (Time.time < readyHideTime) return new Message(Style.Status, Text.Key("ReadyText"));

			return Message.None;
		}

		private static Message GetDeathMessage()
		{
			Text youDied = Text.Key("death.headline");
			MatchSettings settings = MatchReferee.Settings;

			if (settings.respawnCondition == RespawnCondition.NextRound
			    && MatchReferee.State == MatchState.Playing)
				return new Message(Style.Death, youDied, Text.Key("respawn.next-round"));

			float timeToRespawn = settings.respawnSeconds - (Time.time - MainPlayer.Instance.LastDeathTime);

			if (settings.respawnCondition == RespawnCondition.InBases
			    && timeToRespawn <= 0
			    && !MainPlayer.Instance.IsInFriendlyBase)
				return new Message(Style.Death, youDied, Text.Key("respawn.base"), detailFlashing: true);

			int tenths = Mathf.Max(0, Mathf.RoundToInt(timeToRespawn * 10));
			return new Message(Style.Death, youDied, Text.Formatted("respawn.countdown", tenths / 10f));
		}

		private void RefreshResults()
		{
			MatchSettings settings = MatchReferee.Settings;
			int numRounds = settings.GetNumRounds();
			bool multiRound = numRounds > 1;

			string titleKey = MatchReferee.State == MatchState.NotPlaying ? "results.match" : "results.round";
			if (titleKey != shownResultsTitleKey)
			{
				shownResultsTitleKey = titleKey;
				resultsTitle.text = MenuCopy.Get(Table, titleKey);
			}

			HUDElement.SetDisplayed(resultsRoundLabel, multiRound);

			if (multiRound)
			{
				// RoundsPlayed already counts the round being shown
				int round = Mathf.Clamp(MatchReferee.RoundsPlayed, 1, numRounds);
				if (round != shownRound)
				{
					shownRound = round;
					resultsRoundLabel.text = MenuCopy.Format(Table, "match.round", round, numRounds);
				}
			}

			// a match of several rounds is decided by rounds won, not by the
			// score of the round that just ended
			for (byte team = 1; team < Teams.NumTeams; team++)
			{
				int value = multiRound
					? MatchReferee.GetTeamRoundWins(team)
					: MatchReferee.GetTeamScore(team);

				if (value == shownScores[team]) continue;

				shownScores[team] = value;
				resultsScores[team].text = value.ToString();
			}
		}

		private static bool AreControllersMissing() => XRSettings.isDeviceActive && !HandInput.AnyControllerTracked;

		private static bool IsReady()
		{
			return NetcodeManagement.State == NetcodeState.Connected
			       && ColocationManager.IsLocalized;
		}

		private const string AligningKey = "AligningText";

		private static Text AlignmentHintText(AlignmentHint hint) => hint switch
		{
			AlignmentHint.DownloadingMap => Text.Key("aligning.downloading-map"),
			AlignmentHint.LookSlower => Text.Key("aligning.look-slower"),
			AlignmentHint.LookAtDetail => Text.Key("aligning.look-at-detail"),
			AlignmentHint.LookWhereOthersHave => Text.Key("aligning.look-where-others-have"),
			AlignmentHint.LookWherePlayedBefore => Text.Key("aligning.look-where-played-before"),
			AlignmentHint.HoldSteady => Text.Key("aligning.hold-steady"),
			_ => default,
		};

		private static string GetBlockingConnectionKey()
		{
			if (OperatorQRScanner.IsScanning)
				return "ScanningOperatorQRText";

			NetcodeState state = NetcodeManagement.State;

			if (state == NetcodeState.Connecting)
				return "ConnectingText";

			if (state == NetcodeState.Connected && !ColocationManager.IsLocalized)
				return AligningKey;

			// alone with no space shown, nothing is being aligned to
			if (state == NetcodeState.Disconnected && !ColocationManager.IsLocalized && ColocationManager.Instance != null &&
			    ColocationManager.Instance.AlignmentState != ColocationAlignmentState.Stopped)
				return AligningKey;

			return null;
		}

		/// <summary>
		/// The number to show mid-countdown, <see cref="GoCountdown"/> for the
		/// moment play starts, or <see cref="NoCountdown"/>.
		/// </summary>
		private static int GetCountdown()
		{
			if (MatchReferee.Instance == null)
				return NoCountdown;

			float elapsed = MatchReferee.Instance.GetTimeElapsed();

			if (MatchReferee.State == MatchState.Countdown)
				return Mathf.Clamp(Mathf.CeilToInt(-elapsed), 1,
					Mathf.CeilToInt(MatchReferee.CountdownSeconds));

			if (MatchReferee.State == MatchState.Playing && elapsed < GoSeconds)
				return GoCountdown;

			return NoCountdown;
		}

		private void ShowStyle(Style style)
		{
			GetComponent<HeadLockedUIDocument>().HasContent = style != Style.None;
			for (int i = 0; i < StyleClasses.Length; i++)
				if (StyleClasses[i] != null)
					messageHUD.EnableInClassList(StyleClasses[i], i == (int)style);

			HUDElement.SetDisplayed(messageHUD, style != Style.None && style != Style.Results);
			HUDElement.SetDisplayed(resultsHUD, style == Style.Results);
			headline.Flashing = false;
			detail.Flashing = false;

			shownStyle = style;
			InvalidateShownText();
		}

		private void InvalidateShownText()
		{
			shownHeadline = null;
			shownDetail = null;
			shownResultsTitleKey = null;
			shownRound = 0;

			for (int i = 0; i < shownScores.Length; i++)
				shownScores[i] = int.MinValue;
		}

		private static void SetText(Label label, ref Text? shown, Text text)
		{
			if (shown.HasValue && shown.Value.Equals(text)) return;

			shown = text;
			HUDElement.SetDisplayed(label, !text.IsNone);
			label.text = text.Resolve();
		}
	}
}
