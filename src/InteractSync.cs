using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppTLD.PDID;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Doors and world interactables (0.15, wp12): what a friend opens, switches, cracks or sleeps in is the same in
    /// your game, live, while you share a scene. The region's saved state (doors, switch boxes, the lift, safes ...)
    /// already travels with region hand-over; this module only adds the LIVE part and the rules for things two players
    /// must not use at once.
    ///
    ///  - interior doors, lockers, hatches, car doors and trunks (OpenClose): opened or closed by the game's own
    ///    Open/Close on your copy, so its animation and sound play there;
    ///  - containers: a friend searching or looking into one shows it open (lid/doors and its sounds); the FIRST search
    ///    of an unsearched container is claimed from the host, so two players can never both roll its loot;
    ///  - safes (cracked everywhere), keypads (unlocked everywhere: see KeypadUnlock), switch boxes, "active switches"
    ///    (scripted object states), steam pipe valves;
    ///  - the mine lift: one rider at a time (host claim), its state follows the rider's game each time it docks;
    ///  - beds: "in use" while a friend sleeps in one (the rest screen refuses it); two bedrolls side by side are fine;
    ///  - sitting in a car: the local player's activity says so (the friend's figure should not stand in the roof).
    ///
    /// Who decides: last change wins in the HOST's order. A change goes to the host, the host applies it and sends it
    /// to everybody, the sender included, so all games end in the same state even when two players touched the same
    /// door at once. Claims (first search, lift) are decided by the host from ids alone (it may not have the scene).
    /// Nothing runs outside a shared world; every game call is guarded; a kind can be switched off in the settings
    /// (EtkilesimKapali) or by the test command "ix off kind".
    /// </summary>
    internal static partial class InteractSync
    {
        // ---- kinds: protocol numbers (never change one, only add) ----
        internal const byte KDoor = 1, KContainer = 2, KSafe = 3, KKeypad = 4, KSwitch = 5, KActiveSwitch = 6, KValve = 7, KLift = 8, KBed = 9, KCar = 10;
        private const int KindCount = 11;
        private static readonly string[] KindNames = { "-", "door", "container", "safe", "keypad", "switch", "aswitch", "valve", "lift", "bed", "car" };
        internal static string KindName(byte k) => k < KindNames.Length ? KindNames[k] : "kind" + k;
        /// <summary>Kinds whose state is "last change wins": the host echoes them to the sender too (see the class comment).</summary>
        private static bool EchoKind(byte k) => k == KDoor || k == KSwitch || k == KActiveSwitch || k == KValve;
        private const byte Nobody = 255;

        /// <summary>True while this module changes the world because of a friend: our own hooks then stay quiet.</summary>
        internal static bool Applying;

        private static CoopMod _mod;
        private static Network Net => _mod.Net;
        private static bool _on;            // a shared world is being played in this game right now (the hooks' cheap check)
        private static bool _ready;          // ... and the current scene has finished loading (local changes may be sent)
        private static string _scene;
        private static float _sceneSince, _nextReadyCheck;
        private static bool _settled;

        // ---- counters for the state dump ----
        private static readonly int[] Sent = new int[KindCount], Applied = new int[KindCount], NotFound = new int[KindCount], Already = new int[KindCount], Failed = new int[KindCount];
        internal static int Denied, LateDenied, Errors, Kept, Expired;
        internal static string Last = "-", LastError = "-";
        private static readonly HashSet<string> _said = new();
        private static readonly int[] _logged = new int[KindCount];

        // ---- settings: kinds switched off (comma list of names, "all" = everything) ----
        private static MelonPreferences_Entry<string> _offSetting;
        private static readonly HashSet<byte> _off = new();
        internal static bool Off(byte kind) => _off.Contains(kind);

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            try
            {
                var cat = MelonPreferences.CreateCategory("TLDCoop", "TLD Ortak Dunya");
                _offSetting = cat.GetEntry<string>("EtkilesimKapali") ?? cat.CreateEntry("EtkilesimKapali", "",
                    "World interactions that are NOT shared, comma separated (door, container, safe, keypad, switch, aswitch, valve, lift, bed, car, or all); empty = all shared / Paylasilmayan dunya etkilesimleri, virgulle (door, container, safe, keypad, switch, aswitch, valve, lift, bed, car ya da all); bos = hepsi paylasilir");
                ParseOff(_offSetting.Value);
            }
            catch (Exception e) { CoopMod.Log("Interact: settings entry: " + e.Message); }

            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += id => { try { RemoteLeft(id); } catch (Exception e) { Oops("player left", e); } };
            mod.Net.OnRemoteJoined += (id, name) => { try { if (Net.Mode == NetMode.Host) SendClaimsTo(id); } catch (Exception e) { Oops("player joined", e); } };
            mod.Net.OnStopped += () => { try { Stopped(); } catch (Exception e) { Oops("session end", e); } };
            CoopEvents.PlayerInWorld += (id, scene) => { try { FriendArrived(id, scene); } catch (Exception e) { Oops("friend arrived", e); } };
            ApplyPatches(mod.HarmonyInstance);
            CoopMod.AddTick("Interact", Tick);
            RegisterCommands();
            int ok = 0; foreach (var h in _hooks) if (h.Ok) ok++;
            CoopMod.Log($"Interact: {ok} of {_hooks.Count} hooks in place (doors, containers, safes, keypads, switches, valves, lift, beds, cars)" + (_off.Count > 0 ? "; not shared: " + OffList() : ""));
        }

        /// <summary>(integration) the settings menu changed EtkilesimKapali: read it again.</summary>
        internal static void ReloadOffSetting() { try { _off.Clear(); ParseOff(_offSetting?.Value ?? ""); } catch { } }

        private static void ParseOff(string text)
        {
            _off.Clear();
            foreach (var raw in (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = raw.Trim().ToLowerInvariant();
                if (w == "all" || w == "hepsi") { for (byte k = 1; k < KindCount; k++) _off.Add(k); continue; }
                for (byte k = 1; k < KindCount; k++) if (KindNames[k] == w) _off.Add(k);
            }
        }

        private static string OffList()
        {
            var parts = new List<string>();
            for (byte k = 1; k < KindCount; k++) if (_off.Contains(k)) parts.Add(KindNames[k]);
            return parts.Count == 0 ? "-" : string.Join(",", parts);
        }

        // ---------------- small helpers ----------------
        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Count < 200 && _said.Add(where)) CoopMod.Log($"Interact: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        /// <summary>A log line per event, at most 150 per kind in a session (enough to follow a test, never a flood).</summary>
        private static void Note(byte kind, string text)
        {
            Last = text;
            if (kind >= KindCount) return;
            int n = ++_logged[kind];
            if (n <= 150) CoopMod.Log("Interact: " + text);
            else if (n == 151) CoopMod.Log($"Interact: more {KindName(kind)} events are only counted (said once)");
        }

        internal static string NameOf(byte id)
        {
            try
            {
                if (_mod != null && id == Net.LocalId) return L.T("sen", "you");
                if (_mod != null && Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name;
            }
            catch { }
            return L.T("Oyuncu ", "Player ") + id;
        }

        private static string GuidOf(GameObject go)
        {
            if (go == null) return null;
            try { var g = ObjectGuid.MaybeGetGuidFromGameObject(go); return string.IsNullOrEmpty(g) ? null : g; } catch { return null; }
        }

        private static GameObject ByGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            try { return PdidTable.GetGameObject(guid); } catch { return null; }
        }

        private static string NameOfGo(GameObject go)
        {
            try { return go == null ? "" : ItemSync.PrefabName(go); } catch { return ""; }
        }

        /// <summary>A position as a key that every game writes the same (claims are compared across games: never the PC's own number format).</summary>
        private static string PosKey(Vector3 p) =>
            p.x.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "," + p.y.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ","
            + p.z.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private static Vector3 MyPos()
        {
            try { var t = GameManager.GetPlayerTransform(); return t != null ? t.position : Vector3.zero; } catch { return Vector3.zero; }
        }

        /// <summary>One change as it travels: which object (scene, kind, guid, else name + position) and its new state.</summary>
        private sealed class Change
        {
            public string Scene = "", Guid = "", Name = "", Text;
            public byte Actor, Kind;
            public Vector3 Pos;
            public int Value;
            public bool Blob;
            public float At;
            public string ObjKey => !string.IsNullOrEmpty(Guid) ? Guid : PosKey(Pos);
            public string Key => Scene + "|" + Kind + "|" + ObjKey;
        }

        // ---------------- sending ----------------
        /// <summary>Tell everybody: this object (of that kind) is now in that state. Scene first, like the item messages.</summary>
        private static void SendState(byte kind, GameObject go, Vector3 pos, int value, string guid = null)
        {
            if (Off(kind) || _mod == null || !Net.IsConnected) return;
            guid ??= GuidOf(go);
            string name = NameOfGo(go);
            var w = Net.Begin(Msg.InteractState);
            w.Put(_scene ?? ""); w.Put(Net.LocalId); w.Put(kind); w.Put(guid ?? ""); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z); w.Put(name); w.Put(value);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            Sent[kind]++;
            Note(kind, $"sent {KindName(kind)} {name} = {value}");
        }

        /// <summary>Tell everybody the object's own saved text (a safe, the lift): the receiver hands it to the same object's Deserialize.</summary>
        private static void SendBlob(byte kind, GameObject go, Vector3 pos, string text, string guid = null)
        {
            if (Off(kind) || _mod == null || !Net.IsConnected || string.IsNullOrEmpty(text)) return;
            guid ??= GuidOf(go);
            string name = NameOfGo(go);
            var w = Net.Begin(Msg.InteractBlob);
            w.Put(_scene ?? ""); w.Put(Net.LocalId); w.Put(kind); w.Put(guid ?? ""); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z); w.Put(name); w.Put(text);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            Sent[kind]++;
            Note(kind, $"sent {KindName(kind)} {name} (saved state, {text.Length} chars)");
        }

        private static void Relay(Change c, byte exceptId)
        {
            var w = Net.Begin(c.Blob ? Msg.InteractBlob : Msg.InteractState);
            w.Put(c.Scene); w.Put(c.Actor); w.Put(c.Kind); w.Put(c.Guid); w.Put(c.Pos.x); w.Put(c.Pos.y); w.Put(c.Pos.z); w.Put(c.Name);
            if (c.Blob) w.Put(c.Text ?? ""); else w.Put(c.Value);
            Net.Send(w, DeliveryMethod.ReliableOrdered, exceptId);
        }

        // ---------------- receiving ----------------
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.InteractState && msg != Msg.InteractBlob && msg != Msg.InteractClaim) return;
            try
            {
                if (msg == Msg.InteractClaim) { OnClaim(from, r); return; }
                var c = new Change { Blob = msg == Msg.InteractBlob, At = Time.realtimeSinceStartup };
                c.Scene = r.GetString(); c.Actor = r.GetByte(); c.Kind = r.GetByte(); c.Guid = r.GetString();
                c.Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()); c.Name = r.GetString();
                if (c.Blob) c.Text = r.GetString(); else c.Value = r.GetInt();
                if (Net.Mode == NetMode.Host)
                {
                    c.Actor = from; // a client speaks for itself only
                    // last-change-wins kinds go back to the sender too: every game then applies them in the host's order
                    Relay(c, EchoKind(c.Kind) ? (byte)255 : from);
                }
                if (Network.RelayOnly) return; // a region copy that already holds this change was loaded meanwhile
                if (!SharedNow()) return;
                if (c.Actor == Net.LocalId && !EchoKind(c.Kind)) return;
                if (Off(c.Kind)) return;
                Receive(c);
            }
            catch (Exception e) { Oops("message " + msg, e); }
        }

        private static bool SharedNow() { try { return _mod.Items.SharedWorld; } catch { return false; } }

        // changes for a scene this game is not in (or is still loading) wait here, the newest per object, until it is
        // there and settled; a region copy that already holds one makes applying it again harmless (every apply is idempotent)
        private static readonly Dictionary<string, Change> _pending = new();
        private const float PendingKeep = 120f;

        private static void Receive(Change c)
        {
            switch (c.Kind)
            {
                // per-player states: kept per friend, looked at when they matter (never queued)
                case KContainer: RemoteContainer(c); return;
                case KBed: RemoteBed(c); return;
                case KCar: RemoteCar(c); return;
            }
            if (_ready && c.Scene == _scene) { Apply(c); return; }
            _pending[c.Key] = c; Kept++;
        }

        private static void ApplyPending()
        {
            if (_pending.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            List<string> done = null;
            foreach (var kv in _pending)
            {
                var c = kv.Value;
                if (now - c.At > PendingKeep) { (done ??= new List<string>()).Add(kv.Key); Expired++; continue; }
                if (c.Scene != _scene) continue;
                (done ??= new List<string>()).Add(kv.Key);
                Apply(c);
            }
            if (done != null) foreach (var k in done) _pending.Remove(k);
        }

        private static void Apply(Change c)
        {
            Applying = true;
            try
            {
                switch (c.Kind)
                {
                    case KDoor: ApplyDoor(c); break;
                    case KSafe: ApplySafe(c); break;
                    case KKeypad: ApplyKeypad(c); break;
                    case KSwitch: ApplySwitch(c); break;
                    case KActiveSwitch: ApplyActiveSwitch(c); break;
                    case KValve: ApplyValve(c); break;
                    case KLift: ApplyLift(c); break;
                }
            }
            catch (Exception e) { if (c.Kind < KindCount) Failed[c.Kind]++; Oops("applying " + KindName(c.Kind), e); }
            finally { Applying = false; }
        }

        private static void Result(Change c, string what, bool found, bool changed, string detail = "")
        {
            if (c.Kind >= KindCount) return;
            if (!found) { NotFound[c.Kind]++; Note(c.Kind, $"{NameOf(c.Actor)}: {KindName(c.Kind)} {c.Name} at {PosKey(c.Pos)} not found here {detail}".TrimEnd()); return; }
            if (!changed) { Already[c.Kind]++; Last = $"{KindName(c.Kind)} {c.Name} already {what}"; return; }
            Applied[c.Kind]++;
            Note(c.Kind, $"{NameOf(c.Actor)}: {KindName(c.Kind)} {c.Name} {what} {detail}".TrimEnd());
        }

        // ---------------- every frame ----------------
        private static void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            bool on = scene != null && _mod != null && Net.Mode != NetMode.Off && Net.IsConnected && SharedNow();
            if (scene != _scene)
            {
                // the scene we leave: friends there must not keep seeing our container open, our claims end
                try { SceneLeft(); } catch (Exception e) { Oops("leaving a scene", e); }
                _scene = scene; _sceneSince = now; _ready = false; _settled = false; _nextReadyCheck = 0f;
                ClearSceneCaches();
            }
            _on = on;
            if (!on) { _ready = false; return; }
            try { RestCancelTick(now); } catch (Exception e) { Oops("rest screen", e); }
            if (now >= _nextReadyCheck)
            {
                _nextReadyCheck = now + 0.25f;
                _settled = WorldSync.Settled();
            }
            _ready = _settled && now - _sceneSince >= 1f;
            if (Net.Mode == NetMode.Host) ClaimTick(now);
            if (!_ready) return;
            try { ApplyPending(); } catch (Exception e) { Oops("queued changes", e); }
            try { SendOutbox(); } catch (Exception e) { Oops("sending changes", e); }
            try { MyClaimsTick(now); } catch (Exception e) { Oops("claims", e); }
            try { ContainerTick(now); } catch (Exception e) { Oops("containers", e); }
            try { KeypadTick(now); } catch (Exception e) { Oops("keypads", e); }
            try { LiftTick(now); } catch (Exception e) { Oops("lift", e); }
            try { BedTick(now); } catch (Exception e) { Oops("beds", e); }
            try { CarTick(now); } catch (Exception e) { Oops("car", e); }
            try { Timed(now); } catch (Exception e) { Oops("timed sounds", e); }
        }

        private static void ClearSceneCaches()
        {
            _lists.Clear();
            _tweens.Clear();
            _visual.Clear();
            _keypadLocked.Clear();
            _doorOut.Clear(); _switchOut.Clear(); _aswitchOut.Clear(); _valveOut.Clear(); _safeOut.Clear();
            // keyed by the game objects' addresses: a new scene may hand the same address to another object
            _lastValue.Clear(); _flips.Clear(); _blocked.Clear(); _liftKeys.Clear();
            _lift = null; _liftClaimKey = null;
            _cancelRestBed = IntPtr.Zero;
            _searching = null; _contPanel = null;
        }

        private static void SceneLeft()
        {
            if (_mod == null || !Net.IsConnected || string.IsNullOrEmpty(_scene)) return;
            ContainerSceneLeft();
            BedSceneLeft();
            ReleaseAllMine();
        }

        private static void RemoteLeft(byte id)
        {
            if (Net.Mode == NetMode.Host) DropClaimsOf(id);
            foreach (var key in new List<string>(_known.Keys)) if (_known[key] == id) _known.Remove(key);
            ForgetRemoteContainer(id);
            _remoteBeds.Remove(id);
        }

        private static void Stopped()
        {
            foreach (var id in new List<byte>(_remoteCont.Keys)) ForgetRemoteContainer(id);
            // containers shown open for friends who are gone now close again (nobody reconciles after the session)
            foreach (var v in _visual.Values) { try { if (v.C != null && v.Open == true) PlayTween(v.C, false); } catch { } }
            _remoteBeds.Clear();
            _claims.Clear(); _known.Clear(); _asks.Clear();
            _pending.Clear();
            ClearSceneCaches();
            _shownC = null; _shownState = 0; _myBedKey = null; _inCar = false;
            _on = false; _ready = false;
        }

        /// <summary>A friend is in a scene now (raised on every game): tell them what only we know of that scene.</summary>
        private static void FriendArrived(byte id, string scene)
        {
            if (_mod == null || !Net.IsConnected) return;
            if (Net.Mode == NetMode.Host) SendClaimsTo(id);
            if (scene != _scene || !_ready) return;
            ResendMyContainer();
            ResendMyBed();
        }

        // ---------------- the scene's objects, by kind (cached per scene, refreshed when looked up after 5 s) ----------------
        private sealed class CachedList { public float At; public List<Component> Items = new(); }
        private static readonly Dictionary<byte, CachedList> _lists = new();

        /// <summary>Every object of that kind in the scene (the game's own lists where it keeps one, else a scan).</summary>
        private static List<Component> ListOf(byte kind, bool fresh = false)
        {
            float now = Time.realtimeSinceStartup;
            // the game keeps its own lists of most kinds (cheap to copy); the others need a scene scan: less often
            float keep = kind == KSafe || kind == KKeypad || kind == KBed || kind == KCar ? 15f : 5f;
            if (_lists.TryGetValue(kind, out var cl) && !fresh && now - cl.At < keep) return cl.Items;
            cl ??= new CachedList();
            cl.At = now; cl.Items.Clear();
            try
            {
                switch (kind)
                {
                    case KDoor:
                    {
                        var l = OpenCloseManager.m_OpenClosers;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<OpenClose>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KContainer:
                    {
                        var l = ContainerManager.m_Containers;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<Container>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KSafe: foreach (var x in UnityEngine.Object.FindObjectsOfType<SafeCracking>()) if (x != null) cl.Items.Add(x); break;
                    case KKeypad: foreach (var x in UnityEngine.Object.FindObjectsOfType<Keypad>()) if (x != null) cl.Items.Add(x); break;
                    case KSwitch:
                    {
                        var l = SwitchBoxManager.m_SwitchBoxes;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<SwitchBox>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KActiveSwitch:
                    {
                        var l = ActiveSwitch.m_ActiveSwitches;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<ActiveSwitch>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KValve:
                    {
                        var l = SteamPipeValveManager.s_SteamPipeValveList;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<SteamPipeValve>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KLift:
                    {
                        var l = Elevator.s_StaticElevators;
                        if (l != null && l.Count > 0) { for (int i = 0; i < l.Count; i++) if (l[i] != null) cl.Items.Add(l[i]); }
                        else foreach (var x in UnityEngine.Object.FindObjectsOfType<Elevator>()) if (x != null) cl.Items.Add(x);
                        break;
                    }
                    case KBed: foreach (var x in UnityEngine.Object.FindObjectsOfType<Bed>()) if (x != null) cl.Items.Add(x); break;
                    case KCar: foreach (var x in UnityEngine.Object.FindObjectsOfType<VehicleDoor>()) if (x != null) cl.Items.Add(x); break;
                }
            }
            catch (Exception e) { Oops("listing " + KindName(kind), e); }
            _lists[kind] = cl;
            return cl.Items;
        }

        /// <summary>
        /// The object a friend meant: by the game's own object guid first; else the one of that kind nearest to the
        /// position they sent (same scene, so the same place in both games), preferring the same name, within max metres.
        /// </summary>
        private static T Find<T>(byte kind, Change c, float max = 0.5f) where T : Component
        {
            var go = ByGuid(c.Guid);
            if (go != null)
            {
                try { var t = go.GetComponent<T>(); if (t != null) return t; } catch { }
            }
            return Nearest<T>(kind, c.Pos, c.Name, max);
        }

        private static T Nearest<T>(byte kind, Vector3 pos, string name, float max) where T : Component
        {
            T best = null; float bestD = max * max; bool bestNamed = false;
            foreach (var comp in ListOf(kind))
            {
                try
                {
                    if (comp == null) continue;
                    float d = (comp.transform.position - pos).sqrMagnitude;
                    if (d > max * max) continue;
                    bool named = !string.IsNullOrEmpty(name) && NameOfGo(comp.gameObject) == name;
                    // a same-named object beats a nearer one of another name; otherwise the nearest wins
                    if (best == null || (named && !bestNamed) || (named == bestNamed && d < bestD))
                    {
                        var t = comp.TryCast<T>();
                        if (t == null) continue;
                        best = t; bestD = d; bestNamed = named;
                    }
                }
                catch { }
            }
            return best;
        }
    }
}
