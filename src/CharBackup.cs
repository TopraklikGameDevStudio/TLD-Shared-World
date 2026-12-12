using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppTLD.SaveState;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// A friend's character is kept safe between saves. The game only writes a save at certain moments (going through a
    /// door, sleeping, quitting), so a friend whose game was closed some other way (Alt+F4, a crash, a hang) lost
    /// everything picked up since the last door (0.14.3: twenty minutes of loot gone).
    ///
    /// While a friend plays in the shared world, their game takes the character part of a save (what the game itself
    /// writes as the "global" part: bag, clothes, condition, skills...) every minute and soon after the bag changes, and
    /// keeps it in UserData next to the game. Nothing of the game's own save slots is touched. When the friend joins
    /// again, the newer of the two (the co-op save or this copy) is the character they get.
    /// Not taken while down or dying (the co-op death decides what happens to the gear), nor while a scene loads.
    /// </summary>
    internal sealed class CharBackup
    {
        internal static CharBackup Instance;
        private const float Every = 60f, AfterChange = 4f;
        private static readonly string FilePath = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "TLDCoop-character-backup.json");

        private readonly Network _net;
        private readonly Func<bool> _shared;
        private float _next, _soon = -1f, _nextLook;
        private int _lastCount = -1;
        internal int Taken, Failed; internal string Last = "-";
        private bool _saidHow;

        public CharBackup(Network net, Func<bool> shared)
        {
            Instance = this; _net = net; _shared = shared;
        }

        internal bool Wanted()
        {
            try
            {
                if (_net.Mode != NetMode.Client || !_net.IsConnected || !_shared()) return false;
                if (!WorldSync.InGame() || WorldSync.Loading()) return false;
                var d = CoopMod.Instance?.Downed; if (d != null && d.LocalDowned) return false;
                try { if (SaveGameSystem.IsRestoreInProgress() || SaveGameSystem.IsSceneRestoreInProgress()) return false; } catch { }
                try { var c = GameManager.GetConditionComponent(); if (c != null && c.IsConsideredDead()) return false; } catch { }
                return true;
            }
            catch { return false; }
        }

        /// <summary>Something happened to the bag (pick-up, drop, hand-over, a co-op death): take a copy soon.</summary>
        internal void Soon(float delay = AfterChange)
        {
            float at = Time.realtimeSinceStartup + delay;
            if (_soon < 0f || at < _soon) _soon = at;
        }

        public void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (!Wanted()) { _soon = -1f; return; }
            if (_next <= 0f) _next = now + 15f;
            // the bag changed? (cheap look every 2 s: number of items and weight)
            if (now >= _nextLook)
            {
                _nextLook = now + 2f;
                try
                {
                    var inv = GameManager.GetInventoryComponent();
                    if (inv != null)
                    {
                        int count = inv.m_Items != null ? inv.m_Items.Count : 0;
                        if (_lastCount >= 0 && count != _lastCount) Soon();
                        _lastCount = count;
                    }
                }
                catch { }
            }
            if (now >= _next || (_soon > 0f && now >= _soon))
            {
                _next = now + Every; _soon = -1f;
                Take();
            }
        }

        internal void Take()
        {
            try
            {
                byte[] global = GlobalNow(out string how);
                if (global == null || global.Length < 100) { Failed++; Last = "nothing to keep (" + how + ")"; return; }
                string slot = ""; try { slot = SaveGameSystem.GetCurrentSaveName() ?? ""; } catch { }
                var o = new JsonObject
                {
                    ["v"] = 1,
                    ["slot"] = slot,
                    ["time"] = DateTime.UtcNow.ToString("o"),
                    ["global"] = Convert.ToBase64String(global),
                };
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, o.ToJsonString());
                File.Copy(tmp, FilePath, true);
                try { File.Delete(tmp); } catch { }
                Taken++;
                Last = $"{DateTime.Now:HH:mm:ss} ({global.Length / 1024} KB, {how})";
                if (!_saidHow) { _saidHow = true; CoopMod.Log($"Character backup: taken every minute and after the bag changes ({how}), kept in {Path.GetFileName(FilePath)}"); }
            }
            catch (Exception e) { Failed++; Last = "failed: " + e.Message; if (Failed <= 3) CoopMod.Log("Character backup failed: " + e.Message); }
        }

        /// <summary>The character part of a save as the game would write it now (compressed, as in the slot).</summary>
        private static byte[] GlobalNow(out string how)
        {
            string key = "global";
            try { key = SlotData.GLOBAL_KEY ?? "global"; } catch { }
            // a slot of our own, so the game's slots are not touched
            try
            {
                var tmp = new SlotData();
                if (tmp.m_Dict == null) tmp.m_Dict = new Il2CppSystem.Collections.Generic.Dictionary<string, Il2CppStructArray<byte>>();
                SaveGameSystem.SaveGlobalData(tmp);
                if (tmp.m_Dict.ContainsKey(key)) { byte[] b = tmp.m_Dict[key]; how = "own slot"; return b; }
                how = "own slot gave nothing";
            }
            catch (Exception e) { how = "own slot: " + e.Message; }
            return null;
        }

        /// <summary>When joining: the backup's character part, if it is newer than the co-op save it would come from.</summary>
        internal static JsonObject NewerThan(string ownSlotPath, out string info)
        {
            info = null;
            try
            {
                if (!File.Exists(FilePath)) return null;
                var o = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
                var when = DateTime.Parse(o["time"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                DateTime own = DateTime.MinValue;
                if (!string.IsNullOrEmpty(ownSlotPath) && File.Exists(ownSlotPath)) own = File.GetLastWriteTimeUtc(ownSlotPath);
                if (when <= own.AddSeconds(5)) { info = $"backup of {when.ToLocalTime():HH:mm:ss} is not newer than the save"; return null; }
                var bytes = Convert.FromBase64String(o["global"]!.GetValue<string>());
                var json = Encoding.UTF8.GetString(Lzf.Decompress(bytes));
                var g = JsonNode.Parse(json)!.AsObject();
                info = $"backup of {when.ToLocalTime():yyyy-MM-dd HH:mm:ss}" + (own > DateTime.MinValue ? $" (the save is from {own.ToLocalTime():HH:mm:ss})" : "");
                return g;
            }
            catch (Exception e) { info = "backup could not be read: " + e.Message; return null; }
        }

        internal void WriteState(StringBuilder sb)
        {
            sb.Append("charbackup: taken=").Append(Taken).Append(" failed=").Append(Failed).Append(" last=").Append(Last).Append('\n');
        }
    }
}
