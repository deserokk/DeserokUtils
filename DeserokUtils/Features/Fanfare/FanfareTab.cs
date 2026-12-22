using System;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;

using DeserokUtils.Features.Fanfare.Notify;
using DeserokUtils.UI;

namespace DeserokUtils.Features.Fanfare;

internal sealed class FanfareTab {
	private readonly Action<string?> preview;
	private readonly Action<bool> setHold;
	private readonly Rarity rarity;
	private readonly SoundPlayer sound;
	private readonly SoundLibrary library;
	private readonly FileDialogManager fileDialogs;

	private bool holding;

	internal FanfareTab(
		Action<string?> preview,
		Action<bool> setHold,
		Rarity rarity,
		SoundPlayer sound,
		SoundLibrary library,
		FileDialogManager fileDialogs) {

		this.preview = preview;
		this.setHold = setHold;
		this.rarity = rarity;
		this.sound = sound;
		this.library = library;
		this.fileDialogs = fileDialogs;
	}

	internal long LastDrawn { get; private set; }

	public void DropHold() {
		if (!this.holding)
			return;
		this.holding = false;
		this.setHold(false);
	}

	public void Draw() {
		this.LastDrawn = Environment.TickCount64;

		var s = Chrome.Scale;
		var config = Plugin.Config.Fanfare;
		var preset = Preset.ForStyle(config.Style);
		var changed = false;

		var innerW = MathF.Max(200f, ImGui.GetContentRegionAvail().X - (14f * s));
		var gap = 12f * s;
		var halfW = (innerW - gap) * 0.5f;
		var col2Offset = halfW + gap;

		if (Chrome.NeonButton("Preview Random Achievement##fanfare_preview", Neon.Accent))
			this.preview(null);

		ImGui.SameLine(0f, 12f * s);
		var hold = this.holding;
		if (Chrome.ToggleRow("##fanfare_hold", "Hold on screen", ref hold)) {
			this.holding = hold;
			this.setHold(hold);
		}

		ImGui.Spacing();
		Chrome.SectionLabel("Placement");
		ImGui.Spacing();

		var rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Anchor");
		ImGui.SetNextItemWidth(halfW);
		var anchor = (int)config.Anchor;
		if (ImGui.Combo("##fanfare_anchor", ref anchor,
			"Top left\0Top centre\0Top right\0Bottom left\0Bottom centre\0Bottom right\0")) {
			config.Anchor = (NotifyAnchor)anchor;
			changed = true;
		}
		var rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		ImGui.TextColored(Neon.Dim, "Scale");
		ImGui.SetCursorPosX(rowStart.X + col2Offset);
		ImGui.SetNextItemWidth(halfW);
		var scale = config.Scale;
		if (ImGui.SliderFloat("##fanfare_scale", ref scale, 0.75f, 3f, "%.2fx")) {
			config.Scale = scale;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Offset X");
		ImGui.SetNextItemWidth(halfW);
		var offsetX = config.OffsetX;
		if (ImGui.SliderFloat("##fanfare_offx", ref offsetX, -800f, 800f, "%.0f px")) {
			config.OffsetX = offsetX;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		ImGui.TextColored(Neon.Dim, "Offset Y");
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Negative moves up. Around -150 clears bottom hotbars.");
		ImGui.SetCursorPosX(rowStart.X + col2Offset);
		ImGui.SetNextItemWidth(halfW);
		var offsetY = config.OffsetY;
		if (ImGui.SliderFloat("##fanfare_offy", ref offsetY, -800f, 800f, "%.0f px")) {
			config.OffsetY = offsetY;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Max Width");
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Maximum width for long achievement names.");
		ImGui.SetNextItemWidth(halfW);
		var maxWidth = config.MaxWidth;
		if (ImGui.SliderFloat("##fanfare_maxw", ref maxWidth, 300f, 1000f, "%.0f px")) {
			config.MaxWidth = maxWidth;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y + ImGui.GetTextLineHeightWithSpacing()));
		if (Chrome.NeonButton("Reset Position##fanfare_centre", Neon.Dim)) {
			config.OffsetX = 0f;
			config.OffsetY = 0f;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		ImGui.Spacing();
		Chrome.SectionLabel("Timing");
		ImGui.Spacing();

		rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Duration");
		ImGui.SetNextItemWidth(halfW);
		var display = config.DisplayTimeOverride > 0f ? config.DisplayTimeOverride : preset.DisplayTime;
		if (ImGui.SliderFloat("##fanfare_dur", ref display, 3f, 15f, "%.1f s")) {
			config.DisplayTimeOverride = display;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		ImGui.TextColored(Neon.Dim, "Animation Speed");
		ImGui.SetCursorPosX(rowStart.X + col2Offset);
		ImGui.SetNextItemWidth(halfW);
		var transition = config.TransitionOverride > 0f ? config.TransitionOverride : preset.Transition;
		if (ImGui.SliderFloat("##fanfare_anim", ref transition, 0.05f, 0.4f, "%.2f s")) {
			config.TransitionOverride = transition;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		ImGui.Spacing();
		Chrome.SectionLabel("Content");
		ImGui.Spacing();

		rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Unlock Message");
		ImGui.SetNextItemWidth(halfW);
		var message = config.UnlockMessage;
		if (ImGui.InputText("##fanfare_msg", ref message, 64)) {
			config.UnlockMessage = message;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		ImGui.TextColored(Neon.Dim, "Rare Message");
		ImGui.SetCursorPosX(rowStart.X + col2Offset);
		ImGui.SetNextItemWidth(halfW);
		var rareMessage = config.RareUnlockMessage;
		if (ImGui.InputText("##fanfare_raremsg", ref rareMessage, 64)) {
			config.RareUnlockMessage = rareMessage;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		ImGui.Spacing();
		rowStart = ImGui.GetCursorPos();
		var showDescription = config.ShowDescription;
		if (Chrome.ToggleRow("##fanfare_desc", "Show description", ref showDescription)) {
			config.ShowDescription = showDescription;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		var suppress = config.SuppressDefaultPopup;
		if (Chrome.ToggleRow("##fanfare_suppress", "Hide default popup", ref suppress)) {
			config.SuppressDefaultPopup = suppress;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		rowStart = ImGui.GetCursorPos();
		var showPoints = config.ShowPoints;
		if (Chrome.ToggleRow("##fanfare_pts", "Show point value", ref showPoints)) {
			config.ShowPoints = showPoints;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		var showReward = config.ShowReward;
		if (Chrome.ToggleRow("##fanfare_reward", "Announce reward", ref showReward,
			    "Adds a slide for any title, mount, or minion awarded by the achievement.")) {
			config.ShowReward = showReward;
			changed = true;
		}
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		ImGui.Spacing();
		Chrome.SectionLabel("Rarity");
		ImGui.Spacing();

		if (!this.rarity.Loaded) {
			ImGui.TextColored(Neon.Amber, "Rarity data is not loaded; every achievement counts as ordinary.");
		}
		else {
			rowStart = ImGui.GetCursorPos();
			ImGui.TextColored(Neon.Dim, "Rare Threshold");
			ImGui.SetNextItemWidth(halfW);
			var threshold = config.RareThreshold;
			if (ImGui.SliderFloat("##fanfare_rare", ref threshold, 0.1f, 20f, "%.1f%% owned")) {
				config.RareThreshold = threshold;
				changed = true;
			}
			var qualifying = this.rarity.CountAtOrBelow(config.RareThreshold);
			ImGui.TextDisabled($"{qualifying:N0} of {this.rarity.Total:N0} ({(float)qualifying / this.rarity.Total:P1}) count as rare");
			rowEndY = ImGui.GetCursorPosY();

			ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y + ImGui.GetTextLineHeightWithSpacing()));
			var showRarity = config.ShowRarity;
			if (Chrome.ToggleRow("##fanfare_showrarity", "Show tracked ownership %", ref showRarity,
				    "Percentage of characters tracked on ffxivcollect.com.")) {
				config.ShowRarity = showRarity;
				changed = true;
			}
			ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));
		}

		ImGui.Spacing();
		var stale = this.rarity.IsStale;
		var refreshing = this.rarity.Refreshing;
		var refreshLabel = refreshing
			? "Refreshing...##fanfare_refresh"
			: stale ? "Refresh Rarity Data##fanfare_refresh" : "Refresh##fanfare_refresh";
		if (Chrome.NeonButton(refreshLabel, stale ? Neon.Amber : Neon.Dim, primary: stale, disabled: refreshing))
			this.rarity.BeginRefresh();
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
			ImGui.SetTooltip("Fetches the latest achievement ownership data from ffxivcollect.com in the background.");

		ImGui.SameLine(0f, 10f * s);
		ImGui.AlignTextToFramePadding();
		if (this.rarity.RefreshStatus.Length > 0) {
			ImGui.TextColored(
				this.rarity.RefreshError ? Neon.Red : refreshing ? Neon.Dim : Neon.Green,
				this.rarity.RefreshStatus);
		}
		else if (stale) {
			var ageText = this.rarity.AgeDays is int days && this.rarity.GeneratedDate is DateTime gd
				? $"Snapshot is {days} days old ({gd:yyyy-MM-dd})"
				: "Snapshot date unknown";
			ImGui.TextColored(Neon.Amber, ageText);
		}
		else if (this.rarity.GeneratedDate is DateTime freshDate) {
			ImGui.TextDisabled($"Snapshot: {freshDate:yyyy-MM-dd} ({this.rarity.Total:N0} achievements)");
		}

		ImGui.Spacing();
		Chrome.SectionLabel("Sound");
		ImGui.Spacing();

		rowStart = ImGui.GetCursorPos();
		changed |= this.DrawSoundCell("Sound", "##sound", halfW,
			config.SoundFor(config.Style), p => config.SetSoundFor(config.Style, p, rare: false));
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y));
		changed |= this.DrawSoundCell("Rare Sound", "##raresound", halfW,
			config.RareSoundOverrideFor(config.Style),
			p => config.SetSoundFor(config.Style, p, rare: true),
			colX: rowStart.X + col2Offset);
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		if (!string.IsNullOrWhiteSpace(config.SoundFor(config.Style))
			&& string.IsNullOrWhiteSpace(config.RareSoundOverrideFor(config.Style)))
			ImGui.TextDisabled("Rare achievements use the ordinary sound when unset.");

		ImGui.Spacing();
		rowStart = ImGui.GetCursorPos();
		ImGui.TextColored(Neon.Dim, "Volume");
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Plays outside the game mixer (ignores FFXIV mute and plays while tabbed out).");
		ImGui.SetNextItemWidth(halfW);
		var volume = config.SoundVolume;
		if (ImGui.SliderFloat("##fanfare_vol", ref volume, 0f, 1f, "%.2f")) {
			config.SoundVolume = volume;
			changed = true;
		}
		rowEndY = ImGui.GetCursorPosY();

		ImGui.SetCursorPos(new Vector2(rowStart.X + col2Offset, rowStart.Y + ImGui.GetTextLineHeightWithSpacing()));
		if (Chrome.NeonButton("Open Sounds Folder##fanfare_sounds_dir", Neon.Accent)) {
			try {
				System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
					FileName = this.library.PersonalFolder,
					UseShellExecute = true,
				});
			} catch (Exception ex) {
				Plugin.Log.Error(ex, "could not open the sounds folder");
			}
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Drop audio files here and click Rescan to use them above.");

		ImGui.SameLine(0f, 8f * s);
		if (Chrome.NeonButton("Rescan##fanfare_rescan", Neon.Dim))
			this.library.Rescan();
		ImGui.SetCursorPosY(MathF.Max(rowEndY, ImGui.GetCursorPosY()));

		if (changed)
			config.Save();
	}

	private bool DrawSoundCell(
		string label, string id, float colW, string current, Action<string> assign, float? colX = null) {
		var changed = false;
		var s = Chrome.Scale;
		var btnBox = MathF.Round(ImGui.GetFrameHeight());
		var btnGap = 4f * s;
		var comboW = MathF.Max(80f * s, colW - (btnBox * 2f) - (btnGap * 2f));

		ImGui.TextColored(Neon.Dim, label);
		if (colX.HasValue)
			ImGui.SetCursorPosX(colX.Value);

		ImGui.SetNextItemWidth(comboW);
		if (ImGui.BeginCombo(id, this.library.DisplayName(current))) {
			if (ImGui.Selectable("None", string.IsNullOrWhiteSpace(current))) {
				assign(string.Empty);
				changed = true;
			}

			foreach (var entry in this.library.Entries) {
				var selected = string.Equals(entry.Path, current, StringComparison.OrdinalIgnoreCase);
				if (ImGui.Selectable(entry.Name, selected)) {
					assign(entry.Path);
					this.sound.ForgetFailures();
					changed = true;
				}

				ImGui.SameLine();
				if (ImGui.SmallButton($"Play##{id}{entry.Path}"))
					this.sound.Play(this.library.Resolve(entry.Path), Plugin.Config.Fanfare.SoundVolume);
			}

			if (!string.IsNullOrWhiteSpace(current) && !this.library.IsKnown(current)) {
				if (ImGui.Selectable(this.library.DisplayName(current), true))
					changed = true;
			}

			ImGui.EndCombo();
		}

		ImGui.SameLine(0f, btnGap);
		if (Chrome.IconPill($"##browse{id}", FontAwesomeIcon.FolderOpen, btnBox, Neon.Accent)) {
			this.fileDialogs.OpenFileDialog(
				$"Choose a {label.ToLowerInvariant()}",
				"Audio{.wav,.mp3,.aiff,.aif,.wma}",
				(ok, chosen) => {
					if (!ok || string.IsNullOrWhiteSpace(chosen))
						return;
					assign(chosen);
					this.sound.ForgetFailures();
					Plugin.Config.Fanfare.Save();
				});
		}
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip("Browse for audio file");

		ImGui.SameLine(0f, btnGap);
		var noSound = string.IsNullOrWhiteSpace(current);
		if (Chrome.IconPill($"##play{id}", FontAwesomeIcon.Play, btnBox, Neon.Accent, disabled: noSound))
			this.sound.Play(this.library.Resolve(current), Plugin.Config.Fanfare.SoundVolume);
		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
			ImGui.SetTooltip(noSound ? "No sound selected" : "Preview sound");

		return changed;
	}
}
