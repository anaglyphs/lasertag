using System;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// Binds the controls of GameMatchSettingsPage to a <see cref="MatchSettings"/> value.
	/// Shared by the headset menu and the desktop operator panel.
	/// </summary>
	public sealed class MatchSettingsBinder : IDisposable
	{
		private const int EndTimedChoice = 0;
		private const int EndScoreChoice = 1;
		private const int PointsForKillsChoice = 0;
		private const int PointsForFlagCapturesChoice = 1;
		private const int RespawnNextRoundChoice = 0;
		private const int RespawnInBasesChoice = 1;

		private static readonly float[] RoundMinuteChoices = { 1, 2, 3, 5, 7, 10 };
		private static readonly float[] DamageMultiplierChoices = { 0.5f, 1f, 2f };
		private const int MinScoreTarget = 1, MaxScoreTarget = 20;
		private const int MinRounds = 1, MaxRounds = 5;
		private const int InfiniteRoundsChoice = MaxRounds - MinRounds + 1;

		private readonly DetentField pointsField;
		private readonly DetentField endField;
		private readonly DetentField roundTimeField;
		private readonly DetentField scoreTargetField;
		private readonly DetentField roundsField;
		private readonly DetentField damageField;
		private readonly DetentField respawnField;
		private readonly DetentField botsField;
		private readonly string infiniteRoundsLabel;

		private readonly UIEventBindings bindings = new();

		private Maps.Space shownSpace;

		public MatchSettings Settings { get; private set; }
		public Button StartButton { get; }
		/// <summary>Opens map setup, where a menu has one; a menu without hides it.</summary>
		public Button SetupMapButton { get; }

		public MatchSettingsBinder(VisualElement root, string infiniteRoundsLabel = null)
		{
			pointsField = Require<DetentField>(root, "points-field");
			endField = Require<DetentField>(root, "end-field");
			roundTimeField = Require<DetentField>(root, "round-time-field");
			scoreTargetField = Require<DetentField>(root, "score-target-field");
			roundsField = Require<DetentField>(root, "rounds-field");
			damageField = Require<DetentField>(root, "damage-field");
			respawnField = Require<DetentField>(root, "respawn-field");
			botsField = Require<DetentField>(root, "bots-field");
			botsField.SetTicks(MatchSettings.MaxBots - MatchSettings.MinBots + 1);
			botsField.FormatValue = choice => BotCount(choice).ToString();
			StartButton = Require<Button>(root, "start-button");
			SetupMapButton = Require<Button>(root, "setup-map-button");

			roundTimeField.SetSegments(MinutesAddedByEachChoice());
			roundTimeField.FormatValue = choice => $"{(int)RoundMinuteChoices[ClampChoice(choice, RoundMinuteChoices.Length)]}:00";
			scoreTargetField.SetTicks(MaxScoreTarget - MinScoreTarget + 1);
			scoreTargetField.FormatValue = choice => (choice + MinScoreTarget).ToString();
			roundsField.SetSegments(InfiniteRoundsChoice + 1);
			roundsField.AddMarkClass(InfiniteRoundsChoice, "match-segment--arrow");
			roundsField[InfiniteRoundsChoice].Add(new Icon("arrow"));
			this.infiniteRoundsLabel = infiniteRoundsLabel;
			FormatRounds();
			if (infiniteRoundsLabel == null) MenuCopy.Changed += FormatRounds;

			ShowSettings(MatchSettings.DemoGame());
			bindings.Value(pointsField, HandleChoiceChanged);
			bindings.Value(endField, HandleChoiceChanged);
			bindings.Value(roundTimeField, HandleChoiceChanged);
			bindings.Value(scoreTargetField, HandleChoiceChanged);
			bindings.Value(roundsField, HandleChoiceChanged);
			bindings.Value(damageField, HandleChoiceChanged);
			bindings.Value(respawnField, HandleChoiceChanged);
			bindings.Value(botsField, HandleChoiceChanged);
		}

		public void BindToSpace()
		{
			SpaceManager.SpaceChanged += HandleSpaceChanged;
			HandleSpaceChanged();
		}

		private void HandleSpaceChanged()
		{
			Maps.Space space = SpaceManager.Instance?.Space;
			if (space == shownSpace) return;
			shownSpace = space;
			ShowSettings(space?.matchSettings ?? MatchSettings.DemoGame());
		}

		private void ShowSettings(MatchSettings settings)
		{
			pointsField.SetValueWithoutNotify(settings.pointsPerFlagCapture > 0 ? PointsForFlagCapturesChoice : PointsForKillsChoice);
			endField.SetValueWithoutNotify(settings.CheckWinByScore() ? EndScoreChoice : EndTimedChoice);
			roundTimeField.SetValueWithoutNotify(NearestChoice(RoundMinuteChoices, settings.roundTimeSeconds / 60f));
			scoreTargetField.SetValueWithoutNotify(Mathf.Clamp(settings.scoreTarget, MinScoreTarget, MaxScoreTarget) - MinScoreTarget);
			roundsField.SetValueWithoutNotify(settings.HasInfiniteRounds()
				? InfiniteRoundsChoice
				: Mathf.Clamp(settings.GetNumRounds(), MinRounds, MaxRounds) - MinRounds);
			damageField.SetValueWithoutNotify(NearestChoice(DamageMultiplierChoices, settings.damageMultiplier));
			respawnField.SetValueWithoutNotify(settings.respawnCondition == RespawnCondition.NextRound
				? RespawnNextRoundChoice : RespawnInBasesChoice);
			botsField.SetValueWithoutNotify(Mathf.Clamp(settings.botCount, MatchSettings.MinBots, MatchSettings.MaxBots) - MatchSettings.MinBots);
			ReadChoices();
		}

		private void HandleChoiceChanged(ChangeEvent<int> change)
		{
			ReadChoices();
			if (shownSpace != null) SpaceManager.Instance.SetMatchSettings(Settings);
			if (change.target == endField)
				PressClickable.Flash(change.newValue == EndTimedChoice ? roundTimeField : scoreTargetField);
		}

		public void Dispose()
		{
			SpaceManager.SpaceChanged -= HandleSpaceChanged;
			bindings.Dispose();
			MenuCopy.Changed -= FormatRounds;
		}

		// "Endless" follows the language, so it is looked up again when the language changes
		private void FormatRounds()
		{
			string endless = infiniteRoundsLabel ?? MenuCopy.Get("GameMenu", "GameMatchSettingsPage.rounds-field.endless");
			roundsField.FormatValue = choice => choice >= InfiniteRoundsChoice ? endless : (choice + MinRounds).ToString();
		}

		private void ReadChoices()
		{
			bool flags = pointsField.value == PointsForFlagCapturesChoice;
			bool timed = endField.value == EndTimedChoice;
			SetShown(roundTimeField, timed);
			SetShown(scoreTargetField, !timed);

			MatchSettings settings = MatchSettings.DemoGame();
			settings.pointsPerKill = (byte)(flags ? 0 : 1);
			settings.pointsPerFlagCapture = (byte)(flags ? 1 : 0);
			settings.winCondition = timed ? WinCondition.Timer : WinCondition.ReachScore;
			settings.roundTimeSeconds = Mathf.RoundToInt(RoundMinuteChoices[ClampChoice(roundTimeField.value, RoundMinuteChoices.Length)] * 60);
			settings.scoreTarget = (short)Mathf.Clamp(scoreTargetField.value + MinScoreTarget, MinScoreTarget, MaxScoreTarget);
			settings.numRounds = roundsField.value >= InfiniteRoundsChoice
				? (byte)0
				: (byte)Mathf.Clamp(roundsField.value + MinRounds, MinRounds, MaxRounds);
			settings.damageMultiplier = DamageMultiplierChoices[ClampChoice(damageField.value, DamageMultiplierChoices.Length)];
			settings.respawnCondition = respawnField.value == RespawnNextRoundChoice
				? RespawnCondition.NextRound : RespawnCondition.InBases;
			settings.botCount = BotCount(botsField.value);
			Settings = settings;
		}

		private static byte BotCount(int choice) =>
			(byte)Mathf.Clamp(choice + MatchSettings.MinBots, MatchSettings.MinBots, MatchSettings.MaxBots);

		private static void SetShown(VisualElement element, bool shown) =>
			element.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;

		private static float[] MinutesAddedByEachChoice()
		{
			float[] added = new float[RoundMinuteChoices.Length];
			for (int i = 0; i < added.Length; i++)
				added[i] = RoundMinuteChoices[i] - (i == 0 ? 0 : RoundMinuteChoices[i - 1]);
			return added;
		}

		private static int ClampChoice(int choice, int count) => Mathf.Clamp(choice, 0, count - 1);

		private static int NearestChoice(float[] choices, float wanted)
		{
			int nearest = 0;
			for (int i = 1; i < choices.Length; i++)
				if (Mathf.Abs(choices[i] - wanted) < Mathf.Abs(choices[nearest] - wanted))
					nearest = i;
			return nearest;
		}
	}
}
