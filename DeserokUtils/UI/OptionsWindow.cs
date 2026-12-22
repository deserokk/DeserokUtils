using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;

using DeserokUtils.Input;

namespace DeserokUtils.UI;

internal readonly record struct DomainEntry(
	string Name, FontAwesomeIcon Icon, bool ShowsEverything = false);

internal sealed class OptionsWindow : Window {
	private readonly IReadOnlyList<DomainEntry> domains;
	private readonly IReadOnlyList<DomainEntry> pinned;
	private readonly IReadOnlyList<TabEntry> tweaks;
	private readonly Action<IReadOnlySet<string>> drawKeybinds;

	private readonly Chrome.WindowScaler scaler = new(
		new Vector2(680f, 440f),
		new Vector2(920f, 660f),
		new Vector2(1500f, 1200f));

	private readonly HashSet<string> expanded = new();
	private readonly string[] domainNavIds;
	private readonly string[] pinnedNavIds;
	private readonly string versionLabel;

	private static readonly string[] SwatchIds = CreateSwatchIds();

	private int selected;
	private bool onSettings;
	private string search = string.Empty;
	private bool collapsed;
	private float? pendingScale;

	private DomainEntry Current
		=> this.selected < this.domains.Count
			? this.domains[this.selected]
			: this.pinned[this.selected - this.domains.Count];

	private const string SettingsName = "Settings";

	private static string[] CreateSwatchIds() {
		var ids = new string[Neon.Presets.Length];
		for (var i = 0; i < ids.Length; i++)
			ids[i] = $"##dsu_sw_{i}";
		return ids;
	}

	public OptionsWindow(
		IReadOnlyList<DomainEntry> domains, IReadOnlyList<DomainEntry> pinned,
		IReadOnlyList<TabEntry> tweaks, Fonts fonts,
		Action<IReadOnlySet<string>> drawKeybinds)
		: base("DeserokUtils##dsu_options") {
		this.domains = domains;
		this.pinned = pinned;
		this.tweaks = tweaks;
		this.drawKeybinds = drawKeybinds;

		this.RespectCloseHotkey = true;
		this.Flags = ImGuiWindowFlags.NoTitleBar
			| ImGuiWindowFlags.NoCollapse
			| ImGuiWindowFlags.NoBackground
			| ImGuiWindowFlags.NoScrollbar
			| ImGuiWindowFlags.NoScrollWithMouse;

		this.domainNavIds = new string[domains.Count];
		for (var i = 0; i < domains.Count; i++)
			this.domainNavIds[i] = $"##nav_d{i}";

		this.pinnedNavIds = new string[pinned.Count];
		for (var i = 0; i < pinned.Count; i++)
			this.pinnedNavIds[i] = $"##nav_p{i}";

		this.versionLabel = $"v{Plugin.PluginInterface.Manifest.AssemblyVersion.ToString(3)}";
	}

	public override void PreDraw() {
		Neon.Push();
		this.scaler.PreDraw(this.collapsed);
	}

	public override void PostDraw() {
		Neon.Pop();
		Plugin.Config.FlushPending(!ImGui.IsAnyItemActive());
	}

	public override void Draw() {
		using var surface = Chrome.PushSurface();
		var pos = ImGui.GetWindowPos();
		var size = ImGui.GetWindowSize();
		this.scaler.Record(size, this.collapsed);
		Chrome.PaintShell(pos, size);

		if (this.collapsed) {
			var min = true;
			if (Chrome.WindowHeader("DESEROKUTILS", null, ref min, out _, out _))
				this.IsOpen = false;
			this.collapsed = min;
			return;
		}

		var draw = ImGui.GetWindowDrawList();
		var railW = Chrome.RailWidth;
		var stroke = MathF.Max(1f, Chrome.Scale);

		draw.AddRectFilled(
			pos + new Vector2(stroke, stroke),
			new Vector2(pos.X + railW, pos.Y + size.Y - stroke),
			Neon.U(Neon.Panel),
			MathF.Max(0f, Chrome.WindowRounding - stroke),
			ImDrawFlags.RoundCornersLeft);
		draw.AddRectFilled(
			new Vector2(pos.X + railW, pos.Y + stroke),
			new Vector2(pos.X + railW + stroke, pos.Y + size.Y - stroke),
			Neon.U(Neon.Edge));

		this.DrawRail(pos, size, railW);
		this.DrawRightPane(pos, size, railW, stroke);
	}

	private void DrawRail(Vector2 pos, Vector2 size, float railW) {
		var s = Chrome.Scale;
		var pad = Chrome.Pad;
		var railPadX = pad * 0.75f;
		var railRowW = railW - (railPadX * 2f);
		var rowH = 36f * Chrome.TextScale;
		var rowGap = 4f * s;

		ImGui.SetCursorPos(Vector2.Zero);
		var railOpen = ImGui.BeginChild(
			"##dsu_rail",
			new Vector2(railW, size.Y),
			false,
			ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);

		if (railOpen) {
			var y = pos.Y + pad;

			using (Chrome.PushTitleFont()) {
				Chrome.TrackedCaps(new Vector2(pos.X + pad, y), "DESEROKUTILS", Neon.Accent, tracking: 0.06f);
				y += ImGui.GetTextLineHeight() + (2f * s);
			}

			using (Chrome.PushLabelFont()) {
				Chrome.TrackedCaps(new Vector2(pos.X + pad, y), this.versionLabel, Neon.Dim, tracking: 0.12f);
				y += ImGui.GetTextLineHeight() + (10f * s);
			}

			Chrome.Rule(new Vector2(pos.X + railPadX, y), railRowW);
			ImGui.SetCursorScreenPos(new Vector2(pos.X + railPadX, y + (10f * s)));

			for (var i = 0; i < this.domains.Count; i++) {
				var domain = this.domains[i];
				ImGui.SetCursorPosX(railPadX);
				if (Chrome.NavRow(this.domainNavIds[i], domain.Icon, domain.Name,
					    !this.onSettings && this.selected == i, railRowW)) {
					this.selected = i;
					this.onSettings = false;
					this.search = string.Empty;
				}
				ImGui.Dummy(new Vector2(0f, rowGap));
			}

			var settingsTop = size.Y - rowH - pad;
			var pinnedTop = settingsTop - ((rowH + rowGap) * this.pinned.Count);
			var ruleY = pos.Y + MathF.Max(ImGui.GetCursorPosY() + (4f * s), pinnedTop - (10f * s));

			Chrome.Rule(new Vector2(pos.X + railPadX, ruleY), railRowW);

			for (var i = 0; i < this.pinned.Count; i++) {
				var index = this.domains.Count + i;
				var targetY = MathF.Max(ruleY - pos.Y + (8f * s) + ((rowH + rowGap) * i),
					pinnedTop + ((rowH + rowGap) * i));
				ImGui.SetCursorPos(new Vector2(railPadX, targetY));
				if (Chrome.NavRow(this.pinnedNavIds[i], this.pinned[i].Icon, this.pinned[i].Name,
					    !this.onSettings && this.selected == index, railRowW)) {
					this.selected = index;
					this.onSettings = false;
					this.search = string.Empty;
				}
			}

			var settingsY = MathF.Max(
				ruleY - pos.Y + (8f * s) + ((rowH + rowGap) * this.pinned.Count),
				settingsTop);
			ImGui.SetCursorPos(new Vector2(railPadX, settingsY));
			if (Chrome.NavRow("##nav_settings", FontAwesomeIcon.Cog, SettingsName, this.onSettings, railRowW)) {
				this.onSettings = true;
				this.search = string.Empty;
			}
		}

		ImGui.EndChild();
	}

	private void DrawRightPane(Vector2 pos, Vector2 size, float railW, float stroke) {
		var s = Chrome.Scale;
		var padR = Chrome.Pad;
		var rightLocalX = railW + stroke;
		var rightW = MathF.Max(100f, size.X - rightLocalX);
		var headerH = Chrome.HeaderHeight;
		var footerH = Chrome.FooterHeight;
		var rightPos = new Vector2(pos.X + rightLocalX, pos.Y);
		var draw = ImGui.GetWindowDrawList();

		var activeLabel = this.onSettings ? SettingsName : this.Current.Name;
		using (Chrome.PushTitleFont()) {
			var titleSize = ImGui.CalcTextSize(activeLabel);
			var titleY = pos.Y + ((headerH - titleSize.Y) * 0.5f);
			draw.AddText(new Vector2(rightPos.X + padR, titleY), Neon.U(Neon.Body), activeLabel);
		}

		var btnBox = Chrome.HeaderButtonBox;
		var closeLocalX = size.X - padR - btnBox;
		var minLocalX = closeLocalX - (4f * s) - btnBox;
		var btnLocalY = MathF.Round((headerH - btnBox) * 0.5f);

		ImGui.SetCursorPos(new Vector2(minLocalX, btnLocalY));
		if (Chrome.IconPill("##win_min", FontAwesomeIcon.ChevronUp, btnBox, Neon.Accent, subtle: true))
			this.collapsed = true;
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Minimize");

		ImGui.SetCursorPos(new Vector2(closeLocalX, btnLocalY));
		if (Chrome.IconPill("##win_close", FontAwesomeIcon.Times, btnBox, Neon.Accent, subtle: true))
			this.IsOpen = false;
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Close");

		Chrome.Rule(new Vector2(rightPos.X + padR, pos.Y + headerH), rightW - (padR * 2f));

		var contentTop = headerH + (padR * 0.75f);
		var contentH = MathF.Max(60f, size.Y - contentTop - footerH - (padR * 0.5f));
		ImGui.SetCursorPos(new Vector2(rightLocalX + padR, contentTop));

		var contentOpen = ImGui.BeginChild(
			"##dsu_content",
			new Vector2(MathF.Max(60f, rightW - (padR * 2f)), contentH),
			false);

		if (contentOpen) {
			if (this.onSettings) {
				this.DrawSettings();
			}
			else {
				this.DrawFeatureList();
			}
		}

		ImGui.EndChild();

		this.DrawFooter(rightPos, rightW, size.Y, footerH, padR);
	}

	private void DrawFooter(Vector2 rightPos, float rightW, float windowH, float footerH, float padR) {
		var footerY = rightPos.Y + windowH - footerH;
		Chrome.Rule(new Vector2(rightPos.X + padR, footerY), rightW - (padR * 2f));

		var shown = this.Visible().ToList();
		var switched = shown.Count(t => t.Get is not null);
		var on = shown.Count(t => t.Get?.Invoke() == true);
		var reference = !this.onSettings && this.selected >= this.domains.Count;

		var line = this.onSettings
			? "Theme, diagnostics and keybinds"
			: reference
				? $"Reference · {Plural(shown.Count, "topic")}"
				: switched == 0
					? Plural(shown.Count, "feature")
					: $"{Plural(shown.Count, "feature")} · {on} of {switched} enabled";

		using (Chrome.PushLabelFont()) {
			var y = footerY + ((footerH - ImGui.GetTextLineHeight()) * 0.5f);
			Chrome.TextAt(new Vector2(rightPos.X + padR, y), line, Neon.Dim);
		}
	}

	private static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? string.Empty : "s")}";

	private IEnumerable<TabEntry> Visible() {
		if (this.onSettings)
			return Array.Empty<TabEntry>();

		if (this.search.Length > 0) {
			var needle = this.search.Trim();
			return this.tweaks.Where(t =>
				t.Domains.Length > 0
				&& (t.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
					|| t.Summary.Contains(needle, StringComparison.OrdinalIgnoreCase)
					|| t.Domains.Any(d => d.Contains(needle, StringComparison.OrdinalIgnoreCase))));
		}

		if (this.Current.ShowsEverything) {
			var listed = this.domains
				.Where(d => !d.ShowsEverything)
				.Select(d => d.Name)
				.ToHashSet();

			return this.tweaks.Where(t => t.Domains.Any(listed.Contains));
		}

		var domain = this.Current.Name;
		return this.tweaks.Where(t => t.Domains.Contains(domain));
	}

	private void DrawFeatureList() {
		var s = Chrome.Scale;

		this.DrawSearch();
		ImGui.Dummy(new Vector2(0f, 8f * s));

		var shown = this.Visible().ToList();
		if (shown.Count == 0) {
			ImGui.Dummy(new Vector2(0f, 16f * s));
			ImGui.TextColored(
				Neon.Dim,
				this.search.Length > 0 ? $"No features match \"{this.search}\"." : "No features in this category.");
			return;
		}

		string? lastDomain = null;
		foreach (var entry in shown) {
			var head = entry.Domains.FirstOrDefault() ?? "Other";
			if (this.search.Length > 0 && head != lastDomain) {
				lastDomain = head;
				ImGui.Dummy(new Vector2(0f, 6f * s));
				Chrome.SectionLabel(head);
				ImGui.Dummy(new Vector2(0f, 4f * s));
			}

			this.DrawCard(entry, ImGui.GetContentRegionAvail().X);
		}

		ImGui.Dummy(new Vector2(0f, 4f * s));
	}

	private void DrawSearch() {
		var s = Chrome.Scale;
		var origin = ImGui.GetCursorScreenPos();

		ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(34f * s, 7f * s));
		ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);

		var text = this.search;
		if (ImGui.InputTextWithHint("##dsu_search", "Search features...", ref text, 64))
			this.search = text;

		ImGui.PopStyleVar();

		var height = ImGui.GetItemRectSize().Y;
		var glyph = Chrome.IconSize(FontAwesomeIcon.Search);
		Chrome.Icon(
			new Vector2(origin.X + (12f * s), origin.Y + ((height - glyph.Y) * 0.5f)),
			FontAwesomeIcon.Search, Neon.Dim);
	}

	private void DrawCard(TabEntry entry, float width) {
		var s = Chrome.Scale;
		var draw = ImGui.GetWindowDrawList();
		var headerHeight = 56f * Chrome.TextScale;
		var open = this.expanded.Contains(entry.Title);

		draw.ChannelsSplit(2);
		draw.ChannelsSetCurrent(1);

		var origin = ImGui.GetCursorScreenPos();
		var hasSwitch = entry.Get is not null && entry.Set is not null;

		var switchColumn = hasSwitch ? 56f * s : 0f;
		var switchLeft = origin.X + (14f * s);
		var switchY = origin.Y + ((headerHeight - (20f * s)) * 0.5f);

		var switchHovered = false;
		if (hasSwitch) {
			ImGui.SetCursorScreenPos(new Vector2(switchLeft, switchY));

			var value = entry.Get!();
			if (Chrome.Toggle($"##sw_{entry.Title}", ref value))
				entry.Set!(value);

			switchHovered = ImGui.IsItemHovered();
		}
		else {
			draw.AddCircleFilled(
				new Vector2(switchLeft + (18f * s), origin.Y + (headerHeight * 0.5f)),
				3.5f * s, Neon.U(Neon.Muted));
		}

		ImGui.SetCursorScreenPos(new Vector2(origin.X + switchColumn, origin.Y));
		ImGui.InvisibleButton($"##card_{entry.Title}", new Vector2(width - switchColumn, headerHeight));

		var hovered = ImGui.IsItemHovered() || switchHovered;
		var expandable = entry.Draw is not null || entry.Bind is not null;

		if (expandable && ImGui.IsItemClicked()) {
			if (!this.expanded.Remove(entry.Title))
				this.expanded.Add(entry.Title);

			open = !open;
		}

		var textX = origin.X + (64f * s);
		var textRight = origin.X + width - (34f * s);

		using (Chrome.PushTitleFont()) {
			var titleY = origin.Y + (10f * s);
			Chrome.TextAt(new Vector2(textX, titleY), entry.Title, Neon.Body);

			if (entry.Bind?.Invoke() is { } bind) {
				var titleWidth = ImGui.CalcTextSize(entry.Title).X;
				Chrome.Badge(
					new Vector2(
						textX + titleWidth + (10f * s),
						titleY + (ImGui.GetTextLineHeight() * 0.5f)),
					bind.IsBound ? bind.ToString() : "Unbound",
					bind.IsBound ? Neon.Accent : Neon.Dim);
			}
		}

		if (entry.Summary.Length > 0) {
			Chrome.TextAt(
				new Vector2(textX, origin.Y + (32f * s)),
				Chrome.Fit(entry.Summary, MathF.Max(40f, textRight - textX)), Neon.Dim);
		}

		if (expandable) {
			var chevron = open ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown;
			var chevronSize = Chrome.IconSize(chevron);
			Chrome.Icon(
				new Vector2(
					origin.X + width - (16f * s) - chevronSize.X,
					origin.Y + ((headerHeight - chevronSize.Y) * 0.5f)),
				chevron, open ? Neon.Accent : hovered ? Neon.Body : Neon.Dim);
		}

		var bottom = origin.Y + headerHeight;

		if (open && expandable) {
			Chrome.Rule(new Vector2(origin.X + (14f * s), bottom), width - (28f * s));

			ImGui.SetCursorScreenPos(new Vector2(origin.X, bottom + (12f * s)));
			ImGui.Indent(14f * s);
			ImGui.PushID(entry.Title);
			ImGui.PushItemWidth(-(14f * s));

			if (entry.Bind?.Invoke() is { } editable && entry.BindName is not null) {
				if (KeybindPicker.Draw(entry.BindName, editable, entry.BindRepeats))
					Plugin.Config.Save();

				ImGui.Dummy(new Vector2(0f, 6f * s));
			}

			entry.Draw?.Invoke();
			ImGui.PopItemWidth();

			ImGui.PopID();
			ImGui.Unindent(14f * s);

			bottom = ImGui.GetCursorScreenPos().Y + (12f * s);
		}

		draw.ChannelsSetCurrent(0);
		var box = new Vector2(origin.X + width, bottom);
		var rounding = 10f * s;
		draw.AddRectFilled(origin, box, Neon.U(Neon.Panel), rounding);

		var border = open
			? Neon.Accent with { W = 0.55f }
			: hovered ? Neon.EdgeStrong : Neon.Edge;
		draw.AddRect(origin, box, Neon.U(border), rounding, ImDrawFlags.None, MathF.Max(1f, s));

		draw.ChannelsMerge();

		ImGui.SetCursorScreenPos(new Vector2(origin.X, bottom + (8f * s)));
	}

	private void DrawSettings() {
		var s = Chrome.Scale;
		var cfg = Plugin.Config;

		Chrome.BeginCard();
		Chrome.SectionLabel("Theme & Scale");
		ImGui.Spacing();

		Chrome.SectionLabel("Accent Colour");
		var swatchSize = 26f * s;
		var swatchGap = 8f * s;
		for (var i = 0; i < Neon.Presets.Length; i++) {
			var (name, rgb) = Neon.Presets[i];
			if (i > 0) ImGui.SameLine(0f, swatchGap);
			if (Chrome.ColorSwatch(SwatchIds[i], rgb, cfg.UiAccentRgb == rgb, swatchSize)) {
				cfg.UiAccentRgb = rgb;
				cfg.Save();
			}
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip(name);
		}

		ImGui.Spacing();
		var cur = cfg.UiAccentRgb;
		var custom = new Vector3(
			((cur >> 16) & 0xFF) / 255f,
			((cur >> 8) & 0xFF) / 255f,
			(cur & 0xFF) / 255f);
		ImGui.SetNextItemWidth(MathF.Min(200f * s, Chrome.CardInnerWidth));
		if (ImGui.ColorEdit3("Custom Accent##dsu_custom_accent", ref custom, ImGuiColorEditFlags.NoInputs)) {
			cfg.UiAccentRgb = Neon.ToRgb(new Vector4(custom, 1f));
			cfg.SaveWhenIdle();
		}

		ImGui.Spacing();
		ImGui.TextUnformatted("UI Scale");
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Scales DeserokUtils windows, buttons, and text. Applied on release.");

		var scale = this.pendingScale ?? Math.Clamp(cfg.UiScale, 0.70f, 2.00f);
		ImGui.SetNextItemWidth(MathF.Min(240f * s, Chrome.CardInnerWidth));
		if (ImGui.SliderFloat("##dsu_ui_scale", ref scale, 0.70f, 2.00f, "%.2f x"))
			this.pendingScale = scale;

		if (ImGui.IsItemDeactivatedAfterEdit()) {
			cfg.UiScale = Math.Clamp(this.pendingScale ?? scale, 0.70f, 2.00f);
			cfg.Save();
			this.pendingScale = null;
		}
		else if (this.pendingScale.HasValue && !ImGui.IsItemActive()) {
			this.pendingScale = null;
		}

		if (MathF.Abs(cfg.UiScale - 1f) > 0.01f) {
			ImGui.SameLine(0f, 8f * s);
			if (Chrome.NeonButton("Reset##dsu_scale_reset", Neon.Dim)) {
				cfg.UiScale = 1f;
				cfg.Save();
				this.pendingScale = null;
			}
		}
		Chrome.EndCard();

		Chrome.BeginCard();
		Chrome.SectionLabel("Diagnostics");
		ImGui.Spacing();

		var verbose = Plugin.Verbose;
		if (Chrome.ToggleRow("##dsu_verbose", "Log diagnostics to Debug channel (/dsu debug)", ref verbose))
			Plugin.Verbose = verbose;

		if (verbose) {
			var withTools = this.tweaks.Where(t => t.Diagnostics is not null).ToList();
			ImGui.Spacing();
			DiagLog.Begin();

			foreach (var tool in withTools) {
				if (ImGui.CollapsingHeader(tool.Title)) {
					DiagLog.Section(tool.Title);
					ImGui.Indent(12f * s);
					tool.Diagnostics!();
					ImGui.Unindent(12f * s);
					ImGui.Dummy(new Vector2(0f, 4f * s));
				}
			}

			if (withTools.Count == 0)
				ImGui.TextDisabled("No diagnostic panels available.");

			if (!DiagLog.Empty) {
				ImGui.Spacing();
				if (Chrome.NeonButton("Copy open sections##diagcopy", Neon.Accent))
					ImGui.SetClipboardText(DiagLog.Text);
			}
		}
		Chrome.EndCard();

		Chrome.BeginCard();
		Chrome.SectionLabel("Keybinds");
		ImGui.Spacing();

		var owned = this.tweaks
			.Where(t => t.BindName is not null)
			.Select(t => t.BindName!)
			.ToHashSet();

		this.drawKeybinds(owned);
		Chrome.EndCard();
	}
}
