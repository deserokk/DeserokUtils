using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Interface;

using Dalamud.Bindings.ImGui;

using DeserokUtils.UI;

namespace DeserokUtils.Features.EphemeralMarks;

public enum MarkShape {

	Reticle = 0,

	Star = 1,

	Icon = 7,
}

internal static class MarkShapes {
	private const uint Shadow = 0xC0000000;

	private static readonly MarkShape[] ShapeOptions = { MarkShape.Reticle, MarkShape.Star, MarkShape.Icon };
	private static readonly Vector2[] HaloDirs = BuildUnitRing(8, 0f);
	private static readonly Vector2[] StarDirs = BuildUnitRing(10, -MathF.PI / 2f);
	private static readonly Dictionary<int, string> GlyphStrings = new();

	private static Vector2[] BuildUnitRing(int count, float startAngle) {
		var dirs = new Vector2[count];
		float step = MathF.PI * 2f / count;
		for (int i = 0; i < count; i++) {
			float angle = startAngle + i * step;
			dirs[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
		}
		return dirs;
	}

	private static string GlyphText(int codepoint) {
		if (!GlyphStrings.TryGetValue(codepoint, out string? text))
			GlyphStrings[codepoint] = text = char.ConvertFromUtf32(codepoint);
		return text;
	}

	public static string Label(MarkShape shape) => shape switch {
		MarkShape.Reticle => "Reticle",
		MarkShape.Star => "Star",
		MarkShape.Icon => "Icon",
		_ => "Icon",
	};

	public static void Draw(
		ImDrawListPtr draw, MarkShape shape, int glyph, ImFontPtr? icons, float iconPx,
		Vector2 at, uint colour, float s) {
		switch (shape) {
			case MarkShape.Star:
				DrawStar(draw, at, colour, s);
				break;

			case MarkShape.Icon:
			case (MarkShape)2:
			case (MarkShape)3:
			case (MarkShape)4:
			case (MarkShape)5:
			case (MarkShape)6:
				DrawGlyph(draw, glyph, icons, iconPx, at, colour, s);
				break;

			default:
				DrawReticle(draw, at, colour, s);
				break;
		}
	}

	private static readonly FontAwesomeIcon[] Popular = {
		FontAwesomeIcon.Heart, FontAwesomeIcon.Star, FontAwesomeIcon.Crown, FontAwesomeIcon.Skull,
		FontAwesomeIcon.Paw, FontAwesomeIcon.Cat, FontAwesomeIcon.Ghost, FontAwesomeIcon.Snowflake,
		FontAwesomeIcon.Gem, FontAwesomeIcon.Bolt, FontAwesomeIcon.Fire, FontAwesomeIcon.Moon,
		FontAwesomeIcon.Sun, FontAwesomeIcon.Leaf, FontAwesomeIcon.Fish, FontAwesomeIcon.Dragon,
		FontAwesomeIcon.Crosshairs, FontAwesomeIcon.LocationArrow, FontAwesomeIcon.Bullseye,
		FontAwesomeIcon.Anchor, FontAwesomeIcon.Bell, FontAwesomeIcon.Cookie,
	};

	private static (string Name, int Char)[]? allIcons;
	private static Dictionary<int, string>? iconNames;

	private static (string Name, int Char)[] AllIcons() {
		if (allIcons is not null)
			return allIcons;

		allIcons = Enum.GetValues<FontAwesomeIcon>()
			.Select(i => (Name: i.ToString(), Char: (int)i))
			.Where(i => i.Char > 0)
			.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
			.ToArray();

		var names = new Dictionary<int, string>(allIcons.Length);
		foreach (var (name, ch) in allIcons)
			names.TryAdd(ch, name);
		iconNames = names;
		return allIcons;
	}

	private static string IconNameFor(int codepoint) {
		if (iconNames is null)
			AllIcons();
		return iconNames!.TryGetValue(codepoint, out string? name) ? name : "pick";
	}

	private static string iconFilter = string.Empty;

	public static bool GlyphPicker(string id, ref MarkShape shape, ref int glyph, float width = 150f) {
		bool changed = false;
		float s = Chrome.Scale;

		ImGui.SetNextItemWidth(width * s);
		if (ImGui.BeginCombo($"##shape{id}", MarkShapes.Label(shape))) {
			foreach (MarkShape option in ShapeOptions) {
				if (ImGui.Selectable(MarkShapes.Label(option), option == shape)) {
					shape = option;
					changed = true;
				}
			}

			ImGui.EndCombo();
		}

		if (shape != MarkShape.Icon)
			return changed;

		ImGui.SameLine();
		string current = IconNameFor(glyph);
		if (ImGui.Button($"{current}##pick{id}"))
			ImGui.OpenPopup($"glyphs{id}");

		if (ImGui.BeginPopup($"glyphs{id}")) {
			ImGui.SetNextItemWidth(220f * s);
			string filter = iconFilter;
			if (ImGui.InputTextWithHint($"##filter{id}", "search 1382 icons", ref filter, 32))
				iconFilter = filter;

			string trimmed = iconFilter.Trim();
			var matches = trimmed.Length == 0
				? Popular.Select(i => (Name: i.ToString(), Char: (int)i))
				: AllIcons().Where(i => i.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase));

			var shown = matches.Take(80).ToList();

			if (ImGui.BeginChild($"list{id}", new Vector2(240f * s, 260f * s))) {
				foreach (var (name, code) in shown) {

					using (Plugin.PluginInterface.UiBuilder.IconFontHandle.Push())
						ImGui.Text(GlyphText(code));

					ImGui.SameLine();
					if (ImGui.Selectable($"{name}##{id}{code}", code == glyph)) {
						glyph = code;
						changed = true;
						ImGui.CloseCurrentPopup();
					}
				}

				if (shown.Count == 80)
					ImGui.TextDisabled("...first 80. Narrow the search.");
			}

			ImGui.EndChild();
			ImGui.EndPopup();
		}

		return changed;
	}

	private static void DrawGlyph(
		ImDrawListPtr draw, int glyph, ImFontPtr? icons, float iconPx, Vector2 at, uint colour, float s) {
		if (icons is not { } face || glyph <= 0) {
			DrawReticle(draw, at, colour, s);
			return;
		}

		string text = GlyphText(glyph);
		ImGui.PushFont(face);
		var size = ImGui.CalcTextSize(text);
		ImGui.PopFont();

		var origin = new Vector2(
			MathF.Round(at.X - size.X / 2f),
			MathF.Round(at.Y - 18f * s - size.Y / 2f));

		float halo = MathF.Max(1.4f, 2.2f * s);
		for (int i = 0; i < HaloDirs.Length; i++)
			draw.AddText(face, iconPx, origin + HaloDirs[i] * halo, Shadow, text);

		draw.AddText(face, iconPx, origin, colour, text);
	}

	private static void DrawReticle(ImDrawListPtr draw, Vector2 at, uint colour, float s) {
		float halfWidth = 10f * s, tall = 32f * s, shoulder = 12.5f * s, square = 5f * s, gap = 8f * s;
		float heavy = MathF.Max(1.5f, 3f * s), light = MathF.Max(1f, 1.6f * s);

		var left = new Vector2(at.X - halfWidth, at.Y - shoulder);
		var right = new Vector2(at.X + halfWidth, at.Y - shoulder);
		var top = new Vector2(at.X, at.Y - tall);

		draw.AddTriangleFilled(left, right, at, Shadow);
		draw.AddTriangleFilled(
			left + new Vector2(1.5f * s, -0.5f * s), right + new Vector2(-1.5f * s, -0.5f * s),
			at + new Vector2(0f, -1.5f * s), colour);

		draw.AddQuad(top, right, at, left, Shadow, heavy);
		draw.AddQuad(top, right, at, left, colour, light);

		var sqA = new Vector2(at.X - square, at.Y - tall - gap - square * 2f);
		var sqB = new Vector2(at.X + square, at.Y - tall - gap);
		draw.AddRect(sqA, sqB, Shadow, 0f, ImDrawFlags.None, heavy);
		draw.AddRect(sqA, sqB, colour, 0f, ImDrawFlags.None, light);
	}

	private static void DrawStar(ImDrawListPtr draw, Vector2 at, uint colour, float s) {
		float outer = 19f * s, inner = 7.9f * s, lift = 18f * s;
		float heavy = MathF.Max(1.6f, 3.5f * s), light = MathF.Max(1f, 1.8f * s);
		var centre = new Vector2(at.X, at.Y - lift);

		Span<Vector2> points = stackalloc Vector2[10];
		for (int i = 0; i < 10; i++) {
			float radius = (i % 2 == 0) ? outer : inner;
			points[i] = centre + StarDirs[i] * radius;
		}

		Stroke(draw, points, heavy, light, colour);
	}

	private static void Stroke(ImDrawListPtr draw, Span<Vector2> points, float heavy, float light, uint colour) {
		draw.AddPolyline(ref points[0], points.Length, Shadow, ImDrawFlags.Closed, heavy);
		draw.AddPolyline(ref points[0], points.Length, colour, ImDrawFlags.Closed, light);
	}
}
