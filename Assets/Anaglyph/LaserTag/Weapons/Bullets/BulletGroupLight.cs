using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	// One light shared by a shot's live bullets. Each client forms the group locally
	// from the bullets' synced shot data, so the group has no network state of its own.
	[RequireComponent(typeof(Light))]
	[DefaultExecutionOrder(100)] // reads member positions after BulletVisuals moves them
	public class BulletGroupLight : MonoBehaviour
	{
		private static readonly Dictionary<(ulong owner, ushort id), BulletGroupLight> activeGroups = new();
		private static readonly Stack<BulletGroupLight> idleGroups = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			activeGroups.Clear();
			idleGroups.Clear();
		}

		private readonly List<Transform> liveMembers = new();
		private (ulong owner, ushort id) key;
		private Light groupLight;
		private int groupSize;
		private int litMembers;
		private float intensityPerMember;
		private float fullGroupRange;

		public static BulletGroupLight Join(BulletGroupLight prefab, ulong owner, ushort id, int groupSize, Light memberLight)
		{
			(ulong owner, ushort id) key = (owner, id);
			if (!activeGroups.TryGetValue(key, out BulletGroupLight group))
			{
				group = idleGroups.Count > 0 ? idleGroups.Pop() : Instantiate(prefab);
				group.Begin(key, groupSize, memberLight);
				activeGroups.Add(key, group);
			}

			group.liveMembers.Add(memberLight.transform);
			return group;
		}

		private void Awake()
		{
			groupLight = GetComponent<Light>();
			DontDestroyOnLoad(gameObject);
		}

		private void Begin((ulong owner, ushort id) groupKey, int size, Light memberLight)
		{
			key = groupKey;
			groupSize = size;
			litMembers = 0;
			intensityPerMember = memberLight.intensity;
			fullGroupRange = memberLight.range;
			groupLight.color = memberLight.color;
			gameObject.SetActive(true);
		}

		public void Leave(Transform member)
		{
			liveMembers.Remove(member);
			if (liveMembers.Count > 0) return;

			activeGroups.Remove(key);
			idleGroups.Push(this);
			groupLight.enabled = false;
			gameObject.SetActive(false);
		}

		private void LateUpdate()
		{
			Vector3 positionSum = Vector3.zero;
			foreach (Transform member in liveMembers)
				positionSum += member.position;

			int liveCount = liveMembers.Count;
			if (litMembers != liveCount)
			{
				litMembers = liveCount;
				groupLight.intensity = intensityPerMember * liveCount;
				groupLight.range = fullGroupRange * liveCount / groupSize;
			}
			BulletPool.Instance.Lights.Offer(groupLight, positionSum / liveCount);
		}
	}
}
