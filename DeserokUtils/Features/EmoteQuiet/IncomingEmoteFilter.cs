using System;
using System.Collections.Generic;
using System.Linq;

using Dalamud.Game.Chat;
using Dalamud.Game.Text;

namespace DeserokUtils.Features.EmoteQuiet;

internal sealed class IncomingEmoteFilter: IDisposable {

	private readonly Dictionary<string, DateTime> lastShown = new();
	private readonly List<string> staleScratch = new();

	private bool subscribed;

	public int SuppressedCount { get; private set; }

	private const int SweepThreshold = 512;

	public void Sync() {
		bool wanted = Plugin.Config.EmoteQuietIncomingEnabled;
		if (wanted && !this.subscribed) {
			Plugin.Chat.ChatMessage += this.OnChatMessage;
			this.subscribed = true;
		}
		else if (!wanted && this.subscribed) {
			Plugin.Chat.ChatMessage -= this.OnChatMessage;
			this.subscribed = false;
		}
	}

	public void Reset() {
		this.lastShown.Clear();
		this.SuppressedCount = 0;
	}

	public IEnumerable<(string Key, TimeSpan Remaining)> ActiveWindows() {
		TimeSpan window = Window();
		DateTime now = DateTime.UtcNow;
		foreach (var (key, when) in this.lastShown) {
			TimeSpan left = window - (now - when);
			if (left > TimeSpan.Zero)
				yield return (key, left);
		}
	}

	public int ActiveWindowCount() {
		TimeSpan window = Window();
		DateTime now = DateTime.UtcNow;
		int count = 0;
		foreach (var when in this.lastShown.Values) {
			if (now - when < window)
				count++;
		}
		return count;
	}

	private static TimeSpan Window() =>
		TimeSpan.FromSeconds(Math.Max(1, Plugin.Config.EmoteQuietWindowSeconds));

	private void OnChatMessage(IHandleableChatMessage message) {
		try {

			if (message.LogKind is not (XivChatType.StandardEmote or XivChatType.CustomEmote))
				return;

			string sender = message.Sender.TextValue;
			string body = message.Message.TextValue;
			if (body.Length == 0)
				return;

			string key = sender + "\0" + body;
			DateTime now = DateTime.UtcNow;

			if (this.lastShown.TryGetValue(key, out DateTime last) && now - last < Window()) {
				this.SuppressedCount++;

				if (Plugin.Verbose)
					Plugin.Diag($"EmoteQuiet: hid a repeat from {(sender.Length > 0 ? sender : "someone")} "
						+ $"({(now - last).TotalSeconds:0.#}s since the last one)");
				message.PreventOriginal();
				return;
			}

			this.lastShown[key] = now;

			if (this.lastShown.Count >= SweepThreshold && (now >= this.nextSweep || Window() < this.sweptWindow))
				this.Sweep(now);
		}
		catch (Exception ex) {

			Plugin.Log.Error(ex, "EmoteQuiet: incoming filter threw; the message was left alone.");
		}
	}

	private DateTime nextSweep = DateTime.MinValue;

	private TimeSpan sweptWindow;

	private void Sweep(DateTime now) {
		TimeSpan window = Window();
		this.staleScratch.Clear();
		foreach (var (key, when) in this.lastShown) {
			if (now - when >= window)
				this.staleScratch.Add(key);
		}
		foreach (string key in this.staleScratch)
			this.lastShown.Remove(key);

		DateTime oldest = DateTime.MaxValue;
		foreach (var when in this.lastShown.Values) {
			if (when < oldest)
				oldest = when;
		}
		this.nextSweep = oldest == DateTime.MaxValue ? DateTime.MinValue : oldest + window;
		this.sweptWindow = window;

		if (Plugin.Verbose)
			Plugin.Diag($"EmoteQuiet: swept {this.staleScratch.Count} expired entries, {this.lastShown.Count} remain.");
	}

	public void Dispose() {
		if (this.subscribed)
			Plugin.Chat.ChatMessage -= this.OnChatMessage;
		this.subscribed = false;
	}
}
