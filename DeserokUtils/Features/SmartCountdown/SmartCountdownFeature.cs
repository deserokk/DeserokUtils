using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Lumina.Excel.Sheets;

namespace DeserokUtils.Features.SmartCountdown;

internal sealed unsafe class SmartCountdownFeature: IDisposable {
	public string TabTitle => "Smart Countdown";

	public string Summary => "Starts a countdown sized for your party's jobs; press again to cancel.";

	private const int MinSeconds = 5;
	private const int MaxSeconds = 30;
	private const int DefaultBaseline = 10;
	private const long MashGuardMs = 800;

	private static readonly (string Abbrev, int Seconds)[] BuiltInDefaults = {
		("DNC", 16),
		("AST", 16),
		("SCH", 16),
		("SAM", 14),
	};

	private static readonly (byte Role, string Title)[] RoleOrder = {
		(1, "Tanks"),
		(4, "Healers"),
		(2, "Melee"),
		(3, "Ranged & Casters"),
	};

	private sealed record JobEntry(string Abbrev, string Name, byte Role, int SortKey);

	private List<JobEntry>? jobs;
	private long countdownEndsAt;
	private long lastStartAt;
	private long confirmCancelUntil;
	private bool pendingCancelYesno;
	private string lastAction = "nothing yet";

	public SmartCountdownFeature() {
		EnsureDefaultsSeeded();
		Plugin.RegisterSub("cd", "Start or cancel a party-aware countdown (optional: seconds or 0)", (_, args) => this.Trigger(args));
		Plugin.Chat.ChatMessage += this.OnChatMessage;
		Plugin.Condition.ConditionChange += this.OnConditionChange;
		Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", this.OnSelectYesno);
	}

	private static void EnsureDefaultsSeeded() {
		var cfg = Plugin.Config;
		if (cfg.SmartCdDefaultsSeeded)
			return;

		cfg.SmartCdDefaultSeconds = Math.Clamp(cfg.SmartCdDefaultSeconds, MinSeconds, MaxSeconds);
		foreach (var (abbrev, secs) in BuiltInDefaults) {
			if (!cfg.SmartCdJobSeconds.ContainsKey(abbrev))
				cfg.SmartCdJobSeconds[abbrev] = secs;
		}
		cfg.SmartCdDefaultsSeeded = true;
		cfg.Save();
	}

	private static void ResetDefaults() {
		var cfg = Plugin.Config;
		cfg.SmartCdDefaultSeconds = DefaultBaseline;
		cfg.SmartCdJobSeconds.Clear();
		foreach (var (abbrev, secs) in BuiltInDefaults)
			cfg.SmartCdJobSeconds[abbrev] = secs;
		cfg.SmartCdDefaultsSeeded = true;
		cfg.Save();
	}

	public void Trigger(string? rawArgs = null) {
		long now = Environment.TickCount64;
		string args = (rawArgs ?? string.Empty).Trim();

		if (args.Length > 0) {
			if (args.Equals("0", StringComparison.Ordinal)
				|| args.Equals("cancel", StringComparison.OrdinalIgnoreCase)
				|| args.Equals("stop", StringComparison.OrdinalIgnoreCase)) {
				this.CancelCountdown();
				return;
			}

			if (int.TryParse(args, out int explicitSecs)) {
				int clamped = Math.Clamp(explicitSecs, MinSeconds, MaxSeconds);
				this.StartCountdown(clamped, "manual", now);
				return;
			}
		}

		if (now - this.lastStartAt < MashGuardMs)
			return;

		if (this.countdownEndsAt > now && !Plugin.Condition[ConditionFlag.InCombat]) {
			this.CancelCountdown();
			return;
		}

		var (seconds, reason) = this.ResolvePartySeconds();
		this.StartCountdown(seconds, reason, now);
	}

	private void StartCountdown(int seconds, string reason, long now) {
		GameCommands.Queue($"/countdown {seconds}");
		this.lastStartAt = now;
		this.countdownEndsAt = now + (seconds * 1000L) + 500;
		this.lastAction = $"started {seconds}s ({reason})";
		Plugin.Diag($"SmartCountdown: {this.lastAction}");
	}

	private void CancelCountdown() {

		this.confirmCancelUntil = Environment.TickCount64 + 3_000;
		this.pendingCancelYesno = false;
		GameCommands.Queue("/countdown");
		this.countdownEndsAt = 0;
		this.lastAction = "canceled countdown";
		Plugin.Diag($"SmartCountdown: {this.lastAction}");
	}

	private void OnSelectYesno(AddonEvent type, AddonArgs args) {
		if (Environment.TickCount64 > this.confirmCancelUntil || args.Addon.IsNull)
			return;

		var addon = (AddonSelectYesno*)args.Addon.Address;
		if (addon is null)
			return;

		string prompt = addon->PromptText is not null
			? addon->PromptText->NodeText.ToString()
			: string.Empty;
		if (prompt.Length == 0) {
			var atk = &addon->AtkUnitBase;
			if (atk->AtkValues is not null && atk->AtkValuesCount > 0)
				prompt = atk->AtkValues[0].GetValueAsString() ?? string.Empty;
		}

		if (!prompt.Contains("countdown", StringComparison.OrdinalIgnoreCase))
			return;

		this.pendingCancelYesno = true;
	}

	public void Tick() {
		if (!this.pendingCancelYesno)
			return;

		this.pendingCancelYesno = false;
		this.confirmCancelUntil = 0;

		var addon = Plugin.GameGui.GetAddonByName("SelectYesno", 1);
		if (addon.Address == nint.Zero || !addon.IsVisible)
			return;

		var unit = (AtkUnitBase*)addon.Address;
		var values = stackalloc AtkValue[1];
		values[0] = default;
		values[0].Type = AtkValueType.Int;
		values[0].Int = 0;
		unit->FireCallback(1, values, true);
		Plugin.Diag("SmartCountdown: confirmed cancel prompt");
	}

	private (int Seconds, string Reason) ResolvePartySeconds() {
		var cfg = Plugin.Config;
		int best = Math.Clamp(cfg.SmartCdDefaultSeconds, MinSeconds, MaxSeconds);
		string winner = "default";

		if (Plugin.Party.Length > 0) {
			foreach (var member in Plugin.Party) {
				string abbrev = member.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty;
				ConsiderJob(abbrev, cfg.SmartCdJobSeconds, ref best, ref winner);
			}
		}
		else {
			var player = Plugin.Objects.LocalPlayer;
			if (player is not null) {
				string abbrev = player.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty;
				ConsiderJob(abbrev, cfg.SmartCdJobSeconds, ref best, ref winner);
			}
		}

		return (best, winner);
	}

	private static void ConsiderJob(string abbrev, Dictionary<string, int> overrides, ref int best, ref string winner) {
		if (abbrev.Length == 0)
			return;

		if (!overrides.TryGetValue(abbrev, out int secs) || secs <= 0)
			return;

		int clamped = Math.Clamp(secs, MinSeconds, MaxSeconds);
		if (clamped > best) {
			best = clamped;
			winner = abbrev;
		}
	}

	private void OnChatMessage(IHandleableChatMessage msg) {
		if (msg.LogKind is not (XivChatType.SystemMessage or XivChatType.Notice))
			return;

		string text = msg.Message.TextValue;
		if (text.Length == 0)
			return;

		const string startPrefix = "Battle commencing in ";
		if (text.StartsWith(startPrefix, StringComparison.Ordinal)) {
			int i = startPrefix.Length;
			int parsed = 0;
			while (i < text.Length && text[i] is >= '0' and <= '9') {
				parsed = (parsed * 10) + (text[i] - '0');
				i++;
			}
			if (parsed >= MinSeconds && parsed <= MaxSeconds)
				this.countdownEndsAt = Environment.TickCount64 + (parsed * 1000L) + 500;
			return;
		}

		if (text.Contains("Countdown canceled", StringComparison.Ordinal))
			this.countdownEndsAt = 0;
	}

	private void OnConditionChange(ConditionFlag flag, bool value) {
		if (flag == ConditionFlag.InCombat && value)
			this.countdownEndsAt = 0;
	}

	private List<JobEntry> GetJobs() {
		if (this.jobs is not null)
			return this.jobs;

		var list = new List<JobEntry>(24);
		var sheet = Plugin.Data.GetExcelSheet<ClassJob>();
		if (sheet is not null) {
			foreach (var row in sheet) {
				if (row.RowId == 0 || row.JobIndex == 0 || row.IsLimitedJob)
					continue;
				if (row.Role is < 1 or > 4)
					continue;

				string abbrev = row.Abbreviation.ExtractText();
				if (abbrev.Length == 0)
					continue;

				string name = row.Name.ExtractText();
				list.Add(new JobEntry(abbrev, name, row.Role, row.UIPriority));
			}
		}

		list.Sort((a, b) => {
			int cmp = a.SortKey.CompareTo(b.SortKey);
			return cmp != 0 ? cmp : string.CompareOrdinal(a.Abbrev, b.Abbrev);
		});

		this.jobs = list;
		return list;
	}

	public void DrawTab() {
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;
		var cfg = Plugin.Config;

		ImGui.TextDisabled("Command: /dsu cd  (press once to start, press again to cancel)");
		ImGui.Spacing();

		int defSecs = Math.Clamp(cfg.SmartCdDefaultSeconds, MinSeconds, MaxSeconds);
		float resetW = ImGui.CalcTextSize("Reset defaults").X + 20f * s;
		float sliderW = MathF.Max(140f * s, avail - resetW - 140f * s);

		ImGui.SetNextItemWidth(sliderW);
		if (ImGui.SliderInt("Default (s)##sc_def", ref defSecs, MinSeconds, MaxSeconds, "%d s")) {
			cfg.SmartCdDefaultSeconds = defSecs;
			cfg.SaveWhenIdle();
		}

		ImGui.SameLine(0f, 12f * s);
		if (ImGui.Button("Reset defaults##sc_reset"))
			ResetDefaults();

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Per-job timers (seconds, 0 = default)");
		ImGui.TextDisabled("Limited jobs are excluded. New expansion jobs appear here automatically.");
		ImGui.Spacing();

		var allJobs = this.GetJobs();
		int cols = Math.Max(2, Math.Min(4, (int)(avail / (118f * s))));
		float colW = avail / cols;
		float inputW = 46f * s;

		foreach (var (role, title) in RoleOrder) {
			ImGui.TextColored(Neon.Dim, title);

			int col = 0;
			foreach (var job in allJobs) {
				if (job.Role != role)
					continue;

				if (col > 0)
					ImGui.SameLine(col * colW);

				int val = cfg.SmartCdJobSeconds.TryGetValue(job.Abbrev, out int saved) ? saved : 0;
				bool hasOverride = val > 0;

				if (hasOverride)
					ImGui.PushStyleColor(ImGuiCol.Text, Neon.Accent);
				ImGui.AlignTextToFramePadding();
				ImGui.TextUnformatted(job.Abbrev);
				if (hasOverride)
					ImGui.PopStyleColor();

				if (ImGui.IsItemHovered() && job.Name.Length > 0)
					ImGui.SetTooltip(job.Name);

				ImGui.SameLine(col * colW + 42f * s);
				ImGui.SetNextItemWidth(inputW);
				if (ImGui.InputInt($"##sc_{job.Abbrev}", ref val, 0, 0)) {
					if (val <= 0) {
						cfg.SmartCdJobSeconds.Remove(job.Abbrev);
					}
					else {
						cfg.SmartCdJobSeconds[job.Abbrev] = Math.Clamp(val, MinSeconds, MaxSeconds);
					}
					cfg.Save();
				}

				col++;
				if (col >= cols)
					col = 0;
			}

			ImGui.Spacing();
		}
	}

	public void DrawDiagnostics() {
		long remMs = Math.Max(0, this.countdownEndsAt - Environment.TickCount64);
		var (secs, reason) = this.ResolvePartySeconds();
		DiagLog.Line($"next countdown for current party: {secs}s ({reason})");
		DiagLog.Line($"active countdown: {(remMs > 0 ? $"{remMs / 1000.0:0.0}s left" : "none")}");
		DiagLog.Line($"last action: {this.lastAction}");
	}

	public void Dispose() {
		Plugin.Chat.ChatMessage -= this.OnChatMessage;
		Plugin.Condition.ConditionChange -= this.OnConditionChange;
		Plugin.AddonLifecycle.UnregisterListener(this.OnSelectYesno);
	}
}
