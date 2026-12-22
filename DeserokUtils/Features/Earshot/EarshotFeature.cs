using System;
using System.Collections.Generic;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

using DeserokUtils.Features.ChatColours;
using DeserokUtils.Features.Fanfare.Notify;
using DeserokUtils.UI;

using FFXIVClientStructs.FFXIV.Client.UI;

namespace DeserokUtils.Features.Earshot;

internal sealed class EarshotFeature: IDisposable {
	public string TabTitle => "Earshot";

	public string Summary => "Marks your name in chat and plays a sound when somebody says it.";

	private static readonly HashSet<XivChatType> Channels = [
		XivChatType.Say, XivChatType.Shout, XivChatType.Yell,
		XivChatType.Party, XivChatType.CrossParty, XivChatType.Alliance,
		XivChatType.FreeCompany, XivChatType.NoviceNetwork, XivChatType.PvPTeam,
		XivChatType.Ls1, XivChatType.Ls2, XivChatType.Ls3, XivChatType.Ls4,
		XivChatType.Ls5, XivChatType.Ls6, XivChatType.Ls7, XivChatType.Ls8,
		XivChatType.CrossLinkShell1, XivChatType.CrossLinkShell2, XivChatType.CrossLinkShell3,
		XivChatType.CrossLinkShell4, XivChatType.CrossLinkShell5, XivChatType.CrossLinkShell6,
		XivChatType.CrossLinkShell7, XivChatType.CrossLinkShell8,
	];

	internal const string BuiltInBell = "Sounds/earshot-bell.wav";
	internal const string BuiltInSoft = "Sounds/earshot-soft.wav";
	internal const string BuiltInWhisper = "Sounds/earshot-whisper.wav";
	internal const string BuiltInBrush = "Sounds/earshot-brush.wav";
	internal const string BuiltInMarimba = "Sounds/earshot-marimba.wav";

	private static readonly (string Label, string Path)[] BuiltInSounds = {
		("Whisper (soft chhh)", BuiltInWhisper),
		("Brush (light shimmer)", BuiltInBrush),
		("Marimba (warm double-tap)", BuiltInMarimba),
		("Soft", BuiltInSoft),
		("Bell", BuiltInBell),
	};

	private string LabelForSound(string path) {
		if (string.IsNullOrWhiteSpace(path))
			return "The game's own";
		foreach (var (label, p) in BuiltInSounds) {
			if (string.Equals(path, p, StringComparison.OrdinalIgnoreCase))
				return label;
		}
		return this.library.DisplayName(path);
	}

	private readonly SoundPlayer sound = new();
	private readonly SoundLibrary library;

	private DateTime lastSound = DateTime.MinValue;

	public EarshotFeature() {

		this.library = new SoundLibrary();
		Plugin.Chat.ChatMessage += this.OnChatMessage;
	}

	public void Dispose() {
		Plugin.Chat.ChatMessage -= this.OnChatMessage;
		this.sound.Dispose();
	}

	private void OnChatMessage(IHandleableChatMessage message) {
		if (!Plugin.Config.EarshotEnabled)
			return;

		try {
			if (!Channels.Contains(message.LogKind))
				return;

			var me = Plugin.Objects.LocalPlayer?.Name.TextValue ?? string.Empty;
			if (me.Length > 0 && message.Sender.TextValue.Contains(me, StringComparison.Ordinal))
				return;

			var triggers = this.Triggers(me);
			if (triggers.Count == 0)
				return;

			if (Highlight(message.Message, triggers) is not { } marked)
				return;

			message.Message = marked;

			if (DateTime.UtcNow - this.lastSound < TimeSpan.FromSeconds(Plugin.Config.EarshotCooldown))
				return;

			this.lastSound = DateTime.UtcNow;
			this.PlayAlert();
		}
		catch (Exception ex) {

			Plugin.Log.Error(ex, "Earshot: checking a line failed.");
		}
	}

	private void PlayAlert() {
		var path = Plugin.Config.EarshotSoundPath;

		if (!string.IsNullOrWhiteSpace(path))
			this.sound.Play(this.library.Resolve(path), Plugin.Config.EarshotVolume);
		else
			UIGlobals.PlayChatSoundEffect((uint)Math.Clamp(Plugin.Config.EarshotSound, 1, 16));
	}

	private List<string> triggerCache = new(0);
	private string cachedFull = string.Empty;
	private string cachedCustom = string.Empty;
	private bool cachedFirst, cachedLast, cachedWhole;
	private bool triggersBuilt;

	private List<string> Triggers(string full) {
		var cfg = Plugin.Config;
		if (this.triggersBuilt
			&& cfg.EarshotFirstName == this.cachedFirst
			&& cfg.EarshotLastName == this.cachedLast
			&& cfg.EarshotFullName == this.cachedWhole
			&& string.Equals(full, this.cachedFull, StringComparison.Ordinal)
			&& string.Equals(cfg.EarshotCustom, this.cachedCustom, StringComparison.Ordinal))
			return this.triggerCache;

		this.triggersBuilt = true;
		this.cachedFirst = cfg.EarshotFirstName;
		this.cachedLast = cfg.EarshotLastName;
		this.cachedWhole = cfg.EarshotFullName;
		this.cachedFull = full;
		this.cachedCustom = cfg.EarshotCustom;

		var list = new List<string>(4);
		var parts = full.Split(' ', StringSplitOptions.RemoveEmptyEntries);

		if (Plugin.Config.EarshotFirstName && parts.Length > 0)
			list.Add(parts[0]);

		if (Plugin.Config.EarshotLastName && parts.Length > 1)
			list.Add(parts[^1]);

		if (Plugin.Config.EarshotFullName && parts.Length > 1)
			list.Add(full);

		foreach (var entry in Plugin.Config.EarshotCustom.Split(',')) {
			var trimmed = entry.Trim();
			if (trimmed.Length > 0)
				list.Add(trimmed);
		}

		this.triggerCache = list;
		return list;
	}

	private static SeString? Highlight(SeString source, List<string> triggers) {
		bool anyMatch = false;
		foreach (var payload in source.Payloads) {
			if (payload is TextPayload tp && tp.Text is { Length: > 0 } && FirstMatch(tp.Text, 0, triggers, out _) >= 0) {
				anyMatch = true;
				break;
			}
		}
		if (!anyMatch)
			return null;

		var payloads = new List<Payload>(source.Payloads.Count + 8);
		var touched = false;
		var key = Plugin.Config.EarshotHighlight;
		if (key == 0)
			key = ChatPalette.KeyFor(0);

		foreach (var payload in source.Payloads) {
			if (payload is not TextPayload text || text.Text is null || text.Text.Length == 0) {
				payloads.Add(payload);
				continue;
			}

			var body = text.Text;
			var at = 0;

			while (at < body.Length) {
				var found = FirstMatch(body, at, triggers, out var length);
				if (found < 0)
					break;

				if (found > at)
					payloads.Add(new TextPayload(body[at..found]));

				payloads.Add(new UIForegroundPayload(key));
				payloads.Add(new UIGlowPayload(key));
				payloads.Add(new TextPayload(body.Substring(found, length)));
				payloads.Add(UIGlowPayload.UIGlowOff);
				payloads.Add(new UIForegroundPayload(0));

				at = found + length;
				touched = true;
			}

			if (at == 0)
				payloads.Add(payload);
			else if (at < body.Length)
				payloads.Add(new TextPayload(body[at..]));
		}

		return touched ? new SeString(payloads) : null;
	}

	private static int FirstMatch(string body, int from, List<string> triggers, out int length) {
		var best = -1;
		length = 0;

		foreach (var trigger in triggers) {
			var at = IndexOfWord(body, trigger, from);
			if (at < 0)
				continue;

			if (best < 0 || at < best || (at == best && trigger.Length > length)) {
				best = at;
				length = trigger.Length;
			}
		}

		return best;
	}

	private static int IndexOfWord(string haystack, string needle, int from) {
		if (needle.Length == 0 || from >= haystack.Length)
			return -1;

		var at = from;
		while (at <= haystack.Length - needle.Length) {
			var found = haystack.IndexOf(needle, at, StringComparison.OrdinalIgnoreCase);
			if (found < 0)
				return -1;

			var before = found == 0 || !char.IsLetterOrDigit(haystack[found - 1]);
			var afterAt = found + needle.Length;
			var after = afterAt >= haystack.Length || !char.IsLetterOrDigit(haystack[afterAt]);

			if (before && after)
				return found;

			at = found + 1;
		}

		return -1;
	}

	public void DrawTab() {
		var changed = false;
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;

		var full = Plugin.Objects.LocalPlayer?.Name.TextValue ?? string.Empty;
		int space = full.IndexOf(' ');
		string firstPart = space > 0 ? full[..space] : full;
		string lastPart = space > 0 ? full[(space + 1)..].TrimStart() : string.Empty;

		Chrome.SectionLabel("Listen for");
		var first = Plugin.Config.EarshotFirstName;
		if (Chrome.ToggleRow("##es_first", firstPart.Length > 0 ? $"\"{firstPart}\"" : "First name", ref first)) {
			Plugin.Config.EarshotFirstName = first;
			changed = true;
		}
		ImGui.SameLine(0f, 18f * s);
		var last = Plugin.Config.EarshotLastName;
		if (Chrome.ToggleRow("##es_last", lastPart.Length > 0 ? $"\"{lastPart}\"" : "Last name", ref last)) {
			Plugin.Config.EarshotLastName = last;
			changed = true;
		}
		ImGui.SameLine(0f, 18f * s);
		var whole = Plugin.Config.EarshotFullName;
		if (Chrome.ToggleRow("##es_full", lastPart.Length > 0 ? $"\"{full}\"" : "Full name", ref whole)) {
			Plugin.Config.EarshotFullName = whole;
			changed = true;
		}

		if (!first && !last && whole)
			ImGui.TextDisabled("Only your full name will set this off.");

		ImGui.Spacing();
		ImGui.TextDisabled("Custom words or phrases (comma-separated)");
		var custom = Plugin.Config.EarshotCustom;
		ImGui.SetNextItemWidth(avail);
		if (ImGui.InputTextWithHint("##es_custom", "nickname, another name", ref custom, 256)) {
			Plugin.Config.EarshotCustom = custom;
			changed = true;
		}

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Sound");

		var path = Plugin.Config.EarshotSoundPath;
		float half = MathF.Max(140f * s, (avail - 12f * s) * 0.5f);

		ImGui.BeginGroup();
		ImGui.TextDisabled("Alert sound");
		ImGui.SetNextItemWidth(half);
		if (ImGui.BeginCombo("##es_sound", this.LabelForSound(path))) {
			foreach (var (label, soundPath) in BuiltInSounds) {
				if (ImGui.Selectable(label, string.Equals(path, soundPath, StringComparison.OrdinalIgnoreCase))) {
					Plugin.Config.EarshotSoundPath = soundPath;
					this.sound.ForgetFailures();
					changed = true;
				}
			}

			if (ImGui.Selectable("The game's own", string.IsNullOrWhiteSpace(path))) {
				Plugin.Config.EarshotSoundPath = string.Empty;
				changed = true;
			}

			foreach (var entry in this.library.Entries) {
				if (!entry.Personal)
					continue;

				if (ImGui.Selectable(entry.Name, string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))) {
					Plugin.Config.EarshotSoundPath = entry.Path;
					this.sound.ForgetFailures();
					changed = true;
				}
			}

			ImGui.EndCombo();
		}
		ImGui.EndGroup();

		ImGui.SameLine(0f, 12f * s);
		ImGui.BeginGroup();
		if (string.IsNullOrWhiteSpace(path)) {
			ImGui.TextDisabled("Chat sound (1-16)");
			var which = Plugin.Config.EarshotSound;
			ImGui.SetNextItemWidth(half);
			if (ImGui.SliderInt("##earshot_which", ref which, 1, 16))
				Plugin.Config.EarshotSound = which;
			if (ImGui.IsItemDeactivatedAfterEdit())
				changed = true;
		} else {
			ImGui.TextDisabled("Volume");
			var volume = Plugin.Config.EarshotVolume;
			ImGui.SetNextItemWidth(half);
			if (ImGui.SliderFloat("##earshot_vol", ref volume, 0f, 1f, "%.2f"))
				Plugin.Config.EarshotVolume = volume;
			if (ImGui.IsItemDeactivatedAfterEdit())
				changed = true;
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip("Plays outside the game's mixer, independent of FFXIV volume.");
		}
		ImGui.EndGroup();

		ImGui.Spacing();
		if (Chrome.NeonButton("Test##earshot", Neon.Accent))
			this.PlayAlert();

		ImGui.SameLine();
		if (Chrome.NeonButton("Open Sounds Folder##earshot", Neon.Dim)) {
			try {
				System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
					FileName = this.library.PersonalFolder,
					UseShellExecute = true,
				});
			} catch (Exception ex) {
				Plugin.Log.Error(ex, "Earshot: could not open the sounds folder");
			}
		}

		ImGui.SameLine();
		if (Chrome.NeonButton("Rescan##earshot", Neon.Dim))
			this.library.Rescan();

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Highlight");

		var key = Plugin.Config.EarshotHighlight;
		if (key == 0)
			key = ChatPalette.KeyFor(0);

		float box = ImGui.GetFrameHeight();
		var rgb = ChatPalette.RgbFor(key);
		if (ImGui.ColorButton("##earshotcol", new Vector4(rgb, 1f), ImGuiColorEditFlags.NoTooltip,
				new Vector2(box, box)))
			ImGui.OpenPopup("earshotcol_pop");

		if (ImGui.IsItemHovered())
			ImGui.SetTooltip($"UIColor #{key} (click to change)");

		if (ImGui.BeginPopup("earshotcol_pop")) {
			float cell = MathF.Round(24f * s);
			var cellSize = new Vector2(cell, cell);
			var colours = ChatPalette.Every;
			ImGui.TextDisabled($"Game chat colours ({colours.Count})");
			ImGui.Spacing();

			for (var i = 0; i < colours.Count; i++) {
				if (i % 12 != 0) ImGui.SameLine(0f, 3f * s);

				var (candidate, colour) = colours[i];
				if (ImGui.ColorButton($"##nac{candidate}", new Vector4(colour, 1f),
						ImGuiColorEditFlags.NoTooltip, cellSize)) {
					Plugin.Config.EarshotHighlight = candidate;
					changed = true;
					ImGui.CloseCurrentPopup();
				}
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip($"UIColor #{candidate}");
			}

			ImGui.EndPopup();
		}

		ImGui.SameLine();
		ImGui.AlignTextToFramePadding();
		ImGui.TextUnformatted("Mark colour");

		if (changed)
			Plugin.Config.Save();
	}
}
