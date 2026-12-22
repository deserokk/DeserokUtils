using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Textures;
using Dalamud.Utility;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace DeserokUtils.Features.PartyJobs;

internal sealed class PartyJobsFeature: IDisposable {
	public string TabTitle => "PartyJobs";

	public string Summary => "Fills in the job icon the party list leaves blank for members who are not in your zone.";

	private const uint JobIconBase = 62100;

	private static readonly TimeSpan RequestFloor = TimeSpan.FromSeconds(10);

	private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(2);

	private static readonly TimeSpan ProxyReadInterval = TimeSpan.FromMilliseconds(500);

	private DateTime lastRequest = DateTime.MinValue;

	private DateTime lastPoll = DateTime.MinValue;
	private DateTime nextProxyRead = DateTime.MinValue;
	private string lastNote = "nothing yet";
	private int drawnLastFrame;

	private readonly Dictionary<string, byte> proxyJobs = new(StringComparer.Ordinal);
	private readonly Dictionary<byte, ISharedImmediateTexture?> jobTextures = new();
	private readonly List<string> rowsSeen = new();

	private Vector2 lastSize;

	public PartyJobsFeature() {
		Plugin.PluginInterface.UiBuilder.Draw += this.Draw;
		Plugin.ClientState.TerritoryChanged += this.OnTerritoryChanged;

		Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ContentsFinder", this.OnDutyWindow);
	}

	private void OnTerritoryChanged(uint territory) => this.Request("you changed zone");

	private void OnDutyWindow(AddonEvent type, AddonArgs args) => this.Request("duty finder opened");

	private unsafe void Request(string why) {
		if (!Plugin.Config.PartyJobsEnabled)
			return;

		if (DateTime.UtcNow - this.lastRequest < RequestFloor) {
			Plugin.Diag($"PartyJobs: skipping refresh ({why}) -- within {RequestFloor.TotalSeconds:0}s of the last.");
			return;
		}

		if (!AnyoneAway()) return;

		var proxy = InfoProxyPartyMember.Instance();
		if (proxy is null)
			return;

		this.lastRequest = DateTime.UtcNow;
		this.nextProxyRead = DateTime.MinValue;
		bool ok = proxy->RequestData();
		this.lastNote = $"refreshed ({why}) -> {ok}";
		Plugin.Diag($"PartyJobs: {this.lastNote}");
	}

	private static unsafe bool AnyoneAway() {
		var unit = Plugin.GameGui.GetAddonByName("_PartyList");
		if (unit.IsNull || !unit.IsVisible)
			return false;

		var addon = (AddonPartyList*)(nint)unit;
		var iconIds = addon->PartyClassJobIconId;

		for (int i = 0; i < addon->MemberCount && i < iconIds.Length; i++) {
			if (iconIds[i] == 0)
				return true;
		}
		return false;
	}

	private unsafe void Draw() {
		this.drawnLastFrame = 0;

		if (!Plugin.Config.PartyJobsEnabled)
			return;

		if (Plugin.PluginInterface.UiBuilder.CutsceneActive)
			return;

		var now = DateTime.UtcNow;

		if (Plugin.Config.PartyJobsPoll && now - this.lastRequest >= PollInterval
			&& now - this.lastPoll >= PollInterval) {
			this.lastPoll = now;
			this.Request("2-minute poll");
		}

		var unit = Plugin.GameGui.GetAddonByName("_PartyList");
		if (unit.IsNull || !unit.IsVisible)
			return;

		var addon = (AddonPartyList*)(nint)unit;
		var iconIds = addon->PartyClassJobIconId;
		var rows = addon->PartyMembers;

		bool proxyLoadedThisFrame = false;
		bool recordDiag = now >= this.nextProxyRead;
		if (recordDiag)
			this.rowsSeen.Clear();

		var list = ImGui.GetBackgroundDrawList();

		for (int i = 0; i < addon->MemberCount && i < rows.Length && i < iconIds.Length; i++) {
			if (iconIds[i] != 0)
				continue;

			var icon = rows[i].ClassJobIcon;
			if (icon is null || rows[i].Name is null)
				continue;

			if (!proxyLoadedThisFrame && now >= this.nextProxyRead) {
				this.nextProxyRead = now + ProxyReadInterval;
				this.ReadProxy();
				proxyLoadedThisFrame = true;
			}
			if (this.proxyJobs.Count == 0)
				return;

			string rowText = rows[i].Name->NodeText.ExtractText();
			var matched = TryMatch(this.proxyJobs, rowText, out byte job, out string how);
			if (recordDiag)
				this.rowsSeen.Add($"\"{rowText}\" -> {how}");

			if (!matched || job == 0)
				continue;

			var texture = this.TextureFor(job);
			if (texture is null)
				continue;
			var wrap = texture.GetWrapOrEmpty();

			var node = icon->AtkResNode;
			float scale = addon->AtkUnitBase.Scale * node.ScaleX;
			float scaleY = addon->AtkUnitBase.Scale * node.ScaleY;

			var min = new Vector2(node.ScreenX, node.ScreenY);
			var max = min + new Vector2(node.Width * scale, node.Height * scaleY);
			list.AddImage(wrap.Handle, min, max);

			this.lastSize = max - min;
			this.drawnLastFrame++;
		}
	}

	private ISharedImmediateTexture? TextureFor(byte job) {
		if (this.jobTextures.TryGetValue(job, out var cached))
			return cached;

		cached = Plugin.Textures.TryGetFromGameIcon(new GameIconLookup(JobIconBase + job), out var tex)
			? tex
			: null;
		this.jobTextures[job] = cached;
		return cached;
	}

	private unsafe void ReadProxy() {
		this.proxyJobs.Clear();
		var proxy = InfoProxyPartyMember.Instance();
		if (proxy is null)
			return;

		for (uint i = 0; i < proxy->EntryCount; i++) {
			var entry = proxy->GetEntry(i);
			if (entry is null)
				continue;
			string name = entry->NameString;
			if (name.Length > 0)
				this.proxyJobs[name] = entry->Job;
		}
	}

	private static bool TryMatch(Dictionary<string, byte> jobs, string rowText, out byte job, out string how) {
		foreach (var pair in jobs) {
			if (rowText.EndsWith(pair.Key, StringComparison.Ordinal)) {
				job = pair.Value;
				how = "exact";
				return true;
			}
		}

		var visible = rowText.TrimEnd();
		if (visible.EndsWith('\u2026')) visible = visible[..^1];
		else if (visible.EndsWith("...", StringComparison.Ordinal)) visible = visible[..^3];
		visible = visible.TrimEnd();

		string? best = null;
		int bestLength = 0;
		bool tied = false;

		foreach (var pair in jobs) {
			int overlap = Overlap(visible, pair.Key);
			if (overlap < MinOverlap) continue;

			if (overlap > bestLength) {
				best = pair.Key;
				bestLength = overlap;
				tied = false;
			}
			else if (overlap == bestLength) {
				tied = true;
			}
		}

		if (best is null || tied) {
			job = 0;
			how = tied ? "truncated, two members fit, left blank" : "no match";
			return false;
		}

		job = jobs[best];
		how = $"truncated, {bestLength} characters";
		return true;
	}

	private const int MinOverlap = 4;

	private static int Overlap(string visible, string name) {
		for (int k = Math.Min(visible.Length, name.Length); k > 0; k--) {
			if (!visible.EndsWith(name.AsSpan(0, k), StringComparison.Ordinal))
				continue;

			int before = visible.Length - k - 1;
			if (before < 0 || visible[before] == ' ')
				return k;
		}

		return 0;
	}

	public void DrawTab() {
		var poll = Plugin.Config.PartyJobsPoll;
		if (Chrome.ToggleRow("##partyjobs_poll", "Refresh every 2 minutes while someone is away", ref poll)) {
			Plugin.Config.PartyJobsPoll = poll;
			Plugin.Config.Save();
		}

		ImGui.Spacing();
		if (Chrome.NeonButton("Refresh Now##partyjobs_refresh", Neon.Accent)) {
			this.lastRequest = DateTime.MinValue;
			this.Request("asked in the tab");
		}
	}

	public void DrawDiagnostics() {
		DiagLog.Line($"drawing {this.drawnLastFrame} icon(s) at {this.lastSize.X:0}x{this.lastSize.Y:0}px | {this.lastNote}");
		foreach (string row in this.rowsSeen)
			DiagLog.Line($"  {row}");
	}

	public void Dispose() {
		Plugin.PluginInterface.UiBuilder.Draw -= this.Draw;
		Plugin.ClientState.TerritoryChanged -= this.OnTerritoryChanged;
		Plugin.AddonLifecycle.UnregisterListener(this.OnDutyWindow);
	}
}
