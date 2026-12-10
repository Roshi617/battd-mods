// customContentBATTD / AdventureBuilder.cs
//
// How the game does it (from GameAssembly.dll):
//   - AdventureManager.instance.dataList (AdventureDataList) holds one ZoneAdventures list per
//     eZone. AdventureManager.IsAdventureListedInZone(data, zone) checks that list.
//   - An AdventureData is a ScriptableObject: idName, unlockDependencies, mapData
//     (List<MapData>: mapPath scene + roundSet + reward overrides + skulls + thumbnail),
//     story scripts, chest rewards.
//
// The custom adventure is a clone of a real one (so reward tables etc. are valid), with id
// "mod_custom1", no story or unlock requirements, and a map list built from the Maps setting.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2CppAssets.Scripts.Unity.Adventures;
using Il2CppAssets.Scripts.Unity.Rounds;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;

namespace customContentBATTD
{
    internal static class AdventureBuilder
    {
        // The adventure screen picks its card layout prefab by map count
        // (FrontendAdventure.trackInfoLayoutPrefabs[mapCount - 1]) and the game only ships layouts
        // for 1-4 maps (no vanilla adventure has more). A longer Maps list is split into several
        // adventures: mod_custom1, mod_custom2, ... each with up to MapsPerAdventure maps.
        public const int MaxMapsPerAdventure = 4;

        public static readonly List<AdventureData> CustomAdventures = new List<AdventureData>();
        public static eZone CustomZone = eZone.Grasslands;

        private static bool done;

        public static bool IsRegistered
        {
            get { return CustomAdventures.Count > 0; }
        }

        public static string AdventureId(int index)
        {
            return "mod_custom" + (index + 1);
        }

        /// <summary>Position of a custom adventure id in CustomAdventures, or -1.</summary>
        public static int IndexOf(string adventureId)
        {
            if (adventureId == null) return -1;
            for (int i = 0; i < CustomAdventures.Count; i++)
            {
                if (CustomAdventures[i].idName == adventureId) return i;
            }
            return -1;
        }

        public static string TitleFor(int index)
        {
            return CustomAdventures.Count <= 1 ? Core.Title.Value : $"{Core.Title.Value} {index + 1}";
        }

        public static void EnsureRegistered()
        {
            if (done || AdventureManager.instance == null) return;
            try
            {
                TryRegister();
            }
            catch (Exception e)
            {
                Trace.Write("register: EXCEPTION " + e);
                MelonLogger.Error("[customContent] Registering the custom adventure failed: " + e);
                done = true;
            }
        }

        private static void GiveUp(string message)
        {
            MelonLogger.Error("[customContent] " + message);
            done = true;
        }

        private static void TryRegister()
        {
            Trace.Write("register: start");
            AdventureManager manager = AdventureManager.instance;

            eZone zone;
            if (!Enum.TryParse(Core.ZoneName.Value, true, out zone) || zone == eZone.None)
            {
                GiveUp($"Unknown zone '{Core.ZoneName.Value}'.");
                return;
            }
            CustomZone = zone;

            var zoneList = manager.GetAdventuresForZone(zone);
            if (zoneList == null || zoneList.zoneAdventures == null || zoneList.zoneAdventures.Count == 0)
            {
                Trace.Write("register: zone list not ready, retrying");
                return; // data not loaded yet; retry next frame
            }

            AdventureData template = null;
            if (!string.IsNullOrWhiteSpace(Core.SourceAdventure.Value))
            {
                template = manager.GetAdventureFromId(Core.SourceAdventure.Value.Trim());
                if (template == null)
                {
                    MelonLogger.Warning($"[customContent] SourceAdventure '{Core.SourceAdventure.Value}' not found, using the zone's first adventure.");
                }
            }
            if (template == null) template = zoneList.zoneAdventures[0];
            Trace.Write($"register: template '{template.idName}'");

            List<AdventureData.MapData> maps = BuildMapList(manager, zoneList);
            Trace.Write($"register: {maps.Count} maps built");
            ApplyExtraGroups(maps);
            if (maps.Count == 0)
            {
                GiveUp("No valid maps for the custom adventure; check the Maps setting.");
                return;
            }

            int perAdventure = Math.Max(1, Math.Min(MaxMapsPerAdventure, Core.MapsPerAdventure.Value));
            for (int start = 0, index = 0; start < maps.Count; start += perAdventure, index++)
            {
                int count = Math.Min(perAdventure, maps.Count - start);
                AdventureData custom = CreateAdventure(template, AdventureId(index), maps.GetRange(start, count));
                zoneList.zoneAdventures.Add(custom);
                CustomAdventures.Add(custom);
                MelonLogger.Msg($"[customContent] Registered '{custom.idName}' in {zone}: maps {start}-{start + count - 1} of the Maps list (template '{template.idName}').");
            }
            done = true;
            Trace.Write("register: done");
        }

        private static AdventureData CreateAdventure(AdventureData template, string id, List<AdventureData.MapData> maps)
        {
            // Instantiate serialises the template into a new object, so every list on the clone
            // is its own copy: clearing them never touches the original adventure.
            AdventureData custom = UnityEngine.Object.Instantiate(template);
            custom.name = id;
            custom.idName = id;
            if (custom.unlockDependencies != null) custom.unlockDependencies.Clear();
            if (custom.unlockTowerDependencies != null) custom.unlockTowerDependencies.Clear();

            // Story dialogue belongs to the template's characters and maps; drop it.
            custom.adventureIntroScript = null;
            custom.adventureOutroScript = null;
            if (custom.mapOutros != null) custom.mapOutros.Clear();
            if (custom.mapInGameIntros != null) custom.mapInGameIntros.Clear();
            custom.isStoryAdventure = false;

            custom.mapData.Clear();
            for (int i = 0; i < maps.Count; i++) custom.mapData.Add(maps[i]);

            // Not a scene object, so DontDestroyOnLoad doesn't apply; this stops
            // Resources.UnloadUnusedAssets from destroying it between scenes.
            custom.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return custom;
        }

        private static List<AdventureData.MapData> BuildMapList(AdventureManager manager, AdventureDataList.ZoneAdventures zoneList)
        {
            var result = new List<AdventureData.MapData>();
            string spec = Core.MapList.Value == null ? "" : Core.MapList.Value.Trim();

            if (spec.Length == 0)
            {
                for (int i = 0; i < zoneList.zoneAdventures.Count; i++)
                {
                    AdventureData adv = zoneList.zoneAdventures[i];
                    if (adv == null || adv.mapData == null || adv.mapData.Count == 0) continue;
                    if (Core.IsCustom(adv.idName)) continue;
                    if (adv.idName == "Tutorial") continue; // TutorialRoundSet only plays 5 rounds
                    result.Add(CopyMap(adv.mapData[0]));
                }

                List<string> folders = CustomMaps.ListFolders();
                for (int i = 0; i < folders.Count; i++)
                {
                    AdventureData.MapData custom = CustomMaps.CreateMapData(manager, folders[i]);
                    if (custom != null) result.Add(custom);
                }
                return result;
            }

            string[] entries = spec.Split(',');
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i].Trim();
                if (entry.Length == 0) continue;

                if (entry.StartsWith(CustomMaps.EntryPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string folder = entry.Substring(CustomMaps.EntryPrefix.Length).Trim();
                    AdventureData.MapData custom = CustomMaps.CreateMapData(manager, folder);
                    if (custom != null) result.Add(custom);
                    continue;
                }

                int colon = entry.LastIndexOf(':');
                int index;
                if (colon <= 0 || !int.TryParse(entry.Substring(colon + 1), out index))
                {
                    MelonLogger.Warning($"[customContent] Bad map entry '{entry}', expected adventureId:mapIndex or custom:<folder>.");
                    continue;
                }

                string advId = entry.Substring(0, colon).Trim();
                AdventureData adv = manager.GetAdventureFromId(advId);
                if (adv == null || adv.mapData == null || index < 0 || index >= adv.mapData.Count)
                {
                    MelonLogger.Warning($"[customContent] Map '{entry}' not found (adventure missing or index out of range).");
                    continue;
                }
                result.Add(CopyMap(adv.mapData[index]));
            }
            return result;
        }

        // A new MapData object, so editing it later never changes the original adventure, and so
        // every entry has its own identity (custom map entries are looked up by it).
        public static AdventureData.MapData CopyMap(AdventureData.MapData source)
        {
            var copy = new AdventureData.MapData();
            copy.mapPath = source.mapPath;
            copy.roundSet = source.roundSet;
            copy.rewardOverride = source.rewardOverride;
            copy.xpRewardOverride = source.xpRewardOverride;
            copy.difficultySkulls = source.difficultySkulls;
            copy.thumbnailImage = source.thumbnailImage;
            return copy;
        }

        // ---------------------------------------------------------------- extra bloon groups
        //
        // RoundSetData.roundSet (RoundSet, its own ScriptableObject) -> rounds (List<RoundData>)
        // -> bloonGroups (List<BloonGroupData>: bloon id string, count, start, duration).
        // The map's RoundSetData is shared with the original adventure, so it is cloned first:
        // Instantiate(RoundSetData) would still point at the ORIGINAL RoundSet, so that is cloned
        // too. RoundData / BloonGroupData are plain serialised classes, deep-copied by Instantiate.

        private static readonly Dictionary<IntPtr, RoundSetData> clonedRoundSets = new Dictionary<IntPtr, RoundSetData>();

        private static void ApplyExtraGroups(List<AdventureData.MapData> maps)
        {
            string spec = Core.ExtraGroups.Value == null ? "" : Core.ExtraGroups.Value.Trim();
            if (spec.Length == 0) return;

            string[] entries = spec.Split(';');
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i].Trim();
                if (entry.Length == 0) continue;
                string[] parts = entry.Split(':');

                int mapIndex, roundNumber, count;
                float spacing = 1.5f;
                if (parts.Length < 4
                    || !int.TryParse(parts[0], out mapIndex)
                    || !int.TryParse(parts[1], out roundNumber)
                    || !int.TryParse(parts[3], out count)
                    || (parts.Length >= 5 && !float.TryParse(parts[4], System.Globalization.NumberStyles.Float,
                                                             System.Globalization.CultureInfo.InvariantCulture, out spacing)))
                {
                    MelonLogger.Warning($"[customContent] Bad ExtraGroups entry '{entry}', expected mapIndex:round:bloon:count[:spacingSeconds].");
                    continue;
                }
                string bloon = parts[2].Trim();

                if (mapIndex < 0 || mapIndex >= maps.Count)
                {
                    MelonLogger.Warning($"[customContent] ExtraGroups '{entry}': map index {mapIndex} out of range (adventure has {maps.Count} maps).");
                    continue;
                }

                RoundSetData roundSetData = GetOrCloneRoundSet(maps[mapIndex]);
                if (roundSetData == null) continue;

                var rounds = roundSetData.roundSet.rounds;
                int roundIndex = roundNumber - 1;
                if (roundIndex < 0 || roundIndex >= rounds.Count)
                {
                    MelonLogger.Warning($"[customContent] ExtraGroups '{entry}': round {roundNumber} out of range (round set has {rounds.Count}).");
                    continue;
                }

                RoundData round = rounds[roundIndex];

                // Start right after the last existing group ends.
                float lastEnd = 0f;
                for (int g = 0; g < round.bloonGroups.Count; g++)
                {
                    BloonGroupData existing = round.bloonGroups[g];
                    if (existing == null) continue;
                    float end = existing.start + existing.duration;
                    if (end > lastEnd) lastEnd = end;
                }

                var group = new BloonGroupData();
                group.groupName = $"mod_{bloon}_x{count}";
                group.bloon = bloon;
                group.count = count;
                group.start = lastEnd + 1f;
                group.duration = count <= 1 ? 0f : spacing * (count - 1);
                round.bloonGroups.Add(group);

                LogRound($"map {mapIndex} round {roundNumber}", round);
                WarnIfUnknownBloon(bloon);
            }
        }

        private static RoundSetData GetOrCloneRoundSet(AdventureData.MapData map)
        {
            RoundSetData existing;
            if (clonedRoundSets.TryGetValue(map.Pointer, out existing)) return existing;

            RoundSetData original = map.roundSet;
            if (original == null || original.roundSet == null || original.roundSet.rounds == null)
            {
                MelonLogger.Warning($"[customContent] Map '{map.GetMapName()}' has no round set to edit.");
                return null;
            }

            RoundSetData clone = UnityEngine.Object.Instantiate(original);
            clone.name = original.name + "_mod";
            clone.roundSet = UnityEngine.Object.Instantiate(original.roundSet);
            clone.roundSet.name = original.roundSet.name + "_mod";
            clone.hideFlags = HideFlags.DontUnloadUnusedAsset;
            clone.roundSet.hideFlags = HideFlags.DontUnloadUnusedAsset;

            map.roundSet = clone;
            clonedRoundSets[map.Pointer] = clone;
            return clone;
        }

        private static void LogRound(string label, RoundData round)
        {
            var sb = new StringBuilder();
            sb.Append($"[customContent] {label}: ");
            for (int g = 0; g < round.bloonGroups.Count; g++)
            {
                BloonGroupData group = round.bloonGroups[g];
                if (group == null) continue;
                sb.Append($"[{group.bloon} x{group.count} @{group.start:0.##}s +{group.duration:0.##}s] ");
            }
            MelonLogger.Msg(sb.ToString());
        }

        private static bool knownBloonsScanned;
        private static readonly HashSet<string> knownBloons = new HashSet<string>();

        // Check bloon ids against every id the game's own round sets use, so a typo shows up in
        // the log instead of as a silent empty group.
        private static void WarnIfUnknownBloon(string bloon)
        {
            if (!knownBloonsScanned)
            {
                knownBloonsScanned = true;
                var sets = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<RoundSetData>());
                for (int s = 0; s < sets.Length; s++)
                {
                    RoundSetData data = sets[s].Cast<RoundSetData>();
                    if (data.roundSet == null || data.roundSet.rounds == null) continue;
                    for (int r = 0; r < data.roundSet.rounds.Count; r++)
                    {
                        RoundData round = data.roundSet.rounds[r];
                        if (round == null || round.bloonGroups == null) continue;
                        for (int g = 0; g < round.bloonGroups.Count; g++)
                        {
                            BloonGroupData group = round.bloonGroups[g];
                            if (group != null && group.bloon != null) knownBloons.Add(group.bloon);
                        }
                    }
                }
                var sorted = new List<string>(knownBloons);
                sorted.Sort(StringComparer.Ordinal);
                Trace.Write("rounds: bloon ids used by the game: " + string.Join(", ", sorted));
            }

            if (!knownBloons.Contains(bloon))
            {
                MelonLogger.Warning($"[customContent] Bloon id '{bloon}' isn't used anywhere in the game's round sets; " +
                                    "it may spawn nothing. The trace file lists every id the game uses.");
            }
        }

        // ---------------------------------------------------------------- F9 discovery

        public static void DumpAdventures()
        {
            AdventureManager manager = AdventureManager.instance;
            if (manager == null)
            {
                MelonLogger.Warning("[customContent] AdventureManager not ready yet.");
                return;
            }

            var sb = new StringBuilder(32 * 1024);
            foreach (eZone zone in Enum.GetValues(typeof(eZone)))
            {
                if (zone == eZone.None) continue;
                var zoneList = manager.GetAdventuresForZone(zone);
                if (zoneList == null || zoneList.zoneAdventures == null) continue;

                sb.AppendLine($"=== {zone} ({zoneList.zoneAdventures.Count} adventures)");
                for (int a = 0; a < zoneList.zoneAdventures.Count; a++)
                {
                    AdventureData adv = zoneList.zoneAdventures[a];
                    if (adv == null) continue;
                    int deps = adv.unlockDependencies == null ? 0 : adv.unlockDependencies.Count;
                    sb.AppendLine($"  {adv.idName}  maps={(adv.mapData == null ? 0 : adv.mapData.Count)} difficulty={adv.adventureOverallDifficulty} unlockDeps={deps}");
                    if (adv.mapData == null) continue;
                    for (int m = 0; m < adv.mapData.Count; m++)
                    {
                        AdventureData.MapData map = adv.mapData[m];
                        if (map == null) continue;
                        CustomMapEntry custom = CustomMaps.Find(map);
                        string customNote = custom == null ? "" : $"  CUSTOM '{custom.FolderName}' ({custom.Definition.Name})";
                        sb.AppendLine($"    {adv.idName}:{m}  map='{map.GetMapName()}' path='{map.mapPath}' roundSet='{(map.roundSet == null ? "null" : map.roundSet.name)}' skulls={map.difficultySkulls}{customNote}");
                    }
                }
            }

            sb.AppendLine();
            sb.AppendLine($"=== Custom map folders in {CustomMaps.Root}");
            List<string> folders = CustomMaps.ListFolders();
            for (int i = 0; i < folders.Count; i++) sb.AppendLine($"  custom:{folders[i]}");

            string path = Path.Combine(MelonEnvironment.UserDataDirectory, "customContentBATTD_adventures.txt");
            File.WriteAllText(path, sb.ToString());
            MelonLogger.Msg($"[customContent] Adventure list written to {path}");
        }
    }
}
