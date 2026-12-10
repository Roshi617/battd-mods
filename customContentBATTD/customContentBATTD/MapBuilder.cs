// customContentBATTD / MapBuilder.cs
//
// map.json -> MapModel. A custom map is a folder in UserData/CustomMaps/<name>/ with:
//   image.png  the map art (3:2 aspect looks right on screen, e.g. 1500x1000)
//   map.json   host map, paths and areas (see the 'example' map)
//
// What the game does (from GameAssembly.dll + mapDumpBATTD output):
//   MapLoader.InitialiseMap builds one MapModel from the scene and passes it to
//   UnityToSimulation.InitMap(MapModel, MapBounds), which hands that same object to the
//   simulation. CustomMaps' prefix there calls Apply to replace its contents.
//   - Sim coordinates: X = Unity X, Y = Unity Z (ground), Z = -Unity Y. Paths sit at sim Z -10.
//   - Path wiring: MapModel.spawner = SplitterModel(all spawner paths); each spawner path
//     (2 points, starts off-screen, isSpawner, not track-placeable) exits into its own
//     SplitterModel(main path); the main path ends off-screen (exit null).
//   - PathModel filters / pathTriggerNodes must be empty arrays, never null:
//     Path.TestBloonTriggers (run by Spawner.Emit for each new bloon) reads the trigger array
//     without a null check.
//   - Areas: anything not covered is placeable land. track = polygon (+holes) around the path,
//     block = obstacles, water = water-tower spots. Blocking areas are filled with blocker
//     circles via Polygon.FillPolygon -> BlockerModel(areaId, circle), as GatherAreaElements does.
//   - Camera 'Scene': orthographic, 55 deg tilt, orthoSize 115, 3:2. Its screen corners hit the
//     ground at X +-172.37, Z +-140.39, so an image stretched over that rectangle appears on
//     screen exactly as drawn. Pixel (0,0) = top-left of the play area.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Il2CppAssets.Scripts.Models.Map;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using Circle = Il2CppAssets.Scripts.Simulation.SMath.Circle;
using Polygon = Il2CppAssets.Scripts.Simulation.SMath.Polygon;
using SVector2 = Il2CppAssets.Scripts.Simulation.SMath.Vector2;
using SVector3 = Il2CppAssets.Scripts.Simulation.SMath.Vector3;

namespace customContentBATTD
{
    // ---------------------------------------------------------------- map.json

    public sealed class MapDefinition
    {
        public string Name { get; set; } = "";
        public string HostMap { get; set; } = "map_DungeonTrain_AllAboard";
        public string Image { get; set; } = "image.png";
        /// <summary>Optional separate image for the map list / setup screen; blank = use Image.</summary>
        public string Thumbnail { get; set; } = "";
        /// <summary>"pixels" (origin top-left of image, y down) or "map" (sim units, +y up).</summary>
        public string Units { get; set; } = "pixels";
        public bool Underwater { get; set; }
        /// <summary>Only needed for "pixels" when the image can't be read for its size.</summary>
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        /// <summary>Optional [minX, minY, maxX, maxY] in map units: where the image sits when it
        /// doesn't cover the whole view. The rest of the view is filled by stretching the image's
        /// edges, mirrored and darkened. Blank = the image covers the whole view.</summary>
        public List<float> ImageBounds { get; set; } = new List<float>();
        /// <summary>Difficulty skulls on the adventure screen (1-5); 0 = keep the host map's.</summary>
        public int Skulls { get; set; }
        public List<PathDefinition> Paths { get; set; } = new List<PathDefinition>();
        public List<AreaDefinition> Areas { get; set; } = new List<AreaDefinition>();

        public bool HasImageBounds
        {
            get { return ImageBounds != null && ImageBounds.Count == 4 && ImageBounds[2] > ImageBounds[0] && ImageBounds[3] > ImageBounds[1]; }
        }

        /// <summary>map.json if the folder has one, otherwise a BTD6 map-editor folder
        /// (paths.txt + areas.txt + info.txt + image.png).</summary>
        public static MapDefinition Load(string folder)
        {
            string jsonPath = Path.Combine(folder, "map.json");
            if (!File.Exists(jsonPath) && Btd6MapReader.IsBtd6Folder(folder)) return Btd6MapReader.Load(folder);

            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            MapDefinition def = JsonSerializer.Deserialize<MapDefinition>(File.ReadAllText(jsonPath), options);
            if (def == null) throw new InvalidDataException("map.json is empty");
            if (string.IsNullOrEmpty(def.Name)) def.Name = Path.GetFileName(folder);
            if (def.Paths.Count == 0) throw new InvalidDataException("map.json has no paths");
            return def;
        }
    }

    public sealed class PathDefinition
    {
        /// <summary>Points in order. The first segment becomes the off-screen spawner path, so
        /// start the path outside the image and give it at least 3 points.</summary>
        public List<float[]> Points { get; set; } = new List<float[]>();
    }

    public sealed class AreaDefinition
    {
        public string Type { get; set; } = "track"; // track, block, water, land, platform, lava, zone
        public string Name { get; set; } = "";
        public List<float[]> Points { get; set; } = new List<float[]>();
        public List<List<float[]>> Holes { get; set; } = new List<List<float[]>>();
        /// <summary>Where areas overlap, the game uses the one with the greatest height
        /// (Map.GetArea), so give areas drawn on top a slightly larger value (e.g. +0.001).</summary>
        public float Height { get; set; }
        /// <summary>true = Points is an open line (a wall), not a polygon. It becomes one thin
        /// area per segment, Width wide. Use type block for a wall that blocks line of sight.</summary>
        public bool Line { get; set; }
        public float Width { get; set; } = 3f;
    }

    // ---------------------------------------------------------------- building

    internal static class MapBuilder
    {
        // Ground rectangle the main camera sees (measured with mapDumpBATTD F10).
        public const float GroundHalfWidth = 172.37f;
        public const float GroundHalfHeight = 140.39f;
        public const float PathHeight = -10f;     // sim Z of every vanilla path node
        public const float ImageGroundY = -0.05f; // Unity Y of the image, just under the paths' shadows

        // The previous game's map image. Textures loaded here are marked DontUnloadUnusedAsset,
        // so without this every game would leak one full-size image.
        private static Texture2D lastGameTexture;

        public static void Apply(MapModel map, MapDefinition def, string folder)
        {
            Texture2D texture = LoadTexture(Path.Combine(folder, def.Image));
            int sourceWidth = texture != null ? texture.width : 0;
            int sourceHeight = texture != null ? texture.height : 0;
            if (texture != null && def.HasImageBounds)
            {
                Texture2D padded = PadToView(texture, def.ImageBounds);
                UnityEngine.Object.Destroy(texture);
                texture = padded;
            }
            if (lastGameTexture != null && (texture == null || lastGameTexture.Pointer != texture.Pointer))
            {
                UnityEngine.Object.Destroy(lastGameTexture);
            }
            lastGameTexture = texture;
            int width = def.ImageWidth > 0 ? def.ImageWidth : sourceWidth;
            int height = def.ImageHeight > 0 ? def.ImageHeight : sourceHeight;
            bool pixels = !string.Equals(def.Units, "map", StringComparison.OrdinalIgnoreCase);
            if (pixels && (width <= 0 || height <= 0))
                throw new InvalidDataException("units are pixels but the image size is unknown (missing image and no imageWidth/imageHeight)");

            var converter = new CoordinateConverter(pixels, width, height, def.HasImageBounds ? def.ImageBounds : null);

            BuildPaths(map, def, converter);
            BuildAreas(map, def, converter);

            map.removeables = new Il2CppReferenceArray<RemoveableModel>(0);
            map.spawnTowers = new Il2CppReferenceArray<SpawnMapTowerModel>(0);
            map.pathHighlight = null; // would point at the host's path visuals
            map.isUnderwater = def.Underwater;

            if (map.rootTransform != null)
            {
                ReplaceVisuals(map.rootTransform, texture);
            }
        }

        private static void BuildPaths(MapModel map, MapDefinition def, CoordinateConverter converter)
        {
            int nextPathId = 1;
            int nextJunctionId = 1;
            var allPaths = new List<PathModel>();
            var spawnerPaths = new List<PathModel>();

            for (int i = 0; i < def.Paths.Count; i++)
            {
                List<float[]> points = def.Paths[i].Points;
                if (points == null || points.Count < 3)
                {
                    MelonLogger.Warning($"[customContent] Path {i} needs at least 3 points (first segment is the spawner); skipped.");
                    continue;
                }

                // Main path: points[1..]
                var mainPoints = new Il2CppStructArray<SVector3>(points.Count - 1);
                for (int p = 1; p < points.Count; p++) mainPoints[p - 1] = converter.ToPathPoint(points[p]);
                // filters and trigger nodes must be empty arrays, never null: Path.TestBloonTriggers
                // (called by Spawner.Emit for every new bloon) reads pathTriggerNodes.Length with no
                // null check, so a null throws and the bloon is never emitted.
                PathModel main = new PathModel(nextPathId++, mainPoints, null, 1, NoFilters(), true, false, NoTriggers(), false, true, true);

                // Spawner path: points[0..1], exits into a splitter that feeds the main path.
                var mainArray = new Il2CppReferenceArray<PathModel>(1);
                mainArray[0] = main;
                SplitterModel splitter = new SplitterModel(nextJunctionId++, mainArray);

                var spawnPoints = new Il2CppStructArray<SVector3>(2);
                spawnPoints[0] = converter.ToPathPoint(points[0]);
                spawnPoints[1] = converter.ToPathPoint(points[1]);
                PathModel spawner = new PathModel(nextPathId++, spawnPoints, splitter, 1, NoFilters(), true, false, NoTriggers(), true, true, false);
                main.entrance = spawner;

                spawnerPaths.Add(spawner);
                allPaths.Add(spawner);
                allPaths.Add(main);
            }

            if (spawnerPaths.Count == 0) throw new InvalidDataException("no usable paths");

            var spawnerArray = new Il2CppReferenceArray<PathModel>(spawnerPaths.Count);
            for (int i = 0; i < spawnerPaths.Count; i++) spawnerArray[i] = spawnerPaths[i];
            map.spawner = new SplitterModel(nextJunctionId++, spawnerArray);

            var pathArray = new Il2CppReferenceArray<PathModel>(allPaths.Count);
            for (int i = 0; i < allPaths.Count; i++) pathArray[i] = allPaths[i];
            map.paths = pathArray;
        }

        private static Il2CppReferenceArray<IPathFilterModel> NoFilters()
        {
            return new Il2CppReferenceArray<IPathFilterModel>(0);
        }

        private static Il2CppReferenceArray<PathTriggerNodeModel> NoTriggers()
        {
            return new Il2CppReferenceArray<PathTriggerNodeModel>(0);
        }

        private static void BuildAreas(MapModel map, MapDefinition def, CoordinateConverter converter)
        {
            var areas = new List<AreaModel>();
            var blockers = new List<BlockerModel>();

            for (int i = 0; i < def.Areas.Count; i++)
            {
                AreaDefinition areaDef = def.Areas[i];
                if (areaDef.Points == null || areaDef.Points.Count < (areaDef.Line ? 2 : 3)) continue;

                AreaType type;
                if (!Enum.TryParse(areaDef.Type, true, out type))
                {
                    MelonLogger.Warning($"[customContent] Area {i}: unknown type '{areaDef.Type}', using block.");
                    type = AreaType.block;
                }

                if (areaDef.Line)
                {
                    // One thin quad per segment, in map units so the width is the same on every axis.
                    float half = Math.Max(0.25f, areaDef.Width * 0.5f);
                    for (int p = 0; p + 1 < areaDef.Points.Count; p++)
                    {
                        float ax, ay, bx, by;
                        converter.ToGround(areaDef.Points[p], out ax, out ay);
                        converter.ToGround(areaDef.Points[p + 1], out bx, out by);
                        Polygon quad = SegmentQuad(ax, ay, bx, by, half);
                        if (quad == null) continue;
                        AddArea(areas, blockers, quad, new Il2CppReferenceArray<Polygon>(0), areaDef.Height, type, areaDef.Name);
                    }
                    continue;
                }

                Polygon outline = converter.ToPolygon(areaDef.Points);
                int holeCount = areaDef.Holes == null ? 0 : areaDef.Holes.Count;
                var holes = new Il2CppReferenceArray<Polygon>(holeCount);
                for (int h = 0; h < holeCount; h++) holes[h] = converter.ToPolygon(areaDef.Holes[h]);
                AddArea(areas, blockers, outline, holes, areaDef.Height, type, areaDef.Name);
            }

            var areaArray = new Il2CppReferenceArray<AreaModel>(areas.Count);
            for (int i = 0; i < areas.Count; i++) areaArray[i] = areas[i];
            map.areas = areaArray;

            var blockerArray = new Il2CppReferenceArray<BlockerModel>(blockers.Count);
            for (int i = 0; i < blockers.Count; i++) blockerArray[i] = blockers[i];
            map.blockers = blockerArray;
        }

        private static void AddArea(List<AreaModel> areas, List<BlockerModel> blockers, Polygon outline,
                                    Il2CppReferenceArray<Polygon> holes, float height, AreaType type, string name)
        {
            int id = areas.Count;
            string areaName = string.IsNullOrEmpty(name) ? $"{type}_{id}" : name;
            AreaModel area = new AreaModel(id, outline, holes, height, type, areaName);
            areas.Add(area);

            if (area.IsBlocking)
            {
                Il2CppReferenceArray<Circle> circles = Polygon.FillPolygon(outline, 2f);
                for (int c = 0; c < circles.Length; c++) blockers.Add(new BlockerModel(id, circles[c]));
            }
        }

        private static Polygon SegmentQuad(float ax, float ay, float bx, float by, float half)
        {
            float dx = bx - ax, dy = by - ay;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.001f) return null;
            // Unit direction, extended by 'half' at both ends so consecutive quads overlap at corners.
            float ux = dx / length, uy = dy / length;
            float nx = -uy * half, ny = ux * half;
            float sx = ax - ux * half, sy = ay - uy * half;
            float ex = bx + ux * half, ey = by + uy * half;
            var array = new Il2CppStructArray<SVector2>(4);
            array[0] = new SVector2 { x = sx + nx, y = sy + ny };
            array[1] = new SVector2 { x = sx - nx, y = sy - ny };
            array[2] = new SVector2 { x = ex - nx, y = ey - ny };
            array[3] = new SVector2 { x = ex + nx, y = ey + ny };
            return new Polygon(array);
        }

        // ---------------------------------------------------------------- visuals

        // Positions outside 0..1 reflect back into the image, so the padding mirrors its edges.
        private static float Mirror(float f)
        {
            if (f < 0f) f = -f;
            if (f > 1f) f = 2f - f;
            return Math.Max(0f, Math.Min(1f, f));
        }

        // Builds a texture covering the whole view, with the source image placed at 'bounds'
        // (map units) and the rest filled with a darkened mirror of its edges.
        private static Texture2D PadToView(Texture2D source, List<float> bounds)
        {
            float viewWidth = GroundHalfWidth * 2f, viewHeight = GroundHalfHeight * 2f;
            // Keep the source's vertical resolution, and make pixels square on screen: the view is
            // 3:2 on screen (the camera's aspect), though the ground rectangle itself isn't.
            float pixelsPerUnitY = source.height / (bounds[3] - bounds[1]);
            int outHeight = Math.Max(1, (int)Math.Round(viewHeight * pixelsPerUnitY));
            int outWidth = Math.Max(1, (int)Math.Round(outHeight * 1.5f));
            if (outWidth > 4096 || outHeight > 4096)
            {
                float shrink = Math.Max(outWidth, outHeight) / 4096f;
                outWidth = (int)(outWidth / shrink);
                outHeight = (int)(outHeight / shrink);
            }

            Il2CppStructArray<Color32> src = source.GetPixels32();
            int sw = source.width, sh = source.height;
            var dst = new Il2CppStructArray<Color32>(outWidth * outHeight);
            const float edgeShade = 0.55f;

            for (int y = 0; y < outHeight; y++)
            {
                // Texture rows go bottom to top, like map Y.
                float my = -GroundHalfHeight + (y + 0.5f) / outHeight * viewHeight;
                float fy = (my - bounds[1]) / (bounds[3] - bounds[1]);
                bool outsideY = fy < 0f || fy > 1f;
                int syi = Math.Min(sh - 1, Math.Max(0, (int)(Mirror(fy) * sh)));
                for (int x = 0; x < outWidth; x++)
                {
                    float mx = -GroundHalfWidth + (x + 0.5f) / outWidth * viewWidth;
                    float fx = (mx - bounds[0]) / (bounds[2] - bounds[0]);
                    bool outside = outsideY || fx < 0f || fx > 1f;
                    int sxi = Math.Min(sw - 1, Math.Max(0, (int)(Mirror(fx) * sw)));
                    Color32 c = src[syi * sw + sxi];
                    if (outside)
                    {
                        c.r = (byte)(c.r * edgeShade);
                        c.g = (byte)(c.g * edgeShade);
                        c.b = (byte)(c.b * edgeShade);
                    }
                    c.a = 255;
                    dst[y * outWidth + x] = c;
                }
            }

            var padded = new Texture2D(outWidth, outHeight, TextureFormat.RGBA32, false);
            padded.SetPixels32(dst);
            padded.Apply(false, false);
            padded.name = source.name + "_padded";
            padded.wrapMode = TextureWrapMode.Clamp;
            padded.filterMode = FilterMode.Bilinear;
            padded.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return padded;
        }

        private static void ReplaceVisuals(Transform root, Texture2D texture)
        {
            // Hide rather than deactivate: map behaviours (trains, animations) may still look
            // up their objects, and disabling renderers can't break those references.
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null) renderers[i].enabled = false;
            }

            if (texture == null)
            {
                MelonLogger.Warning("[customContent] No image loaded; the map will show only the background colour.");
                return;
            }

            // SpriteRenderer uses the built-in Sprites-Default material, which is always in the
            // build (unlike Shader.Find("Unlit/Texture"), which may be stripped).
            float groundWidth = MapBuilder.GroundHalfWidth * 2f;
            float groundHeight = MapBuilder.GroundHalfHeight * 2f;
            float pixelsPerUnit = texture.width / groundWidth;
            Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height), new Vector2(0.5f, 0.5f), pixelsPerUnit);
            sprite.name = "CustomMapSprite";

            var holder = new GameObject("CustomMapImage");
            holder.layer = root.gameObject.layer;
            holder.transform.SetParent(root, false);
            holder.transform.localPosition = new Vector3(0f, MapBuilder.ImageGroundY, 0f);
            holder.transform.localRotation = Quaternion.Euler(90f, 0f, 0f); // lie flat, image top = +Z
            float spriteHeight = texture.height / pixelsPerUnit;
            holder.transform.localScale = new Vector3(1f, groundHeight / spriteHeight, 1f);

            SpriteRenderer spriteRenderer = holder.AddComponent<SpriteRenderer>();
            spriteRenderer.sprite = sprite;
            spriteRenderer.sortingOrder = -1000;
        }

        public static Texture2D LoadTexture(string path)
        {
            if (!File.Exists(path))
            {
                MelonLogger.Warning($"[customContent] Image not found: {path}");
                return null;
            }

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!ImageConversion.LoadImage(texture, File.ReadAllBytes(path)))
            {
                MelonLogger.Warning($"[customContent] Could not decode image: {path}");
                return null;
            }
            texture.name = Path.GetFileName(path);
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Bilinear;
            texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return texture;
        }
    }

    // pixels: (0,0) = top-left of the image, which covers the whole visible play area
    //         (or the imageBounds rectangle, when given).
    // map:    sim units, X -172.37..172.37 left->right, Y -140.39..140.39 bottom->top.
    internal sealed class CoordinateConverter
    {
        private readonly bool pixels;
        private readonly float width;
        private readonly float height;
        private readonly float minX, minY, maxX, maxY;

        public CoordinateConverter(bool pixels, int width, int height, List<float> imageBounds)
        {
            this.pixels = pixels;
            this.width = width;
            this.height = height;
            if (imageBounds != null && imageBounds.Count == 4)
            {
                minX = imageBounds[0]; minY = imageBounds[1]; maxX = imageBounds[2]; maxY = imageBounds[3];
            }
            else
            {
                minX = -MapBuilder.GroundHalfWidth; minY = -MapBuilder.GroundHalfHeight;
                maxX = MapBuilder.GroundHalfWidth; maxY = MapBuilder.GroundHalfHeight;
            }
        }

        public void ToGround(float[] point, out float x, out float y)
        {
            if (point == null || point.Length < 2) throw new InvalidDataException("every point needs [x, y]");
            if (!pixels)
            {
                x = point[0];
                y = point[1];
                return;
            }
            x = minX + point[0] / width * (maxX - minX);
            y = maxY - point[1] / height * (maxY - minY);
        }

        public SVector3 ToPathPoint(float[] point)
        {
            float x, y;
            ToGround(point, out x, out y);
            return new SVector3 { x = x, y = y, z = MapBuilder.PathHeight };
        }

        public Polygon ToPolygon(List<float[]> points)
        {
            var array = new Il2CppStructArray<SVector2>(points.Count);
            for (int i = 0; i < points.Count; i++)
            {
                float x, y;
                ToGround(points[i], out x, out y);
                array[i] = new SVector2 { x = x, y = y };
            }
            return new Polygon(array);
        }
    }
}
