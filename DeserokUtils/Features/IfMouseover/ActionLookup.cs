using System;
using System.Collections.Generic;

namespace DeserokUtils.Features.IfMouseover;

internal static class ActionLookup {
	private sealed record Entry(uint Id, uint ClassJobId, uint ClassJobCategoryId);

	private static Dictionary<string, List<Entry>>? pveByName;
	private static Dictionary<string, List<Entry>>? pvpByName;

	private static void Build() {
		if (pveByName is not null)
			return;

		var pve = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
		var pvp = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);

		var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Action>();
		if (sheet is not null) {
			foreach (var row in sheet) {
				if (!row.IsPlayerAction)
					continue;
				string name = row.Name.ExtractText();
				if (name.Length == 0)
					continue;

				var map = row.IsPvP ? pvp : pve;
				if (!map.TryGetValue(name, out var list))
					map[name] = list = new List<Entry>();

				list.Add(new Entry(row.RowId, row.ClassJob.RowId, row.ClassJobCategory.RowId));
			}
		}

		pveByName = pve;
		pvpByName = pvp;
		Plugin.Log.Information($"IfMouseover: action name maps built, {pve.Count} non-PvP / {pvp.Count} PvP.");
	}

	public readonly record struct Resolved(uint Id, bool Pvp, bool Ambiguous);

	private static uint PickBestForCurrentJob(List<Entry> entries) {
		if (entries.Count == 1)
			return entries[0].Id;

		var jobId = Plugin.Objects.LocalPlayer?.ClassJob.RowId ?? 0;
		if (jobId != 0) {
			foreach (var e in entries) {
				if (e.ClassJobId == jobId)
					return e.Id;
			}
		}

		return entries[0].Id;
	}

	public static Resolved? Resolve(string name, bool preferPvp) {
		Build();
		name = name.Trim();

		bool inPvp = pvpByName!.TryGetValue(name, out var pvpList);
		bool inPve = pveByName!.TryGetValue(name, out var pveList);
		bool both = inPvp && inPve;

		if (preferPvp && inPvp)
			return new Resolved(PickBestForCurrentJob(pvpList!), true, both);
		if (!preferPvp && inPve)
			return new Resolved(PickBestForCurrentJob(pveList!), false, both);
		if (inPvp)
			return new Resolved(PickBestForCurrentJob(pvpList!), true, both);
		if (inPve)
			return new Resolved(PickBestForCurrentJob(pveList!), false, both);
		return null;
	}

	public static HashSet<uint> ResolveAllIds(string name) {
		Build();
		name = name.Trim();

		var ids = new HashSet<uint>();
		if (pveByName!.TryGetValue(name, out var pveList)) {
			foreach (var e in pveList)
				ids.Add(e.Id);
		}
		if (pvpByName!.TryGetValue(name, out var pvpList)) {
			foreach (var e in pvpList)
				ids.Add(e.Id);
		}

		return ids;
	}

	public static string? Suggest(string name) {
		Build();
		var names = new List<string>(pveByName!.Keys);
		names.AddRange(pvpByName!.Keys);
		return NameSuggest.Closest(name, names);
	}

	public static bool InPvp => Plugin.ClientState.IsPvP;

	private static readonly (string Verb, bool Pvp)[] Verbs = {
		("/pvpaction ", true),
		("/pvpac ", true),
		("/blueaction ", false),
		("/action ", false),
		("/ac ", false),
	};

	public readonly record struct ActionSpan(string Name, int Start, int Length, bool Quoted, bool PvpVerb);

	public static ActionSpan? ActionNameIn(string line) {
		foreach (var (verb, pvp) in Verbs) {
			int verbAt = line.IndexOf(verb, StringComparison.OrdinalIgnoreCase);
			if (verbAt < 0 || line[..verbAt].Trim().Length > 0)
				continue;

			int at = verbAt + verb.Length;
			while (at < line.Length && line[at] == ' ')
				at++;
			if (at >= line.Length)
				return null;

			if (line[at] is '"' or '\'') {
				char quote = line[at];
				int close = line.IndexOf(quote, at + 1);
				if (close <= at + 1)
					return null;
				return new ActionSpan(line[(at + 1)..close], at, close - at + 1, true, pvp);
			}

			int brace = line.IndexOf('{', at);
			int angle = line.IndexOf('<', at);
			int cut = brace >= 0 && angle >= 0 ? Math.Min(brace, angle) : Math.Max(brace, angle);
			int end = cut >= 0 ? cut : line.Length;
			string name = line[at..end].TrimEnd();
			return name.Length > 0 ? new ActionSpan(name, at, name.Length, false, pvp) : null;
		}

		return null;
	}
}
