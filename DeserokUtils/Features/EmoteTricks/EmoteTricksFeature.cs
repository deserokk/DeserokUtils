using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;

using DeserokUtils.Input;
using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DeserokUtils.Features.EmoteTricks;

internal sealed unsafe class EmoteTricksFeature: IDisposable {
	public string TabTitle => "Emote Tricks";

	public string Summary => "Framerate-independent runners for Plop and sheathed weapon glow.";

	private const long StepGapMs = 20;
	private const long PlopPrepWaitMs = 1_000;
	private const int MinJumpDelayMs = 50;
	private const int MaxJumpDelayMs = 500;

	private readonly Queue<(long AtMs, string Command)> steps = new(8);
	private string lastAction = "nothing yet";

	public EmoteTricksFeature() {
		Plugin.RegisterSub("plop", "Run the midair play-dead plop (optional: jump delay in ms)", (_, args) => this.TriggerPlop(args));
		Plugin.RegisterSub("glow", "Keep your weapon glow active while sheathed", (_, _) => this.TriggerGlow());
	}

	public void TriggerPlop(string? rawArgs = null) {
		if (!CanRunTrick(allowCombat: true, out string reason)) {
			this.lastAction = $"plop skipped ({reason})";
			Plugin.Diag($"EmoteTricks: {this.lastAction}");
			return;
		}

		int delayMs = Math.Clamp(Plugin.Config.PlopJumpDelayMs, MinJumpDelayMs, MaxJumpDelayMs);
		string args = (rawArgs ?? string.Empty).Trim();
		if (args.Length > 0 && int.TryParse(args, out int parsed))
			delayMs = Math.Clamp(parsed, MinJumpDelayMs, MaxJumpDelayMs);

		string starter = (Plugin.Config.PlopEmote ?? string.Empty).Trim();
		if (starter.Length == 0)
			starter = "/hum motion";
		if (!starter.StartsWith('/'))
			starter = "/" + starter;

		long now = Environment.TickCount64;
		this.steps.Clear();
		this.steps.Enqueue((now, starter));
		long t = now + PlopPrepWaitMs;
		this.steps.Enqueue((t, "/bm"));
		t += StepGapMs;
		this.steps.Enqueue((t, "/pdead motion"));
		t += StepGapMs;
		this.steps.Enqueue((t, "/bm"));
		t += delayMs;
		this.steps.Enqueue((t, "/gaction \"Jump\""));

		this.lastAction = $"plop ({starter}, jump +{delayMs} ms)";
		Plugin.Diag($"EmoteTricks: {this.lastAction}");
	}

	public void TriggerGlow() {
		if (!CanRunTrick(allowCombat: false, out string reason)) {
			this.lastAction = $"glow skipped ({reason})";
			Plugin.Diag($"EmoteTricks: {this.lastAction}");
			return;
		}

		UIState* ui = UIState.Instance();
		bool alreadyDrawn = ui is not null && ui->WeaponState.IsUnsheathed;

		long t = Environment.TickCount64;
		this.steps.Clear();
		if (!alreadyDrawn) {
			this.steps.Enqueue((t, "/bm"));
			t += StepGapMs;
		}
		this.steps.Enqueue((t, "/sit"));
		t += StepGapMs;
		this.steps.Enqueue((t, "/automove on"));
		t += StepGapMs;
		this.steps.Enqueue((t, "/automove off"));

		this.lastAction = alreadyDrawn ? "glow (weapon already drawn)" : "glow (drew + sat)";
		Plugin.Diag($"EmoteTricks: {this.lastAction}");
	}

	private static bool CanRunTrick(bool allowCombat, out string reason) {
		if (Plugin.Objects.LocalPlayer is null) {
			reason = "not logged in";
			return false;
		}
		if (!allowCombat && Plugin.Condition[ConditionFlag.InCombat]) {
			reason = "in combat";
			return false;
		}
		if (Plugin.Condition[ConditionFlag.Mounted]
			|| Plugin.Condition[ConditionFlag.InFlight]
			|| Plugin.Condition[ConditionFlag.Diving]) {
			reason = "mounted";
			return false;
		}
		if (Plugin.Condition[ConditionFlag.BetweenAreas]
			|| Plugin.Condition[ConditionFlag.BetweenAreas51]
			|| Plugin.Condition[ConditionFlag.WatchingCutscene]) {
			reason = "transitioning";
			return false;
		}
		reason = string.Empty;
		return true;
	}

	public void Tick() {
		if (this.steps.Count == 0)
			return;

		long now = Environment.TickCount64;
		if (this.steps.Peek().AtMs > now)
			return;

		var (_, cmd) = this.steps.Dequeue();
		GameCommands.RunNow(cmd);
	}

	public void DrawTab() {
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;
		var cfg = Plugin.Config;

		Chrome.SectionLabel("Plop (midair play dead)");
		ImGui.TextDisabled("Command: /dsu plop  (or /dsu plop 150 to test a specific delay)");

		if (ImGui.Button("Test Plop##et_plop"))
			this.TriggerPlop();
		ImGui.SameLine(0f, 12f * s);
		if (KeybindPicker.Draw("plop", cfg.PlopKey, repeats: false))
			cfg.Save();

		ImGui.Spacing();

		string emote = cfg.PlopEmote;
		ImGui.SetNextItemWidth(MathF.Min(220f * s, avail * 0.55f));
		if (ImGui.InputText("Starter emote##et_emote", ref emote, 64)) {
			cfg.PlopEmote = emote;
			cfg.SaveWhenIdle();
		}

		int delay = Math.Clamp(cfg.PlopJumpDelayMs, MinJumpDelayMs, MaxJumpDelayMs);
		ImGui.SetNextItemWidth(MathF.Min(220f * s, avail * 0.55f));
		if (ImGui.SliderInt("Jump delay##et_delay", ref delay, MinJumpDelayMs, MaxJumpDelayMs, "%d ms")) {
			cfg.PlopJumpDelayMs = delay;
			cfg.SaveWhenIdle();
		}
		ImGui.TextDisabled("If you jump before falling (or have high ping), raise this. If you fall without jumping, lower it.");

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Sheathed weapon glow");
		ImGui.TextDisabled("Command: /dsu glow — keeps your drawn weapon glow active on your back.");

		if (ImGui.Button("Trigger Glow##et_glow"))
			this.TriggerGlow();
		ImGui.SameLine(0f, 12f * s);
		if (KeybindPicker.Draw("glow", cfg.GlowKey, repeats: false))
			cfg.Save();
	}

	public void DrawDiagnostics() {
		UIState* ui = UIState.Instance();
		bool drawn = ui is not null && ui->WeaponState.IsUnsheathed;
		DiagLog.Line($"weapon unsheathed: {drawn}, queued steps: {this.steps.Count}");
		DiagLog.Line($"last action: {this.lastAction}");
	}

	public void Dispose() {
		this.steps.Clear();
	}
}
