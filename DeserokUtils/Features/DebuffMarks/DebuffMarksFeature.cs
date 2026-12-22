using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Interface;

using DeserokUtils.Features.EphemeralMarks;
using DeserokUtils.UI;

namespace DeserokUtils.Features.DebuffMarks;

internal sealed class DebuffMarksFeature: IDisposable {
	public string TabTitle => "Debuffs";

	public string Summary => "Puts an icon over the head of anyone carrying a status you name.";

	private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(100);
	private static readonly DebuffMark DefaultPreview = new();

	private readonly MarkFont font = new(MarkFace.Icons);

	private readonly List<(ulong Id, int Entry, int Slot)> hits = new();
	private readonly Dictionary<ulong, Vector2> smoothed = new();
	private readonly HashSet<ulong> seenThisFrame = new();
	private readonly List<ulong> staleScratch = new();

	private Dictionary<string, uint[]>? statusIndex;

	private DateTime lastScan = DateTime.MinValue;
	private DateTime lastFrame = DateTime.UtcNow;

	public DebuffMarksFeature() {
		Plugin.RegisterSub("debuffs", "Toggle the icon over anyone carrying a status you watch.", this.OnCommand);
		Plugin.PluginInterface.UiBuilder.Draw += this.Draw;
	}

	public int MarkedNow => this.hits.Count;

	private void OnCommand(string command, string arguments) {
		string arg = arguments.Trim().ToLowerInvariant();
		if (arg is "on" or "off" or "toggle" or "") {
			if (arg.Length > 0) {
				Plugin.Config.DebuffMarksEnabled = arg switch {
					"on" => true,
					"off" => false,
					_ => !Plugin.Config.DebuffMarksEnabled,
				};
				Plugin.Config.Save();
			}

			Plugin.Chat.Print($"[Debuffs] {(Plugin.Config.DebuffMarksEnabled ? "ON" : "off")}, watching "
				+ $"{Plugin.Config.DebuffMarks.Count} status(es), {this.hits.Count} marked right now.");
			return;
		}

		Plugin.Chat.PrintError($"[Debuffs] unknown argument \"{arg}\". Use on, off, or nothing.");
	}

	public void Tick() {
		if (!Plugin.Config.DebuffMarksEnabled || Plugin.Config.DebuffMarks.Count == 0) {
			if (this.hits.Count > 0)
				this.hits.Clear();
			if (this.smoothed.Count > 0)
				this.smoothed.Clear();
			return;
		}
		if (DateTime.UtcNow - this.lastScan < ScanInterval)
			return;

		this.lastScan = DateTime.UtcNow;
		this.hits.Clear();

		var watches = Plugin.Config.DebuffMarks;
		if (this.LookupStale(watches))
			this.RebuildLookup(watches);

		if (this.watchByStatus.Count == 0)
			return;

		uint self = Plugin.Objects.LocalPlayer?.EntityId ?? 0;

		foreach (var obj in Plugin.Objects) {
			if (obj is not IBattleChara chara || !chara.IsValid())
				continue;

			bool any = false;
			foreach (var status in chara.StatusList) {
				if (!this.watchByStatus.TryGetValue(status.StatusId, out var entries))
					continue;

				foreach (int i in entries) {
					if (this.matched[i])
						continue;

					if (watches[i].MineOnly && status.SourceId != self)
						continue;

					this.matched[i] = true;
					any = true;
				}
			}

			if (!any)
				continue;

			for (int i = 0; i < this.matched.Length; i++) {
				if (!this.matched[i])
					continue;

				this.hits.Add((chara.GameObjectId, i, chara.ObjectIndex));
				this.matched[i] = false;
			}
		}
	}

	private readonly Dictionary<uint, List<int>> watchByStatus = new();
	private readonly List<(string Status, bool Enabled)> lookupKey = new();
	private bool[] matched = Array.Empty<bool>();

	private bool lookupPending;

	private long nameEditedAt;

	private bool NameEditing => Environment.TickCount64 - this.nameEditedAt < 250;

	private bool LookupStale(List<DebuffMark> watches) {
		if (this.lookupPending && !this.NameEditing)
			return true;
		if (this.lookupKey.Count != watches.Count)
			return true;

		for (int i = 0; i < watches.Count; i++) {
			var (status, enabled) = this.lookupKey[i];
			if (enabled != watches[i].Enabled || !string.Equals(status, watches[i].Status, StringComparison.Ordinal))
				return true;
		}
		return false;
	}

	private void RebuildLookup(List<DebuffMark> watches) {
		this.watchByStatus.Clear();
		this.lookupKey.Clear();
		this.lookupPending = false;
		if (this.matched.Length != watches.Count)
			this.matched = new bool[watches.Count];

		bool editing = this.NameEditing;
		for (int i = 0; i < watches.Count; i++) {
			var watch = watches[i];
			this.lookupKey.Add((watch.Status, watch.Enabled));
			if (!watch.Enabled)
				continue;

			uint[]? ids = editing ? this.PeekIds(watch.Status) : this.IdsFor(watch.Status);
			if (ids is null) {
				this.lookupPending = true;
				continue;
			}

			foreach (uint id in ids) {
				if (!this.watchByStatus.TryGetValue(id, out var entries))
					this.watchByStatus[id] = entries = new List<int>(1);
				if (entries.Count == 0 || entries[^1] != i)
					entries.Add(i);
			}
		}
	}

	private void Draw() {

		if (Plugin.PluginInterface.UiBuilder.CutsceneActive)
			return;

		bool preview = Plugin.Config.DebuffMarksPreview;
		if (!Plugin.Config.DebuffMarksEnabled || (this.hits.Count == 0 && !preview))
			return;

		var draw = ImGui.GetBackgroundDrawList();
		float scale = ImGui.GetIO().DisplaySize.Y / 1440f * Plugin.Config.DebuffMarksScale;
		float iconPx = this.font.Prepare(30f * scale);
		using var locked = this.font.TryLock();
		ImFontPtr? face = locked is not null ? locked.ImFont : null;

		float dt = (float)(DateTime.UtcNow - this.lastFrame).TotalSeconds;
		this.lastFrame = DateTime.UtcNow;
		this.seenThisFrame.Clear();

		foreach (var (id, entry, slot) in this.hits) {
			if (entry >= Plugin.Config.DebuffMarks.Count)
				continue;

			var obj = slot < Plugin.Objects.Length ? Plugin.Objects[slot] : null;
			if (obj is null || obj.GameObjectId != id)
				obj = Plugin.Objects.SearchById(id);
			if (obj is null || !obj.IsValid())
				continue;

			var watch = Plugin.Config.DebuffMarks[entry];
			this.seenThisFrame.Add(id);

			var head = obj.Position with { Y = obj.Position.Y + Plugin.Config.DebuffMarksHeight };

			if (!Plugin.GameGui.WorldToScreen(head, out Vector2 screen))
				continue;

			screen.Y -= Plugin.Config.DebuffMarksLift * scale;
			screen = this.Smooth(id, screen, dt);

			MarkShapes.Draw(draw, watch.Shape, watch.Glyph, face, iconPx, screen,
				ImGui.ColorConvertFloat4ToU32(watch.Colour), scale);
		}

		if (preview && Plugin.Objects.LocalPlayer is { } me) {
			var watch = Plugin.Config.DebuffMarks.Count > 0 ? Plugin.Config.DebuffMarks[0] : DefaultPreview;
			var head = me.Position with { Y = me.Position.Y + Plugin.Config.DebuffMarksHeight };
			if (Plugin.GameGui.WorldToScreen(head, out Vector2 self)) {
				self.Y -= Plugin.Config.DebuffMarksLift * scale;
				MarkShapes.Draw(draw, watch.Shape, watch.Glyph, face, iconPx, self,
					ImGui.ColorConvertFloat4ToU32(watch.Colour), scale);
			}
		}

		if (this.smoothed.Count > this.seenThisFrame.Count) {
			this.staleScratch.Clear();
			foreach (ulong id in this.smoothed.Keys) {
				if (!this.seenThisFrame.Contains(id))
					this.staleScratch.Add(id);
			}
			foreach (ulong stale in this.staleScratch)
				this.smoothed.Remove(stale);
		}
	}

	private Vector2 Smooth(ulong id, Vector2 target, float dt) {
		if (!this.smoothed.TryGetValue(id, out var previous)) {
			this.smoothed[id] = target;
			return target;
		}

		float motion = Math.Clamp(Vector2.Distance(previous, target) / 6f, 0f, 1f);
		float tau = 0.09f + ((0.004f - 0.09f) * motion);
		float alpha = 1f - MathF.Exp(-dt / MathF.Max(tau, 0.0001f));
		var next = previous + ((target - previous) * alpha);
		this.smoothed[id] = next;
		return next;
	}

	public void DrawTab() {
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;

		bool preview = Plugin.Config.DebuffMarksPreview;
		if (Chrome.ToggleRow("##debuffsPreview", "Show one on me (for positioning)", ref preview)) {
			Plugin.Config.DebuffMarksPreview = preview;
			Plugin.Config.Save();
		}

		ImGui.Spacing();

		float gap = 12f * s;
		float colW = MathF.Max(110f * s, (avail - gap * 2f) / 3f);

		ImGui.BeginGroup();
		ImGui.TextDisabled("Size");
		ImGui.SetNextItemWidth(colW);
		float scale = Plugin.Config.DebuffMarksScale;
		if (ImGui.SliderFloat("##debuffsScale", ref scale, 0.4f, 2.5f, "%.2fx"))
			Plugin.Config.DebuffMarksScale = scale;
		if (ImGui.IsItemDeactivatedAfterEdit())
			Plugin.Config.Save();
		ImGui.EndGroup();

		ImGui.SameLine(0f, gap);
		ImGui.BeginGroup();
		ImGui.TextDisabled("Anchor height");
		ImGui.SetNextItemWidth(colW);
		float height = Plugin.Config.DebuffMarksHeight;
		if (ImGui.SliderFloat("##debuffsHeight", ref height, 0f, 4f, "%.2f y"))
			Plugin.Config.DebuffMarksHeight = height;
		if (ImGui.IsItemDeactivatedAfterEdit())
			Plugin.Config.Save();
		ImGui.EndGroup();

		ImGui.SameLine(0f, gap);
		ImGui.BeginGroup();
		ImGui.TextDisabled("Clearance");
		ImGui.SetNextItemWidth(colW);
		float lift = Plugin.Config.DebuffMarksLift;
		if (ImGui.SliderFloat("##debuffsLift", ref lift, 0f, 120f, "%.0f px"))
			Plugin.Config.DebuffMarksLift = lift;
		if (ImGui.IsItemDeactivatedAfterEdit())
			Plugin.Config.Save();
		ImGui.EndGroup();

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		ImGui.TextDisabled("Type the status name as the game spells it, then pick a shape and colour.");
		ImGui.Spacing();

		float pillBox = ImGui.GetFrameHeight();

		for (int i = 0; i < Plugin.Config.DebuffMarks.Count; i++) {
			var entry = Plugin.Config.DebuffMarks[i];

			bool live = entry.Enabled;
			if (ImGui.Checkbox($"##debuffOn{i}", ref live)) {
				entry.Enabled = live;
				Plugin.Config.Save();
			}

			ImGui.SameLine();
			ImGui.SetNextItemWidth(150f * s);
			string name = entry.Status;
			if (ImGui.InputText($"##debuffName{i}", ref name, 48)) {
				entry.Status = name;
				Plugin.Config.Save();
			}

			bool typing = ImGui.IsItemActive();
			if (typing)
				this.nameEditedAt = Environment.TickCount64;

			ImGui.SameLine();
			uint[]? ids = typing ? this.PeekIds(entry.Status) : this.IdsFor(entry.Status);
			if (entry.Status.Length == 0)
				ImGui.TextDisabled("(empty)");
			else if (ids is null)
				ImGui.TextDisabled("...");
			else if (ids.Length == 0)
				ImGui.TextColored(Neon.Red, "no such status");
			else
				ImGui.TextDisabled(ids.Length == 1 ? $"#{ids[0]}" : $"{ids.Length} ids");

			ImGui.SameLine();
			var shape = entry.Shape;
			int glyph = entry.Glyph;
			if (MarkShapes.GlyphPicker($"debuff{i}", ref shape, ref glyph, 110f)) {
				entry.Shape = shape;
				entry.Glyph = glyph;
				Plugin.Config.Save();
			}

			ImGui.SameLine();
			var colour = entry.Colour;
			if (ImGui.ColorEdit4($"##debuffCol{i}", ref colour, ImGuiColorEditFlags.NoInputs)) {
				entry.Colour = colour;
				Plugin.Config.SaveWhenIdle();
			}

			ImGui.SameLine();
			bool mine = entry.MineOnly;
			if (ImGui.Checkbox($"mine##debuffMine{i}", ref mine)) {
				entry.MineOnly = mine;
				Plugin.Config.Save();
			}

			if (ImGui.IsItemHovered())
				ImGui.SetTooltip("Only count the status when you applied it. Most combat statuses are\nattributed to their caster, so leaving this off can mark the wrong target.");

			ImGui.SameLine();
			if (Chrome.IconPill($"##debuffDel{i}", FontAwesomeIcon.Times, pillBox, Neon.Red, subtle: true)) {
				Plugin.Config.DebuffMarks.RemoveAt(i);
				Plugin.Config.Save();
				break;
			}
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip("Remove");
		}

		ImGui.Spacing();
		if (Chrome.NeonButton("+ Watch Status##debuffs", Neon.Accent)) {
			Plugin.Config.DebuffMarks.Add(new DebuffMark());
			Plugin.Config.Save();
		}
	}

	public void DrawDiagnostics() {
		DiagLog.Line($"marked right now: {this.hits.Count}");

		foreach (var (id, entry, _) in this.hits) {
			var watched = entry >= 0 && entry < Plugin.Config.DebuffMarks.Count
				? Plugin.Config.DebuffMarks[entry].Status
				: "?";
			DiagLog.Line($"  {id:X}  {watched}");
		}
	}

	private uint[]? PeekIds(string name) {
		string wanted = name.Trim();
		if (wanted.Length == 0)
			return Array.Empty<uint>();

		if (this.statusIndex is null)
			return null;

		return this.statusIndex.TryGetValue(wanted, out uint[]? ids) ? ids : Array.Empty<uint>();
	}

	private uint[] IdsFor(string name) {
		string wanted = name.Trim();
		if (wanted.Length == 0)
			return Array.Empty<uint>();

		var index = this.EnsureStatusIndex();
		return index.TryGetValue(wanted, out uint[]? ids) ? ids : Array.Empty<uint>();
	}

	private Dictionary<string, uint[]> EnsureStatusIndex() {
		if (this.statusIndex is not null)
			return this.statusIndex;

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

		Plugin.Diag($"DebuffMarks: indexed {built.Count} unique status names.");
		return this.statusIndex = built;
	}

	public void Dispose() {
		Plugin.PluginInterface.UiBuilder.Draw -= this.Draw;
		this.font.Dispose();
	}
}
