using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace DeserokUtils.Features.ChatColours;

internal static class ChatPalette {

	private const float MinAutoDistSq = 0.13f * 0.13f;

	private static IReadOnlyList<(ushort Key, Vector3 Rgb)>? cached;
	private static IReadOnlyList<(ushort Key, Vector3 Rgb)>? everyCached;
	private static Dictionary<ushort, Vector3>? rgbByKey;

	public static IReadOnlyList<(ushort Key, Vector3 Rgb)> Colours => cached ??= Build();

	public static IReadOnlyList<(ushort Key, Vector3 Rgb)> Every => everyCached ??= BuildEvery();

	public static ushort KeyFor(int index) {
		var all = Colours;
		return all.Count == 0 ? (ushort)0 : all[((index % all.Count) + all.Count) % all.Count].Key;
	}

	public static Vector3 RgbFor(ushort key) {
		if (rgbByKey is null)
			_ = Every;

		return rgbByKey is not null && rgbByKey.TryGetValue(key, out var rgb) ? rgb : Vector3.One;
	}

	private static IReadOnlyList<(ushort, Vector3)> BuildEvery() {
		var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.UIColor>();
		if (sheet is null) {
			rgbByKey = new Dictionary<ushort, Vector3>();
			return Array.Empty<(ushort, Vector3)>();
		}

		var map = new Dictionary<ushort, Vector3>();
		var raw = new List<(ushort Key, Vector3 Rgb, float Hue, float Sat, float Lum)>();
		var seen = new HashSet<uint>();

		foreach (var row in sheet) {
			if (row.RowId > ushort.MaxValue)
				continue;

			var packed = row.Dark;
			var rgb = Unpack(packed);
			map[(ushort)row.RowId] = rgb;

			var lum = Luminance(rgb);
			if (lum < 0.30f)
				continue;

			if (!seen.Add(packed))
				continue;

			var max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
			var min = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
			var sat = max <= 0f ? 0f : (max - min) / max;
			raw.Add(((ushort)row.RowId, rgb, Hue(rgb, max, min), sat, lum));
		}

		rgbByKey = map;

		return raw
			.OrderBy(c => c.Sat < 0.12f ? 1 : 0)
			.ThenBy(c => c.Sat < 0.12f ? 0 : (int)(c.Hue * 24f))
			.ThenByDescending(c => c.Lum)
			.ThenBy(c => c.Key)
			.Select(c => (c.Key, c.Rgb))
			.ToList();
	}

	private static IReadOnlyList<(ushort, Vector3)> Build() {
		var sheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.UIColor>();
		if (sheet is null)
			return Array.Empty<(ushort, Vector3)>();

		var candidates = new List<(ushort Key, Vector3 Rgb, float Hue)>();
		var seen = new HashSet<uint>();

		foreach (var row in sheet) {
			if (row.RowId > ushort.MaxValue)
				continue;

			var packed = row.Dark;
			if (!seen.Add(packed))
				continue;

			var rgb = Unpack(packed);
			var max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
			var min = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));

			var lum = Luminance(rgb);
			if (lum is < 0.40f or > 0.93f)
				continue;

			var sat = max <= 0f ? 0f : (max - min) / max;
			if (sat < 0.30f)
				continue;

			candidates.Add(((ushort)row.RowId, rgb, Hue(rgb, max, min)));
		}

		candidates.Sort((a, b) => {
			int cmp = a.Hue.CompareTo(b.Hue);
			return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
		});

		var picked = new List<(ushort Key, Vector3 Rgb)>();
		foreach (var c in candidates) {
			bool tooClose = false;
			for (int i = 0; i < picked.Count; i++) {
				if (Vector3.DistanceSquared(c.Rgb, picked[i].Rgb) < MinAutoDistSq) {
					tooClose = true;
					break;
				}
			}
			if (!tooClose)
				picked.Add((c.Key, c.Rgb));
		}

		Plugin.Log.Information($"ChatColours: palette of {picked.Count} distinct colours from {candidates.Count} candidates.");
		return picked;
	}

	private static Vector3 Unpack(uint packed) => new(
		((packed >> 24) & 0xFF) / 255f,
		((packed >> 16) & 0xFF) / 255f,
		((packed >> 8) & 0xFF) / 255f);

	private static float Luminance(Vector3 rgb)
		=> (0.2126f * rgb.X) + (0.7152f * rgb.Y) + (0.0722f * rgb.Z);

	private static float Hue(Vector3 c, float max, float min) {
		var delta = max - min;
		if (delta <= 0f)
			return 0f;

		float h;
		if (Math.Abs(max - c.X) < float.Epsilon) h = ((c.Y - c.Z) / delta) % 6f;
		else if (Math.Abs(max - c.Y) < float.Epsilon) h = ((c.Z - c.X) / delta) + 2f;
		else h = ((c.X - c.Y) / delta) + 4f;

		h /= 6f;
		return h < 0f ? h + 1f : h;
	}
}
