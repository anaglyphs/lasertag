using System.Collections;
using Anaglyph.LaserTag.Interface;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Menu;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Tests
{
	public class MenuBindingLifetimeTests
	{
		private MenuBindingLifetimeTestWindow window;
		private Locale previousLocale;

		[SetUp]
		public void SetUp()
		{
			previousLocale = LocalizationSettings.SelectedLocale;
			LocalizationSettings.SelectedLocale = AssetDatabase.LoadAssetAtPath<Locale>(
				"Assets/Anaglyph/LaserTag/Localization/English.asset");
			window = ScriptableObject.CreateInstance<MenuBindingLifetimeTestWindow>();
			window.position = new Rect(100, 100, 440, 650);
			window.Show();
		}

		[TearDown]
		public void TearDown()
		{
			window.Close();
			LocalizationSettings.SelectedLocale = previousLocale;
		}

		private VisualElement LoadMatchPage()
		{
			var root = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
				"Assets/Anaglyph/LaserTag/Interface/Main Menu/Game/GameMenu.uxml").CloneTree();
			root.style.flexGrow = 1;
			root.MakeButtonsActOnPress();
			window.rootVisualElement.Add(root);
			root.Q<NavView>("match-nav").RemoveFromClassList("game-menu-hidden");
			root.Q<NavView>("maps-nav").AddToClassList("game-menu-hidden");
			return root;
		}

		[UnityTest]
		public IEnumerator RebindingMatchSettingsLeavesTheDisposedBinderUnchanged()
		{
			var root = LoadMatchPage();
			for (int i = 0; i < 2; i++) yield return null;
			var score = root.Q<DetentField>("score-target-field");
			var damage = root.Q<DetentField>("damage-field");
			DetentField extraBots = root.Q<DetentField>("extra-bots-field");
			var end = root.Q<DetentField>("end-field");
			using var previous = new MatchSettingsBinder(root);
			score.value = 6;
			damage.value = 0;
			extraBots.value = 2;
			end.value = 1;
			MatchSettings saved = previous.Settings;
			Assert.That(saved.scoreTarget, Is.EqualTo(7));
			Assert.That(saved.damageMultiplier, Is.EqualTo(0.5f));
			Assert.That(saved.extraBots, Is.EqualTo(2));
			Assert.That(saved.CheckWinByTimer(), Is.False);

			previous.Dispose();
			previous.Dispose();
			using var current = new MatchSettingsBinder(root);
			score.value = 11;
			damage.value = 2;
			extraBots.value = 1;
			end.value = 0;

			Assert.That(previous.Settings, Is.EqualTo(saved),
				"Controls retained by the panel must not update a disposed owner.");
			Assert.That(current.Settings.scoreTarget, Is.EqualTo(12));
			Assert.That(current.Settings.damageMultiplier, Is.EqualTo(2f));
			Assert.That(current.Settings.extraBots, Is.EqualTo(1));
			Assert.That(current.Settings.CheckWinByScore(), Is.False);
			Assert.That(current.Settings.CheckWinByTimer(), Is.True);
			Assert.That(root.Q<DetentField>("round-time-field").style.display.value, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(score.style.display.value, Is.EqualTo(DisplayStyle.None));
		}

		[UnityTest]
		public IEnumerator RepeatedMenuBindingsStartOneMatchAndStopRespondingWhenDisposed()
		{
			var root = LoadMatchPage();
			for (int i = 0; i < 2; i++) yield return null;
			DetentField extraBots = root.Q<DetentField>("extra-bots-field");
			var score = root.Q<DetentField>("score-target-field");
			int starts = 0;
			int edits = 0;
			MatchSettings submitted = default;

			// Controllers may be disabled and re-enabled while the same document survives.
			for (int cycle = 0; cycle < 3; cycle++)
			{
				root.MakeButtonsActOnPress();
				using var match = new MatchSettingsBinder(root);
				using var events = new UIEventBindings();
				events.Click(match.StartButton, () =>
				{
					starts++;
					submitted = match.Settings;
				});
				events.Value(extraBots, _ => edits++);
				score.value = 7 + cycle;
				extraBots.value = cycle + 1;
				Submit(match.StartButton);
				Assert.That(starts, Is.EqualTo(cycle + 1));
				Assert.That(edits, Is.EqualTo(cycle + 1));
				Assert.That(submitted.scoreTarget, Is.EqualTo(8 + cycle));
				Assert.That(submitted.extraBots, Is.EqualTo(cycle + 1));

				events.Dispose();
				events.Dispose();
				match.Dispose();
				extraBots.value = 0;
				Submit(match.StartButton);
				Assert.That(starts, Is.EqualTo(cycle + 1), "A disabled menu must not start a match.");
				Assert.That(edits, Is.EqualTo(cycle + 1), "A disabled menu must not process field edits.");
			}
		}

		private static void Submit(Button button)
		{
			using (var down = PointerDownEvent.GetPooled(new Event
				{ type = EventType.MouseDown, button = 0, mousePosition = button.worldBound.center }))
				button.SendEvent(down);
			using (var up = PointerUpEvent.GetPooled(new Event
				{ type = EventType.MouseUp, button = 0, mousePosition = button.worldBound.center }))
				button.SendEvent(up);
		}
	}

	public sealed class MenuBindingLifetimeTestWindow : EditorWindow { }
}
