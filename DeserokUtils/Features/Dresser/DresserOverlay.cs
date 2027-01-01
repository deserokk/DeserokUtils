using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;

using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DeserokUtils.Features.Dresser;

internal sealed unsafe class DresserOverlay {
	private const string AddonName = "MiragePrismPrismBox";

	private readonly DresserFeature feature;

	private bool showResults;
	private float measuredBodyHeight;
	private float appliedHeight;
	private float lastScale;
	private bool userResized;
	private bool lastPacking;

	private DresserScan.Result? derivedFor;
	private int slotsRecoverable;
	private int freeSlotsNeeded;
	private List<(string Item, string Dye)> expensiveDyes = new();

	private long freeReadAt = long.MinValue / 2;
	private int freeBagSlots;

	public DresserOverlay(DresserFeature feature) => this.feature = feature;

	public void Draw() {
		if (!Plugin.Config.DresserOverlay) return;
		if (Plugin.GameGui.GameUiHidden) return;

		if (!TryGetFooterAnchor(out var anchor)) {
			this.showResults = false;
			return;
		}

		this.DrawAttachedButton(anchor);

		if (this.showResults) this.DrawResultsWindow();
	}

	private void DrawAttachedButton(Vector2 anchor) {
		ImGui.SetNextWindowPos(anchor, ImGuiCond.Always, new Vector2(0f, 0.5f));

		const ImGuiWindowFlags flags =
			ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.AlwaysAutoResize
			| ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
			| ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoBackground;

		Neon.Push();
		try {
			if (!ImGui.Begin("##dsu_dresser_button", flags)) {
				ImGui.End();
				return;
			}

			using var surface = Chrome.PushSurface();
			var packer = this.feature.Packer;
			var btnText = packer.Running ? "Stop Packing" : "Scan Dresser";

			var origin = ImGui.GetCursorScreenPos();
			var textSize = ImGui.CalcTextSize(btnText);
			var s = Chrome.Scale;
			var backingSize = new Vector2(
				textSize.X + (24f * s),
				MathF.Max(ImGui.GetFrameHeight(), textSize.Y + (12f * s)));
			ImGui.GetWindowDrawList().AddRectFilled(
				origin, origin + backingSize, Neon.U(Neon.Chassis), 6f * s);

			if (packer.Running) {
				if (Chrome.NeonButton("Stop Packing##dsu_dresser_stop", Neon.Amber, primary: true))
					packer.Stop("Stopped by user.");
			}
			else if (Chrome.NeonButton("Scan Dresser##dsu_dresser_scan", Neon.Accent, primary: true)) {
				this.feature.Run(quiet: true);
				this.showResults = true;
				this.userResized = false;
				this.appliedHeight = 0f;
			}

			ImGui.End();
		}
		finally {
			Neon.Pop();
		}
	}

	private void DrawResultsWindow() {
		const ImGuiWindowFlags flags =
			ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBackground
			| ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings;

		var s = Chrome.Scale;
		var vp = ImGui.GetMainViewport().Size;
		var minW = 340f * s;
		var minH = 180f * s;
		var maxW = MathF.Min(720f * s, vp.X * 0.90f);
		var maxH = MathF.Max(minH, vp.Y * 0.85f);
		var autoMaxH = MathF.Max(minH, vp.Y * 0.50f);
		var headerPlusPad = Chrome.HeaderHeight + (8f * s) + Chrome.Pad;

		var packing = this.feature.Packer.Running;
		if (packing != this.lastPacking) {
			this.lastPacking = packing;
			this.userResized = false;
			this.appliedHeight = 0f;
		}

		if (MathF.Abs(s - this.lastScale) >= 0.01f) {
			this.lastScale = s;
			this.userResized = false;
			this.appliedHeight = 0f;
		}

		Neon.Push();
		ImGui.SetNextWindowSizeConstraints(new Vector2(minW, minH), new Vector2(maxW, maxH));

		if (!this.userResized) {
			var desiredH = this.measuredBodyHeight > 1f
				? Math.Clamp(headerPlusPad + this.measuredBodyHeight + (4f * s), minH, autoMaxH)
				: Math.Clamp(380f * s, minH, autoMaxH);
			if (MathF.Abs(desiredH - this.appliedHeight) > 2f) {
				var desiredW = Math.Clamp(430f * s, minW, maxW);
				ImGui.SetNextWindowSize(new Vector2(desiredW, desiredH), ImGuiCond.Always);
				this.appliedHeight = desiredH;
			}
		}

		try {
			var open = this.showResults;
			if (!ImGui.Begin("Dresser##dsu_dresser_results", ref open, flags)) {
				ImGui.End();
				this.showResults = open;
				return;
			}

			using var surface = Chrome.PushSurface();
			var pos = ImGui.GetWindowPos();
			var size = ImGui.GetWindowSize();
			if (this.appliedHeight > 1f && MathF.Abs(size.Y - this.appliedHeight) > 2f)
				this.userResized = true;

			Chrome.PaintShell(pos, size);

			var result = this.feature.Last;
			var subtitle = result is not null && result.Problem is null
				? $"{result.Used} / {result.Capacity} slots"
				: null;

			if (Chrome.WindowHeader("Dresser", subtitle, out var bodyTopY))
				open = false;

			var pad = Chrome.Pad;
			ImGui.SetCursorPos(new Vector2(pad, bodyTopY));
			var bodyOpen = ImGui.BeginChild(
				"##dsu_dresser_body",
				new Vector2(MathF.Max(60f, size.X - (pad * 2f)), MathF.Max(40f, size.Y - bodyTopY - pad)),
				false);

			if (bodyOpen) {
				this.DrawContents();
				this.measuredBodyHeight = ImGui.GetCursorPosY();
			}

			ImGui.EndChild();
			ImGui.End();
			this.showResults = open;
		}
		finally {
			Neon.Pop();
		}
	}

	private void DrawContents() {
		var packer = this.feature.Packer;

		if (packer.Running) {
			Chrome.BeginCard();
			Chrome.SectionLabel("Packing");
			ImGui.Spacing();
			ImGui.TextColored(Neon.Green, packer.Status);
			ImGui.Spacing();
			if (Chrome.NeonButton("Stop Packing##dresser_stop_card", Neon.Amber, primary: true))
				packer.Stop("Stopped by user.");
			Chrome.EndCard(highlighted: true);
			return;
		}

		var result = this.feature.Last;
		if (result is null) return;

		if (!ReferenceEquals(result, this.derivedFor)) {
			this.derivedFor = result;
			this.slotsRecoverable = result.SlotsRecoverable;
			this.freeSlotsNeeded = result.FreeSlotsNeeded;
			this.expensiveDyes = result.ExpensiveDyes.Distinct().ToList();
		}

		if (result.Problem is { } problem) {
			Chrome.BeginCard();
			ImGui.TextColored(Neon.Amber, problem);
			Chrome.EndCard();
			return;
		}

		var hasArmoireSection = result.EmptyOutfits.Count > 0
			|| result.ArmoireEligible.Count > 0
			|| result.RedundantWithOutfit.Count > 0
			|| result.FullyArmoireOutfits.Count > 0
			|| result.ArmoireDuplicate.Count > 0;

		if (hasArmoireSection) {
			Chrome.BeginCard();
			Chrome.SectionLabel("Armoire & Cleanup");
			ImGui.Spacing();

			if (result.EmptyOutfits.Count > 0) {
				ImGui.TextColored(Neon.Amber, $"{result.EmptyOutfits.Count} empty outfit(s) in dresser");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"Empty outfit entries. Adding any piece of the set restores them.\n\n  "
						+ string.Join("\n  ", result.EmptyOutfits.Take(12)));
			}

			if (result.ArmoireEligible.Count > 0) {
				ImGui.TextColored(Neon.Green, $"{result.ArmoireEligible.Count} piece(s) eligible for Armoire (free storage)");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"Store these in the Armoire to free dresser slots at no cost.\n\n  "
						+ string.Join("\n  ", result.ArmoireEligible.Take(12)));
			}

			if (result.RedundantWithOutfit.Count > 0) {
				ImGui.TextDisabled($"{result.RedundantWithOutfit.Count} spare piece(s) already in an outfit");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"Their outfit already holds that slot. Safe to sell or desynth.\n\n  "
						+ string.Join("\n  ", result.RedundantWithOutfit.Take(12)));
			}

			if (Plugin.Config.DresserArmoire
			    && (result.ArmoireTransfer.Count > 0 || result.Dissolvable.Count > 0)) {
				var moving = this.feature.Armoire;
				ImGui.Spacing();

				if (moving.Running) {
					ImGui.TextColored(Neon.Green, moving.Status);
					ImGui.SameLine();
					if (Chrome.NeonButton("Stop##armoire_stop", Neon.Amber))
						moving.Stop("Stopped by user.");
				}
				else {
					var label = result.Dissolvable.Count > 0 && result.ArmoireTransfer.Count > 0
						? $"Move {result.ArmoireTransfer.Count} piece(s) & {result.Dissolvable.Count} outfit(s) to Armoire"
						: result.Dissolvable.Count > 0
							? $"Unpack {result.Dissolvable.Count} outfit(s) to Armoire"
							: $"Move {result.ArmoireTransfer.Count} piece(s) to Armoire";

					if (Chrome.NeonButton($"{label}##armoire_move", Neon.Amber, primary: true))
						moving.Start(result);
				}

				foreach (var why in moving.Failed) {
					ImGui.PushStyleColor(ImGuiCol.Text, Neon.Amber);
					ImGui.TextWrapped($"- {why}");
					ImGui.PopStyleColor();
				}
			}

			if (result.FullyArmoireOutfits.Count > 0) {
				ImGui.TextDisabled($"{result.FullyArmoireOutfits.Count} outfit(s) fully Armoire-eligible");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"Every piece in these outfits fits in the Armoire.\n\n  "
						+ string.Join("\n  ", result.FullyArmoireOutfits.Take(12).Select(x => $"{x.Name} ({x.Pieces})")));
			}

			if (result.ArmoireDuplicate.Count > 0) {
				ImGui.TextDisabled($"{result.ArmoireDuplicate.Count} duplicate(s) already in Armoire");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"Already stored in your Armoire; the dresser copy is surplus.\n\n  "
						+ string.Join("\n  ", result.ArmoireDuplicate.Take(12)));
			}

			Chrome.EndCard();
		}

		var dupCount = result.Duplicates.Count + result.SurplusToPull.Count;
		var work = result.Additions.Count + result.NewOutfits.Count
			+ dupCount + result.StoreLoose.Count;

		Chrome.BeginCard();
		Chrome.SectionLabel("Outfit Packing");
		ImGui.Spacing();

		if (work == 0) {
			ImGui.TextDisabled(Plugin.Config.DresserExistingOnly
				? "No eligible items for existing outfits."
				: result.ArmoireEligible.Count > 0
					? "No eligible items to pack. Check Armoire-eligible pieces above."
					: "No eligible items.");
			ImGui.Spacing();
			this.DrawPackingToggles();
			ImGui.Spacing();
			if (DresserPacker.Enabled) {
				var disabledLabel = Plugin.Config.DresserExistingOnly
					? "Fill Existing Outfits##dresser_pack"
					: "Pack Outfits##dresser_pack";
				Chrome.NeonButton(disabledLabel, Neon.Amber, primary: false, disabled: true);
				if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
					ImGui.SetTooltip("No eligible items to pack.");
			}
			Chrome.EndCard();
			return;
		}

		if (result.StoreLoose.Count > 0) {
			ImGui.TextUnformatted($"{result.StoreLoose.Count} loose piece(s) in bags to store");
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip(
					"Bag items whose appearance is not yet in your dresser.\n\n  "
					+ string.Join("\n  ", result.StoreLoose.Take(12).Select(x => x.Name)));
		}

		if (this.slotsRecoverable > 0)
			ImGui.TextColored(Neon.Green, $"{this.slotsRecoverable} dresser slot(s) recoverable");
		else if (this.slotsRecoverable < 0)
			ImGui.TextDisabled($"Uses {-this.slotsRecoverable} dresser slot(s) to file bag items");

		if (result.OutfitsStarted > 0) {
			ImGui.TextDisabled($"{result.OutfitsStarted} new outfit(s) started from 1 piece");
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip("Starts an outfit now (1 prism each) so future set pieces pack for free.");
		}

		if (result.BagSlotsFreed > 0)
			ImGui.TextColored(Neon.Green, $"{result.BagSlotsFreed} bag slot(s) freed");

		ImGui.TextDisabled(
			$"{result.Additions.Count} addition(s) · {result.NewOutfits.Count} new outfit(s) · "
			+ $"{dupCount} duplicate(s)");

		if (result.InUseByPlate.Count > 0) {
			ImGui.TextDisabled($"{result.InUseByPlate.Count} piece(s) linked to a glamour plate");
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip(
					"Still packable; confirmation prompts are handled automatically.\n\n  "
					+ string.Join("\n  ", result.InUseByPlate.Take(12)));
		}

		var now = Environment.TickCount64;
		if (now - this.freeReadAt >= 500) {
			this.freeReadAt = now;
			this.freeBagSlots = DresserPacker.FreeBagSlots();
		}

		var free = this.freeBagSlots;
		var room = free >= this.freeSlotsNeeded;

		if (room)
			ImGui.TextDisabled($"Needs {this.freeSlotsNeeded} free bag slot(s) ({free} available)");
		else
			ImGui.TextColored(Neon.Amber, $"Needs {this.freeSlotsNeeded} free bag slot(s) ({free} available)");

		foreach (var (item, dye) in this.expensiveDyes)
			ImGui.TextColored(Neon.Amber, $"Would destroy {dye} on {item}");

		if (result.SkippedDyed > 0)
			ImGui.TextDisabled($"{result.SkippedDyed} dyed piece(s) skipped");

		ImGui.Spacing();
		this.DrawPackingToggles();

		ImGui.Spacing();
		if (DresserPacker.Enabled) {
			var packLabel = Plugin.Config.DresserExistingOnly
				? "Fill Existing Outfits##dresser_pack"
				: "Pack Outfits##dresser_pack";
			if (Chrome.NeonButton(packLabel, Neon.Amber, primary: room, disabled: !room))
				this.feature.Packer.Start(result);
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip(room
					? "Keep the dresser open while packing. Right-click any outfit later to restore individual items."
					: "Free up bag space before packing.");
		}
		else {
			ImGui.TextDisabled("Packing is disabled in this build.");
		}

		foreach (var why in packer.Skipped) {
			ImGui.PushStyleColor(ImGuiCol.Text, Neon.Amber);
			ImGui.TextWrapped($"- {why}");
			ImGui.PopStyleColor();
		}

		if (packer.Verified is { } done) {
			ImGui.Spacing();
			ImGui.TextDisabled(done);
		}

		Chrome.EndCard();
	}

	private void DrawPackingToggles() {
		var skipDyed = Plugin.Config.DresserSkipDyed;
		if (Chrome.ToggleRow("##dresser_skip_dyed", "Skip dyed pieces", ref skipDyed,
			    "Packing into an outfit strips dyes. Turn on to leave dyed gear alone.")) {
			Plugin.Config.DresserSkipDyed = skipDyed;
			Plugin.Config.Save();
			this.userResized = false;
			this.appliedHeight = 0f;
			this.feature.Run(quiet: true);
		}

		var existingOnly = Plugin.Config.DresserExistingOnly;
		if (Chrome.ToggleRow("##dresser_existing_only", "Fill existing outfits only", ref existingOnly,
			    "Only adds pieces to outfits you already have and pulls out duplicates. Won't use any new dresser slots.")) {
			Plugin.Config.DresserExistingOnly = existingOnly;
			Plugin.Config.Save();
			this.userResized = false;
			this.appliedHeight = 0f;
			this.feature.Run(quiet: true);
		}
	}

	private static bool TryGetFooterAnchor(out Vector2 anchor) {
		anchor = default;

		var addon = Plugin.GameGui.GetAddonByName(AddonName, 1);
		if (addon.Address == nint.Zero || !addon.IsVisible) return false;

		var unit = (AtkUnitBase*)addon.Address;
		if (unit->RootNode is null) return false;

		var scale = unit->Scale;

		var best = float.MinValue;
		var found = false;

		var uld = &unit->UldManager;
		if (uld->NodeList is not null) {
			for (var i = 0; i < uld->NodeListCount; i++) {
				var node = uld->NodeList[i];
				if (node is null || (node->NodeFlags & NodeFlags.Visible) == 0) continue;

				var w = node->Width * scale;
				var h = node->Height * scale;

				if (w < 80f || w > 400f || h < 16f || h > 48f) continue;

				if (node->ScreenY <= best) continue;

				best = node->ScreenY;
				anchor = new Vector2(node->ScreenX + w + 8f, node->ScreenY + (h * 0.5f));
				found = true;
			}
		}

		if (found) return true;

		anchor = new Vector2(
			unit->X + (unit->RootNode->Width * scale) - 8f,
			unit->Y + (unit->RootNode->Height * scale) - 24f);
		return true;
	}
}
