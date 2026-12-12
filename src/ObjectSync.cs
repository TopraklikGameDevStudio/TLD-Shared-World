using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Broken-down objects (chairs, crates, branches, curtains, cardboard ...) and harvestable plants (rose hips,
    /// cattails, mushrooms, birch bark, old man's beard, burdock, acorns ...) are the same for everybody (0.15).
    ///
    /// What the game does (2.55 and 2.60 alike): BreakDown.PerformInteraction opens Panel_BreakDown; its job ends in
    /// BreakDown.DoBreakDown(true), which makes the materials and switches the object off. A region that is read from
    /// the save calls DoBreakDown(false): switched off, nothing made. A plant is harvested at the end of its hold
    /// (HarvestableInteraction, a timed hold) by Harvestable.Harvest(): m_Harvested, m_RefreshTime (when it grows
    /// back), the plant switched off; the item is often shown in the inspect view first, where "put back" undoes it.
    /// Both states live in the REGION's save entry (SceneSaveGameFormat.m_BreakDownObjectsSerialized /
    /// m_HarvestablesSerialized), never in the global save, so the region hand-over carries them to a player who
    /// walks in later. What was missing: two players in the same place at once, and two players on the same thing.
    ///
    /// How it works here:
    ///  - Claims (the host decides from ids alone, first come first served): the moment the break-down panel opens on
    ///    an object, or the hold on a plant begins, the host is asked. Refused: the friend's name on the HUD, the
    ///    game's "no" sound, the panel closed with the game's own Cancel (a plant's hold ended). What this game
    ///    already knows to be a friend's never even opens. A claim ends when the job is done or cancelled, when the
    ///    holder changes place or leaves, or after ClaimTimeout seconds without news. No answer in AnswerWait: go on.
    ///  - Done: the other games put their copy into the same state the way the game does when it reads a save
    ///    (DoBreakDown(false), Harvestable.Deserialize): no materials, no tool wear, no sound of its own, saved as done.
    ///    A harvest is told only once its inspect view has closed with the item taken (put back = nothing happened).
    ///  - Every finished job is remembered per place for the session (the "ledger", on the host and on every game that
    ///    heard it): applied when a player gets there, sent to a friend who asks on arriving or after joining, and the
    ///    host refuses a claim on something already done. That covers a region hand-over that was off, too slow, or
    ///    brought an older copy, and objects the game puts back when it reloads a place.
    ///  - Objects are matched by the game's object guid near the same place, else by name and place (the game keeps
    ///    both in its own save for the same reason; a guid can repeat when a prefab is placed twice).
    ///  - A friend's work is heard at the object (the game's own break-down / harvest sound).
    /// Nothing here runs outside a shared world, and nothing is ever undone here, only done.
    /// </summary>
    internal static partial class ObjectSync
    {
        internal const byte KBreak = 1, KPlant = 2;
        private const byte OpHold = 1, OpRelease = 2, OpWork = 3;          // Msg.ObjClaim
        private const byte VYours = 1, VTaken = 2, VGone = 3;              // Msg.ObjClaimAnswer
        private const byte StPending = 0, StYours = 1, StRefused = 2;      // the local player's job
        // Msg.ObjDone flags: 1 the doer's object was switched off, 2 sent again by the host to one player whose copy
        // still had it whole (applied even when that player did it), 4 the plant never grows back
        private const byte FHidden = 1, FAgain = 2, FNoRegrow = 4;
        private const byte ListAsk = 0, ListPart = 1;                      // Msg.ObjList

        private const float ClaimTimeout = 10f;   // host: a claim not renewed for this long is free again (real seconds)
        private const float KeepEvery = 3f;       // holder: renew the claim this often
        private const float AnswerWait = 1.5f;    // client: no answer from the host after this long = go on (logged, counted)
        private const float RefuseMemory = 2.5f;  // a refusal is remembered this long (holding the button down again asks nothing)
        private const float GuidDist = 3f;        // metres: the same guid farther away than this is another copy of a prefab
        private const float MatchDist = 0.25f;    // metres: no common guid: the same object by name and place
        private const float TightDist = 0.05f;    // metres: two different guids (made at run time in each game) are one object only this close
        private const float ReadyAfter = 5f;      // seconds after a change of place before the ledger is applied (after ItemSync's 4)
        private const float HearDist = 40f;       // metres: a friend's work is heard up to here
        private const float InspectGrace = 0.4f;  // seconds without the inspect view before a harvest counts as taken (a second item opens it again)
        private const float PlantSoundMax = 4f;   // seconds: a friend's harvest sound never lasts longer (a hold takes a few seconds)
        private const int MaxPerScene = 3000, ListChunk = 100;

        private static CoopMod _mod;
        private static Network _net;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>True while this module itself changes an object because of a friend: its own hooks stay quiet.</summary>
        internal static bool Applying;
        private static bool _live;                 // a shared world is being played here right now (set by the tick, read by the hooks first)
        private static string _scene;
        private static bool _ready, _asked;
        private static float _readyAt, _next10, _nextSweep, _nextFriends;

        // ---------------- identity ----------------
        internal struct Ref
        {
            public byte Kind; public string Guid, Name; public Vector3 Pos;
            public void Write(NetDataWriter w) { w.Put(Kind); w.Put(Guid ?? ""); w.Put(Name ?? ""); w.Put(Pos.x); w.Put(Pos.y); w.Put(Pos.z); }
            public static Ref Read(NetDataReader r) => new() { Kind = r.GetByte(), Guid = r.GetString(), Name = r.GetString(), Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()) };
            /// <summary>One word naming the object in logs and test commands: its guid, else name@x;y;z.</summary>
            public string Key => !string.IsNullOrEmpty(Guid) ? Guid
                : (Name ?? "?").Replace(' ', '_') + "@" + Pos.x.ToString("0.0", Inv) + ";" + Pos.y.ToString("0.0", Inv) + ";" + Pos.z.ToString("0.0", Inv);
        }

        private static string KindName(byte k) => k == KBreak ? "breakdown" : k == KPlant ? "plant" : "kind" + k;

        private static bool SameName(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == "?" || b == "?") return true;
            return a == b || ItemSync.PrefabName2(a) == ItemSync.PrefabName2(b);
        }

        /// <summary>
        /// Do two references name the same object? The same guid near the same place (a guid can repeat when one
        /// prefab is placed twice), else the same name at the same place: within MatchDist, or TightDist when both
        /// have different guids (an object made at run time gets a new guid in each game).
        /// </summary>
        private static bool Same(in Ref a, in Ref b)
        {
            if (a.Kind != b.Kind) return false;
            float d2 = (a.Pos - b.Pos).sqrMagnitude;
            bool ga = !string.IsNullOrEmpty(a.Guid), gb = !string.IsNullOrEmpty(b.Guid);
            if (ga && gb && a.Guid == b.Guid) return d2 <= GuidDist * GuidDist;
            float lim = ga && gb ? TightDist : MatchDist;
            return d2 <= lim * lim && SameName(a.Name, b.Name);
        }

        private static Ref RefOf(byte kind, GameObject go)
        {
            var r = new Ref { Kind = kind, Guid = "", Name = "?" };
            try { r.Guid = ItemSync.GuidOf(go) ?? ""; } catch { }
            try { r.Name = go.name ?? "?"; if (r.Name.Length > 80) r.Name = r.Name.Substring(0, 80); } catch { }
            try { r.Pos = go.transform.position; } catch { }
            return r;
        }

        /// <summary>Every object of that kind the game knows in the loaded scene (broken / harvested ones too: they stay in its lists, switched off).</summary>
        private static List<GameObject> All(byte kind)
        {
            var res = new List<GameObject>();
            try
            {
                if (kind == KBreak)
                {
                    var l = BreakDown.m_BreakDownObjects;
                    if (l != null) for (int i = 0; i < l.Count; i++) { try { var b = l[i]; if (b != null) res.Add(b.gameObject); } catch { } }
                }
                else
                {
                    var l = HarvestableManager.m_Harvestables;
                    if (l != null) for (int i = 0; i < l.Count; i++) { try { var h = l[i]; if (h != null) res.Add(h.gameObject); } catch { } }
                }
            }
            catch (Exception e) { Fault("list" + kind, $"Objects: the game's list of {KindName(kind)} objects could not be read: {e.Message}"); }
            return res;
        }

        /// <summary>What one look at an object costs (its guid is a call into the game): made once for a batch of finds.</summary>
        private struct Cand { public GameObject Go; public string Guid, Name; public Vector3 Pos; }

        private static List<Cand> Candidates(byte kind)
        {
            var res = new List<Cand>();
            foreach (var go in All(kind))
            {
                try { res.Add(new Cand { Go = go, Guid = ItemSync.GuidOf(go) ?? "", Name = go.name ?? "", Pos = go.transform.position }); } catch { }
            }
            return res;
        }

        /// <summary>This game's copy of the object: the nearest with the same guid, else the nearest of the same name at that place.</summary>
        private static GameObject Find(in Ref r, List<Cand> cands, out float nearest)
        {
            nearest = -1f;
            GameObject byGuid = null, byPlace = null;
            float dGuid = GuidDist * GuidDist, dPlace = float.MaxValue, dMin = float.MaxValue;
            bool rg = !string.IsNullOrEmpty(r.Guid);
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                float d = (c.Pos - r.Pos).sqrMagnitude;
                if (d < dMin) dMin = d;
                bool cg = c.Guid.Length > 0;
                if (rg && cg && c.Guid == r.Guid) { if (d <= dGuid) { dGuid = d; byGuid = c.Go; } continue; }
                float lim = rg && cg ? TightDist : MatchDist;
                if (d <= lim * lim && d < dPlace && SameName(r.Name, c.Name)) { dPlace = d; byPlace = c.Go; }
            }
            if (dMin < float.MaxValue) nearest = Mathf.Sqrt(dMin);
            return byGuid != null ? byGuid : byPlace;
        }

        private static bool IsDone(byte kind, GameObject go)
        {
            if (kind == KBreak) return !go.activeSelf;
            var h = go.GetComponent<Harvestable>();
            return h == null || h.m_Harvested;
        }

        // ---------------- what has been done, per place ----------------
        private sealed class Entry
        {
            public Ref R; public byte By, Flags; public float Refresh, Hours, RealAt;
            public bool SaidMissing;
        }
        private static readonly Dictionary<string, List<Entry>> _ledger = new();

        private static Entry FindLedger(string scene, in Ref r)
        {
            if (scene == null || !_ledger.TryGetValue(scene, out var list)) return null;
            for (int i = list.Count - 1; i >= 0; i--) if (Same(list[i].R, r)) return list[i];
            return null;
        }

        private static void AddLedger(string scene, Entry e)
        {
            scene ??= "";
            if (!_ledger.TryGetValue(scene, out var list)) _ledger[scene] = list = new List<Entry>();
            for (int i = list.Count - 1; i >= 0; i--) if (Same(list[i].R, e.R)) list.RemoveAt(i);
            list.Add(e);
            if (list.Count > MaxPerScene) list.RemoveAt(0);
        }

        private static void DropLedger(string scene, Entry e)
        {
            if (scene != null && _ledger.TryGetValue(scene, out var list)) list.Remove(e);
        }

        private static int LedgerCount(bool elsewhere)
        {
            int n = 0;
            foreach (var kv in _ledger) if (!elsewhere || kv.Key != _scene) n += kv.Value.Count;
            return n;
        }

        /// <summary>
        /// Has the plant grown back by now (by the game's clock)? Broken-down objects never come back. The game's
        /// "grows back at" is a point on its clock; should it ever be a length instead, it is smaller than the clock.
        /// </summary>
        private static bool Regrown(Entry e)
        {
            if (e.R.Kind != KPlant || e.Refresh <= 0f || (e.Flags & FNoRegrow) != 0) return false;
            float nowH;
            try { nowH = GameManager.GetUniStorm().GetElapsedHours(); } catch { return false; }
            float dur = e.Refresh > e.Hours ? e.Refresh - e.Hours : e.Refresh;
            return nowH - e.Hours >= dur - 0.01f;
        }

        // ---------------- host: who is at what ----------------
        private sealed class Claim { public byte By; public string Scene; public Ref R; public float At; }
        private static readonly List<Claim> _claims = new();

        // ---------------- every game: what the friends are at (for the sound, the quick refusal and the state lines) ----------------
        private sealed class Friend { public string Scene; public Ref R; public bool Working; public float At; public uint Playing; public float PlayingSince; public bool PlayingPlant; }
        private static readonly Dictionary<byte, Friend> _friends = new();
        private static readonly List<(uint Id, float StopAt)> _oneShots = new();

        // ---------------- the local player's job ----------------
        private sealed class Job
        {
            public byte Kind, State, Holder; public string Scene; public Ref R; public int Iid; public ushort No;
            public BreakDown Bd; public Harvestable Plant; public HarvestableInteraction Hold;
            public float AskedAt, KeepAt, WorkAt, CancelAt, HoldEndedAt = -1f, TestUntil;
            public bool Working, WasBreaking, Done, Gone, Test, SaidStuck; public int CancelTries;
        }
        private static Job _job;
        private static ushort _no;
        private static readonly HashSet<int> _remoteDone = new();   // objects of this place a friend's job switched off here
        private static readonly HashSet<int> _sentDone = new();     // objects of this place whose completion this game has told
        private static int _refusedIid; private static float _refusedAt = -100f; private static byte _refusedBy; private static bool _refusedGone;
        private static int _hudIid; private static float _hudAt = -100f;
        private static bool _skipBreak, _skipHarvest, _harvestWas;
        private static readonly List<(string Scene, Entry E)> _applySoon = new();   // our copy missed a finished job: fixed in the next tick
        private static readonly List<(GameObject Go, float At)> _forceOff = new();  // applied break-downs the game left on: switched off at At

        // a harvest waits here until its inspect view is closed: taken = done, put back = nothing happened
        // (id and reference are taken at the harvest: a plant the game destroys cannot be asked afterwards)
        private sealed class Picked { public Harvestable H; public GameObject Go; public int Iid; public Ref R; public float At, FreeSince = -1f; }
        private static readonly List<Picked> _picked = new();

        // ---------------- counters for the state dump ----------------
        private static int _hooksOk, _hooksWanted;
        private static readonly int[] Sent = new int[3], AppliedN = new int[3];
        private static int Already, NotFound, Old, Forced, ByHand, Errors, Asked, Granted, Refused, QuickRefused, NoAnswer, HostGranted, HostRefused,
            Guarded, CloseCalls, ListsGot, ListsSent, Sounds, PutBack, Fixed, SaveChecks, SaveMissing;
        private static int _missLogs;
        private static bool _saveCheckedBreak, _saveCheckedPlant;
        private static string Last = "-";
        private static readonly HashSet<string> _said = new();
        private static void Once(string key, string line) { if (_said.Add(key)) CoopMod.Log(line + " (said once)"); }
        private static void Fault(string key, string line) { Errors++; Once(key, line); }
        private static float Now => Time.realtimeSinceStartup;

        // =====================================================================================================
        internal static void Install(CoopMod mod)
        {
            _mod = mod; _net = mod.Net;
            _net.OnMessage += OnMessage;
            _net.OnRemoteLeft += OnRemoteLeft;
            _net.OnStopped += () =>
            {
                _ledger.Clear(); _claims.Clear(); StopAllSounds(); _friends.Clear(); _applySoon.Clear(); _picked.Clear(); _forceOff.Clear();
                _job = null; _live = false; _scene = null; _ready = false; _asked = false; _remoteDone.Clear(); _sentDone.Clear();
                _saveCheckedBreak = _saveCheckedPlant = false;
            };
            CoopEvents.PlayerInWorld += OnPlayerInWorld;

            var h = mod.HarmonyInstance;
            Hook(h, typeof(BreakDown), nameof(BreakDown.PerformInteraction), Type.EmptyTypes, nameof(BreakPerformPre), nameof(BreakPerformPost));
            Hook(h, typeof(BreakDown), nameof(BreakDown.DoBreakDown), new[] { typeof(bool) }, nameof(DoBreakDownPre), nameof(DoBreakDownPost));
            Hook(h, typeof(Panel_BreakDown), nameof(Panel_BreakDown.OnBreakDown), Type.EmptyTypes, nameof(OnBreakDownPre), null);
            Hook(h, typeof(HarvestableInteraction), nameof(HarvestableInteraction.PerformHold), Type.EmptyTypes, nameof(PerformHoldPre), null);
            Hook(h, typeof(HarvestableInteraction), nameof(HarvestableInteraction.BeginHold), Type.EmptyTypes, null, nameof(BeginHoldPost));
            Hook(h, typeof(HarvestableInteraction), nameof(HarvestableInteraction.EndHold), Type.EmptyTypes, null, nameof(EndHoldPost));
            Hook(h, typeof(Harvestable), nameof(Harvestable.Harvest), Type.EmptyTypes, nameof(HarvestPre), nameof(HarvestPost));
            CoopMod.Log($"Objects: {_hooksOk} of {_hooksWanted} hooks in place (broken-down objects and plants are shared; claims by the host)");

            CoopMod.AddTick("Objects", Tick);
            InstallTests();
        }

        private static void Hook(HarmonyLib.Harmony h, Type t, string name, Type[] args, string prefix, string postfix)
        {
            _hooksWanted++;
            try
            {
                var m = AccessTools.Method(t, name, args);
                if (m == null) { CoopMod.Log($"Objects: {t.Name}.{name} not found in this game version: that part is off"); return; }
                HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(typeof(ObjectSync), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(ObjectSync), postfix) : null);
                _hooksOk++;
            }
            catch (Exception e) { CoopMod.Log($"Objects: could not hook {t.Name}.{name}: {e.Message}"); }
        }

        private static bool LiveNow()
        {
            try { return _net.Mode != NetMode.Off && _net.IsConnected && _mod.Items != null && _mod.Items.SharedWorld; }
            catch { return false; }
        }

        // ---------------- hooks (each starts with one flag test: nothing happens outside a shared world) ----------------
        // Skips the game's code (the panel never opens) only when this game already knows the object is a friend's or
        // done: the cleanest refusal there is, no panel to close afterwards (bug 20: never a stuck panel).
        internal static bool BreakPerformPre(BreakDown __instance, ref bool __result)
        {
            if (!_live || Applying) return true;
            try
            {
                var go = __instance.gameObject;
                var r = RefOf(KBreak, go);
                byte v = KnownVerdict(_scene, r, out byte holder, out var gone);
                if (v == VYours) return true;
                QuickRefuse(KBreak, go.GetInstanceID(), r, v, holder, gone);
                __result = false;
                return false;
            }
            catch (Exception e) { Fault("h0", "Objects: break-down check: " + e.Message); return true; }
        }

        // The panel has just been opened on this object: ask for it at once (the 10 Hz look in the tick would find it too).
        internal static void BreakPerformPost(BreakDown __instance)
        {
            if (!_live || Applying) return;
            // (integration) this object's work sound is played at the object on the friends' games (from the claim messages):
            // the body-sound relay (wp14) must not send it a second time from the doer's hands
            try { BodySounds.Claim(__instance.m_BreakDownAudio); } catch { }
            try { if (PanelOn(__instance, out _)) LocalStart(KBreak, __instance, null, null); }
            catch (Exception e) { Fault("h1", "Objects: break-down start: " + e.Message); }
        }

        // Skips the game's code in two cases only, both to keep materials from being made twice: a friend's job has
        // already taken this object apart here, or the host gave it to a friend and our own job could not be stopped.
        internal static bool DoBreakDownPre(BreakDown __instance, bool __0)
        {
            _skipBreak = false;
            if (!__0 || !_live || Applying) return true;
            try
            {
                int iid = __instance.gameObject.GetInstanceID();
                var j = _job;
                bool friendDid = _remoteDone.Contains(iid);
                if (friendDid || (j != null && j.Kind == KBreak && j.Iid == iid && j.State == StRefused))
                {
                    _skipBreak = true; Guarded++;
                    CoopMod.Log($"Objects: a break-down that a friend {(friendDid ? "already finished" : "holds")} completed here too: no materials made");
                    return false;
                }
            }
            catch { }
            return true;
        }

        internal static void DoBreakDownPost(BreakDown __instance, bool __0)
        {
            if (!__0 || !_live || Applying) return;
            if (_skipBreak) { _skipBreak = false; return; }
            try { LocalDone(KBreak, __instance.gameObject, 0f, false); }
            catch (Exception e) { Fault("h2", "Objects: break-down done: " + e.Message); }
        }

        // The job's start button: not while the host has given the object to a friend (the panel is being closed anyway).
        internal static bool OnBreakDownPre(Panel_BreakDown __instance)
        {
            if (!_live) return true;
            try
            {
                var cur = __instance.m_BreakDown;
                if (cur == null) return true;
                int iid = cur.gameObject.GetInstanceID();
                var j = _job;
                bool refused = j != null && j.Kind == KBreak && j.Iid == iid && j.State == StRefused;
                if (!refused && !_remoteDone.Contains(iid)) return true;
                Guarded++;
                if (refused) SayRefused(KBreak, iid, j.Holder, j.Gone, j.Test);
                return false;
            }
            catch { }
            return true;
        }

        // Skips the game's code (the hold never begins) only when this game already knows the plant is a friend's or
        // done, or the host has just refused it: no hold to end afterwards.
        internal static bool PerformHoldPre(HarvestableInteraction __instance, ref bool __result)
        {
            if (!_live || Applying) return true;
            try
            {
                var h = __instance.m_Harvestable;
                if (h == null) return true;
                try { BodySounds.Claim(h.m_HarvestAudio); } catch { } // (integration) see BreakPerformPost: played at the plant by wp3
                var go = h.gameObject;
                int iid = go.GetInstanceID();
                if (iid == _refusedIid && Now - _refusedAt < RefuseMemory)
                {
                    Guarded++; SayRefused(KPlant, iid, _refusedBy, _refusedGone, false);
                    __result = false;
                    return false;
                }
                var r = RefOf(KPlant, go);
                byte v = KnownVerdict(_scene, r, out byte holder, out var gone);
                if (v == VYours) return true;
                QuickRefuse(KPlant, iid, r, v, holder, gone);
                __result = false;
                return false;
            }
            catch (Exception e) { Fault("h5", "Objects: plant check: " + e.Message); return true; }
        }

        internal static void BeginHoldPost(HarvestableInteraction __instance)
        {
            if (!_live || Applying) return;
            try { var h = __instance.m_Harvestable; if (h != null) LocalStart(KPlant, null, h, __instance); }
            catch (Exception e) { Fault("h3", "Objects: plant hold start: " + e.Message); }
        }

        internal static void EndHoldPost(HarvestableInteraction __instance)
        {
            if (!_live) return;
            var j = _job;
            // the tick decides a moment later whether the hold ended with a harvest or was let go
            if (j != null && j.Kind == KPlant && !j.Test && j.HoldEndedAt < 0f) j.HoldEndedAt = Now;
        }

        // Skips the game's code only when the host gave this plant to a friend, or a friend has just harvested it here.
        internal static bool HarvestPre(Harvestable __instance)
        {
            _skipHarvest = false; _harvestWas = false;
            if (!_live || Applying) return true;
            try
            {
                _harvestWas = __instance.m_Harvested;
                int iid = __instance.gameObject.GetInstanceID();
                var j = _job;
                bool mine = j != null && j.Kind == KPlant && j.Iid == iid;
                bool refused = (mine && j.State == StRefused) || (iid == _refusedIid && Now - _refusedAt < RefuseMemory);
                if (refused || _remoteDone.Contains(iid))
                {
                    _skipHarvest = true; Guarded++;
                    if (mine) SayRefused(KPlant, iid, j.Holder, j.Gone, j.Test);
                    return false;
                }
                if (mine && j.State == StPending) { NoAnswer++; CoopMod.Log($"Objects: harvested {j.R.Key} before the host answered (allowed)"); }
            }
            catch { }
            return true;
        }

        internal static void HarvestPost(Harvestable __instance)
        {
            if (!_live || Applying) return;
            if (_skipHarvest) { _skipHarvest = false; return; }
            try
            {
                if (_harvestWas || !__instance.m_Harvested) return;
                Watch(__instance, Now);
            }
            catch (Exception e) { Fault("h4", "Objects: plant harvested: " + e.Message); }
        }

        // ---------------- the break-down panel ----------------
        private static Panel_BreakDown Panel()
        {
            try { return InterfaceManager.GetPanel<Panel_BreakDown>(); } catch { return null; }
        }

        /// <summary>Is the break-down panel open on this object (and is its job running)?</summary>
        private static bool PanelOn(BreakDown bd, out bool breaking)
        {
            breaking = false;
            try
            {
                var p = Panel();
                if (p == null || !p.IsEnabled()) return false;
                var cur = p.m_BreakDown;
                if (cur == null || bd == null || cur.Pointer != bd.Pointer) return false;
                try { breaking = p.IsBreakingDown(); } catch { }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Close the panel if it is open on this object, the way the player would: the game's own Cancel (it stops a
        /// running job, gives the clock back and leaves the screen). Called again by the tick until the panel is gone;
        /// only an idle panel that Cancel did not close is left through ExitInterface, and at last switched off.
        /// </summary>
        private static bool ClosePanelOn(BreakDown bd, int attempt)
        {
            try
            {
                if (!PanelOn(bd, out bool breaking)) return false;
                var p = Panel();
                if (attempt <= 3 || breaking) p.OnCancel();
                else if (attempt <= 5) p.ExitInterface();
                else p.Enable(false);
                CloseCalls++;
                return true;
            }
            catch (Exception e) { Fault("close", "Objects: closing the break-down panel: " + e.Message); return false; }
        }

        // ---------------- the inspect view after a harvest ----------------
        private static bool InspectingPlant()
        {
            try
            {
                var pm = GameManager.GetPlayerManagerComponent();
                return pm != null && pm.m_InspectingFromHarvestable && pm.IsInspectModeActive();
            }
            catch { return false; }
        }

        private static void Watch(Harvestable h, float now)
        {
            var go = h.gameObject;
            int iid = go.GetInstanceID();
            var j = _job;
            Watch(h, go, iid, j != null && j.Kind == KPlant && j.Iid == iid ? j.R : RefOf(KPlant, go), now);
        }

        private static void Watch(Harvestable h, GameObject go, int iid, Ref r, float now)
        {
            foreach (var p in _picked) if (p.Iid == iid) return;
            _picked.Add(new Picked { H = h, Go = go, Iid = iid, R = r, At = now });
        }

        private static bool Watching(int iid)
        {
            foreach (var p in _picked) if (p.Iid == iid) return true;
            return false;
        }

        /// <summary>A harvest is told once its inspect view has been closed for a moment: still harvested = taken, else put back.</summary>
        private static void PickedTick(float now)
        {
            if (_picked.Count == 0) return;
            bool viewing = InspectingPlant();
            for (int i = _picked.Count - 1; i >= 0; i--)
            {
                var p = _picked[i];
                if (viewing && now - p.At < 300f) { p.FreeSince = -1f; continue; }
                if (p.FreeSince < 0f) { p.FreeSince = now; continue; }
                if (now - p.FreeSince < InspectGrace) continue;
                _picked.RemoveAt(i);
                // destroyed by the game (a plant that goes away for good when picked) = taken; its C# fields can still be read
                bool destroyed = false, still = false, noRegrow = false, hidden = false; float refresh = 0f;
                try { destroyed = p.H == null || p.Go == null; } catch { destroyed = true; }
                try
                {
                    still = destroyed || p.H.m_Harvested;
                    if (still)
                    {
                        refresh = p.H.m_RefreshTime;
                        noRegrow = p.H.m_RefreshHoursMax <= 0f && p.H.m_RefreshHoursMin <= 0f;
                        hidden = destroyed || p.H.m_DestroyObjectOnHarvest || !p.Go.activeSelf;
                    }
                }
                catch { hidden = true; }
                if (still) { try { Done(KPlant, p.Iid, p.R, hidden, refresh, noRegrow); } catch (Exception e) { Fault("pdone", "Objects: telling a harvest: " + e.Message); } continue; }
                PutBack++;
                Last = $"plant put back (iid {p.Iid}): nothing to tell";
                CoopMod.Log("Objects: a harvested plant was put back from the inspect view: nothing to tell, the claim is let go");
                var j = _job;
                if (j != null && j.Kind == KPlant && j.Iid == p.Iid) EndJob("put back");
            }
        }

        // ---------------- local job ----------------
        private static void LocalStart(byte kind, BreakDown bd, Harvestable plant, HarvestableInteraction hold, bool test = false, float testSeconds = 0f)
        {
            var go = kind == KBreak ? bd.gameObject : plant.gameObject;
            int iid = go.GetInstanceID();
            float now = Now;
            var j = _job;
            if (j != null)
            {
                if (j.Kind == kind && j.Iid == iid && !test && !j.Test)
                {
                    j.HoldEndedAt = -1f; if (hold != null) j.Hold = hold;
                    return;
                }
                EndJob("another object");
            }
            j = new Job
            {
                Kind = kind, Scene = _scene ?? CoopMod.CurrentScene() ?? "", R = RefOf(kind, go), Iid = iid, No = ++_no,
                Bd = bd, Plant = plant, Hold = hold, AskedAt = now, KeepAt = now, Test = test, TestUntil = now + testSeconds,
            };
            _job = j;
            Asked++;
            // held down again right after a refusal: the answer is still the same, do not ask and do not say it again
            if (!test && iid == _refusedIid && now - _refusedAt < RefuseMemory)
            {
                j.State = StRefused; j.Holder = _refusedBy; j.Gone = _refusedGone;
                return;
            }
            if (_net.Mode == NetMode.Host)
            {
                byte v = HostAsk(_net.LocalId, j.Scene, j.R, out byte holder, out var gone);
                if (v == VYours) Relay(_net.LocalId, OpHold, j.No, j.Scene, j.R, 255);
                else if (gone != null && !test) _applySoon.Add((j.Scene, gone));
                Verdict(j, v, holder);
                return;
            }
            // what this game already knows answers at once (a friend is at it, or it is done and our copy missed that);
            // a test claim always asks the host: that is what it tests
            if (!test)
            {
                byte kv = KnownVerdict(j.Scene, j.R, out byte kh, out var kg);
                if (kv != VYours) { QuickRefused++; if (kg != null) _applySoon.Add((j.Scene, kg)); Verdict(j, kv, kh); return; }
            }
            SendClaim(OpHold, j);
        }

        private static void SendClaim(byte op, Job j)
        {
            try
            {
                var w = _net.Begin(Msg.ObjClaim);
                w.Put(_net.LocalId); w.Put(op); w.Put(j.No); w.Put(j.Scene ?? ""); j.R.Write(w);
                _net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Fault("send", "Objects: sending a claim: " + e.Message); }
        }

        /// <summary>Tell the others what the local player is at now (hold / work / release); on the host this is also the claim table's news.</summary>
        private static void Note(byte op, Job j)
        {
            if (_net.Mode == NetMode.Host)
            {
                if (op == OpRelease) { if (HostRelease(_net.LocalId, j.Scene, j.R)) Relay(_net.LocalId, op, j.No, j.Scene, j.R, 255); return; }
                byte v = HostAsk(_net.LocalId, j.Scene, j.R, out byte holder, out var gone);
                if (v == VYours) Relay(_net.LocalId, op, j.No, j.Scene, j.R, 255);
                else { if (gone != null && !j.Test) _applySoon.Add((j.Scene, gone)); Verdict(j, v, holder); }
                return;
            }
            SendClaim(op, j);
        }

        private static void Keep(Job j, float now)
        {
            if (j.State == StRefused || now - j.KeepAt <= KeepEvery) return;
            j.KeepAt = now;
            Note(j.Working ? OpWork : OpHold, j);
        }

        private static void Verdict(Job j, byte v, byte holder)
        {
            // a refusal stands for the job's whole life: an answer still on its way (or a friend's finished job seen
            // meanwhile) never makes it ours again; the player simply tries again
            if (v == VYours) { if (j.State == StPending) { j.State = StYours; Granted++; Last = $"{KindName(j.Kind)} {j.R.Key} is ours"; } return; }
            bool first = j.State != StRefused;
            j.State = StRefused; j.Holder = holder; j.Gone = v == VGone;
            _refusedIid = j.Iid; _refusedAt = Now; _refusedBy = holder; _refusedGone = j.Gone;
            if (!first) return;
            Refused++;
            Last = $"{KindName(j.Kind)} {j.R.Key} refused: {(j.Gone ? "already done by" : "held by")} player {holder}";
            CoopMod.Log("Objects: " + Last);
            SayRefused(j.Kind, j.Iid, holder, j.Gone, j.Test);
            Enforce(j);
        }

        /// <summary>A refusal before anything opened (the prefix hooks): remembered, said, and our copy fixed if it missed a finished job.</summary>
        private static void QuickRefuse(byte kind, int iid, in Ref r, byte v, byte holder, Entry gone)
        {
            QuickRefused++; Refused++;
            _refusedIid = iid; _refusedAt = Now; _refusedBy = holder; _refusedGone = v == VGone;
            Last = $"{KindName(kind)} {r.Key} refused before it opened: {(v == VGone ? "already done by" : "held by")} player {holder}";
            CoopMod.Log("Objects: " + Last);
            SayRefused(kind, iid, holder, v == VGone, false);
            if (gone != null) _applySoon.Add((_scene, gone)); // after the game's call is over, not inside it
        }

        private static string NameOf(byte id)
        {
            try { if (_net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrWhiteSpace(r.Name) && r.Name != "?") return r.Name; } catch { }
            return null;
        }

        private static void SayRefused(byte kind, int iid, byte holder, bool gone, bool test)
        {
            float now = Now;
            if (test || (_hudIid == iid && now - _hudAt < 3f)) return;
            _hudIid = iid; _hudAt = now;
            bool self = holder == _net.LocalId;
            string n = self ? null : NameOf(holder);
            string tr, en;
            if (kind == KBreak)
            {
                if (gone && self) { tr = "Bu zaten parçalandı"; en = "This has already been broken down"; }
                else if (gone) { tr = n != null ? $"{n} bunu zaten parçaladı" : "Arkadaşın bunu zaten parçaladı"; en = n != null ? $"{n} has already broken this down" : "Your friend has already broken this down"; }
                else { tr = n != null ? $"{n} bunu parçalıyor" : "Arkadaşın bunu parçalıyor"; en = n != null ? $"{n} is breaking this down" : "Your friend is breaking this down"; }
            }
            else
            {
                if (gone && self) { tr = "Bu zaten toplandı"; en = "This has already been harvested"; }
                else if (gone) { tr = n != null ? $"{n} bunu zaten topladı" : "Arkadaşın bunu zaten topladı"; en = n != null ? $"{n} has already harvested this" : "Your friend has already harvested this"; }
                else { tr = n != null ? $"{n} bunu topluyor" : "Arkadaşın bunu topluyor"; en = n != null ? $"{n} is harvesting this" : "Your friend is harvesting this"; }
            }
            CoopMod.Hud(L.T(tr, en));
            try { GameAudioManager.PlayGUIError(); } catch (Exception e) { Once("guierr", "Objects: the game's \"no\" sound: " + e.Message); }
        }

        /// <summary>Stop a refused job: close the panel (again and again until it is gone), end the hold on a plant.</summary>
        private static void Enforce(Job j)
        {
            if (j.Test) return;
            j.CancelAt = Now; j.CancelTries++;
            if (j.Kind == KBreak)
            {
                if (j.CancelTries <= 6) { if (ClosePanelOn(j.Bd, j.CancelTries)) CoopMod.Log($"Objects: closing the break-down panel on {j.R.Key} (try {j.CancelTries})"); }
                else if (!j.SaidStuck) { j.SaidStuck = true; CoopMod.Log($"Objects: the break-down panel on {j.R.Key} is still open after {j.CancelTries - 1} tries; its job will make no materials"); }
            }
            else if (j.CancelTries <= 3)
            {
                // the harvest at the end of a hold that could not be ended makes nothing (HarvestPre)
                try { if (j.Hold != null && j.Hold.m_IsHoldActive) j.Hold.CancelHold(); }
                catch (Exception e) { Fault("cancelhold", "Objects: ending the hold on a plant: " + e.Message); }
            }
        }

        private static void EndJob(string why)
        {
            var j = _job; _job = null;
            if (j == null) return;
            try { if (!j.Done && j.State != StRefused && _net.IsConnected) Note(OpRelease, j); }
            catch (Exception e) { Fault("release", "Objects: releasing a claim: " + e.Message); }
            if (why != null && !j.Done && j.State != StRefused) Last = $"{KindName(j.Kind)} {j.R.Key} let go ({why})";
        }

        /// <summary>The local player's job on this (live) object is complete: tell everybody, remember it.</summary>
        private static void LocalDone(byte kind, GameObject go, float refresh, bool noRegrow)
        {
            int iid = go.GetInstanceID();
            bool hidden = false;
            try { hidden = !go.activeSelf; } catch { hidden = true; }
            if (kind == KPlant) { try { var h = go.GetComponent<Harvestable>(); if (h != null && h.m_DestroyObjectOnHarvest) hidden = true; } catch { } }
            Done(kind, iid, RefOf(kind, go), hidden, refresh, noRegrow);
        }

        private static void Done(byte kind, int iid, Ref seen, bool hidden, float refresh, bool noRegrow)
        {
            if (_remoteDone.Contains(iid) || !_sentDone.Add(iid)) return;
            string scene = _scene ?? CoopMod.CurrentScene() ?? "";
            var j = _job;
            bool mine = j != null && j.Kind == kind && j.Iid == iid;
            // the reference the claim was made with: the host's table knows the object by it
            var r = mine ? j.R : seen;
            if (mine) j.Done = true;
            byte flags = hidden ? FHidden : (byte)0;
            if (kind == KPlant && noRegrow) flags |= FNoRegrow;
            float hours = 0f;
            try { hours = GameManager.GetUniStorm().GetElapsedHours(); } catch { }
            var e = new Entry { R = r, By = _net.LocalId, Flags = flags, Refresh = refresh, Hours = hours, RealAt = Now };
            AddLedger(scene, e);
            if (_net.Mode == NetMode.Host) HostReleaseObject(scene, r);
            try
            {
                var w = _net.Begin(Msg.ObjDone);
                WriteDone(w, scene, e, 0);
                _net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { Fault("senddone", "Objects: sending a finished job: " + ex.Message); }
            Sent[kind]++;
            NoteLastDone(r);
            Last = $"sent {KindName(kind)} {r.Key}";
            CoopMod.Log($"Objects: {KindName(kind)} {r.Key} ({r.Name}) done here in {scene}: told the others");
        }

        private static void WriteDone(NetDataWriter w, string scene, Entry e, byte extraFlags)
        {
            w.Put(e.By); w.Put(scene ?? ""); e.R.Write(w); w.Put((byte)(e.Flags | extraFlags)); w.Put(e.Refresh); w.Put(e.Hours);
        }

        // ---------------- host: the claim table (decided from ids alone: the host may not have that place loaded) ----------------
        /// <summary>Host, read only: is the object free for player `by` (VYours), someone else's (VTaken, holder), or done (VGone, holder = doer)?</summary>
        private static byte HostVerdict(byte by, string scene, in Ref r, out byte holder, out Entry gone)
        {
            holder = by; gone = null;
            var done = FindLedger(scene, r);
            if (done != null)
            {
                if (!Regrown(done)) { holder = done.By; gone = done; return VGone; }
                DropLedger(scene, done); // grown back by the game's clock: free again
            }
            float now = Now;
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                var c = _claims[i];
                if (c.By == by || now - c.At > ClaimTimeout) continue; // a claim run out is taken out (and told) by the sweep
                if (c.Scene == scene && Same(c.R, r)) { holder = c.By; return VTaken; }
            }
            return VYours;
        }

        private static byte HostAsk(byte by, string scene, in Ref r, out byte holder, out Entry gone)
        {
            byte v = HostVerdict(by, scene, r, out holder, out gone);
            if (v != VYours) { HostRefused++; return v; }
            Claim mine = null;
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                var c = _claims[i];
                if (c.By != by) continue;
                if (mine == null && c.Scene == scene && Same(c.R, r)) mine = c;
                else _claims.RemoveAt(i); // one player is at one thing at a time: whatever else that player held is free
            }
            if (mine != null) { mine.At = Now; return VYours; }
            _claims.Add(new Claim { By = by, Scene = scene, R = r, At = Now });
            HostGranted++;
            return VYours;
        }

        private static bool HostRelease(byte by, string scene, in Ref r)
        {
            bool any = false;
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                var c = _claims[i];
                if (c.By == by && c.Scene == scene && Same(c.R, r)) { _claims.RemoveAt(i); any = true; }
            }
            return any;
        }

        private static void HostReleaseObject(string scene, in Ref r)
        {
            for (int i = _claims.Count - 1; i >= 0; i--) if (_claims[i].Scene == scene && Same(_claims[i].R, r)) _claims.RemoveAt(i);
        }

        /// <summary>
        /// What this game knows about the object without asking: on the host its own table; on a client the ledger
        /// (done) and the friends' last news (at it). Used to refuse before anything opens.
        /// </summary>
        private static byte KnownVerdict(string scene, in Ref r, out byte holder, out Entry gone)
        {
            if (_net.Mode == NetMode.Host) return HostVerdict(_net.LocalId, scene, r, out holder, out gone);
            holder = 255; gone = null;
            var done = FindLedger(scene, r);
            if (done != null && !Regrown(done)) { holder = done.By; gone = done; return VGone; }
            float now = Now;
            foreach (var kv in _friends)
            {
                var f = kv.Value;
                if (kv.Key == _net.LocalId || now - f.At > ClaimTimeout || f.Scene != scene || !Same(f.R, r)) continue;
                holder = kv.Key;
                return VTaken;
            }
            return VYours;
        }

        /// <summary>Host: tell the clients (all but one) what player id is at.</summary>
        private static void Relay(byte id, byte op, ushort no, string scene, in Ref r, byte except)
        {
            try
            {
                var w = _net.Begin(Msg.ObjClaim);
                w.Put(id); w.Put(op); w.Put(no); w.Put(scene ?? ""); r.Write(w);
                _net.Send(w, DeliveryMethod.ReliableOrdered, except);
            }
            catch (Exception e) { Fault("relay", "Objects: passing a claim on: " + e.Message); }
        }

        /// <summary>Host: free everything player id holds (left, changed place); the others are told.</summary>
        private static void HostDropClaims(byte id, string keepScene, string why)
        {
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                var c = _claims[i];
                if (c.By != id || (keepScene != null && c.Scene == keepScene)) continue;
                _claims.RemoveAt(i);
                Relay(id, OpRelease, 0, c.Scene, c.R, id);
                CoopMod.Log($"Objects: player {id} {why}: {KindName(c.R.Kind)} {c.R.Key} is free again");
            }
        }

        private static void OnRemoteLeft(byte id)
        {
            try
            {
                if (_net.Mode == NetMode.Host) HostDropClaims(id, null, "left");
                FriendGone(id);
            }
            catch (Exception e) { Fault("left", "Objects: a player left: " + e.Message); }
        }

        /// <summary>A friend is now in that scene (PlayerWatch): whatever they held elsewhere is over.</summary>
        private static void OnPlayerInWorld(byte id, string scene)
        {
            try
            {
                if (_net == null || _net.Mode == NetMode.Off || id == _net.LocalId) return;
                if (_net.Mode == NetMode.Host) HostDropClaims(id, scene, "changed place");
                if (_friends.TryGetValue(id, out var f) && f.Scene != scene) FriendGone(id);
            }
            catch (Exception e) { Fault("inworld", "Objects: a player changed place: " + e.Message); }
        }

        // ---------------- messages ----------------
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.ObjClaim && msg != Msg.ObjClaimAnswer && msg != Msg.ObjDone && msg != Msg.ObjList) return;
            try
            {
                switch (msg)
                {
                    case Msg.ObjClaim: OnClaim(from, r); break;
                    case Msg.ObjClaimAnswer: OnAnswer(r); break;
                    case Msg.ObjDone: OnDone(from, r); break;
                    case Msg.ObjList: OnList(from, r); break;
                }
            }
            catch (Exception e) { Fault("msg" + msg, $"Objects: message {msg}: {e.Message}"); }
        }

        private static void OnClaim(byte from, NetDataReader r)
        {
            byte id = r.GetByte(), op = r.GetByte(); ushort no = r.GetUShort(); string scene = r.GetString(); var rf = Ref.Read(r);
            if (_net.Mode == NetMode.Host)
            {
                id = from; // a client speaks for itself only
                if (op == OpRelease)
                {
                    if (!HostRelease(id, scene, rf)) return;
                    Relay(id, op, no, scene, rf, id);
                }
                else
                {
                    // (r1) an ask kept while the host loaded a region can come after that player's "left": nobody holds it then
                    if (!_net.Remotes.ContainsKey(id)) return;
                    byte v = HostAsk(id, scene, rf, out byte holder, out var gone);
                    var w = _net.Begin(Msg.ObjClaimAnswer);
                    w.Put(no); w.Put(v); w.Put(holder); w.Put(rf.Kind);
                    _net.SendTo(id, w, DeliveryMethod.ReliableOrdered);
                    if (gone != null)
                    {
                        // the asker's copy is still whole: what was done goes to it once more (it missed it, or found nothing then)
                        var w2 = _net.Begin(Msg.ObjDone); WriteDone(w2, scene, gone, FAgain);
                        _net.SendTo(id, w2, DeliveryMethod.ReliableOrdered);
                    }
                    if (v != VYours) { CoopMod.Log($"Objects: player {id} asked for {KindName(rf.Kind)} {rf.Key}: {(v == VGone ? "already done by" : "held by")} player {holder}"); return; }
                    Relay(id, op, no, scene, rf, id);
                }
            }
            if (id == _net.LocalId) return;
            FriendNote(id, op, scene, rf);
        }

        private static void OnAnswer(NetDataReader r)
        {
            ushort no = r.GetUShort(); byte v = r.GetByte(), holder = r.GetByte();
            var j = _job;
            if (j == null || j.No != no) return; // an old job's answer
            Verdict(j, v, holder);
        }

        private static void OnDone(byte from, NetDataReader r)
        {
            byte id = r.GetByte(); string scene = r.GetString(); var rf = Ref.Read(r);
            byte flags = r.GetByte(); float refresh = r.GetFloat(), hours = r.GetFloat();
            bool again = (flags & FAgain) != 0;
            var e = new Entry { R = rf, By = id, Flags = (byte)(flags & ~FAgain), Refresh = refresh, Hours = hours, RealAt = Now };
            if (_net.Mode == NetMode.Host)
            {
                if (again) return; // only the host sends those
                e.By = id = from;
                HostReleaseObject(scene, rf);
                var w = _net.Begin(Msg.ObjDone); WriteDone(w, scene, e, 0);
                _net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (id == _net.LocalId && !again) return;
            AddLedger(scene, e);
            // the friend's work is over: its sound stops; a harvest that was heard needs no second sound
            bool heard = false;
            if (_friends.TryGetValue(id, out var f) && f.Scene == scene && Same(f.R, rf)) { heard = f.Playing != 0; FriendGone(id); }
            if (_live && _ready && scene == _scene) ApplyEntry(scene, e, true, null, rf.Kind == KPlant && !again && !heard);
        }

        private static void OnList(byte from, NetDataReader r)
        {
            byte op = r.GetByte(); string scene = r.GetString();
            if (op == ListAsk)
            {
                if (_net.Mode != NetMode.Host) return;
                _ledger.TryGetValue(scene, out var list);
                int total = list?.Count ?? 0, at = 0; float now = Now;
                do
                {
                    int n = Math.Min(ListChunk, total - at);
                    var w = _net.Begin(Msg.ObjList);
                    w.Put(ListPart); w.Put(scene); w.Put(total); w.Put(n);
                    for (int i = 0; i < n; i++)
                    {
                        var e = list[at + i];
                        w.Put(e.By); e.R.Write(w); w.Put(e.Flags); w.Put(e.Refresh); w.Put(e.Hours); w.Put(now - e.RealAt);
                    }
                    _net.SendTo(from, w, DeliveryMethod.ReliableOrdered);
                    at += n;
                } while (at < total);
                ListsSent++;
                if (total > 0) CoopMod.Log($"Objects: sent player {from} the {total} finished job(s) of {scene}");
                return;
            }
            if (op != ListPart || _net.Mode == NetMode.Host) return;
            int tot = r.GetInt(), cnt = r.GetInt(); float t = Now;
            var got = new List<Entry>(cnt);
            for (int i = 0; i < cnt; i++)
            {
                var e = new Entry { By = r.GetByte(), R = Ref.Read(r), Flags = r.GetByte(), Refresh = r.GetFloat(), Hours = r.GetFloat() };
                e.RealAt = t - r.GetFloat();
                if (FindLedger(scene, e.R) is Entry known && known.By == e.By && known.Hours >= e.Hours) continue; // already known
                AddLedger(scene, e); got.Add(e);
            }
            ListsGot++;
            if (cnt > 0) CoopMod.Log($"Objects: the host knows {tot} finished job(s) in {scene} ({cnt} in this part, {got.Count} new here)");
            if (got.Count > 0 && _live && _ready && scene == _scene) ApplyMany(scene, got, "from the host");
        }

        // ---------------- putting this game's copy into the same state ----------------
        private static void ApplyScene(string scene)
        {
            if (!_ledger.TryGetValue(scene, out var list) || list.Count == 0) return;
            foreach (var e in list) e.SaidMissing = false;
            ApplyMany(scene, list.ToArray(), "on arrival");
        }

        private static void ApplyMany(string scene, IList<Entry> entries, string why)
        {
            int a0 = AppliedN[KBreak] + AppliedN[KPlant], n0 = NotFound, al0 = Already, o0 = Old;
            List<Cand> breaks = null, plants = null;
            foreach (var e in entries)
            {
                var cands = e.R.Kind == KBreak ? (breaks ??= Candidates(KBreak)) : (plants ??= Candidates(KPlant));
                ApplyEntry(scene, e, false, cands);
            }
            CoopMod.Log($"Objects: {scene} {why}: {entries.Count} finished job(s), {AppliedN[KBreak] + AppliedN[KPlant] - a0} applied now, {Already - al0} already so, {Old - o0} grown back, {NotFound - n0} not found");
        }

        private static void ApplyEntry(string scene, Entry e, bool live, List<Cand> cands = null, bool sound = false)
        {
            bool wasApplying = Applying, wasItems = ItemSync.Applying;
            try
            {
                var go = Find(e.R, cands ?? Candidates(e.R.Kind), out float nearest);
                if (go == null)
                {
                    NotFound++;
                    if (!e.SaidMissing)
                    {
                        e.SaidMissing = true;
                        if (_missLogs++ < 20) CoopMod.Log($"Objects: {KindName(e.R.Kind)} {e.R.Key} ({e.R.Name}) of player {e.By} is not in this game's {scene} (nearest object of that kind: {(nearest < 0 ? "none" : nearest.ToString("0.00", Inv) + " m")})");
                    }
                    Last = $"not found {KindName(e.R.Kind)} {e.R.Key}";
                    return;
                }
                int iid = go.GetInstanceID();
                NoteLastDone(e.R);
                if (e.R.Kind == KBreak)
                {
                    if (!go.activeSelf) { Already++; return; }
                    var bd = go.GetComponent<BreakDown>();
                    if (bd == null) { NotFound++; return; }
                    _remoteDone.Add(iid);
                    // our own panel is open on it: the friend was first. Our job turns into a refusal, so the job tick
                    // closes the panel the escalating way (Cancel first) and the player reads who did it
                    var j = _job;
                    if (j != null && j.Kind == KBreak && j.Iid == iid && !j.Test) { Verdict(j, VGone, e.By); CoopMod.Log($"Objects: {e.R.Key} was broken down by player {e.By} while our panel was open on it"); }
                    else if (ClosePanelOn(bd, 1)) CoopMod.Log($"Objects: {e.R.Key} was broken down by player {e.By} while our panel was open on it: closed");
                    // loose items standing on it drop to the floor in every game alike: not news for the item sync
                    Applying = true; ItemSync.Applying = true;
                    try { bd.DoBreakDown(false); }
                    catch (Exception ex) { Fault("dobreak", "Objects: BreakDown.DoBreakDown(false): " + ex.Message); }
                    finally { Applying = wasApplying; ItemSync.Applying = wasItems; }
                    // still on: switched off half a second later if the game has not done it by then (whatever it does
                    // later, such as dropping the things on top, must not be cut short by switching it off at once)
                    if (go.activeSelf) _forceOff.Add((go, Now + 0.5f));
                    AppliedN[KBreak]++;
                    if (live && !_saveCheckedBreak) { _saveCheckedBreak = true; SaveCheck(KBreak, go, true); }
                }
                else
                {
                    var h = go.GetComponent<Harvestable>();
                    if (h == null) { NotFound++; return; }
                    if (h.m_Harvested) { Already++; return; }
                    if (!live && Regrown(e)) { Old++; return; }
                    _remoteDone.Add(iid);
                    // our hold is on it: the friend was first (the refusal ends the hold; a harvest would make nothing)
                    var j = _job;
                    if (j != null && j.Kind == KPlant && j.Iid == iid && !j.Test) Verdict(j, VGone, e.By);
                    bool ok = false;
                    Applying = true;
                    try
                    {
                        // the game's own way to make a plant "harvested" without giving anything: read it as a save would
                        string text = h.Serialize();
                        if (SetJson(ref text, "m_Harvested", "true"))
                        {
                            SetJson(ref text, "m_RefreshTime", e.Refresh.ToString("0.#####", Inv));
                            h.Deserialize(text);
                            ok = h.m_Harvested;
                        }
                    }
                    catch (Exception ex) { Fault("deser", "Objects: Harvestable.Deserialize: " + ex.Message); }
                    finally { Applying = wasApplying; }
                    if (!ok) { h.m_Harvested = true; h.m_RefreshTime = e.Refresh; ByHand++; }
                    if ((e.Flags & FHidden) != 0)
                    {
                        // what the doer's game did to the object, in case reading the state did not do it on a live object
                        try { var post = h.m_ActivateObjectPostHarvest; if (post != null && !post.activeSelf) post.SetActive(true); } catch { }
                        try { if (go.activeSelf) { go.SetActive(false); Forced++; } } catch { }
                    }
                    AppliedN[KPlant]++;
                    if (sound) PlantSound(e.By, h, e.R.Pos);
                    if (live && !_saveCheckedPlant) { _saveCheckedPlant = true; SaveCheck(KPlant, go, true); }
                }
                Last = $"applied {KindName(e.R.Kind)} {e.R.Key} of player {e.By}{(live ? "" : " (on arrival)")}";
                if (live) CoopMod.Log($"Objects: {KindName(e.R.Kind)} {e.R.Key} ({e.R.Name}) done by player {e.By}: same here now");
            }
            catch (Exception ex) { Fault("apply" + e.R.Kind, $"Objects: applying a {KindName(e.R.Kind)}: {ex.Message}"); }
            finally { Applying = wasApplying; ItemSync.Applying = wasItems; }
        }

        /// <summary>
        /// Put "key": value into a flat JSON object: replaced when the key is there, added at the front when it is not
        /// (a serializer may leave out values that equal their default). False when the text is no JSON object.
        /// </summary>
        internal static bool SetJson(ref string json, string key, string value)
        {
            if (string.IsNullOrEmpty(json)) return false;
            string k = "\"" + key + "\"";
            int at = json.IndexOf(k, StringComparison.Ordinal);
            if (at < 0)
            {
                int open = json.IndexOf('{');
                if (open < 0) return false;
                int next = open + 1;
                while (next < json.Length && char.IsWhiteSpace(json[next])) next++;
                bool empty = next < json.Length && json[next] == '}';
                json = json.Substring(0, open + 1) + k + ":" + value + (empty ? "" : ",") + json.Substring(open + 1);
                return true;
            }
            int c = json.IndexOf(':', at + k.Length);
            if (c < 0) return false;
            int end = c + 1;
            while (end < json.Length && json[end] != ',' && json[end] != '}') end++;
            if (end >= json.Length) return false;
            json = json.Substring(0, c + 1) + value + json.Substring(end);
            return true;
        }

        /// <summary>
        /// Will the object be written into the region's save as done? The game's own SerializeAll (what a save runs)
        /// is asked whether it names the object's guid. Logged once a session after the first friend's job applied
        /// here, and by the test commands; objects without a guid cannot be checked this way.
        /// </summary>
        private static string SaveCheck(byte kind, GameObject go, bool log)
        {
            string res;
            try
            {
                string guid = ItemSync.GuidOf(go) ?? "";
                if (guid.Length == 0) res = "no guid: not checked";
                else
                {
                    string text = kind == KBreak ? BreakDown.SerializeAll() : HarvestableManager.SerializeAll();
                    int at = text == null ? -1 : text.IndexOf(guid, StringComparison.Ordinal);
                    bool ok = at >= 0;
                    if (ok && kind == KPlant)
                    {
                        // the plant list holds every plant: the harvested flag must be true near its guid
                        int from = Math.Max(0, at - 300), len = Math.Min(text.Length - from, 600);
                        string near = text.Substring(from, len).Replace(" ", "").ToLowerInvariant();
                        ok = near.Contains("\"m_harvested\":true") || near.Contains("\"m_harvested\":1");
                    }
                    SaveChecks++;
                    if (!ok) SaveMissing++;
                    res = ok ? "in the region's save data as done" : "NOT in the region's save data as done (it may come back after a reload; the ledger puts it right while the session lasts)";
                }
            }
            catch (Exception e) { res = "check failed: " + e.Message; }
            if (log) CoopMod.Log($"Objects: save check, {KindName(kind)} applied from a friend: {res}");
            return res;
        }

        // ---------------- what the friends are at: sound ----------------
        private static void FriendNote(byte id, byte op, string scene, in Ref r)
        {
            if (op == OpRelease) { FriendGone(id); return; }
            if (!_friends.TryGetValue(id, out var f)) _friends[id] = f = new Friend();
            bool other = f.Scene != scene || !Same(f.R, r);
            if (other) StopSound(f);
            f.Scene = scene; f.R = r; f.At = Now;
            // a plant's hold is its work; a break-down works once its job runs
            f.Working = op == OpWork || (r.Kind == KPlant && op == OpHold);
            if (!f.Working) { StopSound(f); return; }
            if (f.Playing == 0 && (other || r.Kind == KBreak)) StartSound(id, f);
        }

        private static void StartSound(byte id, Friend f)
        {
            if (!_live || f.Scene != _scene) return;
            try
            {
                var me = GameManager.GetPlayerTransform();
                if (me == null || (me.position - f.R.Pos).sqrMagnitude > HearDist * HearDist) return;
                var go = Find(f.R, Candidates(f.R.Kind), out _);
                if (go == null) return;
                string audio = null;
                if (f.R.Kind == KBreak) { var bd = go.GetComponent<BreakDown>(); if (bd != null) audio = bd.m_BreakDownAudio; }
                else { var h = go.GetComponent<Harvestable>(); if (h != null) audio = h.m_HarvestAudio; }
                if (string.IsNullOrEmpty(audio)) return;
                f.Playing = GameSound.PlayAt((f.R.Kind == KBreak ? "obj:bd:" : "obj:plant:") + id, audio, f.R.Pos);
                f.PlayingSince = Now; f.PlayingPlant = f.R.Kind == KPlant;
                if (f.Playing != 0) Sounds++;
            }
            catch (Exception e) { Fault("sound", "Objects: a friend's work sound: " + e.Message); }
        }

        private static void StopSound(Friend f)
        {
            if (f == null || f.Playing == 0) return;
            GameSound.Stop(f.Playing, 300); f.Playing = 0;
        }

        private static void FriendGone(byte id)
        {
            if (_friends.TryGetValue(id, out var f)) { StopSound(f); _friends.Remove(id); }
        }

        private static void StopAllSounds()
        {
            foreach (var f in _friends.Values) StopSound(f);
            foreach (var s in _oneShots) GameSound.Stop(s.Id, 100);
            _oneShots.Clear();
        }

        /// <summary>A friend's harvest that arrived without its hold being heard: a short harvest sound at the plant.</summary>
        private static void PlantSound(byte by, Harvestable h, Vector3 pos)
        {
            try
            {
                string audio = h.m_HarvestAudio;
                if (string.IsNullOrEmpty(audio)) return;
                var me = GameManager.GetPlayerTransform();
                if (me == null || (me.position - pos).sqrMagnitude > HearDist * HearDist) return;
                uint id = GameSound.PlayAt("obj:plant:" + by, audio, pos);
                // the game ends this sound itself when the hold ends; ours gets the length of a short hold
                if (id != 0) { Sounds++; _oneShots.Add((id, Now + 2f)); }
            }
            catch (Exception e) { Fault("psound", "Objects: a friend's harvest sound: " + e.Message); }
        }

        // ---------------- every frame ----------------
        private static void Tick(string scene)
        {
            float now = Now;
            // the host's table runs out whatever this game is doing (menu, loading): it is decided from ids alone
            if (_net.Mode == NetMode.Host && now >= _nextSweep) { _nextSweep = now + 1f; HostSweep(now); }
            bool live = scene != null && LiveNow();
            if (!live)
            {
                if (_live || _job != null)
                {
                    _live = false; _scene = null; _ready = false; _asked = false;
                    EndJob("left the shared world"); StopAllSounds(); _remoteDone.Clear(); _sentDone.Clear(); _picked.Clear(); _applySoon.Clear(); _forceOff.Clear();
                }
                return;
            }
            if (!_live || scene != _scene)
            {
                // a new place (or the shared world has just begun here): what we were at is over, the game restores its objects first
                if (_job != null) EndJob("left the place");
                _live = true; _scene = scene; _ready = false; _asked = false; _readyAt = now + ReadyAfter; _hasLastDone = false;
                _remoteDone.Clear(); _sentDone.Clear(); _picked.Clear(); _applySoon.Clear(); _forceOff.Clear(); StopAllSounds();
                return;
            }

            if (!_ready && now >= _readyAt)
            {
                if (WorldSync.Loading()) _readyAt = now + 2f;
                else { _ready = true; ApplyScene(scene); }
            }
            if (_ready && !_asked && _net.Mode == NetMode.Client)
            {
                // the host remembers everything done this session: covers a region copy that was older, and joining later
                _asked = true;
                try { var w = _net.Begin(Msg.ObjList); w.Put(ListAsk); w.Put(scene); _net.Send(w, DeliveryMethod.ReliableOrdered); }
                catch (Exception e) { Fault("ask", "Objects: asking the host what was done here: " + e.Message); }
            }

            if (now >= _next10)
            {
                _next10 = now + 0.1f;
                try { LookAtPanel(); JobTick(now); PickedTick(now); }
                catch (Exception e) { Fault("job", "Objects: the local job: " + e); }
                if (_ready && _applySoon.Count > 0)
                {
                    var list = _applySoon.ToArray(); _applySoon.Clear();
                    foreach (var (s, e) in list) if (s == _scene) { Fixed++; ApplyEntry(s, e, true); }
                }
                for (int i = _forceOff.Count - 1; i >= 0; i--)
                {
                    if (now < _forceOff[i].At) continue;
                    var go = _forceOff[i].Go; _forceOff.RemoveAt(i);
                    try { if (go != null && go.activeSelf) { go.SetActive(false); Forced++; } } catch { }
                }
                for (int i = _oneShots.Count - 1; i >= 0; i--) if (now >= _oneShots[i].StopAt) { GameSound.Stop(_oneShots[i].Id, 300); _oneShots.RemoveAt(i); }
            }

            if (now >= _nextFriends)
            {
                _nextFriends = now + 0.5f;
                // a friend whose news stopped coming (cancelled, lost): no endless sound, no stale "at it"
                List<byte> drop = null;
                foreach (var kv in _friends)
                {
                    var f = kv.Value;
                    if (f.Playing != 0 && (now - f.At > 5f || f.Scene != _scene || now - f.PlayingSince > (f.PlayingPlant ? PlantSoundMax : 90f))) StopSound(f);
                    if (now - f.At > ClaimTimeout + 5f) (drop ??= new List<byte>()).Add(kv.Key);
                }
                if (drop != null) foreach (var id in drop) FriendGone(id);
            }
        }

        /// <summary>Host: claims not renewed in time are free again (the holder's game stopped, or the news was lost).</summary>
        private static void HostSweep(float now)
        {
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                var c = _claims[i];
                if (now - c.At <= ClaimTimeout) continue;
                _claims.RemoveAt(i);
                CoopMod.Log($"Objects: the claim of player {c.By} on {KindName(c.R.Kind)} {c.R.Key} ran out");
                Relay(c.By, OpRelease, 0, c.Scene, c.R, 255);
                if (c.By != _net.LocalId) FriendGone(c.By);
            }
        }

        /// <summary>The break-down panel is open on an object we have not asked for yet (works without the start hook).</summary>
        private static void LookAtPanel()
        {
            var p = Panel();
            if (p == null || !p.IsEnabled()) return;
            var cur = p.m_BreakDown;
            if (cur == null) return;
            int iid = cur.gameObject.GetInstanceID();
            var j = _job;
            if (j != null && j.Kind == KBreak && j.Iid == iid && !j.Test) return;
            if (!_remoteDone.Contains(iid)) { LocalStart(KBreak, cur, null, null); return; }
            // a friend's job already took it apart here: refused at once, nothing to ask (the job tick closes the panel)
            if (j != null) EndJob("another object");
            j = new Job { Kind = KBreak, Scene = _scene ?? "", R = RefOf(KBreak, cur.gameObject), Iid = iid, No = ++_no, Bd = cur, AskedAt = Now, KeepAt = Now };
            _job = j;
            Verdict(j, VGone, 255);
        }

        private static void JobTick(float now)
        {
            var j = _job;
            if (j == null) return;
            if (j.State == StPending && now - j.AskedAt > AnswerWait)
            {
                j.State = StYours; NoAnswer++;
                CoopMod.Log($"Objects: the host did not answer about {KindName(j.Kind)} {j.R.Key} in {AnswerWait.ToString("0.0", Inv)} s: going on");
            }
            if (j.Test)
            {
                if (j.Done || now >= j.TestUntil) EndJob(j.Done ? null : "test claim over");
                return;
            }
            if (j.Kind == KBreak) BreakJobTick(j, now);
            else PlantJobTick(j, now);
        }

        private static void BreakJobTick(Job j, float now)
        {
            bool gone = true;
            try { gone = j.Bd == null || !j.Bd.gameObject.activeSelf; } catch { }
            // switched off while its job was running and the completion hook said nothing (another path): it is done
            if (gone && j.WasBreaking && !j.Done && j.State != StRefused && !_remoteDone.Contains(j.Iid))
            {
                try { if (j.Bd != null) LocalDone(KBreak, j.Bd.gameObject, 0f, false); } catch { }
            }
            bool open = PanelOn(j.Bd, out bool breaking);
            if (!open) { EndJob(gone || j.Done ? null : "panel closed"); return; }
            if (j.State == StRefused) { if (now - j.CancelAt > 0.3f) Enforce(j); return; }
            if (breaking) j.WasBreaking = true;
            if (breaking && (!j.Working || now - j.WorkAt > 2f)) { j.Working = true; j.WorkAt = j.KeepAt = now; Note(OpWork, j); }
            else if (!breaking && j.Working) { j.Working = false; j.KeepAt = now; Note(OpHold, j); }
            else Keep(j, now);
        }

        private static void PlantJobTick(Job j, float now)
        {
            if (j.Done) { EndJob(null); return; }
            bool harvested = false, active = false;
            try { harvested = j.Plant == null || j.Plant.m_Harvested; } catch { harvested = true; }
            try { active = j.Hold != null && j.Hold.m_IsHoldActive; } catch { }
            // harvested, its inspect view not closed yet: the claim stays ours until it is (PickedTick decides)
            if (Watching(j.Iid)) { Keep(j, now); return; }
            if (harvested && j.State != StRefused && !_remoteDone.Contains(j.Iid) && !_sentDone.Contains(j.Iid))
            {
                // harvested without the hook seeing it (another path): wait for the inspect view the same way
                GameObject go = null;
                try { if (j.Plant != null) go = j.Plant.gameObject; } catch { }
                Watch(j.Plant, go, j.Iid, j.R, now); return;
            }
            if (active) j.HoldEndedAt = -1f; else if (j.HoldEndedAt < 0f) j.HoldEndedAt = now;
            if (j.HoldEndedAt >= 0f && now - j.HoldEndedAt > 0.4f) { EndJob(j.State == StRefused || harvested ? null : "hold let go"); return; }
            if (j.State == StRefused) { if (active && now - j.CancelAt > 0.3f) Enforce(j); return; }
            Keep(j, now);
        }
    }
}
