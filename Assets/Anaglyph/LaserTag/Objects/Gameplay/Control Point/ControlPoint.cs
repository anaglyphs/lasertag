using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Serialization;
using UnityEngine.UI;

namespace Anaglyph.LaserTag.Objects.Gameplay.Control_Point
{
	[Flags]
	public enum ControlPointState
	{
		NotCapturing = 0b0000,
		Capturing = 0b0001,
		Contested = 0b0011
	}

	public class ControlPoint : NetworkBehaviour
	{
		public const float MillisToTake = 10000;

		[FormerlySerializedAs("ControllingTeamChanged")] [SerializeField] private UnityEvent<byte> OnControllingTeamChange = new();

		[SerializeField] private TeamOwner teamOwner;
		public byte HoldingTeam => teamOwner.Team;

		public byte CapturingTeam => capturingTeamSync.Value;
		private NetworkVariable<byte> capturingTeamSync = new(0);

		public float MillisCaptured => millisCapturedSync.Value;
		private NetworkVariable<float> millisCapturedSync = new(0);

		private MatchReferee referee => MatchReferee.Instance;

		[SerializeField] private Image conquerTimeIndicator;

		private Collider zone;
		private int scoreLoopRun;

		private void OnValidate()
		{
			TryGetComponent(out teamOwner);
		}

		private void Awake()
		{
			zone = GetComponent<Collider>();
		}

		private void Start()
		{
			MatchReferee.StateChanged += OnMatchStateChanged;
			teamOwner.TeamChanged += OnTeamChanged;
		}

		public override void OnDestroy()
		{
			base.OnDestroy();
			MatchReferee.StateChanged -= OnMatchStateChanged;
		}

		private void OnTeamChanged(byte team)
		{
			if (IsOwner) millisCapturedSync.Value = 0;

			OnControllingTeamChange.Invoke(HoldingTeam);
		}

		private void OnMatchStateChanged(MatchState state)
		{
			if (!IsOwner || state != MatchState.Playing) return;

			ResetPoint();
			ScoreLoop().RunUntilCancelled();
		}

		public override void OnGainedOwnership()
		{
			if (MatchReferee.State == MatchState.Playing)
				ScoreLoop().RunUntilCancelled();
		}

		private void CapturePoint(byte team)
		{
			if (team == HoldingTeam)
				return;

			teamOwner.teamSync.Value = team;
			millisCapturedSync.Value = 0;
		}

		private void ResetPoint()
		{
			teamOwner.teamSync.Value = 0;
			millisCapturedSync.Value = 0;
			capturingTeamSync.Value = 0;
		}

		// Starting a loop ends the one before it: ownership or the round can come back
		// within the second an earlier loop is still waiting out.
		private async Awaitable ScoreLoop()
		{
			int run = ++scoreLoopRun;

			while (true)
			{
				await Awaitable.WaitForSecondsAsync(1, destroyCancellationToken);
				if (run != scoreLoopRun || !IsOwner || MatchReferee.State != MatchState.Playing)
					return;

				if (teamOwner.Team != 0)
					referee.Score(teamOwner.Team, MatchReferee.Settings.pointsPerSecondHoldingPoint);
			}
		}

		// Tested against the volume rather than by contact: an avatar has several hitboxes,
		// and one of them leaving the trigger says nothing about the player.
		private bool CheckIfPlayerIsInside(PlayerAvatar player)
		{
			if (player == null || !player.CanInteract) return false;

			// ClosestPoint returns the point itself when it's inside
			Vector3 head = player.HeadTransform.position;
			return zone.ClosestPoint(head) == head;
		}

		private void Update()
		{
			if (IsOwner)
			{
				bool isSecure = CapturingTeam == HoldingTeam;
				bool capturingTeamIsInside = false;
				bool isStalemated = false;

				if (isSecure)
				{
					// check for new capturing players
					foreach (PlayerAvatar player in PlayerAvatar.All.Values)
						if (player.Team != 0 && player.Team != HoldingTeam && CheckIfPlayerIsInside(player))
						{
							capturingTeamSync.Value = player.Team;
							isSecure = false;
						}
				}
				else
				{
					foreach (PlayerAvatar player in PlayerAvatar.All.Values)
						if (CheckIfPlayerIsInside(player))
						{
							if (player.Team == CapturingTeam)
								capturingTeamIsInside = true;
							else
								isStalemated = true;
						}

					if (capturingTeamIsInside)
					{
						if (!isStalemated)
						{
							millisCapturedSync.Value += Time.deltaTime * 1000;

							if (millisCapturedSync.Value > MillisToTake)
								CapturePoint(CapturingTeam);
						}
					}
					else
					{
						millisCapturedSync.Value = Mathf.Max(0, millisCapturedSync.Value - Time.deltaTime * 1000);

						// capturing team loses capture over time
						if (millisCapturedSync.Value <= 0)
							capturingTeamSync.Value = HoldingTeam;
					}
				}
			}

			conquerTimeIndicator.fillAmount = 1 - MillisCaptured / MillisToTake;
		}
	}
}
