using Anaglyph.LaserTag.Walls;
using Anaglyph.LaserTag.Matches;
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

		[SerializeField] private Material fadeMaterial;
		[Tooltip("How near the eyes may come to a wall's surface before the view is black")]
		[SerializeField] private float headRadius = .1f;
		[Tooltip("How far beyond the head's radius the view starts darkening")]
		[SerializeField] private float warningDistance = .15f;

		private MainPlayer player;
		private Material fade;
		private Mesh fadeQuad;
		private GameObject fadeObject;
		private readonly WallPassage passage = new();

		private void Awake() => player = GetComponent<MainPlayer>();

		private void OnDisable()
		{
			player.IsHeadInWall = false;
			passage.Forget();
			if (fadeObject != null) fadeObject.SetActive(false);
		}

		private void OnDestroy()
		{
			if (fadeObject != null) Destroy(fadeObject);
			Destroy(fade);
			Destroy(fadeQuad);
		}

		private void LateUpdate()
		{
			Transform head = LocalRig.Instance != null ? LocalRig.Instance.Head : null;
			if (head == null || !player.IsAlive || MapEditor.MapEditor.IsActive)
			{
				player.IsHeadInWall = false;
				passage.Forget();
				ShowFade(head, 0);
				return;
			}

			WallPassage.Place place = passage.Track(head.position);
			player.IsHeadInWall = passage.Clearance <= headRadius;
			ShowFade(head, 1 - Mathf.Clamp01((passage.Clearance - headRadius) / warningDistance));

			if (place != WallPassage.Place.Through) return;
			passage.Settle(head.position);
			if (player.IsInPlay && MatchReferee.WeaponsAreLive) player.Kill(NoKiller);
		}

		private void ShowFade(Transform head, float amount)
		{
			bool show = amount > 0 && head != null && fadeMaterial != null;
			if (!show)
			{
				if (fadeObject != null) fadeObject.SetActive(false);
				return;
			}

			if (fadeObject == null) MakeFade();
			if (fadeObject.transform.parent != head) fadeObject.transform.SetParent(head, false);
			fadeObject.SetActive(true);
			fade.SetColor(ColorId, new Color(0, 0, 0, amount));
		}

		// the shader places the quad over the whole screen; it only needs to stay in front of the head to be drawn
		private void MakeFade()
		{
			fade = new Material(fadeMaterial);
			fadeQuad = new Mesh
			{
				name = "Head Fade",
				vertices = new[] { new Vector3(-.5f, -.5f), new Vector3(-.5f, .5f), new Vector3(.5f, .5f), new Vector3(.5f, -.5f) },
				triangles = new[] { 0, 1, 2, 0, 2, 3 },
				bounds = new Bounds(Vector3.zero, Vector3.one * 2),
			};

			fadeObject = new GameObject("Head Fade");
			fadeObject.transform.localPosition = Vector3.forward;
			fadeObject.AddComponent<MeshFilter>().sharedMesh = fadeQuad;
			MeshRenderer meshRenderer = fadeObject.AddComponent<MeshRenderer>();
			meshRenderer.sharedMaterial = fade;
			meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
		}
	}
}
