// customContentBATTD / CustomMaps.cs
//
// A custom map is a folder in UserData/CustomMaps/<folder>/ with map.json and its image.
// "custom:<folder>" in the Maps setting adds it to the custom adventure as its own entry:
//   - The entry is a copy of the host map's MapData (scene, round set, rewards, skulls), so the
//     game loads the host scene, and is remembered by object identity (MapData.Pointer).
//   - UnityToSimulation.InitMap prefix: if the map being started is the custom adventure's
//     current entry (AdventureManager.GetCurrentAdventure / GetCurrentAdventureMapIndex) and
//     that entry is a custom map, MapBuilder swaps the host's paths, areas and art for the
//     custom map's. Any other game on the host map is left alone.
//   - Resuming a saved game: Game.ResumeGame finds the map index with AdventureData.GetMapIndex
//     (mapName), i.e. the FIRST entry using that scene. The last map index played in each custom
//     adventure is saved in the progress file, and a ResumeGame postfix puts it back.

using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppAssets.Scripts.Models.Map;
using Il2CppAssets.Scripts.Unity.Adventures;
using Il2CppAssets.Scripts.Unity.Bridge;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;

namespace customContentBATTD
{
    internal sealed class CustomMapEntry
    {
        public string FolderName;
        public string Folder;
        public MapDefinition Definition;
        public AdventureData.MapData MapData;
        public Sprite Thumbnail; // may be null if the image couldn't be read
    }

    internal static class CustomMaps
    {
        public const string EntryPrefix = "custom:";

        private static readonly Dictionary<IntPtr, CustomMapEntry> byMapData = new Dictionary<IntPtr, CustomMapEntry>();

        public static string Root
        {
            get { return Path.Combine(MelonEnvironment.UserDataDirectory, "CustomMaps"); }
        }

        public static int Count
        {
            get { return byMapData.Count; }
        }

        /// <summary>Folders in CustomMaps with a map.json or a BTD6 map-editor map, sorted by name.</summary>
        public static List<string> ListFolders()
        {
            var result = new List<string>();
            if (!Directory.Exists(Root)) return result;
            foreach (string dir in Directory.GetDirectories(Root))
            {
                if (File.Exists(Path.Combine(dir, "map.json")) || Btd6MapReader.IsBtd6Folder(dir)) result.Add(Path.GetFileName(dir));
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        public static CustomMapEntry Find(AdventureData.MapData map)
        {
            if (map == null) return null;
            CustomMapEntry entry;
            return byMapData.TryGetValue(map.Pointer, out entry) ? entry : null;
        }

        /// <summary>The custom map entry the player is starting right now, or null.</summary>
        public static CustomMapEntry FindCurrent()
        {
            AdventureManager manager = AdventureManager.instance;
            if (manager == null) return null;
            AdventureData adventure = manager.GetCurrentAdventure();
            if (adventure == null || !Core.IsCustom(adventure.idName) || adventure.mapData == null) return null;
            int index = manager.GetCurrentAdventureMapIndex();
            if (index < 0 || index >= adventure.mapData.Count) return null;
            return Find(adventure.mapData[index]);
        }

        /// <summary>Builds the adventure entry for one custom map folder; null (with a log line) on failure.</summary>
        public static AdventureData.MapData CreateMapData(AdventureManager manager, string folderName)
        {
            string folder = Path.Combine(Root, folderName);
            MapDefinition def;
            try
            {
                def = MapDefinition.Load(folder);
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[customContent] Custom map '{folderName}' skipped: {e.Message}");
                return null;
            }

            AdventureData.MapData host = FindHostMap(manager, def.HostMap);
            if (host == null)
            {
                MelonLogger.Warning($"[customContent] Custom map '{folderName}' skipped: host map '{def.HostMap}' not found (F9 lists map names).");
                return null;
            }

            AdventureData.MapData mapData = AdventureBuilder.CopyMap(host);
            if (def.Skulls > 0) mapData.difficultySkulls = Math.Min(5, def.Skulls);
            var entry = new CustomMapEntry
            {
                FolderName = folderName,
                Folder = folder,
                Definition = def,
                MapData = mapData,
                Thumbnail = LoadThumbnail(folder, def),
            };
            byMapData[mapData.Pointer] = entry;

            MelonLogger.Msg($"[customContent] Custom map '{def.Name}' ({folderName}) on host '{host.GetMapName()}'.");
            return mapData;
        }

        private static AdventureData.MapData FindHostMap(AdventureManager manager, string hostMap)
        {
            foreach (eZone zone in Enum.GetValues(typeof(eZone)))
            {
                if (zone == eZone.None) continue;
                var zoneList = manager.GetAdventuresForZone(zone);
                if (zoneList == null || zoneList.zoneAdventures == null) continue;
                for (int a = 0; a < zoneList.zoneAdventures.Count; a++)
                {
                    AdventureData adv = zoneList.zoneAdventures[a];
                    if (adv == null || adv.mapData == null || Core.IsCustom(adv.idName)) continue;
                    for (int m = 0; m < adv.mapData.Count; m++)
                    {
                        AdventureData.MapData map = adv.mapData[m];
                        if (map != null && string.Equals(map.GetMapName(), hostMap, StringComparison.OrdinalIgnoreCase)) return map;
                    }
                }
            }
            return null;
        }

        private static Sprite LoadThumbnail(string folder, MapDefinition def)
        {
            string file = string.IsNullOrWhiteSpace(def.Thumbnail) ? def.Image : def.Thumbnail;
            Texture2D texture = MapBuilder.LoadTexture(Path.Combine(folder, file));
            if (texture == null) return null;
            Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = "CustomMapThumbnail_" + def.Name;
            sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return sprite;
        }

        // ---------------------------------------------------------------- game start

        [HarmonyPatch(typeof(UnityToSimulation), nameof(UnityToSimulation.InitMap))]
        public static class InitMapPatch
        {
            public static void Prefix(MapModel map)
            {
                if (map == null) return;
                RememberCurrentMapIndex();

                CustomMapEntry entry = FindCurrent();
                if (entry == null) return;

                // Re-read map.json every game, so edits to paths and areas apply without a restart.
                MapDefinition def;
                try
                {
                    def = MapDefinition.Load(entry.Folder);
                }
                catch (Exception e)
                {
                    MelonLogger.Error($"[customContent] Could not re-read '{entry.FolderName}', using the copy from startup: {e.Message}");
                    def = entry.Definition;
                }

                if (!string.Equals(map.mapName, def.HostMap, StringComparison.OrdinalIgnoreCase))
                {
                    MelonLogger.Error($"[customContent] '{entry.FolderName}' expects host '{def.HostMap}' but the game loaded '{map.mapName}' " +
                                      "(hostMap changed since startup? restart the game). Playing the host map unchanged.");
                    return;
                }

                try
                {
                    MapBuilder.Apply(map, def, entry.Folder);
                    MelonLogger.Msg($"[customContent] '{def.Name}' loaded over host '{map.mapName}': " +
                                    $"{map.paths.Length} paths, {map.areas.Length} areas, {map.blockers.Length} blockers.");
                }
                catch (Exception e)
                {
                    MelonLogger.Error($"[customContent] Failed to apply '{def.Name}': {e}");
                }
            }
        }

        private static void RememberCurrentMapIndex()
        {
            AdventureManager manager = AdventureManager.instance;
            if (manager == null) return;
            AdventureData adventure = manager.GetCurrentAdventure();
            if (adventure == null || !Core.IsCustom(adventure.idName)) return;
            ProgressStore.SetLastMapIndex(adventure.idName, manager.GetCurrentAdventureMapIndex());
            ProgressStore.Save(Core.ProgressPath);
        }

        // ---------------------------------------------------------------- resume

        [HarmonyPatch(typeof(Il2CppAssets.Scripts.Unity.Game), nameof(Il2CppAssets.Scripts.Unity.Game.ResumeGame))]
        public static class ResumeGamePatch
        {
            public static void Prefix()
            {
                // Resume can run right at startup; make sure the custom adventure exists so
                // GetAdventureFromId finds it.
                AdventureBuilder.EnsureRegistered();
            }

            public static void Postfix(Il2CppAssets.Scripts.Models.Profile.MapSave.MapSaveDataModel saveData)
            {
                if (saveData == null || saveData.mapInfo == null) return;
                string adventureId = saveData.mapInfo.adventureId;
                if (!Core.IsCustom(adventureId)) return;

                AdventureManager manager = AdventureManager.instance;
                if (manager == null) return;
                AdventureData current = manager.GetCurrentAdventure();
                if (current == null || current.idName != adventureId || current.mapData == null) return;

                int saved = ProgressStore.GetLastMapIndex(adventureId);
                if (saved < 0 || saved >= current.mapData.Count) return;
                AdventureData.MapData map = current.mapData[saved];
                if (map == null || !string.Equals(map.GetMapName(), saveData.mapInfo.mapName, StringComparison.OrdinalIgnoreCase)) return;

                if (manager.GetCurrentAdventureMapIndex() != saved)
                {
                    manager.SetCurrentAdventureMapIndex(saved);
                    MelonLogger.Msg($"[customContent] Resuming '{adventureId}' map {saved}.");
                }
            }
        }
    }
}
