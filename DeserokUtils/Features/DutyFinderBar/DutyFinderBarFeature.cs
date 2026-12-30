using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Utility.Signatures;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Lumina.Excel.Sheets;

namespace DeserokUtils.Features.DutyFinderBar;

internal sealed unsafe class DutyFinderBarFeature: IDisposable {
	public string TabTitle => "Duty Finder Bar";

	public string Summary => "Adds one-click setting and language buttons along the top of Duty Finder.";

	private enum Setting {
		Ja = 0,
		En = 1,
		De = 2,
		Fr = 3,
		LootRule = 4,
		JoinPartyInProgress = 5,
		UnrestrictedParty = 6,
		LevelSync = 7,
		MinimumIl = 8,
		SilenceEcho = 9,
		ExplorerMode = 10,
		LimitedLevelingRoulette = 11,
	}

	private sealed record ToggleDef(Setting Setting, uint IconId, uint TooltipRow);

	private static readonly ToggleDef[] IconToggles = {
		new(Setting.JoinPartyInProgress, 60644, 2519),
		new(Setting.UnrestrictedParty, 60641, 10008),
		new(Setting.LevelSync, 60649, 12696),
		new(Setting.MinimumIl, 60642, 10010),
		new(Setting.SilenceEcho, 60647, 12691),
		new(Setting.ExplorerMode, 60648, 13038),
		new(Setting.LimitedLevelingRoulette, 60640, 13030),
	};

	private static readonly (Setting Setting, string ShortLabel, uint TooltipRow)[] LangToggles = {
		(Setting.Ja, "J", 10),
		(Setting.En, "E", 11),
		(Setting.De, "D", 12),
		(Setting.Fr, "F", 13),
	};

	private static readonly Vector4 HoverTint = new(1f, 1f, 1f, 0.14f);

	[Signature("E8 ?? ?? ?? ?? 49 8B 06 45 33 FF 49 8B CE 45 89 7E 20 FF 50 28 B0 01", Fallibility = Fallibility.Fallible)]
	private readonly delegate* unmanaged<byte*, nint, void> setContentsFinderSettings = null;

	private readonly Dictionary<uint, string> tooltipCache = new();
	private string lastAction = "nothing yet";

	public DutyFinderBarFeature() {
		Plugin.Interop.InitializeFromAttributes(this);
		if (this.setContentsFinderSettings is null)
			Plugin.Log.Warning("DutyFinderBar: SetContentsFinderSettings signature could not be resolved; bar disabled.");
	}

	public bool SignatureReady => this.setContentsFinderSettings is not null;

	public void Draw() {
		if (!Plugin.Config.DutyFinderBarEnabled || !this.SignatureReady) {
			this.RestoreVanillaIcons();
			return;
		}
		if (Plugin.GameGui.GameUiHidden)
			return;

		this.TryDrawForAddon("ContentsFinder", "##dsu_df_bar");
		this.TryDrawForAddon("RaidFinder", "##dsu_rf_bar");
	}

	private void RestoreVanillaIcons() {
		SetVanillaIconsVisible("ContentsFinder", true);
		SetVanillaIconsVisible("RaidFinder", true);
	}

	private static void SetVanillaIconsVisible(string addonName, bool visible) {
		var ptr = Plugin.GameGui.GetAddonByName(addonName, 1);
		if (ptr.Address == nint.Zero)
			return;

		var unit = (AtkUnitBase*)ptr.Address;
		var iconContainer = unit->GetNodeById(6);
		if (iconContainer is not null)
			iconContainer->ToggleVisibility(visible);
	}

	private void TryDrawForAddon(string addonName, string windowId) {
		var ptr = Plugin.GameGui.GetAddonByName(addonName, 1);
		if (ptr.Address == nint.Zero || !ptr.IsVisible)
			return;

		var unit = (AtkUnitBase*)ptr.Address;
		if (unit->RootNode is null)
			return;

		float scale = unit->Scale;
		if (scale <= 0.1f)
			scale = 1f;

		var iconContainer = unit->GetNodeById(6);
		var lastLangNode = unit->GetNodeById(20);
		if (iconContainer is null || lastLangNode is null)
			return;

		iconContainer->ToggleVisibility(false);

		var vpPos = ImGui.GetMainViewport().Pos;
		float left = vpPos.X + iconContainer->ScreenX;
		float top = vpPos.Y + iconContainer->ScreenY;
		float right = vpPos.X + lastLangNode->ScreenX + (lastLangNode->Width * scale);
		float bottom = MathF.Max(
			top + (iconContainer->Height * scale),
			vpPos.Y + lastLangNode->ScreenY + (lastLangNode->Height * scale));
		float width = right - left;
		float height = bottom - top;
		if (width < 80f || height < 12f)
			return;

		ImGui.SetNextWindowPos(new Vector2(left, top), ImGuiCond.Always);
		ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);

		const ImGuiWindowFlags flags =
			ImGuiWindowFlags.NoDecoration
			| ImGuiWindowFlags.NoMove
			| ImGuiWindowFlags.NoBackground
			| ImGuiWindowFlags.NoSavedSettings
			| ImGuiWindowFlags.NoFocusOnAppearing
			| ImGuiWindowFlags.NoNav;

		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
		ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);

		try {
			if (!ImGui.Begin(windowId, flags)) {
				ImGui.End();
				return;
			}

			bool unrestricted = GetSettingValue(Setting.UnrestrictedParty) != 0;
			var dl = ImGui.GetWindowDrawList();

			for (int i = 0; i < IconToggles.Length; i++) {
				var slot = unit->GetNodeById(7u + (uint)i);
				if (slot is null)
					continue;

				var def = IconToggles[i];
				bool active = GetSettingValue(def.Setting) != 0;
				bool disabled = def.Setting == Setting.LevelSync && !unrestricted;

				var slotPos = new Vector2(vpPos.X + slot->ScreenX, vpPos.Y + slot->ScreenY);
				var slotSize = new Vector2(slot->Width * scale, slot->Height * scale);
				if (this.DrawIconSlot(dl, $"##df_i_{i}", slotPos, slotSize, def.IconId, active, disabled, this.GetTooltip(def.TooltipRow)))
					this.ToggleSetting(def.Setting);
			}

			var lootSlot = unit->GetNodeById(14u);
			if (lootSlot is not null) {
				byte lootRule = GetSettingValue(Setting.LootRule);
				uint lootIcon = lootRule == 2 ? 60646u : 60645u;
				uint lootTip = lootRule switch {
					1 => 10023u,
					2 => 10024u,
					_ => 10022u,
				};
				var slotPos = new Vector2(vpPos.X + lootSlot->ScreenX, vpPos.Y + lootSlot->ScreenY);
				var slotSize = new Vector2(lootSlot->Width * scale, lootSlot->Height * scale);
				if (this.DrawIconSlot(dl, "##df_loot", slotPos, slotSize, lootIcon, lootRule != 0, false, this.GetTooltip(lootTip)))
					this.ToggleSetting(Setting.LootRule);
			}

			for (int i = 0; i < LangToggles.Length; i++) {
				var langNode = unit->GetNodeById(17u + (uint)i);
				if (langNode is null)
					continue;

				var (setting, _, tipRow) = LangToggles[i];
				var slotPos = new Vector2(vpPos.X + langNode->ScreenX, vpPos.Y + langNode->ScreenY);
				var slotSize = new Vector2(langNode->Width * scale, langNode->Height * scale);
				if (this.DrawTransparentHitbox(dl, $"##df_l_{i}", slotPos, slotSize, this.GetTooltip(tipRow)))
					this.ToggleSetting(setting);
			}

			ImGui.End();
		}
		finally {
			ImGui.PopStyleVar(2);
		}
	}

	private bool DrawIconSlot(
		ImDrawListPtr dl, string id, Vector2 pos, Vector2 size, uint iconId, bool active, bool disabled, string tooltip) {
		ImGui.SetCursorScreenPos(pos);
		bool clicked = ImGui.InvisibleButton(id, size);
		bool hovered = ImGui.IsItemHovered();

		if (hovered) {
			ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
			dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(HoverTint), 3f);
			if (tooltip.Length > 0)
				ImGui.SetTooltip(tooltip);
		}

		var tex = Plugin.Textures.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrDefault();
		if (tex is not null) {
			Vector4 tint = disabled
				? new Vector4(0.48f, 0.48f, 0.48f, active ? 0.90f : 0.42f)
				: active
					? Vector4.One
					: new Vector4(1f, 1f, 1f, 0.48f);
			dl.AddImage(tex.Handle, pos, pos + size, Vector2.Zero, Vector2.One, ImGui.ColorConvertFloat4ToU32(tint));
		}

		return clicked;
	}

	private bool DrawTransparentHitbox(
		ImDrawListPtr dl, string id, Vector2 pos, Vector2 size, string tooltip) {
		ImGui.SetCursorScreenPos(pos);
		bool clicked = ImGui.InvisibleButton(id, size);
		if (ImGui.IsItemHovered()) {
			ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
			dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(HoverTint), 2f);
			if (tooltip.Length > 0)
				ImGui.SetTooltip(tooltip);
		}
		return clicked;
	}

	private string GetTooltip(uint addonRow) {
		if (this.tooltipCache.TryGetValue(addonRow, out string? cached))
			return cached;

		string text = Plugin.Data.GetExcelSheet<Addon>()?.GetRowOrDefault(addonRow)?.Text.ExtractText() ?? string.Empty;
		this.tooltipCache[addonRow] = text;
		return text;
	}

	private static byte GetSettingValue(Setting setting) {
		var cf = ContentsFinder.Instance();
		if (cf is null)
			return 0;

		return setting switch {
			Setting.Ja => (byte)Plugin.GameConfig.UiConfig.GetUInt("ContentsFinderUseLangTypeJA"),
			Setting.En => (byte)Plugin.GameConfig.UiConfig.GetUInt("ContentsFinderUseLangTypeEN"),
			Setting.De => (byte)Plugin.GameConfig.UiConfig.GetUInt("ContentsFinderUseLangTypeDE"),
			Setting.Fr => (byte)Plugin.GameConfig.UiConfig.GetUInt("ContentsFinderUseLangTypeFR"),
			Setting.LootRule => (byte)cf->LootRules,
			Setting.JoinPartyInProgress => (byte)Plugin.GameConfig.UiConfig.GetUInt("ContentsFinderSupplyEnable"),
			Setting.UnrestrictedParty => cf->IsUnrestrictedParty ? (byte)1 : (byte)0,
			Setting.LevelSync => cf->IsLevelSync ? (byte)1 : (byte)0,
			Setting.MinimumIl => cf->IsMinimalIL ? (byte)1 : (byte)0,
			Setting.SilenceEcho => cf->IsSilenceEcho ? (byte)1 : (byte)0,
			Setting.ExplorerMode => cf->IsExplorerMode ? (byte)1 : (byte)0,
			Setting.LimitedLevelingRoulette => cf->IsLimitedLevelingRoulette ? (byte)1 : (byte)0,
			_ => 0,
		};
	}

	private void ToggleSetting(Setting setting) {
		if (this.setContentsFinderSettings is null)
			return;

		if (Plugin.Condition[ConditionFlag.InDutyQueue]) {
			var msg = Plugin.Data.GetExcelSheet<Condition>()
				?.GetRowOrDefault((uint)ConditionFlag.InDutyQueue)?.LogMessage.ValueNullable?.Text.ExtractText();
			Plugin.Toasts.ShowError(string.IsNullOrEmpty(msg) ? "Cannot change Duty Finder settings while queued." : msg);
			return;
		}

		if (setting is Setting.Ja or Setting.En or Setting.De or Setting.Fr) {
			int enabledLangs = GetSettingValue(Setting.Ja) + GetSettingValue(Setting.En)
				+ GetSettingValue(Setting.De) + GetSettingValue(Setting.Fr);
			if (enabledLangs <= 1 && GetSettingValue(setting) == 1)
				return;
		}

		var ui = UIModule.Instance();
		if (ui is null)
			return;

		const int count = 12;
		byte* array = stackalloc byte[27];
		for (int i = 0; i < 27; i++)
			array[i] = 0;

		for (int i = 0; i < count; i++) {
			byte val = GetSettingValue((Setting)i);
			array[i] = val;
			array[i + count] = val;
		}
		array[26] = 1;

		byte nextVal = setting == Setting.LootRule
			? (byte)((array[(int)setting] + 1) % 3)
			: (byte)(array[(int)setting] == 0 ? 1 : 0);
		array[(int)setting] = nextVal;

		for (int i = 0; i < count * 2; i++) {
			byte max = (i % count == (int)Setting.LootRule) ? (byte)2 : (byte)1;
			if (array[i] > max)
				return;
		}
		if (array[(int)Setting.Ja] == 0 && array[(int)Setting.En] == 0
			&& array[(int)Setting.De] == 0 && array[(int)Setting.Fr] == 0)
			return;

		this.setContentsFinderSettings(array, (nint)ui);
		this.lastAction = $"toggled {setting} -> {nextVal}";
		Plugin.Diag($"DutyFinderBar: {this.lastAction}");
	}

	public void DrawTab() {
		var cfg = Plugin.Config;
		bool on = cfg.DutyFinderBarEnabled;
		if (Chrome.ToggleRow("##df_bar_on", "Show quick settings bar on Duty Finder", ref on,
			"Docks clickable icons for Unrestricted Party, Min IL, Silence Echo, Level Sync, Explorer Mode, Loot Rules, and Languages along the top of Duty Finder and Raid Finder.")) {
			cfg.DutyFinderBarEnabled = on;
			cfg.Save();
		}

		if (!this.SignatureReady) {
			ImGui.Spacing();
			ImGui.TextColored(Neon.Amber, "Game signature could not be resolved on this patch; bar is paused.");
		}
	}

	public void DrawDiagnostics() {
		DiagLog.Line($"signature ready: {this.SignatureReady}");
		DiagLog.Line($"unrestricted={GetSettingValue(Setting.UnrestrictedParty)}, minIL={GetSettingValue(Setting.MinimumIl)}, noEcho={GetSettingValue(Setting.SilenceEcho)}, sync={GetSettingValue(Setting.LevelSync)}, loot={GetSettingValue(Setting.LootRule)}");
		DiagLog.Line($"last action: {this.lastAction}");
	}

	public void Dispose() {
		this.RestoreVanillaIcons();
	}
}
