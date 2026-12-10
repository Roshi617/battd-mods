// customContentBATTD / ProgressStore.cs
//
// Progress for "mod_" adventures. The AdventureProgress objects are real game objects (so the
// game's own HasCompleted / SetMapComplete logic runs on them) but are never inserted into the
// profile dictionary (ProfileModel.AdventureData.adventureProgress), so they never reach the
// LiNK cloud save. Saved to UserData/customAdventuresBATTD_progress.json instead.
// Also remembers the last map index started in each custom adventure, for resuming saved games.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Il2CppAssets.Scripts.Models.Profile;
using MelonLoader;

namespace customContentBATTD
{
    internal static class ProgressStore
    {
        private sealed class SavedProgress
        {
            public List<int> MapCompletionFlags { get; set; } = new List<int>();
            public List<string> SeenData { get; set; } = new List<string>();
            public bool IsUnlocked { get; set; }
            public int LastMapIndex { get; set; } = -1; // missing in older files -> -1
        }

        private static readonly Dictionary<string, ProfileModel.AdventureProgress> live =
            new Dictionary<string, ProfileModel.AdventureProgress>();
        private static readonly Dictionary<string, int> lastMapIndex = new Dictionary<string, int>();
        private static Dictionary<string, SavedProgress> loaded = new Dictionary<string, SavedProgress>();

        public static ProfileModel.AdventureProgress Get(string adventureId)
        {
            ProfileModel.AdventureProgress progress;
            if (live.TryGetValue(adventureId, out progress)) return progress;

            SavedProgress saved;
            if (!loaded.TryGetValue(adventureId, out saved)) return null;
            return Materialise(adventureId, saved.MapCompletionFlags.Count, saved);
        }

        public static ProfileModel.AdventureProgress GetOrCreate(string adventureId, int mapCount)
        {
            ProfileModel.AdventureProgress progress = Get(adventureId);
            if (progress != null)
            {
                // Map list may have changed since last session. Flags are per map position, so
                // pad when it grew and trim when it shrank: the game indexes mapData by flag
                // position, and a flag past the end would point at a map that no longer exists.
                while (progress.mapCompletionFlags.Count < mapCount) progress.mapCompletionFlags.Add(0);
                if (progress.mapCompletionFlags.Count > mapCount && mapCount > 0)
                {
                    MelonLogger.Warning($"[customContent] '{adventureId}' had progress for {progress.mapCompletionFlags.Count} maps but now has {mapCount}; dropping the extra.");
                    progress.mapCompletionFlags.RemoveRange(mapCount, progress.mapCompletionFlags.Count - mapCount);
                }
                return progress;
            }

            progress = new ProfileModel.AdventureProgress(mapCount);
            progress.SetUnlocked(true); // custom adventures have no unlock requirements
            live[adventureId] = progress;
            return progress;
        }

        private static ProfileModel.AdventureProgress Materialise(string adventureId, int mapCount, SavedProgress saved)
        {
            var progress = new ProfileModel.AdventureProgress(mapCount);
            progress.mapCompletionFlags.Clear();
            for (int i = 0; i < saved.MapCompletionFlags.Count; i++) progress.mapCompletionFlags.Add(saved.MapCompletionFlags[i]);
            for (int i = 0; i < saved.SeenData.Count; i++) progress.seenData.Add(saved.SeenData[i]);
            progress.SetUnlocked(true);
            live[adventureId] = progress;
            return progress;
        }

        public static int GetLastMapIndex(string adventureId)
        {
            int index;
            if (lastMapIndex.TryGetValue(adventureId, out index)) return index;
            SavedProgress saved;
            if (loaded.TryGetValue(adventureId, out saved)) return saved.LastMapIndex;
            return -1;
        }

        public static void SetLastMapIndex(string adventureId, int index)
        {
            lastMapIndex[adventureId] = index;
        }

        public static void Load(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Trace.Write("progress: no saved file at " + path);
                    return;
                }
                var parsed = JsonSerializer.Deserialize<Dictionary<string, SavedProgress>>(File.ReadAllText(path));
                if (parsed != null) loaded = parsed;
                foreach (var pair in loaded)
                {
                    Trace.Write($"progress: loaded {pair.Key} flags=[{string.Join(",", pair.Value.MapCompletionFlags)}] last={pair.Value.LastMapIndex}");
                }
                MelonLogger.Msg($"[customContent] Loaded progress for {loaded.Count} custom adventure(s).");
            }
            catch (Exception e)
            {
                Trace.Write("progress: load EXCEPTION " + e);
                MelonLogger.Error($"[customContent] Could not read {path}: {e.Message}. Starting with empty custom progress.");
                loaded = new Dictionary<string, SavedProgress>();
            }
        }

        public static void Save(string path)
        {
            var output = new Dictionary<string, SavedProgress>(loaded);
            foreach (var pair in live)
            {
                var saved = new SavedProgress { IsUnlocked = pair.Value.isUnlocked, LastMapIndex = GetLastMapIndex(pair.Key) };
                for (int i = 0; i < pair.Value.mapCompletionFlags.Count; i++) saved.MapCompletionFlags.Add(pair.Value.mapCompletionFlags[i]);
                foreach (string seen in pair.Value.seenData) saved.SeenData.Add(seen);
                output[pair.Key] = saved;
            }
            foreach (var pair in lastMapIndex)
            {
                SavedProgress saved;
                if (output.TryGetValue(pair.Key, out saved)) saved.LastMapIndex = pair.Value;
            }

            try
            {
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
                File.Copy(tempPath, path, true);
                File.Delete(tempPath);
                loaded = output;
            }
            catch (Exception e)
            {
                MelonLogger.Error($"[customContent] Could not save custom progress to {path}: {e.Message}");
            }
        }
    }
}
