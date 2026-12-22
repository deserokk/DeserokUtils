using System.Collections.Generic;

using Dalamud.Bindings.ImGui;

namespace DeserokUtils.Input;

internal static class KeybindsTab {
	public static string TabTitle => "Keybinds";
	public static string Summary => "Global keybinds for opening and controlling DeserokUtils.";

	public static void Draw(KeybindWatcher watcher, IReadOnlySet<string>? except = null) {
		var shown = 0;

		foreach (var (name, label, bind, repeats) in watcher.Entries) {
			if (bind is null || except?.Contains(name) == true)
				continue;

			if (shown++ > 0)
				ImGui.Separator();

			ImGui.TextUnformatted(label);
			if (KeybindPicker.Draw(name, bind, repeats))
				Plugin.Config.Save();
			ImGui.Spacing();
		}

		if (shown == 0)
			ImGui.TextDisabled("All feature keybinds are configured on their own cards.");

		ImGui.Spacing();
		ImGui.TextDisabled("Keybinds are read directly without using a hotbar slot, so they work during dialogue.");
	}
}
