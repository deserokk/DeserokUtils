using System;
using System.Collections.Generic;

using Dalamud.Bindings.ImGui;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

using Lumina.Excel.Sheets;

namespace DeserokUtils.Features.BlankPartitions;

internal sealed unsafe class BlankPartitionsFeature: IDisposable {
	public string TabTitle => "Blank Partitions";

	public string Summary => "Stops housing Blank Partitions from stealing your clicks and targets.";

	private const long PollIntervalMs = 500;

	private static HashSet<uint>? partitionIds;

	private readonly HashSet<ulong> hiddenIds = new();

	private long nextPollAt;
	private int hiddenNow;

	public BlankPartitionsFeature() {
		Plugin.RegisterSub("partitions", "Toggle targeting of housing Blank Partitions.", this.OnCommand);
	}

	private void OnCommand(string command, string arguments) {
		string arg = arguments.Trim().ToLowerInvariant();
		bool next = arg switch {
			"on" => true,
			"off" => false,
			_ => !Plugin.Config.IgnoreBlankPartitions,
		};

		Plugin.Config.IgnoreBlankPartitions = next;
		Plugin.Config.Save();
		this.SyncNow();
		Plugin.Chat.Print($"[Blank Partitions] {(next ? "untargetable (clicks pass through)" : "targetable again")}.");
	}

	public void SyncNow() {
		if (Plugin.Config.IgnoreBlankPartitions) {
			this.nextPollAt = 0;
			this.ApplyInside();
		}
		else {
			this.RestoreAll();
		}
	}

	public void Tick() {
		if (!Plugin.Config.IgnoreBlankPartitions) {
			if (this.hiddenIds.Count > 0)
				this.RestoreAll();
			return;
		}

		long now = Environment.TickCount64;
		if (now < this.nextPollAt)
			return;
		this.nextPollAt = now + PollIntervalMs;

		this.ApplyInside();
	}

	private void ApplyInside() {
		var housing = HousingManager.Instance();
		if (housing is null || (!housing->IsInside() && housing->IndoorTerritory is null)) {
			if (this.hiddenIds.Count > 0)
				this.hiddenIds.Clear();
			this.hiddenNow = 0;
			return;
		}

		var ids = PartitionIds();

		int count = 0;
		foreach (var obj in Plugin.Objects) {
			var native = (GameObject*)obj.Address;
			if (native is null)
				continue;

			if (native->ObjectKind is not (ObjectKind.EventObj or (ObjectKind)12))
				continue;

			if (!ids.Contains(obj.BaseId)
				&& !obj.Name.TextValue.EndsWith("partition", StringComparison.OrdinalIgnoreCase))
				continue;

			if ((native->TargetableStatus & ObjectTargetableFlags.IsTargetable) != 0) {
				native->TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
				this.hiddenIds.Add(obj.GameObjectId);
			}
			else if (!this.hiddenIds.Contains(obj.GameObjectId)) {
				continue;
			}

			count++;
		}

		if (count != this.hiddenNow)
			Plugin.Diag($"BlankPartitions: {count} partition(s) untargetable (isInside={housing->IsInside()}, indoor={housing->IndoorTerritory is not null})");

		this.hiddenNow = count;
	}

	private void RestoreAll() {
		if (this.hiddenIds.Count == 0) {
			this.hiddenNow = 0;
			return;
		}

		foreach (var obj in Plugin.Objects) {
			if (!this.hiddenIds.Contains(obj.GameObjectId))
				continue;

			var native = (GameObject*)obj.Address;
			if (native is not null)
				native->TargetableStatus |= ObjectTargetableFlags.IsTargetable;
		}

		this.hiddenIds.Clear();
		this.hiddenNow = 0;
	}

	private static HashSet<uint> PartitionIds() {
		if (partitionIds is not null)
			return partitionIds;

		var found = new HashSet<uint>();
		var sheet = Plugin.Data.GetExcelSheet<EObjName>(Dalamud.Game.ClientLanguage.English);
		if (sheet is not null) {
			foreach (var row in sheet) {
				string name = row.Singular.ExtractText();
				if (name.Length > 0 && name.EndsWith("partition", StringComparison.OrdinalIgnoreCase))
					found.Add(row.RowId);
			}
		}

		Plugin.Log.Information($"BlankPartitions: matched {found.Count} EObjName partition row(s).");
		return partitionIds = found;
	}

	public void DrawTab() {
		ImGui.TextWrapped("Makes targetable housing partitions untargetable inside houses so clicking around won't keep selecting the walls.");
		ImGui.Spacing();
		ImGui.TextDisabled("Turn the switch off (or run /dsu partitions) whenever you need to change wallpaper.");
	}

	public void DrawDiagnostics() {
		var housing = HousingManager.Instance();
		bool inside = housing is not null && (housing->IsInside() || housing->IndoorTerritory is not null);
		DiagLog.Line($"inside house: {inside} (IsInside={housing is not null && housing->IsInside()}, IndoorTerritory={housing is not null && housing->IndoorTerritory is not null})");
		DiagLog.Line($"known partition EObjName IDs: {PartitionIds().Count}");
		DiagLog.Line($"currently untargetable: {this.hiddenNow}");
	}

	public void Dispose() {
		this.RestoreAll();
	}
}
