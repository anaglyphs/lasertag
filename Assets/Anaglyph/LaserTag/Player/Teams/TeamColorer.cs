using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Anaglyph.LaserTag.Player.Teams
{
	[ExecuteAlways]
	public class TeamColorer : MonoBehaviour
	{
		public static readonly int ColorID = Shader.PropertyToID("_Color");
		public static readonly int BaseColorID = Shader.PropertyToID("_BaseColor");

		[SerializeField] internal byte defaultTeam;
		private TeamOwner teamOwner;
		private new Renderer renderer;
		private MaterialPropertyBlock propertyBlock;
		private TeamMaterials sharedTints;
		private Graphic graphic;

		[SerializeField] private float multiply = 1;
		[SerializeField, Tooltip("For a single fixed material with no other per-renderer overrides.")]
		private bool shareTeamMaterial;

		public Color Color { get; private set; }

		[SerializeField] private UnityEvent<Color> OnColorSet = new();

		private void Awake()
		{
			if (TryGetComponent(out renderer))
			{
				if (shareTeamMaterial && Application.IsPlaying(gameObject) && multiply == 1 &&
					!renderer.HasPropertyBlock() && !renderer.sharedMaterial.enableInstancing)
					sharedTints = TeamMaterials.Acquire(renderer.sharedMaterial);
				else UsePropertyBlock();
			}

			TryGetComponent(out graphic);

			teamOwner = GetComponentInParent<TeamOwner>(true);
			if (teamOwner)
				teamOwner.TeamChanged += SetColor;
		}

		private void Start()
		{
			UpdateColor();
		}

		private void OnDestroy()
		{
			sharedTints?.Release(renderer);
			if (teamOwner)
				teamOwner.TeamChanged -= SetColor;
		}

		private void OnValidate()
		{
			teamOwner = GetComponentInParent<TeamOwner>(true);
			if (teamOwner)
				defaultTeam = teamOwner.Team;
			
			UpdateColor();
		}

		private void UpdateColor()
		{
			SetColor(teamOwner ? teamOwner.Team : defaultTeam);
		}

		private void UsePropertyBlock()
		{
			sharedTints?.Release(renderer);
			sharedTints = null;
			propertyBlock = new MaterialPropertyBlock();
			renderer.GetPropertyBlock(propertyBlock);
		}

		public void SetColor(byte teamNumber)
		{
			Color = Teams.Colors[teamNumber] * multiply;

			if (renderer && sharedTints != null && (!shareTeamMaterial || multiply != 1)) UsePropertyBlock();
			if (renderer && sharedTints != null)
				renderer.sharedMaterial = sharedTints.For(teamNumber);
			else if (renderer)
			{
				propertyBlock?.SetColor(ColorID, Color);
				propertyBlock?.SetColor(BaseColorID, Color);
				renderer.SetPropertyBlock(propertyBlock);
			}

			if (graphic)
				graphic.color = Color;

			OnColorSet.Invoke(Color);
		}
	}
}
