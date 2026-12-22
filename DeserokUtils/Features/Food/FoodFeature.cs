using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;

using DeserokUtils.Features.Fanfare.Notify;
using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DeserokUtils.Features.Food;

internal sealed class FoodFeature: IDisposable {
	public string TabTitle => "Food reminder";

	public string Summary => "Reminds you to eat while levelling, since any food is 3% experience.";

	private const uint WellFedStatus = 48;

	private const string BoopSound = "Sounds/food-boop.wav";

	private readonly SoundPlayer sound = new();
	private readonly SoundLibrary library;

	private bool wasInDuty;

	private bool dutyPending;

	private bool wasInCombat;

	private DateTime dutyEnteredAt = DateTime.MinValue;

	private static readonly TimeSpan DutySettle = TimeSpan.FromSeconds(4);
	private static readonly TimeSpan OverlayCheckInterval = TimeSpan.FromMilliseconds(500);

	private DateTime lastNag = DateTime.MinValue;

	private DateTime nextOverlayCheck = DateTime.MinValue;
	private bool overlayEligible;

	private static readonly Dictionary<uint, sbyte> ExpIndexCache = new();

	private string? cachedRawMessage;
	private string cachedMessage = "No food buff";

	private ISharedImmediateTexture? icon;

	public FoodFeature() {
		this.library = new SoundLibrary();
		Plugin.Framework.Update += this.OnFramework;
		Plugin.PluginInterface.UiBuilder.Draw += this.DrawOverlay;
	}

	public void Dispose() {
		Plugin.Framework.Update -= this.OnFramework;
		Plugin.PluginInterface.UiBuilder.Draw -= this.DrawOverlay;
		this.sound.Dispose();
	}

	private unsafe bool Relevant() {
		if (!Plugin.Config.FoodEnabled)
			return false;

		var me = Plugin.Objects.LocalPlayer;
		if (me is null)
			return false;

		if (!Plugin.Config.FoodAtMaxLevel) {
			var state = PlayerState.Instance();

			if (state is not null && state->MaxLevel > 0) {
				var level = TrueLevel(state);

				if (level == 0 || level >= state->MaxLevel)
					return false;
			}
		}

		var info = TerritoryInfo.Instance();
		if (info is not null && info->InSanctuary)
			return false;

		if (Plugin.ClientState.IsPvP)
			return false;

		if (SoloStoryZone(Plugin.ClientState.TerritoryType))
			return false;

		if (this.QuestInstance(out _))
			return false;

		if (Unsynced(out _))
			return false;

		return true;
	}

	private static unsafe bool Unsynced(out string why) {
		why = string.Empty;
		if (!Plugin.Condition[ConditionFlag.BoundByDuty])
			return false;

		var game = FFXIVClientStructs.FFXIV.Client.Game.GameMain.Instance();
		var ui = UIState.Instance();
		if (game is null || ui is null)
			return false;

		var queue = ui->ContentsFinder.QueueInfo;
		var duty = game->CurrentContentFinderConditionId;
		if (duty == 0 || queue.PoppedQueueEntry.Id != duty)
			return false;

		if (!queue.PoppedContentIsUnrestrictedParty || queue.PoppedContentIsLevelSync)
			return false;

		why = "unrestricted party, level sync off";
		return true;
	}

	private uint questCheckedFor = uint.MaxValue;
	private bool questAnswer;

	private unsafe bool QuestInstance(out string why) {
		why = string.Empty;
		if (!Plugin.Condition[ConditionFlag.BoundByDuty])
			return false;

		var game = FFXIVClientStructs.FFXIV.Client.Game.GameMain.Instance();
		if (game is null)
			return false;

		var duty = (uint)game->CurrentContentFinderConditionId;
		if (duty == 0)
			return false;

		if (duty != this.questCheckedFor) {
			this.questCheckedFor = duty;
			var row = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>()
			                     .GetRowOrDefault(duty);
			this.questAnswer = row is not null && row.Value.ContentType.RowId == 0;
		}

		if (this.questAnswer)
			why = "a quest's own instance";

		return this.questAnswer;
	}

	private uint soloCheckedFor = uint.MaxValue;
	private bool soloAnswer;

	private uint soloUse;

	private bool SoloStoryZone(uint territory) {
		if (territory != this.soloCheckedFor) {
			this.soloCheckedFor = territory;
			this.soloUse = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
			                          .GetRowOrDefault(territory)?.TerritoryIntendedUse.RowId ?? 0;
			this.soloAnswer = this.soloUse is 7 or 29;
		}

		return this.soloAnswer;
	}

	private static unsafe byte TrueLevel(PlayerState* state) {
		var me = Plugin.Objects.LocalPlayer;
		if (me is null)
			return 0;

		uint jobId = me.ClassJob.RowId;
		if (!ExpIndexCache.TryGetValue(jobId, out sbyte slot)) {
			var job = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>()
			                     ?.GetRowOrDefault(jobId);
			slot = job?.ExpArrayIndex ?? -1;
			ExpIndexCache[jobId] = slot;
		}

		if (slot < 0 || slot >= 32)
			return 0;

		return (byte)state->ClassJobLevels[slot];
	}

	private static bool IsFed() {
		var me = Plugin.Objects.LocalPlayer;
		if (me is null)
			return false;

		foreach (var status in me.StatusList) {
			if (status?.StatusId == WellFedStatus)
				return true;
		}

		return false;
	}

	private void OnFramework(Dalamud.Plugin.Services.IFramework framework) {
		if (!Plugin.Config.FoodEnabled)
			return;

		var inDuty = Plugin.Condition[ConditionFlag.BoundByDuty];
		var inCombat = Plugin.Condition[ConditionFlag.InCombat];

		try {

			if (inDuty && !this.wasInDuty) {
				this.dutyPending = true;
				this.dutyEnteredAt = DateTime.UtcNow;
			}

			if (!inDuty)
				this.dutyPending = false;

			if (this.dutyPending
				&& Plugin.Objects.LocalPlayer is not null
				&& DateTime.UtcNow - this.dutyEnteredAt > DutySettle) {

				this.dutyPending = false;

				if (Plugin.Config.FoodBoopOnDuty && !IsFed() && this.Relevant())
					this.Boop();
			}

			if (inCombat && !this.wasInCombat && !inDuty
				&& Plugin.Config.FoodBoopOverworld
				&& DateTime.UtcNow - this.lastNag > TimeSpan.FromMinutes(Plugin.Config.FoodNagMinutes)
				&& !IsFed() && this.Relevant()) {

				this.lastNag = DateTime.UtcNow;
				this.Boop();
			}

		}
		catch (Exception ex) {
			Plugin.Log.Error(ex, "Food: checking the buff failed.");
		}
		finally {
			this.wasInDuty = inDuty;
			this.wasInCombat = inCombat;
		}
	}

	private string Message() {
		string raw = Plugin.Config.FoodMessage;
		if (!ReferenceEquals(raw, this.cachedRawMessage)) {
			this.cachedRawMessage = raw;
			var trimmed = raw.Trim();
			this.cachedMessage = trimmed.Length > 0 ? trimmed : "No food buff";
		}
		return this.cachedMessage;
	}

	private void Boop() {
		var path = string.IsNullOrWhiteSpace(Plugin.Config.FoodSoundPath)
			? BoopSound
			: Plugin.Config.FoodSoundPath;

		this.sound.Play(this.library.Resolve(path), Plugin.Config.FoodVolume);
	}

	private void DrawOverlay() {
		if (!Plugin.Config.FoodEnabled || !Plugin.Config.FoodShowIcon)
			return;

		var preview = Plugin.Config.FoodIconPreview;

		if (!preview
			&& !Plugin.Condition[ConditionFlag.BoundByDuty]
			&& !Plugin.Config.FoodBoopOverworld)
			return;

		if (Plugin.PluginInterface.UiBuilder.CutsceneActive)
			return;

		if (!preview && Plugin.Condition[ConditionFlag.InCombat])
			return;

		if (!preview) {
			var now = DateTime.UtcNow;
			if (now >= this.nextOverlayCheck) {
				this.nextOverlayCheck = now + OverlayCheckInterval;
				this.overlayEligible = this.Relevant() && !IsFed();
			}
			if (!this.overlayEligible)
				return;
		}

		this.icon ??= LoadIcon();
		if (this.icon?.GetWrapOrDefault() is not { } texture)
			return;

		var viewport = ImGui.GetMainViewport();
		var height = 64f * Plugin.Config.FoodIconScale * ImGuiHelpers.GlobalScale;

		var ratio = texture.Height > 0 ? (float)texture.Width / texture.Height : 1f;
		var size = new Vector2(height * ratio, height);

		var at = viewport.Pos + new Vector2(
			(viewport.Size.X - size.X) / 2f,
			(viewport.Size.Y / 2f) - (height * 1.8f));

		var draw = ImGui.GetBackgroundDrawList();
		draw.AddImage(
			texture.Handle, at, at + size,
			Vector2.Zero, Vector2.One,
			ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Plugin.Config.FoodIconAlpha)));

		var label = this.Message();
		if (label.Length == 0)
			return;

		var font = ImGui.GetFontSize() * Plugin.Config.FoodIconScale;
		var width = ImGui.CalcTextSize(label).X * Plugin.Config.FoodIconScale;
		var textAt = new Vector2(at.X + ((size.X - width) / 2f), at.Y + size.Y + (4f * ImGuiHelpers.GlobalScale));
		var alpha = Plugin.Config.FoodIconAlpha;

		draw.AddText(ImGui.GetFont(), font, textAt + new Vector2(1f, 1f),
			ImGui.GetColorU32(new Vector4(0f, 0f, 0f, alpha)), label);
		draw.AddText(ImGui.GetFont(), font, textAt,
			ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)), label);
	}

	private static ISharedImmediateTexture? LoadIcon() {
		try {
			var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Status>();
			if (sheet?.GetRowOrDefault(WellFedStatus) is not { } row || row.Icon == 0)
				return null;

			return Plugin.Textures.GetFromGameIcon(new GameIconLookup(row.Icon));
		}
		catch (Exception ex) {
			Plugin.Log.Error(ex, "Food: could not load the Well Fed icon.");
			return null;
		}
	}

	public unsafe void DrawDiagnostics() {
		var me = Plugin.Objects.LocalPlayer;
		var state = PlayerState.Instance();
		var info = TerritoryInfo.Instance();

		void Row(string label, bool ok, string detail) {
			ImGui.TextUnformatted(ok ? "PASS" : "no  ");
			ImGui.SameLine();
			ImGui.TextDisabled($"{label}  {detail}");

			UI.DiagLog.Row(label, ok, detail);
		}

		Row("feature on", Plugin.Config.FoodEnabled, string.Empty);
		Row("player", me is not null, me?.Name.TextValue ?? "(none)");

		var cap = state is null ? (byte)0 : state->MaxLevel;
		var real = state is null ? (byte)0 : TrueLevel(state);

		var synced = me is not null && real > 0 && me.Level != real
			? $", synced to {me.Level}"
			: string.Empty;

		Row("below cap", Plugin.Config.FoodAtMaxLevel || (cap > 0 && real > 0 && real < cap),
			$"level {(real > 0 ? real.ToString() : "?")} of {cap}{synced}"
			+ (Plugin.Config.FoodAtMaxLevel ? ", ignored" : string.Empty));

		var sanctuary = info is not null && info->InSanctuary;
		Row("not in a town", !sanctuary, sanctuary ? "in a sanctuary" : string.Empty);

		var pvp = Plugin.ClientState.IsPvP;
		Row("not PvP", !pvp, pvp ? "food is disabled in PvP" : string.Empty);

		var solo = this.SoloStoryZone(Plugin.ClientState.TerritoryType);
		Row("not a solo story fight", !solo,
			solo ? "solo quest battle" : $"zone {Plugin.ClientState.TerritoryType}, use {this.soloUse}");

		var quest = this.QuestInstance(out var questWhy);
		Row("not a quest instance", !quest, questWhy);

		bool fed = IsFed();
		Row("unfed", !fed, fed ? "Well Fed is up" : string.Empty);

		var inDuty = Plugin.Condition[ConditionFlag.BoundByDuty];
		Row("in scope", inDuty || Plugin.Config.FoodBoopOverworld,
			inDuty ? "in a duty" : "open world, and the open-world option is "
				+ (Plugin.Config.FoodBoopOverworld ? "on" : "OFF"));

		Row("icon on", Plugin.Config.FoodShowIcon, Plugin.Config.FoodIconPreview ? "preview forcing it" : string.Empty);
		Row("not in combat", !Plugin.Condition[ConditionFlag.InCombat], string.Empty);

		var unsynced = Unsynced(out var why);
		Row("not an unsynced run", !unsynced, why);
	}

	public void DrawTab() {
		var changed = false;
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;
		float gap = 12f * s;
		float half = MathF.Max(140f * s, (avail - gap) * 0.5f);

		ImGui.TextDisabled("Reminder text");
		var message = Plugin.Config.FoodMessage;
		ImGui.SetNextItemWidth(avail);
		if (ImGui.InputTextWithHint("##food_msg", "No food buff", ref message, 64)) {
			Plugin.Config.FoodMessage = message;
			changed = true;
		}

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Triggers");

		var boop = Plugin.Config.FoodBoopOnDuty;
		if (Chrome.ToggleRow("##food_duty", "Play sound when a duty starts without food", ref boop)) {
			Plugin.Config.FoodBoopOnDuty = boop;
			changed = true;
		}

		var overworld = Plugin.Config.FoodBoopOverworld;
		if (Chrome.ToggleRow("##food_overworld", "Remind in open world too", ref overworld,
			"For FATE grinding, which the duty trigger cannot see.")) {
			Plugin.Config.FoodBoopOverworld = overworld;
			this.nextOverlayCheck = DateTime.MinValue;
			changed = true;
		}

		var atCap = Plugin.Config.FoodAtMaxLevel;
		if (Chrome.ToggleRow("##food_cap", "Remind at max level too", ref atCap)) {
			Plugin.Config.FoodAtMaxLevel = atCap;
			this.nextOverlayCheck = DateTime.MinValue;
			changed = true;
		}
		ImGui.TextDisabled(atCap ? "Silent in towns." : "Silent in towns and once you hit max level.");

		if (boop || overworld) {
			ImGui.Spacing();
			Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
			ImGui.Dummy(new Vector2(0f, 6f * s));
			Chrome.SectionLabel("Sound");

			ImGui.BeginGroup();
			ImGui.TextDisabled("Volume");
			var volume = Plugin.Config.FoodVolume;
			ImGui.SetNextItemWidth(overworld ? half : MathF.Max(160f * s, avail - 90f * s));
			if (ImGui.SliderFloat("##food_vol", ref volume, 0f, 1f, "%.2f"))
				Plugin.Config.FoodVolume = volume;
			if (ImGui.IsItemDeactivatedAfterEdit())
				changed = true;
			ImGui.EndGroup();

			if (overworld) {
				ImGui.SameLine(0f, gap);
				ImGui.BeginGroup();
				ImGui.TextDisabled("Open-world cooldown");
				var minutes = Plugin.Config.FoodNagMinutes;
				ImGui.SetNextItemWidth(half);
				if (ImGui.SliderInt("##food_nag", ref minutes, 1, 30, "%d min"))
					Plugin.Config.FoodNagMinutes = minutes;
				if (ImGui.IsItemDeactivatedAfterEdit())
					changed = true;
				ImGui.EndGroup();
			}

			ImGui.Spacing();
			if (Chrome.NeonButton("Test Sound##food", Neon.Accent))
				this.Boop();
		}

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Screen icon");

		var showIcon = Plugin.Config.FoodShowIcon;
		if (Chrome.ToggleRow("##food_icon", "Show icon on screen until I eat", ref showIcon)) {
			Plugin.Config.FoodShowIcon = showIcon;
			this.nextOverlayCheck = DateTime.MinValue;
			changed = true;
		}

		if (showIcon) {
			ImGui.SameLine(0f, 18f * s);
			var preview = Plugin.Config.FoodIconPreview;
			if (Chrome.ToggleRow("##food_preview", "Preview now", ref preview)) {
				Plugin.Config.FoodIconPreview = preview;
				changed = true;
			}

			ImGui.Spacing();
			ImGui.BeginGroup();
			ImGui.TextDisabled("Size");
			var scale = Plugin.Config.FoodIconScale;
			ImGui.SetNextItemWidth(half);
			if (ImGui.SliderFloat("##food_scale", ref scale, 0.5f, 3f, "%.2fx"))
				Plugin.Config.FoodIconScale = scale;
			if (ImGui.IsItemDeactivatedAfterEdit())
				changed = true;
			ImGui.EndGroup();

			ImGui.SameLine(0f, gap);
			ImGui.BeginGroup();
			ImGui.TextDisabled("Opacity");
			var alpha = Plugin.Config.FoodIconAlpha;
			ImGui.SetNextItemWidth(half);
			if (ImGui.SliderFloat("##food_alpha", ref alpha, 0.1f, 1f, "%.2f"))
				Plugin.Config.FoodIconAlpha = alpha;
			if (ImGui.IsItemDeactivatedAfterEdit())
				changed = true;
			ImGui.EndGroup();
		}

		if (changed)
			Plugin.Config.Save();
	}
}
