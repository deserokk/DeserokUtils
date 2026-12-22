using System;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;

using FFXIVClientStructs.FFXIV.Client.Game;

namespace DeserokUtils.Features.CastWatch;

internal sealed class CastWatchFeature: IDisposable {
	private readonly ActionWatcher watcher = new();

	public string TabTitle => "CastWatch";
	public string Summary => "/watch + /ifwatch -- run a macro line only if the action actually went off, including instants with no cast bar.";

	private const string Template =
		"/watch \"Nascent Flash\"\n"
		+ "/ac \"Nascent Flash\" <t>\n"
		+ "/wait 1\n"
		+ "/ifwatch /p Nascent Flash on {who}";

	private static readonly System.Text.RegularExpressions.Regex WhoPattern =
		new(@"\{who\}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

	public CastWatchFeature() {
		Plugin.Commands.AddHandler("/watch", new CommandInfo(this.OnWatch) {
			HelpMessage = "Arm a watch on an action, for use above an /ac in a macro.",

			ShowInHelp = false,
		});
		Plugin.Commands.AddHandler("/ifwatch", new CommandInfo(this.OnIfWatch) {
			HelpMessage = "Run a macro line only if the watched action went off.",
			ShowInHelp = false,
		});
	}

	private void OnWatch(string command, string arguments) {

		(string rest, TargetFilter filter, bool ok) = ParseFilter(arguments.Trim());
		if (!ok)
			return;
		string name = StripQuotes(rest);

		if (name.Length == 0) {
			if (this.watcher.ArmIsLive)
				Plugin.Chat.Print($"[CastWatch] watching: {this.watcher.WatchedName}{(this.watcher.Fired ? " (fired)" : "")}");
			else
				Plugin.Chat.Print("[CastWatch] nothing armed. Usage: /watch <action name>");
			return;
		}

		if (name is "-off" or "off" or "clear") {
			this.watcher.Disarm();
			Plugin.Chat.Print("[CastWatch] disarmed.");
			return;
		}

		if (!this.watcher.Available) {
			Plugin.Log.Warning("CastWatch: UseAction hook is not installed; /watch cannot run.");
			Plugin.Diag("CastWatch: UseAction hook is not installed.");
			return;
		}

		var resolved = Resolve(name);
		if (resolved is null) {
			string near = Features.ItemUse.ItemLookup.Suggest(name)
				?? Features.IfMouseover.ActionLookup.Suggest(name)
				?? string.Empty;
			var msg = $"CastWatch: no player action or usable item named \"{name}\"."
				+ (near.Length > 0 ? $" Did you mean \"{near}\"?" : string.Empty);
			Plugin.Log.Warning(msg);
			Plugin.Diag(msg);
			return;
		}

		(ActionType type, System.Collections.Generic.IReadOnlyCollection<uint> ids) = resolved.Value;

		WatchContext context = WatchContext.Capture();
		this.watcher.Arm(ids, name, type, context, filter);
		Plugin.Diag($"armed {name} ({type} [{string.Join(",", ids)}]) filter={filter} | {context.Summary()}");
	}

	private void OnIfWatch(string command, string arguments) {

		string payload = arguments.Trim();

		if (!this.watcher.Armed) {
			Plugin.Log.Warning("CastWatch: /ifwatch called with nothing armed (missing /watch line).");
			Plugin.Diag("CastWatch: /ifwatch with nothing armed.");
			return;
		}

		if (!this.watcher.ArmIsLive) {
			this.watcher.Disarm();
			Plugin.Log.Information($"CastWatch: watch expired after {ActionWatcher.Expiry.TotalSeconds:0}s.");
			Plugin.Diag($"CastWatch: watch expired after {ActionWatcher.Expiry.TotalSeconds:0}s.");
			return;
		}

		bool casting = this.IsCastingWatched(this.watcher.Filter, this.watcher.Context);
		bool pass = this.watcher.Fired || casting;

		string watched = this.watcher.WatchedName;
		bool sawAttempt = this.watcher.SawAttempt;
		bool lastResult = this.watcher.LastResult;
		bool fired = this.watcher.Fired;
		int attempts = this.watcher.Attempts;
		int filteredOut = this.watcher.FilteredOut;
		TargetFilter filter = this.watcher.Filter;

		string firedOn = this.watcher.Context?.Describe(this.watcher.FiredTargetId) ?? "unknown";

		ulong whoId = this.watcher.Fired
			? this.watcher.FiredTargetId
			: Plugin.Objects.LocalPlayer?.CastTargetObjectId ?? 0;
		WatchContext? ctx = this.watcher.Context;
		this.watcher.Disarm();

		Plugin.Diag($"{watched}: attempts={attempts} lastReturned={lastResult}"
			+ $" fired={fired}{(fired ? $" on {firedOn}" : "")} casting={casting}"
			+ (filter != TargetFilter.Any ? $" filter={filter}" : "")
			+ (filteredOut > 0 ? $" filteredOut={filteredOut}" : "")
			+ $" -> {(pass ? "PASS" : "CANCEL")}"
			+ (sawAttempt ? "" : "  [no attempt seen at all]"));

		if (!pass && filteredOut > 0) {
			var msg = $"CastWatch: {watched} went off, but did not match --{filter.ToString().ToLowerInvariant()}.";
			Plugin.Log.Information(msg);
			Plugin.Diag(msg);
		}

		if (pass) {
			if (payload.Length > 0) {
				string line = SubstituteWho(payload, ctx, whoId);

				Plugin.Diag($"passed -> running: {line}");
				GameCommands.Queue(line);
			}
			return;
		}

		if (payload.Length > 0) {

			Plugin.Diag($"did not go off -> suppressed: {payload}");
			return;
		}

		GameCommands.RunNow("/macrocancel");
		Plugin.Diag("/macrocancel executed inline.");
	}

	public void DrawTab() {
		var s = UI.Chrome.Scale;

		ImGui.TextWrapped("Run a macro follow-up line only if the watched action or item actually went off.");
		ImGui.Spacing();

		UI.Chrome.SectionLabel("Commands");
		ImGui.Spacing();
		if (ImGui.BeginTable("castwatch_cmds", 2,
			ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) {
			ImGui.TableSetupColumn("Command", ImGuiTableColumnFlags.WidthFixed, 190f * s);
			ImGui.TableSetupColumn("Effect");
			ImGui.TableHeadersRow();

			Row("/watch <name> [flag]", "Arm a watch before /ac or /dsuitem. Quotes optional.");
			Row("/watch off", "Clear the active watch.");
			Row("/ifwatch <command>", "Run <command> only if the watched action fired.");
			Row("/ifwatch", "Cancel the rest of the macro if the action did not fire.");

			ImGui.EndTable();
		}

		ImGui.Spacing();
		UI.Chrome.SectionLabel("Target Filters");
		ImGui.Spacing();
		if (ImGui.BeginTable("castwatch_filters", 2,
			ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) {
			ImGui.TableSetupColumn("Flag", ImGuiTableColumnFlags.WidthFixed, 190f * s);
			ImGui.TableSetupColumn("Matches when target is");
			ImGui.TableHeadersRow();

			Row("--any", "Anyone (default).");
			Row("--self", "Yourself.");
			Row("--notself", "Anyone other than yourself.");
			Row("--party", "Another party member.");

			ImGui.EndTable();
		}

		ImGui.Spacing();
		UI.Chrome.SectionLabel("{who} Token");
		ImGui.Spacing();
		ImGui.TextWrapped("Use {who} inside /ifwatch to insert the name of the target that actually received the action.");

		ImGui.Spacing();
		UI.Chrome.SectionLabel("Example");
		ImGui.Spacing();
		ImGui.TextUnformatted(Template);
		ImGui.Spacing();
		if (UI.Chrome.NeonButton("Copy Example##castwatch", UI.Neon.Accent))
			ImGui.SetClipboardText(Template);
	}

	public void DrawDiagnostics() {
		if (!this.watcher.Available) {
			ImGui.TextColored(UI.Neon.Red, "UseAction hook is not installed.");
			UI.DiagLog.Row("UseAction hook", false, "not installed");
			return;
		}

		UI.DiagLog.Row("UseAction hook", true, "ready");

		if (!this.watcher.Armed) {
			ImGui.TextDisabled("State: idle (nothing armed)");
			UI.DiagLog.Line("state: idle");
			return;
		}

		var status = !this.watcher.ArmIsLive
			? "expired"
			: this.watcher.Fired
				? "fired"
				: $"{this.watcher.Attempts} attempt(s), waiting";

		ImGui.TextUnformatted($"Watching: {this.watcher.WatchedName} ({status})");
		UI.DiagLog.Line($"watching: {this.watcher.WatchedName} ({status})");
	}

	private static void Row(string cmd, string what) {
		ImGui.TableNextRow();
		ImGui.TableNextColumn();
		ImGui.TextUnformatted(cmd);
		ImGui.TableNextColumn();
		ImGui.TextWrapped(what);
	}

	private static (string Remainder, TargetFilter Filter, bool Ok) ParseFilter(string input) {
		int dash = input.LastIndexOf("--", StringComparison.Ordinal);
		if (dash < 0)
			return (input, TargetFilter.Any, true);

		string flag = input[(dash + 2)..].Trim().ToLowerInvariant();
		string rest = input[..dash].Trim();

		TargetFilter? filter = flag switch {
			"self" => TargetFilter.Self,
			"notself" or "not-self" or "other" => TargetFilter.NotSelf,
			"party" or "partymember" => TargetFilter.Party,
			"any" => TargetFilter.Any,
			_ => null,
		};

		if (filter is null) {
			var msg = $"CastWatch: unknown filter \"--{flag}\". Use --self, --notself, --party or --any.";
			Plugin.Log.Warning(msg);
			Plugin.Diag(msg);
			return (rest, TargetFilter.Any, false);
		}

		return (rest, filter.Value, true);
	}

	private static string SubstituteWho(string payload, WatchContext? context, ulong whoId) {
		if (payload.IndexOf("{who}", StringComparison.OrdinalIgnoreCase) < 0)
			return payload;

		string name = context?.NameOf(whoId) ?? string.Empty;

		if (name.Length == 0) {
			name = "someone";
			Plugin.Diag($"{{who}} could not be resolved (id 0x{whoId:X}); used \"someone\".");
		}

		return WhoPattern.Replace(payload, name.Replace("$", "$$"));
	}

	private static string StripQuotes(string s) {
		if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
			return s[1..^1].Trim();
		return s;
	}

	private static (ActionType Type, System.Collections.Generic.IReadOnlyCollection<uint> Ids)? Resolve(string name) {
		var actionIds = Features.IfMouseover.ActionLookup.ResolveAllIds(name);
		uint? item = ResolveItemId(name);

		if (actionIds.Count > 0 && item is not null) {
			Plugin.Log.Information(
				$"CastWatch: \"{name}\" matches both an action ({actionIds.Count} id(s)) and an item ({item}); watching the action.");
			return (ActionType.Action, actionIds);
		}

		if (actionIds.Count > 0)
			return (ActionType.Action, actionIds);
		if (item is not null)
			return (ActionType.Item, new[] { item.Value });
		return null;
	}

	private static uint? ResolveItemId(string name) => DeserokUtils.Features.ItemUse.ItemLookup.Resolve(name);

	private bool IsCastingWatched(TargetFilter filter, WatchContext? context) {
		var player = Plugin.Objects.LocalPlayer;
		if (player is null || !player.IsCasting)
			return false;

		if (!this.watcher.MatchesWatch(this.watcher.WatchedType, player.CastActionId, out _, out _)) {
			Plugin.Diag($"casting id={player.CastActionId} castType={player.CastActionType}"
				+ $" vs watch {this.watcher.WatchedId} ({this.watcher.WatchedType}) -- no match");
			return false;
		}

		if (filter == TargetFilter.Any || context is null)
			return true;

		return context.Passes(filter, player.CastTargetObjectId, player.GameObjectId);
	}

	public void Dispose() {
		Plugin.Commands.RemoveHandler("/watch");
		Plugin.Commands.RemoveHandler("/ifwatch");
		this.watcher.Dispose();
	}
}
