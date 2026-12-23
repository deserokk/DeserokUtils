using System;
using System.Collections.Generic;
using System.Globalization;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;

using FFXIVClientStructs.FFXIV.Client.Game;

namespace DeserokUtils.Features.IfMouseover;

internal sealed unsafe class IfMouseoverFeature: IDisposable {
	public string SectionTitle => "Mouseover";
	public string Summary => "/ifmo -- pick the first target the action would actually land on. {mo|2|noop} in one line instead of a fallback chain.";

	private string lastDecision = "nothing yet";

	private static readonly TimeSpan InFlightWindow = TimeSpan.FromMilliseconds(1500);
	private readonly Dictionary<(uint ActionId, ulong TargetId), DateTime> inFlight = new();
	private static Dictionary<string, uint[]>? statusIndex;
	private readonly HashSet<string> unknownStatusLogged = new(StringComparer.OrdinalIgnoreCase);

	private readonly record struct OverwriteGuard(string? StatusName, float MinRemainingSeconds);

	private readonly HashSet<string> ambiguityLogged = new();

	public IfMouseoverFeature() {
		Plugin.Commands.AddHandler("/ifmo", new CommandInfo(this.OnIfMouseover) {
			HelpMessage = "Run a macro line against the first target it would actually land on.",

			ShowInHelp = false,
		});
	}

	private static readonly System.Text.RegularExpressions.Regex TokenPattern =
		new(@"\{([A-Za-z0-9|]+)\}", System.Text.RegularExpressions.RegexOptions.Compiled);

	private static readonly System.Text.RegularExpressions.Regex MultiSpacePattern =
		new(@"\s{2,}", System.Text.RegularExpressions.RegexOptions.Compiled);

	private static readonly (string Line, string ButtonId)[] Templates = {
		("/ifmo /ac Clemency {mo}", "Copy##ifmo_0"),
		("/ifmo /ac Cover {mo|2}", "Copy##ifmo_1"),
		("/ifmo /ac \"Heart of Corundum\" {mo|2|noop}", "Copy##ifmo_2"),
		("/ifmo --no-overwrite /ac Aurora {mo|2|noop}", "Copy##ifmo_3"),
	};

	private void OnIfMouseover(string command, string arguments) {
		string raw = arguments.Trim();

		if (raw.Length == 0) {
			Plugin.Log.Warning("/ifmo: called with empty arguments.");
			Plugin.Diag("/ifmo: nothing to run. Usage: /ifmo /ac Clemency {mo}");
			return;
		}

		if (!ParseOverwriteGuard(raw, out var guard, out string payload)) {
			Plugin.Log.Warning($"/ifmo: malformed --no-overwrite flag in \"{raw}\".");
			Plugin.Diag($"/ifmo: malformed --no-overwrite flag in \"{raw}\".");
			return;
		}

		var match = TokenPattern.Match(payload);
		if (!match.Success) {
			Plugin.Log.Warning($"/ifmo: missing {{...}} token in \"{payload}\".");
			Plugin.Diag("/ifmo: no {...} token in line.");
			return;
		}

		string[] chain = match.Groups[1].Value.Split('|', StringSplitOptions.TrimEntries);

		if (Features.ItemUse.ItemLookup.ItemNameIn(payload) is { } item) {
			this.RunItemChain(item.Name, chain);
			return;
		}

		if (this.TryRunActionDirect(payload, chain, guard))
			return;

		(string? placeholder, bool send, string why) = DecidePresenceOnly(chain);

		if (!send) {
			this.lastDecision = $"sent nothing -- {why}";
			Trace($"/ifmo: {why} -> nothing sent (noop)");
			return;
		}

		string line = payload.Remove(match.Index, match.Length).Insert(match.Index, placeholder ?? string.Empty);
		line = MultiSpacePattern.Replace(line, " ").Trim();

		this.lastDecision = $"{(placeholder is null ? "targeted normally" : $"used {placeholder}")} -- {why}";
		Trace($"/ifmo: {why} -> {line}");

		GameCommands.Queue(line);
	}

	private static bool HasSegment(string[] chain, string target) {
		foreach (var seg in chain) {
			if (seg.Equals(target, StringComparison.OrdinalIgnoreCase))
				return true;
		}
		return false;
	}

	private bool TryRunActionDirect(string payload, string[] chain, OverwriteGuard? guard) {
		var span = ActionLookup.ActionNameIn(payload);
		if (span is null)
			return false;

		string name = span.Value.Name;
		bool preferPvp = span.Value.PvpVerb || ActionLookup.InPvp;
		var found = ActionLookup.Resolve(name, preferPvp);
		if (found is null) {
			Trace($"/ifmo: unknown action \"{name}\"; falling back to presence check.");
			return false;
		}

		var manager = ActionManager.Instance();
		if (manager is null)
			return false;

		uint actionId = found.Value.Id;
		uint adjusted = manager->GetAdjustedActionId(actionId);
		if (adjusted != actionId && adjusted != 0) {
			Plugin.Log.Information(
				$"IfMouseover: \"{name}\" is action {actionId}, adjusted to {adjusted} (trait/level sync).");
			actionId = adjusted;
		}

		if (found.Value.Ambiguous && ambiguityLogged.Add($"{name}|{preferPvp}")) {
			Plugin.Log.Information($"IfMouseover: \"{name}\" exists in PvP and PvE; "
				+ $"using {(found.Value.Pvp ? "PvP" : "PvE")} row ({found.Value.Id}). "
				+ $"verb={(span.Value.PvpVerb ? "/pvpac" : "/ac")} inPvp={ActionLookup.InPvp}");
		}

		var self = Plugin.Objects.LocalPlayer;
		ulong selfId = self?.GameObjectId ?? 0;

		bool skipSelfOnMo = HasSegment(chain, "noop")
			&& !HasSegment(chain, "me")
			&& !HasSegment(chain, "1");

		foreach (string seg in chain) {
			if (seg.Equals("noop", StringComparison.OrdinalIgnoreCase)) {
				this.lastDecision = $"sent nothing -- no candidate before noop could take {name}";
				Trace($"/ifmo: no candidate before noop could take {name} -> nothing sent (noop)");
				return true;
			}

			var who = Resolve(seg);
			if (who is null) {
				Trace($"/ifmo: <{seg}> resolves to nobody");
				continue;
			}

			ulong whoId = who->GetGameObjectId();
			if (skipSelfOnMo && seg.Equals("mo", StringComparison.OrdinalIgnoreCase) && whoId == selfId) {
				Trace($"/ifmo: <mo> is self ({who->NameString}); skipped due to noop chain");
				continue;
			}

			bool can = ActionManager.CanUseActionOnTarget(actionId, who);
			uint status = self is null ? 0 : ActionManager.GetActionInRangeOrLoS(
				actionId,
				(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)self.Address,
				who);

			Trace($"/ifmo: {name} ({actionId}{(found.Value.Pvp ? ", PvP" : "")}) on <{seg}> "
				+ $"= {who->NameString}: CanUseActionOnTarget={can}, rangeOrLoS={status}{Explain(status)}");

			if (can && status == 0) {
				if (guard is { } g && this.BlockedByOverwriteGuard(actionId, name, whoId, who->NameString, g))
					return true;

				bool sent = manager->UseAction(
					ActionType.Action, actionId, whoId, 0,
					ActionManager.UseActionMode.Queue, 0, null);
				if (sent && guard is not null)
					this.StampInFlight(actionId, whoId);
				this.lastDecision = $"used <{seg}> -- {name} on {who->NameString}";
				Trace($"/ifmo: {name} -> {who->NameString} via <{seg}> (UseAction Queue returned {sent})");
				return true;
			}
		}

		ulong fallbackTarget = Plugin.Targets.Target?.GameObjectId ?? Features.ItemUse.ItemUseFeature.NoTarget;
		if (guard is { } fg) {
			ulong checkId = fallbackTarget == Features.ItemUse.ItemUseFeature.NoTarget ? selfId : fallbackTarget;
			string checkName = Features.ItemUse.ItemUseFeature.NameOf(fallbackTarget);
			if (this.BlockedByOverwriteGuard(actionId, name, checkId, checkName, fg))
				return true;
		}

		bool fallbackSent = manager->UseAction(
			ActionType.Action, actionId, fallbackTarget, 0,
			ActionManager.UseActionMode.Queue, 0, null);
		if (fallbackSent && guard is not null) {
			ulong stampId = fallbackTarget == Features.ItemUse.ItemUseFeature.NoTarget ? selfId : fallbackTarget;
			this.StampInFlight(actionId, stampId);
		}
		this.lastDecision = $"targeted normally -- nothing in the chain could take {name}";
		Trace($"/ifmo: fallback {name} -> {Features.ItemUse.ItemUseFeature.NameOf(fallbackTarget)} (UseAction Queue returned {fallbackSent})");
		return true;
	}

	private static bool ParseOverwriteGuard(string input, out OverwriteGuard? guard, out string remainder) {
		const string Flag = "--no-overwrite";
		guard = null;
		remainder = input;

		if (!input.StartsWith(Flag, StringComparison.OrdinalIgnoreCase))
			return true;

		if (input.Length == Flag.Length || !char.IsWhiteSpace(input[Flag.Length]))
			return false;

		string rest = input[Flag.Length..].TrimStart();
		string? statusName = null;
		float minSeconds = 0f;

		if (rest.Length > 0 && rest[0] is '"' or '\'') {
			char quote = rest[0];
			int close = rest.IndexOf(quote, 1);
			if (close <= 1)
				return false;
			statusName = rest[1..close].Trim();
			rest = rest[(close + 1)..].TrimStart();
		}

		if (rest.Length > 0 && rest[0] != '/') {
			int sp = rest.IndexOf(' ');
			string token = sp < 0 ? rest : rest[..sp];
			if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && parsed >= 0f) {
				minSeconds = parsed;
				rest = sp < 0 ? string.Empty : rest[(sp + 1)..].TrimStart();
			}
		}

		if (rest.Length == 0)
			return false;

		guard = new OverwriteGuard(string.IsNullOrEmpty(statusName) ? null : statusName, minSeconds);
		remainder = rest;
		return true;
	}

	private bool BlockedByOverwriteGuard(
		uint actionId, string actionName, ulong targetId, string targetName, OverwriteGuard guard) {
		var now = DateTime.UtcNow;
		if (targetId != 0 && this.inFlight.TryGetValue((actionId, targetId), out var sentAt)
			&& now - sentAt < InFlightWindow) {
			this.lastDecision = $"blocked -- {actionName} already in flight on {targetName}";
			Trace($"/ifmo: --no-overwrite blocked {actionName} on {targetName} (already sent {(now - sentAt).TotalMilliseconds:0}ms ago)");
			return true;
		}

		var targetObj = targetId == 0 ? null : Plugin.Objects.SearchById(targetId);
		if (targetObj is not IBattleChara chara)
			return false;

		string statusName = guard.StatusName ?? actionName;
		uint[] statusIds = StatusIdsFor(statusName);
		if (statusIds.Length == 0) {
			if (this.unknownStatusLogged.Add(statusName))
				Plugin.Log.Warning($"/ifmo: --no-overwrite could not find any status named \"{statusName}\".");
			return false;
		}

		uint selfEntityId = Plugin.Objects.LocalPlayer?.EntityId ?? 0;
		foreach (var st in chara.StatusList) {
			if (st.SourceId != selfEntityId)
				continue;
			if (Array.IndexOf(statusIds, st.StatusId) < 0)
				continue;
			if (st.RemainingTime > guard.MinRemainingSeconds) {
				this.lastDecision = $"blocked -- {targetName} already has {statusName} ({st.RemainingTime:0.0}s)";
				Trace($"/ifmo: --no-overwrite blocked {actionName} on {targetName} "
					+ $"({statusName} #{st.StatusId} has {st.RemainingTime:0.0}s > {guard.MinRemainingSeconds:0.#}s)");
				return true;
			}
		}

		return false;
	}

	private void StampInFlight(uint actionId, ulong targetId) {
		if (targetId == 0)
			return;

		var now = DateTime.UtcNow;
		this.inFlight[(actionId, targetId)] = now;

		if (this.inFlight.Count > 32) {
			var stale = new List<(uint, ulong)>();
			foreach (var (k, t) in this.inFlight) {
				if (now - t >= InFlightWindow)
					stale.Add(k);
			}
			foreach (var k in stale)
				this.inFlight.Remove(k);
		}
	}

	private static uint[] StatusIdsFor(string name) {
		string wanted = name.Trim();
		if (wanted.Length == 0)
			return Array.Empty<uint>();

		if (statusIndex is null) {
			var grouped = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
			var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Status>();
			if (sheet is not null) {
				foreach (var row in sheet) {
					string text = row.Name.ExtractText().Trim();
					if (text.Length == 0)
						continue;
					if (!grouped.TryGetValue(text, out var list))
						grouped[text] = list = new List<uint>(1);
					list.Add(row.RowId);
				}
			}

			var built = new Dictionary<string, uint[]>(grouped.Count, StringComparer.OrdinalIgnoreCase);
			foreach (var (k, v) in grouped)
				built[k] = v.ToArray();
			statusIndex = built;
		}

		return statusIndex.TryGetValue(wanted, out var ids) ? ids : Array.Empty<uint>();
	}

	private static (string? Placeholder, bool Send, string Why) DecidePresenceOnly(string[] chain) {
		foreach (string seg in chain) {
			if (seg.Equals("noop", StringComparison.OrdinalIgnoreCase))
				return (null, false, "nothing resolved before noop");
			var who = Resolve(seg);
			if (who is not null)
				return ($"<{seg}>", true, $"<{seg}> resolves to {who->NameString} -- presence check only");
		}
		return (null, true, "nothing in the chain resolved -- ordinary targeting");
	}

	private void RunItemChain(string name, string[] chain) {
		uint? itemId = Features.ItemUse.ItemLookup.Resolve(name);
		if (itemId is null) {
			var msg = $"/ifmo: \"{name}\" is not a usable item.{Features.ItemUse.ItemLookup.SuggestionFor(name)}";
			Plugin.Log.Warning(msg);
			Plugin.Diag(msg);
			return;
		}

		var stack = Features.ItemUse.ItemUseFeature.PickStack(itemId.Value);
		if (stack is null) {
			this.lastDecision = $"sent nothing -- no {name} in bags";
			Trace($"/ifmo: no {name} in bags -> nothing sent");
			return;
		}

		foreach (string seg in chain) {
			if (seg.Equals("noop", StringComparison.OrdinalIgnoreCase)) {
				this.lastDecision = $"sent nothing -- no candidate before noop could take {name}";
				Trace($"/ifmo: no candidate before noop could take {name} -> nothing sent (noop)");
				return;
			}

			ulong who = Features.ItemUse.ItemUseFeature.ResolvePlaceholder(seg);
			if (who == 0) {
				Trace($"/ifmo: <{seg}> resolves to nobody");
				continue;
			}

			uint status = Features.ItemUse.ItemUseFeature.Status(stack.Value.UseId, who);
			string whoName = Features.ItemUse.ItemUseFeature.NameOf(who);
			Trace($"/ifmo: {name} (item {stack.Value.UseId}{(stack.Value.Hq ? ", HQ" : "")}) on <{seg}> "
				+ $"= {whoName}: status={status}{Explain(status)}");

			if (status != 0)
				continue;

			bool sent = Features.ItemUse.ItemUseFeature.Send(stack.Value.UseId, who);
			this.lastDecision = $"used <{seg}> -- {name} on {whoName}";
			Trace($"/ifmo: {name} lands on {whoName} via <{seg}> -> sent (UseAction returned {sent})");
			return;
		}

		ulong target = Plugin.Targets.Target?.GameObjectId ?? Features.ItemUse.ItemUseFeature.NoTarget;
		uint fallbackStatus = Features.ItemUse.ItemUseFeature.Status(stack.Value.UseId, target);
		if (fallbackStatus != 0) {
			string targetName = Features.ItemUse.ItemUseFeature.NameOf(target);
			this.lastDecision = $"sent nothing -- {name} cannot target {targetName}";
			Trace($"/ifmo: fallback {name} on {targetName}: status={fallbackStatus}{Explain(fallbackStatus)} -> nothing sent");
			return;
		}

		bool fallback = Features.ItemUse.ItemUseFeature.Send(stack.Value.UseId, target);
		this.lastDecision = $"targeted normally -- {name} on {Features.ItemUse.ItemUseFeature.NameOf(target)}";
		Trace($"/ifmo: fallback {name} -> {Features.ItemUse.ItemUseFeature.NameOf(target)}, UseAction returned {fallback}");
	}

	private static FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* Resolve(string segment) {
		var pronoun = FFXIVClientStructs.FFXIV.Client.UI.Misc.PronounModule.Instance();
		if (pronoun is null)
			return null;

		var resolved = pronoun->ResolvePlaceholder($"<{segment}>", 0, 0, false);

		if (resolved is null && segment.Equals("mo", StringComparison.OrdinalIgnoreCase)) {
			string worldOnly = Plugin.Targets.MouseOverTarget?.Name.ToString() ?? "none";
			if (worldOnly != "none")
				Plugin.Log.Warning($"/ifmo: the game resolved <mo> to nothing while Dalamud reports {worldOnly}. "
					+ "Suspect the ResolvePlaceholder arguments.");
		}

		return resolved;
	}

	public void DrawSection() {
		var s = UI.Chrome.Scale;

		ImGui.TextWrapped("Evaluates a target chain left to right and executes the action directly with native queueing on the first valid target.");
		ImGui.Spacing();

		UI.Chrome.SectionLabel("Target Chains");
		ImGui.Spacing();
		if (ImGui.BeginTable("ifmo_chain", 2,
			ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) {
			ImGui.TableSetupColumn("Token", ImGuiTableColumnFlags.WidthFixed, 140f * s);
			ImGui.TableSetupColumn("Behavior");
			ImGui.TableHeadersRow();
			Row("{mo}", "Mouseover if valid, otherwise current target.");
			Row("{mo|2}", "Mouseover, then party slot 2, otherwise current target.");
			Row("{mo|2|noop}", "Mouseover, then party slot 2, otherwise do nothing (never self-casts).");
			ImGui.EndTable();
		}

		ImGui.Spacing();
		ImGui.TextWrapped("Any standard FFXIV placeholder works (mo, t, f, 2-8, me). Ending with noop skips self on <mo> unless me or 1 is explicitly listed.");

		ImGui.Spacing();
		UI.Chrome.SectionLabel("Overwrite Prevention");
		ImGui.Spacing();
		ImGui.TextWrapped("Prefix with --no-overwrite to block the cast if the chosen target already has your status active (plus a 1.5s mash guard while the first cast is in flight).");
		ImGui.TextDisabled("Optional: --no-overwrite 3 (allow refresh under 3s) or --no-overwrite \"Status Name\" 3.");

		ImGui.Spacing();
		UI.Chrome.SectionLabel("Examples");
		ImGui.Spacing();
		foreach (var (template, buttonId) in Templates) {
			if (UI.Chrome.NeonButton(buttonId, UI.Neon.Accent))
				ImGui.SetClipboardText(template);
			ImGui.SameLine(0f, 10f * s);
			ImGui.AlignTextToFramePadding();
			ImGui.TextUnformatted(template);
		}
	}

	public void DrawDiagnostics() {
		ImGui.TextDisabled($"Last press: {this.lastDecision}");
		UI.DiagLog.Line($"last press: {this.lastDecision}");
	}

	private static void Row(string token, string what) {
		ImGui.TableNextRow();
		ImGui.TableNextColumn();
		ImGui.TextUnformatted(token);
		ImGui.TableNextColumn();
		ImGui.TextWrapped(what);
	}

	private static string Reason(uint status) => Features.ItemUse.ItemUseFeature.Reason(status);

	private static string Explain(uint status) => status == 0 ? "" : $" \"{Reason(status)}\"";

	private static void Trace(string message) {
		Plugin.Log.Information(message);
		Plugin.Diag(message);
	}

	public void Dispose() => Plugin.Commands.RemoveHandler("/ifmo");
}
