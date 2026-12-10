// customContentBATTD / Btd6MapReader.cs
//
// Reads a map made with Timotheeee's BTD6 map_editor mod straight from its folder:
//   image.png  covers BTD6's playfield, X -150..150 left to right, Y -115..115 TOP to bottom
//   paths.txt  "x,y" lines in BTD6 units, paths separated by "next"
//   areas.txt  "<type> <blocksLineOfSight>" header, then "x,y" lines.
//              type 0 track, 1 water, 2 land, 3 unplaceable. Later areas sit on top of
//              earlier ones. Line-of-sight areas are open lines (walls), not polygons.
//   info.txt   line 1 difficulty (0 beginner .. 3 expert), line 2 music (ignored)
// Optional battd.json in the same folder overrides: { "name", "hostMap", "skulls",
//   "autoTrack" (half width in BTD6 units around every path, 0 = off; default 5),
//   "wallWidth" (default 3) }.
//
// Conversion:
//   - BTD6 is viewed straight down; BATTD's ground is seen at 55 deg, so the same ground
//     distance looks 0.8185x as tall on screen. To make the art look as drawn, BTD6 Y is
//     scaled to fill the view's height (x1.2208) and X by 1.2208 * 0.8185 = x0.9992. The
//     image then covers the middle ~87% of the width; MapBuilder pads the sides.
//   - Stacking: Map.GetArea picks the overlapping area with the greatest height, so each
//     area gets a slightly larger height than the one before it. (Tower footprints check
//     every area under them, so placement right at the edge of a patch drawn over another
//     type may be stricter than in BTD6. The Go converter's clip mode avoids that.)
//   - Types: track -> track, water -> water, land -> land, unplaceable -> track (BATTD has no
//     non-blocking unplaceable type; track only takes track towers), walls -> block lines,
//     whose blocker circles also block line of sight like in BTD6.
//   - Every path also gets a track strip around it (autoTrack) on top of everything, so towers
//     can't be placed on a path that the map's own areas leave as land.
//   - Path ends on the map edge are pushed off-screen so bloons don't pop in at the art's edge.
//   - The padded strips left and right of the art are covered with track (no towers).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using MelonLoader;

namespace customContentBATTD
{
    internal static class Btd6MapReader
    {
        public const float Btd6HalfWidth = 150f;
        public const float Btd6HalfHeight = 115f;
        // How much shorter a ground distance looks on screen along Y than along X (55 deg camera).
        public const float ScreenFlattening = (MapBuilder.GroundHalfWidth * 2f / 1.5f) / (MapBuilder.GroundHalfHeight * 2f);
        public const float ScaleY = MapBuilder.GroundHalfHeight / Btd6HalfHeight;
        public const float ScaleX = ScaleY * ScreenFlattening;

        private sealed class Overrides
        {
            public string Name { get; set; } = "";
            public string HostMap { get; set; } = "";
            public int Skulls { get; set; }
            public float AutoTrack { get; set; } = 5f;
            public float WallWidth { get; set; } = 3f;
        }

        private sealed class RawArea
        {
            public int Type;
            public bool BlocksSight;
            public List<float[]> Points = new List<float[]>();
        }

        public static bool IsBtd6Folder(string folder)
        {
            return File.Exists(Path.Combine(folder, "paths.txt")) && File.Exists(Path.Combine(folder, "areas.txt"));
        }

        public static MapDefinition Load(string folder)
        {
            Overrides overrides = LoadOverrides(folder);
            string label = Path.GetFileName(folder);

            var def = new MapDefinition
            {
                Name = string.IsNullOrWhiteSpace(overrides.Name) ? label : overrides.Name,
                Image = "image.png",
                Units = "map",
                ImageBounds = new List<float> { -Btd6HalfWidth * ScaleX, -Btd6HalfHeight * ScaleY, Btd6HalfWidth * ScaleX, Btd6HalfHeight * ScaleY },
            };
            if (!string.IsNullOrWhiteSpace(overrides.HostMap)) def.HostMap = overrides.HostMap;
            def.Skulls = overrides.Skulls > 0 ? overrides.Skulls : SkullsFromInfo(folder);

            List<List<float[]>> paths = ReadPaths(Path.Combine(folder, "paths.txt"), label);
            for (int i = 0; i < paths.Count; i++)
            {
                List<float[]> points = PreparePath(paths[i]);
                if (points.Count < 3) continue;
                var path = new PathDefinition();
                for (int p = 0; p < points.Count; p++) path.Points.Add(ToMap(points[p]));
                def.Paths.Add(path);
            }
            if (def.Paths.Count == 0) throw new InvalidDataException("paths.txt has no usable paths");

            List<RawArea> rawAreas = ReadAreas(Path.Combine(folder, "areas.txt"), label);
            float height = 0f;
            for (int i = 0; i < rawAreas.Count; i++)
            {
                RawArea raw = rawAreas[i];
                height += 0.001f;
                var area = new AreaDefinition { Height = height, Name = $"btd6_{i}" };
                if (raw.BlocksSight)
                {
                    if (raw.Points.Count < 2) continue;
                    area.Type = "block";
                    area.Line = true;
                    area.Width = overrides.WallWidth;
                }
                else
                {
                    if (raw.Points.Count < 3) continue;
                    area.Type = raw.Type == 1 ? "water" : raw.Type == 2 ? "land" : "track"; // 0 track, 3 unplaceable
                }
                for (int p = 0; p < raw.Points.Count; p++) area.Points.Add(ToMap(raw.Points[p]));
                def.Areas.Add(area);
            }

            if (overrides.AutoTrack > 0f)
            {
                height += 0.001f;
                for (int i = 0; i < paths.Count; i++)
                {
                    if (paths[i].Count < 2) continue;
                    var strip = new AreaDefinition { Type = "track", Height = height, Line = true, Name = $"autotrack_{i}" };
                    // Width in map units; BTD6 units scale about 1:1 in X and 1.22 in Y, so use the average.
                    strip.Width = overrides.AutoTrack * 2f * (ScaleX + ScaleY) * 0.5f;
                    for (int p = 0; p < paths[i].Count; p++) strip.Points.Add(ToMap(paths[i][p]));
                    def.Areas.Add(strip);
                }
            }

            // The view outside BTD6's playfield is padded filler art; keep towers off it.
            height += 0.001f;
            float edge = Btd6HalfWidth * ScaleX;
            def.Areas.Add(Rectangle("outside_left", -220f, -edge, height));
            def.Areas.Add(Rectangle("outside_right", edge, 220f, height));

            MelonLogger.Msg($"[customContent] BTD6 map '{label}': {def.Paths.Count} paths, {rawAreas.Count} areas, skulls {def.Skulls}.");
            return def;
        }

        private static AreaDefinition Rectangle(string name, float x0, float x1, float height)
        {
            var area = new AreaDefinition { Type = "track", Name = name, Height = height };
            area.Points.Add(new[] { x0, -200f });
            area.Points.Add(new[] { x1, -200f });
            area.Points.Add(new[] { x1, 200f });
            area.Points.Add(new[] { x0, 200f });
            return area;
        }

        // BTD6's Y grows DOWN the screen (the image's top edge is Y -115); BATTD's grows up.
        public static float[] ToMap(float[] btd6)
        {
            return new[] { btd6[0] * ScaleX, -btd6[1] * ScaleY };
        }

        // Pushes path ends that sit on the map edge off-screen, and makes sure there are at least
        // 3 points (the loader turns the first segment into the spawner path).
        public static List<float[]> PreparePath(List<float[]> source)
        {
            var points = new List<float[]>(source);
            if (points.Count < 2) return points;

            float[] startOut = OffscreenPoint(points[0]);
            if (startOut != null) points.Insert(0, startOut);
            float[] endOut = OffscreenPoint(points[points.Count - 1]);
            if (endOut != null) points.Add(endOut);

            if (points.Count == 2)
            {
                float[] a = points[0], b = points[1];
                points.Insert(1, new[] { (a[0] + b[0]) * 0.5f, (a[1] + b[1]) * 0.5f });
            }
            return points;
        }

        private static float[] OffscreenPoint(float[] p)
        {
            const float edgeSlack = 2.5f;
            bool onX = Math.Abs(p[0]) >= Btd6HalfWidth - edgeSlack;
            bool onY = Math.Abs(p[1]) >= Btd6HalfHeight - edgeSlack;
            if (!onX && !onY) return null;
            // Off-screen in BATTD: X beyond 172.37 / ScaleX, Y beyond 140.39 / ScaleY, plus margin.
            if (onX && (!onY || Math.Abs(p[0]) / Btd6HalfWidth >= Math.Abs(p[1]) / Btd6HalfHeight))
                return new[] { Math.Sign(p[0]) * 200f, p[1] };
            return new[] { p[0], Math.Sign(p[1]) * 135f };
        }

        private static int SkullsFromInfo(string folder)
        {
            string infoPath = Path.Combine(folder, "info.txt");
            if (!File.Exists(infoPath)) return 0;
            string[] lines = File.ReadAllLines(infoPath);
            int difficulty;
            if (lines.Length == 0 || !int.TryParse(lines[0].Trim(), out difficulty)) return 0;
            return Math.Max(1, Math.Min(5, difficulty + 2)); // beginner 2 .. expert 5
        }

        private static Overrides LoadOverrides(string folder)
        {
            string path = Path.Combine(folder, "battd.json");
            if (!File.Exists(path)) return new Overrides();
            try
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                Overrides parsed = JsonSerializer.Deserialize<Overrides>(File.ReadAllText(path), options);
                return parsed == null ? new Overrides() : parsed;
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[customContent] {path}: {e.Message}; using defaults.");
                return new Overrides();
            }
        }

        public static List<List<float[]>> ReadPaths(string path, string label)
        {
            var paths = new List<List<float[]>> { new List<float[]>() };
            foreach (string rawLine in File.ReadAllLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line == "next")
                {
                    paths.Add(new List<float[]>());
                    continue;
                }
                float[] point = ParsePoint(line, label);
                if (point != null) paths[paths.Count - 1].Add(point);
            }
            paths.RemoveAll(p => p.Count == 0);
            return paths;
        }

        private static List<RawArea> ReadAreas(string path, string label)
        {
            var areas = new List<RawArea>();
            foreach (string rawLine in File.ReadAllLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.IndexOf(',') < 0)
                {
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    int type;
                    if (parts.Length >= 1 && int.TryParse(parts[0], out type))
                    {
                        areas.Add(new RawArea
                        {
                            Type = type,
                            BlocksSight = parts.Length >= 2 && string.Equals(parts[1], "True", StringComparison.OrdinalIgnoreCase),
                        });
                    }
                    continue;
                }
                if (areas.Count == 0) continue;
                float[] point = ParsePoint(line, label);
                if (point != null) areas[areas.Count - 1].Points.Add(point);
            }
            return areas;
        }

        // "x,y". Also copes with the comma-decimal bug some files have, e.g. "105.5,-71,.55549".
        public static float[] ParsePoint(string line, string label)
        {
            string[] parts = line.Split(',');
            string xs, ys;
            if (parts.Length == 2) { xs = parts[0]; ys = parts[1]; }
            else if (parts.Length == 3 && parts[2].StartsWith(".", StringComparison.Ordinal)) { xs = parts[0]; ys = parts[1] + parts[2]; }
            else if (parts.Length == 3 && parts[1].StartsWith(".", StringComparison.Ordinal)) { xs = parts[0] + parts[1]; ys = parts[2]; }
            else if (parts.Length == 4) { xs = parts[0] + "." + parts[1]; ys = parts[2] + "." + parts[3]; }
            else
            {
                MelonLogger.Warning($"[customContent] {label}: skipped unreadable point '{line}'.");
                return null;
            }
            float x, y;
            if (!float.TryParse(xs, NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                !float.TryParse(ys, NumberStyles.Float, CultureInfo.InvariantCulture, out y))
            {
                MelonLogger.Warning($"[customContent] {label}: skipped unreadable point '{line}'.");
                return null;
            }
            return new[] { x, y };
        }
    }
}
