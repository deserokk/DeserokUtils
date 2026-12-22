using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

using Newtonsoft.Json.Linq;

namespace DeserokUtils.Features.Fanfare.Notify;

internal sealed class Rarity {
	private const string ResourceName = "Fanfare.rarity.txt";
	private const string ApiEndpoint = "https://ffxivcollect.com/api/achievements?limit=5000";
	private const int MinValidRows = 3000;
	private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

	private static readonly HttpClient Http = CreateHttpClient();

	private sealed class Snapshot {
		public static readonly Snapshot Empty = new(
			new Dictionary<uint, float>(),
			new HashSet<uint>(),
			null,
			null,
			[]);

		public Dictionary<uint, float> Owned { get; }
		public HashSet<uint> TooNew { get; }
		public DateTime? NewUntil { get; }
		public DateTime? GeneratedDate { get; }
		public float[] Sorted { get; }

		public Snapshot(
			Dictionary<uint, float> owned,
			HashSet<uint> tooNew,
			DateTime? newUntil,
			DateTime? generatedDate,
			float[] sorted) {
			this.Owned = owned;
			this.TooNew = tooNew;
			this.NewUntil = newUntil;
			this.GeneratedDate = generatedDate;
			this.Sorted = sorted;
		}
	}

	private volatile Snapshot current = Snapshot.Empty;
	private volatile bool refreshing;
	private volatile string refreshStatus = string.Empty;
	private volatile bool refreshError;

	internal int Total => this.current.Owned.Count;
	internal bool Loaded => this.current.Owned.Count > 0;
	internal DateTime? GeneratedDate => this.current.GeneratedDate;
	internal bool Refreshing => this.refreshing;
	internal string RefreshStatus => this.refreshStatus;
	internal bool RefreshError => this.refreshError;

	internal int? AgeDays => this.current.GeneratedDate is DateTime d
		? Math.Max(0, (int)(DateTime.UtcNow.Date - d.Date).TotalDays)
		: null;

	internal bool IsStale => this.current.GeneratedDate is not DateTime d
		|| (DateTime.UtcNow.Date - d.Date) > StaleAfter;

	private static string CachePath
		=> Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "rarity.txt");

	private static HttpClient CreateHttpClient() {
		var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd("DeserokUtils/Fanfare");
		return client;
	}

	internal Rarity() {
		var embedded = LoadEmbedded();
		var cached = LoadLocalCache();

		Snapshot chosen;
		string source;
		if (cached is not null && (embedded is null
			|| (cached.GeneratedDate ?? DateTime.MinValue) >= (embedded.GeneratedDate ?? DateTime.MinValue))) {
			chosen = cached;
			source = "local cache";
		}
		else if (embedded is not null) {
			chosen = embedded;
			source = "bundled snapshot";
		}
		else {
			chosen = Snapshot.Empty;
			source = "none";
		}

		this.current = chosen;

		var dateNote = chosen.GeneratedDate is DateTime g ? $" (from {g:yyyy-MM-dd})" : string.Empty;
		var flagged = chosen.NewUntil is DateTime d
			? $", {chosen.TooNew.Count} too new until {d:yyyy-MM-dd}"
			: string.Empty;

		if (chosen.Owned.Count > 0)
			Plugin.Log.Information($"rarity: loaded {chosen.Owned.Count} achievements from {source}{dateNote}{flagged}.");
	}

	internal void BeginRefresh() {
		if (this.refreshing)
			return;

		this.refreshing = true;
		this.refreshError = false;
		this.refreshStatus = "Fetching from ffxivcollect.com...";

		_ = Task.Run(async () => {
			try {
				var json = await Http.GetStringAsync(ApiEndpoint).ConfigureAwait(false);
				var root = JObject.Parse(json);
				if (root["results"] is not JArray results || results.Count == 0) {
					this.SetError("No results returned by ffxivcollect.com.");
					return;
				}

				var entries = new List<(uint Id, float Percent)>(results.Count);
				foreach (var token in results) {
					var idToken = token["id"];
					var ownedToken = token["owned"];
					if (idToken is null || ownedToken is null)
						continue;

					var id = idToken.Value<uint>();
					var raw = ownedToken.Value<string>();
					if (string.IsNullOrWhiteSpace(raw))
						continue;

					var trimmed = raw.Replace("%", string.Empty, StringComparison.Ordinal).Trim();
					if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
						continue;

					entries.Add((id, pct));
				}

				if (entries.Count < MinValidRows) {
					this.SetError($"Only {entries.Count} rows parsed (expected {MinValidRows}+); keeping current data.");
					return;
				}

				entries.Sort((a, b) => a.Id.CompareTo(b.Id));

				var today = DateTime.UtcNow.Date;
				var sb = new StringBuilder(entries.Count * 16);
				sb.AppendLine("# Achievement rarity: percentage of tracked FFXIV Collect users who own each achievement.");
				sb.AppendLine("# Source: https://ffxivcollect.com (Raelys / skyborn-industries, MIT).");
				sb.AppendLine($"# Generated: {today:yyyy-MM-dd}");
				sb.AppendLine("# Format: <achievementId>:<percent>[:new]");
				foreach (var (id, pct) in entries) {
					sb.Append(id).Append(':').Append(pct.ToString(CultureInfo.InvariantCulture)).Append('\n');
				}

				var path = CachePath;
				var dir = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);

				var tmp = path + ".tmp";
				await File.WriteAllTextAsync(tmp, sb.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
				File.Move(tmp, path, overwrite: true);

				using var sr = new StringReader(sb.ToString());
				var fresh = Parse(sr);
				if (fresh.Owned.Count < MinValidRows) {
					this.SetError("Failed to parse refreshed snapshot.");
					return;
				}

				this.current = fresh;
				this.refreshError = false;
				this.refreshStatus = $"Updated {fresh.Owned.Count:N0} achievements ({today:yyyy-MM-dd}).";
				Plugin.Log.Information($"rarity: refreshed {fresh.Owned.Count} achievements from ffxivcollect.com.");
			}
			catch (Exception ex) {
				Plugin.Log.Error(ex, "rarity: refresh from ffxivcollect.com failed.");
				this.SetError($"Refresh failed: {ex.Message}");
			}
			finally {
				this.refreshing = false;
			}
		});
	}

	private void SetError(string message) {
		this.refreshError = true;
		this.refreshStatus = message;
	}

	private static Snapshot? LoadEmbedded() {
		try {
			using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
			if (stream is null) {
				Plugin.Log.Error($"rarity: embedded resource '{ResourceName}' not found.");
				return null;
			}

			using var reader = new StreamReader(stream);
			return Parse(reader);
		}
		catch (Exception ex) {
			Plugin.Log.Error(ex, "rarity: failed to load embedded snapshot.");
			return null;
		}
	}

	private static Snapshot? LoadLocalCache() {
		try {
			var path = CachePath;
			if (!File.Exists(path))
				return null;

			using var reader = new StreamReader(path);
			var snap = Parse(reader);
			return snap.Owned.Count >= MinValidRows ? snap : null;
		}
		catch (Exception ex) {
			Plugin.Log.Warning(ex, "rarity: could not load local cache; falling back to bundled snapshot.");
			return null;
		}
	}

	private static Snapshot Parse(TextReader reader) {
		var owned = new Dictionary<uint, float>(4096);
		var tooNew = new HashSet<uint>();
		var values = new List<float>(4096);
		DateTime? newUntil = null;
		DateTime? generatedDate = null;

		while (reader.ReadLine() is { } line) {
			if (line.Length == 0)
				continue;

			if (line[0] == '#') {
				const string untilMarker = "# NewUntil: ";
				if (line.StartsWith(untilMarker, StringComparison.Ordinal)
					&& DateTime.TryParseExact(
						line.AsSpan(untilMarker.Length, Math.Min(10, line.Length - untilMarker.Length)),
						"yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
						out var until)) {
					newUntil = until;
				}

				const string genMarker = "# Generated: ";
				if (line.StartsWith(genMarker, StringComparison.Ordinal)
					&& DateTime.TryParseExact(
						line.AsSpan(genMarker.Length, Math.Min(10, line.Length - genMarker.Length)),
						"yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
						out var gen)) {
					generatedDate = gen;
				}

				continue;
			}

			var split = line.IndexOf(':');
			if (split <= 0)
				continue;

			if (!uint.TryParse(line.AsSpan(0, split), out var id))
				continue;

			var rest = line.AsSpan(split + 1);
			var flag = rest.IndexOf(':');
			var isNew = false;
			if (flag >= 0) {
				isNew = rest[(flag + 1)..].Trim().SequenceEqual("new");
				rest = rest[..flag];
			}

			if (!float.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
				continue;

			owned[id] = percent;

			if (isNew) {
				tooNew.Add(id);
				continue;
			}

			values.Add(percent);
		}

		values.Sort();
		return new Snapshot(owned, tooNew, newUntil, generatedDate, values.ToArray());
	}

	internal float? PercentOwned(uint achievementId) {
		var snap = this.current;
		if (TooNew(snap, achievementId))
			return null;
		return snap.Owned.TryGetValue(achievementId, out var percent) ? percent : null;
	}

	internal bool TooNew(uint achievementId) => TooNew(this.current, achievementId);

	private static bool TooNew(Snapshot snap, uint achievementId)
		=> snap.NewUntil is DateTime until
			&& DateTime.UtcNow.Date < until
			&& snap.TooNew.Contains(achievementId);

	internal List<uint> IdsAtOrBelow(float threshold) {
		var snap = this.current;
		var ids = new List<uint>();
		foreach (var (id, percent) in snap.Owned) {
			if (percent <= threshold && !TooNew(snap, id))
				ids.Add(id);
		}

		return ids;
	}

	internal int CountAtOrBelow(float threshold) {
		var sorted = this.current.Sorted;
		if (sorted.Length == 0)
			return 0;

		int low = 0, high = sorted.Length;
		while (low < high) {
			var mid = (low + high) / 2;
			if (sorted[mid] <= threshold)
				low = mid + 1;
			else
				high = mid;
		}

		return low;
	}
}
