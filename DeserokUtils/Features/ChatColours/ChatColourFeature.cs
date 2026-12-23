using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface;

using DeserokUtils.UI;

namespace DeserokUtils.Features.ChatColours;

internal sealed class ChatColourFeature: IDisposable {
	public string TabTitle => "Chat colours";

	public string Summary => "Colours player names in chat, and gives the same person the same colour every time.";

	private DateTime lastReArm = DateTime.MinValue;

	private static bool chatTwoCached;

	private static long chatTwoCheckedAt;

	private static bool ChatTwoLoaded {
		get {
			var now = Environment.TickCount64;
			if (now - chatTwoCheckedAt < 1000)
				return chatTwoCached;

			chatTwoCheckedAt = now;
			chatTwoCached = Plugin.PluginInterface.InstalledPlugins
				.Any(p => p.IsLoaded && string.Equals(p.InternalName, "ChatTwo", StringComparison.Ordinal));

			return chatTwoCached;
		}
	}

	private static readonly TimeSpan ReArmEvery = TimeSpan.FromSeconds(30);

	public ChatColourFeature() {
		Plugin.Chat.CheckMessageHandled += this.OnChatMessage;

		Plugin.RegisterSub("chatsniff", $"log how chat names are built, for {(int)SniffFor.TotalMinutes} minutes",
			(_, _) => this.ArmSniff());
	}

	private DateTime sniffUntil = DateTime.MinValue;
	private int sniffed;
	private const int SniffCap = 2000;
	private static readonly TimeSpan SniffFor = TimeSpan.FromMinutes(10);

	private void ArmSniff() {
		this.sniffUntil = DateTime.UtcNow + SniffFor;
		this.sniffed = 0;
		SniffLog.Mark("CHAT SNIFF ARMED");
		Plugin.Chat.Print($"[DeserokUtils] logging how chat names are built for {(int)SniffFor.TotalMinutes} minutes, to sniff.log.");
	}

	private void DisarmSniff(string why) {
		if (this.sniffUntil == DateTime.MinValue)
			return;

		this.sniffUntil = DateTime.MinValue;
		SniffLog.Mark($"CHAT SNIFF STOPPED ({why}) - {this.sniffed} line(s)");
		Plugin.Chat.Print($"[DeserokUtils] chat sniff stopped ({why}), {this.sniffed} line(s) in sniff.log.");
	}

	public void Dispose() => Plugin.Chat.CheckMessageHandled -= this.OnChatMessage;

	private void KeepLast() {
		var now = DateTime.UtcNow;
		if (now - this.lastReArm < ReArmEvery)
			return;

		this.lastReArm = now;

		Plugin.Chat.CheckMessageHandled -= this.OnChatMessage;
		Plugin.Chat.CheckMessageHandled += this.OnChatMessage;
	}

	private void OnChatMessage(IHandleableChatMessage message) {
		if (!Plugin.Config.ChatColours)
			return;

		try {

			var sniffing = DateTime.UtcNow < this.sniffUntil
				&& message.Sender.Payloads.Any(p => p is PlayerPayload);

			if (!sniffing && this.sniffUntil != DateTime.MinValue && DateTime.UtcNow >= this.sniffUntil)
				this.DisarmSniff("time up");

			var before = sniffing ? Shape(message.Sender) : null;

			if (Recolour(message.Sender) is { } sender)
				message.Sender = sender;

			if (Recolour(message.Message) is { } body)
				message.Message = body;

			if (before is not null) {
				SniffLog.Write($"chat {message.LogKind}: in  = {before}");
				SniffLog.Write($"chat {message.LogKind}: out = {Shape(message.Sender)}");

				if (++this.sniffed >= SniffCap)
					this.DisarmSniff("line cap");
			}

			this.KeepLast();
		}
		catch (Exception ex) {

			Plugin.Log.Error(ex, "ChatColours: rebuilding a line failed.");
		}
	}

	private static string Shape(SeString s) => s.Payloads.Count == 0
		? "(none)"
		: string.Join(" ", s.Payloads.Select(p => p switch {
			PlayerPayload pp => $"Player<{pp.PlayerName}@{pp.World.ValueNullable?.Name.ExtractText() ?? "-"}>",
			TextPayload t => $"Text<{t.Text}>",
			UIForegroundPayload f => $"Fg<{f.ColorKey}>",
			_ => p.GetType().Name.Replace("Payload", string.Empty),
		}));

	private static SeString? Recolour(SeString source) {

		bool ownEnabled = Plugin.Config.ChatColourOwnName;
		if (ownEnabled)
			RefreshLocal();

		bool candidate = false;
		foreach (var p in source.Payloads) {
			if (p is PlayerPayload) {
				candidate = true;
				break;
			}
			if (ownEnabled && p is TextPayload tp && tp.Text is not null
				&& localName.Length > 0
				&& tp.Text.AsSpan().Trim().Equals(localName.AsSpan(), StringComparison.Ordinal)) {
				candidate = true;
				break;
			}
		}

		if (!candidate)
			return null;

		var payloads = new List<Payload>(source.Payloads.Count + 8);

		var pending = new List<Payload>(8);

		PlayerPayload? player = null;
		var touched = false;

		void Flush() {
			payloads.AddRange(pending);
			pending.Clear();
			player = null;
		}

		foreach (var payload in source.Payloads) {
			if (payload is PlayerPayload found) {
				Flush();
				player = found;
				pending.Add(payload);
				continue;
			}

			if (player is null) {

				if (Plugin.Config.ChatColourOwnName
					&& payload is TextPayload own
					&& own.Text is not null
					&& IsLocalPlayerName(own.Text.Trim())) {

					payloads.Add(new UIForegroundPayload(OwnColour(own.Text.Trim())));
					payloads.Add(payload);
					payloads.Add(new UIForegroundPayload(0));
					touched = true;
					continue;
				}

				payloads.Add(payload);
				continue;
			}

			if (payload.Equals(RawPayload.LinkTerminator)) {
				pending.Add(payload);
				Flush();
				continue;
			}

			if (payload is not TextPayload text || text.Text is null || text.Text.Length == 0) {
				pending.Add(payload);
				continue;
			}

			int nameAt = text.Text.IndexOf(player.PlayerName, StringComparison.Ordinal);
			var isName = nameAt >= 0 || text.Text.Trim().Contains(' ');

			if (!isName) {
				pending.Add(payload);
				continue;
			}

			if (ColourFor(player.PlayerName, WorldOf(player)) is not { } colour) {

				pending.Add(payload);
				Flush();
				continue;
			}

			if (ChatTwoLoaded) {

				payloads.AddRange(pending);
				pending.Clear();
				if (nameAt > 0)
					payloads.Add(new TextPayload(text.Text[..nameAt]));
				payloads.Add(new UIForegroundPayload(colour));
				payloads.Add(nameAt > 0 ? new TextPayload(text.Text[nameAt..]) : payload);
				payloads.Add(new UIForegroundPayload(0));
			} else {

				payloads.Add(new UIForegroundPayload(colour));
				payloads.AddRange(pending);
				pending.Clear();
				payloads.Add(payload);
				payloads.Add(new UIForegroundPayload(0));
			}

			touched = true;
			player = null;
		}

		Flush();

		return touched ? new SeString(payloads) : null;
	}

	private static ushort? ColourFor(string name, string world, bool auto = false) {
		var nameSpan = name.AsSpan();
		var worldSpan = world.AsSpan();
		foreach (var over in Plugin.Config.ChatColourOverrides) {
			if (!over.Who.AsSpan().Trim().Equals(nameSpan, StringComparison.OrdinalIgnoreCase))
				continue;

			if (over.Colour == 0)
				continue;

			var wanted = over.World.AsSpan().Trim();
			if (wanted.Length == 0 || wanted.Equals(worldSpan, StringComparison.OrdinalIgnoreCase))
				return over.Colour;
		}

		if (Plugin.Config.ChatColoursOnlyKnown && !auto)
			return null;

		unchecked {
			var hash = 2166136261u;
			foreach (var c in name)
				hash = (hash ^ c) * 16777619u;

			return ChatPalette.KeyFor((int)(hash % (uint)Math.Max(1, ChatPalette.Colours.Count)));
		}
	}

	private static ushort OwnColour(string name)
		=> Plugin.Config.ChatColourOwnCustom && Plugin.Config.ChatColourOwnKey != 0
			? Plugin.Config.ChatColourOwnKey
			: AutoOwnColour(name);

	private static ushort AutoOwnColour(string name)
		=> ColourFor(name, LocalWorld(), auto: true) ?? ChatPalette.KeyFor(0);

	private static HashSet<string>? worldNames;

	private static bool IsKnownWorld(string world) {
		var typed = world.Trim();
		if (typed.Length == 0)
			return true;

		if (worldNames is null) {
			worldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.World>();
			if (sheet is not null) {
				foreach (var row in sheet) {

					if (!row.IsPublic)
						continue;
					var name = row.Name.ExtractText();
					if (name.Length > 0)
						worldNames.Add(name);
				}
			}
		}

		return worldNames.Count == 0 || worldNames.Contains(typed);
	}

	private static bool IsLocalPlayerName(string text) {
		RefreshLocal();
		return localName.Length > 0 && string.Equals(text, localName, StringComparison.Ordinal);
	}

	private static string LocalWorld() {
		RefreshLocal();
		return localWorld;
	}

	private static uint localEntity;
	private static ulong localContent;
	private static string localName = string.Empty;
	private static string localWorld = string.Empty;

	private static unsafe void RefreshLocal() {
		var lp = Plugin.Objects.LocalPlayer;
		if (lp is null) {
			localEntity = 0;
			localContent = 0;
			localName = string.Empty;
			localWorld = string.Empty;
			return;
		}

		var state = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
		ulong content = state is null ? 0ul : state->ContentId;
		if (lp.EntityId == localEntity && content == localContent && localName.Length > 0 && localWorld.Length > 0)
			return;

		localEntity = lp.EntityId;
		localContent = content;
		localName = lp.Name.TextValue ?? string.Empty;
		localWorld = lp.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
	}

	private static readonly Dictionary<uint, string> WorldNames = new();

	private static string WorldOf(PlayerPayload player) {
		var id = player.World.RowId;
		if (!WorldNames.TryGetValue(id, out var named)) {
			named = player.World.ValueNullable?.Name.ExtractText() ?? string.Empty;
			WorldNames[id] = named;
		}

		if (named.Length > 0)
			return named;

		return LocalWorld();
	}

	public void DrawTab() {
		var overrides = Plugin.Config.ChatColourOverrides;
		float s = Chrome.Scale;
		float avail = ImGui.GetContentRegionAvail().X;
		float pillBox = ImGui.GetFrameHeight();

		var only = Plugin.Config.ChatColoursOnlyKnown;
		if (Chrome.ToggleRow("##cc_only", "Only colour the people listed below", ref only)) {
			Plugin.Config.ChatColoursOnlyKnown = only;
			Plugin.Config.Save();
		}

		var own = Plugin.Config.ChatColourOwnName;
		if (Chrome.ToggleRow("##cc_own", "Colour my own name too", ref own)) {
			Plugin.Config.ChatColourOwnName = own;
			Plugin.Config.Save();
		}

		ImGui.SameLine(0f, 12f * s);
		var custom = Plugin.Config.ChatColourOwnCustom;
		if (ImGui.Checkbox("custom##ccowncustom", ref custom)) {
			Plugin.Config.ChatColourOwnCustom = custom;
			Plugin.Config.Save();
		}

		ImGui.SameLine();
		RefreshLocal();
		var shown = Plugin.Config.ChatColourOwnKey != 0 ? Plugin.Config.ChatColourOwnKey : AutoOwnColour(localName);
		if (Swatch("##ccown", shown, out var mine)) {
			Plugin.Config.ChatColourOwnKey = mine;
			Plugin.Config.ChatColourOwnCustom = true;
			Plugin.Config.Save();
		}

		ImGui.Spacing();
		Chrome.Rule(ImGui.GetCursorScreenPos(), avail);
		ImGui.Dummy(new Vector2(0f, 6f * s));
		Chrome.SectionLabel("Overrides");

		ImGui.TextDisabled(only
			? "Everyone else uses vanilla chat colour. Leave world blank to match any world."
			: "Everyone gets an automatic colour. Click any swatch to pick from the game's chat palette.");
		ImGui.Spacing();

		var remove = -1;
		for (var i = 0; i < overrides.Count; i++) {
			var entry = overrides[i];

			ImGui.SetNextItemWidth(180f * s);
			var who = entry.Who;
			if (ImGui.InputTextWithHint($"##ccw{i}", "First Last", ref who, 48)) {
				entry.Who = who;
				Plugin.Config.Save();
			}

			ImGui.SameLine();
			ImGui.SetNextItemWidth(115f * s);
			var world = entry.World;
			if (ImGui.InputTextWithHint($"##ccworld{i}", "world (optional)", ref world, 32)) {
				entry.World = world;
				Plugin.Config.Save();
			}

			ImGui.SameLine();
			if (Swatch($"##ccc{i}", entry.Colour, out var picked)) {
				entry.Colour = picked;
				Plugin.Config.Save();
			}

			ImGui.SameLine();
			if (Chrome.IconPill($"##ccd{i}", FontAwesomeIcon.Times, pillBox, Neon.Red, subtle: true))
				remove = i;
			if (ImGui.IsItemHovered())
				ImGui.SetTooltip("Remove");

			if (entry.Colour == 0) {
				ImGui.SameLine();
				ImGui.TextColored(Neon.Amber, "(no colour)");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip("Pick a colour, or this row does nothing.");
			}

			if (!IsKnownWorld(entry.World)) {
				ImGui.SameLine();
				ImGui.TextColored(Neon.Red, "(unknown world)");
				if (ImGui.IsItemHovered())
					ImGui.SetTooltip(
						"No world by that name. This row will never match. Leave it blank to match anyone with this name.");
			}
		}

		if (remove >= 0) {
			overrides.RemoveAt(remove);
			Plugin.Config.Save();
		}

		ImGui.Spacing();
		if (Chrome.NeonButton("+ Add Person##cc", Neon.Accent)) {
			overrides.Add(new ChatColourOverride { Colour = ChatPalette.KeyFor(overrides.Count) });
			Plugin.Config.Save();
		}
	}

	private static bool Swatch(string id, ushort current, out ushort picked) {
		picked = current;
		float s = Chrome.Scale;
		float box = ImGui.GetFrameHeight();

		var currentRgb = ChatPalette.RgbFor(current);
		if (ImGui.ColorButton($"{id}_btn", new Vector4(currentRgb, 1f),
				ImGuiColorEditFlags.NoTooltip, new Vector2(box, box)))
			ImGui.OpenPopup($"{id}_pal");

		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(current == 0 ? "Pick a chat colour" : $"Chat colour #{current} (click to change)");

		bool changed = false;
		if (ImGui.BeginPopup($"{id}_pal")) {
			float cell = MathF.Round(24f * s);
			var cellSize = new Vector2(cell, cell);
			const int cols = 12;

			var all = ChatPalette.Every;
			ImGui.TextDisabled($"Game chat colours ({all.Count})");
			ImGui.Spacing();

			for (var i = 0; i < all.Count; i++) {
				if (i % cols != 0)
					ImGui.SameLine(0f, 3f * s);

				var (key, rgb) = all[i];
				bool isSelected = key == current;

				if (isSelected)
					ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, MathF.Max(2f, 2f * s));

				if (ImGui.ColorButton($"{id}_e{key}", new Vector4(rgb, 1f),
						ImGuiColorEditFlags.NoTooltip, cellSize)) {
					picked = key;
					changed = true;
					ImGui.CloseCurrentPopup();
				}

				if (isSelected)
					ImGui.PopStyleVar();

				if (ImGui.IsItemHovered())
					ImGui.SetTooltip($"UIColor #{key}");
			}

			ImGui.EndPopup();
		}

		return changed;
	}

	public void DrawDiagnostics() {
		var colours = ChatPalette.Colours;
		var every = ChatPalette.Every;
		DiagLog.Line($"auto palette: {colours.Count} distinct colours ({every.Count} total readable in UIColor)");

		float cell = MathF.Round(22f * Chrome.Scale);
		var cellSize = new Vector2(cell, cell);
		for (var i = 0; i < colours.Count; i++) {
			if (i % 12 != 0) ImGui.SameLine(0f, 3f * Chrome.Scale);
			var (key, rgb) = colours[i];
			ImGui.ColorButton($"##pal{key}", new Vector4(rgb, 1f), ImGuiColorEditFlags.None, cellSize);
		}
	}
}
