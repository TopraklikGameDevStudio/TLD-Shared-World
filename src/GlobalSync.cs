using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using AnimatedTimedHoldInteraction = Il2CppTLD.Interactions.AnimatedTimedHoldInteraction;
using BeachcombingManager = Il2CppTLD.Gameplay.BeachcombingManager;
using ExchangeBox = Il2CppTLD.Trader.ExchangeBox;
using RepairableInteractiveItem = Il2CppInteractiveObjects.RepairableInteractiveItem;
using TraderRadio = Il2CppTLD.Trader.TraderRadio;
using Transmitter = Il2CppInteractiveObjects.Transmitter;
using TransmitterManager = Il2CppInteractiveObjects.TransmitterManager;
using TransmitterSwitchInteraction = Il2CppInteractiveObjects.TransmitterSwitchInteraction;

namespace TLDCoop
{
    /// <summary>
    /// World-level (global) state follows the host (0.15, WP13). The game keeps these in its GLOBAL save, which a
    /// friend gets only once, at join; without this each game drifts on its own from then on.
    ///  - Aurora. The aurora itself is a weather set ("ClearAurora") and WorldSync already sends the host's weather, so
    ///    the sky comes from the host. What the weather does not carry: (1) the aurora manager's own decisions (a forced
    ///    aurora after days without one or from a transmitter, "no aurora yet" in a new game) - a client's own forcing is
    ///    skipped and its saved decisions are the host's; (2) which AURORA FIELDS are live: at every aurora each field (live
    ///    wires, the lights and switches that need a field) rolls its own chance on every game, so one player had
    ///    lights and live wires where the friend beside them had none. The lowest-id player in a scene (the host when it
    ///    is there) tells the others in that scene how its fields came out, and they follow. (3) Aurora-powered switches
    ///    (AuroraActivatedToggle) are not in the scene save: a flip is sent to everyone in the scene, and a friend who
    ///    comes in gets them all from the scene's lowest-id player.
    ///  - Global blobs: managers with a safe Serialize/Deserialize (beachcombing, aurora screens, transmitters ...) are
    ///    copied from the host when they change; one setting lists the keys, so a bad one can be switched off.
    ///  - Host-only for 0.15: the trader (radio, exchange box) and transmitter repairs/switches change global state the
    ///    host's game would never hear about, so a client's game refuses them with a clear line.
    /// Nothing here runs outside a session; everything that touches the game is in a try/catch, said once and counted.
    /// </summary>
    internal static class GlobalSync
    {
        internal const string DefaultKeys = "beachcombing,aurorascreens,transmitters";

        private static CoopMod _mod;
        private static Network Net => _mod.Net;
        private static MelonPreferences_Entry<bool> _auroraSetting;
        private static MelonPreferences_Entry<string> _keysSetting;
        private static bool AuroraOn { get { try { return _auroraSetting == null || _auroraSetting.Value; } catch { return true; } } }

        /// <summary>A client in the host's world, aurora sync on: its own aurora decisions are skipped (GlobalPatches).</summary>
        internal static bool HostDrivesAurora;
        /// <summary>A client playing the host's shared world: the trader and the transmitters belong to the host's game.</summary>
        internal static bool ClientGuard;
        /// <summary>A session is on (the cheap first check of the switch hook).</summary>
        internal static bool Active;
        /// <summary>We are setting an aurora switch ourselves: not a player's flip, not sent back.</summary>
        internal static bool ApplyingSwitch;

        // ---- counters for the state dump ----
        internal static int AuroraSent, AuroraGot, SavedApplied, SavedStillDiffers, MismatchEpisodes, ForceSkips;
        internal static int FieldsSent, FieldsGot, FieldsFixed, FieldsFailed;
        internal static int SwitchesSent, SwitchesGot, SwitchesSet, SwitchesMissing;
        internal static int TradeRefused, TransmitterRefused, UnknownKeys, Errors;
        internal static string LastError = "-", LastRefused = "-", FieldAuthority = "-";
        private static readonly HashSet<string> _said = new();
        private static readonly List<(string What, bool Ok)> _hooks = new();

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop") ?? MelonPreferences.CreateCategory("TLDCoop", "TLD Ortak Dunya");
                _auroraSetting = cat.CreateEntry("KutupIsiklariSunucudan", true, "Aurora follows the host: the host's aurora (forced auroras, which live wires and powered lights are live) is everyone's; off = each game decides its own (the sky still follows the host's weather) / Kutup isiklari sunucudan: sunucunun kutup isiklari (zorlanan kutup isiklari, hangi elektrikli tellerin ve isiklarin calistigi) herkesin olur; kapatilirsa her oyun kendisi karar verir (gokyuzu yine sunucunun havasini izler)");
                _keysSetting = cat.CreateEntry("KuresalDurumlar", DefaultKeys, "World-level states copied from the host while playing, comma separated (remove one if it causes trouble): beachcombing (what the sea washes up after a blizzard), aurorascreens (what screens show in an aurora), transmitters (repaired radio transmitters); also known but off: toxicfog, packs / Oyun sirasinda sunucudan kopyalanan dunya durumlari, virgulle (sorun cikarani silin): beachcombing (tipidan sonra sahile vuranlar), aurorascreens (kutup isiklarinda ekranlarda yazanlar), transmitters (onarilan telsiz vericileri); bilinen ama kapali olanlar: toxicfog, packs");
            }
            catch (Exception e) { CoopMod.Log("Global sync: settings could not be made (" + e.Message + "); the defaults are used"); }
            AddBlobs();
            ReadKeySetting();
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteJoined += (id, name) => { _told.Remove(id); };
            mod.Net.OnRemoteLeft += id => { _told.Remove(id); if (_wantFrom == id) ClearWanted(); };
            mod.Net.OnStopped += Reset;
            CoopEvents.PlayerInWorld += OnPlayerInWorld;
            ApplyPatches(mod.HarmonyInstance);
            CoopMod.AddTick("Global sync", Tick);
            TestHarness.Register("aurora", AuroraCmd);
            TestHarness.Register("gblob", BlobCmd);
            TestHarness.AddState("global", StateLine);
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Global sync: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static void Reset()
        {
            HostDrivesAurora = false; ClientGuard = false;
            _host = default; _hostAt = -100f; _hereActiveSaid = null; _mismatchSince = -1f; _mismatchSaid = false;
            _sentAurora = default; _sentSig = null; _lastAuroraSend = -100f; _hostActiveSaid = null;
            _told.Clear(); _tellSoon = false;
            ClearWanted(); _fields.Clear(); _keyOf.Clear(); _fixes.Clear(); _fieldsScene = null; _sentFieldSig = 0; _sentFieldActive = false; _lastFieldSend = -100f;
            _pendingSwitches.Clear(); _myFlips.Clear(); _switchKnown.Clear(); Active = false; ApplyingSwitch = false;
            foreach (var b in _blobs) { b.HostText = null; b.HostHash = 0; b.Pending = false; b.AppliedHash = 0; b.LocalAfter = 0; b.SentHash = 0; b.NextFullSend = 0f; b.NextChangeSend = 0f; }
        }

        // =====================================================================================
        // every frame (the two switches) and a few times a second (the rest)
        // =====================================================================================
        private static float _nextKeysRead, _nextAurora, _nextBlobs, _nextFields;

        private static void Tick(string scene)
        {
            bool client = false;
            try { client = Net.Mode == NetMode.Client && Net.IsConnected && _mod.Items.SharedWorld; } catch { }
            ClientGuard = client;
            HostDrivesAurora = client && AuroraOn && WorldSync.HostDrivesWeather;
            Active = Net.Mode != NetMode.Off;
            if (!Active) return;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextKeysRead) { _nextKeysRead = now + 3f; ReadKeySetting(); }
            if (scene == null) return; // a menu or a loading screen
            if (Net.Mode == NetMode.Host)
            {
                if (Net.Remotes.Count == 0 || !WorldSync.InGame() || WorldSync.Loading()) return;
                if (now >= _nextAurora || _tellSoon)
                {
                    _nextAurora = now + 1f; _tellSoon = false;
                    try { TellNewcomers(); } catch (Exception e) { Oops("telling a newcomer", e); }
                    try { AuroraHostTick(now); } catch (Exception e) { Oops("sending the aurora", e); }
                }
                if (now >= _nextBlobs) { _nextBlobs = now + 5f; try { BlobsHostTick(now); } catch (Exception e) { Oops("sending world states", e); } }
            }
            else if (client)
            {
                if (now >= _nextAurora) { _nextAurora = now + 1f; try { AuroraClientTick(now); } catch (Exception e) { Oops("following the host's aurora", e); } }
                if (now >= _nextBlobs) { _nextBlobs = now + 2f; try { BlobsClientTick(now); } catch (Exception e) { Oops("applying world states", e); } }
            }
            if (now >= _nextFields) { _nextFields = now + 1f; try { FieldsTick(now, scene); } catch (Exception e) { Oops("aurora fields", e); } }
        }

        /// <summary>Nothing is applied while a scene loads, during the first seconds of a game, or under a menu.</summary>
        private static string NotNow()
        {
            if (!WorldSync.Settled()) return "loading";
            try { if (InterfaceManager.IsOverlayActiveImmediate()) return "a menu is open"; } catch { }
            return null;
        }

        private static string PlayerNotFree()
        {
            try
            {
                var pm = GameManager.GetPlayerManagerComponent();
                if (pm == null) return "no player";
                var mode = pm.GetControlMode();
                return mode == PlayerControlMode.Normal ? null : "the player is busy (" + mode + ")";
            }
            catch { return null; }
        }

        // =====================================================================================
        // the aurora
        // =====================================================================================
        private struct AuroraState { public bool Known, Active, Fully, Boost; public float Alpha, Hours; public int Stage; public string Saved; }

        // host
        private static AuroraState _sentAurora; private static string _sentSig, _savedHere; private static float _lastAuroraSend = -100f, _nextSavedRead; private static bool? _hostActiveSaid;
        // client: the host's as last heard
        private static AuroraState _host; private static float _hostAt = -100f;
        private static float _lastSavedApply = -100f, _nextSavedLook, _mismatchSince = -1f; private static bool _mismatchSaid, _savedBroken; private static bool? _hereActiveSaid;

        private static AuroraState ReadLocal(bool withSaved)
        {
            var s = new AuroraState { Stage = -1 };
            AuroraManager am = null;
            try { am = GameManager.GetAuroraManager(); } catch { }
            if (am == null) return s;
            s.Known = true;
            try { s.Active = am.AuroraIsActive(); } catch { }
            try { s.Alpha = am.m_NormalizedActive; } catch { try { s.Alpha = am.GetNormalizedAlpha(); } catch { } }
            try { s.Fully = am.IsFullyActive(); } catch { }
            try { s.Boost = am.IsAuroraBoostEnabled(); } catch { }
            try { var uni = GameManager.GetUniStorm(); if (uni != null) { s.Stage = (int)uni.GetWeatherStage(); s.Hours = uni.GetElapsedHours(); } } catch { }
            if (withSaved) { try { s.Saved = am.Serialize() ?? ""; } catch { s.Saved = null; } }
            return s;
        }

        private static void AuroraHostTick(float now)
        {
            if (!AuroraOn) return;
            // the live state every second, the save text (a game-side serialization) every 5 s
            bool readSaved = now >= _nextSavedRead;
            var s = ReadLocal(readSaved);
            if (!s.Known) return;
            if (readSaved) { _nextSavedRead = now + 5f; if (s.Saved != null) _savedHere = s.Saved; }
            s.Saved ??= _savedHere;
            if (_hostActiveSaid != s.Active)
            {
                if (_hostActiveSaid != null) CoopMod.Log(s.Active ? $"Aurora: started on the host's game (weather {StageName(s.Stage)}); the friends follow" : "Aurora: ended on the host's game");
                _hostActiveSaid = s.Active;
            }
            string sig = DecisionSig(s.Saved);
            bool changed = s.Active != _sentAurora.Active || s.Fully != _sentAurora.Fully || s.Boost != _sentAurora.Boost || s.Stage != _sentAurora.Stage
                || Mathf.Abs(s.Alpha - _sentAurora.Alpha) >= 0.1f || sig != _sentSig;
            if (!changed && now - _lastAuroraSend < 10f) return;
            SendAurora(s, 255);
            _sentAurora = s; _sentSig = sig; _lastAuroraSend = now;
        }

        private static void SendAurora(AuroraState s, byte to)
        {
            var w = Net.Begin(Msg.Aurora);
            w.Put((byte)((s.Active ? 1 : 0) | (s.Fully ? 2 : 0) | (s.Boost ? 4 : 0)));
            w.Put(s.Alpha); w.Put(s.Stage); w.Put(s.Saved ?? ""); w.Put(s.Hours);
            if (to == 255) Net.Send(w, DeliveryMethod.ReliableOrdered); else Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
            AuroraSent++;
        }

        private static void OnAurora(NetDataReader r)
        {
            byte flags = r.GetByte(); float alpha = r.GetFloat(); int stage = r.GetInt(); string saved = r.GetString();
            float hours = r.AvailableBytes >= 4 ? r.GetFloat() : 0f;
            bool was = _host.Known && _host.Active;
            _host = new AuroraState { Known = true, Active = (flags & 1) != 0, Fully = (flags & 2) != 0, Boost = (flags & 4) != 0, Alpha = alpha, Stage = stage, Saved = saved, Hours = hours };
            _hostAt = Time.realtimeSinceStartup;
            AuroraGot++;
            if (AuroraGot == 1 || was != _host.Active) CoopMod.Log($"Aurora: the host's is {(_host.Active ? "on" : "off")} (weather {StageName(stage)}, strength {alpha:0.00})");
        }

        private static void AuroraClientTick(float now)
        {
            if (!AuroraOn || !_host.Known) { _mismatchSince = -1f; return; }
            if (NotNow() == "loading") { _mismatchSince = -1f; return; }
            AuroraManager am = null;
            try { am = GameManager.GetAuroraManager(); } catch { }
            if (am == null) return;

            // 1. the aurora's own decisions (forced aurora, "no aurora yet", the count) are the host's. Only when one of
            //    them differs: the "last aurora" clock in the same text ticks all through every aurora.
            if (!_savedBroken && !string.IsNullOrEmpty(_host.Saved) && now >= _nextSavedLook)
            {
                _nextSavedLook = now + 5f;
                string here = null;
                try { here = am.Serialize(); } catch { }
                string want = DecisionSig(_host.Saved);
                if (here != null && DecisionSig(here) != want && now - _lastSavedApply >= 10f)
                {
                    _lastSavedApply = now;
                    try
                    {
                        am.Deserialize(_host.Saved);
                        SavedApplied++;
                        string after = null; try { after = am.Serialize(); } catch { }
                        if (after != null && DecisionSig(after) != want && SavedStillDiffers++ == 0)
                            CoopMod.Log($"Aurora: the host's saved state was applied but still reads differently here ({DecisionSig(after)} / host {want})");
                        if (SavedApplied == 1) CoopMod.Log("Aurora: this game's aurora decisions follow the host's now");
                    }
                    catch (Exception e) { _savedBroken = true; Oops("applying the host's aurora state (stopped for this session)", e); }
                }
            }

            // 2. watch that the sky agrees (the weather that makes it is WorldSync's): said once per episode, counted
            bool hereActive = false;
            try { hereActive = am.AuroraIsActive(); } catch { }
            if (_hereActiveSaid != hereActive)
            {
                if (_hereActiveSaid != null) CoopMod.Log($"Aurora: {(hereActive ? "started" : "ended")} here (the host's is {(_host.Active ? "on" : "off")})");
                _hereActiveSaid = hereActive;
            }
            bool fresh = now - _hostAt < 30f;
            if (fresh && hereActive != _host.Active)
            {
                if (_mismatchSince < 0f) _mismatchSince = now;
                else if (!_mismatchSaid && now - _mismatchSince > 45f)
                {
                    _mismatchSaid = true; MismatchEpisodes++;
                    int st = -1; try { st = (int)GameManager.GetUniStorm().GetWeatherStage(); } catch { }
                    CoopMod.Log($"Aurora: differs from the host's for {now - _mismatchSince:0} s (here {(hereActive ? "on" : "off")}, weather {StageName(st)}; host {(_host.Active ? "on" : "off")}, weather {StageName(_host.Stage)})");
                }
            }
            else
            {
                if (_mismatchSaid) CoopMod.Log($"Aurora: agrees with the host again after {now - _mismatchSince:0} s");
                _mismatchSince = -1f; _mismatchSaid = false;
            }
        }

        private static bool Agrees(out string why)
        {
            why = null;
            if (!_host.Known) { why = "nothing heard from the host yet"; return false; }
            if (Time.realtimeSinceStartup - _hostAt > 30f) { why = "the host's aurora state is old"; return false; }
            bool here = false;
            try { var am = GameManager.GetAuroraManager(); here = am != null && am.AuroraIsActive(); } catch { }
            if (here != _host.Active) { why = $"here {(here ? "on" : "off")}, host {(_host.Active ? "on" : "off")}"; return false; }
            return true;
        }

        // the count of auroras is left out too: both games count the same auroras, a moment apart, and a load-time
        // Deserialize at every aurora's start would be more risk than a counter is worth
        private static readonly string[] DecisionKeys = { "m_ForceDisable", "m_ForceAuroraNextOpportunity", "m_ForceAuroraEarlyWindowAllowed",
            "m_ForceAuroraLateWindowAllowed", "m_ForceAuroraDurationOverride", "m_IsDoingForceAurora", "m_HasForcedAuroraStarted" };

        /// <summary>The parts of the aurora's save text that decide something (the "last aurora" clock is left out).</summary>
        internal static string DecisionSig(string json)
        {
            if (string.IsNullOrEmpty(json)) return "";
            var sb = new StringBuilder();
            foreach (var k in DecisionKeys) sb.Append(JsonValue(json, k) ?? "-").Append('|');
            return sb.ToString();
        }

        /// <summary>The raw value after "key": in a flat JSON object. By hand because the game writes Infinity and NaN,
        /// which System.Text.Json refuses.</summary>
        internal static string JsonValue(string json, string key)
        {
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return null;
            i = json.IndexOf(':', i + key.Length + 2);
            if (i < 0) return null;
            int j = i + 1;
            while (j < json.Length && json[j] != ',' && json[j] != '}') j++;
            return json.Substring(i + 1, j - i - 1).Trim();
        }

        // =====================================================================================
        // the aurora fields of a scene: which live wires and powered lights are live this aurora
        // =====================================================================================
        private sealed class FieldRef { public AuroraField F; public string Key; public int KeyHash; }
        private static readonly List<FieldRef> _fields = new();
        private static readonly Dictionary<IntPtr, string> _keyOf = new();
        private static string _fieldsScene; private static float _nextFieldList;
        private static int _sentFieldSig; private static bool _sentFieldActive; private static float _lastFieldSend = -100f; private static bool _fieldsSendSoon;
        // what the scene's authority said
        private static readonly Dictionary<string, byte> _want = new();
        private static string _wantScene; private static byte _wantFrom = 255; private static bool _wantAurora; private static float _wantAt = -100f;
        private const byte FieldLive = 1, FieldMayRoll = 2;
        // how often each field had to be set this aurora: a game that keeps putting one back is left alone after 3 (no flicker)
        private static readonly Dictionary<string, int> _fixes = new();
        private static float _lastFixLog = -100f; private static int _fixesUnlogged;

        private static void ClearWanted() { _want.Clear(); _wantScene = null; _wantFrom = 255; _wantAurora = false; _wantAt = -100f; }

        private static void FieldsTick(float now, string scene)
        {
            if (!AuroraOn || !_mod.Items.SharedWorld) return;
            // after any loading the scene's objects may be new ones: list them again then (a "send soon" waits for it)
            if (NotNow() == "loading") { _fieldsScene = null; _switchKnown.Clear(); _keyOf.Clear(); return; } // (addresses of destroyed objects get reused)
            if (scene != _fieldsScene || now >= _nextFieldList) RefreshFields(scene, now);
            if (_pendingSwitches.Count > 0) ApplyPendingSwitches(scene);
            // who speaks for this scene: the lowest id standing in it (the host whenever it is there)
            bool others = false, lower = false; byte lowest = Net.LocalId;
            foreach (var p in _mod.Players.Snapshot())
            {
                if (!p.HasState || p.Age > 10f || p.Scene != scene) continue;
                others = true;
                if (p.Id < Net.LocalId) { lower = true; if (p.Id < lowest) lowest = p.Id; }
            }
            FieldAuthority = !others ? "alone" : lower ? "player " + lowest : "this game";
            bool active = false;
            try { var am = GameManager.GetAuroraManager(); active = am != null && am.AuroraIsActive(); } catch { }
            bool soon = _fieldsSendSoon; _fieldsSendSoon = false;
            if (!others) return;
            if (!lower)
            {
                SendFieldsIfNeeded(scene, active, now, soon);
                // a friend has just come into this scene: how its aurora switches stand (they are not in the scene save)
                if (soon) { var sw = AllSwitches(); if (sw.Count > 0) SendSwitches(scene, sw, true); }
            }
            else ApplyWantedFields(scene, active);
        }

        private static void RefreshFields(string scene, float now)
        {
            if (scene != _fieldsScene) { _keyOf.Clear(); _fixes.Clear(); _switchKnown.Clear(); _fieldsScene = scene; _sentFieldSig = 0; _sentFieldActive = false; }
            _nextFieldList = now + 10f;
            _fields.Clear();
            AuroraFieldsSceneManager mgr = null;
            try { mgr = AuroraManager.m_AuroraFieldsSceneManager; } catch { }
            if (mgr == null) { try { mgr = AuroraManager.GetAuroraFieldsSceneManager(); } catch { } }
            var list = mgr?.m_RegisteredAuroraFields;
            if (list == null) return;
            int n = list.Count;
            for (int i = 0; i < n && i < 4000; i++)
            {
                AuroraField f = null;
                try { f = list[i]; } catch { }
                if (f == null) continue;
                string key = KeyOf(f);
                if (key != null) _fields.Add(new FieldRef { F = f, Key = key, KeyHash = Hash(key) });
            }
        }

        /// <summary>The same object on every game: its object guid (what the scene save uses), else name and position
        /// (scene objects stand at the same place in every copy of the game).</summary>
        private static string KeyOf(Component c)
        {
            try
            {
                if (_keyOf.TryGetValue(c.Pointer, out var k)) return k;
                string g = null;
                try { g = ObjectGuid.MaybeGetGuidFromGameObject(c.gameObject); } catch { }
                if (string.IsNullOrEmpty(g))
                {
                    var p = c.transform.position;
                    g = $"{c.gameObject.name}@{Mathf.RoundToInt(p.x * 10f)},{Mathf.RoundToInt(p.y * 10f)},{Mathf.RoundToInt(p.z * 10f)}";
                }
                _keyOf[c.Pointer] = g;
                return g;
            }
            catch { return null; }
        }

        private static byte StateOf(AuroraField f)
        {
            byte st = 0;
            if (f.m_IsActive) st |= FieldLive;
            if (f.m_CanRollChance) st |= FieldMayRoll;
            return st;
        }

        /// <summary>Order-free signature of the fields' states: equal on two games when their fields stand the same.</summary>
        private static int FieldSig(out int total, out int live)
        {
            total = 0; live = 0; uint sig = 0;
            foreach (var fr in _fields)
            {
                byte st;
                try { st = StateOf(fr.F); } catch { continue; }
                total++; if ((st & FieldLive) != 0) live++;
                unchecked { uint x = (uint)fr.KeyHash ^ ((uint)st * 0x9E3779B1u); x ^= x >> 16; x *= 0x85EBCA6Bu; x ^= x >> 13; sig ^= x; }
            }
            return (int)sig;
        }

        private static void SendFieldsIfNeeded(string scene, bool active, float now, bool soon)
        {
            int sig = FieldSig(out int total, out int live);
            if (total == 0) return; // no aurora fields in this scene
            bool changed = sig != _sentFieldSig || active != _sentFieldActive;
            // after an aurora every game resets its own fields: one last word so the others stop following, then quiet
            if (!active && !_sentFieldActive) return;
            if (!changed && !soon && now - _lastFieldSend < 30f) return;
            var w = Net.Begin(Msg.AuroraFields);
            w.Put(Net.LocalId); w.Put(scene); w.Put(active ? FlagAurora : (byte)0);
            var items = new List<(string, byte)>(_fields.Count);
            if (active)
                foreach (var fr in _fields) { try { items.Add((fr.Key, StateOf(fr.F))); } catch { } }
            w.Put((ushort)items.Count);
            foreach (var (k, st) in items) { w.Put(k); w.Put(st); }
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            FieldsSent++;
            _sentFieldSig = sig; _sentFieldActive = active; _lastFieldSend = now;
            if (FieldsSent == 1 || changed) CoopMod.Log($"Aurora fields: told the friends in {scene} how they stand ({live} of {total} live, aurora {(active ? "on" : "off")})");
        }

        private static void OnFields(byte from, NetDataReader r)
        {
            byte id = r.GetByte(); string scene = r.GetString(); byte flags = r.GetByte(); int n = r.GetUShort();
            var items = new List<(string Key, byte St)>(Math.Min(n, 4000));
            for (int i = 0; i < n; i++) items.Add((r.GetString(), r.GetByte()));
            if (Net.Mode == NetMode.Host)
            {
                id = from; // a client speaks for itself only
                var w = Net.Begin(Msg.AuroraFields);
                w.Put(id); w.Put(scene); w.Put(flags); w.Put((ushort)items.Count);
                foreach (var (k, st) in items) { w.Put(k); w.Put(st); }
                Net.Send(w, DeliveryMethod.ReliableOrdered, id);
            }
            if (id == Net.LocalId || Network.RelayOnly) return;
            float now = Time.realtimeSinceStartup;
            if ((flags & FlagSwitches) != 0)
            {
                // a switch flipped by a player (or a snapshot for a newcomer): the last flip wins, whoever made it
                SwitchesGot++;
                if (scene != CoopMod.CurrentScene() || !AuroraOn) return;
                _pendingSwitches.Add((scene, id, (flags & FlagSnapshot) != 0, items));
                if (_pendingSwitches.Count > 50) _pendingSwitches.RemoveAt(0);
                _nextFields = 0f;
                return;
            }
            // only a lower id speaks for our scene (no two games can then follow each other); the lowest one wins
            if (id > Net.LocalId || scene != CoopMod.CurrentScene()) return;
            if (_wantScene == scene && id > _wantFrom && now - _wantAt < 10f) return;
            _want.Clear();
            foreach (var (k, st) in items) _want[k] = st;
            _wantScene = scene; _wantFrom = id; _wantAurora = (flags & FlagAurora) != 0; _wantAt = now;
            FieldsGot++;
        }

        private static void ApplyWantedFields(string scene, bool active)
        {
            // both auroras must be on: before ours starts our game resets its fields anyway (and then rolls: the next
            // look, a second later, puts them right); after theirs ends ours resets on its own
            if (!active) { if (_fixes.Count > 0) _fixes.Clear(); return; }
            if (!_wantAurora || _wantScene != scene || _want.Count == 0 || Time.realtimeSinceStartup - _wantAt > 90f) return;
            int fixedNow = 0;
            foreach (var fr in _fields)
            {
                if (!_want.TryGetValue(fr.Key, out var st)) continue;
                try
                {
                    bool live = (st & FieldLive) != 0;
                    if (fr.F.m_IsActive != live)
                    {
                        _fixes.TryGetValue(fr.Key, out int n);
                        if (n >= 3) continue;
                        _fixes[fr.Key] = ++n;
                        if (n == 3) CoopMod.Log($"Aurora fields: this game keeps changing {fr.Key} back; left as it is for this aurora");
                        fr.F.SetFieldActive(live);
                        fixedNow++; FieldsFixed++;
                        if (fr.F.m_IsActive != live)
                        {
                            _fixes[fr.Key] = 3;
                            if (FieldsFailed++ == 0) CoopMod.Log($"Aurora fields: {fr.Key} did not take player {_wantFrom}'s state ({(live ? "live" : "dead")})");
                        }
                    }
                    // a field the speaker's game has rolled gets no roll of its own here; never back to "may roll" during an
                    // aurora, which would only make it roll again
                    if ((st & FieldMayRoll) == 0 && fr.F.m_CanRollChance) fr.F.m_CanRollChance = false;
                }
                catch (Exception e) { Oops("setting an aurora field", e); }
            }
            if (fixedNow > 0)
            {
                _fixesUnlogged += fixedNow;
                float now = Time.realtimeSinceStartup;
                if (now - _lastFixLog > 20f) { _lastFixLog = now; CoopMod.Log($"Aurora fields: {_fixesUnlogged} field(s) in {scene} set as on player {_wantFrom}'s game"); _fixesUnlogged = 0; }
            }
        }

        // =====================================================================================
        // aurora-powered switches (AuroraActivatedToggle): a flip is seen by everyone in the scene
        // =====================================================================================
        private const byte FlagAurora = 1, FlagSwitches = 2, FlagSnapshot = 4;
        private static readonly List<(string Scene, byte From, bool Snapshot, List<(string Key, byte St)> Items)> _pendingSwitches = new();
        private static readonly Dictionary<string, float> _myFlips = new(); // switch -> when this player flipped it
        // switch -> the state this game last sent or set: a call that changed nothing is not a flip (never sent twice)
        private static readonly Dictionary<string, byte> _switchKnown = new();

        /// <summary>The player (or the game) flipped a switch here: everyone in this scene flips it too.</summary>
        internal static void OnLocalSwitch(AuroraActivatedToggle t)
        {
            try
            {
                if (t == null || !AuroraOn || !Net.IsConnected || !_mod.Items.SharedWorld) return;
                string scene = CoopMod.CurrentScene();
                string key = KeyOf(t);
                if (string.IsNullOrEmpty(scene) || key == null) return;
                bool on = t.m_ToggleState == AuroraActivatedToggleState.On;
                byte st = on ? (byte)1 : (byte)0;
                if (_switchKnown.TryGetValue(key, out var known) && known == st) return;
                _switchKnown[key] = st;
                _myFlips[key] = Time.realtimeSinceStartup;
                SendSwitches(scene, new List<(string, byte)> { (key, st) }, false);
                CoopMod.Log($"Aurora switch: {key} turned {(on ? "on" : "off")} here; the friends in {scene} see it");
            }
            catch (Exception e) { Oops("sending a switch", e); }
        }

        private static void SendSwitches(string scene, List<(string, byte)> items, bool snapshot)
        {
            var w = Net.Begin(Msg.AuroraFields);
            w.Put(Net.LocalId); w.Put(scene); w.Put((byte)(FlagSwitches | (snapshot ? FlagSnapshot : 0))); w.Put((ushort)items.Count);
            foreach (var (k, st) in items) { w.Put(k); w.Put(st); }
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            SwitchesSent++;
        }

        private static Il2CppSystem.Collections.Generic.List<AuroraActivatedToggle> SwitchList()
        {
            Il2CppSystem.Collections.Generic.List<AuroraActivatedToggle> list = null;
            try { list = AuroraManager.m_AuroraActivatedToggleList; } catch { }
            if (list == null) { try { list = AuroraManager.GetAuroraActivatedToggleList(); } catch { } }
            return list;
        }

        /// <summary>The switches of the loaded scene with their keys (the game's list keeps the destroyed ones of scenes left).</summary>
        private static List<(AuroraActivatedToggle T, string Key)> LiveSwitches()
        {
            var live = new List<(AuroraActivatedToggle, string)>();
            var list = SwitchList();
            if (list == null) return live;
            int n = list.Count;
            for (int i = 0; i < n && i < 2000; i++)
            {
                try
                {
                    var t = list[i];
                    if (t == null) continue;
                    string key = KeyOf(t);
                    if (key != null) live.Add((t, key));
                }
                catch { }
            }
            return live;
        }

        private static List<(string, byte)> AllSwitches()
        {
            var items = new List<(string, byte)>();
            foreach (var (t, key) in LiveSwitches())
            {
                try { items.Add((key, t.m_ToggleState == AuroraActivatedToggleState.On ? (byte)1 : (byte)0)); } catch { }
            }
            return items;
        }

        private static AuroraActivatedToggle FindSwitch(string key)
        {
            foreach (var (t, k) in LiveSwitches()) if (k == key) return t;
            return null;
        }

        private static void ApplyPendingSwitches(string scene)
        {
            var batch = _pendingSwitches.ToArray();
            _pendingSwitches.Clear();
            float now = Time.realtimeSinceStartup;
            int set = 0; byte from = 255;
            foreach (var (sc, src, snapshot, items) in batch)
            {
                if (sc != scene) continue; // we have left that scene since
                foreach (var (k, st) in items)
                {
                    // a newcomer's snapshot never undoes a flip this player has just made (theirs may be on its way)
                    if (snapshot && _myFlips.TryGetValue(k, out var at) && now - at < 5f) continue;
                    var t = FindSwitch(k);
                    if (t == null) { SwitchesMissing++; continue; }
                    var want = st == 1 ? AuroraActivatedToggleState.On : AuroraActivatedToggleState.Off;
                    _switchKnown[k] = st; // a flip back by this player is then news again
                    try
                    {
                        if (t.m_ToggleState == want) continue; // already: a second copy of the same flip changes nothing
                        ApplyingSwitch = true;
                        try { t.SetState(want); } finally { ApplyingSwitch = false; }
                        set++; SwitchesSet++; from = src;
                        if (t.m_ToggleState != want && _said.Add("switch " + k)) CoopMod.Log($"Aurora switch: {k} did not take player {src}'s state");
                    }
                    catch (Exception e) { Oops("setting a switch", e); }
                }
            }
            if (set > 0) CoopMod.Log($"Aurora switch: {set} switch(es) in {scene} set as on player {from}'s game");
        }

        /// <summary>For the consistency audit (WP16): the aurora and this scene's fields and switches as this game sees them.</summary>
        internal static string AuditLine()
        {
            var s = ReadLocal(false);
            int sig = 0, total = 0, live = 0;
            try { sig = FieldSig(out total, out live); } catch { }
            int on = 0, all = 0;
            try { foreach (var (_, st) in AllSwitches()) { all++; if (st == 1) on++; } } catch { }
            return $"aurora={(s.Active ? 1 : 0)} weather={StageName(s.Stage)} fields={live}/{total} sig={sig:x8} switches_on={on}/{all}";
        }

        private static string FieldsLine()
        {
            int sig = 0, total = 0, live = 0;
            try { sig = FieldSig(out total, out live); } catch { }
            int wantLive = 0; foreach (var v in _want.Values) if ((v & FieldLive) != 0) wantLive++;
            return $"live={live}/{total} sig={sig:x8} authority={FieldAuthority} sent={FieldsSent} got={FieldsGot} fixed={FieldsFixed} failed={FieldsFailed}"
                + (_wantScene != null ? $" heard=player {_wantFrom} {wantLive}/{_want.Count} aurora={(_wantAurora ? "on" : "off")} {Time.realtimeSinceStartup - _wantAt:0}s ago" : "")
                + $" switches sent={SwitchesSent} got={SwitchesGot} set={SwitchesSet} missing={SwitchesMissing}";
        }

        // =====================================================================================
        // global blobs: world-level managers copied from the host
        // =====================================================================================
        private sealed class Blob
        {
            public string Key, What;
            public Func<string> Get; public Action<string> Set; public Func<string> Busy; // Busy: why not now, or null
            public bool SettingOn; public bool? Override;
            public bool On => Override ?? SettingOn;
            public bool Broken; public int ReadFails;
            // host
            public int SentHash; public float NextFullSend, NextChangeSend; public int Sent, Size;
            // client
            public string HostText; public int HostHash; public bool Pending; public int AppliedHash, LocalAfter; public float LastApply = -100f;
            public int Got, Applied, Failed, Same; public string Last = "-";
        }
        private static readonly List<Blob> _blobs = new();

        private static void AddBlobs()
        {
            if (_blobs.Count > 0) return;
            // the sea washes things up after a blizzard: the blizzard count decides it, and a drifted count makes a client's
            // region copy wash up again (or never)
            Add("beachcombing", "what the sea washes up after a blizzard", () => BeachcombingManager.Serialize(), t => BeachcombingManager.Deserialize(t), null);
            // which text each computer or TV screen shows in an aurora (picked at random per game)
            Add("aurorascreens", "what the screens show in an aurora", () => AuroraScreenManager.Serialize(), t => AuroraScreenManager.Deserialize(t), PlayerNotFree);
            // repaired / switched-on transmitters: only the host's game may change them (see the guard), clients see the result
            Add("transmitters", "repaired radio transmitters", () => TransmitterManager.SerializeAll(), t => TransmitterManager.DeserializeAll(t), PlayerNotFree);
            // known but off: toxic fog builds up per region by the time THIS player spends there (a challenge thing; a client
            // would lose its own region's count to the host's stale one); the packs' "global" part is only the "a pack is near
            // me" flag of the local player, not world state. Listed so they can be tried by name if that ever changes.
            Add("toxicfog", "toxic fog build-up per region (challenges only)", () => GameManager.GetToxicFogManager()?.Serialize(), t => { var m = GameManager.GetToxicFogManager(); if (m != null) m.Deserialize(t); }, null);
            Add("packs", "the 'a wolf pack is near' flag (about the local player)", () => GameManager.GetPackManager()?.SerializeGlobal(), t => { var m = GameManager.GetPackManager(); if (m != null) m.DeserializeGlobal(t); }, null);
        }

        private static void Add(string key, string what, Func<string> get, Action<string> set, Func<string> busy)
            => _blobs.Add(new Blob { Key = key, What = what, Get = get, Set = set, Busy = busy });

        private static Blob Find(string key)
        {
            foreach (var b in _blobs) if (string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase)) return b;
            return null;
        }

        private static string _keysRead;
        private static void ReadKeySetting()
        {
            string v = null;
            try { v = _keysSetting?.Value; } catch { }
            v ??= DefaultKeys;
            if (v == _keysRead) return;
            _keysRead = v;
            var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in v.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string k = part.Trim();
                if (Find(k) == null) { UnknownKeys++; CoopMod.Log($"Global sync: unknown key \"{k}\" in KuresalDurumlar (known: {Known()})"); continue; }
                on.Add(k);
            }
            foreach (var b in _blobs) b.SettingOn = on.Contains(b.Key);
            CoopMod.Log($"Global sync: world states that follow the host: {Enabled()}");
        }

        private static string Known() { var s = new List<string>(); foreach (var b in _blobs) s.Add(b.Key); return string.Join(", ", s); }
        private static string Enabled() { var s = new List<string>(); foreach (var b in _blobs) if (b.On && !b.Broken) s.Add(b.Key); return s.Count > 0 ? string.Join(", ", s) : "none"; }

        /// <summary>A manager's save text, or null (counted; a key that cannot be read three times running stops for the session).</summary>
        private static string SafeGet(Blob b)
        {
            try { var t = b.Get(); b.ReadFails = 0; return t; }
            catch (Exception e)
            {
                if (++b.ReadFails >= 3 && !b.Broken) { b.Broken = true; Oops($"reading {b.Key} (stopped for this session)", e); }
                return null;
            }
        }

        private static void BlobsHostTick(float now)
        {
            foreach (var b in _blobs)
            {
                if (!b.On || b.Broken) continue;
                string text = SafeGet(b);
                if (text == null) continue;
                int h = Hash(text);
                // a change goes out at once, but not more than every 15 s (a text with a clock in it would go out all the
                // time, and every client would load it as often); the same text again once a minute, for anyone who missed it
                if (h != b.SentHash ? now < b.NextChangeSend : now < b.NextFullSend) continue;
                if (SendBlob(b, text, h, 255)) { b.SentHash = h; b.NextFullSend = now + 60f; b.NextChangeSend = now + 15f; }
            }
        }

        private static bool SendBlob(Blob b, string text, int hash, byte to)
        {
            var w = Net.Begin(Msg.GlobalBlob);
            w.Put(b.Key); w.Put(hash);
            if (!PutText(w, text))
            {
                if (_said.Add("big " + b.Key)) CoopMod.Log($"Global sync: {b.Key} is too big to send ({text.Length} chars); it is not shared");
                return false;
            }
            if (to == 255) Net.Send(w, DeliveryMethod.ReliableOrdered); else Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
            b.Sent++; b.Size = text.Length;
            return true;
        }

        private static void OnBlob(NetDataReader r)
        {
            string key = r.GetString(); int hash = r.GetInt(); string text = GetText(r);
            var b = Find(key);
            if (b == null) { UnknownKeys++; if (_said.Add("unknown blob " + key)) CoopMod.Log($"Global sync: the host sent an unknown world state \"{key}\" (an other version?); ignored"); return; }
            if (Hash(text) != hash && _said.Add("hash " + key)) CoopMod.Log($"Global sync: {key} arrived with a wrong check number; used anyway");
            // the once-a-minute repeat of a text already applied is not news (a later change made here is "drift", below)
            bool news = b.HostText == null || hash != b.HostHash || hash != b.AppliedHash;
            b.HostText = text; b.HostHash = hash; b.Got++;
            if (news) b.Pending = true;
        }

        private static void BlobsClientTick(float now)
        {
            string why = NotNow();
            foreach (var b in _blobs)
            {
                if (!b.On || b.Broken || b.HostText == null) continue;
                if (why != null) { b.Last = "waiting: " + why; continue; }
                string busy = null;
                try { busy = b.Busy?.Invoke(); } catch { }
                if (busy != null) { b.Last = "waiting: " + busy; continue; }
                string here = SafeGet(b);
                if (here == null) continue;
                int hh = Hash(here);
                if (hh == b.HostHash)
                {
                    if (b.Pending) { b.Pending = false; b.Same++; b.AppliedHash = b.HostHash; b.LocalAfter = hh; b.Last = "same as the host's"; }
                    continue;
                }
                bool news = b.Pending || b.AppliedHash != b.HostHash;
                // after we applied the host's text the game may write it back in its own way; only a later change made
                // by this game (it counted a blizzard of its own, say) is put right, and not more than twice a minute
                bool drifted = !news && hh != b.LocalAfter;
                if (!news && !drifted) continue;
                if (now - b.LastApply < (news ? 10f : 30f)) continue;
                b.LastApply = now;
                try
                {
                    b.Set(b.HostText);
                    b.Applied++; b.Pending = false; b.AppliedHash = b.HostHash;
                    string after = SafeGet(b);
                    b.LocalAfter = after != null ? Hash(after) : 0;
                    b.Last = $"applied {b.HostHash:x8}" + (b.LocalAfter == b.HostHash ? "" : " (the game writes it back differently)") + (drifted ? " again: this game had changed it" : "");
                    if (b.Applied == 1) CoopMod.Log($"Global sync: {b.Key} ({b.What}) follows the host now");
                }
                catch (Exception e)
                {
                    b.Failed++; b.Broken = true; b.Last = "failed: " + e.Message;
                    CoopMod.Log($"Global sync: applying the host's {b.Key} failed ({e.Message}); this key is off until the next session");
                }
            }
        }

        /// <summary>Text on the wire: plain UTF-8 when short, LZF-packed when long (the length field is 16-bit).</summary>
        private static bool PutText(NetDataWriter w, string text)
        {
            var raw = Encoding.UTF8.GetBytes(text ?? "");
            if (raw.Length <= 30000) { w.Put((byte)0); w.PutBytesWithLength(raw); return true; }
            var packed = Lzf.Compress(raw);
            if (packed.Length > 60000) return false;
            w.Put((byte)1); w.PutBytesWithLength(packed);
            return true;
        }

        private static string GetText(NetDataReader r)
        {
            byte enc = r.GetByte();
            var data = r.GetBytesWithLength();
            if (enc == 1) data = Lzf.Decompress(data);
            return Encoding.UTF8.GetString(data);
        }

        // =====================================================================================
        // newcomers, asks, messages
        // =====================================================================================
        private static readonly HashSet<byte> _told = new();
        private static bool _tellSoon;

        private static void OnPlayerInWorld(byte id, string scene)
        {
            try
            {
                if (Net.Mode == NetMode.Host && !_told.Contains(id)) _tellSoon = true;
                if (!string.IsNullOrEmpty(scene) && scene == CoopMod.CurrentScene()) { _fieldsSendSoon = true; _nextFields = 0f; } // a friend in our scene: tell them how its fields stand
            }
            catch { }
        }

        /// <summary>Host: a friend who is in the world now (first player state with a scene) gets the whole picture once.</summary>
        private static void TellNewcomers()
        {
            foreach (var p in _mod.Players.Snapshot())
            {
                if (!p.HasState || string.IsNullOrEmpty(p.Scene) || p.Age > 10f || _told.Contains(p.Id)) continue;
                if (!Net.Remotes.TryGetValue(p.Id, out var info) || !info.Welcomed) continue;
                _told.Add(p.Id);
                TellOne(p.Id, "*");
                CoopMod.Log($"Global sync: told {info.Name} the aurora and the world states ({Enabled()})");
            }
        }

        private static int TellOne(byte to, string key)
        {
            int n = 0;
            bool all = key == "*";
            if ((all || key == "aurora") && AuroraOn) { var s = ReadLocal(true); if (s.Known) { SendAurora(s, to); n++; } }
            foreach (var b in _blobs)
            {
                if (!b.On || b.Broken || !(all || string.Equals(key, b.Key, StringComparison.OrdinalIgnoreCase))) continue;
                var t = SafeGet(b);
                if (t != null && SendBlob(b, t, Hash(t), to)) n++;
            }
            return n;
        }

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.Aurora && msg != Msg.GlobalBlob && msg != Msg.GlobalAsk && msg != Msg.AuroraFields) return;
            try
            {
                switch (msg)
                {
                    case Msg.Aurora: if (Net.Mode == NetMode.Client) OnAurora(r); break;
                    case Msg.GlobalBlob: if (Net.Mode == NetMode.Client) OnBlob(r); break;
                    case Msg.GlobalAsk:
                        if (Net.Mode == NetMode.Host && !Network.RelayOnly)
                        {
                            string key = r.GetString();
                            int n = WorldSync.InGame() && !WorldSync.Loading() ? TellOne(from, key) : 0;
                            CoopMod.Log($"Global sync: player {from} asked for \"{key}\": {n} sent");
                        }
                        break;
                    case Msg.AuroraFields: OnFields(from, r); break;
                }
            }
            catch (Exception e) { Oops("message " + msg, e); } // never let it reach the handlers after ours
        }

        // =====================================================================================
        // host-only for 0.15: the trader and the transmitters
        // =====================================================================================
        internal enum Guard { Trade = 0, Transmitter = 1, Repair = 2 }
        private static readonly float[] _saidGuardAt = { -100f, -100f, -100f };

        internal static void Refuse(Guard g, string what)
        {
            try
            {
                if (g == Guard.Trade) TradeRefused++; else TransmitterRefused++;
                LastRefused = what;
                float now = Time.realtimeSinceStartup;
                if (now - _saidGuardAt[(int)g] < 3f) return; // a held button asks every frame
                _saidGuardAt[(int)g] = now;
                CoopMod.Hud(g switch
                {
                    Guard.Trade => L.T("Şimdilik yalnız sunucunun oyunu takas yapabilir", "Only the host's game can trade for now"),
                    Guard.Transmitter => L.T("Şimdilik vericileri yalnız sunucunun oyunu onarıp çalıştırabilir", "Only the host's game can repair or switch on transmitters for now"),
                    _ => L.T("Şimdilik bunu yalnız sunucunun oyunu onarabilir", "Only the host's game can repair this for now"),
                });
            }
            catch { }
        }

        internal static void RefuseRepair(RepairableInteractiveItem ri)
        {
            bool transmitter = true;
            try { transmitter = ri.GetComponentInParent<Transmitter>() != null; } catch { }
            Refuse(transmitter ? Guard.Transmitter : Guard.Repair, transmitter ? "transmitter repair" : "repair");
        }

        private static void ApplyPatches(HarmonyLib.Harmony h)
        {
            var t = typeof(GlobalPatches);
            void Hook(string what, Func<System.Reflection.MethodBase> find, string prefix, string postfix = null)
            {
                bool ok = false;
                try
                {
                    var m = find();
                    if (m == null) throw new MissingMethodException("this game version has no such method");
                    HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(t, prefix) : null, postfix: postfix != null ? new HarmonyMethod(t, postfix) : null);
                    ok = true;
                }
                catch (Exception e) { CoopMod.Log($"Global sync: could not hook {what} ({e.Message})"); }
                _hooks.Add((what, ok));
            }
            // a client's aurora manager does not force an aurora of its own: the host's comes with the host's weather
            Hook("AuroraManager.MaybeForceAuroraAfterDays", () => AccessTools.Method(typeof(AuroraManager), nameof(AuroraManager.MaybeForceAuroraAfterDays), Type.EmptyTypes), nameof(GlobalPatches.SkipOnClient));
            Hook("AuroraManager.UpdateForceAurora", () => AccessTools.Method(typeof(AuroraManager), nameof(AuroraManager.UpdateForceAurora), Type.EmptyTypes), nameof(GlobalPatches.SkipOnClient));
            // an aurora-powered switch flipped here is flipped for everyone in the scene
            Hook("AuroraActivatedToggle.PerformInteraction", () => AccessTools.Method(typeof(AuroraActivatedToggle), nameof(AuroraActivatedToggle.PerformInteraction), Type.EmptyTypes), null, nameof(GlobalPatches.SwitchFlippedPostfix));
            // the trader: the radio (pressing it starts the hold) and the exchange box
            Hook("TraderRadio.PerformInteraction", () => AccessTools.Method(typeof(TraderRadio), nameof(TraderRadio.PerformInteraction), Type.EmptyTypes), nameof(GlobalPatches.TradePrefix));
            Hook("TraderRadio.CanContactTrader", () => AccessTools.Method(typeof(TraderRadio), nameof(TraderRadio.CanContactTrader), Type.EmptyTypes), null, nameof(GlobalPatches.CanContactPostfix));
            Hook("ExchangeBox.PerformInteraction", () => AccessTools.Method(typeof(ExchangeBox), nameof(ExchangeBox.PerformInteraction), Type.EmptyTypes), nameof(GlobalPatches.TradePrefix));
            Hook("ExchangeBox.PerformHold", () => AccessTools.Method(typeof(ExchangeBox), nameof(ExchangeBox.PerformHold), Type.EmptyTypes), nameof(GlobalPatches.TradePrefix));
            // transmitters: the switch handle (pressed, held) and the repairs of its parts (pressed, finished)
            Hook("OpenClose.PerformInteraction (transmitter switch)", () => AccessTools.Method(typeof(OpenClose), nameof(OpenClose.PerformInteraction), Type.EmptyTypes), nameof(GlobalPatches.SwitchPressPrefix));
            Hook("TransmitterSwitchInteraction.PerformHold", () => AccessTools.Method(typeof(TransmitterSwitchInteraction), nameof(TransmitterSwitchInteraction.PerformHold), Type.EmptyTypes), nameof(GlobalPatches.SwitchHoldPrefix));
            Hook("AnimatedTimedHoldInteraction.PerformInteraction (repairs)", () => AccessTools.Method(typeof(AnimatedTimedHoldInteraction), nameof(AnimatedTimedHoldInteraction.PerformInteraction), Type.EmptyTypes), nameof(GlobalPatches.RepairPressPrefix));
            Hook("RepairableInteractiveItem.PerformHold", () => AccessTools.Method(typeof(RepairableInteractiveItem), nameof(RepairableInteractiveItem.PerformHold), Type.EmptyTypes), nameof(GlobalPatches.RepairHoldPrefix));
            int okCount = 0; foreach (var x in _hooks) if (x.Ok) okCount++;
            CoopMod.Log($"Global sync: {okCount} of {_hooks.Count} hooks in place (aurora decisions follow the host; the trader and the transmitters stay with the host's game)");
        }

        // =====================================================================================
        // test commands and the state dump
        // =====================================================================================
        private static string StageName(int stage) => stage < 0 ? "?" : ((WeatherStage)stage).ToString();
        private static string Short(string s) => string.IsNullOrEmpty(s) ? "-" : s.Length <= 120 ? s : s.Substring(0, 117) + "...";

        private static string NightLine()
        {
            string t = "";
            try { var tod = GameManager.GetTimeOfDayComponent(); if (tod != null) { float hrs = tod.GetNormalizedTime() * 24f; t = $"time={(int)hrs:00}:{(int)((hrs % 1f) * 60f):00}"; } } catch { }
            try
            {
                var uni = GameManager.GetUniStorm();
                if (uni != null) t += uni.IsEarlyNightWindowForAuroraActivation() ? " window=early" : uni.IsLateNightWindowForAuroraActivation() ? " window=late" : " window=none";
            }
            catch { }
            return t;
        }

        private static string AuroraLine()
        {
            var s = ReadLocal(true);
            var sb = new StringBuilder();
            sb.Append($"role={Net.Mode} follow={(AuroraOn ? "on" : "off")} drives={(HostDrivesAurora ? 1 : 0)} | here: ");
            sb.Append(s.Known ? $"active={(s.Active ? 1 : 0)} fully={(s.Fully ? 1 : 0)} strength={s.Alpha:0.00} weather={StageName(s.Stage)} {NightLine()} saved={Short(s.Saved)}" : "no aurora manager");
            sb.Append(" | fields ").Append(FieldsLine());
            if (Net.Mode == NetMode.Client)
            {
                if (_host.Known)
                {
                    bool ok = Agrees(out string why);
                    sb.Append($" | host: active={(_host.Active ? 1 : 0)} fully={(_host.Fully ? 1 : 0)} strength={_host.Alpha:0.00} weather={StageName(_host.Stage)} saved={Short(_host.Saved)} age={Time.realtimeSinceStartup - _hostAt:0.0}s");
                    sb.Append($" | agree={(ok ? "yes" : "no (" + why + ")")} mismatch_episodes={MismatchEpisodes} saved_applied={SavedApplied} roll_skips={ForceSkips}");
                }
                else sb.Append(" | host: nothing heard yet");
            }
            else if (Net.Mode == NetMode.Host) sb.Append($" | sent={AuroraSent} told={_told.Count}");
            return sb.ToString();
        }

        private static TestHarness.Res AuroraCmd(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            if (sub == "" || sub == "state") return TestHarness.Ok(AuroraLine());
            if (sub == "fields")
            {
                if (a.Length > 1 && a[1].ToLowerInvariant() == "send") { _fieldsSendSoon = true; _nextFields = 0f; return TestHarness.Later(1.5f, () => TestHarness.Ok("asked to send; " + FieldsLine())); }
                return TestHarness.Ok(FieldsLine());
            }
            if (sub == "switches")
            {
                // the aurora-powered switches of this scene, numbered for "aurora flip"
                var sw = LiveSwitches();
                var sb = new StringBuilder($"{sw.Count} switch(es):");
                for (int i = 0; i < sw.Count; i++)
                {
                    string st = "?"; try { st = sw[i].T.m_ToggleState == AuroraActivatedToggleState.On ? "on" : "off"; } catch { }
                    sb.Append($" [{i}] {sw[i].Key}={st}");
                }
                return TestHarness.Ok(sb.ToString());
            }
            if (sub == "flip")
            {
                // aurora flip <n>: flip switch n as a player would (the game's own call; the friends then see it)
                string blocked = TestHarness.GuardBlocked();
                if (blocked != null) return TestHarness.Fail(blocked);
                var live = LiveSwitches();
                if (a.Length < 2 || !int.TryParse(a[1], out int n) || n < 0 || n >= live.Count) return TestHarness.Fail($"usage: aurora flip <0..{live.Count - 1}> (see aurora switches)");
                var (sw, key) = live[n];
                bool before = sw.m_ToggleState == AuroraActivatedToggleState.On;
                try { sw.PerformInteraction(); } catch (Exception e) { return TestHarness.Fail("PerformInteraction: " + e.Message); }
                bool after = sw.m_ToggleState == AuroraActivatedToggleState.On;
                return after != before ? TestHarness.Ok($"{key}: {(before ? "on" : "off")} -> {(after ? "on" : "off")}; sent={SwitchesSent}")
                                       : TestHarness.Fail($"{key} stayed {(after ? "on" : "off")} (the game did not flip it)");
            }
            if (sub == "force" || sub == "clear")
            {
                if (Net.Mode == NetMode.Client) return TestHarness.Fail("only the host's game decides the aurora (run it with target host)");
                if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                AuroraManager am = null;
                try { am = GameManager.GetAuroraManager(); } catch { }
                if (am == null) return TestHarness.Fail("no aurora manager");
                if (sub == "clear")
                {
                    if (!SetWeather(WeatherStage.Clear, out string how)) return TestHarness.Fail(how);
                    return TestHarness.Until(90f, () => !am.AuroraIsActive(), ok => ok ? TestHarness.Ok($"aurora over ({how}); {AuroraLine()}") : TestHarness.Fail($"still on after 90 s ({how}); {AuroraLine()}"), 0.5f);
                }
                bool now = false; float hours = 3f;
                for (int i = 1; i < a.Length; i++)
                {
                    if (a[i].ToLowerInvariant() == "now") now = true;
                    else if (float.TryParse(a[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hv)) hours = Mathf.Clamp(hv, 0.5f, 24f);
                }
                if (!now)
                {
                    // the game's own way (what a transmitter does): it starts at its next chance, within the night windows
                    try { am.ForceAuroraNextOpportunity(true, true, hours); } catch (Exception e) { return TestHarness.Fail("ForceAuroraNextOpportunity: " + e.Message); }
                    return TestHarness.Ok($"forced for its next opportunity ({hours:0.#} h); {AuroraLine()}");
                }
                if (!SetWeather(WeatherStage.ClearAurora, out string how2)) return TestHarness.Fail(how2);
                float t0 = Time.realtimeSinceStartup;
                return TestHarness.Until(60f, () => am.AuroraIsActive(),
                    ok => ok ? TestHarness.Ok($"aurora on after {Time.realtimeSinceStartup - t0:0.0} s ({how2}); {AuroraLine()}")
                             : TestHarness.Fail($"the weather is ClearAurora ({how2}) but no aurora shows after 60 s ({NightLine()}; it shows at night); {AuroraLine()}"), 0.5f);
            }
            if (sub == "wait")
            {
                // aurora wait on|off [seconds]: until this game's aurora is on (or off)
                bool wantOn = !(a.Length > 1 && a[1].ToLowerInvariant() == "off");
                float timeout = a.Length > 2 && float.TryParse(a[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tv) ? Mathf.Clamp(tv, 1f, 600f) : 90f;
                float t0 = Time.realtimeSinceStartup;
                return TestHarness.Until(timeout, () => { var am = GameManager.GetAuroraManager(); return am != null && am.AuroraIsActive() == wantOn; },
                    ok => ok ? TestHarness.Ok($"aurora {(wantOn ? "on" : "off")} here after {Time.realtimeSinceStartup - t0:0.0} s; {AuroraLine()}")
                             : TestHarness.Fail($"aurora not {(wantOn ? "on" : "off")} here after {timeout:0} s; {AuroraLine()}"), 0.5f);
            }
            if (sub == "agree")
            {
                // client: until this game's aurora agrees with the host's
                if (Net.Mode != NetMode.Client) return TestHarness.Ok("not a client: it is the host's aurora; " + AuroraLine());
                float timeout = a.Length > 1 && float.TryParse(a[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tv) ? Mathf.Clamp(tv, 1f, 600f) : 60f;
                float t0 = Time.realtimeSinceStartup;
                return TestHarness.Until(timeout, () => Agrees(out _),
                    ok => ok ? TestHarness.Ok($"agrees with the host after {Time.realtimeSinceStartup - t0:0.0} s; {AuroraLine()}")
                             : TestHarness.Fail($"does not agree after {timeout:0} s; {AuroraLine()}"), 0.5f);
            }
            return TestHarness.Fail("usage: aurora [state] | aurora force [now] [hours] | aurora clear | aurora wait on|off [s] | aurora agree [s] | aurora fields [send] | aurora switches | aurora flip <n>");
        }

        /// <summary>Host, test only: put the weather set of that kind in place now (WorldSync then sends it to the friends).</summary>
        private static bool SetWeather(WeatherStage stage, out string how)
        {
            how = "";
            var wt = GameManager.GetWeatherTransitionComponent();
            if (wt == null) { how = "no weather transition"; return false; }
            try { wt.ActivateWeatherSetImmediate(stage); how = "ActivateWeatherSetImmediate"; return true; }
            catch (Exception e) { how = "ActivateWeatherSetImmediate: " + e.Message; }
            try { wt.ActivateWeatherSet(stage); how += "; ActivateWeatherSet"; return true; }
            catch (Exception e) { how += "; ActivateWeatherSet: " + e.Message; }
            return false;
        }

        private static TestHarness.Res BlobCmd(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
            if (sub == "list") return TestHarness.Ok(BlobsLine());
            string key = a.Length > 1 ? a[1] : "";
            if (sub == "off" || sub == "on")
            {
                var b = Find(key);
                if (b == null) return TestHarness.Fail($"unknown key \"{key}\" (known: {Known()})");
                b.Override = sub == "on";
                if (sub == "on") { b.Broken = false; b.ReadFails = 0; b.Pending = b.HostText != null; }
                return TestHarness.Ok($"{b.Key} {sub} for this session; follows the host: {Enabled()}");
            }
            if (sub == "apply")
            {
                // client: load the host's last text of that key again now (as if it had just arrived)
                var b = Find(key);
                if (b == null) return TestHarness.Fail($"unknown key \"{key}\" (known: {Known()})");
                if (Net.Mode != NetMode.Client) return TestHarness.Fail("only a client applies the host's world states");
                if (b.HostText == null) return TestHarness.Fail($"nothing heard from the host for {b.Key} yet");
                int before = b.Applied + b.Same;
                b.Pending = true; b.AppliedHash = 0; b.LastApply = -100f; _nextBlobs = 0f;
                return TestHarness.Until(10f, () => b.Applied + b.Same > before || b.Broken,
                    ok => ok && !b.Broken ? TestHarness.Ok($"{b.Key}: {b.Last}") : TestHarness.Fail($"{b.Key}: {b.Last}"));
            }
            if (sub == "send")
            {
                if (key == "" || key == "all") key = "*";
                if (key != "*" && Find(key) == null) return TestHarness.Fail($"unknown key \"{key}\" (known: {Known()})");
                if (Net.Mode == NetMode.Host)
                {
                    if (Net.Remotes.Count == 0) return TestHarness.Fail("nobody to send to");
                    int n = 0;
                    foreach (var b in _blobs)
                    {
                        if (!b.On || b.Broken || !(key == "*" || string.Equals(key, b.Key, StringComparison.OrdinalIgnoreCase))) continue;
                        var t = SafeGet(b);
                        if (t != null && SendBlob(b, t, Hash(t), 255)) { b.SentHash = Hash(t); n++; }
                    }
                    return n > 0 ? TestHarness.Ok($"sent {n} world state(s) to {Net.Remotes.Count} friend(s); {BlobsLine()}") : TestHarness.Fail("nothing to send (the key is off or cannot be read); " + BlobsLine());
                }
                if (Net.Mode != NetMode.Client || !Net.IsConnected) return TestHarness.Fail("not connected");
                var w = Net.Begin(Msg.GlobalAsk); w.Put(key);
                Net.Send(w, DeliveryMethod.ReliableOrdered);
                var one = key == "*" ? null : Find(key);
                int before = one != null ? one.Got : TotalGot();
                return TestHarness.Until(10f, () => (one != null ? one.Got : TotalGot()) > before,
                    ok => ok ? TestHarness.Ok("the host sent it; " + BlobsLine()) : TestHarness.Fail("nothing came from the host within 10 s; " + BlobsLine()));
            }
            return TestHarness.Fail("usage: gblob list | gblob send <key|all> | gblob apply <key> | gblob off <key> | gblob on <key>");
        }

        private static int TotalGot() { int n = 0; foreach (var b in _blobs) n += b.Got; return n; }

        private static string BlobsLine()
        {
            var sb = new StringBuilder();
            foreach (var b in _blobs)
            {
                if (sb.Length > 0) sb.Append(" ; ");
                sb.Append(b.Key).Append(':').Append(b.On ? "on" : "off");
                if (b.Broken) sb.Append("(stopped)");
                string here = b.On && !b.Broken && WorldSync.InGame() ? SafeGet(b) : null;
                if (here != null) sb.Append($" here={Hash(here):x8}/{here.Length}");
                if (Net.Mode == NetMode.Host) sb.Append($" sent={b.Sent} last={b.SentHash:x8}");
                else sb.Append($" host={(b.HostText != null ? b.HostHash.ToString("x8") : "-")} got={b.Got} applied={b.Applied} same={b.Same} failed={b.Failed} {b.Last}");
            }
            return sb.ToString();
        }

        private static string StateLine()
        {
            var sb = new StringBuilder();
            try
            {
                var s = ReadLocal(false);
                sb.Append($"follow={(AuroraOn ? 1 : 0)} drives={(HostDrivesAurora ? 1 : 0)} here={(s.Active ? 1 : 0)}/{s.Alpha:0.00}/{StageName(s.Stage)}");
                if (Net.Mode == NetMode.Client)
                    sb.Append(_host.Known ? $" host={(_host.Active ? 1 : 0)}/{_host.Alpha:0.00}/{StageName(_host.Stage)} age={Time.realtimeSinceStartup - _hostAt:0}s agree={(Agrees(out _) ? 1 : 0)}" : " host=-")
                      .Append($" got={AuroraGot} saved_applied={SavedApplied} saved_differs={SavedStillDiffers} mismatch_episodes={MismatchEpisodes} roll_skips={ForceSkips}");
                else sb.Append($" sent={AuroraSent} told={_told.Count}");
                sb.Append(" | fields ").Append(FieldsLine());
                sb.Append(" | blobs ");
                foreach (var b in _blobs) sb.Append($"{b.Key}={(b.On ? (b.Broken ? "stopped" : "on") : "off")}/{b.Sent}/{b.Got}/{b.Applied}/{b.Failed} ");
                int okHooks = 0; foreach (var x in _hooks) if (x.Ok) okHooks++;
                sb.Append($"| guard={(ClientGuard ? 1 : 0)} trade={TradeRefused} transmitter={TransmitterRefused} last={LastRefused} | hooks={okHooks}/{_hooks.Count} unknown_keys={UnknownKeys} errors={Errors} last_error={LastError}");
            }
            catch (Exception e) { sb.Append(" error " + e.Message); }
            return sb.ToString();
        }

        /// <summary>FNV-1a over the characters: the same number on every game (string.GetHashCode differs per process).</summary>
        internal static int Hash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                if (s != null) foreach (char c in s) { h ^= c; h *= 16777619; }
                return (int)h;
            }
        }
    }

    /// <summary>
    /// Applied by hand (GlobalSync.ApplyPatches), each on its own. Every body starts with a static switch that is false
    /// outside a client's shared world, so single player and the host run the game's code untouched. A prefix that
    /// returns false skips the game's method: here only on a client, only where the host's game must be the one that
    /// acts (it would otherwise change global state the host never hears about, or force an aurora of its own).
    /// </summary>
    internal static class GlobalPatches
    {
        public static bool SkipOnClient()
        {
            if (!GlobalSync.HostDrivesAurora) return true;
            GlobalSync.ForceSkips++;
            return false;
        }

        public static void SwitchFlippedPostfix(AuroraActivatedToggle __instance)
        {
            if (!GlobalSync.Active || GlobalSync.ApplyingSwitch) return;
            GlobalSync.OnLocalSwitch(__instance);
        }

        public static bool TradePrefix(ref bool __result)
        {
            if (!GlobalSync.ClientGuard) return true;
            GlobalSync.Refuse(GlobalSync.Guard.Trade, "trader");
            __result = false;
            return false;
        }

        // the radio then shows the trader as out of reach on a client's game (the game's own way of saying no)
        public static void CanContactPostfix(ref bool __result)
        {
            if (GlobalSync.ClientGuard) __result = false;
        }

        public static bool SwitchPressPrefix(OpenClose __instance, ref bool __result)
        {
            if (!GlobalSync.ClientGuard) return true;
            try { if (__instance == null || __instance.TryCast<TransmitterSwitchInteraction>() == null) return true; } catch { return true; }
            GlobalSync.Refuse(GlobalSync.Guard.Transmitter, "transmitter switch");
            __result = false;
            return false;
        }

        public static bool SwitchHoldPrefix(ref bool __result)
        {
            if (!GlobalSync.ClientGuard) return true;
            GlobalSync.Refuse(GlobalSync.Guard.Transmitter, "transmitter switch");
            __result = false;
            return false;
        }

        public static bool RepairPressPrefix(AnimatedTimedHoldInteraction __instance, ref bool __result)
        {
            if (!GlobalSync.ClientGuard) return true;
            RepairableInteractiveItem ri = null;
            try { ri = __instance?.TryCast<RepairableInteractiveItem>(); } catch { }
            if (ri == null) return true;
            GlobalSync.RefuseRepair(ri);
            __result = false;
            return false;
        }

        public static bool RepairHoldPrefix(RepairableInteractiveItem __instance, ref bool __result)
        {
            if (!GlobalSync.ClientGuard) return true;
            try { GlobalSync.RefuseRepair(__instance); } catch { }
            __result = false;
            return false;
        }
    }
}
