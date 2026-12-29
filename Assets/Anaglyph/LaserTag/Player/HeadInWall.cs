using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Walls;
using Anaglyph.XR;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// Keeps the local player out of virtual walls they could otherwise walk through. The view darkens as the head
	/// nears a wall and goes black inside one, where the player cannot fire; walking all the way through a wall
	/// while weapons are live eliminates them. Map editors are let through, as they walk through walls to build them,
	/// and so are the dead, who walk straight back to base.
	/// </summary>
	[RequireComponent(typeof(MainPlayer))]
	public class HeadInWall : MonoBehaviour
	{
		private const ulong NoKiller = ulong.MaxValue;
		private static readonly int ColorId = Shader.PropertyToID("_Color");

		[SerializeField] private MeshRenderer fadeRenderer;
		[Tooltip("How near the eyes may come to a wall's surface before the view is black")]
		[SerializeField] private float headRadius = .1f;
		[Tooltip("How far beyond the head's radius the view starts darkening")]
		[SerializeField] private float warningDistance = .15f;

		private MainPlayer player;
		private MaterialPropertyBlock fade;
		private readonly WallPassage passage = new();

		private void Awake()
		{
			player = GetComponent<MainPlayer>();
			fade = new MaterialPropertyBlock();
		}

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			MainXRRig.Recentered += WallPassage.ForgetAll;
			SpaceManager.MapChanged += WallPassage.ForgetAll;
			SpaceManager.FrameChanged += WallPassage.ForgetAll;
			ColocationManager.LocalizedChanged += HandleAlignment;
		}

		private static void HandleAlignment(bool localized) => WallPassage.ForgetAll();

		private void OnDisable()
		{
			if (!didStart) return;
			MainXRRig.Recentered -= WallPassage.ForgetAll;
			SpaceManager.MapChanged -= WallPassage.ForgetAll;
			SpaceManager.FrameChanged -= WallPassage.ForgetAll;
			ColocationManager.LocalizedChanged -= HandleAlignment;
			player.IsHeadInWall = false;
			passage.Forget();
			if (fadeRenderer != null) fadeRenderer.gameObject.SetActive(false);
		}

		private void LateUpdate()
		{
			Transform head = LocalRig.Instance != null ? LocalRig.Instance.Head : null;
			if (head == null || !player.IsAlive || MapEditor.MapEditor.IsActive ||
			    !PlayerHeadsetStatus.LocalViewAligned || !ColocationManager.TrackingReady)
			{
				player.IsHeadInWall = false;
				passage.Forget();
				ShowFade(0);
				return;
			}

			WallPassage.Place place = passage.Track(head.position, relativeTo: MainXRRig.TrackingSpace);
			player.IsHeadInWall = passage.Clearance <= headRadius;
			ShowFade(1 - Mathf.Clamp01((passage.Clearance - headRadius) / warningDistance));

			if (place != WallPassage.Place.Through) return;
			passage.Settle(head.position);
			if (player.IsInPlay && MatchReferee.WeaponsAreLive) player.Kill(NoKiller);
		}

		private void ShowFade(float amount)
		{
			bool visible = amount > 0;
			if (fadeRenderer.gameObject.activeSelf != visible) fadeRenderer.gameObject.SetActive(visible);
			if (!visible) return;
			fade.SetColor(ColorId, new Color(0, 0, 0, amount));
			fadeRenderer.SetPropertyBlock(fade);
		}
	}
}
