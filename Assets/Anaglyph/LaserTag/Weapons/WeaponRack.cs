using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>
	/// Lays every weapon in the database along a curved wall centered on local +Z, in rows
	/// centered at arm height. A hand takes one by touching it and pressing trigger or grip.
	/// </summary>
	public class WeaponRack : MonoBehaviour
	{
		[SerializeField] private WeaponDatabase database;
		[SerializeField] private Material hoverMaterial;

		[SerializeField, Min(0.1f)] private float wallRadius = 1.8f;
		[SerializeField] private float distanceFromWall = 0.12f;
		[SerializeField] private float armHeight = 1.1f;
		[SerializeField, Min(1)] private int maxWeaponsPerRow = 4;
		[SerializeField, Min(0.01f)] private float rowAngleDegrees = 66f;
		[SerializeField, Min(0.01f)] private float rowSpacing = 0.35f;
		[SerializeField, Min(0)] private float touchPadding = 0.03f;
		[SerializeField, Min(0)] private float regrowDelaySeconds = 0.5f;
		[SerializeField, Min(0.01f)] private float regrowSeconds = 0.4f;

		private class ShownWeapon
		{
			public GameObject slot;
			public Transform view;
			public Vector3 fullScale;
			public float takenTime = float.NegativeInfinity;
		}

		private readonly List<ShownWeapon> shownWeapons = new();

		private void Update()
		{
			foreach (ShownWeapon shown in shownWeapons)
			{
				float regrowProgress = (Time.time - shown.takenTime - regrowDelaySeconds) / regrowSeconds;
				if (regrowProgress > 1 && shown.view.localScale == shown.fullScale)
					continue;

				float eased = 1 - Mathf.Pow(1 - Mathf.Clamp01(regrowProgress), 3);
				shown.view.localScale = shown.fullScale * eased;
			}
		}

		private void Start()
		{
			ExperimentalFeatures.Changed += OnExperimentalFeaturesChanged;
			LayOutWeapons();
		}

		private void OnDestroy()
		{
			ExperimentalFeatures.Changed -= OnExperimentalFeaturesChanged;
		}

		private void OnExperimentalFeaturesChanged(bool enabled) => LayOutWeapons();

		private void LayOutWeapons()
		{
			foreach (ShownWeapon shown in shownWeapons)
				Destroy(shown.slot);
			shownWeapons.Clear();

			if (database == null)
				return;

			List<int> offeredIds = new();
			for (int id = 0; id < database.Count; id++)
				if (ExperimentalFeatures.Enabled || !database.IsExperimental(id))
					offeredIds.Add(id);

			int weaponCount = offeredIds.Count;
			int rowCount = Mathf.CeilToInt(weaponCount / (float)maxWeaponsPerRow);
			float weaponRadius = wallRadius - distanceFromWall;
			float degreesBetweenWeapons = rowAngleDegrees / Mathf.Max(1, maxWeaponsPerRow - 1);

			for (int index = 0; index < weaponCount; index++)
			{
				int row = index / maxWeaponsPerRow;
				int column = index % maxWeaponsPerRow;
				int weaponsInRow = Mathf.Min(maxWeaponsPerRow, weaponCount - row * maxWeaponsPerRow);

				float degrees = (column - (weaponsInRow - 1) / 2f) * degreesBetweenWeapons;
				float height = armHeight + ((rowCount - 1) / 2f - row) * rowSpacing;
				Vector3 towardWall = Quaternion.AngleAxis(degrees, Vector3.up) * Vector3.forward;
				Vector3 alongWall = Vector3.Cross(Vector3.up, towardWall);

				CreateSlot(offeredIds[index], towardWall * weaponRadius + Vector3.up * height,
					Quaternion.LookRotation(alongWall, Vector3.up));
			}
		}

		private void CreateSlot(int weaponId, Vector3 localPosition, Quaternion localRotation)
		{
			GameObject weaponPrefab = database.GetWeapon(weaponId);
			GameObject viewPrefab = database.GetView(weaponId);

			if (viewPrefab == null)
				return;

			GameObject slot = new($"Weapon Slot: {weaponPrefab.name}");
			slot.transform.SetParent(transform, false);
			slot.transform.SetLocalPositionAndRotation(localPosition, localRotation);

			GameObject view = Instantiate(viewPrefab, slot.transform, false);
			view.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);

			Bounds viewBounds = MeshBoundsIn(slot.transform, view);
			view.transform.localPosition = -viewBounds.center;

			BoxCollider touchArea = slot.AddComponent<BoxCollider>();
			touchArea.isTrigger = true;
			touchArea.size = viewBounds.size + Vector3.one * (touchPadding * 2);

			Renderer[] renderers = view.GetComponentsInChildren<Renderer>(true);
			Material[][] normalMaterials = System.Array.ConvertAll(renderers, r => r.sharedMaterials);

			WeaponPickup pickup = slot.AddComponent<WeaponPickup>();
			pickup.weaponPrefab = weaponPrefab;
			pickup.selectOnPress = true;
			pickup.shownWeapon = view.transform;

			ShownWeapon shown = new() { slot = slot, view = view.transform, fullScale = view.transform.localScale };
			shownWeapons.Add(shown);
			pickup.Taken += () => shown.takenTime = Time.time;
			pickup.HoveredChanged += hovered =>
			{
				if (hoverMaterial == null)
					return;

				for (int i = 0; i < renderers.Length; i++)
				{
					Material[] materials = normalMaterials[i];

					if (hovered)
					{
						materials = new Material[materials.Length];
						System.Array.Fill(materials, hoverMaterial);
					}

					renderers[i].sharedMaterials = materials;
				}
			};
		}

		private static Bounds MeshBoundsIn(Transform space, GameObject root)
		{
			Bounds bounds = new();
			bool hasAny = false;

			foreach (MeshFilter meshFilter in root.GetComponentsInChildren<MeshFilter>(true))
			{
				if (meshFilter.sharedMesh == null) continue;

				Matrix4x4 meshToSpace = space.worldToLocalMatrix * meshFilter.transform.localToWorldMatrix;
				Bounds meshBounds = meshFilter.sharedMesh.bounds;

				for (int corner = 0; corner < 8; corner++)
				{
					Vector3 cornerOffset = Vector3.Scale(meshBounds.extents, new Vector3(
						(corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
					Vector3 point = meshToSpace.MultiplyPoint3x4(meshBounds.center + cornerOffset);

					if (hasAny) bounds.Encapsulate(point);
					else bounds = new Bounds(point, Vector3.zero);
					hasAny = true;
				}
			}

			return bounds;
		}
	}
}
