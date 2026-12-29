using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Operator;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.Input;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.UILayers;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.XR;

namespace Anaglyph.LaserTag.Interface.HUD
{
	/// <summary>
	/// Head-locked HUD showing the highest-priority message from <see cref="ResolveMessage"/>.
	/// </summary>
	[DefaultExecutionOrder(9999)]
	public class HUD : MonoBehaviour
	{
		private const string Table = "HUDMenu";

		private const float ResultsSeconds = 5;
		private const float ReadyFlashSeconds = 1;
		private const float GoSeconds = 1.5f;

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
		private MatchReferee referee;
		private MainPlayer player;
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

		private int matchRoundCount;
		private bool wasPlaying;
		private bool wasReady;
		private float resultsHideTime;
		private float readyHideTime;

		private readonly StaticMenuLocalization staticCopy = new();

		private void Start()
		{
			menu = transform.root.GetComponentInChildren<MainMenuController>(true);
			referee = MatchReferee.Instance;
			player = MainPlayer.Instance;
			Subscribe();
		}

		private void Subscribe()
		{
			staticCopy.Bind(GetComponentInParent<UIDocument>(true).rootVisualElement);
			MenuCopy.Changed += InvalidateShownText;
			MatchReferee.StateChanged += HandleMatchStateChanged;
			SyncBus.Deactivated += ClearResults;
			HandleMatchStateChanged(MatchReferee.State);
		}

		private void OnEnable()
		{
			messageHUD = HUDElement.Require<VisualElement>(this, "message-hud");
			headline = HUDElement.Require<FlashingLabel>(this, "message-headline");
			detail = HUDElement.Require<FlashingLabel>(this, "message-detail");

			resultsHUD = HUDElement.Require<VisualElement>(this, "results-hud");
			resultsTitle = HUDElement.Require<Label>(this, "results-title");
			resultsRoundLabel = HUDElement.Require<Label>(this, "results-round-label");
			resultsScores = new Label[Teams.NumTeams];
			resultsScores[Teams.Red] = HUDElement.Require<Label>(this, "results-red-score");
			resultsScores[Teams.Blue] = HUDElement.Require<Label>(this, "results-blue-score");

			wasReady = IsReady();
			readyHideTime = 0;

			ShowStyle(Style.None);
			if (didStart) Subscribe();
		}

		private void OnDisable()
		{
			staticCopy.Dispose();
			MenuCopy.Changed -= InvalidateShownText;
			MatchReferee.StateChanged -= HandleMatchStateChanged;
			SyncBus.Deactivated -= ClearResults;
			ClearResults();
			ShowStyle(Style.None);
		}

		private void Update()
		{
			TrackReadyFlash();

			Message message = ResolveMessage();

			if (message.Style != shownStyle)
				ShowStyle(message.Style);

			if (message.Style == Style.None) return;
			if (message.Style == Style.Results)
			{
				RefreshResultsTitle();
				return;
			}

			SetText(headline, ref shownHeadline, message.Headline);
			SetText(detail, ref shownDetail, message.Detail);
			headline.Flashing = message.HeadlineFlashing;
			detail.Flashing = message.DetailFlashing;
		}

		private void ClearResults()
		{
			wasPlaying = false;
			resultsHideTime = 0;
		}

		private void HandleMatchStateChanged(MatchState state)
		{
			if (state == MatchState.Playing)
			{
				// Lobby settings can arrive before the final match state.
				matchRoundCount = MatchReferee.Settings.numRounds;
				wasPlaying = true;
				resultsHideTime = 0;
				return;
			}

			if (state is MatchState.Mustering or MatchState.Countdown)
			{
				ClearResults();
				return;
			}

			if (!wasPlaying) return;
			wasPlaying = false;
			resultsHideTime = Time.time + ResultsSeconds;
			for (byte team = Teams.Red; team < Teams.NumTeams; team++)
			{
				int value = matchRoundCount == 1
					? MatchReferee.GetTeamScore(team)
					: MatchReferee.GetTeamRoundWins(team);
				resultsScores[team].text = value.ToString();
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

			Text controllerWarning = AreControllersMissing() ? Text.Key("no-controllers.headline") : default;
			if (MatchReferee.State == MatchState.Countdown)
			{
				int seconds = Mathf.CeilToInt(-referee.GetTimeElapsed());
				int countdown = Mathf.Clamp(seconds, 1, Mathf.CeilToInt(MatchReferee.CountdownSeconds));
				return new Message(Style.Countdown, Text.Number(countdown), controllerWarning);
			}

			bool teamless = player.IsTeamlessDuringMatch;
			if (teamless || MatchReferee.State == MatchState.Mustering)
				return new Message(Style.Status, Text.Key(teamless ? "teamless.prompt" : "muster.prompt"),
					controllerWarning, headlineFlashing: true);

			if (player.IsAlive && MatchReferee.State == MatchState.Playing && referee.GetTimeElapsed() < GoSeconds)
				return new Message(Style.Countdown, Text.Key("countdown.go"), controllerWarning);

			if (!controllerWarning.IsNone)
				return new Message(Style.Status, controllerWarning, headlineFlashing: true);

			if (!player.IsAlive) return GetDeathMessage();

			if (MatchReferee.State == MatchState.Playing && MatchReferee.BotSpawnBlocked)
				return new Message(Style.Status, Text.Key("bots.blocked"), Text.Key("bots.clear-base"));

			if (Time.time < readyHideTime) return new Message(Style.Status, Text.Key("ReadyText"));

			return Message.None;
		}

		private Message GetDeathMessage()
		{
			Text youDied = Text.Key("death.headline");
			MatchSettings settings = MatchReferee.Settings;

			if (settings.respawnCondition == RespawnCondition.NextRound
			    && MatchReferee.State == MatchState.Playing)
				return new Message(Style.Death, youDied, Text.Key("respawn.next-round"));

			float timeToRespawn = settings.respawnSeconds - (Time.time - player.LastDeathTime);

			if (settings.respawnCondition == RespawnCondition.InBases
			    && timeToRespawn <= 0
			    && !player.IsInFriendlyBase)
				return new Message(Style.Death, youDied, Text.Key("respawn.base"), detailFlashing: true);

			int tenths = Mathf.Max(0, Mathf.RoundToInt(timeToRespawn * 10));
			return new Message(Style.Death, youDied, Text.Formatted("respawn.countdown", tenths / 10f));
		}

		private string ResultsTitleKey()
		{
			if (MatchReferee.State != MatchState.NotPlaying) return "results.round";
			if (matchRoundCount != 1 || MatchReferee.RoundsPlayed == 0) return "results.match";
			if (MatchReferee.GetTeamRoundWins(Teams.Red) > 0) return "results.red-wins";
			if (MatchReferee.GetTeamRoundWins(Teams.Blue) > 0) return "results.blue-wins";
			return "results.draw";
		}

		private void RefreshResultsTitle()
		{
			string titleKey = ResultsTitleKey();
			if (titleKey == shownResultsTitleKey) return;

			shownResultsTitleKey = titleKey;
			resultsTitle.text = MenuCopy.Get(Table, titleKey);
			HUDElement.SetDisplayed(resultsRoundLabel, matchRoundCount > 1);

			if (matchRoundCount > 1)
			{
				int round = Mathf.Clamp(MatchReferee.RoundsPlayed, 1, matchRoundCount);
				resultsRoundLabel.text = MenuCopy.Format(Table, "match.round", round, matchRoundCount);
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
