using System;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DeserokUtils.Features.ItemUse;

internal sealed unsafe class ItemUseFeature: IDisposable {
	public string SectionTitle => "Items";
	public string Summary => "/dsuitem -- use an item on a target from a macro. Combine with /ifmo for mouseover.";

	private const uint FromAnywhere = 0xFFFF;

	public const ulong NoTarget = 0xE000_0000;

	private static string lastDecision = "nothing yet";

	private static readonly (string Line, string ButtonId)[] Templates = {
		("/dsuitem \"Phoenix Down\" <t>", "Copy##item_0"),
		("/ifmo /dsuitem \"Phoenix Down\" {mo|t}", "Copy##item_1"),
		("/dsuitem \"Hi-Potion\"", "Copy##item_2"),
	};

	public ItemUseFeature() {

		Plugin.Commands.AddHandler("/dsuitem", new CommandInfo(this.OnItem) {
			HelpMessage = "Use an item on a target from a macro.",

			ShowInHelp = false,
		});

		System.Threading.Tasks.Task.Run(() => {
			try {
				ItemLookup.Warm();
			}
			catch (Exception ex) {

				Plugin.Log.Error(ex, "ItemUse: warming the item name map failed.");
			}
		});
	}

	public readonly record struct Stack(uint UseId, bool Hq, int Count);

	public static Stack? PickStack(uint itemId) {
		var inventory = InventoryManager.Instance();
		if (inventory is null)
			return null;

		int nq = inventory->GetInventoryItemCount(itemId, false, false, false, 0);
		if (nq > 0)
			return new Stack(itemId, false, nq);

		int hq = inventory->GetInventoryItemCount(itemId, true, false, false, 0);
		if (hq > 0)
			return new Stack(itemId + ItemLookup.HqOffset, true, hq);

		return null;
	}

	public static uint Status(uint useId, ulong targetId) {
		var manager = ActionManager.Instance();
		return manager is null
			? 0
			: manager->GetActionStatus(ActionType.Item, useId, targetId, false, false, null);
	}

	public static bool Send(uint useId, ulong targetId) {
		var manager = ActionManager.Instance();
		if (manager is null) {
			Plugin.Log.Error("ItemUse: ActionManager was null; nothing sent.");
			return false;
		}

		return manager->UseAction(ActionType.Item, useId, targetId, FromAnywhere, ActionManager.UseActionMode.Queue, 0, null);
	}

	public static string Reason(uint status) {
		if (status == 0)
			return "fine";
		var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.LogMessage>();
		string text = sheet?.GetRowOrDefault(status)?.Text.ExtractText().Trim() ?? string.Empty;
		return text.Length > 0 ? text : $"status {status}";
	}

	public static ulong ResolvePlaceholder(string segment) {
		var pronoun = PronounModule.Instance();
		if (pronoun is null)
			return 0;

		var resolved = pronoun->ResolvePlaceholder($"<{segment.Trim('<', '>')}>", 0, 0, false);
		return resolved is null ? 0 : resolved->GetGameObjectId();
	}

	public static string NameOf(ulong id) {
		if (id is 0 or NoTarget)
			return "nobody";
		foreach (var obj in Plugin.Objects) {
			if (obj.GameObjectId == id)
				return obj.Name.ToString();
		}
		return "someone";
	}

	public static void Decided(string what) {
		lastDecision = what;
		Plugin.Log.Information($"/item: {what}");
		Plugin.Diag($"/item: {what}");
	}

	private void OnItem(string command, string arguments) {
		string payload = arguments.Trim();
		if (payload.Length == 0) {
			Plugin.Log.Warning("/dsuitem: called with empty arguments.");
			Plugin.Diag("/dsuitem: usage: /dsuitem \"Phoenix Down\" <mo>");
			return;
		}

		(string name, string? placeholder) = ParseArgs(payload);

		uint? itemId = ItemLookup.Resolve(name);
		if (itemId is null) {
			var msg = $"/dsuitem: \"{name}\" is not a usable item.{ItemLookup.SuggestionFor(name)}";
			Plugin.Log.Warning(msg);
			Plugin.Diag(msg);
			return;
		}

		var stack = PickStack(itemId.Value);
		if (stack is null) {
			Decided($"no {name} in bags");
			return;
		}

		ulong target;
		if (placeholder is null) {
			target = Plugin.Targets.Target?.GameObjectId ?? NoTarget;
		}
		else {
			target = ResolvePlaceholder(placeholder);
			if (target == 0) {

				Decided($"<{placeholder.Trim('<', '>')}> resolves to nobody -- nothing sent");
				return;
			}
		}

		uint status = Status(stack.Value.UseId, target);
		bool sent = Send(stack.Value.UseId, target);

		Decided($"{name}{(stack.Value.Hq ? " (HQ)" : "")} x{stack.Value.Count} on {NameOf(target)}"
			+ $" -- status {status} \"{Reason(status)}\", UseAction returned {sent}");
	}

	private static (string Name, string? Placeholder) ParseArgs(string payload) {
		if (payload[0] is '"' or '\'') {
			char quote = payload[0];
			int close = payload.IndexOf(quote, 1);
			if (close > 1) {
				string rest = payload[(close + 1)..].Trim();
				return (payload[1..close], rest.Length > 0 ? rest : null);
			}
		}

		int angle = payload.IndexOf('<');
		if (angle > 0)
			return (payload[..angle].TrimEnd(), payload[angle..].Trim());

		return (payload, null);
	}

	public void DrawSection() {
		var s = UI.Chrome.Scale;

		ImGui.TextWrapped("Use a consumable item on a target from a macro. Uses NQ stacks before HQ and supports all standard placeholders (<t>, <mo>, <2>, <me>).");
		ImGui.Spacing();

		UI.Chrome.SectionLabel("Examples");
		ImGui.Spacing();
		foreach (var (template, buttonId) in Templates) {
			if (UI.Chrome.NeonButton(buttonId, UI.Neon.Accent))
				ImGui.SetClipboardText(template);
			ImGui.SameLine(0f, 10f * s);
			ImGui.AlignTextToFramePadding();
			ImGui.TextUnformatted(template);
		}

		ImGui.Spacing();
		ImGui.TextWrapped("Combine with /ifmo for fallback targeting and /watch + /ifwatch for callouts.");
	}

	public void DrawDiagnostics() {
		ImGui.TextDisabled($"Last press: {lastDecision}");
		UI.DiagLog.Line($"last press: {lastDecision}");
	}

	public void Dispose() => Plugin.Commands.RemoveHandler("/dsuitem");
}
