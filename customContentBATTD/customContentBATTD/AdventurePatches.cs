// customContentBATTD / AdventurePatches.cs
//
// Zone screen figure, adventure/map text, map thumbnails and progress isolation.

using System;
using System.Reflection;
using HarmonyLib;
using Il2CppAssets.Scripts.Models.Profile;
using Il2CppAssets.Scripts.Models.Types;
using Il2CppAssets.Scripts.Unity.Adventures;
using Il2CppAssets.Scripts.Unity.Player;
using Il2CppAssets.Scripts.Unity.UI;
using Il2CppAssets.Scripts.Unity.UI.Frontend.KingdomMenu;
using MelonLoader;
using UnityEngine;

namespace customContentBATTD
{
    // ---------------------------------------------------------------- zone screen figure
    //
    // Each zone screen is a 3D scene. FrontendZone.SetupAdventureList() walks every child of
    // adventuresRoot, takes its AdventureInfoObject (the clickable character figure), and keeps
    // it only if IsAdventureListedInZone. A clone of the first figure is pointed at our adventure.

    [HarmonyPatch(typeof(FrontendZone), nameof(FrontendZone.SetupAdventureList))]
    public static class SetupAdventureListPatch
    {
        public static void Prefix(FrontendZone __instance)
        {
            if (!AdventureBuilder.IsRegistered) return;
            if (__instance.zone != AdventureBuilder.CustomZone) return;

            GameObject root = __instance.adventuresRoot;
            if (root == null) return;
            Transform rootTransform = root.transform;

            AdventureInfoObject template = null;
            for (int i = 0; i < rootTransform.childCount; i++)
            {
                AdventureInfoObject info = rootTransform.GetChild(i).GetComponent<AdventureInfoObject>();
                if (info == null || info.adventureData == null) continue;
                if (Core.IsCustom(info.adventureData.idName)) return; // already added for this scene
                if (template == null) template = info;
            }

            if (template == null)
            {
                MelonLogger.Warning("[customContent] No adventure figure found in this zone to copy.");
                return;
            }

            // One figure per custom adventure, each a further offset step from the template.
            for (int k = 0; k < AdventureBuilder.CustomAdventures.Count; k++)
            {
                AdventureData adventure = AdventureBuilder.CustomAdventures[k];
                GameObject clone = UnityEngine.Object.Instantiate(template.gameObject, rootTransform);
                clone.name = adventure.idName;
                float step = k + 1;
                clone.transform.localPosition = template.transform.localPosition + new Vector3(Core.OffsetX.Value * step, 0f, Core.OffsetZ.Value * step);
                clone.GetComponent<AdventureInfoObject>().adventureData = adventure;
            }
        }
    }

    // ---------------------------------------------------------------- adventure text
    //
    // AdventureData.GetDisplayTitleStr / GetDisplayInfoStr build "<idName>_Title" / "_Info" and
    // look them up in LocalizationManager. Two screens build the key themselves instead
    // (KingdomMenuPopup.PopulateScroller, AdventureStoryInfoPopup.SetAdventureData); after they
    // run, any "not found" text for our keys in their TMP_Text children is replaced.
    // Don't patch LocalizationManager.GetText / TryGetText: hot path, and TryGetText's out string
    // crashed the game at startup.

    internal static class ModText
    {
        public static void Replace(GameObject root)
        {
            if (root == null) return;
            var texts = root.GetComponentsInChildren<Il2CppTMPro.TMP_Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                Il2CppTMPro.TMP_Text label = texts[i];
                if (label == null) continue;
                string current = label.text;
                if (string.IsNullOrEmpty(current) || !current.Contains(Core.CustomPrefix)) continue;

                for (int k = 0; k < AdventureBuilder.CustomAdventures.Count; k++)
                {
                    string id = AdventureBuilder.CustomAdventures[k].idName;
                    // Match "<id>_Title" / "<id>_Info" whole, so mod_custom1 doesn't match mod_custom10.
                    if (current.Contains(id + "_Title")) { label.text = AdventureBuilder.TitleFor(k); break; }
                    if (current.Contains(id + "_Info")) { label.text = Core.Info.Value; break; }
                }
            }
        }
    }

    [HarmonyPatch(typeof(Il2CppAssets.Scripts.Unity.UI.InGame.KingdomMenuPopup),
                  nameof(Il2CppAssets.Scripts.Unity.UI.InGame.KingdomMenuPopup.PopulateScroller))]
    public static class KingdomMenuTextPatch
    {
        public static void Postfix(Il2CppAssets.Scripts.Unity.UI.InGame.KingdomMenuPopup __instance)
        {
            if (__instance != null) ModText.Replace(__instance.gameObject);
        }
    }

    [HarmonyPatch(typeof(AdventureStoryInfoPopup), nameof(AdventureStoryInfoPopup.SetAdventureData))]
    public static class StoryInfoTextPatch
    {
        public static void Postfix(AdventureStoryInfoPopup __instance)
        {
            if (__instance != null) ModText.Replace(__instance.gameObject);
        }
    }

    [HarmonyPatch(typeof(AdventureData), nameof(AdventureData.GetDisplayTitleStr))]
    public static class DisplayTitlePatch
    {
        public static bool Prefix(AdventureData __instance, ref string __result)
        {
            int index = __instance == null ? -1 : AdventureBuilder.IndexOf(__instance.idName);
            if (index < 0) return true;
            __result = AdventureBuilder.TitleFor(index);
            return false;
        }
    }

    [HarmonyPatch(typeof(AdventureData), nameof(AdventureData.GetDisplayInfoStr))]
    public static class DisplayInfoPatch
    {
        public static bool Prefix(AdventureData __instance, ref string __result)
        {
            if (__instance == null || AdventureBuilder.IndexOf(__instance.idName) < 0) return true;
            __result = Core.Info.Value;
            return false;
        }
    }

    // ---------------------------------------------------------------- custom map name
    //
    // MapData.GetLocalisedMapName is what the kingdom list rows, the pre-game setup screen and
    // other map labels show. Custom map entries return map.json's "name" instead of the host's.

    [HarmonyPatch(typeof(AdventureData.MapData), nameof(AdventureData.MapData.GetLocalisedMapName))]
    public static class CustomMapNamePatch
    {
        public static bool Prefix(AdventureData.MapData __instance, ref string __result)
        {
            CustomMapEntry entry = CustomMaps.Find(__instance);
            if (entry == null) return true;
            __result = entry.Definition.Name;
            return false;
        }
    }

    // ---------------------------------------------------------------- kingdom list thumbnails
    //
    // KingdomMenuPopup.UpdateVisibleThumbnails starts KingdomMapProgress.LoadThumbnailAsync for
    // rows scrolled into view (unless GetCurrentlyLoading / GetLoadComplete) and calls
    // UnloadThumbnail for rows scrolled out. The coroutine loads MapData.thumbnailImage from its
    // asset bundle, then sets mapThumbnail.sprite, hides the spinner and shows the reward icons.
    // UnloadThumbnail calls Resources.UnloadAsset(sprite.texture) unless the sprite is null.
    //
    // Custom map rows: the coroutine runs normally (loading the host's thumbnail keeps all the
    // other row UI right), and when it finishes a postfix swaps in the custom thumbnail.
    // UnloadThumbnail must never unload that texture, so its sprite is dropped first.
    //
    // Shared textures: the custom adventure reuses existing maps, so its rows load the SAME
    // Texture2D as the original adventure's rows; whichever row unloads first would blank the
    // other. If another live row still shows the texture, this row just drops its sprite.

    [HarmonyPatch(typeof(KingdomMapProgress), nameof(KingdomMapProgress.UnloadThumbnail))]
    public static class ThumbnailUnloadPatch
    {
        public static void Prefix(KingdomMapProgress __instance)
        {
            if (__instance == null) return;
            var image = __instance.mapThumbnail;
            if (image == null || image.sprite == null) return;

            if (CustomMaps.Find(__instance.mapData) != null)
            {
                image.sprite = null; // our thumbnail texture stays loaded for next time
                return;
            }

            Texture2D texture = image.sprite.texture;
            if (texture == null) return;

            var rows = UnityEngine.Object.FindObjectsOfType<KingdomMapProgress>();
            for (int i = 0; i < rows.Length; i++)
            {
                var other = rows[i];
                if (other == null || other.Pointer == __instance.Pointer) continue;
                var otherImage = other.mapThumbnail;
                if (otherImage == null || otherImage.sprite == null) continue;
                if (otherImage.sprite.texture == texture)
                {
                    image.sprite = null; // keep the shared texture alive for the other row
                    return;
                }
            }
        }
    }

    // Patched by hand: the coroutine is a compiler-generated nested class
    // (<LoadThumbnailAsync>d__40, renamed by Il2CppInterop), so it's found by name at runtime
    // rather than spelled out in an attribute.
    internal static class ThumbnailLoadPatch
    {
        private static PropertyInfo ownerProperty;

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                Type iterator = null;
                foreach (Type nested in typeof(KingdomMapProgress).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (nested.Name.Contains("LoadThumbnailAsync")) { iterator = nested; break; }
                }
                if (iterator == null)
                {
                    MelonLogger.Warning("[customContent] LoadThumbnailAsync coroutine type not found; custom map thumbnails won't show in the map list.");
                    return;
                }

                foreach (PropertyInfo property in iterator.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (property.Name.Contains("4__this")) { ownerProperty = property; break; }
                }

                MethodInfo moveNext = null;
                foreach (MethodInfo method in iterator.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (method.Name.EndsWith("MoveNext", StringComparison.Ordinal) && method.GetParameters().Length == 0) { moveNext = method; break; }
                }

                if (ownerProperty == null || moveNext == null)
                {
                    MelonLogger.Warning($"[customContent] {iterator.Name}: owner field or MoveNext not found; custom map thumbnails won't show in the map list.");
                    return;
                }

                harmony.Patch(moveNext, postfix: new HarmonyMethod(typeof(ThumbnailLoadPatch), nameof(Postfix)));
                Trace.Write($"thumbnails: patched {iterator.Name}.{moveNext.Name} (owner {ownerProperty.Name})");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[customContent] Could not patch the map list thumbnail loader: " + e.Message);
            }
        }

        public static void Postfix(object __instance, bool __result)
        {
            if (__result) return; // still loading
            try
            {
                KingdomMapProgress row = ownerProperty.GetValue(__instance) as KingdomMapProgress;
                if (row == null) return;
                CustomMapEntry entry = CustomMaps.Find(row.mapData);
                if (entry == null || entry.Thumbnail == null) return;

                if (row.mapThumbnail != null) row.mapThumbnail.sprite = entry.Thumbnail;
                if (row.loadingSpinner != null) row.loadingSpinner.SetActive(false);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[customContent] Custom thumbnail swap failed: " + e.Message);
            }
        }
    }

    // Pre-game setup screen: ResetDisplay sets the map name (GetLocalisedMapName, patched above)
    // and mapThumbnail.sprite synchronously, so a postfix can swap the thumbnail.
    [HarmonyPatch(typeof(Il2CppAssets.Scripts.Unity.UI_New.AdventureSetup), "ResetDisplay")]
    public static class SetupScreenThumbnailPatch
    {
        public static void Postfix(Il2CppAssets.Scripts.Unity.UI_New.AdventureSetup __instance, AdventureData.MapData currentMap)
        {
            CustomMapEntry entry = CustomMaps.Find(currentMap);
            if (entry == null || entry.Thumbnail == null || __instance == null) return;
            if (__instance.mapThumbnail != null) __instance.mapThumbnail.sprite = entry.Thumbnail;
        }
    }

    // Adventure screen (the scroll with the numbered map cards): each card is a TrackInfoObject.
    // Initialise(onSelected, mapData, progress, displayIndex) loads the thumbnail synchronously
    // into its 'thumbnail' Image, so a postfix can swap it.
    [HarmonyPatch(typeof(TrackInfoObject), nameof(TrackInfoObject.Initialise))]
    public static class AdventureCardThumbnailPatch
    {
        public static void Postfix(TrackInfoObject __instance, AdventureData.MapData mapData)
        {
            CustomMapEntry entry = CustomMaps.Find(mapData);
            if (entry == null || entry.Thumbnail == null || __instance == null) return;
            if (__instance.thumbnail != null) __instance.thumbnail.sprite = entry.Thumbnail;
        }
    }

    // ---------------------------------------------------------------- progress isolation
    //
    // Progress lives in ProfileModel.AdventureData.adventureProgress, which is saved locally AND
    // auto-synced to Ninja Kiwi's LiNK cloud. Every write goes through
    // AdventureTimePlayer.GetOrCreateAdventureProgressData; reads go through
    // GetAdventureProgressData and GetMapProgressForAdventure. "mod_" ids go to ProgressStore.

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.GetOrCreateAdventureProgressData))]
    public static class GetOrCreateProgressPatch
    {
        public static bool Prefix(string adventureID, int adventureTotalMapCount, ref ProfileModel.AdventureProgress __result)
        {
            if (!Core.IsCustom(adventureID)) return true;
            __result = ProgressStore.GetOrCreate(adventureID, adventureTotalMapCount);
            return false;
        }
    }

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.GetAdventureProgressData))]
    public static class GetProgressPatch
    {
        public static bool Prefix(string adventureID, ref ProfileModel.AdventureProgress __result)
        {
            if (!Core.IsCustom(adventureID)) return true;
            __result = ProgressStore.Get(adventureID);
            return false;
        }
    }

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.GetMapProgressForAdventure))]
    public static class GetMapProgressPatch
    {
        public static bool Prefix(string adventureID, ref int __result)
        {
            if (!Core.IsCustom(adventureID)) return true;
            ProfileModel.AdventureProgress progress = ProgressStore.Get(adventureID);
            __result = progress == null ? 0 : progress.GetMapCompleteCount();
            return false;
        }
    }

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.SetAdventureCompleteLevel))]
    public static class CompleteLevelPatch
    {
        public static void Postfix(GameDifficulty difficulty, string adventureId, int mapIndex)
        {
            if (!Core.IsCustom(adventureId)) return;
            ProgressStore.Save(Core.ProgressPath);
            MelonLogger.Msg($"[customContent] '{adventureId}' map {mapIndex} completed on {difficulty} (saved to mod file).");
        }
    }

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.UnlockAdventure))]
    public static class UnlockPatch
    {
        public static void Postfix(string adventureID)
        {
            if (Core.IsCustom(adventureID)) ProgressStore.Save(Core.ProgressPath);
        }
    }

    [HarmonyPatch(typeof(AdventureTimePlayer), nameof(AdventureTimePlayer.SetAdventureSeenData))]
    public static class SeenPatch
    {
        public static void Postfix(string adventureId)
        {
            if (Core.IsCustom(adventureId)) ProgressStore.Save(Core.ProgressPath);
        }
    }
}
