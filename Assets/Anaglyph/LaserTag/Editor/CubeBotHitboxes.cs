using UnityEditor;
using UnityEngine;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Fits a rigid hitbox to each articulated part when Unity imports the cube bot.</summary>
	public sealed class CubeBotHitboxes : AssetPostprocessor
	{
		private void OnPostprocessModel(GameObject model)
		{
			if (assetPath != "Assets/Anaglyph/Resources/Bot/CubeBot.fbx") return;

			SkinnedMeshRenderer skin = model.GetComponentInChildren<SkinnedMeshRenderer>();
			Mesh mesh = skin.sharedMesh;
			Transform[] bones = skin.bones;
			Matrix4x4[] bindPoses = mesh.bindposes;
			BoneWeight[] weights = mesh.boneWeights;
			Vector3[] vertices = mesh.vertices;
			Vector3[] normals = mesh.normals;

			for (int bone = 0; bone < bones.Length; bone++)
			{
				// All cubes on a bone share face axes, which can differ from the rig's axes.
				Vector3 forward = default;
				Vector3 up = default;
				for (int i = 0; i < vertices.Length; i++)
				{
					if (weights[i].boneIndex0 != bone) continue;
					Vector3 normal = bindPoses[bone].MultiplyVector(normals[i]).normalized;
					if (forward == Vector3.zero) forward = normal;
					else if (Mathf.Abs(Vector3.Dot(forward, normal)) < 0.01f)
					{
						up = normal;
						break;
					}
				}
				if (forward == Vector3.zero) continue;

				Quaternion rotation = Quaternion.LookRotation(forward, up);
				Matrix4x4 toBox = Matrix4x4.Rotate(Quaternion.Inverse(rotation)) * bindPoses[bone];
				Vector3 min = Vector3.positiveInfinity;
				Vector3 max = Vector3.negativeInfinity;
				for (int i = 0; i < vertices.Length; i++)
				{
					if (weights[i].boneIndex0 != bone) continue;
					Vector3 point = toBox.MultiplyPoint3x4(vertices[i]);
					min = Vector3.Min(min, point);
					max = Vector3.Max(max, point);
				}

				GameObject part = new(bones[bone].name + " Hitbox");
				part.transform.SetParent(bones[bone], false);
				part.transform.SetLocalPositionAndRotation(rotation * ((min + max) * 0.5f), rotation);
				part.AddComponent<BoxCollider>().size = max - min;
			}
		}
	}
}
