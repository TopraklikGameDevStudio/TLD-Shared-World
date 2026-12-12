using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Il2Cpp;
using Il2CppTLD.PDID;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// 0.15 (wp4): what one player builds or changes in the world, everybody has: snow shelters, rock caches, climbing
    /// ropes, ice fishing holes, forced locks, snares and spray paint marks.
    ///
    /// The game keeps all of these in the region's save, so a friend who walks in later gets them with the region
    /// hand-over (SceneHandoff). This module adds the LIVE case: two or more players in one region at the same time.
    /// Every game watches these objects around its own player (cheap checks twice a second, plus hooks on the moments
    /// the game marks itself: built, dismantled, forced, cleared) and tells the others what changed: the object's guid
    /// (else its place) and its state as the game saves it. The others find the same object and load that state into
    /// it the way the game loads a save: no items, skills or calories are given or taken there, and nothing is echoed
    /// back (Applying flag + the state each watcher remembers).
    ///
    /// Who decides: whoever does it first. Things two players could do at once on one object (fishing one hole, taking
    /// one rope, dismantling one shelter or cache) are claimed through the host (first asker wins). Random outcomes (a
    /// snare catching a rabbit) are rolled by one game only: the one with the lowest id in that region (the host when it
    /// is there). Rock cache names/notes and unlocked companion locks are GLOBAL save state: every game gets them, in
    /// every region. Every apply is idempotent ("already so" is success, never a second copy).
    /// </summary>
    internal sealed partial class StructureSync
    {
        internal static StructureSync Instance;
        /// <summary>True while this module changes the world because of a friend: its own hooks and watchers ignore that.</summary>
        internal static bool Applying;

        // kinds on the wire (part of the protocol: never renumber, only add)
        internal const byte KShelter = 1, KRope = 2, KIce = 3, KLock = 4, KSnare = 5, KCache = 6, KSpray = 7;
        // what happened to the object
        internal const byte WState = 1, WGone = 2;
        // global changes (Msg.StructGlobal)
        internal const byte GCacheInfo = 1, GCompanion = 2;
        private const byte Free = 255;

        private const float SettleSeconds = 5f;    // a region's own objects are restored (and ItemSync's queue applied) by then
        private const float QueueTtl = 60f;        // a change waiting for its region older than this is in the region copy already
        private const int QueueMax = 400;          // per region

        private readonly CoopMod _mod;
        private Network Net => _mod.Net;
        private readonly Kind[] _byId = new Kind[16];
        private readonly List<Kind> _kinds = new();
        private ShelterKind _shelters; private RopeKind _ropes; private IceKind _ice; private LockKind _locks;
        private SnareKind _snares; private CacheKind _caches; private SprayKind _spray;

        internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private StructureSync(CoopMod mod) { _mod = mod; }

        /// <summary>Called once from CoopMod.OnInitializeMelon (one line under the [WP4 structures] marker).</summary>
        internal static void Install(CoopMod mod)
        {
            var s = Instance = new StructureSync(mod);
            s.Add(s._shelters = new ShelterKind(s));
            s.Add(s._ropes = new RopeKind(s));
            s.Add(s._ice = new IceKind(s));
            s.Add(s._locks = new LockKind(s));
            s.Add(s._snares = new SnareKind(s));
            s.Add(s._caches = new CacheKind(s));
            s.Add(s._spray = new SprayKind(s));
            s.Add(s._travois = new TravoisKind(s));
            s.Add(s._noise = new NoiseKind(s));

            mod.Net.OnMessage += s.OnMessage;
            mod.Net.OnRemoteLeft += s.OnRemoteLeft;
            mod.Net.OnRemoteJoined += s.OnRemoteJoined;
            mod.Net.OnStopped += s.OnStopped;
            CoopEvents.PlayerInWorld += s.OnPlayerInWorld;
            try { StructHooks.Apply(mod.HarmonyInstance); } catch (Exception e) { CoopMod.Log("Structures: hooks: " + e.Message); }
            CoopMod.AddTick("Structures", s.Tick);
            s.RegisterTests();
            CoopMod.Log($"Structures: watching {s._kinds.Count} kinds (shelters, ropes, ice holes, locks, snares, rock caches, spray paint, travois, noise makers); hooks {StructHooks.Ok}/{StructHooks.Tried}");
        }

        private void Add(Kind k) { _byId[k.Id] = k; _kinds.Add(k); }
        private Kind KindOf(byte id) => id < _byId.Length ? _byId[id] : null;

        // =========================================================================================================
        // where this game is
        // =========================================================================================================
        private string _scene;           // the region played now (null in menus / loading)
        private float _sceneSince;       // when it became current
        private float _leftAt = -1f;     // when this game last left a region (the next region's copy is asked for then)
        private bool _ready;             // settled: watchers run, changes are applied at once
        private float _nextWatch, _nextSlow;
        private readonly HashSet<IntPtr> _alive = new();   // scratch set for the watchers (no allocation per call)

        /// <summary>Playing the shared world with at least one friend connected.</summary>
        internal bool SharedNow()
        {
            try { return Net.Mode != NetMode.Off && Net.IsConnected && Net.Remotes.Count > 0 && _mod.Items != null && _mod.Items.SharedWorld; } catch { return false; }
        }

        /// <summary>The cheap test every hook starts with.</summary>
        internal static bool Off => Instance == null || Instance.Net.Mode == NetMode.Off;

        internal bool Ready => _ready;
        internal string Scene => _scene;

        private void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (scene != _scene)
            {
                // the old region is gone from this game: what was remembered of it means nothing now
                if (_scene != null) _leftAt = now;
                LeaveScene();
                _scene = scene; _sceneSince = now; _ready = false; _nextSlow = 0f;
            }
            if (Net.Mode == NetMode.Off) { SnareKind.RollHere = true; return; }
            if (Net.Mode == NetMode.Host) HostClaimTick(now);
            // who is around and who rolls the snares: also while a region loads (a snare may roll as it is restored)
            if (now >= _nextSlow) { _nextSlow = now + 0.5f; SlowTick(now); }
            if (scene == null) return;
            if (!_ready)
            {
                if (now - _sceneSince < SettleSeconds || WorldSync.Loading()) return;
                _ready = true;
                foreach (var k in _kinds) { try { k.Snapshot(now); } catch (Exception e) { Once("snap " + k.Name, $"Structures: {k.Name} snapshot: {e.Message}"); } }
                ApplyQueued(scene, now);
                CoopMod.Log($"Structures: {scene} settled ({Counts()})");
            }
            if (now < _nextWatch) return;
            _nextWatch = now + 0.5f;
            if (!SharedNow()) return;
            var pt = GameManager.GetPlayerTransform();
            if (pt == null) return;
            var me = pt.position;
            foreach (var k in _kinds)
            {
                try { k.Watch(now, me); }
                catch (Exception e) { k.Failed++; Once("watch " + k.Name, $"Structures: {k.Name} watch: {e} (said once)"); }
            }
            DoRetries(now);
            FlushGlobal(now);
        }

        private void LeaveScene()
        {
            foreach (var k in _kinds) { try { k.Clear(); } catch { } }
            // changes still waiting for an object here go back to wait for the region (they expire there)
            foreach (var op in _retry) Queue(op);
            _retry.Clear();
            ReleaseAllMine("left the region");
        }

        /// <summary>Twice a second: where the friends in this region stand, who rolls the snares, the claims, the activity feed.</summary>
        private void SlowTick(float now)
        {
            bool shared = SharedNow();
            _friends.Clear();
            if (shared && _scene != null)
            {
                try { foreach (var b in _mod.Players.Bodies(_scene)) _friends.Add((b.Id, b.Pos)); } catch { }
            }
            SnareKind.RollHere = !shared || LocalRollsHere();
            if (!shared || !_ready) return;
            MyClaimTick(now);
            FeedActivity();
        }

        /// <summary>The friends drawn in this region and where (refreshed twice a second: the hooks read it without allocating).</summary>
        private readonly List<(byte Id, Vector3 Pos)> _friends = new();

        // =========================================================================================================
        // identity helpers
        // =========================================================================================================
        /// <summary>The game's own guid of an object (PdidTable); attach a fresh one if it has none and attach is set.</summary>
        internal static string KeyOf(GameObject go, bool attach)
        {
            if (go == null) return "";
            string g = null;
            try { g = ObjectGuid.MaybeGetGuidFromGameObject(go); } catch { }
            if (string.IsNullOrEmpty(g) && attach)
            {
                g = System.Guid.NewGuid().ToString();
                try { ObjectGuid.MaybeAttachObjectGuidAndRegister(go, g); } catch (Exception e) { Once("attach", "Structures: could not give an object a guid: " + e.Message); }
                try { var back = ObjectGuid.MaybeGetGuidFromGameObject(go); if (!string.IsNullOrEmpty(back)) g = back; } catch { }
            }
            return g ?? "";
        }

        /// <summary>Give an object made from a friend's message the friend's guid (so later changes find it).</summary>
        internal static void SetKey(GameObject go, string key)
        {
            if (go == null || string.IsNullOrEmpty(key)) return;
            try { if (ObjectGuid.MaybeGetGuidFromGameObject(go) == key) return; } catch { }
            try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, key); } catch (Exception e) { Once("setkey", "Structures: could not set an object's guid: " + e.Message); }
        }

        /// <summary>The component T on the object registered under that guid (on it, under it or above it), or null.</summary>
        internal static T ByKey<T>(string key) where T : Component
        {
            if (string.IsNullOrEmpty(key)) return null;
            try
            {
                var go = PdidTable.GetGameObject(key);
                if (go == null) return null;
                return go.GetComponent<T>() ?? go.GetComponentInChildren<T>() ?? go.GetComponentInParent<T>();
            }
            catch { return null; }
        }

        internal static string Short(string key) => string.IsNullOrEmpty(key) ? "-" : key.Length > 8 ? key.Substring(0, 8) : key;
        internal static string F(float v, string fmt = "0.00") => v.ToString(fmt, Inv);
        internal static string P(Vector3 p) => $"{F(p.x, "0.0")},{F(p.y, "0.0")},{F(p.z, "0.0")}";
        private static float Flat(Vector3 a, Vector3 b) { a.y = 0f; b.y = 0f; return Vector3.Distance(a, b); }

        private static readonly HashSet<string> _said = new();
        /// <summary>Log a line once per key for the whole session (the "said once" pattern).</summary>
        internal static void Once(string key, string text) { if (_said.Count < 300 && _said.Add(key)) CoopMod.Log(text); }

        internal static PlayerControlMode ControlMode()
        {
            try { var pm = GameManager.GetPlayerManagerComponent(); return pm != null ? pm.GetControlMode() : PlayerControlMode.Normal; } catch { return PlayerControlMode.Normal; }
        }

        /// <summary>A friend standing within r metres (flat) of pos in this region, by name; null if none.</summary>
        internal string FriendNear(Vector3 pos, float r, float up = 2.5f)
        {
            for (int i = 0; i < _friends.Count; i++)
            {
                var f = _friends[i];
                if (Flat(f.Pos, pos) <= r && Mathf.Abs(f.Pos.y - pos.y) <= up) return NameOf(f.Id);
            }
            return null;
        }

        internal string NameOf(byte id)
        {
            try { if (Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name; } catch { }
            return L.T($"Oyuncu {id}", $"Player {id}");
        }

        /// <summary>Is this game the one that rolls random outcomes here (snares)? The player with the lowest id in the region.</summary>
        internal bool LocalRollsHere()
        {
            if (Net.Mode == NetMode.Host) return true; // the host is id 0
            byte me = Net.LocalId;
            try
            {
                foreach (var p in _mod.Players.Snapshot())
                    if (p.HasState && p.Age < 5f && p.Scene == _scene && p.Id < me) return false;
            }
            catch { }
            return true;
        }

        private string Counts()
        {
            var sb = new StringBuilder();
            foreach (var k in _kinds) sb.Append(sb.Length > 0 ? ", " : "").Append(k.Name).Append(' ').Append(k.CountHere());
            return sb.ToString();
        }

        // =========================================================================================================
        // sending and receiving changes
        // =========================================================================================================
        /// <summary>
        /// Tell the others a change of this game's player (or, with to set, catch-up state for one friend; host only).
        /// Wire: scene, id, kind, what, key, x, y, z, then the kind's own fields (see each kind).
        /// </summary>
        internal void SendState(Kind k, byte what, string key, Vector3 pos, Action<NetDataWriter> fields, string why, byte to = Free)
        {
            if (Applying || !SharedNow() || _scene == null) return;
            var w = Net.Begin(Msg.StructState);
            w.Put(_scene); w.Put(Net.LocalId); w.Put(k.Id); w.Put(what); w.Put(key ?? "");
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            fields?.Invoke(w);
            if (to != Free && Net.Mode == NetMode.Host) Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
            else Net.Send(w, DeliveryMethod.ReliableOrdered);
            if (to != Free) return; // catch-up lines are counted by the caller
            k.Sent++; k.Last = $"sent {why} {Short(key)}";
            CoopMod.Log($"Structures: {k.Name} {why} {Short(key)} at {P(pos)}");
        }

        internal sealed class Op
        {
            public string Scene, Key; public byte From, Kind, What; public Vector3 Pos; public byte[] Rest;
            public float At, NextTry; public int Tries; public bool Busy;
            /// <summary>Waited for its region (not applied the moment it came): no one-off effects (a rabbit, a bang) then.</summary>
            public bool Queued;
        }

        private readonly Dictionary<string, List<Op>> _queued = new();
        private readonly List<Op> _retry = new();
        internal int QueuedCount { get { int n = 0; foreach (var l in _queued.Values) n += l.Count; return n; } }

        private void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg == Msg.StructState) { try { OnState(from, r); } catch (Exception e) { Once("bad state", "Structures: bad change message: " + e.Message); } }
            else if (msg == Msg.StructClaim) { try { OnClaim(from, r); } catch (Exception e) { Once("bad claim", "Structures: bad claim message: " + e.Message); } }
            else if (msg == Msg.StructGlobal) { try { OnGlobal(from, r); } catch (Exception e) { Once("bad global", "Structures: bad global message: " + e.Message); } }
        }

        private void OnState(byte from, NetDataReader r)
        {
            string scene = r.GetString(); byte id = r.GetByte(); byte kind = r.GetByte(); byte what = r.GetByte(); string key = r.GetString();
            var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            byte[] rest = r.GetRemainingBytes();
            if (Net.Mode == NetMode.Host)
            {
                id = from; // a client speaks for itself only
                var w = Net.Begin(Msg.StructState);
                w.Put(scene); w.Put(id); w.Put(kind); w.Put(what); w.Put(key); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z); w.Put(rest, 0, rest.Length);
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            // a region copy that already holds this change was loaded meanwhile (scene hand-over): passing it on was all
            if (Network.RelayOnly) return;
            if (id == Net.LocalId || !SharedNow()) return;
            var k = KindOf(kind);
            if (k == null) { Once("kind " + kind, $"Structures: a friend's game sent an unknown kind of structure ({kind}): a newer mod version?"); return; }
            k.Got++;
            var op = new Op { Scene = scene, From = id, Kind = kind, What = what, Key = key, Pos = pos, Rest = rest, At = Time.realtimeSinceStartup };
            if (_ready && scene == _scene) TryApply(op);
            else Queue(op);
        }

        private void Queue(Op op)
        {
            if (string.IsNullOrEmpty(op.Scene)) return;
            op.Queued = true;
            if (!_queued.TryGetValue(op.Scene, out var list)) _queued[op.Scene] = list = new List<Op>();
            list.Add(op);
            if (list.Count > QueueMax) list.RemoveAt(0);
        }

        /// <summary>
        /// The region just settled here: changes friends made in it while this game was on its way in. Only those that came
        /// after this game left its last region count: the region copy it loaded (asked for at that moment) holds the older
        /// ones already, and applying an old change over a newer copy could undo something or make a thing twice.
        /// </summary>
        private void ApplyQueued(string scene, float now)
        {
            foreach (var kv in _queued) kv.Value.RemoveAll(o => now - o.At > QueueTtl && kv.Key != scene);
            if (!_queued.TryGetValue(scene, out var list) || list.Count == 0) return;
            var ops = list.ToArray(); list.Clear();
            int n = 0;
            foreach (var op in ops)
            {
                if (now - op.At > QueueTtl || op.At < _leftAt) { KindOf(op.Kind).Expired++; continue; }
                TryApply(op); n++;
            }
            if (n > 0) CoopMod.Log($"Structures: applied {n} change(s) friends made in {scene} while this game was loading it");
        }

        private void TryApply(Op op)
        {
            var k = KindOf(op.Kind);
            Result res;
            // the item sync must not report what this module makes or takes away for a friend (a travois's load, a snare)
            bool itemsWere = ItemSync.Applying;
            Applying = true; ItemSync.Applying = true;
            try { res = k.Apply(op, new NetDataReader(op.Rest ?? Array.Empty<byte>())); }
            catch (Exception e) { res = Result.Failed; Once("apply " + k.Name, $"Structures: {k.Name} apply: {e} (said once)"); }
            finally { Applying = false; ItemSync.Applying = itemsWere; }
            float now = Time.realtimeSinceStartup;
            switch (res)
            {
                case Result.Done: k.Applied++; k.Last = $"applied {Short(op.Key)} from {op.From}"; break;
                case Result.Same: k.Same++; break;
                case Result.Failed: k.Failed++; k.Last = $"failed {Short(op.Key)}"; break;
                case Result.NotFound: k.NotFound++; k.Last = $"not found {Short(op.Key)}"; CoopMod.Log($"Structures: {k.Name} {Short(op.Key)} at {P(op.Pos)} is not here (a friend's change for it was dropped)"); break;
                case Result.Retry:
                case Result.Busy:
                    // the object is not here yet (an item still on its way) or this game's player is using it right now
                    int max = res == Result.Busy ? 400 : 8;
                    if (++op.Tries > max) { k.NotFound++; k.Last = $"gave up {Short(op.Key)}"; CoopMod.Log($"Structures: {k.Name} {Short(op.Key)}: gave up after {op.Tries - 1} tries ({(res == Result.Busy ? "still in use here" : "not found")})"); break; }
                    op.Busy = res == Result.Busy; op.NextTry = now + 1.5f;
                    if (!_retry.Contains(op)) _retry.Add(op);
                    break;
            }
        }

        private void DoRetries(float now)
        {
            for (int i = _retry.Count - 1; i >= 0; i--)
            {
                var op = _retry[i];
                if (now < op.NextTry) continue;
                _retry.RemoveAt(i);
                if (op.Scene != _scene) { Queue(op); continue; }
                TryApply(op);
            }
        }

        private void OnStopped()
        {
            _queued.Clear(); _retry.Clear(); _hostClaims.Clear(); _claimView.Clear(); _mine.Clear(); _globalOut.Clear(); _globalIn.Clear();
        }

        private void OnRemoteJoined(byte id, string name)
        {
            // a newcomer learns who holds what (claims are not in any save)
            if (Net.Mode != NetMode.Host) return;
            foreach (var kv in _hostClaims) SendClaimView(kv.Key, kv.Value.Owner, kv.Value.Owner, true, id);
        }

        private void OnRemoteLeft(byte id)
        {
            if (Net.Mode == NetMode.Host)
            {
                foreach (var key in new List<string>(_hostClaims.Keys))
                    if (_hostClaims[key].Owner == id) { _hostClaims.Remove(key); SendClaimView(key, Free, id, true); }
            }
            foreach (var key in new List<string>(_claimView.Keys)) if (_claimView[key] == id) _claimView.Remove(key);
        }

        /// <summary>
        /// A friend arrived in a region. The region hand-over already gave them its newest copy; the host, when it stands in
        /// that region, also sends them this module's live state of it (a safety net when the hand-over is off or failed;
        /// applying a state twice changes nothing).
        /// </summary>
        private readonly List<(byte Id, string Scene, float At)> _catchUp = new();
        private void OnPlayerInWorld(byte id, string scene)
        {
            if (Net.Mode != NetMode.Host || scene == null || scene != _scene) return;
            _catchUp.RemoveAll(c => c.Id == id);
            _catchUp.Add((id, scene, Time.realtimeSinceStartup + 8f));
        }

        private void DoCatchUp(float now)
        {
            for (int i = _catchUp.Count - 1; i >= 0; i--)
            {
                var c = _catchUp[i];
                if (now < c.At) continue;
                _catchUp.RemoveAt(i);
                if (!_ready || c.Scene != _scene || !Net.Remotes.ContainsKey(c.Id)) continue;
                int n = 0;
                foreach (var k in _kinds) { try { n += k.Resend(c.Id); } catch (Exception e) { Once("resend " + k.Name, $"Structures: {k.Name} catch-up: {e.Message}"); } }
                if (n > 0) CoopMod.Log($"Structures: sent {n} live state(s) of {c.Scene} to player {c.Id}, who just arrived there");
            }
        }

        // =========================================================================================================
        // global save state (rock cache list, unlocked companion locks): to everybody, in every region
        // =========================================================================================================
        private readonly List<(byte What, string A, string B, string C, float At)> _globalOut = new();   // sent a moment after the change (the game updates its list first)
        private readonly List<(byte From, byte What, string A, string B, string C)> _globalIn = new();     // waiting for this game to be in a game

        internal void SendGlobalSoon(byte what, string a, float delay = 1f) => _globalOut.Add((what, a, "", "", Time.realtimeSinceStartup + delay));

        private void FlushGlobal(float now)
        {
            DoCatchUp(now);
            for (int i = _globalOut.Count - 1; i >= 0; i--)
            {
                var g = _globalOut[i];
                if (now < g.At) continue;
                _globalOut.RemoveAt(i);
                try { SendGlobal(g.What, g.A); } catch (Exception e) { Once("global out", "Structures: global change: " + e.Message); }
            }
            if (_globalIn.Count > 0 && WorldSync.InGame() && !WorldSync.Loading())
            {
                var list = _globalIn.ToArray(); _globalIn.Clear();
                foreach (var g in list) ApplyGlobal(g.From, g.What, g.A, g.B, g.C);
            }
        }

        /// <summary>Wire: id, what, then: rock cache info: guid, the entry as the game saves it ("" = removed), destroyed in scene ("" = no), name counter; companion: guid.</summary>
        private void SendGlobal(byte what, string a)
        {
            if (!SharedNow()) return;
            string b = "", c = "";
            if (what == GCacheInfo && !CacheKind.GlobalEntry(a, out b, out c)) return;
            if (what == GCompanion) { a = LockKind.CompanionList(); if (string.IsNullOrEmpty(a)) return; }
            var w = Net.Begin(Msg.StructGlobal);
            w.Put(Net.LocalId); w.Put(what); w.Put(a ?? ""); w.Put(b ?? ""); w.Put(c ?? "");
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            GlobalSent++;
            CoopMod.Log($"Structures: global {(what == GCacheInfo ? "rock cache list entry" : "unlocked companion lock")} {Short(a)} sent");
        }

        internal int GlobalSent, GlobalApplied;

        private void OnGlobal(byte from, NetDataReader r)
        {
            byte id = r.GetByte(); byte what = r.GetByte(); string a = r.GetString(); string b = r.GetString(); string c = r.GetString();
            if (Net.Mode == NetMode.Host)
            {
                id = from;
                var w = Net.Begin(Msg.StructGlobal);
                w.Put(id); w.Put(what); w.Put(a); w.Put(b); w.Put(c);
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (id == Net.LocalId || !SharedNow()) return;
            if (WorldSync.InGame() && !WorldSync.Loading()) ApplyGlobal(id, what, a, b, c);
            else _globalIn.Add((id, what, a, b, c));
        }

        private void ApplyGlobal(byte from, byte what, string a, string b, string c)
        {
            Applying = true;
            try
            {
                bool done = what == GCacheInfo ? CacheKind.ApplyGlobalEntry(a, b, c) : what == GCompanion && LockKind.ApplyCompanion(a);
                if (done) GlobalApplied++;
            }
            catch (Exception e) { Once("global in " + what, "Structures: global change from a friend: " + e.Message); }
            finally { Applying = false; }
        }

        // =========================================================================================================
        // claims: one player at a time on one object (decided by the host from ids alone; the host may not be there)
        // =========================================================================================================
        private readonly Dictionary<string, (byte Owner, float At)> _hostClaims = new();   // host: kind|scene|key -> who, last refresh
        private readonly Dictionary<string, byte> _claimView = new();                      // every game: who holds what, as last told
        private sealed class MyClaim { public string Id; public byte Kind; public string Scene, Key; public Func<bool> Busy; public Action Lost; public float IdleSince = -1f, NextRefresh, Since; }
        private readonly Dictionary<string, MyClaim> _mine = new();
        private const float ClaimRefresh = 30f, ClaimExpire = 95f, ClaimIdle = 1.5f, ClaimMinHold = 3f;
        internal int ClaimsAsked, ClaimsLost, ClaimsRefused;

        private static string ClaimId(byte kind, string scene, string key) => kind + "|" + (scene ?? "") + "|" + (key ?? "");

        /// <summary>Does a friend hold this object right now (as this game was last told)? who = their name.</summary>
        internal bool ClaimedByOther(byte kind, string key, out string who)
        {
            who = null;
            if (string.IsNullOrEmpty(key) || !_claimView.TryGetValue(ClaimId(kind, _scene, key), out var owner) || owner == Free || owner == Net.LocalId) return false;
            who = NameOf(owner);
            return true;
        }

        /// <summary>Does this game hold (or wait for) the claim on that object?</summary>
        internal bool HoldsClaim(byte kind, string key) => !string.IsNullOrEmpty(key) && _mine.ContainsKey(ClaimId(kind, _scene, key));

        /// <summary>
        /// This game's player starts using the object: ask the host for it. busy() says whether they still use it (the
        /// claim is let go 1.5 s after it turns false); lost() undoes the start if a friend got it first after all.
        /// </summary>
        internal void Claim(byte kind, string key, Func<bool> busy, Action lost)
        {
            if (!SharedNow() || string.IsNullOrEmpty(key) || _scene == null) return;
            string id = ClaimId(kind, _scene, key);
            float now = Time.realtimeSinceStartup;
            _mine[id] = new MyClaim { Id = id, Kind = kind, Scene = _scene, Key = key, Busy = busy, Lost = lost, NextRefresh = now + ClaimRefresh, Since = now };
            ClaimsAsked++;
            AskHost(kind, _scene, key, true);
        }

        private void AskHost(byte kind, string scene, string key, bool want)
        {
            if (Net.Mode == NetMode.Host) { HostDecide(Net.LocalId, kind, scene, key, want); return; }
            var w = Net.Begin(Msg.StructClaim);
            w.Put(kind); w.Put(scene ?? ""); w.Put(key ?? ""); w.Put((byte)(want ? 1 : 0));
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private void MyClaimTick(float now)
        {
            if (_mine.Count == 0) return;
            foreach (var c in new List<MyClaim>(_mine.Values))
            {
                bool busy = true;
                try { busy = c.Busy == null || c.Busy(); } catch { busy = false; }
                if (busy || now - c.Since < ClaimMinHold) { c.IdleSince = -1f; }
                else
                {
                    if (c.IdleSince < 0f) c.IdleSince = now;
                    if (now - c.IdleSince >= ClaimIdle) { Release(c, "done"); continue; }
                }
                if (now >= c.NextRefresh) { c.NextRefresh = now + ClaimRefresh; AskHost(c.Kind, c.Scene, c.Key, true); }
            }
        }

        private void Release(MyClaim c, string why)
        {
            _mine.Remove(c.Id);
            AskHost(c.Kind, c.Scene, c.Key, false);
        }

        private void ReleaseAllMine(string why)
        {
            if (_mine.Count == 0) return;
            foreach (var c in new List<MyClaim>(_mine.Values)) Release(c, why);
        }

        /// <summary>Host: first asker wins; the same player asking again only refreshes it.</summary>
        private void HostDecide(byte asker, byte kind, string scene, string key, bool want)
        {
            string id = ClaimId(kind, scene, key);
            float now = Time.realtimeSinceStartup;
            _hostClaims.TryGetValue(id, out var cur);
            bool held = _hostClaims.ContainsKey(id);
            if (want)
            {
                if (!held || cur.Owner == asker || now - cur.At > ClaimExpire)
                {
                    bool news = !held || cur.Owner != asker;
                    _hostClaims[id] = (asker, now);
                    if (news) SendClaimView(id, asker, asker, true);
                }
                else { ClaimsRefused++; SendClaimView(id, cur.Owner, asker, false, asker); }
            }
            else if (held && cur.Owner == asker)
            {
                _hostClaims.Remove(id);
                SendClaimView(id, Free, asker, true);
            }
        }

        private void HostClaimTick(float now)
        {
            if (_hostClaims.Count == 0) return;
            foreach (var id in new List<string>(_hostClaims.Keys))
            {
                var c = _hostClaims[id];
                if (now - c.At <= ClaimExpire) continue;
                _hostClaims.Remove(id);
                SendClaimView(id, Free, c.Owner, true);
                CoopMod.Log($"Structures: claim {id} of player {c.Owner} ran out (not renewed)");
            }
        }

        /// <summary>Host: tell everybody (or one player) who holds a claim now. Wire: kind, scene, key, owner (255 free), asker, granted.</summary>
        private void SendClaimView(string id, byte owner, byte asker, bool granted, byte to = Free)
        {
            var parts = id.Split(new[] { '|' }, 3);
            if (parts.Length < 3 || !byte.TryParse(parts[0], out var kind)) return;
            // the host's own view first
            if (to == Free || to == Net.LocalId) TakeClaimView(kind, parts[1], parts[2], owner, asker, granted);
            if (to == Net.LocalId) return;
            var w = Net.Begin(Msg.StructClaim);
            w.Put(kind); w.Put(parts[1]); w.Put(parts[2]); w.Put(owner); w.Put(asker); w.Put(granted);
            if (to == Free) Net.Send(w, DeliveryMethod.ReliableOrdered);
            else Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
        }

        private void OnClaim(byte from, NetDataReader r)
        {
            byte kind = r.GetByte(); string scene = r.GetString(); string key = r.GetString();
            if (Net.Mode == NetMode.Host)
            {
                bool want = r.GetByte() == 1;
                // (r1) an ask kept while the host loaded a region can be handed out after that player's "left": it would
                // hold the object for a player who is gone (95 s)
                if (want && !Net.Remotes.ContainsKey(from)) return;
                HostDecide(from, kind, scene, key, want);
                return;
            }
            byte owner = r.GetByte(); byte asker = r.GetByte(); bool granted = r.GetBool();
            TakeClaimView(kind, scene, key, owner, asker, granted);
        }

        private void TakeClaimView(byte kind, string scene, string key, byte owner, byte asker, bool granted)
        {
            string id = ClaimId(kind, scene, key);
            if (owner == Free) _claimView.Remove(id); else _claimView[id] = owner;
            if (asker != Net.LocalId || granted) return;
            // a friend got there first (both started within a moment): undo this game's start
            if (!_mine.TryGetValue(id, out var mine)) return;
            _mine.Remove(id);
            ClaimsLost++;
            var k = KindOf(kind); if (k != null) k.Blocked++;
            CoopMod.Hud(L.T($"{NameOf(owner)} bunu senden önce başlattı", $"{NameOf(owner)} started this before you"));
            try { mine.Lost?.Invoke(); } catch (Exception e) { CoopMod.Log("Structures: undoing a lost claim: " + e.Message); }
        }

        internal string ClaimsText()
        {
            var sb = new StringBuilder();
            foreach (var kv in _claimView) sb.Append(sb.Length > 0 ? "; " : "").Append(kv.Key).Append(" -> ").Append(kv.Value);
            if (Net.Mode == NetMode.Host) sb.Append(" | host table ").Append(_hostClaims.Count);
            sb.Append(" | mine ").Append(_mine.Count);
            return sb.ToString();
        }

        // =========================================================================================================
        // what the local player does, for the friends' view of their figure (WP1 owns the poses; it gets told here)
        // =========================================================================================================
        private void FeedActivity()
        {
            ActivityKind act = ActivityKind.None; byte arg = 0;
            switch (ControlMode())
            {
                case PlayerControlMode.PlaceDecal: act = ActivityKind.Spray; break;
                case PlayerControlMode.Climbing: act = ActivityKind.Climb; break;
                case PlayerControlMode.DeployRope: case PlayerControlMode.TakeRope: act = ActivityKind.Use; break;
                case PlayerControlMode.BigCarry: act = ActivityKind.Carry; break;
            }
            if (act == ActivityKind.None && _shelters.BuildingNow(true)) act = ActivityKind.Build;
            if (act == ActivityKind.None && _ice.FishingNow()) act = ActivityKind.Fish;
            if (act == ActivityKind.None) return;
            try { ActivityApi.SetLocal(act, arg, 1.0f); } catch { }
        }

        // =========================================================================================================
        // the kinds
        // =========================================================================================================
        internal enum Result { Done, Same, Retry, Busy, NotFound, Failed }

        internal abstract class Kind
        {
            public readonly byte Id; public readonly string Name;
            protected readonly StructureSync S;
            public int Sent, Got, Applied, Same, NotFound, Failed, Blocked, Expired;
            public string Last = "-";
            protected Kind(StructureSync s, byte id, string name) { S = s; Id = id; Name = name; }
            /// <summary>The region just settled here: remember how everything looks now (nothing is sent for it).</summary>
            public abstract void Snapshot(float now);
            /// <summary>The region was left: forget what was remembered.</summary>
            public abstract void Clear();
            /// <summary>Twice a second in a settled region of the shared world: tell the friends what this game's player changed.</summary>
            public abstract void Watch(float now, Vector3 me);
            /// <summary>Load a friend's change into this game's copy of the object (idempotent).</summary>
            public abstract Result Apply(Op op, NetDataReader r);
            /// <summary>How many objects of this kind this game has in the region (for the log).</summary>
            public abstract int CountHere();
            /// <summary>Test: the objects of this kind near the player, one per line, numbered.</summary>
            public abstract void List(StringBuilder sb, Vector3 me, float dist);
            /// <summary>Test: change one here as the player would (it is sent like the player's own change).</summary>
            public abstract TestHarness.Res Do(string target, string state, Vector3 me);
            /// <summary>Host catch-up for a friend who just arrived: send them every object's state (to = their id).</summary>
            public virtual int Resend(byte to) => 0;
            public string StateLine() => $"sent={Sent} got={Got} applied={Applied} same={Same} notfound={NotFound} failed={Failed} blocked={Blocked} expired={Expired} last={Last}";
        }

        /// <summary>Pick the n-th / nearest / guid-matching one of a list of (key, position) for the test commands.</summary>
        internal static int Pick<T>(List<(T Obj, string Key, Vector3 Pos)> list, string target, Vector3 me)
        {
            if (list.Count == 0) return -1;
            if (string.IsNullOrEmpty(target) || target == "nearest")
            {
                int best = -1; float bd = float.MaxValue;
                for (int i = 0; i < list.Count; i++) { float d = Vector3.Distance(list[i].Pos, me); if (d < bd) { bd = d; best = i; } }
                return best;
            }
            if (int.TryParse(target, NumberStyles.Integer, Inv, out var n)) return n >= 0 && n < list.Count ? n : -1;
            for (int i = 0; i < list.Count; i++) if (!string.IsNullOrEmpty(list[i].Key) && list[i].Key.StartsWith(target, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// <summary>Nearby first: objects sorted by distance from the player (the numbers "struct list" shows).</summary>
        internal static void SortByDistance<T>(List<(T Obj, string Key, Vector3 Pos)> list, Vector3 me)
            => list.Sort((a, b) => Vector3.Distance(a.Pos, me).CompareTo(Vector3.Distance(b.Pos, me)));

        // =========================================================================================================
        // test commands and state lines
        // =========================================================================================================
        private void RegisterTests()
        {
            TestHarness.Register("struct", Cmd);
            TestHarness.AddState("struct", () => $"ready={_ready} scene={_scene ?? "-"} queued={QueuedCount} retrying={_retry.Count} hooks={StructHooks.Ok}/{StructHooks.Tried} rolls_here={SnareKind.RollHere} claims_asked={ClaimsAsked} lost={ClaimsLost} refused={ClaimsRefused} global_sent={GlobalSent} global_applied={GlobalApplied}");
            foreach (var k in _kinds) { var kk = k; TestHarness.AddState("struct_" + kk.Name, () => kk.StateLine()); }
            TestHarness.AddState("struct_claims", ClaimsText);
        }

        private static readonly string[] KindWords = { "shelter", "rope", "ice", "lock", "snare", "cache", "spray", "travois", "noise" };

        // struct list [dist] | struct do <type> <nearest|n|guid> <state> | struct claims | struct auth | struct queue | struct resend
        private TestHarness.Res Cmd(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
            switch (sub)
            {
                case "claims": return TestHarness.Ok(ClaimsText());
                case "auth": return TestHarness.Ok($"rolls here: {LocalRollsHere()} (scene {_scene ?? "-"}, my id {Net.LocalId})");
                case "queue":
                {
                    var sb = new StringBuilder();
                    foreach (var kv in _queued) if (kv.Value.Count > 0) sb.Append(kv.Key).Append(':').Append(kv.Value.Count).Append(' ');
                    return TestHarness.Ok($"queued {QueuedCount} ({sb.ToString().Trim()}), retrying {_retry.Count}");
                }
            }
            if (!WorldSync.InGame()) return TestHarness.Fail("not in game");
            var pt = GameManager.GetPlayerTransform();
            if (pt == null) return TestHarness.Fail("no player");
            var me = pt.position;
            if (sub == "list")
            {
                float dist = a.Length > 1 && float.TryParse(a[1].Replace(',', '.'), NumberStyles.Float, Inv, out var dv) ? dv : 60f;
                var sb = new StringBuilder();
                foreach (var k in _kinds) { try { k.List(sb, me, dist); } catch (Exception e) { sb.Append(k.Name).Append(": ").Append(e.Message).Append(" | "); } }
                return TestHarness.Ok(sb.Length == 0 ? $"nothing within {F(dist, "0")} m" : sb.ToString().TrimEnd(' ', '|'));
            }
            if (sub == "resend")
            {
                if (Net.Mode != NetMode.Host) return TestHarness.Fail("host only");
                int n = 0;
                foreach (var id in new List<byte>(Net.Remotes.Keys)) foreach (var k in _kinds) n += k.Resend(id);
                return TestHarness.Ok($"sent {n} state(s)");
            }
            if (sub == "do")
            {
                if (a.Length < 4) return TestHarness.Fail("usage: struct do <shelter|rope|ice|lock|snare|cache|spray|travois|noise> <nearest|n|guid> <state>");
                string type = a[1].ToLowerInvariant();
                int ki = Array.IndexOf(KindWords, type);
                if (ki < 0) return TestHarness.Fail("unknown type " + type + " (shelter, rope, ice, lock, snare, cache, spray, travois, noise)");
                var why = TestHarness.GuardBlocked();
                if (why != null) return TestHarness.Fail(why + " (guard off skips this check)");
                return _kinds[ki].Do(a[2].ToLowerInvariant(), a[3].ToLowerInvariant(), me);
            }
            return TestHarness.Fail("usage: struct list [dist] | struct do <type> <nearest|n|guid> <state> | struct claims | struct auth | struct queue | struct resend");
        }
    }
}
