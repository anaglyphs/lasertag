using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Placement;
using Anaglyph.LaserTag.Player;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Placers
{
	public enum ChargeRefill
	{
		OnRespawn,
		InFriendlyBase
	}

	/// <summary>
	/// The local player's charges of one placeable and what they have placed with them. Kept apart
	/// from the gun, which is re-created on every weapon switch. A new match state refills it, as
	/// placed objects are cleared then too.
	/// </summary>
	internal class PlacementStock
	{
		private static Dictionary<Placeable, PlacementStock> stocks = new();
		private static bool listening;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			stocks = new Dictionary<Placeable, PlacementStock>();
			listening = false;
		}

		public static PlacementStock For(Placeable prefab, int chargesPerLife, ChargeRefill refill)
		{
			// the events' own statics are reset as the scene loads, so subscribe after
			if (!listening)
			{
				listening = true;
				MainPlayer.Respawned += () => RefillWhere(ChargeRefill.OnRespawn);
				MainPlayer.FriendlyBaseChanged += inBase =>
				{
					if (inBase) RefillWhere(ChargeRefill.InFriendlyBase);
				};
				MatchReferee.StateChanged += _ =>
				{
					foreach (PlacementStock stock in stocks.Values) stock.Refill();
				};
			}

			if (!stocks.TryGetValue(prefab, out PlacementStock found))
			{
				found = new PlacementStock { Charges = chargesPerLife };
				stocks[prefab] = found;
			}

			found.chargesPerLife = chargesPerLife;
			found.refill = refill;
			return found;
		}

		private static void RefillWhere(ChargeRefill when)
		{
			foreach (PlacementStock stock in stocks.Values)
				if (stock.refill == when)
					stock.Refill();
		}

		private readonly struct PlacedObject
		{
			private readonly NetworkObject instance;
			private readonly ulong networkId;

			public PlacedObject(NetworkObject instance)
			{
				this.instance = instance;
				networkId = instance.NetworkObjectId;
			}

			// pooled instances are reused, so the same object may since have become someone else's
			public bool IsStillOurs => instance != null && instance.IsSpawned && instance.IsOwner &&
				instance.NetworkObjectId == networkId;

			public void Despawn() => instance.Despawn();
		}

		private readonly List<PlacedObject> standing = new();
		private int chargesPerLife;
		private ChargeRefill refill;

		public int Charges { get; private set; }

		private static readonly Predicate<PlacedObject> IsGone = placed => !placed.IsStillOurs;

		public bool HasStanding
		{
			get
			{
				standing.RemoveAll(IsGone);
				return standing.Count > 0;
			}
		}

		private void Refill() => Charges = chargesPerLife;

		/// <param name="maxStanding">Placing past it removes the oldest; 0 for no limit.</param>
		public void Spend(NetworkObject placed, int maxStanding)
		{
			Charges--;
			standing.RemoveAll(IsGone);
			standing.Add(new PlacedObject(placed));

			while (maxStanding > 0 && standing.Count > maxStanding)
			{
				standing[0].Despawn();
				standing.RemoveAt(0);
			}
		}
	}
}
