using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DeserokUtils.Features.FateSync;

internal sealed unsafe class FateSyncFeature: IDisposable {
	public string TabTitle => "FATE Sync & Stance";

	public string Summary => "Auto-syncs FATEs and puts your tank stance back on after level sync.";

	private const long PollIntervalMs = 250;

	private const long FateStanceTimeoutMs = 20_000;

	private const long DutyStanceTimeoutMs = 20_000;

	private const long DutySettleMs = 600;

	private const long CastRetryIntervalMs = 2_500;
	private const int MaxCastAttempts = 4;

	private static readonly (uint ExVersion, string Name)[] Expansions = {
		(0, "A Realm Reborn"),
		(1, "Heavensward"),
		(2, "Stormblood"),
		(3, "Shadowbringers"),
		(4, "Endwalker"),
		(5, "Dawntrail"),
	};

	private readonly Dictionary<uint, uint> territoryExpansion = new();

	private long nextPollAt;
	private ushort latchedFateId;

	private bool restoreStancePending;
	private bool restoreFromDuty;
	private bool waitForFateSync;
	private long restoreStanceDeadline;
	private long dutyReadyAt;
	private long nextCastAttemptAt;
	private int castAttempts;

	private bool hadStanceBeforeDuty;
	private long stanceSnapshotAt;
	private bool armedThisDuty;
	private const long StanceSnapshotMaxAgeMs = 90_000;

	private string lastAction = "nothing yet";

	public FateSyncFeature() {
		Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ContentsFinderConfirm", this.OnQueueEvent);
		Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, "ContentsFinderConfirm", this.OnQueueEvent);
		Plugin.Condition.ConditionChange += this.OnConditionChange;
		Plugin.ClientState.TerritoryChanged += this.OnTerritoryChanged;
	}

	public static bool AnyEnabled => Plugin.Config.FateSyncEnabled || Plugin.Config.DutyRestoreStance;

	public static void SetEnabled(bool on) {
		Plugin.Config.FateSyncEnabled = on;
		if (!on)
			Plugin.Config.DutyRestoreStance = false;
		Plugin.Config.Save();
	}

	private void OnQueueEvent(AddonEvent type, AddonArgs args) {
		if (!Plugin.Config.DutyRestoreStance)
			return;
		this.SnapshotDutyStance("queue pop");
	}

	private void OnConditionChange(ConditionFlag flag, bool value) {
		if (!Plugin.Config.DutyRestoreStance)
			return;

		if ((flag == ConditionFlag.BetweenAreas || flag == ConditionFlag.BetweenAreas51)
			&& value && !Plugin.Condition[ConditionFlag.BoundByDuty]) {
			this.SnapshotDutyStance("zone transition");
			return;
		}

		if (flag == ConditionFlag.BoundByDuty) {
			if (value) {
				this.TryArmDutyStanceRestore();
			}
			else {
				this.armedThisDuty = false;
				if (this.restoreFromDuty)
					this.restoreStancePending = false;
			}
		}
	}

	private void OnTerritoryChanged(uint territory) {
		if (!Plugin.Config.DutyRestoreStance)
			return;

		if (Plugin.Condition[ConditionFlag.BoundByDuty]) {
			this.TryArmDutyStanceRestore();
		}
		else {
			this.armedThisDuty = false;
			if (this.restoreFromDuty)
				this.restoreStancePending = false;
		}
	}

	private void SnapshotDutyStance(string source) {
		var player = Plugin.Objects.LocalPlayer;
		if (player is null)
			return;

		bool hasStance = TryGetTankStance(player.ClassJob.RowId, out _, out uint statusId, out string name)
			&& HasStatus(player, statusId);

		this.hadStanceBeforeDuty = hasStance;
		this.stanceSnapshotAt = Environment.TickCount64;
		if (hasStance)
			Plugin.Diag($"FateSync: snapshotted {name} active ({source})");
	}

	private void TryArmDutyStanceRestore() {
		if (this.armedThisDuty || Plugin.ClientState.IsPvP)
			return;

		long now = Environment.TickCount64;
		bool always = Plugin.Config.DutyAlwaysStance;
		if (!always) {
			if (!this.hadStanceBeforeDuty)
				return;
			if (now - this.stanceSnapshotAt > StanceSnapshotMaxAgeMs) {
				this.hadStanceBeforeDuty = false;
				return;
			}
		}

		this.hadStanceBeforeDuty = false;
		this.armedThisDuty = true;
		this.restoreStancePending = true;
		this.restoreFromDuty = true;
		this.waitForFateSync = false;
		this.dutyReadyAt = 0;
		this.nextCastAttemptAt = 0;
		this.castAttempts = 0;
		this.restoreStanceDeadline = now + DutyStanceTimeoutMs;
		Plugin.Diag($"FateSync: armed duty tank stance ({(always ? "always on" : "restore")})");
	}

	public void Tick() {
		bool fateOn = Plugin.Config.FateSyncEnabled;
		bool dutyOn = Plugin.Config.DutyRestoreStance;
		bool alwaysStance = dutyOn && Plugin.Config.DutyAlwaysStance;
		bool needFatePoll = fateOn || alwaysStance;

		if (!fateOn && !dutyOn) {
			this.latchedFateId = 0;
			this.restoreStancePending = false;
			return;
		}

		if (!needFatePoll && !this.restoreStancePending)
			return;

		long now = Environment.TickCount64;
		if (now < this.nextPollAt)
			return;
		this.nextPollAt = now + PollIntervalMs;

		var player = Plugin.Objects.LocalPlayer;
		if (player is null)
			return;

		if (this.restoreStancePending && this.restoreFromDuty) {
			this.TickRestoreDutyStance(player, now);
			if (!needFatePoll)
				return;
		}

		if (!needFatePoll)
			return;

		var info = TerritoryInfo.Instance();
		if (info is not null && info->InSanctuary) {
			this.latchedFateId = 0;
			if (!this.restoreFromDuty)
				this.restoreStancePending = false;
			return;
		}

		var fateMgr = FateManager.Instance();
		if (fateMgr is null)
			return;

		var fate = fateMgr->CurrentFate;
		if (fate is null) {
			this.latchedFateId = 0;
			if (!this.restoreFromDuty)
				this.restoreStancePending = false;
			return;
		}

		var ui = UIState.Instance();
		bool isSynced = ui is not null && ui->PlayerState.IsLevelSynced;

		if (this.restoreStancePending && !this.restoreFromDuty)
			this.TickRestoreFateStance(player, isSynced, now);

		ushort fateId = fate->FateId;
		if (fateId == 0 || fateId == this.latchedFateId)
			return;

		if (this.IsExcludedExpansion(Plugin.ClientState.TerritoryType))
			return;

		if (Plugin.Config.FateSyncGroundOnly
			&& (Plugin.Condition[ConditionFlag.InFlight] || Plugin.Condition[ConditionFlag.Diving]))
			return;

		bool needsSync = fateOn && !isSynced && fate->MaxLevel != 0 && player.Level > fate->MaxLevel;
		if (needsSync && Plugin.Config.FateSyncSkipInCombat && Plugin.Condition[ConditionFlag.InCombat])
			return;

		if (!needsSync) {
			this.latchedFateId = fateId;
			if (alwaysStance && TryGetTankStance(player.ClassJob.RowId, out _, out uint alwaysStatus, out _)
				&& !HasStatus(player, alwaysStatus)) {
				this.ArmFateStance(waitForSync: false, now);
			}
			return;
		}

		bool isTank = TryGetTankStance(player.ClassJob.RowId, out _, out uint stanceStatus, out _);
		bool wantStance = isTank && (alwaysStance || (Plugin.Config.FateSyncRestoreStance && HasStatus(player, stanceStatus)));

		this.latchedFateId = fateId;
		GameCommands.Queue("/levelsync on");
		this.lastAction = $"synced for FATE #{fateId} (cap {fate->MaxLevel})";
		Plugin.Diag($"FateSync: {this.lastAction}{(wantStance ? " (will turn on tank stance)" : string.Empty)}");

		if (wantStance)
			this.ArmFateStance(waitForSync: true, now);
	}

	private void ArmFateStance(bool waitForSync, long now) {
		this.restoreStancePending = true;
		this.restoreFromDuty = false;
		this.waitForFateSync = waitForSync;
		this.nextCastAttemptAt = 0;
		this.castAttempts = 0;
		this.restoreStanceDeadline = now + FateStanceTimeoutMs;
	}

	private void TickRestoreFateStance(IPlayerCharacter player, bool isSynced, long now) {
		bool allowed = Plugin.Config.FateSyncRestoreStance
			|| (Plugin.Config.DutyRestoreStance && Plugin.Config.DutyAlwaysStance);
		if (!allowed || now > this.restoreStanceDeadline) {
			this.restoreStancePending = false;
			return;
		}

		if (this.waitForFateSync && !isSynced)
			return;

		this.TryCastTankStance(player, this.waitForFateSync ? "FATE sync" : "FATE entry", now);
	}

	private void TickRestoreDutyStance(IPlayerCharacter player, long now) {
		if (!Plugin.Config.DutyRestoreStance || !Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.ClientState.IsPvP) {
			this.restoreStancePending = false;
			return;
		}

		if (Plugin.Condition[ConditionFlag.BetweenAreas]
			|| Plugin.Condition[ConditionFlag.BetweenAreas51]
			|| Plugin.Condition[ConditionFlag.WatchingCutscene]
			|| Plugin.Condition[ConditionFlag.WatchingCutscene78]
			|| Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]
			|| Plugin.Condition[ConditionFlag.OccupiedInEvent]) {

			this.dutyReadyAt = 0;
			this.restoreStanceDeadline = now + DutyStanceTimeoutMs;
			return;
		}

		if (now > this.restoreStanceDeadline) {
			this.restoreStancePending = false;
			return;
		}

		if (this.dutyReadyAt == 0) {
			this.dutyReadyAt = now + DutySettleMs;
			return;
		}

		if (now < this.dutyReadyAt)
			return;

		this.TryCastTankStance(player, "duty entry", now);
	}

	private void TryCastTankStance(IPlayerCharacter player, string context, long now) {
		uint jobId = player.ClassJob.RowId;
		if (jobId == 0)
			return;

		if (!TryGetTankStance(jobId, out uint actionId, out uint statusId, out string stanceName)) {
			this.restoreStancePending = false;
			return;
		}

		if (HasStatus(player, statusId)) {
			this.restoreStancePending = false;
			return;
		}

		if (this.castAttempts >= MaxCastAttempts) {
			this.restoreStancePending = false;
			return;
		}

		if (now < this.nextCastAttemptAt)
			return;

		if (Plugin.Condition[ConditionFlag.Mounted]
			|| Plugin.Condition[ConditionFlag.InFlight]
			|| Plugin.Condition[ConditionFlag.Diving]
			|| Plugin.Condition[ConditionFlag.Casting]
			|| Plugin.Condition[ConditionFlag.Unconscious]
			|| Plugin.Condition[ConditionFlag.BetweenAreas]
			|| Plugin.Condition[ConditionFlag.BetweenAreas51])
			return;

		var am = ActionManager.Instance();
		if (am is null)
			return;

		if (am->GetActionStatus(ActionType.Action, actionId) != 0)
			return;

		if (am->UseAction(ActionType.Action, actionId)) {

			this.castAttempts++;
			this.nextCastAttemptAt = now + CastRetryIntervalMs;
			this.lastAction = $"turned on {stanceName} ({context})";
			Plugin.Diag($"FateSync: {this.lastAction} (attempt {this.castAttempts})");
		}
	}

	private bool IsExcludedExpansion(uint territoryId) {
		var excluded = Plugin.Config.FateSyncExcludedExpansions;
		if (excluded.Count == 0 || territoryId == 0)
			return false;

		return excluded.Contains(this.ExpansionOf(territoryId));
	}

	private uint ExpansionOf(uint territoryId) {
		if (this.territoryExpansion.TryGetValue(territoryId, out uint ex))
			return ex;

		ex = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
			?.GetRowOrDefault(territoryId)?.ExVersion.RowId ?? uint.MaxValue;
		this.territoryExpansion[territoryId] = ex;
		return ex;
	}

	private static bool TryGetTankStance(uint classJobId, out uint actionId, out uint statusId, out string name) {
		switch (classJobId) {
			case 1:
			case 19:
				actionId = 28;
				statusId = 79;
				name = "Iron Will";
				return true;
			case 3:
			case 21:
				actionId = 48;
				statusId = 91;
				name = "Defiance";
				return true;
			case 32:
				actionId = 3629;
				statusId = 743;
				name = "Grit";
				return true;
			case 37:
				actionId = 16142;
				statusId = 1833;
				name = "Royal Guard";
				return true;
			default:
				actionId = 0;
				statusId = 0;
				name = string.Empty;
				return false;
		}
	}

	private static bool HasStatus(IPlayerCharacter player, uint statusId) {
		foreach (var st in player.StatusList) {
			if (st.StatusId == statusId)
				return true;
		}
		return false;
	}

	public void DrawTab() {
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;
		var cfg = Plugin.Config;

		Chrome.SectionLabel("Tank stance");
		bool dutyStance = cfg.DutyRestoreStance;
		if (Chrome.ToggleRow("##fs_duty_stance", "Restore tank stance in duties", ref dutyStance,
			"Turns your tank stance back on after loading into a duty if it was on before you queued in.")) {
			cfg.DutyRestoreStance = dutyStance;
			cfg.Save();
		}

		if (dutyStance) {
			bool alwaysStance = cfg.DutyAlwaysStance;
			if (Chrome.ToggleRow("##fs_duty_always", "Always turn on in duties and FATEs", ref alwaysStance,
				"Turns tank stance on whenever you load into a duty or enter a FATE on a tank, even if it was off beforehand.")) {
				cfg.DutyAlwaysStance = alwaysStance;
				cfg.Save();
			}
		}

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("FATE auto-sync");

		bool fateOn = cfg.FateSyncEnabled;
		if (Chrome.ToggleRow("##fs_enabled", "Auto-sync when entering a FATE", ref fateOn)) {
			cfg.FateSyncEnabled = fateOn;
			cfg.Save();
		}

		if (fateOn) {
			bool groundOnly = cfg.FateSyncGroundOnly;
			if (Chrome.ToggleRow("##fs_ground", "Only sync on the ground", ref groundOnly,
				"Won't sync while flying or diving over a FATE. Syncs once you land.")) {
				cfg.FateSyncGroundOnly = groundOnly;
				cfg.Save();
			}

			bool restoreStance = cfg.FateSyncRestoreStance;
			if (Chrome.ToggleRow("##fs_stance", "Restore tank stance after FATE sync", ref restoreStance,
				"Turns your tank stance back on after syncing if you had it on before.")) {
				cfg.FateSyncRestoreStance = restoreStance;
				cfg.Save();
			}

			bool skipCombat = cfg.FateSyncSkipInCombat;
			if (Chrome.ToggleRow("##fs_combat", "Don't sync while in combat", ref skipCombat)) {
				cfg.FateSyncSkipInCombat = skipCombat;
				cfg.Save();
			}

			ImGui.Spacing();
			Chrome.SectionLabel("Exclude expansions");
			ImGui.Spacing();

			float half = MathF.Max(150f * s, (avail - 16f * s) * 0.5f);
			for (int i = 0; i < Expansions.Length; i++) {
				var (exId, exName) = Expansions[i];
				if (i % 2 == 1)
					ImGui.SameLine(half + 16f * s);

				bool excluded = cfg.FateSyncExcludedExpansions.Contains(exId);
				if (Chrome.ToggleRow($"##fs_ex_{exId}", exName, ref excluded)) {
					if (excluded) cfg.FateSyncExcludedExpansions.Add(exId);
					else cfg.FateSyncExcludedExpansions.Remove(exId);
					cfg.Save();
				}
			}
		}
	}

	public void DrawDiagnostics() {
		var fateMgr = FateManager.Instance();
		var fate = fateMgr is null ? null : fateMgr->CurrentFate;
		var ui = UIState.Instance();
		bool isSynced = ui is not null && ui->PlayerState.IsLevelSynced;
		uint terr = Plugin.ClientState.TerritoryType;

		DiagLog.Line($"territory: {terr} (exVersion {this.ExpansionOf(terr)}, excluded={this.IsExcludedExpansion(terr)})");
		DiagLog.Line($"current fate: {(fate is null ? "none" : $"#{fate->FateId} (cap {fate->MaxLevel})")}");
		DiagLog.Line($"latched: {this.latchedFateId}, synced: {isSynced}, pending stance: {this.restoreStancePending} (duty={this.restoreFromDuty})");
		DiagLog.Line($"duty stance snapshot: {this.hadStanceBeforeDuty}");
		DiagLog.Line($"last action: {this.lastAction}");
	}

	public void Dispose() {
		Plugin.AddonLifecycle.UnregisterListener(this.OnQueueEvent);
		Plugin.Condition.ConditionChange -= this.OnConditionChange;
		Plugin.ClientState.TerritoryChanged -= this.OnTerritoryChanged;
	}
}
