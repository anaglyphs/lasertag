using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using Random = Unity.Mathematics.Random;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Local, non-gameplay physics for the pieces of a defeated bot.</summary>
	[RequireComponent(typeof(SkinnedMeshRenderer))]
	public sealed class BotDebris : MonoBehaviour
	{
		private const float PhysicsSeconds = 2.5f;
		[SerializeField] private Rigidbody piecePrefab;
		[SerializeField] private Rigidbody helmetPrefab;
		private EnvMesher mesher;

		public void Scatter(Transform stance, Transform helmet, Vector3 impact, Vector3 velocity, ulong botId)
		{
			// Each cube is weighted to exactly one bone. Moving the bones independently keeps
			// the original shape and team tint without splitting the mesh into separate draws.
			SkinnedMeshRenderer skin = stance.GetComponentInChildren<SkinnedMeshRenderer>();
			Transform[] bones = skin.bones;
			Transform[] pieces = new Transform[bones.Length];
			System.Array.Fill(pieces, transform);
			MaterialPropertyBlock tint = new();
			Random random = new((uint)(botId % uint.MaxValue) + 1u);
			foreach (BoxCollider source in stance.GetComponentsInChildren<BoxCollider>())
			{
				bool isHelmet = source.transform == helmet;
				Transform bone = isHelmet ? helmet : source.transform.parent;
				int index = isHelmet ? -1 : System.Array.IndexOf(bones, bone);
				if (!isHelmet && index < 0) continue;
				Rigidbody body = Instantiate(isHelmet ? helmetPrefab : piecePrefab, bone.position, bone.rotation, transform);
				body.transform.localScale = bone.lossyScale;
				if (isHelmet)
				{
					body.GetComponent<MeshFilter>().sharedMesh = helmet.GetComponent<MeshFilter>().sharedMesh;
					CopyAppearance(helmet.GetComponent<MeshRenderer>(), body.GetComponent<MeshRenderer>(), tint);
				}
				else pieces[index] = body.transform;

				FitCollider(body, source, isHelmet);
				Vector3 away = source.transform.TransformPoint(source.center) - impact;
				float kick = 1.8f / (1 + away.magnitude);
				Vector3 scatter = (Vector3)random.NextFloat3Direction();
				body.linearVelocity = velocity * 0.35f + Vector3.up * 1.15f + (away.normalized + scatter * 0.35f) * kick;
				body.angularVelocity = (Vector3)random.NextFloat3Direction() * random.NextFloat(3f, 7f);
			}

			SkinnedMeshRenderer scattered = GetComponent<SkinnedMeshRenderer>();
			scattered.sharedMesh = skin.sharedMesh;
			scattered.bones = pieces;
			scattered.rootBone = transform;
			CopyAppearance(skin, scattered, tint);
		}

		private static void FitCollider(Rigidbody body, BoxCollider source, bool isHelmet)
		{
			body.maxDepenetrationVelocity = 1.5f;
			BoxCollider box = body.GetComponentInChildren<BoxCollider>();
			if (!isHelmet)
			{
				box.transform.SetLocalPositionAndRotation(source.transform.localPosition, source.transform.localRotation);
				box.transform.localScale = source.transform.localScale;
			}

			box.center = source.center;
			box.size = source.size;

			// Keep the settled pose without simulating debris for the rest of an elimination round.
			Destroy(box.gameObject, PhysicsSeconds);
			Destroy(body, PhysicsSeconds);
		}

		private static void CopyAppearance(Renderer source, Renderer destination, MaterialPropertyBlock tint)
		{
			destination.sharedMaterial = source.sharedMaterial;
			source.GetPropertyBlock(tint);
			destination.SetPropertyBlock(tint);
		}

		private void Start()
		{
			mesher = EnvMesher.Instance;
			mesher.ChunksCleared += Clear;
			SyncBus.Deactivated += Clear;
			MatchReferee.StateChanged += HandleStateChanged;
			HandleStateChanged(MatchReferee.State);
			if (MatchReferee.Settings.respawnCondition != RespawnCondition.NextRound)
				Destroy(gameObject, Mathf.Max(0.75f, MatchReferee.Settings.respawnSeconds));
		}

		private void OnDisable()
		{
			if (!didStart) return;
			mesher.ChunksCleared -= Clear;
			SyncBus.Deactivated -= Clear;
			MatchReferee.StateChanged -= HandleStateChanged;
		}

		private void HandleStateChanged(MatchState state)
		{
			if (state == MatchState.Playing) return;
			// The final kill can end the round in the same frame.
			if (state is MatchState.RoundBreak or MatchState.NotPlaying) Destroy(gameObject, 1.25f);
			else Clear();
		}

		private void LateUpdate()
		{
			if (!PlayerHeadsetStatus.LocalViewAligned || !SyncBus.Active) Clear();
		}

		private void Clear() => Destroy(gameObject);
	}
}
