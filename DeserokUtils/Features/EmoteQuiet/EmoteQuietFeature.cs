using System;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;

using DeserokUtils.UI;

namespace DeserokUtils.Features.EmoteQuiet;

internal sealed class EmoteQuietFeature: IDisposable {
	public string TabTitle => "EmoteQuiet";

	public string Summary => "Hides emote spam for a set time, leaving the game's own log messages on.";

	private readonly EmoteInterceptor interceptor = new();
	private readonly IncomingEmoteFilter incoming = new();

	public EmoteQuietFeature() {
		Plugin.RegisterSub("emotequiet", "Toggle announcing an emote once, then hiding its repeats.", this.OnCommand);

		this.incoming.Sync();
	}

	public void Sync() {
		this.interceptor.Sync();
		this.incoming.Sync();
	}

	private void OnCommand(string command, string arguments) {
		string arg = arguments.Trim().ToLowerInvariant();

		switch (arg) {
			case "on" or "off" or "toggle":
				Plugin.Config.EmoteQuietEnabled = arg switch {
					"on" => true,
					"off" => false,
					_ => !Plugin.Config.EmoteQuietEnabled,
				};
				Plugin.Config.Save();
				this.interceptor.Sync();
				Plugin.Chat.Print($"[EmoteQuiet] {(Plugin.Config.EmoteQuietEnabled ? "ON" : "off")}."
					+ (Plugin.Config.EmoteQuietEnabled
						? " Make sure \"Display log message\" is ticked in the emote window, or there is nothing to suppress."
						: ""));
				return;

			case "reset" or "clear":
				this.interceptor.Reset();
				this.incoming.Reset();
				return;

			case "others":
				Plugin.Config.EmoteQuietIncomingEnabled = !Plugin.Config.EmoteQuietIncomingEnabled;
				Plugin.Config.Save();
				this.incoming.Sync();
				Plugin.Chat.Print($"[EmoteQuiet] hiding other people's repeats: "
					+ $"{(Plugin.Config.EmoteQuietIncomingEnabled ? "ON" : "off")}.");
				return;

			case "":
				this.ReportState();
				return;
		}

		if (arg.StartsWith("sniff", StringComparison.Ordinal)) {
			this.OnSniff(arg["sniff".Length..].Trim());
			return;
		}

		Plugin.Chat.PrintError($"[EmoteQuiet] unknown argument \"{arg}\". Use on, off, others, reset, or sniff.");
	}

	private void ReportState() {
		if (!this.interceptor.Available) {
			Plugin.Chat.PrintError("[EmoteQuiet] EmoteManager.ExecuteEmote could not be resolved -- suppression cannot work. See /xllog.");
			return;
		}

		int active = this.interceptor.ActiveWindowCount();
		Plugin.Chat.Print(
			$"[EmoteQuiet] {(Plugin.Config.EmoteQuietEnabled ? "ON" : "off")}, "
			+ $"window {Plugin.Config.EmoteQuietWindowSeconds}s, "
			+ $"{active} emote(s) currently quiet. "
			+ $"Others' repeats: {(Plugin.Config.EmoteQuietIncomingEnabled ? $"hidden ({this.incoming.SuppressedCount} so far)" : "shown")}."
			+ (this.interceptor.Sniffing ? $" Recording, {this.interceptor.SniffRemaining.TotalSeconds:0}s left." : ""));
	}

	private void OnSniff(string rest) {
		if (rest is "off" or "stop") {
			if (this.interceptor.Sniffing)
				this.interceptor.StopSniffing();
			else
				Plugin.Chat.Print("[EmoteQuiet] the recorder was not running.");
			return;
		}

		if (!this.interceptor.Available) {
			Plugin.Chat.PrintError("[EmoteQuiet] EmoteManager.ExecuteEmote could not be resolved -- nothing to hook. See /xllog.");
			return;
		}

		TimeSpan duration = EmoteInterceptor.DefaultSniffDuration;
		if (rest.Length > 0) {
			if (!int.TryParse(rest, out int seconds) || seconds <= 0) {
				Plugin.Chat.PrintError($"[EmoteQuiet] \"{rest}\" is not a number of seconds. Try /emotequiet sniff 120.");
				return;
			}
			duration = TimeSpan.FromSeconds(seconds);
		}

		this.interceptor.StartSniffing(duration);
		Plugin.Chat.Print($"[EmoteQuiet] recording for {duration.TotalSeconds:0}s -- every emote prints what it was passed and what was done to it.");
	}

	public void DrawTab() {
		this.interceptor.Sync();
		float s = Chrome.Scale;

		if (!this.interceptor.Available) {
			ImGui.TextColored(Neon.Red,
				"EmoteManager.ExecuteEmote could not be resolved. Suppression cannot work. See /xllog.");
			return;
		}

		bool enabled = Plugin.Config.EmoteQuietEnabled;
		if (Chrome.ToggleRow("##eq_out", "Suppress outgoing emote log messages", ref enabled)) {
			Plugin.Config.EmoteQuietEnabled = enabled;
			Plugin.Config.Save();
			this.interceptor.Sync();
		}

		bool others = Plugin.Config.EmoteQuietIncomingEnabled;
		if (Chrome.ToggleRow("##eq_in", "Hide repeats from other players", ref others)) {
			Plugin.Config.EmoteQuietIncomingEnabled = others;
			Plugin.Config.Save();
			this.incoming.Sync();
		}

		ImGui.Spacing();
		ImGui.TextDisabled("Quiet window (seconds per emote)");
		int window = Plugin.Config.EmoteQuietWindowSeconds;
		ImGui.SetNextItemWidth(160f * s);
		if (ImGui.InputInt("##eq_window", ref window))
			Plugin.Config.EmoteQuietWindowSeconds = Math.Clamp(window, 1, 3600);
		if (ImGui.IsItemDeactivatedAfterEdit())
			Plugin.Config.Save();
	}

	public void DrawDiagnostics() {
		this.interceptor.Sync();

		Chrome.SectionLabel("Currently quiet");
		int shown = 0;
		foreach (var (label, remaining) in this.interceptor.ActiveWindows()) {
			DiagLog.Line($"  {label} -- quiet for another {remaining.TotalSeconds:0}s");
			shown++;
		}
		if (shown == 0)
			DiagLog.Line("nothing -- the next use of any emote will announce");

		ImGui.Spacing();
		if (Chrome.NeonButton("Clear timers##eq_reset", Neon.Accent))
			this.interceptor.Reset();
		ImGui.SameLine();
		ImGui.TextDisabled("/emotequiet reset");

		if (Plugin.Config.EmoteQuietIncomingEnabled) {
			ImGui.Spacing();
			Chrome.SectionLabel("Incoming");
			int watching = this.incoming.ActiveWindowCount();
			DiagLog.Line(
				$"hidden so far: {this.incoming.SuppressedCount}  -  {watching} line(s) currently quiet");
		}

		ImGui.Spacing();
		Chrome.SectionLabel("Recorder");
		if (this.interceptor.Sniffing) {
			ImGui.TextColored(Neon.Green,
				$"recording -- {this.interceptor.SniffRemaining.TotalSeconds:0}s left");
			ImGui.SameLine();
			if (Chrome.NeonButton("Stop##eq_sniff", Neon.Red))
				this.interceptor.StopSniffing();
		}
		else {
			if (Chrome.NeonButton("Record for 90s##eq_sniff", Neon.Accent))
				this.interceptor.StartSniffing(EmoteInterceptor.DefaultSniffDuration);
			ImGui.SameLine();
			ImGui.TextDisabled("/emotequiet sniff");
		}
	}

	public void Dispose() {
		this.interceptor.Dispose();
		this.incoming.Dispose();
	}
}
