using System;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;

using DeserokUtils.UI;

namespace DeserokUtils.Features.Dresser;

internal sealed class DresserFeature {

	private const string Nl = "\n";

	public string TabTitle => "Dresser";

	public string Summary => "Finds outfits you could pack away, and duplicates sitting in your inventory.";

	private readonly DresserScan scan = new();
	private DresserScan.Result? last;
	private string? logPath;
	private readonly DresserPacker packer = new();

	private readonly ArmoireTransfer armoire = new();

	public DresserFeature() {

		this.packer.Rescanned = this.Refresh;
		this.armoire.Rescanned = this.Refresh;
	}

	private void Refresh(DresserScan.Result fresh) {
		this.last = fresh;
		DresserCache.Save(fresh);
	}

	internal DresserPacker Packer => this.packer;

	internal ArmoireTransfer Armoire => this.armoire;

	internal DresserScan.Result? Last => this.last;

	public void Tick() {
		this.packer.Tick();
		this.armoire.Tick();
	}

	public void Listen() {
		Plugin.AddonLifecycle.RegisterListener(
			AddonEvent.PostRefresh, "MiragePrismPrismBox", this.OnDresserRefreshed);
	}

	public void Dispose() {
		Plugin.AddonLifecycle.UnregisterListener(
			AddonEvent.PostRefresh, "MiragePrismPrismBox", this.OnDresserRefreshed);
	}

	private void OnDresserRefreshed(AddonEvent type, AddonArgs args) {

		if (!AnyEnabled) {
			DresserCache.MarkStale();
			return;
		}

		var fresh = this.scan.Scan();

		if (fresh.Loaded && fresh.Problem is null) {

			this.last = fresh;
			DresserCache.Save(fresh);
		}
		else DresserCache.MarkStale();
	}

	public void Run(bool quiet = false) {
		this.last = this.scan.Scan();

		DresserCache.Save(this.last);

		if (Plugin.Verbose) this.logPath = DresserLog.Write(this.last);

		if (!quiet) Report();
	}

	private void Report() {
		if (this.last is not { } r) return;

		if (r.Problem is { } problem) {
			Plugin.Chat.Print($"Dresser: {problem}");
			return;
		}

		Plugin.Chat.Print(
			$"Dresser: {r.Used}/{r.Capacity} used, {r.SlotsRecoverable} slot(s) recoverable. "
			+ "See the Dresser tab for the breakdown.");

		if (Plugin.Verbose && this.logPath is { } path)
			Plugin.Chat.Print($"Dresser: details written to {path}");
	}

	public static bool AnyEnabled
		=> Plugin.Config.DresserOverlay || Plugin.Config.DresserTooltip;

	public static void SetEnabled(bool on) {
		Plugin.Config.DresserOverlay = on;
		if (!on)
			Plugin.Config.DresserTooltip = false;

		Plugin.Config.Save();
	}

	public void DrawTab() {
		var overlay = Plugin.Config.DresserOverlay;
		if (Chrome.ToggleRow("##dr_overlay", "Show scan & pack panel on the glamour dresser", ref overlay)) {
			Plugin.Config.DresserOverlay = overlay;
			Plugin.Config.Save();
		}

		var tooltip = Plugin.Config.DresserTooltip;
		if (Chrome.ToggleRow("##dr_tooltip", "Note what you own on item tooltips", ref tooltip,
			"Adds a line to item tooltips (vendors, market board, bags, Need/Greed rolls)." + Nl
			+ "Dresser contents come from your last scan; armoury and equipped gear are read live.")) {
			Plugin.Config.DresserTooltip = tooltip;
			Plugin.Config.Save();
		}

		var skipDyed = Plugin.Config.DresserSkipDyed;
		if (Chrome.ToggleRow("##dr_dyed", "Leave dyed pieces alone", ref skipDyed,
			"Packing an item into an outfit destroys its dye.")) {
			Plugin.Config.DresserSkipDyed = skipDyed;
			Plugin.Config.Save();
		}

		var existingOnly = Plugin.Config.DresserExistingOnly;
		if (Chrome.ToggleRow("##dr_existing_only", "Fill existing outfits only", ref existingOnly,
			"Only adds pieces to outfits you already have and pulls out duplicates. Won't use any new dresser slots.")) {
			Plugin.Config.DresserExistingOnly = existingOnly;
			Plugin.Config.Save();
		}

		var toArmoire = Plugin.Config.DresserArmoire;
		if (Chrome.ToggleRow("##dr_armoire", "Offer to move pieces into your Armoire", ref toArmoire,
			"Adds a button to move eligible pieces out of the dresser into free Armoire storage.")) {
			Plugin.Config.DresserArmoire = toArmoire;
			Plugin.Config.Save();
		}
	}
}
