using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Game 2.60 content in the shared world ("Iron Road"; none of it exists on 2.55, everything goes through Compat260
    /// by name, and the module does nothing at all on 2.55 or outside a shared world).
    ///
    /// The steam train: every game has its own copy of the train, and the region hand-over keeps whichever copy of a
    /// region was written last. Two copies that drive apart would leave the region with the wrong train, or the train in
    /// two regions at once (with everything in its cupboard twice). So:
    ///   - one cab, one driver: the first player at the door gets the cab (the host decides, from ids alone); the others
    ///     read "The train is driven by Ali" and are not let in (also not by a region copy that says "the player is inside");
    ///   - the train only moves while its driver is alone in its region (setting TrenBolgedeYalniz, on by default): a friend
    ///     there would see a train that stands still under a driver who glides along. A friend who arrives stops it;
    ///   - it only crosses into another region when nobody else is in the region it leaves or the one it enters;
    ///   - switches, turntables, obstacles, fuel and water poured in, repairs and the boiler follow live between players
    ///     in the same region; the driver's whistle is heard;
    ///   - a copy that is still wrong after all that (a friend came in while it was moving) is moved to where the driver
    ///     stopped, or, failing that, frozen (no interaction) and saved with the driver's data instead of its own.
    /// With the setting off the train may move with friends around, their copy follows the driver (experimental).
    ///
    /// The whale-oil heater: on/off, burn rate and refuelling follow between players in the same region.
    /// The island exchange box: only usable while the player is alone in its region (its contents are not shared).
    /// The shotgun: helpers for the effect, friendly-fire and animal packages (Compat260) and the `shotgun` test command.
    /// </summary>
    internal static class TrainSync
    {
        private static CoopMod _mod;
        private static Network Net => _mod.Net;
        private static float Now => Time.realtimeSinceStartup;
        private const byte Nobody = 255;

        /// <summary>The 2.60 content is in this game and the module runs (hooks may still be partly missing: see Hooks).</summary>
        internal static bool Active;
        private static int _hooksOk, _hooksWanted;
        private static readonly List<string> _hooksMissing = new();
        private static MelonPreferences_Entry<bool> _aloneSetting;
        /// <summary>The train moves only while its driver is alone in its region (default). Test override: 0 setting, 1 on, 2 off.</summary>
        internal static int AloneOverride;
        internal static bool AloneRule => AloneOverride == 1 || (AloneOverride == 0 && (_aloneSetting?.Value ?? true));
        /// <summary>Try to move a copy that is in the wrong place onto the driver's track position (test switch).</summary>
        internal static bool TeleportOn = true;

        // counters for the state dump
        internal static int Sent, Received, Applied, Refused, Teleports, TeleportFails, Substituted, Appended, Errors;
        internal static string Last = "-";

        // ============================================================================================ install

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            // the commands and the state line exist on both game versions (on 2.55 they say there is nothing to do)
            RegisterCommands();
            TestHarness.AddState("train", StateLine);
            // deciding who has a cab and passing notes on need no game type: a host on 2.55 (test mode, mixed versions)
            // still decides for its 2.60 friends and relays between them
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += OnRemoteLeft;
            mod.Net.OnRemoteJoined += (id, name) => { if (Net.Mode == NetMode.Host) foreach (var g in new List<string>(_holders.Keys)) Announce(g, RNewcomer, id); };
            mod.Net.OnStopped += ResetAll;
            CoopMod.AddTick("Train", Tick);
            if (!Compat260.Present) return;
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop");
                _aloneSetting = cat?.CreateEntry("TrenBolgedeYalniz", true,
                    "Steam train (game 2.60): it moves only while no other player is in its region (safe); off = it may move while friends watch and their copy follows the driver (experimental) / Buharli tren (oyun 2.60): sadece bolgesinde baska oyuncu yokken hareket eder (guvenli); kapatilirsa arkadaslar izlerken de hareket eder, onlarin kopyasi surucuyu izler (deneysel)");
            }
            catch (Exception e) { CoopMod.Log("Train: setting could not be made (" + e.Message + "), the train moves only while its driver is alone"); }
            CoopEvents.PlayerInWorld += OnPlayerInWorld;
            ApplyHooks(mod.HarmonyInstance);
            CoopMod.AddLateTick("Train follow", LateTick);
            Active = true;
        }

        private static void ApplyHooks(HarmonyLib.Harmony h)
        {
            var p = typeof(TrainPatches);
            void Hook(string what, Type t, string method, int argc, string prefix, string postfix = null)
            {
                _hooksWanted++;
                try
                {
                    var m = Compat260.Method(t, method, argc);
                    if (m == null) { _hooksMissing.Add(what); return; }
                    HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(p, prefix) : null, postfix: postfix != null ? new HarmonyMethod(p, postfix) : null);
                    _hooksOk++;
                }
                catch (Exception e) { _hooksMissing.Add(what); CoopMod.Log($"Train: could not hook {what}: {e.Message}"); }
            }
            Hook("door use", Compat260.DoorT, "PerformInteraction", 0, nameof(TrainPatches.DoorPrefix));
            Hook("door hold", Compat260.DoorT, "PerformHold", 0, nameof(TrainPatches.DoorPrefix));
            Hook("enter cab", Compat260.SteamTrainT, "EnterSteamTrain", 0, nameof(TrainPatches.EnterPrefix));
            Hook("put in cab after load", Compat260.SteamTrainT, "DeserializeTrainCarDataPostSceneLoad", 0, nameof(TrainPatches.PostLoadPrefix));
            Hook("brakes", Compat260.EngineT, "ToggleBrakes", 0, nameof(TrainPatches.BrakesPrefix));
            // (2.61 gave it a third argument, the Collider; BorderPrefix only reads trainCar)
            Hook("region border", typeof(LoadScene), "HandleTrainCarImpact", Compat260.Method(typeof(LoadScene), "HandleTrainCarImpact", 2) != null ? 2 : 3, nameof(TrainPatches.BorderPrefix));
            Hook("train car save", Compat260.TrainCarT, "Serialize", 0, null, nameof(TrainPatches.CarSavePostfix));
            Hook("region train list save", Compat260.TrainCarT, "SerializeScene", 0, null, nameof(TrainPatches.SceneSavePostfix));
            Hook("whistle", Compat260.SteamTrainT, "TootSteamWhistle", 0, null, nameof(TrainPatches.WhistlePostfix));
            Hook("tank intake", Compat260.TankIntakeT, "PerformInteraction", 0, nameof(TrainPatches.TrainPartPrefix));
            Hook("train part", Compat260.ComponentT, "PerformInteraction", 0, nameof(TrainPatches.TrainPartPrefix));
            Hook("firebox use", Compat260.FireboxT, "PerformInteraction", 0, nameof(TrainPatches.TrainPartPrefix));
            Hook("firebox hold", Compat260.FireboxT, "PerformHold", 0, nameof(TrainPatches.TrainPartPrefix));
            Hook("exchange box use", Compat260.ExchangeBoxT, "PerformInteraction", 0, nameof(TrainPatches.ExchangePrefix));
            Hook("exchange box hold", Compat260.ExchangeBoxT, "PerformHold", 0, nameof(TrainPatches.ExchangePrefix));
            CoopMod.Log($"Train and 2.60 content: {_hooksOk} of {_hooksWanted} hooks in place" + (_hooksMissing.Count > 0 ? " (missing: " + string.Join(", ", _hooksMissing) + ")" : "")
                + $"; the train moves {(AloneRule ? "only while its driver is alone in its region" : "with friends around (experimental follow)")}");
        }

        private static void ResetAll()
        {
            _holders.Clear(); _granted.Clear(); _stale.Clear(); _missing.Clear(); _follow.Clear(); _verify.Clear();
            _inGuid = null; _inTrain = null; _askGuid = null; _moving = false; _hostDeaf = false; _deafCount = 0;
            ClearSceneCaches();
        }

        // ============================================================================================ small helpers

        private static bool Shared()
        {
            try { return Net.Mode != NetMode.Off && _mod.Items != null && _mod.Items.SharedWorld; } catch { return false; }
        }

        private static string Scene() => WorldSync.InGame() ? CoopMod.CurrentScene() : null;

        internal static string Name(byte id)
        {
            if (id == Net.LocalId) return L.T("sen", "you");
            return Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name) ? r.Name : L.T($"Oyuncu {id}", $"Player {id}");
        }

        private static string Short(string guid) => string.IsNullOrEmpty(guid) ? "-" : guid.Length <= 8 ? guid : guid.Substring(0, 8);

        private static readonly Dictionary<string, float> _saidAt = new();
        /// <summary>A HUD line, at most once every `every` seconds per kind (hooks may run many times a second).</summary>
        private static void Say(string kind, string text, float every = 4f)
        {
            float now = Now;
            if (_saidAt.TryGetValue(kind, out var at) && now - at < every) return;
            _saidAt[kind] = now;
            CoopMod.Hud(text);
        }

        private static float _othersAt = -1f; private static string _othersScene, _othersName; private static bool _others;
        /// <summary>Is another player in this scene right now (heard from in the last 6 s)? name = one of them.</summary>
        internal static bool OthersIn(string scene, out string name)
        {
            name = null;
            if (string.IsNullOrEmpty(scene) || _mod == null || Net.Mode == NetMode.Off) return false;
            float now = Now;
            if (scene != _othersScene || now - _othersAt > 0.25f)
            {
                _othersScene = scene; _othersAt = now; _others = false; _othersName = null;
                try
                {
                    foreach (var p in _mod.Players.Snapshot())
                    {
                        if (!p.HasState || p.Age > 6f || p.Scene != scene) continue;
                        _others = true; _othersName = Name(p.Id); break;
                    }
                }
                catch { }
            }
            name = _othersName;
            return _others;
        }

        // ============================================================================================ who drives which train

        private sealed class Holder { public byte Id = Nobody; public string Scene = ""; public float Beat; }
        /// <summary>train guid -> who has its cab. Host: the decision. Client: what the host last said.</summary>
        private static readonly Dictionary<string, Holder> _holders = new();
        private static readonly Dictionary<string, float> _granted = new(); // cabs given to us that we have not stepped into yet
        private const byte CAsk = 1, CRelease = 2, CInside = 3;
        private const byte RGiven = 1, RTaken = 2, RFreed = 3, RTimeout = 4, RLeft = 5, RNewcomer = 6;
        private const float HolderTimeout = 60f; // no "I am in it" for this long (a crash without a disconnect): free again

        internal static byte HolderOf(string guid) => guid != null && _holders.TryGetValue(guid, out var h) ? h.Id : Nobody;

        private static void Request(byte what, string guid, string scene)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (Net.Mode == NetMode.Host) { Decide(Net.LocalId, what, guid, scene); return; }
            if (Net.Mode != NetMode.Client || !Net.IsConnected) return;
            var w = Net.Begin(Msg.TrainClaim); w.Put(what); w.Put(guid); w.Put(scene ?? "");
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            Sent++;
        }

        /// <summary>Host: first asker wins, decided from ids alone (the host may not even have that region loaded).</summary>
        private static void Decide(byte who, byte what, string guid, string scene)
        {
            if (string.IsNullOrEmpty(guid)) return;
            _holders.TryGetValue(guid, out var h);
            if (what == CAsk || what == CInside)
            {
                if (h == null || h.Id == Nobody)
                {
                    _holders[guid] = new Holder { Id = who, Scene = scene ?? "", Beat = Now };
                    Announce(guid, RGiven, Nobody);
                }
                else if (h.Id == who)
                {
                    h.Beat = Now; if (!string.IsNullOrEmpty(scene)) h.Scene = scene;
                    if (what == CAsk) Announce(guid, RGiven, who);
                }
                else Announce(guid, RTaken, who); // somebody else drives it: tell the one who asked who it is
                return;
            }
            if (what == CRelease && h != null && h.Id == who) { _holders.Remove(guid); Announce(guid, RFreed, Nobody); }
        }

        /// <summary>Host: tell everybody (to = Nobody) or one player who has a train's cab now.</summary>
        private static void Announce(string guid, byte why, byte to)
        {
            byte holder = HolderOf(guid);
            string sc = holder != Nobody && _holders.TryGetValue(guid, out var h) ? h.Scene : "";
            if (Net.Mode == NetMode.Host && to != Net.LocalId)
            {
                var w = Net.Begin(Msg.TrainHolder); w.Put(guid); w.Put(holder); w.Put(sc); w.Put(why);
                if (to == Nobody) Net.Send(w, DeliveryMethod.ReliableOrdered); else Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
                Sent++;
            }
            if (to == Nobody || to == Net.LocalId) HolderHeard(guid, holder, sc, why);
        }

        /// <summary>Every game: the holder of a train is now known to be `holder` (the host's word).</summary>
        private static void HolderHeard(string guid, byte holder, string scene, byte why)
        {
            if (holder == Nobody) _holders.Remove(guid);
            else
            {
                if (!_holders.TryGetValue(guid, out var h)) _holders[guid] = h = new Holder();
                h.Id = holder; h.Scene = scene ?? ""; h.Beat = Now;
            }
            Last = $"train {Short(guid)}: {(holder == Nobody ? "nobody" : "player " + holder)} has the cab ({WhyText(why)})";
            CoopMod.Log("Train: " + Last);
            bool mine = holder == Net.LocalId;
            bool asked = _askGuid == guid && Now - _askAt < 10f;
            if (mine && why == RGiven && _inGuid != guid)
            {
                _granted[guid] = Now;
                if (asked) Say("cab-yours", L.T("Tren kabini senin: kapıyı tekrar kullan", "The train's cab is yours: use the door again"), 1f);
            }
            if (!mine) _granted.Remove(guid);
            if (holder != Nobody && !mine && asked) Say("cab-taken", L.T($"Treni {Name(holder)} sürüyor", $"The train is driven by {Name(holder)}"), 1f);
            if (asked && why != RNewcomer) _askGuid = null;
            _deafCount = 0;
        }

        private static string WhyText(byte why) => why switch
        {
            RGiven => "given", RTaken => "somebody else has it", RFreed => "freed", RTimeout => "timed out", RLeft => "holder left", RNewcomer => "for a newcomer", _ => "?"
        };

        private static void OnRemoteLeft(byte id)
        {
            // nobody may keep a cab from a game that is gone (the host tells everybody; clients tidy up their copy too)
            foreach (var g in new List<string>(_holders.Keys))
            {
                if (!_holders.TryGetValue(g, out var h) || h.Id != id) continue;
                if (Net.Mode == NetMode.Host) { _holders.Remove(g); Announce(g, RLeft, Nobody); }
                else _holders.Remove(g);
            }
            _follow.Remove(id);
        }

        private static float _nextHostCheck;
        private static void HostCheck(float now)
        {
            if (Net.Mode != NetMode.Host || now < _nextHostCheck) return;
            _nextHostCheck = now + 1f;
            foreach (var g in new List<string>(_holders.Keys))
            {
                if (!_holders.TryGetValue(g, out var h) || h.Id == Net.LocalId) continue; // the host's own cab is kept by its own tick
                if (now - h.Beat > HolderTimeout) { _holders.Remove(g); Announce(g, RTimeout, Nobody); }
            }
        }

        // ============================================================================================ the local cab

        private static string _inGuid, _askGuid, _inScene;
        private static bool _hostDeaf; private static int _deafCount; // a host that never answers cab requests
        private static object _inTrain;
        private static float _inSeen, _lastBeat, _lastInsideAsk, _askAt, _conflictSince = -1f, _lastExitTry = -100f;
        private static int _exitTries;
        private static bool _moving; private static float _stillSince = -1f, _nextPeriodicState, _sendStateAt = -1f, _nextMotion;
        private static string _sendStateWhy;

        /// <summary>
        /// May the local player step into this train's cab? Called by the door (fromDoor: a client asks the host first and
        /// gets in on the next try) and by the game's own "enter" (a load or another path: free cabs are let through and
        /// claimed right after). Never true for a cab somebody else has, or for a copy of the train that is out of date.
        /// </summary>
        internal static bool MayEnter(object train, bool fromDoor)
        {
            string g = Compat260.CarGuid(train);
            if (g == null) return true;
            string scene = Scene();
            if (_stale.ContainsKey(g) || _missing.ContainsKey(g))
            {
                Refused++;
                Say("stale", L.T("Bu tren kopyası eski: tren başka yerde durdu. Bölgeye yeniden girince düzelir.", "This copy of the train is out of date: the train stopped elsewhere. It is right again when you re-enter this region."));
                return false;
            }
            byte h = HolderOf(g);
            if (h == Net.LocalId) return true;
            if (h != Nobody)
            {
                Refused++;
                Say("cab-taken", L.T($"Treni {Name(h)} sürüyor", $"The train is driven by {Name(h)}"), 2f);
                return false;
            }
            if (!fromDoor) return true; // nobody has it: the tick claims it as soon as we are in
            // the host decides on the spot and walks straight in; a client asks and gets in on the next try
            if (Net.Mode == NetMode.Host) { Decide(Net.LocalId, CAsk, g, scene); return HolderOf(g) == Net.LocalId; }
            if (_hostDeaf) { CoopMod.Log("Train: the host does not answer cab requests: letting us in"); return true; }
            _askGuid = g; _askAt = Now;
            Request(CAsk, g, scene);
            Refused++;
            Say("cab-ask", L.T("Tren kabini soruluyor… kapıyı birazdan tekrar kullan", "Asking for the train's cab… use the door again in a moment"), 1f);
            return false;
        }

        private static void WatchCab(float now, string scene)
        {
            if (_askGuid != null && now - _askAt > 5f && Net.Mode == NetMode.Client)
            {
                // no answer in 5 s (twice): the host does not decide cabs (it would never answer anybody); do not lock the door for good
                _askGuid = null;
                if (++_deafCount >= 2 && !_hostDeaf) { _hostDeaf = true; CoopMod.Log("Train: the host did not answer two cab requests: cabs are no longer asked for"); }
            }
            object train = scene != null ? Compat260.TrainPlayerIsIn() : null;
            string g = train != null ? Compat260.CarGuid(train) : null;
            if (g != null)
            {
                if (_inGuid != g) { CoopMod.Log($"Train: in the cab of train {Short(g)} in {scene}"); _exitTries = 0; }
                _inGuid = g; _inTrain = train; _inSeen = now; _inScene = scene;
                _granted.Remove(g);
                byte h = HolderOf(g);
                if (h == Nobody) { if (now - _lastInsideAsk > 1.5f) { _lastInsideAsk = now; Request(CInside, g, scene); } }
                else if (h == Net.LocalId)
                {
                    _conflictSince = -1f;
                    if (now - _lastBeat > 2f) { _lastBeat = now; Request(CInside, g, scene); }
                }
                else Conflict(now, train, h);
                if (h != Net.LocalId && h != Nobody) HoldStill(train, null);           // a cab somebody else has: our copy may not move
                else if (AloneRule && OthersIn(scene, out var who)) HoldStill(train, who); // a friend is here: the train stands
                if (h == Net.LocalId) WatchMotion(now, scene, train);
                return;
            }
            if (scene == null) return; // loading: the train's statics are not to be trusted until the region is up
            // out of the cab for a second: we left it. Right after a change of region the train that came with us may
            // not be put back under us yet: wait longer there before giving the cab up
            if (_inGuid != null && now - _inSeen > 1f && (scene == _inScene || now - _sceneSince > 10f))
            {
                string left = _inGuid;
                _inGuid = null; _inTrain = null; _moving = false;
                CoopMod.Log($"Train: left the cab of train {Short(left)}");
                if (HolderOf(left) == Net.LocalId) { SendState(scene, 1, "left the cab"); Request(CRelease, left, scene); }
            }
            // a cab given to us that we did not step into within 20 s goes back (it must not block the others)
            if (_granted.Count > 0)
                foreach (var g2 in new List<string>(_granted.Keys))
                    if (now - _granted[g2] > 20f) { _granted.Remove(g2); if (HolderOf(g2) == Net.LocalId) Request(CRelease, g2, scene); }
        }

        /// <summary>We are in a cab the host says another player has (a region copy put us in, or both stepped in at once).</summary>
        private static void Conflict(float now, object train, byte holder)
        {
            if (_conflictSince < 0f)
            {
                _conflictSince = now;
                CoopMod.Log($"Train: in the cab of a train player {holder} drives: leaving it");
                Say("conflict", L.T($"Treni {Name(holder)} sürüyor: kabinden çıkıyorsun", $"{Name(holder)} is driving this train: you are leaving the cab"), 3f);
            }
            if (now - _conflictSince < 2f || _exitTries >= 3 || now - _lastExitTry < 10f) return;
            _lastExitTry = now; _exitTries++;
            bool ok = Compat260.TryExitTrain(out string why);
            CoopMod.Log($"Train: leaving the cab {(ok ? "started" : "failed: " + why)} (try {_exitTries})");
        }

        /// <summary>Put the brakes on if they are off (the game's own lever action), with a line for the driver.</summary>
        private static float _lastBrakePull = -10f;
        private static void HoldStill(object train, string friend)
        {
            if (Compat260.BrakesOn(train)) return;
            // the lever is a toggle: if the game shows the change only after its animation, a second pull would undo it
            if (Now - _lastBrakePull < 2f) return;
            var e = Compat260.EngineOf(train);
            if (e == null) return;
            _lastBrakePull = Now;
            TrainSyncBrakes.Applying = true;
            try { Compat260.Call(e, "ToggleBrakes"); } finally { TrainSyncBrakes.Applying = false; }
            if (friend != null)
            {
                Say("alone", L.T($"{friend} bu bölgede: tren duruyor", $"{friend} is in this region: the train stops"), 4f);
                Say("alone-why", L.T("Ortak dünyada tren, bölgesinde başka oyuncu yokken hareket eder", "In the shared world the train moves only while no other player is in its region"), 60f);
            }
            CoopMod.Log("Train: brakes put on" + (friend != null ? $" ({friend} is in this region)" : " (not our cab)"));
        }

        /// <summary>The driver's game: tell the others where the train stopped; in the follow mode also where it is going.</summary>
        private static void WatchMotion(float now, string scene, object train)
        {
            float speed = Compat260.SpeedOf(train);
            if (speed > 0.3f) { _moving = true; _stillSince = -1f; }
            else if (_moving)
            {
                if (_stillSince < 0f) _stillSince = now;
                else if (now - _stillSince > 1f) { _moving = false; SendState(scene, 1, "stopped"); }
            }
            bool others = OthersIn(scene, out _);
            if (_moving && others && !AloneRule && now >= _nextMotion) { _nextMotion = now + 0.125f; SendState(scene, 2, "moving"); }
            // while friends share the region: now and then the full state again (a refuel or repair changed it, a message was lost)
            if (others && !_moving && now >= _nextPeriodicState) { _nextPeriodicState = now + 15f; SendState(scene, 1, "periodic"); }
        }

        private static void OnPlayerInWorld(byte id, string scene)
        {
            // a friend came into the region where we drive: when the train stands, tell them where it is now
            // (if it moves, the brakes go on and the "stopped" state follows)
            if (_inGuid == null || HolderOf(_inGuid) != Net.LocalId || scene != Scene()) return;
            SendStateSoon(_moving ? 4f : 1f, "friend arrived");
        }

        private static void SendStateSoon(float seconds, string why)
        {
            float at = Now + seconds;
            if (_sendStateAt < 0f || at < _sendStateAt) { _sendStateAt = at; _sendStateWhy = why; }
        }

        // ============================================================================================ the region border

        /// <summary>
        /// The train is about to cross into another region (it touched a region border). Allowed only when nobody else is in
        /// the region it leaves or the one it enters: their copy of that region would keep (or lack) the train.
        /// </summary>
        internal static bool MayCross(LoadScene border, object car)
        {
            var mine = Compat260.TrainPlayerIsIn();
            if (mine == null || !Compat260.Same(mine, car))
            {
                // our copy of a train that somebody else drives must never cross on its own (in the follow mode it is
                // moved along the track by us and may touch the border): the driver's game decides about crossing
                var asTrain = Compat260.As(car, Compat260.SteamTrainT);
                byte h = asTrain != null ? HolderOf(Compat260.CarGuid(asTrain)) : Nobody;
                return h == Nobody || h == Net.LocalId;
            }
            string here = Scene(), there = null;
            try { there = border.GetSceneToLoad(); } catch { }
            string who = null; bool ahead = false;
            if (OthersIn(here, out var n1)) who = n1;
            else if (!string.IsNullOrEmpty(there) && OthersIn(there, out var n2)) { who = n2; ahead = true; }
            if (who == null) { CoopMod.Log($"Train: crossing from {here} into {there}"); return true; }
            Refused++;
            Last = $"crossing into {there} refused: {who} is {(ahead ? "there" : "here")}";
            CoopMod.Log("Train: " + Last);
            // stop as at a buffer stop (the game's own stop); if that is not there, the brakes
            var reason = Compat260.Enum(Compat260.StopReasonT, "BufferStop");
            if (reason == null || !Compat260.TryCall(mine, "StopOnImpact", out _, reason)) HoldStill(mine, null);
            Say("border", ahead
                ? L.T($"Tren bölge değiştiremez: {who} ilerideki bölgede. Geri çekilip sonra tekrar dene.", $"The train can't change region: {who} is in the region ahead. Back up and try again later.")
                : L.T($"Tren bölge değiştiremez: {who} bu bölgede. Geri çekilip sonra tekrar dene.", $"The train can't change region: {who} is in this region. Back up and try again later."), 3f);
            return false;
        }

        // ============================================================================================ messages

        private const byte KElem = 1, KTank = 2, KPart = 3, KBoiler = 4, KWhistle = 5, KHeater = 6;

        private static NetDataWriter BeginNote(byte kind, string scene)
        {
            var w = Net.Begin(Msg.TrainNote); w.Put(Net.LocalId); w.Put(kind); w.Put(scene ?? "");
            return w;
        }

        private static void SendNote(NetDataWriter w) { Net.Send(w, DeliveryMethod.ReliableOrdered); Sent++; }

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.TrainClaim && msg != Msg.TrainHolder && msg != Msg.TrainNote && msg != Msg.TrainState) return;
            try
            {
                Received++;
                switch (msg)
                {
                    case Msg.TrainClaim:
                    {
                        byte what = r.GetByte(); string guid = r.GetString(); string scene = r.GetString();
                        // a client speaks for itself only; (r1) and not after it has left (an ask kept while the host loaded a
                        // region comes after the "left": the cab would stay held for a player who is gone, 60 s)
                        if (Net.Mode == NetMode.Host && (what == CRelease || Net.Remotes.ContainsKey(from))) Decide(from, what, guid, scene);
                        break;
                    }
                    case Msg.TrainHolder:
                    {
                        string guid = r.GetString(); byte holder = r.GetByte(); string scene = r.GetString(); byte why = r.GetByte();
                        if (Net.Mode == NetMode.Client) HolderHeard(guid, holder, scene, why);
                        break;
                    }
                    case Msg.TrainNote: OnNote(from, r); break;
                    case Msg.TrainState: OnState(from, r); break;
                }
            }
            catch (Exception e) { Errors++; CoopMod.Log($"Train: bad {msg} message: {e.Message}"); }
        }

        /// <summary>Relay pattern: the host passes a client's note on under the client's real id; every game applies it unless it is its own.</summary>
        private static void OnNote(byte from, NetDataReader r)
        {
            byte sender = r.GetByte(); byte kind = r.GetByte(); string scene = r.GetString();
            byte[] rest = r.GetRemainingBytes();
            if (Net.Mode == NetMode.Host)
            {
                sender = from;
                var w = Net.Begin(Msg.TrainNote); w.Put(sender); w.Put(kind); w.Put(scene); w.Put(rest);
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (!Active || sender == Net.LocalId || Network.RelayOnly) return;
            if (!Shared() || scene != Scene()) return; // another region: its saved state travels with the region hand-over
            var rr = new NetDataReader(rest);
            switch (kind)
            {
                case KElem: ApplyElem(rr.GetString(), rr.GetString(), rr.GetString(), sender); break;
                case KTank: ApplyTank(rr.GetString(), rr.GetLong(), rr.GetLong(), sender); break;
                case KPart: ApplyPart(rr.GetString(), rr.GetString(), rr.GetFloat(), sender); break;
                case KBoiler: ApplyBoiler(rr.GetString(), rr.GetBool(), sender); break;
                case KWhistle: HearWhistle(rr.GetString(), new Vector3(rr.GetFloat(), rr.GetFloat(), rr.GetFloat()), sender); break;
                case KHeater: ApplyHeater(new Vector3(rr.GetFloat(), rr.GetFloat(), rr.GetFloat()), rr.GetByte(), rr.GetLong(), rr.GetLong(), sender); break;
            }
        }

        // ============================================================================================ per-scene caches

        private static string _cacheScene;
        private static bool _othersWere;

        private static void ClearSceneCaches()
        {
            _elems.Clear(); _tanks.Clear(); _parts.Clear(); _heaters.Clear(); _cars.Clear(); _splines.Clear(); _trains = null;
            _nextElemList = _nextTankList = _nextPartList = _nextHeaterList = _nextCarList = 0f;
            _othersWere = false;
        }

        // The lists below are searched for in the scene (FindObjectsOfType) only while a friend shares the region:
        // all at once when one comes in, then each list every 12 s, spread out so one search follows another.
        private const float ListEvery = 12f;
        private static List<object> _trains; private static float _trainsAt;
        private static List<object> Trains()
        {
            if (_trains == null || Now - _trainsAt > 1f) { _trains = Compat260.FindAll(Compat260.SteamTrainT); _trainsAt = Now; }
            return _trains;
        }

        // ============================================================================================ the tick

        private static float _nextCab, _sceneSince;
        private static void Tick(string scene)
        {
            if (Net.Mode == NetMode.Off) { if (_holders.Count > 0 || _stale.Count > 0 || _missing.Count > 0) ResetAll(); return; }
            float now = Now;
            HostCheck(now);
            if (!Active) return; // 2.55: only the deciding and relaying above
            if (scene != _cacheScene)
            {
                // a new region: every object is new, and what we knew about the old copies does not apply here
                _cacheScene = scene; ClearSceneCaches(); _stale.Clear(); _missing.Clear(); _verify.Clear(); _follow.Clear();
                if (scene != null) _sceneSince = now;
                if (scene != null && _inGuid != null && HolderOf(_inGuid) == Net.LocalId) SendStateSoon(3f, "arrived with the train");
            }
            if (scene == null || !Shared()) return;
            if (now >= _nextCab) { _nextCab = now + 0.25f; WatchCab(now, scene); }
            if (_sendStateAt >= 0f && now >= _sendStateAt)
            {
                _sendStateAt = -1f;
                if (_inGuid != null && HolderOf(_inGuid) == Net.LocalId && !_moving) SendState(scene, 1, _sendStateWhy ?? "asked");
            }
            Verify(now);
            bool others = OthersIn(scene, out _);
            if (others && !_othersWere)
            {
                // somebody came in: start from what is here now (no sending), then spread the searches out
                ClearSceneCaches(); _othersWere = true;
                ListElems(); ListTanks(); ListParts(); ListHeaters();
                _nextElemList = now + ListEvery; _nextTankList = now + ListEvery + 3f; _nextPartList = now + ListEvery + 6f; _nextHeaterList = now + ListEvery + 9f;
            }
            if (!others) { _othersWere = false; return; } // alone: nobody else has this region loaded, the saved region carries it all
            WatchElems(now, scene);
            WatchTanks(now, scene);
            WatchParts(now, scene);
            WatchHeaters(now, scene);
        }

        // ============================================================================================ switches, turntables, obstacles

        private sealed class Elem { public object Obj; public string Guid, Kind, Last; public float QuietUntil; }
        private static readonly Dictionary<string, Elem> _elems = new();
        private static float _nextElemList, _nextElemPoll;
        private static readonly Regex Toggled = new("\"m_Toggled\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);

        private static string Ser(object o) => Compat260.Call(o, "Serialize") as string;

        private static void ListElems()
        {
            var old = new Dictionary<string, Elem>(_elems);
            _elems.Clear();
            void Add(Type t, string kind)
            {
                foreach (var o in Compat260.FindAll(t))
                {
                    // story triggers on the track stay each player's own (their state is "my events have fired")
                    if (kind == "obstacle" && Compat260.EventHelperT != null && Compat260.As(o, Compat260.EventHelperT) != null) continue;
                    string g = Compat260.Get(o, "GUID") as string;
                    if (string.IsNullOrEmpty(g) || _elems.ContainsKey(g)) continue;
                    if (old.TryGetValue(g, out var known) && Compat260.Same(known.Obj, o)) { _elems[g] = known; continue; }
                    _elems[g] = new Elem { Obj = MostDerived(o, kind), Guid = g, Kind = kind, Last = Ser(o) };
                }
            }
            Add(Compat260.SwitchT, "switch");
            Add(Compat260.TurnTableT, "turntable");
            Add(Compat260.ObstacleT, "obstacle");
        }

        /// <summary>An obstacle as its own kind (breakable, snow drift), so its own Serialize/Deserialize run.</summary>
        private static object MostDerived(object o, string kind)
        {
            if (kind != "obstacle") return o;
            return Compat260.As(o, Compat260.T("Il2CppTLD.SteamTrain.BreakableSteamTrainObstacle"))
                ?? Compat260.As(o, Compat260.T("Il2CppTLD.SteamTrain.SnowDriftSteamTrainObstacle")) ?? o;
        }

        private static void WatchElems(float now, string scene)
        {
            if (now >= _nextElemList) { _nextElemList = now + ListEvery; ListElems(); }
            if (now < _nextElemPoll) return;
            _nextElemPoll = now + 1f;
            foreach (var e in _elems.Values)
            {
                string cur = Ser(e.Obj);
                if (cur == null || cur == e.Last) continue;
                e.Last = cur;
                if (now < e.QuietUntil) continue; // our own copy settling after a friend's change: not news
                var w = BeginNote(KElem, scene); w.Put(e.Guid); w.Put(e.Kind); w.Put(cur); SendNote(w);
                Last = $"{e.Kind} {Short(e.Guid)} changed here: sent"; CoopMod.Log("Train: " + Last);
            }
        }

        private static void ApplyElem(string guid, string kind, string data, byte sender)
        {
            if (!_elems.TryGetValue(guid, out var e)) { ListElems(); _nextElemList = Now + ListEvery; _elems.TryGetValue(guid, out e); }
            if (e == null) { Last = $"{kind} {Short(guid)} from player {sender}: not in this copy"; return; }
            if (Ser(e.Obj) == data) { e.Last = data; return; } // already so ("already done" is success)
            bool done = false;
            if (e.Kind == "switch")
            {
                // the game's own lever action (animated); the saved text only when it cannot be read
                var m = Toggled.Match(data ?? "");
                if (m.Success) done = Compat260.TryCall(e.Obj, "SetToggled", out _, m.Groups[1].Value.ToLowerInvariant() == "true", false);
            }
            if (!done) done = Compat260.TryCall(e.Obj, "Deserialize", out _, data);
            e.Last = data; e.QuietUntil = Now + 1.5f;
            Applied++;
            Last = $"{e.Kind} {Short(guid)} set as player {sender} has it{(done ? "" : " (failed)")}";
            CoopMod.Log("Train: " + Last);
        }

        // ============================================================================================ liquids (train tanks, track towers, sinks)

        private sealed class Tank { public object Obj; public string Key; public long Last; public bool Train; }
        private static readonly Dictionary<string, Tank> _tanks = new();
        private static float _nextTankList, _nextTankPoll;

        private static void ListTanks()
        {
            var old = new Dictionary<string, Tank>(_tanks);
            _tanks.Clear();
            // the train's own tanks are named after the train (it moves: its position is no name)
            var trainTanks = new Dictionary<IntPtr, string>();
            foreach (var t in Trains())
            {
                string g = Compat260.CarGuid(t);
                if (g == null) continue;
                if (Compat260.Get(t, "m_FuelSource") is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase f) trainTanks[f.Pointer] = "train:" + g + ":fuel";
                if (Compat260.Get(t, "m_WaterSource") is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase wsrc) trainTanks[wsrc.Pointer] = "train:" + g + ":water";
            }
            foreach (var c in Compat260.FindAll(Compat260.LiquidContainerT))
            {
                if (c is not Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b) continue;
                bool train = trainTanks.TryGetValue(b.Pointer, out var key);
                if (!train)
                {
                    var p = Compat260.PosOf(c);
                    var go = Compat260.GameObjectOf(c);
                    key = (go != null ? go.name : "tank") + "@" + Mathf.RoundToInt(p.x * 10f) + "," + Mathf.RoundToInt(p.y * 10f) + "," + Mathf.RoundToInt(p.z * 10f);
                }
                if (_tanks.ContainsKey(key)) continue;
                if (old.TryGetValue(key, out var known) && Compat260.Same(known.Obj, c)) { _tanks[key] = known; continue; }
                _tanks[key] = new Tank { Obj = c, Key = key, Train = train, Last = Compat260.Units(Compat260.Get(c, "CurrentVolume")) };
            }
        }

        private static void WatchTanks(float now, string scene)
        {
            if (Compat260.LiquidContainerT == null) return;
            if (now >= _nextTankList) { _nextTankList = now + ListEvery; ListTanks(); }
            if (now < _nextTankPoll) return;
            _nextTankPoll = now + 0.5f;
            long step = Math.Max(1L, Compat260.UnitsPerLiter / 5); // 0.2 l: pouring and filling are whole litres; burning is far less a poll
            foreach (var t in _tanks.Values)
            {
                long cur = Compat260.Units(Compat260.Get(t.Obj, "CurrentVolume"));
                long d = cur - t.Last;
                if (d == 0) continue;
                t.Last = cur;
                // the train burns its fuel and water by itself in every game alike: only what was poured in is news
                bool news = t.Train ? d >= step : Math.Abs(d) >= step;
                if (!news) continue;
                var w = BeginNote(KTank, scene); w.Put(t.Key); w.Put(d); w.Put(cur); SendNote(w);
                Last = $"{t.Key} {Compat260.Liters(d):+0.0;-0.0} l here: sent"; CoopMod.Log("Train: " + Last);
            }
        }

        /// <summary>
        /// A friend poured into (or drew from) a tank. Applied as the change, so two players pouring at once both count; but
        /// skipped when our tank is already at the level the friend's was after it (a region copy that arrived after the
        /// change already has it: never twice).
        /// </summary>
        private static void ApplyTank(string key, long delta, long after, byte sender)
        {
            if (!_tanks.TryGetValue(key, out var t)) { ListTanks(); _nextTankList = Now + ListEvery; _tanks.TryGetValue(key, out t); }
            if (t == null) { Last = $"tank {key} from player {sender}: not in this copy"; return; }
            long here = Compat260.Units(Compat260.Get(t.Obj, "CurrentVolume"));
            if (Math.Abs(here - after) <= Tolerance()) { t.Last = here; Last = $"{key}: already at player {sender}'s level"; return; }
            bool ok = Compat260.TryCall(t.Obj, delta > 0 ? "Add" : "Remove", out _, Compat260.Volume(Math.Abs(delta)));
            t.Last = Compat260.Units(Compat260.Get(t.Obj, "CurrentVolume"));
            Applied++;
            Last = $"{key} {Compat260.Liters(delta):+0.0;-0.0} l as player {sender} did{(ok ? "" : " (failed)")} -> {Compat260.Liters(t.Last):0.0} l";
            CoopMod.Log("Train: " + Last);
            if (t.Train) NoteHolderStateChanged();
        }

        /// <summary>Two copies of one tank differ by a little burning at most: half a litre counts as the same level.</summary>
        private static long Tolerance() => Math.Max(1L, Compat260.UnitsPerLiter / 2);

        // ============================================================================================ train parts and the boiler

        private static readonly string[] PartNames = { "m_BrakeShoe", "m_Boiler", "m_CowCatcher", "m_Wheels", "m_CookingSurface" };
        private sealed class Part { public object Obj; public string Train, Name; public float Last; }
        private sealed class TrainParts { public object Train; public string Guid; public object Boiler; public bool On; public readonly List<Part> Parts = new(); }
        private static readonly Dictionary<string, TrainParts> _parts = new();
        private static float _nextPartList, _nextPartPoll;

        private static void ListParts()
        {
            _parts.Clear();
            foreach (var t in Trains())
            {
                string g = Compat260.CarGuid(t);
                if (g == null || _parts.ContainsKey(g)) continue;
                var tp = new TrainParts { Train = t, Guid = g, Boiler = Compat260.As(Compat260.Get(t, "m_Boiler"), Compat260.BoilerT) };
                tp.On = Compat260.Bool(Compat260.Get(tp.Boiler, "BoilerIsOn"));
                foreach (var n in PartNames)
                {
                    var c = Compat260.As(Compat260.Get(t, n), Compat260.ComponentT);
                    if (c != null) tp.Parts.Add(new Part { Obj = c, Train = g, Name = n, Last = Compat260.Float(Compat260.Get(c, "Condition")) });
                }
                _parts[g] = tp;
            }
        }

        private static void WatchParts(float now, string scene)
        {
            if (Compat260.SteamTrainT == null) return;
            if (now >= _nextPartList) { _nextPartList = now + ListEvery; ListParts(); }
            if (now < _nextPartPoll) return;
            _nextPartPoll = now + 0.5f;
            foreach (var tp in _parts.Values)
            {
                foreach (var p in tp.Parts)
                {
                    float cur = Compat260.Float(Compat260.Get(p.Obj, "Condition"));
                    // a repair raises it (news); wear lowers it in every game that saw the same thing happen
                    if (cur > p.Last + 0.5f)
                    {
                        var w = BeginNote(KPart, scene); w.Put(tp.Guid); w.Put(p.Name); w.Put(cur); SendNote(w);
                        Last = $"train {Short(tp.Guid)} {p.Name} repaired here to {cur:0}: sent"; CoopMod.Log("Train: " + Last);
                    }
                    p.Last = cur;
                }
                if (tp.Boiler == null) continue;
                bool on = Compat260.Bool(Compat260.Get(tp.Boiler, "BoilerIsOn"));
                if (on == tp.On) continue;
                tp.On = on;
                // a boiler that went out because its tank ran dry goes out in every copy alike: not news
                if (!on && TankEmpty(tp.Train)) continue;
                var wb = BeginNote(KBoiler, scene); wb.Put(tp.Guid); wb.Put(on); SendNote(wb);
                Last = $"train {Short(tp.Guid)} boiler {(on ? "lit" : "put out")} here: sent"; CoopMod.Log("Train: " + Last);
            }
        }

        private static bool TankEmpty(object train)
        {
            long u = Compat260.UnitsPerLiter / 10;
            long fuel = Compat260.Units(Compat260.Get(Compat260.Get(train, "m_FuelSource"), "CurrentVolume"));
            long water = Compat260.Units(Compat260.Get(Compat260.Get(train, "m_WaterSource"), "CurrentVolume"));
            return fuel <= u || water <= u;
        }

        private static TrainParts PartsOf(string guid)
        {
            if (!_parts.TryGetValue(guid, out var tp)) { ListParts(); _nextPartList = Now + ListEvery; _parts.TryGetValue(guid, out tp); }
            return tp;
        }

        private static void ApplyPart(string guid, string name, float cond, byte sender)
        {
            var tp = PartsOf(guid);
            var p = tp?.Parts.Find(x => x.Name == name);
            if (p == null) { Last = $"train {Short(guid)} {name} from player {sender}: not in this copy"; return; }
            float here = Compat260.Float(Compat260.Get(p.Obj, "Condition"));
            bool ok = true;
            if (here < cond - 0.1f) ok = Compat260.TryCall(p.Obj, "SetCondition", out _, cond);
            p.Last = Compat260.Float(Compat260.Get(p.Obj, "Condition"));
            Applied++; Last = $"train {Short(guid)} {name} -> {p.Last:0} as player {sender} repaired it{(ok ? "" : " (failed)")}";
            CoopMod.Log("Train: " + Last);
            NoteHolderStateChanged();
        }

        private static void ApplyBoiler(string guid, bool on, byte sender)
        {
            var tp = PartsOf(guid);
            if (tp?.Boiler == null) { Last = $"train {Short(guid)} boiler from player {sender}: not in this copy"; return; }
            bool here = Compat260.Bool(Compat260.Get(tp.Boiler, "BoilerIsOn"));
            bool ok = true;
            if (on && !here) ok = Compat260.Bool(Compat260.Call(tp.Boiler, "BoilerTryTurnOn"));
            else if (!on && here) ok = Compat260.TryCall(tp.Boiler, "BoilerTurnOff", out _);
            tp.On = Compat260.Bool(Compat260.Get(tp.Boiler, "BoilerIsOn"));
            Applied++; Last = $"train {Short(guid)} boiler {(on ? "lit" : "put out")} as player {sender} did{(ok ? "" : " (refused here)")}";
            CoopMod.Log("Train: " + Last);
            NoteHolderStateChanged();
        }

        /// <summary>A friend changed our train (we drive it): its full state goes out again soon, for copies that are kept by our data.</summary>
        private static void NoteHolderStateChanged()
        {
            if (_inGuid != null && HolderOf(_inGuid) == Net.LocalId) SendStateSoon(2f, "changed by a friend");
        }

        // ============================================================================================ the whistle

        private static float _lastWhistle = -10f;
        internal static void LocalWhistle(object train)
        {
            float now = Now;
            if (now - _lastWhistle < 1.5f) return; // it is called while the cord is pulled: one note per toot
            _lastWhistle = now;
            string scene = Scene(), g = Compat260.CarGuid(train);
            if (scene == null || g == null || !OthersIn(scene, out _)) return;
            var at = WhistlePos(train);
            var w = BeginNote(KWhistle, scene); w.Put(g); w.Put(at.x); w.Put(at.y); w.Put(at.z); SendNote(w);
        }

        private static Vector3 WhistlePos(object train)
        {
            try { if (Compat260.Get(train, "m_SteamWhistleParent") is GameObject go && go != null) return go.transform.position; } catch { }
            return Compat260.PosOf(train);
        }

        private static void HearWhistle(string guid, Vector3 at, byte sender)
        {
            // from our own copy of the train when it is where the driver's is, else from where the driver's whistle is
            if (_parts.TryGetValue(guid, out var tp) && tp.Train != null && !_stale.ContainsKey(guid))
            {
                var mine = WhistlePos(tp.Train);
                if ((mine - at).sqrMagnitude < 25f) at = mine;
            }
            uint id = GameSound.PlayAt("train:whistle:" + sender, "PLAY_STEAMTRAIN_STEAMWHISTLETOOT", at);
            Applied++; Last = $"whistle of player {sender}'s train {(id != 0 ? "played" : "did not play")}";
        }

        // ============================================================================================ whale-oil heaters

        private sealed class Heat { public object Obj; public Vector3 Pos; public bool On; public int Rate; public long Fuel; }
        private static readonly List<Heat> _heaters = new();
        private static float _nextHeaterList, _nextHeaterPoll;
        private const byte HOn = 1, HOff = 2, HRate = 3, HFuel = 4;

        private static void ReadHeater(Heat h)
        {
            var st = Compat260.Get(h.Obj, "m_State");
            h.On = Compat260.Bool(Compat260.Get(st, "m_IsOn"));
            h.Rate = Compat260.Int(Compat260.Get(st, "m_BurnRate"));
            h.Fuel = Compat260.Units(Compat260.Get(st, "m_Fuel"));
        }

        private static bool Placed(object heater)
        {
            try
            {
                var gi = Compat260.Get(heater, "m_GearItem") as GearItem;
                var go = Compat260.GameObjectOf(heater);
                return go != null && go.activeInHierarchy && (gi == null || !gi.m_InPlayerInventory);
            }
            catch { return false; }
        }

        private static void ListHeaters()
        {
            var old = new List<Heat>(_heaters);
            _heaters.Clear();
            foreach (var o in Compat260.FindAll(Compat260.HeaterT))
            {
                if (!Placed(o)) continue;
                var known = old.Find(x => Compat260.Same(x.Obj, o));
                if (known != null) { known.Pos = Compat260.PosOf(o); _heaters.Add(known); continue; }
                var h = new Heat { Obj = o, Pos = Compat260.PosOf(o) };
                ReadHeater(h); // what a heater is when we first see it is no news (a friend's placement or the region's own)
                _heaters.Add(h);
            }
        }

        private static void WatchHeaters(float now, string scene)
        {
            if (Compat260.HeaterT == null) return;
            if (now >= _nextHeaterList) { _nextHeaterList = now + ListEvery; ListHeaters(); }
            if (now < _nextHeaterPoll) return;
            _nextHeaterPoll = now + 1f;
            long step = Math.Max(1L, Compat260.UnitsPerLiter / 20); // 0.05 l
            foreach (var h in _heaters)
            {
                bool on0 = h.On; int rate0 = h.Rate; long fuel0 = h.Fuel;
                ReadHeater(h);
                if (h.On != on0)
                {
                    // one that went out because its tank ran dry goes out in every copy alike
                    if (h.On || h.Fuel > step) SendHeater(scene, h, h.On ? HOn : HOff, 0);
                }
                if (h.Rate != rate0) SendHeater(scene, h, HRate, h.Rate);
                if (h.Fuel - fuel0 >= step) SendHeater(scene, h, HFuel, h.Fuel - fuel0, h.Fuel); // burning only lowers it: up is a refill
            }
        }

        private static Heat NearestHeater(Vector3 at)
        {
            Heat best = null; float bestD = 0.6f * 0.6f; // the same placed item in both games lies where the placing game put it
            foreach (var h in _heaters) { float d = (h.Pos - at).sqrMagnitude; if (d <= bestD) { bestD = d; best = h; } }
            return best;
        }

        private static void SendHeater(string scene, Heat h, byte what, long value, long after = 0)
        {
            var w = BeginNote(KHeater, scene); w.Put(h.Pos.x); w.Put(h.Pos.y); w.Put(h.Pos.z); w.Put(what); w.Put(value); w.Put(after); SendNote(w);
            Last = $"heater at {h.Pos:F1} {HeaterWhat(what)} here: sent"; CoopMod.Log("Train: " + Last);
        }

        private static string HeaterWhat(byte w) => w switch { HOn => "lit", HOff => "put out", HRate => "burn rate", HFuel => "refuelled", _ => "?" };

        private static void ApplyHeater(Vector3 at, byte what, long value, long after, byte sender)
        {
            Heat best = NearestHeater(at);
            if (best == null) { ListHeaters(); _nextHeaterList = Now + ListEvery; best = NearestHeater(at); } // placed a moment ago?
            if (best == null) { Last = $"heater at {at:F1} from player {sender}: none here"; CoopMod.Log("Train: " + Last); return; }
            bool ok = true;
            ReadHeater(best);
            switch (what)
            {
                case HOn: if (!best.On) ok = Compat260.TryCall(best.Obj, "TurnOn", out _); break;
                case HOff: if (best.On) ok = Compat260.TryCall(best.Obj, "TurnOff", out _); break;
                case HRate: if (best.Rate != (int)value) ok = Compat260.TryCall(best.Obj, "SetBurnRate", out _, (int)value); break;
                case HFuel:
                    // as with the tanks: a copy that already has the refill (it came with the region) is not filled twice
                    if (value > 0 && Math.Abs(best.Fuel - after) > Math.Max(1L, Compat260.UnitsPerLiter / 20)) ok = Compat260.TryCall(best.Obj, "AddFuel", out _, Compat260.Volume(value));
                    break;
            }
            ReadHeater(best);
            Applied++; Last = $"heater at {at:F1} {HeaterWhat(what)} as player {sender} did{(ok ? "" : " (failed)")}";
            CoopMod.Log("Train: " + Last);
        }

        // ============================================================================================ where the train is (stale copies)

        /// <summary>One train car as the driver's game has it.</summary>
        private sealed class CarState
        {
            public string Guid, Asset, Spline, Data, Scene; public Vector3 World; public float SplinePos; public int Dir, Axis; public bool Removed; public byte From; public float At;
        }
        private static readonly Dictionary<string, CarState> _stale = new();   // our copy is wrong: saved with these instead
        private static readonly Dictionary<string, CarState> _missing = new(); // our copy has no such car: added to the saved list
        private sealed class Check { public string Guid; public CarState State; public float Due; }
        private static readonly List<Check> _verify = new();
        private static readonly Dictionary<string, object> _cars = new();
        private static float _nextCarList;
        private static readonly Regex Inside = new("\"m_PlayerInsideTrain\"\\s*:\\s*true", RegexOptions.IgnoreCase);

        private static void ListCars()
        {
            _cars.Clear();
            foreach (var c in Compat260.FindAll(Compat260.TrainCarT)) { string g = Compat260.CarGuid(c); if (g != null && !_cars.ContainsKey(g)) _cars[g] = c; }
        }

        private static object CarOf(string guid)
        {
            // looked up every frame in the follow mode: the scene is searched at most every 2 s, also for a car that is not here
            if (Now >= _nextCarList) { _nextCarList = Now + 2f; ListCars(); }
            if (_cars.TryGetValue(guid, out var c))
            {
                try { if (c is UnityEngine.Object uo && uo == null) { _cars.Remove(guid); return null; } } catch { } // destroyed since
                return c;
            }
            return null;
        }

        /// <summary>For the rare lookups (a state arrived, a check is due): search the scene again if the car is not known.</summary>
        private static object CarOfFresh(string guid)
        {
            var c = CarOf(guid);
            if (c == null) { _nextCarList = Now + 2f; ListCars(); c = _cars.TryGetValue(guid, out var x) ? x : null; }
            return c;
        }

        /// <summary>The driver's game: every train car of this region as it is now (kind 1 with the saved data, kind 2 only where).</summary>
        internal static int SendState(string scene, byte kind, string why)
        {
            if (scene == null || Compat260.TrainCarT == null || Net.Mode == NetMode.Off) return 0;
            if (kind == 2) { if (Now >= _nextCarList) { _nextCarList = Now + 2f; ListCars(); } }
            else { ListCars(); _nextCarList = Now + 2f; }
            var list = new List<CarState>();
            foreach (var kv in _cars)
            {
                // "moving" goes unreliable in one packet: only the cars that move (the one we drive, a car it pushes), at most 8
                if (kind == 2 && list.Count >= 8) break;
                if (kind == 2 && !Compat260.Same(kv.Value, _inTrain) && Compat260.SpeedOf(kv.Value) < 0.05f) continue;
                var s = ReadCar(kv.Value, kind == 1);
                if (s == null) continue;
                if (kind == 2) s.Asset = null;
                list.Add(s);
            }
            if (list.Count == 0) return 0;
            int n = Math.Min(list.Count, 32);
            var w = Net.Begin(Msg.TrainState); w.Put(Net.LocalId); w.Put(scene); w.Put(kind); w.Put((byte)n);
            for (int i = 0; i < n; i++)
            {
                var s = list[i];
                w.Put(s.Guid); w.Put(s.Asset ?? ""); w.Put(s.World.x); w.Put(s.World.y); w.Put(s.World.z);
                w.Put(s.Spline ?? ""); w.Put(s.SplinePos); w.Put(s.Dir); w.Put(s.Axis); w.Put(s.Removed);
                if (kind == 1) w.PutLargeString(s.Data ?? ""); // the cupboard is in it: can be more than 64 KB
            }
            Net.Send(w, kind == 2 ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered);
            Sent++;
            if (kind == 1) { Last = $"train state sent ({list.Count} car(s), {why})"; CoopMod.Log("Train: " + Last); }
            return list.Count;
        }

        /// <summary>A car as the game saves it (TrainCar.Serialize: spline, metres along it, direction, saved data) plus where it is.</summary>
        private static CarState ReadCar(object car, bool withData)
        {
            var saved = Compat260.Call(car, "Serialize");
            if (saved == null) return null;
            var s = new CarState
            {
                Guid = Compat260.Get(saved, "m_Guid") as string ?? Compat260.CarGuid(car),
                Spline = Compat260.Get(saved, "m_SplineGUID") as string,
                SplinePos = Compat260.Float(Compat260.Get(saved, "m_SplinePosition")),
                Dir = Compat260.Int(Compat260.Get(saved, "m_SplineDirection")),
                Axis = Compat260.Int(Compat260.Get(saved, "m_OrientationAxis")),
                Removed = Compat260.Bool(Compat260.Get(saved, "m_IsRemoved")),
                World = Compat260.PosOf(car),
            };
            try { s.Asset = (Compat260.Get(saved, "m_AssetReference") as UnityEngine.AddressableAssets.AssetReference)?.AssetGUID; } catch { }
            if (withData) s.Data = Compat260.Get(saved, "m_TrainCarDataSerialized") as string;
            return string.IsNullOrEmpty(s.Guid) ? null : s;
        }

        private static void OnState(byte from, NetDataReader r)
        {
            byte sender = r.GetByte(); string scene = r.GetString(); byte kind = r.GetByte();
            byte[] rest = r.GetRemainingBytes();
            if (Net.Mode == NetMode.Host)
            {
                sender = from;
                var w = Net.Begin(Msg.TrainState); w.Put(sender); w.Put(scene); w.Put(kind); w.Put(rest);
                Net.Send(w, kind == 2 ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered, from);
            }
            if (!Active || sender == Net.LocalId || Network.RelayOnly || !Shared() || scene != Scene()) return;
            var rr = new NetDataReader(rest);
            int n = rr.GetByte();
            for (int i = 0; i < n; i++)
            {
                var s = new CarState
                {
                    Guid = rr.GetString(), Asset = rr.GetString(), World = new Vector3(rr.GetFloat(), rr.GetFloat(), rr.GetFloat()),
                    Spline = rr.GetString(), SplinePos = rr.GetFloat(), Dir = rr.GetInt(), Axis = rr.GetInt(), Removed = rr.GetBool(),
                    From = sender, Scene = scene, At = Now,
                };
                if (kind == 1) s.Data = rr.GetLargeString();
                if (kind == 2) Follow(s); else Parked(s);
            }
        }

        /// <summary>The driver's train stands still: is our copy of each car where theirs is? If not, move it there, or keep it by their data.</summary>
        private static void Parked(CarState s)
        {
            _follow.Remove(s.From);
            var car = CarOfFresh(s.Guid);
            if (car == null)
            {
                if (s.Removed) return; // gone there, not here: the same
                bool first = !_missing.ContainsKey(s.Guid);
                _missing[s.Guid] = s;
                if (first)
                {
                    Last = $"train car {Short(s.Guid)} of player {s.From} is missing from this copy of the region: it is added when the region is saved";
                    CoopMod.Log("Train: " + Last);
                    Say("missing", L.T("Tren bu bölgedeki kopyanda yok: bölgeye yeniden girince görünecek", "The train is missing from your copy of this region: you will see it when you re-enter the region"), 30f);
                }
                return;
            }
            _missing.Remove(s.Guid);
            float d = Vector3.Distance(Compat260.PosOf(car), s.World);
            if (d <= 3f)
            {
                if (_stale.Remove(s.Guid)) CoopMod.Log($"Train: our copy of car {Short(s.Guid)} is right again");
                return;
            }
            if (TeleportOn && !string.IsNullOrEmpty(s.Spline) && Place(car, s.Spline, s.SplinePos, s.Dir, true))
            {
                Teleports++;
                CoopMod.Log($"Train: our copy of car {Short(s.Guid)} was {d:0} m off: moved onto the driver's track position, checking");
                _verify.RemoveAll(c => c.Guid == s.Guid);
                _verify.Add(new Check { Guid = s.Guid, State = s, Due = Now + 0.8f });
                _stale[s.Guid] = s; // until the check says it worked, it is saved by the driver's data
                return;
            }
            MarkStale(s, d);
        }

        private static void Verify(float now)
        {
            for (int i = _verify.Count - 1; i >= 0; i--)
            {
                var c = _verify[i];
                if (now < c.Due) continue;
                _verify.RemoveAt(i);
                var car = CarOfFresh(c.Guid);
                float d = car != null ? Vector3.Distance(Compat260.PosOf(car), c.State.World) : float.MaxValue;
                if (d <= 3f) { _stale.Remove(c.Guid); Last = $"car {Short(c.Guid)} moved into place"; CoopMod.Log("Train: " + Last); }
                else { TeleportFails++; MarkStale(c.State, d); }
            }
        }

        private static void MarkStale(CarState s, float d)
        {
            bool first = !_stale.ContainsKey(s.Guid);
            _stale[s.Guid] = s;
            Last = $"our copy of car {Short(s.Guid)} is {d:0} m from where player {s.From} has it: kept by their data, frozen here";
            if (first) CoopMod.Log("Train: " + Last);
            Say("stale", L.T("Bu tren kopyası eski: tren başka yerde durdu. Bölgeye yeniden girince düzelir.", "This copy of the train is out of date: the train stopped elsewhere. It is right again when you re-enter this region."), 20f);
        }

        /// <summary>
        /// Put a car at metres `pos` along the track spline `splineGuid` (Curvy's SplineController, reached by name).
        /// Only a try: the verification afterwards decides whether it worked.
        /// </summary>
        private static bool Place(object car, string splineGuid, float pos, int dir, bool setDir)
        {
            try
            {
                var ctl = Compat260.Get(car, "SplineController") ?? Compat260.Get(car, "m_SplineController");
                var spline = SplineOf(splineGuid);
                if (ctl == null || spline == null) return false;
                if (!Compat260.Same(Compat260.Get(ctl, "Spline"), spline) && !Compat260.Set(ctl, "Spline", spline)) return false;
                if (!Compat260.Set(ctl, "AbsolutePosition", pos)) return false;
                if (setDir)
                {
                    var p = Compat260.Prop(ctl.GetType(), "MovementDirection");
                    if (p != null) Compat260.Set(ctl, "MovementDirection", Compat260.EnumOf(p.PropertyType, dir));
                }
                return true;
            }
            catch (Exception e) { Errors++; Compat260.Once("place", "moving a train car: " + e.Message); return false; }
        }

        private static readonly Dictionary<string, object> _splines = new();
        private static float _nextSplineList;
        private static object SplineOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (_splines.TryGetValue(guid, out var s) && s != null) return s;
            if (Now < _nextSplineList) return null;
            _nextSplineList = Now + 3f;
            _splines.Clear();
            foreach (var ts in Compat260.FindAll(Compat260.TrackSplineT))
            {
                string g = Compat260.Get(ts, "GUID") as string;
                var curve = Compat260.Get(ts, "TrackSpline") ?? Compat260.Get(ts, "m_TrackSpline");
                if (!string.IsNullOrEmpty(g) && curve != null) _splines[g] = curve;
            }
            return _splines.TryGetValue(guid, out s) ? s : null;
        }

        // ---- the follow mode (TrenBolgedeYalniz off): a copy rides along with the driver's samples ----
        private sealed class Sample { public string Guid, Spline; public float Pos, At; public int Dir; public float PrevPos, PrevAt = -1f; public string PrevSpline; }
        private static readonly Dictionary<byte, Dictionary<string, Sample>> _follow = new();

        private static void Follow(CarState s)
        {
            if (!_follow.TryGetValue(s.From, out var cars)) _follow[s.From] = cars = new Dictionary<string, Sample>();
            if (!cars.TryGetValue(s.Guid, out var smp)) cars[s.Guid] = smp = new Sample { Guid = s.Guid };
            smp.PrevPos = smp.Pos; smp.PrevAt = smp.At; smp.PrevSpline = smp.Spline;
            smp.Spline = s.Spline; smp.Pos = s.SplinePos; smp.Dir = s.Dir; smp.At = Now;
        }

        private static readonly List<(byte, string)> _followDrop = new();
        private static void LateTick()
        {
            if (!Active || _follow.Count == 0) return;
            if (Net.Mode == NetMode.Off) { _follow.Clear(); return; }
            float now = Now;
            foreach (var kv in _follow)
                foreach (var smp in kv.Value.Values)
                {
                    if (now - smp.At > 1f) continue; // no news for a second: the "stopped" state settles it
                    var car = CarOf(smp.Guid);
                    if (car == null || _stale.ContainsKey(smp.Guid)) continue;
                    float pos = smp.Pos;
                    // ahead along the track at the speed of the last two samples (at most 0.3 s: a stop must not overshoot)
                    if (smp.PrevAt > 0f && smp.PrevSpline == smp.Spline && smp.At > smp.PrevAt)
                    {
                        float v = Mathf.Clamp((smp.Pos - smp.PrevPos) / (smp.At - smp.PrevAt), -30f, 30f);
                        pos += v * Mathf.Min(now - smp.At, 0.3f);
                    }
                    // a car that cannot be placed is left alone from now on (the stop state still checks it)
                    if (!Place(car, smp.Spline, pos, smp.Dir, false)) { _followDrop.Add((kv.Key, smp.Guid)); TeleportFails++; }
                }
            if (_followDrop.Count == 0) return;
            foreach (var (who, g) in _followDrop) if (_follow.TryGetValue(who, out var cars)) cars.Remove(g);
            _followDrop.Clear();
        }

        // ---- saving: a copy that is wrong is saved with the driver's data ----

        /// <summary>TrainCar.Serialize postfix: our copy of this car is out of date, so the region is saved with the driver's state of it.</summary>
        internal static void SubstituteSave(object car, object saved)
        {
            if (saved == null || _stale.Count == 0) return;
            // (no scene test: the region may already carry its next name while the old one is written; the list is
            //  emptied when a region is entered, so what is in it belongs to the region being written)
            string g = Compat260.CarGuid(car);
            if (g == null || !_stale.TryGetValue(g, out var s)) return;
            WriteSaved(saved, s);
            Substituted++;
        }

        /// <summary>TrainCar.SerializeScene postfix: cars the driver has here that our copy lacks are added to the region's saved list.</summary>
        internal static void AppendMissing(object list)
        {
            if (list == null || _missing.Count == 0) return;
            var lt = list.GetType();
            var count = lt.GetProperty("Count"); var item = lt.GetMethod("get_Item"); var add = lt.GetMethod("Add");
            if (count == null || item == null || add == null) return;
            var have = new HashSet<string>();
            int n = (int)count.GetValue(list);
            for (int i = 0; i < n; i++) { var e = item.Invoke(list, new object[] { i }); if (Compat260.Get(e, "m_Guid") is string g) have.Add(g); }
            var savedT = Compat260.T("Il2CppTLD.SteamTrain.SavedTrainCarState");
            if (savedT == null) return;
            foreach (var s in _missing.Values)
            {
                if (have.Contains(s.Guid) || string.IsNullOrEmpty(s.Asset) || s.Data == null) continue;
                var saved = Activator.CreateInstance(savedT);
                Compat260.Set(saved, "m_Guid", s.Guid);
                Compat260.Set(saved, "m_AssetReference", new UnityEngine.AddressableAssets.AssetReference(s.Asset));
                WriteSaved(saved, s);
                add.Invoke(list, new[] { saved });
                Appended++;
                CoopMod.Log($"Train: car {Short(s.Guid)} added to the saved region from player {s.From}'s state");
            }
        }

        private static void WriteSaved(object saved, CarState s)
        {
            var t = saved.GetType();
            Compat260.Set(saved, "m_SplineGUID", s.Spline ?? "");
            Compat260.Set(saved, "m_SplinePosition", s.SplinePos);
            var pd = Compat260.Prop(t, "m_SplineDirection"); if (pd != null) Compat260.Set(saved, "m_SplineDirection", Compat260.EnumOf(pd.PropertyType, s.Dir));
            var pa = Compat260.Prop(t, "m_OrientationAxis"); if (pa != null) Compat260.Set(saved, "m_OrientationAxis", Compat260.EnumOf(pa.PropertyType, s.Axis));
            Compat260.Set(saved, "m_IsRemoved", s.Removed);
            // the driver's data says the player is inside: in OUR save "the player" is us, and we are not
            if (s.Data != null) Compat260.Set(saved, "m_TrainCarDataSerialized", Inside.Replace(s.Data, "\"m_PlayerInsideTrain\":false"));
        }

        /// <summary>Is this train (or a train part's train) a copy that is out of date here? Its doors, tanks and parts refuse.</summary>
        internal static bool IsStale(object train)
        {
            if (train == null || (_stale.Count == 0 && _missing.Count == 0)) return false;
            string g = Compat260.CarGuid(train);
            return g != null && _stale.ContainsKey(g);
        }

        // ============================================================================================ test commands and state

        private static void RegisterCommands()
        {
            TestHarness.Register("train", TrainCommand);
            TestHarness.Register("shotgun", ShotgunCommand);
            TestHarness.Register("heater", HeaterCommand);
            TestHarness.Register("xbox", ExchangeCommand);
        }

        internal static string StateLine()
        {
            var sb = new StringBuilder();
            if (!Compat260.Present) sb.Append("no 2.60 content in this game (only deciding cabs and passing notes on) ");
            sb.Append("hooks=").Append(_hooksOk).Append('/').Append(_hooksWanted);
            sb.Append(" alone_rule=").Append(AloneRule ? "on" : "off");
            sb.Append(" cab=").Append(_inGuid != null ? Short(_inGuid) + (HolderOf(_inGuid) == Net.LocalId ? "(mine)" : "(not mine)") : "-");
            sb.Append(" holders=");
            if (_holders.Count == 0) sb.Append('-');
            foreach (var kv in _holders) sb.Append(Short(kv.Key)).Append(':').Append(kv.Value.Id).Append(' ');
            sb.Append(" stale=").Append(_stale.Count).Append(" missing=").Append(_missing.Count);
            sb.Append(" sent=").Append(Sent).Append(" recv=").Append(Received).Append(" applied=").Append(Applied).Append(" refused=").Append(Refused);
            sb.Append(" teleports=").Append(Teleports).Append('/').Append(TeleportFails).Append(" saves_fixed=").Append(Substituted).Append('+').Append(Appended);
            sb.Append(" misses=").Append(Compat260.Misses).Append(" errors=").Append(Errors + Compat260.Errors);
            sb.Append(" last=").Append(Last);
            return sb.ToString();
        }

        private static TestHarness.Res Not260() => TestHarness.Fail("this game has no 2.60 content (" + CoopMod.GameVersion() + ")");

        private static TestHarness.Res TrainCommand(string[] a)
        {
            if (!Compat260.Present) return Not260();
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            string scene = Scene();
            switch (sub)
            {
                case "":
                case "state": return TestHarness.Ok(StateLine());
                case "list":
                {
                    // train cars, track elements and tanks of this region, nearest first
                    var me = GameManager.GetPlayerTransform();
                    var sb = new StringBuilder();
                    ListCars(); ListElems(); ListTanks();
                    foreach (var kv in _cars)
                    {
                        var c = kv.Value; var p = Compat260.PosOf(c);
                        sb.Append($"car {Short(kv.Key)} {Compat260.GameObjectOf(c)?.name} at {P(p)} {(me != null ? Vector3.Distance(me.position, p).ToString("0", CultureInfo.InvariantCulture) : "?")} m speed {Compat260.SpeedOf(c):0.0}{(_stale.ContainsKey(kv.Key) ? " STALE" : "")}; ");
                    }
                    int i = 0;
                    foreach (var e in Sorted(me)) sb.Append($"[{i++}] {e.Kind} {Short(e.Guid)} {Compat260.PosOf(e.Obj).ToString("F0")} {Trim(e.Last)}; ");
                    foreach (var t in _tanks.Values) sb.Append($"tank {t.Key} {Compat260.Liters(t.Last):0.0} l; ");
                    return TestHarness.Ok(sb.Length > 0 ? sb.ToString() : "nothing of the train in this region");
                }
                case "claim":
                {
                    // ask for the cab of the nearest train without stepping in (the door does the same)
                    var t = NearestTrain(out float dist);
                    if (t == null) return TestHarness.Fail("no steam train in this region");
                    string g = Compat260.CarGuid(t);
                    if (Net.Mode == NetMode.Off) return TestHarness.Fail("not in a session");
                    _askGuid = g; _askAt = Now;
                    Request(CAsk, g, scene);
                    return TestHarness.Until(3f, () => HolderOf(g) != Nobody, ok => ok
                        ? (HolderOf(g) == Net.LocalId ? TestHarness.Ok($"the cab of train {Short(g)} is ours ({dist:0} m away)") : TestHarness.Fail($"player {HolderOf(g)} has the cab"))
                        : TestHarness.Fail("no answer from the host"));
                }
                case "release":
                {
                    int n = 0;
                    foreach (var kv in new List<KeyValuePair<string, Holder>>(_holders)) if (kv.Value.Id == Net.LocalId) { Request(CRelease, kv.Key, scene); n++; }
                    _granted.Clear();
                    return TestHarness.Later(0.6f, () => TestHarness.Ok($"released {n} cab(s); {StateLine()}"));
                }
                case "enter":
                {
                    // the door of the nearest train, as the player's interaction would use it (stand next to it first)
                    var t = NearestTrain(out float dist);
                    if (t == null) return TestHarness.Fail("no steam train in this region");
                    var door = DoorOf(t);
                    if (door == null) return TestHarness.Fail("the train has no door object");
                    bool r = Compat260.Bool(Compat260.Call(door, "PerformInteraction"));
                    return TestHarness.Later(2.5f, () => Compat260.InTrainCab() ? TestHarness.Ok($"in the cab (door answered {r})") : TestHarness.Fail($"not in the cab (door answered {r}; {Last})"));
                }
                case "exit":
                {
                    if (!Compat260.InTrainCab()) return TestHarness.Ok("not in a cab");
                    if (!Compat260.TryExitTrain(out string why)) return TestHarness.Fail(why);
                    return TestHarness.Until(5f, () => !Compat260.InTrainCab(), ok => ok ? TestHarness.Ok("out of the cab") : TestHarness.Fail("still in the cab"));
                }
                case "brakes":
                {
                    var t = Compat260.TrainPlayerIsIn() ?? NearestTrain(out _);
                    if (t == null) return TestHarness.Fail("no steam train");
                    bool want = a.Length < 2 || a[1].ToLowerInvariant() != "off";
                    if (Compat260.BrakesOn(t) != want) Compat260.Call(Compat260.EngineOf(t), "ToggleBrakes"); // through the hook: refused off when a friend is here
                    return TestHarness.Later(0.3f, () => Compat260.BrakesOn(t) == want ? TestHarness.Ok($"brakes {(want ? "on" : "off")}") : TestHarness.Fail($"brakes still {(want ? "off" : "on")} ({Last})"));
                }
                case "sw":
                {
                    // sw <n>: switch the n-th track switch of "train list" (nearest first) the other way, with the game's own lever action
                    if (a.Length < 2 || !int.TryParse(a[1], out int n)) return TestHarness.Fail("usage: train sw <n> (see train list)");
                    var me = GameManager.GetPlayerTransform();
                    ListElems();
                    var all = Sorted(me);
                    if (n < 0 || n >= all.Count) return TestHarness.Fail($"no element {n} ({all.Count} here)");
                    var e = all[n];
                    if (e.Kind != "switch") return TestHarness.Fail($"element {n} is a {e.Kind}");
                    var m = Toggled.Match(Ser(e.Obj) ?? "");
                    bool now = m.Success && m.Groups[1].Value.ToLowerInvariant() == "true";
                    if (!Compat260.TryCall(e.Obj, "SetToggled", out _, !now, false)) return TestHarness.Fail("SetToggled could not be called");
                    return TestHarness.Later(1.5f, () => TestHarness.Ok($"switch {Short(e.Guid)} -> {(!now ? "toggled" : "default")}: {Trim(Ser(e.Obj))}; {Last}"));
                }
                case "send":
                {
                    if (scene == null) return TestHarness.Fail("not in a region");
                    int n = SendState(scene, 1, "test");
                    return n > 0 ? TestHarness.Ok($"state of {n} car(s) sent") : TestHarness.Fail("no train car in this region");
                }
                case "fuel":
                case "water":
                {
                    // fuel|water <litres>: pour into the nearest train's tank here (the change goes to the friends in this region)
                    var t = NearestTrain(out _);
                    if (t == null) return TestHarness.Fail("no steam train in this region");
                    float l = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lv) ? lv : 10f;
                    var tank = Compat260.Get(t, sub == "fuel" ? "m_FuelSource" : "m_WaterSource");
                    if (tank == null || Compat260.UnitsPerLiter == 0) return TestHarness.Fail("no tank");
                    long before = Compat260.Units(Compat260.Get(tank, "CurrentVolume"));
                    Compat260.Call(tank, l >= 0 ? "Add" : "Remove", Compat260.Volume((long)(Math.Abs(l) * Compat260.UnitsPerLiter)));
                    return TestHarness.Later(1.2f, () => TestHarness.Ok($"{sub} {Compat260.Liters(before):0.0} -> {Compat260.Liters(Compat260.Units(Compat260.Get(tank, "CurrentVolume"))):0.0} l; {Last}"));
                }
                case "part":
                {
                    // part <m_BrakeShoe|m_Boiler|m_CowCatcher|m_Wheels|m_CookingSurface> <condition>: as a repair would set it
                    var t = NearestTrain(out _);
                    if (t == null || a.Length < 3) return TestHarness.Fail("usage: train part <name> <condition> (near a train)");
                    var c = Compat260.As(Compat260.Get(t, a[1]), Compat260.ComponentT);
                    if (c == null || !float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cond)) return TestHarness.Fail("no such part / bad number");
                    Compat260.Call(c, "SetCondition", cond);
                    return TestHarness.Later(1.2f, () => TestHarness.Ok($"{a[1]} = {Compat260.Float(Compat260.Get(c, "Condition")):0.0}; {Last}"));
                }
                case "boiler":
                {
                    var t = NearestTrain(out _);
                    var b = Compat260.As(Compat260.Get(t, "m_Boiler"), Compat260.BoilerT);
                    if (b == null) return TestHarness.Fail("no train boiler here");
                    bool on = a.Length < 2 || a[1].ToLowerInvariant() != "off";
                    if (on) Compat260.Call(b, "BoilerTryTurnOn"); else Compat260.Call(b, "BoilerTurnOff");
                    return TestHarness.Later(1.2f, () => Compat260.Bool(Compat260.Get(b, "BoilerIsOn")) == on ? TestHarness.Ok($"boiler {(on ? "lit" : "out")}; {Last}") : TestHarness.Fail($"boiler did not change (fuel/water?); {Last}"));
                }
                case "whistle":
                {
                    var t = Compat260.TrainPlayerIsIn() ?? NearestTrain(out _);
                    if (t == null) return TestHarness.Fail("no steam train");
                    _lastWhistle = -10f;
                    bool called = Compat260.TryCall(t, "TootSteamWhistle", out _);
                    return TestHarness.Ok($"whistle {(called ? "pulled" : "could not be pulled")} (friends in this region hear it); {Last}");
                }
                case "alone":
                {
                    string v = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                    AloneOverride = v == "on" ? 1 : v == "off" ? 2 : 0;
                    return TestHarness.Ok($"the train moves {(AloneRule ? "only while its driver is alone in its region" : "with friends around (follow mode)")} ({(AloneOverride == 0 ? "setting" : "test override")})");
                }
                case "teleport":
                    TeleportOn = a.Length < 2 || a[1].ToLowerInvariant() != "off";
                    return TestHarness.Ok("moving out-of-date copies onto the driver's position: " + (TeleportOn ? "on" : "off"));
                case "spline":
                {
                    // what Curvy's controller of the nearest car offers (to check the names Place uses)
                    var t = NearestTrain(out _) as object ?? (CarOfAny());
                    var ctl = Compat260.Get(t, "SplineController");
                    if (ctl == null) return TestHarness.Fail("no spline controller");
                    var sb = new StringBuilder(ctl.GetType().FullName + ":");
                    foreach (var p in ctl.GetType().GetProperties())
                        if (p.Name.Contains("Position") || p.Name.Contains("Spline") || p.Name.Contains("Direction") || p.Name.Contains("Speed"))
                        {
                            object v = null; try { v = p.GetValue(ctl); } catch { }
                            sb.Append(' ').Append(p.Name).Append('=').Append(v is UnityEngine.Object uo ? uo.name : v);
                        }
                    return TestHarness.Ok(sb.ToString());
                }
            }
            return TestHarness.Fail("usage: train [state|list|claim|release|enter|exit|brakes on|off|sw <n>|send|fuel <l>|water <l>|part <name> <cond>|boiler on|off|whistle|alone on|off|auto|teleport on|off|spline]");
        }

        private static object CarOfAny() { ListCars(); foreach (var c in _cars.Values) return c; return null; }

        private static List<Elem> Sorted(Transform me)
        {
            var all = new List<Elem>(_elems.Values);
            if (me != null) { var p = me.position; all.Sort((x, y) => (Compat260.PosOf(x.Obj) - p).sqrMagnitude.CompareTo((Compat260.PosOf(y.Obj) - p).sqrMagnitude)); }
            return all;
        }

        private static object NearestTrain(out float dist)
        {
            dist = 0f; object best = null; float bd = float.MaxValue;
            var me = GameManager.GetPlayerTransform();
            foreach (var t in Compat260.FindAll(Compat260.SteamTrainT))
            {
                float d = me != null ? Vector3.Distance(me.position, Compat260.PosOf(t)) : 0f;
                if (d < bd) { bd = d; best = t; }
            }
            dist = best != null ? bd : 0f;
            return best;
        }

        private static object DoorOf(object train)
        {
            foreach (var d in Compat260.FindAll(Compat260.DoorT)) if (Compat260.Same(Compat260.Get(d, "m_ParentSteamTrain"), train)) return d;
            return null;
        }

        private static string P(Vector3 v) => v.x.ToString("0.0", CultureInfo.InvariantCulture) + "," + v.y.ToString("0.0", CultureInfo.InvariantCulture) + "," + v.z.ToString("0.0", CultureInfo.InvariantCulture);
        private static string Trim(string s) => s == null ? "-" : s.Length > 60 ? s.Substring(0, 60) + "…" : s;

        private static TestHarness.Res ShotgunCommand(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            var pm = GameManager.GetPlayerManagerComponent();
            if (sub == "" || sub == "info")
            {
                var sb = new StringBuilder($"2.60 content {(Compat260.Present ? "present" : "absent")}; events {Compat260.ShotgunFireEvent}/{Compat260.ShotgunDryFireEvent}; WeaponArg.Shotgun={WeaponArg.Shotgun}; GunType value {Compat260.ShotgunGunType}");
                var gi = pm != null ? pm.m_ItemInHands : null;
                var gun = gi != null ? gi.m_GunItem : null;
                if (gun != null) sb.Append($"; in hands: {gi.name} GunType={(int)gun.m_GunType} shotgun={Compat260.IsShotgun(gun)} arg={Compat260.WeaponArgOf(gun)}");
                else sb.Append("; no gun in hands");
                if (Compat260.LocalShooterSpread(out int pel, out float spr)) sb.Append($"; shooter: {pel} projectile(s), spread {spr:0.0}°");
                var skill = Compat260.Call(typeof(GameManager), "GetSkillShotgun");
                if (skill != null) sb.Append($"; skill damage x{Compat260.Float(Compat260.Call(skill, "GetDamageScale")):0.00}, aim assist {Compat260.Float(Compat260.Call(skill, "GetAimAssistAngleDegrees")):0.0}°");
                return TestHarness.Ok(sb.ToString());
            }
            if (sub == "give")
            {
                // the gun and its shells: the item names are guesses from the game's naming, so each one is tried and reported
                if (pm == null || !WorldSync.InGame()) return TestHarness.Fail("not in a game");
                var inv = GameManager.GetInventoryComponent();
                var got = new List<string>();
                foreach (var (name, n) in new[] { ("GEAR_Shotgun", 1), ("GEAR_ShotgunAmmoSingle", 10), ("GEAR_ShotgunShell", 10), ("GEAR_ShotgunAmmoBuckshot", 10), ("GEAR_ShotgunAmmoSlug", 5), ("GEAR_ShotgunShellBuckshot", 10), ("GEAR_ShotgunShellSlug", 5) })
                {
                    int before = 0; try { before = inv.GetNumGearWithName(name); } catch { }
                    try { pm.AddItemCONSOLE(name, n, 1f); } catch { }
                    int after = before; try { after = inv.GetNumGearWithName(name); } catch { }
                    if (after > before) got.Add($"{name} x{after - before}");
                }
                return got.Count > 0 ? TestHarness.Ok("added: " + string.Join(", ", got)) : TestHarness.Fail("none of the guessed item names exist in this game");
            }
            if (sub == "sound")
            {
                var t = GameManager.GetPlayerTransform();
                if (t == null) return TestHarness.Fail("not in a game");
                uint id = GameSound.PlayAt("wp17:shotgun", Compat260.ShotgunFireEvent, t.position + t.forward * 8f);
                return id != 0 ? TestHarness.Ok($"{Compat260.ShotgunFireEvent} played 8 m ahead (id {id})") : TestHarness.Fail($"{Compat260.ShotgunFireEvent} did not play (2.55, or the bank is not loaded)");
            }
            if (sub == "aim")
            {
                // which friends a shotgun shot along the view would hit now, pellet by pellet (nothing is sent: friendly fire is not this package's)
                var cam = GameManager.GetMainCamera();
                if (cam == null) return TestHarness.Fail("no camera");
                if (!Compat260.LocalShooterSpread(out int pel, out float spr) || pel <= 1) { pel = Compat260.ShotgunPelletsDefault; spr = Compat260.ShotgunSpreadDefault; }
                var sb = new StringBuilder($"{pel} pellets, {spr:0.0}°:");
                int any = 0;
                foreach (var b in _mod.Players.Bodies(CoopMod.CurrentScene() ?? ""))
                {
                    int hits = Compat260.ShotgunPelletHits(cam.transform.position, cam.transform.forward, b.Pos, b.Yaw, b.Crouch, b.Lying, pel, spr, out float t, out bool head);
                    if (hits == 0) continue;
                    any++;
                    sb.Append($" player {b.Id}: {hits} hit(s) at {t:0.0} m{(head ? " incl. head" : "")} ~{Compat260.ShotgunDamagePercent(hits, t):0} %;");
                }
                return any > 0 ? TestHarness.Ok(sb.ToString()) : TestHarness.Fail(sb + " nobody in the cone");
            }
            return TestHarness.Fail("usage: shotgun [info|give|sound|aim]");
        }

        private static TestHarness.Res HeaterCommand(string[] a)
        {
            if (!Compat260.Present) return Not260();
            ListHeaters(); _nextHeaterList = Now + ListEvery;
            var me = GameManager.GetPlayerTransform();
            Heat best = null; float bd = float.MaxValue;
            foreach (var h in _heaters) { float d = me != null ? Vector3.Distance(me.position, h.Pos) : 0f; if (d < bd) { bd = d; best = h; } }
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            if (sub == "")
            {
                var sb = new StringBuilder($"{_heaters.Count} placed heater(s):");
                foreach (var h in _heaters) { ReadHeater(h); sb.Append($" at {P(h.Pos)} on={h.On} rate={h.Rate} fuel={Compat260.Liters(h.Fuel):0.00} l;"); }
                return TestHarness.Ok(sb.ToString());
            }
            if (best == null) return TestHarness.Fail("no placed whale-oil heater in this region");
            switch (sub)
            {
                case "on": Compat260.Call(best.Obj, "TurnOn"); break;
                case "off": Compat260.Call(best.Obj, "TurnOff"); break;
                case "rate": if (a.Length > 1 && int.TryParse(a[1], out int r)) Compat260.Call(best.Obj, "SetBurnRate", r); break;
                case "fuel":
                    if (a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var l) && Compat260.UnitsPerLiter > 0)
                        Compat260.Call(best.Obj, "AddFuel", Compat260.Volume((long)(l * Compat260.UnitsPerLiter)));
                    break;
                default: return TestHarness.Fail("usage: heater [on|off|rate <n>|fuel <litres>] (the nearest placed heater)");
            }
            return TestHarness.Later(1.5f, () => { ReadHeater(best); return TestHarness.Ok($"heater {bd:0.0} m away: on={best.On} rate={best.Rate} fuel={Compat260.Liters(best.Fuel):0.00} l; {Last}"); });
        }

        private static TestHarness.Res ExchangeCommand(string[] a)
        {
            if (!Compat260.Present) return Not260();
            var boxes = Compat260.FindAll(Compat260.ExchangeBoxT);
            string scene = Scene();
            bool others = OthersIn(scene, out var who);
            return TestHarness.Ok($"{boxes.Count} exchange box(es) in this region; usable here: {(others && Shared() ? "no, " + who + " is here" : "yes")}");
        }
    }

    /// <summary>
    /// The hook bodies (applied by hand in TrainSync.ApplyHooks; every one starts with the cheap "no session" check and never
    /// lets an exception reach the game). The prefixes that skip the game's method each say why.
    /// </summary>
    internal static class TrainPatches
    {
        /// <summary>
        /// The train's door, from outside: the cab may only be entered by the player who has it (or gets it now). Skipping the
        /// door's action is the only way to keep a second player out of the cab (their copy would drive apart from the driver's).
        /// From inside (leaving), always allowed.
        /// </summary>
        public static bool DoorPrefix(object __instance, ref bool __result)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld || Compat260.InTrainCab()) return true;
                var train = Compat260.Get(__instance, "m_ParentSteamTrain");
                if (train == null || TrainSync.MayEnter(train, true)) return true;
                __result = false;
                return false;
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("door hook", "door: " + e.Message); return true; }
        }

        /// <summary>The game's own "enter the cab": the last line against a second player in the cab (see DoorPrefix).</summary>
        public static bool EnterPrefix(object __instance)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return true;
                return TrainSync.MayEnter(__instance, false);
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("enter hook", "enter: " + e.Message); return true; }
        }

        /// <summary>
        /// A region copy from the player who drives says "the player is in the cab": in OUR game that would put us in their cab.
        /// The game keeps that as m_PendingEnterTrain until after the load; it is cleared when somebody else has the cab.
        /// </summary>
        public static void PostLoadPrefix(object __instance)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return;
                byte h = TrainSync.HolderOf(Compat260.CarGuid(__instance));
                if (h == 255 || h == CoopMod.Instance.Net.LocalId) return;
                if (!Compat260.Bool(Compat260.Get(__instance, "m_PendingEnterTrain"))) return;
                Compat260.Set(__instance, "m_PendingEnterTrain", false);
                TrainSync.Refused++;
                CoopMod.Log($"Train: the region copy said the player is in the cab, but player {h} drives it: we start outside");
                CoopMod.Hud(L.T($"Treni {TrainSync.Name(h)} sürüyor: kabinin dışında başladın", $"{TrainSync.Name(h)} is driving the train: you start outside the cab"));
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("postload hook", "after load: " + e.Message); }
        }

        /// <summary>
        /// The brake lever. Putting the brakes ON is always fine. Taking them OFF is skipped while another player is in the
        /// train's region (the alone rule) or when the cab is somebody else's: that is what keeps the train standing.
        /// </summary>
        public static bool BrakesPrefix(object __instance)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off || TrainSyncBrakes.Applying) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return true;
                if (!Compat260.Bool(Compat260.Get(__instance, "BrakesActive"))) return true;
                var train = Compat260.TrainPlayerIsIn();
                if (train == null || !Compat260.Same(Compat260.EngineOf(train), __instance)) return true;
                byte h = TrainSync.HolderOf(Compat260.CarGuid(train));
                if (h != 255 && h != CoopMod.Instance.Net.LocalId)
                {
                    TrainSync.Refused++;
                    CoopMod.Hud(L.T($"Treni {TrainSync.Name(h)} sürüyor", $"The train is driven by {TrainSync.Name(h)}"));
                    return false;
                }
                if (TrainSync.AloneRule && TrainSync.OthersIn(CoopMod.CurrentScene(), out var who))
                {
                    TrainSync.Refused++;
                    CoopMod.Hud(L.T($"Tren hareket edemez: {who} bu bölgede", $"The train can't move: {who} is in this region"));
                    return false;
                }
                return true;
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("brakes hook", "brakes: " + e.Message); return true; }
        }

        /// <summary>
        /// The train touched a region border (LoadScene). Skipped (and the train stopped) while somebody else is in the region
        /// it leaves or enters: their copy of that region would keep the train, or lack it.
        /// </summary>
        public static bool BorderPrefix(LoadScene __instance, object trainCar)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return true;
                return TrainSync.MayCross(__instance, trainCar);
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("border hook", "region border: " + e.Message); return true; }
        }

        /// <summary>TrainCar.Serialize: a car whose copy here is out of date is saved with the driver's state of it.</summary>
        public static void CarSavePostfix(object __instance, object __result)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { TrainSync.SubstituteSave(__instance, __result); }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("car save hook", "car save: " + e.Message); }
        }

        /// <summary>TrainCar.SerializeScene: cars the driver has in this region that our copy lacks join the saved list.</summary>
        public static void SceneSavePostfix(object __result)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { TrainSync.AppendMissing(__result); }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("scene save hook", "region train list: " + e.Message); }
        }

        /// <summary>The steam whistle of the train we drive: the friends in the region hear it.</summary>
        public static void WhistlePostfix(object __instance)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return;
                var mine = Compat260.TrainPlayerIsIn();
                if (mine != null && Compat260.Same(mine, __instance)) TrainSync.LocalWhistle(__instance);
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("whistle hook", "whistle: " + e.Message); }
        }

        /// <summary>
        /// Tanks, parts and the firebox of a train whose copy here is out of date (it stands where the train no longer is):
        /// skipped, so nothing is poured into, repaired on or taken from a train that is not there.
        /// </summary>
        public static bool TrainPartPrefix(object __instance, ref bool __result)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return true;
                var train = Compat260.Get(__instance, "m_Train");
                if (train == null) { var boiler = Compat260.Get(__instance, "m_Boiler"); if (boiler != null) train = Compat260.Get(boiler, "m_Train"); }
                if (!TrainSync.IsStale(train)) return true;
                TrainSync.Refused++;
                CoopMod.Hud(L.T("Bu tren kopyası eski: tren başka yerde durdu. Bölgeye yeniden girince düzelir.", "This copy of the train is out of date: the train stopped elsewhere. It is right again when you re-enter this region."));
                __result = false;
                return false;
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("part hook", "train part: " + e.Message); return true; }
        }

        /// <summary>
        /// The island exchange box keeps what was paid in the region's own save; two players paying into their own copies at
        /// once would lose one payment when the region is handed over. Skipped while another player is in the region.
        /// </summary>
        public static bool ExchangePrefix(ref bool __result)
        {
            if (TrainSync.Active == false || CoopMod.Instance.Net.Mode == NetMode.Off) return true;
            try
            {
                if (!CoopMod.Instance.Items.SharedWorld) return true;
                if (!TrainSync.OthersIn(CoopMod.CurrentScene(), out var who)) return true;
                TrainSync.Refused++;
                CoopMod.Hud(L.T($"Takas kutusu şimdilik bölgede tek başınayken kullanılır ({who} burada)", $"For now the exchange box can only be used while you are alone in this region ({who} is here)"));
                __result = false;
                return false;
            }
            catch (Exception e) { TrainSync.Errors++; Compat260.Once("exchange hook", "exchange box: " + e.Message); return true; }
        }
    }

    /// <summary>The brake lever is pulled by the mod itself (holding the train still): the hook lets that through.</summary>
    internal static class TrainSyncBrakes { internal static bool Applying; }
}
