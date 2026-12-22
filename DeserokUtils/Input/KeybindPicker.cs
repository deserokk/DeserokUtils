using System;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;

using DeserokUtils.UI;

namespace DeserokUtils.Input;

internal static class KeybindPicker {
	private static string? capturing;

	private static readonly VirtualKey[] Ignored = [
		VirtualKey.NO_KEY, VirtualKey.CONTROL, VirtualKey.MENU, VirtualKey.SHIFT,
		VirtualKey.LCONTROL, VirtualKey.RCONTROL, VirtualKey.LMENU, VirtualKey.RMENU,
		VirtualKey.LSHIFT, VirtualKey.RSHIFT, VirtualKey.LBUTTON, VirtualKey.RBUTTON,
	];

	public static bool Draw(string id, Keybind bind, bool repeats = true) {
		var changed = false;
		var active = capturing == id;
		var s = Chrome.Scale;

		if (active) {
			if (Chrome.NeonButton($"Press a key...##{id}_listen", Neon.Accent, primary: true))
				capturing = null;
			ImGui.SameLine(0f, 8f * s);
			if (Chrome.NeonButton($"Cancel##{id}_cancel", Neon.Dim))
				capturing = null;

			foreach (var key in Plugin.Keys.GetValidVirtualKeys()) {
				if (Ignored.Contains(key) || !Plugin.Keys[key])
					continue;

				if (key == VirtualKey.ESCAPE) {
					bind.Key = VirtualKey.NO_KEY;
					bind.Ctrl = bind.Alt = bind.Shift = false;
				}
				else {
					bind.Key = key;
					bind.Ctrl = Plugin.Keys[VirtualKey.CONTROL];
					bind.Alt = Plugin.Keys[VirtualKey.MENU];
					bind.Shift = Plugin.Keys[VirtualKey.SHIFT];
				}

				capturing = null;
				changed = true;
				break;
			}
		}
		else {
			var label = bind.IsBound ? bind.ToString() : "Unbound";
			if (Chrome.NeonButton($"{label}##{id}_set", bind.IsBound ? Neon.Accent : Neon.Dim))
				capturing = id;
			ImGui.SameLine(0f, 8f * s);
			ImGui.AlignTextToFramePadding();
			ImGui.TextDisabled("Click to bind (Esc clears)");
		}

		if (!bind.IsBound || !repeats)
			return changed;

		var seconds = Math.Max(50, bind.RepeatMs) / 1000f;
		ImGui.SetNextItemWidth(180f * s);
		if (ImGui.SliderFloat($"Hold repeat##{id}_rep", ref seconds, 0.05f, 3f, "%.2f s"))
			bind.RepeatMs = (int)Math.Round(seconds * 1000f);
		if (ImGui.IsItemDeactivatedAfterEdit())
			changed = true;

		return changed;
	}
}
