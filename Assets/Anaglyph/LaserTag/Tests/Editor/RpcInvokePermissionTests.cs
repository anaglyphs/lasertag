using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using Unity.Netcode;

namespace Anaglyph.LaserTag.Tests
{
	public class RpcInvokePermissionTests
	{
		private static readonly HashSet<string> AllowedEveryoneBroadcastRpcs = new()
		{
			"Anaglyph.LaserTag.Player.PlayerAvatar.DamageRpc",
			"Anaglyph.Netcode.SyncVariables.SyncBus.RaiseDirectRpc",
			"Anaglyph.Netcode.SyncVariables.SyncBus.RaiseDirectToRpc",
			"Anaglyph.Netcode.SyncVariables.SyncBus.RaiseDirectPieceRpc",
			"Anaglyph.Netcode.SyncVariables.SyncBus.RaiseDirectPartRpc",
			"Anaglyph.Netcode.SyncVariables.SyncBus.RaiseDirectToPartRpc",
		};

		[Test]
		public void BroadcastRpcsRestrictInvokePermissionUnlessExplicitlyPeerRelayed()
		{
			const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
			List<string> unguarded = new();

			foreach (Type type in UnityEditor.TypeCache.GetTypesDerivedFrom<NetworkBehaviour>())
			{
				if (type == null)
					continue;

				string asmName = type.Assembly.GetName().Name;
				if (!asmName.StartsWith("Anaglyph", StringComparison.Ordinal) && asmName != "EnvScanning" && asmName != "Freecam")
					continue;

				foreach (MethodInfo method in type.GetMethods(Flags))
				{
					RpcAttribute rpc = method.GetCustomAttribute<RpcAttribute>(inherit: false);
					if (rpc == null)
						continue;

					SendTo? target = null;
					foreach (CustomAttributeData cad in method.CustomAttributes)
					{
						if (typeof(RpcAttribute).IsAssignableFrom(cad.AttributeType) &&
						    cad.ConstructorArguments.Count > 0 &&
						    cad.ConstructorArguments[0].ArgumentType == typeof(SendTo))
						{
							target = (SendTo)cad.ConstructorArguments[0].Value;
							break;
						}
					}

					bool isBroadcastOrTargeted = target is SendTo.Everyone or SendTo.NotMe or SendTo.NotOwner or SendTo.SpecifiedInParams;
					if (!isBroadcastOrTargeted)
						continue;

					string fullName = $"{type.FullName}.{method.Name}";
					if (AllowedEveryoneBroadcastRpcs.Contains(fullName))
						continue;

					if (rpc.InvokePermission == RpcInvokePermission.Everyone)
						unguarded.Add(fullName);
				}
			}

			Assert.That(unguarded, Is.Empty,
				"Broadcast/targeted RPCs missing InvokePermission = Owner/Authority:\n" + string.Join("\n", unguarded));
		}
	}
}
