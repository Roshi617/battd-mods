// customContentBATTD / Core.cs
// MelonLoader 0.7.1, net6.0, Il2Cpp interop, Bloons Adventure Time TD (Unity 2018.4.10)
//
// customAdventuresBATTD + customMapsBATTD merged into one mod.
//
//   - Custom adventures ("mod_custom1", "mod_custom2", ...; up to 4 maps each) built from existing maps and/or PNG custom maps,
//     shown on a zone screen, with progress kept out of the cloud-synced profile.
//   - Custom maps live in UserData/CustomMaps/<folder>/ (map.json + image). Add one to the
//     adventure with "custom:<folder>" in the Maps setting. It borrows its host map's scene and
//     round set, and only replaces the host when that adventure entry is played, so the real
//     host map plays normally everywhere else.
//   - Custom maps show their own name and thumbnail on the kingdom map list and the pre-game
//     setup screen.
//
// Extra build references (MelonLoader/Il2CppAssemblies), on top of the usual ones:
//   Il2CppUnityEngine.ImageConversionModule.dll (PNG decoding)
//   Il2CppUnityEngine.UI.dll / Il2CppUnityTextMeshPro (Image / TMP_Text, already used before)
//
// Settings stay in the [customAdventuresBATTD] section of MelonPreferences.cfg and progress in
// UserData/customAdventuresBATTD_progress.json, so nothing from the old mod is lost.
// Remove customAdventuresBATTD.dll and customMapsBATTD.dll from Mods when installing this.
//
// Files: Core.cs (entry, settings), AdventureBuilder.cs (building the adventure),
// AdventurePatches.cs (zone figure, text, thumbnails, progress, resume), ProgressStore.cs,
// CustomMaps.cs (custom map entries + InitMap hook), MapBuilder.cs (map.json -> MapModel).

using System;
using System.IO;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;

[assembly: MelonInfo(typeof(customContentBATTD.Core), "customContentBATTD", "0.2.0", "xenia617", null)]
[assembly: MelonGame("Ninja Kiwi", "Bloons Adventure Time TD")]

namespace customContentBATTD
{
    public class Core : MelonMod
    {
        public const string CustomPrefix = "mod_";

        internal static MelonPreferences_Entry<string> ZoneName;
        internal static MelonPreferences_Entry<string> SourceAdventure;
        internal static MelonPreferences_Entry<string> MapList;
        internal static MelonPreferences_Entry<float> OffsetX;
        internal static MelonPreferences_Entry<float> OffsetZ;
        internal static MelonPreferences_Entry<string> Title;
        internal static MelonPreferences_Entry<string> Info;
        internal static MelonPreferences_Entry<string> ExtraGroups;
        internal static MelonPreferences_Entry<int> MapsPerAdventure;

        internal static string ProgressPath
        {
            get { return Path.Combine(MelonEnvironment.UserDataDirectory, "customAdventuresBATTD_progress.json"); }
        }

        internal static bool IsCustom(string adventureId)
        {
            return adventureId != null && adventureId.StartsWith(CustomPrefix, StringComparison.Ordinal);
        }

        public override void OnInitializeMelon()
        {
            // Same category name as customAdventuresBATTD, so existing settings carry over.
            MelonPreferences_Category cat = MelonPreferences.CreateCategory("customAdventuresBATTD");
            ZoneName = cat.CreateEntry("Zone", "Grasslands",
                description: "Zone to show the custom adventure in (Grasslands, Candy, Ice, Badlands, FireKingdom, Lemongrab, UnderwaterCity, Swamp, LumpySpace)");
            SourceAdventure = cat.CreateEntry("SourceAdventure", "",
                description: "idName of the adventure to clone as a template (blank = first adventure in the zone). F9 lists ids");
            MapList = cat.CreateEntry("Maps", "",
                description: "Maps, comma separated: adventureId:mapIndex for a game map, custom:<folder> for a map in UserData/CustomMaps. " +
                             "e.g. DungeonTrain:1,custom:example. Blank = first map of every adventure in the zone, then every custom map");
            OffsetX = cat.CreateEntry("FigureOffsetX", 3f, description: "Zone screen: X offset of the new figure from the template figure");
            OffsetZ = cat.CreateEntry("FigureOffsetZ", 0f, description: "Zone screen: Z offset of the new figure from the template figure");
            Title = cat.CreateEntry("Title", "Custom Adventure", description: "Adventure title shown on the zone and map screens (numbered when there are several)");
            Info = cat.CreateEntry("Info", "A modded adventure stitched together from existing maps.",
                description: "Adventure description text");
            ExtraGroups = cat.CreateEntry("ExtraGroups", "",
                description: "Extra bloon groups appended to rounds: mapIndex:round:bloon:count[:spacingSeconds], ';' separated. " +
                             "mapIndex is the position in the Maps list (0-based), round is 1-based. e.g. 2:40:Moab:3:2");

            MapsPerAdventure = cat.CreateEntry("MapsPerAdventure", 4,
                description: "Maps per custom adventure (1-4; the game only has screen layouts for up to 4). Longer Maps lists become several adventures, each with its own figure");

            Trace.Start();
            ProgressStore.Load(ProgressPath);
            Directory.CreateDirectory(CustomMaps.Root);
            ThumbnailLoadPatch.Apply(HarmonyInstance);

            LoggerInstance.Msg($"customContent 0.2 loaded. Zone={ZoneName.Value}. Custom maps folder: {CustomMaps.Root}. F9 = list adventures and maps.");
        }

        public override void OnUpdate()
        {
            if (Input.GetKeyDown(KeyCode.F9))
            {
                AdventureBuilder.DumpAdventures();
            }

            // Register as soon as AdventureManager exists, so lookups by id work everywhere
            // (zone screen, game start, resume), not only after the zone screen opens.
            AdventureBuilder.EnsureRegistered();
        }
    }

    // Crash-proof trace: MelonLoader's log often doesn't flush when the game dies, so each line
    // is written and flushed straight to Desktop/customContentBATTD_trace.txt. The last line in
    // the file is the last step that completed before a crash.
    internal static class Trace
    {
        private static StreamWriter writer;

        public static void Start()
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                                           "customContentBATTD_trace.txt");
                writer = new StreamWriter(path, false) { AutoFlush = true };
                Write("trace started");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[customContent] Could not open trace file: " + e.Message);
            }
        }

        public static void Write(string line)
        {
            if (writer == null) return;
            try
            {
                writer.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {line}");
            }
            catch (Exception)
            {
                // Tracing must never break the mod.
            }
        }
    }
}
