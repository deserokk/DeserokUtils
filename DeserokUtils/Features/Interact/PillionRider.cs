using System;
using System.Numerics;

using Dalamud.Game.Text;

using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace DeserokUtils.Features.Interact;

internal static class PillionRider {

	private const float Reach = 15f;

	private static int pendingRefusals;

	private static DateTime refusalsUntil = DateTime.MinValue;

	private static void Expect(int lines) {
		pendingRefusals = lines;
		refusalsUntil = DateTime.UtcNow.AddSeconds(2);
	}

	public static bool SwallowRefusal(XivChatType kind) {
		if (pendingRefusals <= 0 || DateTime.UtcNow > refusalsUntil)
			return false;

		if (kind is not (XivChatType.ErrorMessage or XivChatType.SystemError))
			return false;

		pendingRefusals--;
		return true;
	}

	public static unsafe bool TryRide() {
		var me = Plugin.Objects.LocalPlayer;
		if (me is null)
			return false;

		var self = (Character*)me.Address;
		if (self->IsMounted()) {
			Plugin.Diag("Interact: not pillioning -- already mounted.");
			return false;
		}
		if (Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.RidingPillion]) {
			Plugin.Diag("Interact: not pillioning -- already riding pillion.");
			return false;
		}

		int partyLen = Plugin.Party.Length;
		if (partyLen < 2)
			return false;

		Dalamud.Game.ClientState.Objects.Types.IGameObject? best = null;
		float bestDistSq = Reach * Reach;
		var myPos = me.Position;

		for (int i = 0; i < partyLen; i++) {
			var member = Plugin.Party[i];
			var candidate = member?.GameObject;
			if (candidate is null || candidate.Address == me.Address)
				continue;

			float distSq = Vector3.DistanceSquared(candidate.Position, myPos);
			if (distSq > Reach * Reach)
				continue;

			if (!((Character*)candidate.Address)->IsMounted()) {
				if (Plugin.Verbose)
					Plugin.Diag($"Interact: \"{candidate.Name}\" is in range but not mounted.");
				continue;
			}

			if (distSq < bestDistSq) {
				best = candidate;
				bestDistSq = distSq;
			}
		}

		if (best is null)
			return false;

		float bestDistance = MathF.Sqrt(bestDistSq);

		int slots = Math.Clamp(partyLen, 2, 8);

		Expect(slots - 1);

		for (int slot = 2; slot <= slots; slot++)
			GameCommands.Queue($"/ridepillion <{slot}>");

		Plugin.Log.Information(
			$"Interact: /ridepillion <2..{slots}> -- \"{best.Name}\" is mounted at {bestDistance:0.#}y");
		Plugin.Diag(
			$"Interact: /ridepillion <2..{slots}> -- \"{best.Name}\" is mounted at {bestDistance:0.#}y");
		return true;
	}
}
