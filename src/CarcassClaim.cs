using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Carcass claims (0.15 fix): one player at a time harvests or quarters a carcass.
    ///
    /// Why: CarcassSync shares a carcass as its whole saved state ("whoever harvests sends the new state"). Two players
    /// cutting the same deer at once both took meat from their own copy and both sent "what is left": with 8 kg, 8 kg
    /// ended up in the bags and 4 kg stayed on the carcass; quartering at once made two sets of quarters.
    ///
    /// How:
    ///  - The moment the harvest screen (Panel_BodyHarvest) opens on a carcass lying in the world, the host is asked. The
    ///    host decides from ids alone (it may not have that place loaded): first asker wins. Its own harvests go through
    ///    the same table. A carcass in the player's own bag (a rabbit harvested from the inventory) is nobody else's.
    ///  - Refused: "<name> is harvesting this right now" on the HUD, the game's "no" sound, the screen closed the game's
    ///    own way (Cancel, then Back, at last switched off: never a stuck screen). A carcass this game already knows to be
    ///    a friend's never opens.
    ///  - The Harvest / Quarter buttons wait for the answer (at most CcAnswerWait, then go on and log it): an interrupted
    ///    harvest keeps the part done, so a job a late "no" stopped half-way would still copy meat. The press is done for
    ///    the player as soon as the answer is yes (a fraction of a second).
    ///  - The claim is renewed while the screen is open and given back CcReleaseDelay after it closed (done or cancelled),
    ///    right after this game has sent what is left on the carcass (same ordered channel): friends have the new state
    ///    before they may begin. It also ends on a change of place, when its holder leaves, and after CcTimeout without news.
    ///  - While this game works a carcass under its claim, a carcass state from elsewhere for it can only be older than
    ///    that work (typically the host's first roll arriving late): it is not applied, and our result goes out instead.
    /// Carcasses are told apart the way CarcassSync does it: the object guid (animals get the host's guid), else the
    /// animal kind near the same spot (a puppet's carcass may lie a little apart from the host's).
    /// Nothing here runs outside a shared world: every hook starts with one flag test.
    /// </summary>
    internal sealed partial class ItemSync
    {
        private const byte CcAsk = 1, CcRelease = 2, CcAnswer = 3, CcNotice = 4;           // Msg.CarcassClaim ops
        private const byte CcPending = 0, CcGranted = 1, CcRefused = 2, CcAllowed = 3;    // this game's claim
        private const byte CcNobody = 255;
        private const byte CcHarvest = 1, CcQuarter = 2;                                  // a button press that waits for the answer
        private const float CcTimeout = 12f;       // host: a claim not renewed for this long is free again (real seconds)
        private const float CcKeepEvery = 3f;      // holder: renew this often while the screen is open
        private const float CcAnswerWait = 1.5f;   // no answer from the host after this long: go on (logged, counted)
        private const float CcReleaseDelay = 1f;   // the screen closed: give the claim back this much later (the result goes out first)
        private const float CcGuidDist = 30f;      // metres: the same guid is the same carcass (a puppet's may lie a little apart)
        private const float CcTightDist = 2f;      // metres: two different guids are one carcass only this close (same kind; rare: puppets get the host's guid)
        private const float CcNearDist = 4f;       // metres: without a guid on one side, the same kind this close is the same carcass

        // ---------------- identity ----------------
        internal struct CarcRef
        {
            public string Scene, Kind, Guid; public Vector3 Pos;
            public void Write(NetDataWriter w) { w.Put(Scene ?? ""); w.Put(Kind ?? ""); w.Put(Guid ?? ""); w.Put(Pos.x); w.Put(Pos.y); w.Put(Pos.z); }
            public static CarcRef Read(NetDataReader r) => new() { Scene = r.GetString(), Kind = r.GetString(), Guid = r.GetString(), Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()) };
            /// <summary>One word for logs and test commands: kind@guid (first 8), else kind@x;y;z.</summary>
            public string Key => (string.IsNullOrEmpty(Kind) ? "?" : Kind) + "@" + (!string.IsNullOrEmpty(Guid) ? (Guid.Length > 8 ? Guid.Substring(0, 8) : Guid)
                : Pos.x.ToString("0.0", CultureInfo.InvariantCulture) + ";" + Pos.y.ToString("0.0", CultureInfo.InvariantCulture) + ";" + Pos.z.ToString("0.0", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Do two references name the same carcass? Same scene, and the same guid (within CcGuidDist), else the same kind
        /// within CcTightDist (two different guids) or CcNearDist (a guid missing on one side). In doubt it says "same":
        /// a false "same" only refuses a second carcass for a moment, a false "different" would copy meat.
        /// </summary>
        private static bool CcSame(in CarcRef a, in CarcRef b)
        {
            if (!string.Equals(a.Scene ?? "", b.Scene ?? "", StringComparison.Ordinal)) return false;
            float d2 = (a.Pos - b.Pos).sqrMagnitude;
            bool ga = !string.IsNullOrEmpty(a.Guid), gb = !string.IsNullOrEmpty(b.Guid);
            if (ga && gb && a.Guid == b.Guid) return d2 <= CcGuidDist * CcGuidDist;
            if (!string.IsNullOrEmpty(a.Kind) && !string.IsNullOrEmpty(b.Kind) && a.Kind != b.Kind) return false;
            float lim = ga && gb ? CcTightDist : CcNearDist;
            return d2 <= lim * lim;
        }

        private static CarcRef CcRefOf(BodyHarvest b)
        {
            var r = new CarcRef { Scene = CoopMod.CurrentScene() ?? "", Kind = "", Guid = "" };
            try { r.Kind = KindOf(b.gameObject) ?? ""; } catch { }
            try { r.Guid = (Instance != null ? Instance.KnownGuid(b.gameObject) : GuidOf(b.gameObject)) ?? ""; } catch { }
            try { r.Pos = b.transform.position; } catch { }
            return r;
        }

        /// <summary>
        /// A carcass lying in the world: not one in this player's own bag, not a living animal. Whether the object is
        /// switched on is not asked (unlike CarcassSync's IsCarcass): the game may hide the carcass while its harvest
        /// screen shows the hands' animation, and the claim must be asked all the same.
        /// </summary>
        private static bool CcWorldCarcass(BodyHarvest b, Panel_BodyHarvest p = null)
        {
            try
            {
                if (b == null) return false;
                if (p != null)
                {
                    try
                    {
                        var from = p.m_ComingFromScreenCategory;
                        if (from == ComingFromScreenCategory.Inventory || from == ComingFromScreenCategory.Inventory_Examine) return false;
                    }
                    catch { }
                }
                GearItem gi = null;
                try { gi = b.m_GearItem; } catch { }
                if (gi == null) { try { gi = b.GetComponent<GearItem>(); } catch { } }
                if (gi != null && gi.m_InPlayerInventory) return false;
                // living animals carry this component too
                try { var ai = b.GetComponent<BaseAi>(); if (ai != null && ai.GetAiMode() != AiMode.Dead) return false; } catch { }
                return true;
            }
            catch { return false; }
        }

        // ---------------- host: who works which carcass (decided from ids alone) ----------------
        private sealed class CcHeld { public byte By; public ushort No; public CarcRef R; public float At; }
        private static readonly List<CcHeld> _ccTable = new();

        // ---------------- clients: what the host last told everybody (for the refusal before anything opens) ----------------
        private sealed class CcSeen { public byte Holder; public CarcRef R; public float At; }
        private static readonly List<CcSeen> _ccKnown = new();

        // ---------------- this game's own claim (one harvest screen, so one at a time) ----------------
        private sealed class CcMine
        {
            public CarcRef R; public IntPtr Ptr; public BodyHarvest B; public ushort No;
            public byte State, Holder = CcNobody, Deferred;
            public float AskedAt, KeepAt, ClosedAt = -1f, DeferredAt, NextCloseAt, TestUntil, WorkSeenAt = -100f;
            public bool Worked, IgnoredRemote, Test, SaidStuck; public int CloseTries;
        }
        private static CcMine _cm;

        private static Network _ccNet;
        private static bool _ccLive;          // a shared world is played here right now (set by the tick, read first by every hook)
        private static bool _ccPassing;       // this module presses the Harvest / Quarter button for the player: let it through
        private static ushort _ccNo;
        private static float _ccNextWatch, _ccNextSweep;
        private static IntPtr _ccHudPtr; private static float _ccHudAt = -100f;
        // the carcass this game last worked under its claim: its vanishing is ours (CarcassSync) for a while, and a friend's
        // state for it is still older than our result for a moment after the claim was given back
        private static IntPtr _ccWorkedPtr; private static float _ccWorkedUntil, _ccGuardUntil;
        private static BodyHarvest _ccResend; private static float _ccResendAt;
        // the last refusal of a screen claim (for the test command's report)
        private static IntPtr _ccRefusalPtr; private static byte _ccRefusalBy = CcNobody; private static float _ccRefusalAt = -100f; private static bool _ccRefusalQuick;
        private static Panel_BodyHarvest _ccPanel; private static float _ccPanelAt = -100f; private static bool _ccPanelOldWay;

        // ---------------- counters for the state dump ----------------
        private static int _ccHooksOk, _ccHooksWanted;
        private static int CcAsked, CcGrantedN, CcRefusedN, CcQuickRefused, CcNoAnswer, CcDeferred, CcDeferredRun, CcReleased, CcLate,
            CcStale, CcResent, CcCloseCalls, CcGoneClosed, CcErrors, CcHostGranted, CcHostRefused, CcExpired, _ccLogs;
        private static string CcLast = "-";
        private static readonly HashSet<string> _ccSaid = new();
        private static float CcNow => Time.realtimeSinceStartup;

        private static void CcLog(string s)
        {
            int n = ++_ccLogs;
            if (n <= 400) CoopMod.Log("Carcass claims: " + s);
            else if (n == 401) CoopMod.Log("Carcass claims: more events are only counted (state line carcass_claims; said once)");
        }
        private static void CcOnce(string key, string s) { if (_ccSaid.Add(key)) CoopMod.Log("Carcass claims: " + s + " (said once)"); }
        private static void CcFault(string key, string s) { CcErrors++; CcOnce(key, s); }

        private static bool CcPresent(byte id)
        {
            try { return _ccNet != null && (id == _ccNet.LocalId || _ccNet.Remotes.ContainsKey(id)); } catch { return false; }
        }

        private static string CcNameOf(byte id)
        {
            try { if (_ccNet != null && _ccNet.Remotes.TryGetValue(id, out var r) && !string.IsNullOrWhiteSpace(r.Name) && r.Name != "?") return r.Name; } catch { }
            return null;
        }

        private static string CcWho(byte id) => id == CcNobody ? "nobody" : $"player {id}" + (CcNameOf(id) is string n ? $" ({n})" : "");

        // =====================================================================================================
        /// <summary>Called once from CoopMod (one line under the WP9 marker): hooks, messages, tick, test command.</summary>
        internal static void InstallCarcassClaims(CoopMod mod)
        {
            _ccNet = mod.Net;
            _ccNet.OnMessage += CcOnMessage;
            _ccNet.OnRemoteLeft += id => { try { CcOnLeft(id); } catch (Exception e) { CcFault("left", "a player left: " + e.Message); } };
            _ccNet.OnStopped += () => { try { CcReset(); } catch { } };
            CoopEvents.PlayerInWorld += (id, scene) => { try { CcOnPlayerInWorld(id, scene); } catch (Exception e) { CcFault("inworld", "a player changed place: " + e.Message); } };

            var h = mod.HarmonyInstance;
            CcHook(h, typeof(BodyHarvestInteraction), nameof(BodyHarvestInteraction.PerformInteraction), Type.EmptyTypes, nameof(CcPerformPre), null);
            CcHook(h, typeof(Panel_BodyHarvest), nameof(Panel_BodyHarvest.Enable), new[] { typeof(bool), typeof(BodyHarvest), typeof(bool), typeof(ComingFromScreenCategory) }, null, nameof(CcEnablePost));
            CcHook(h, typeof(Panel_BodyHarvest), nameof(Panel_BodyHarvest.OnHarvest), Type.EmptyTypes, nameof(CcHarvestPre), nameof(CcPressPost));
            CcHook(h, typeof(Panel_BodyHarvest), nameof(Panel_BodyHarvest.OnQuarter), Type.EmptyTypes, nameof(CcQuarterPre), nameof(CcPressPost));
            CcHook(h, typeof(Panel_BodyHarvest), "StartHarvest", new[] { typeof(int), typeof(string) }, nameof(CcJobPre), nameof(CcJobPost));
            CcHook(h, typeof(Panel_BodyHarvest), "StartQuarter", new[] { typeof(int), typeof(string) }, nameof(CcJobPre), nameof(CcJobPost));
            CoopMod.Log($"Carcass claims: {_ccHooksOk} of {_ccHooksWanted} hooks in place (one player at a time harvests or quarters a carcass; the host decides)");

            CoopMod.AddTick("Carcass claims", CcTick);
            TestHarness.Register("carcclaim", CcCommand);
            TestHarness.AddState("carcass_claims", CcStateText);
        }

        private static void CcHook(HarmonyLib.Harmony h, Type t, string name, Type[] args, string prefix, string postfix)
        {
            _ccHooksWanted++;
            try
            {
                var m = AccessTools.Method(t, name, args);
                if (m == null) { CoopMod.Log($"Carcass claims: {t.Name}.{name} is not in this game version: that path is not guarded"); return; }
                const BindingFlags F = BindingFlags.Static | BindingFlags.NonPublic;
                var self = typeof(ItemSync);
                HookGuard.Patch(h, m, prefix != null ? new HarmonyMethod(self.GetMethod(prefix, F)) : null, postfix != null ? new HarmonyMethod(self.GetMethod(postfix, F)) : null);
                _ccHooksOk++;
            }
            catch (Exception e) { CoopMod.Log($"Carcass claims: could not hook {t.Name}.{name}: {e.Message}"); }
        }

        private static void CcReset()
        {
            _ccTable.Clear(); _ccKnown.Clear(); _cm = null; _ccLive = false; _ccPassing = false;
            _ccWorkedPtr = IntPtr.Zero; _ccWorkedUntil = _ccGuardUntil = 0f; _ccResend = null;
            _ccRefusalPtr = IntPtr.Zero; _ccPanel = null;
        }

        // ---------------- hooks (each starts with one flag test: nothing happens outside a shared world) ----------------
        // Skips the game's code (the harvest screen never opens) only when the host has already told this game that a
        // friend works this carcass: the cleanest refusal, nothing to close afterwards (never a stuck screen).
        private static bool CcPerformPre(BodyHarvestInteraction __instance, ref bool __result)
        {
            if (!_ccLive) return true;
            try
            {
                var b = __instance.m_BodyHarvest;
                if (b == null || !CcWorldCarcass(b)) return true;
                var r = CcRefOf(b);
                byte holder = CcKnownHolder(r);
                if (holder == CcNobody) return true;
                CcQuickRefused++; CcRefusedN++;
                _ccRefusalPtr = b.Pointer; _ccRefusalBy = holder; _ccRefusalAt = CcNow; _ccRefusalQuick = true;
                CcLast = $"{r.Key} refused before its screen opened: {CcWho(holder)} works it";
                CcLog(CcLast);
                CcSayRefused(holder, b.Pointer);
                __result = false;
                return false;
            }
            catch (Exception e) { CcFault("perform", "the carcass check before its screen opens: " + e.Message); return true; }
        }

        // The harvest screen has just opened on a carcass: ask for it at once (the watch in the tick would find it too).
        private static void CcEnablePost(Panel_BodyHarvest __instance, bool __0, BodyHarvest __1)
        {
            if (!_ccLive || !__0) return;
            try
            {
                if (__1 == null || !__instance.IsEnabled()) return; // it did not open (too frozen, no tool ...): the watch looks again
                if (!CcWorldCarcass(__1, __instance)) return;
                CcStart(__1, false);
            }
            catch (Exception e) { CcFault("enable", "the harvest screen opened: " + e.Message); }
        }

        // Skips the game's code (the job does not start) while the host has given this carcass to a friend, or while its
        // answer is still on its way (then the press is made for the player as soon as the answer says yes): an
        // interrupted harvest keeps the part done, so a job stopped half-way by a late refusal would still copy meat.
        private static bool CcHarvestPre(Panel_BodyHarvest __instance) => CcGate(__instance, CcHarvest);
        private static bool CcQuarterPre(Panel_BodyHarvest __instance) => CcGate(__instance, CcQuarter);

        private static void CcPressPost(Panel_BodyHarvest __instance)
        {
            if (!_ccLive) return;
            try
            {
                var m = _cm;
                if (m == null || m.Test || !__instance.IsHarvestingOrQuartering()) return;
                var b = __instance.m_BodyHarvest;
                if (b != null && b.Pointer == m.Ptr) { m.Worked = true; m.WorkSeenAt = CcNow; }
            }
            catch { }
        }

        // Backstop under the buttons: a job start that came another way while the host has given the carcass to a friend
        // does not start (the screen is being closed anyway). Never while waiting for an answer: the buttons handle that.
        private static bool CcJobPre(Panel_BodyHarvest __instance)
        {
            if (!_ccLive || _ccPassing) return true;
            try
            {
                var m = _cm;
                if (m == null || m.Test || m.State != CcRefused) return true;
                var b = __instance.m_BodyHarvest;
                if (b == null || b.Pointer != m.Ptr) return true;
                CcLog($"a job on {m.R.Key} began past the buttons while {CcWho(m.Holder)} works it: not started");
                CcSayRefused(m.Holder, m.Ptr);
                return false; // the tick closes the screen (never from inside the game's own call)
            }
            catch { return true; }
        }

        // The job has really begun on the carcass we hold (also one begun through the game's confirmation box).
        private static void CcJobPost(Panel_BodyHarvest __instance)
        {
            if (!_ccLive) return;
            try
            {
                var m = _cm;
                if (m == null || m.Test || m.State == CcRefused) return;
                var b = __instance.m_BodyHarvest;
                if (b != null && b.Pointer == m.Ptr) { m.Worked = true; m.WorkSeenAt = CcNow; }
            }
            catch { }
        }

        private static bool CcGate(Panel_BodyHarvest p, byte action)
        {
            if (!_ccLive || _ccPassing) return true;
            try
            {
                var b = p.m_BodyHarvest;
                if (b == null) return true;
                var m = _cm;
                if (m == null || m.Test || m.Ptr != b.Pointer)
                {
                    // the screen's opening was not seen (another path): ask now
                    if (!CcWorldCarcass(b, p)) return true;
                    CcStart(b, false);
                    m = _cm;
                    if (m == null || m.Ptr != b.Pointer) return true;
                }
                if (m.State == CcGranted || m.State == CcAllowed) return true;
                if (m.State == CcRefused) { CcSayRefused(m.Holder, m.Ptr); return false; } // the tick is closing the screen
                if (CcNow - m.AskedAt >= CcAnswerWait) { CcAllow(m, "button"); return true; }
                if (m.Deferred == 0) CcDeferred++;
                m.Deferred = action; m.DeferredAt = CcNow;
                CcLast = $"{(action == CcQuarter ? "quarter" : "harvest")} press on {m.R.Key} waits for the host's answer";
                return false;
            }
            catch (Exception e) { CcFault("gate", "the harvest button check: " + e.Message); return true; }
        }

        // ---------------- the harvest screen ----------------
        /// <summary>The harvest screen while it is on screen, else null (asks the cheap "is it on" first: fetching a panel the game has not loaded would load it).</summary>
        private static Panel_BodyHarvest CcPanelUp()
        {
            try
            {
                if (!_ccPanelOldWay)
                {
                    bool on;
                    try { on = InterfaceManager.IsPanelEnabled<Panel_BodyHarvest>(); }
                    catch (Exception e)
                    {
                        _ccPanelOldWay = true;
                        CcOnce("panelway", $"whether the harvest screen is open cannot be asked cheaply ({e.Message}); the screen is fetched instead");
                        return CcPanelUp();
                    }
                    if (!on) return null;
                }
                float now = CcNow;
                if (_ccPanel == null || now - _ccPanelAt > 2f) { _ccPanel = InterfaceManager.GetPanel<Panel_BodyHarvest>(); _ccPanelAt = now; }
                var p = _ccPanel;
                return p != null && p.IsEnabled() ? p : null;
            }
            catch { return null; }
        }

        /// <summary>The (last fetched) harvest screen runs a job on this carcass although it does not count as on screen.</summary>
        private static bool CcHiddenJobOn(IntPtr ptr)
        {
            try
            {
                var p = _ccPanel;
                if (p == null) return false;
                var b = p.m_BodyHarvest;
                return b != null && b.Pointer == ptr && p.IsHarvestingOrQuartering();
            }
            catch { return false; }
        }

        /// <summary>The harvest screen if it is open on this carcass (and whether a harvest or quartering job runs on it).</summary>
        private static Panel_BodyHarvest CcPanelOn(IntPtr ptr, out bool working)
        {
            working = false;
            var p = CcPanelUp();
            if (p == null) return null;
            try
            {
                var b = p.m_BodyHarvest;
                if (b == null || b.Pointer != ptr) return null;
                try { working = p.IsHarvestingOrQuartering(); } catch { }
                return p;
            }
            catch { return null; }
        }

        /// <summary>
        /// Close a refused screen the way the player would: the game's own Cancel (it also stops a running job), then Back,
        /// at last switched off (only when no job runs). Called again by the tick every half second until it is gone; the
        /// screen's buttons do nothing meanwhile.
        /// </summary>
        private static void CcEnforce(CcMine m)
        {
            if (m == null || m.Test) return;
            float now = CcNow;
            if (now < m.NextCloseAt) return;
            m.NextCloseAt = now + 0.5f;
            try
            {
                var p = CcPanelOn(m.Ptr, out bool working);
                if (p == null) return;
                m.CloseTries++; CcCloseCalls++;
                if (m.CloseTries <= 2 || working) p.OnCancel();
                else if (m.CloseTries <= 4) p.OnBack();
                else if (m.CloseTries <= 6) p.Enable(false);
                else if (!m.SaidStuck) { m.SaidStuck = true; CcLog($"the harvest screen on {m.R.Key} is still open after {m.CloseTries - 1} tries; its Harvest and Quarter buttons do nothing"); }
                if (m.CloseTries == 1 || m.CloseTries == 3 || m.CloseTries == 5)
                    CcLog($"closing the harvest screen on {m.R.Key} ({(m.CloseTries <= 2 || working ? "Cancel" : m.CloseTries <= 4 ? "Back" : "switched off")}, try {m.CloseTries})");
            }
            catch (Exception e) { CcFault("close", "closing the harvest screen: " + e.Message); }
        }

        private static void CcSayRefused(byte holder, IntPtr ptr)
        {
            float now = CcNow;
            if (ptr == _ccHudPtr && now - _ccHudAt < 3f) return;
            _ccHudPtr = ptr; _ccHudAt = now;
            string n = CcNameOf(holder);
            CoopMod.Hud(n != null ? L.T($"{n} şu an bunu yüzüyor", $"{n} is harvesting this right now")
                                  : L.T("Arkadaşın şu an bunu yüzüyor", "Your friend is harvesting this right now"));
            try { GameAudioManager.PlayGUIError(); } catch (Exception e) { CcOnce("guierr", "the game's \"no\" sound: " + e.Message); }
        }

        // ---------------- this game's claim ----------------
        private static void CcStart(BodyHarvest b, bool test, float testSeconds = 0f)
        {
            float now = CcNow;
            var ptr = b.Pointer;
            var m = _cm;
            if (m != null)
            {
                if (!test && !m.Test && m.Ptr == ptr)
                {
                    // the screen opened again on the carcass we hold (or are about to give back): keep it
                    // (refused: the tick closes it again)
                    m.ClosedAt = -1f;
                    return;
                }
                CcReleaseMine(test ? "a test claim" : "another carcass");
            }
            m = new CcMine { R = CcRefOf(b), Ptr = ptr, B = b, No = ++_ccNo, AskedAt = now, KeepAt = now, Test = test, TestUntil = now + testSeconds };
            _cm = m;
            CcAsked++;
            if (_ccNet.Mode == NetMode.Host)
            {
                CcVerdict(m, CcHostAsk(_ccNet.LocalId, m.No, m.R));
                return;
            }
            // what the host has already told everybody answers at once (a test claim always asks: that is what it tests)
            if (!test)
            {
                byte known = CcKnownHolder(m.R);
                if (known != CcNobody) { CcQuickRefused++; CcVerdict(m, known); return; }
            }
            CcSend(CcAsk, m.No, _ccNet.LocalId, m.R);
        }

        private static void CcSend(byte op, ushort no, byte id, in CarcRef r)
        {
            try
            {
                if (_ccNet == null || !_ccNet.IsConnected) return;
                var w = _ccNet.Begin(Msg.CarcassClaim);
                w.Put(op); w.Put(no); w.Put(id); r.Write(w);
                _ccNet.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { CcFault("send", "sending a carcass claim: " + e.Message); }
        }

        private static void CcVerdict(CcMine m, byte holder)
        {
            if (holder == _ccNet.LocalId)
            {
                if (m.State == CcPending || m.State == CcAllowed)
                {
                    bool late = m.State == CcAllowed;
                    m.State = CcGranted; m.Holder = holder; CcGrantedN++;
                    CcLast = $"{m.R.Key} is ours{(late ? " (the answer came after we went on)" : "")}{(m.Test ? " (test)" : "")}";
                    CcLog(CcLast);
                }
                return;
            }
            // a refusal stands for this claim's whole life (an answer still on its way never makes it ours again): the
            // player simply tries again once the friend is done
            if (m.State == CcRefused) return;
            bool working = (m.State == CcGranted || m.State == CcAllowed) && !m.Test && (m.Worked || CcPanelOn(m.Ptr, out bool w) != null && w);
            m.State = CcRefused; m.Holder = holder; m.Deferred = 0; CcRefusedN++;
            CcLast = $"{m.R.Key} refused: {CcWho(holder)} works it{(m.Test ? " (test)" : "")}";
            if (working)
            {
                CcLate++;
                CcLog(CcLast + "; WARNING our job on it had already begun (no answer in time, or our claim had run out at the host): it is stopped now, the part done is kept");
            }
            else CcLog(CcLast);
            if (m.Test) return;
            _ccRefusalPtr = m.Ptr; _ccRefusalBy = holder; _ccRefusalAt = CcNow; _ccRefusalQuick = false;
            CcSayRefused(holder, m.Ptr);
            // closed by the tick's next look (a tenth of a second): this can be called from inside the game's own opening of
            // the screen, where closing it at once would leave the game's call half done
            m.NextCloseAt = 0f;
        }

        private static void CcAllow(CcMine m, string where)
        {
            if (m.State != CcPending) return;
            m.State = CcAllowed; CcNoAnswer++;
            CcLast = $"no answer from the host about {m.R.Key} in {CcAnswerWait.ToString("0.0", CultureInfo.InvariantCulture)} s: going on ({where})";
            CcLog(CcLast);
        }

        private static void CcKeep(CcMine m, float now)
        {
            if (m.State == CcRefused || m.State == CcPending || now - m.KeepAt < CcKeepEvery) return;
            m.KeepAt = now;
            if (_ccNet.Mode == NetMode.Host)
            {
                byte h = CcHostAsk(_ccNet.LocalId, m.No, m.R);
                if (h != _ccNet.LocalId) CcVerdict(m, h);
            }
            else CcSend(CcAsk, m.No, _ccNet.LocalId, m.R);
        }

        /// <summary>Give back what this game holds: first what it changed on the carcass goes out, then the claim (same ordered channel).</summary>
        private static void CcReleaseMine(string why)
        {
            var m = _cm; _cm = null;
            if (m == null) return;
            if (m.Worked) { _ccWorkedPtr = m.Ptr; _ccWorkedUntil = CcNow + 5f; _ccGuardUntil = CcNow + 1f; }
            if (m.State == CcRefused) return; // never ours: nothing to give back
            try { Instance?.FlushCarcassesNow(); } catch (Exception e) { CcFault("flush", "sending what is left on a carcass before its claim ends: " + e.Message); }
            if (m.IgnoredRemote) Instance?.CcResendNow(m.B, "kept: an older state from elsewhere was not applied during our work");
            try
            {
                if (_ccNet.Mode == NetMode.Host) CcHostRelease(_ccNet.LocalId, m.No, m.R);
                else CcSend(CcRelease, m.No, _ccNet.LocalId, m.R);
            }
            catch (Exception e) { CcFault("release", "giving a carcass claim back: " + e.Message); }
            CcReleased++;
            CcLast = $"{m.R.Key} given back ({why})";
            CcLog(CcLast);
        }

        /// <summary>Our carcass state once more (after a friend's older one was not applied): everybody ends with ours.</summary>
        private void CcResendNow(BodyHarvest b, string why)
        {
            try
            {
                if (b == null || !IsCarcass(b)) return;
                SendCarcass(b, why);
                var s = SigOf(b);
                if (_carcass.TryGetValue(b.Pointer, out var old)) s.RemoteAt = old.RemoteAt;
                _carcass[b.Pointer] = s; // the watch must not take it for news
                CcResent++;
            }
            catch (Exception e) { CcFault("resend", "sending our carcass state again: " + e.Message); }
        }

        /// <summary>(CarcassSync) Did this game just work this carcass under its claim? Then its vanishing is ours to tell.</summary>
        private static bool CcWorkedOn(IntPtr ptr)
        {
            var m = _cm;
            if (m != null && !m.Test && m.Ptr == ptr && m.Worked && (m.State == CcGranted || m.State == CcAllowed)) return true;
            return ptr != IntPtr.Zero && ptr == _ccWorkedPtr && CcNow < _ccWorkedUntil;
        }

        /// <summary>
        /// (CarcassOp) A friend's state for the carcass this game works under its claim: nobody else may change it now, so it
        /// is older than our work (typically the host's first roll arriving late). Not applied; our result goes out instead.
        /// </summary>
        private static bool CcStaleForUs(BodyHarvest b)
        {
            if (!_ccLive || b == null) return false;
            try
            {
                var ptr = b.Pointer;
                float now = CcNow;
                var m = _cm;
                bool stale = false;
                if (m != null && !m.Test && m.Ptr == ptr && (m.State == CcGranted || m.State == CcAllowed))
                {
                    stale = m.Worked || (CcPanelOn(ptr, out bool working) != null && working);
                    if (stale) m.IgnoredRemote = true;
                }
                else if (ptr == _ccWorkedPtr && now < _ccGuardUntil)
                {
                    stale = true;
                    _ccResend = b; _ccResendAt = now + 0.2f; // after this apply is over (no sends from inside it)
                }
                if (!stale) return false;
                CcStale++;
                CcLog($"a carcass state from elsewhere for {CcRefOf(b).Key} came while this game works it under its claim: not applied (ours goes out)");
                return true;
            }
            catch { return false; }
        }

        /// <summary>(CarcassOp) A friend's "used up" for the carcass our harvest screen is on: the screen is closed first (never a screen on a removed carcass).</summary>
        private static void CcBeforeRemoteGone(BodyHarvest b)
        {
            if (!_ccLive || b == null) return;
            try
            {
                var p = CcPanelOn(b.Pointer, out bool working);
                if (p == null) return;
                CcGoneClosed++;
                CcLog($"a friend used up the carcass our harvest screen is on{(working ? " while our job ran" : "")}: closing the screen first");
                try { p.OnCancel(); } catch { }
                try { if (p.IsEnabled()) p.Enable(false); } catch { }
            }
            catch (Exception e) { CcFault("gone", "closing the harvest screen on a removed carcass: " + e.Message); }
        }

        // ---------------- host: the table ----------------
        /// <summary>Host: who works this carcass now, as answered to player `by` (by itself = granted). First asker wins.</summary>
        private static byte CcHostAsk(byte by, ushort no, in CarcRef r)
        {
            float now = CcNow;
            foreach (var c in _ccTable)
                if (c.By != by && now - c.At <= CcTimeout && CcPresent(c.By) && CcSame(c.R, r)) { CcHostRefused++; return c.By; }
            CcHeld mine = null;
            for (int i = _ccTable.Count - 1; i >= 0; i--)
            {
                var c = _ccTable[i];
                if (c.By != by)
                {
                    // run out or its holder gone, on this very carcass: the new holder's notice below replaces it
                    if (CcSame(c.R, r)) _ccTable.RemoveAt(i);
                    continue;
                }
                if (mine == null && (c.No == no || CcSame(c.R, r))) { mine = c; continue; }
                _ccTable.RemoveAt(i); // one carcass per player at a time: its older one is free again
                CcNoticeAll(CcNobody, c.R);
            }
            if (mine != null) { mine.At = now; mine.No = no; return by; }
            _ccTable.Add(new CcHeld { By = by, No = no, R = r, At = now });
            CcHostGranted++;
            CcLog($"host: {r.Key} in {r.Scene} given to {CcWho(by)}");
            CcNoticeAll(by, r);
            return by;
        }

        /// <summary>
        /// Host: player `by` gives back its claim number `no`. By the number only: a late give-back of an earlier claim on
        /// the same carcass (its screen closed before the answer came, then opened again) must not free the newer one.
        /// </summary>
        private static void CcHostRelease(byte by, ushort no, in CarcRef r)
        {
            for (int i = _ccTable.Count - 1; i >= 0; i--)
            {
                var c = _ccTable[i];
                if (c.By != by || c.No != no) continue;
                _ccTable.RemoveAt(i);
                CcNoticeAll(CcNobody, c.R);
                CcLog($"host: {c.R.Key} is free again ({CcWho(by)} gave it back)");
            }
        }

        /// <summary>Host: tell every client who works this carcass now (CcNobody = free).</summary>
        private static void CcNoticeAll(byte holder, in CarcRef r)
        {
            try
            {
                if (!_ccNet.IsConnected || _ccNet.Remotes.Count == 0) return;
                var w = _ccNet.Begin(Msg.CarcassClaim);
                w.Put(CcNotice); w.Put((ushort)0); w.Put(holder); r.Write(w);
                _ccNet.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { CcFault("notice", "telling who works a carcass: " + e.Message); }
        }

        /// <summary>Host, once a second (also in menus): claims nobody renewed, or whose holder is gone, are free again.</summary>
        private static void CcSweep(float now)
        {
            if (now < _ccNextSweep || _ccTable.Count == 0) return;
            _ccNextSweep = now + 1f;
            for (int i = _ccTable.Count - 1; i >= 0; i--)
            {
                var c = _ccTable[i];
                bool gone = !CcPresent(c.By);
                if (!gone && now - c.At <= CcTimeout) continue;
                _ccTable.RemoveAt(i);
                CcExpired++;
                CcNoticeAll(CcNobody, c.R);
                CcLog($"host: the claim of {CcWho(c.By)} on {c.R.Key} {(gone ? "ended: that player is gone" : "ran out (not renewed)")}");
            }
        }

        /// <summary>Who works this carcass, as far as this game knows without asking (never itself; CcNobody = nobody).</summary>
        private static byte CcKnownHolder(in CarcRef r)
        {
            float now = CcNow;
            if (_ccNet.Mode == NetMode.Host)
            {
                foreach (var c in _ccTable)
                    if (c.By != _ccNet.LocalId && now - c.At <= CcTimeout && CcPresent(c.By) && CcSame(c.R, r)) return c.By;
                return CcNobody;
            }
            foreach (var k in _ccKnown)
                if (k.Holder != _ccNet.LocalId && now - k.At < 120f && CcPresent(k.Holder) && CcSame(k.R, r)) return k.Holder;
            return CcNobody;
        }

        // ---------------- messages and session events ----------------
        private static void CcOnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.CarcassClaim) return;
            try
            {
                byte op = r.GetByte(); ushort no = r.GetUShort(); byte id = r.GetByte(); var cr = CarcRef.Read(r);
                if (_ccNet.Mode == NetMode.Host)
                {
                    // a client asks or gives back for itself only (from = its real id)
                    if (op == CcAsk)
                    {
                        // (as r1 did for the other claims) an ask kept while the host loaded a region can come after that player's "left"
                        if (!_ccNet.Remotes.ContainsKey(from)) return;
                        byte holder = CcHostAsk(from, no, cr);
                        var w = _ccNet.Begin(Msg.CarcassClaim);
                        w.Put(CcAnswer); w.Put(no); w.Put(holder); cr.Write(w);
                        _ccNet.SendTo(from, w, DeliveryMethod.ReliableOrdered);
                        if (holder != from) CcLog($"host: {CcWho(from)} asked for {cr.Key}: {CcWho(holder)} works it");
                    }
                    else if (op == CcRelease) CcHostRelease(from, no, cr);
                    return;
                }
                if (op == CcNotice) CcOnNotice(id, cr);
                else if (op == CcAnswer) CcOnAnswer(no, id, cr);
            }
            catch (Exception e) { CcFault("msg", "a carcass claim message: " + e.Message); }
        }

        private static void CcOnNotice(byte holder, in CarcRef r)
        {
            for (int i = _ccKnown.Count - 1; i >= 0; i--) if (CcSame(_ccKnown[i].R, r)) _ccKnown.RemoveAt(i);
            if (holder == CcNobody || holder == _ccNet.LocalId) return;
            _ccKnown.Add(new CcSeen { Holder = holder, R = r, At = CcNow });
            if (_ccKnown.Count > 64) _ccKnown.RemoveAt(0);
            // the host gave the carcass we are at to a friend (our claim ran out there, or we went on without an answer)
            var m = _cm;
            if (m != null && !m.Test && m.State != CcRefused && CcPresent(holder) && CcSame(m.R, r)) CcVerdict(m, holder);
        }

        private static void CcOnAnswer(ushort no, byte holder, in CarcRef r)
        {
            if (holder != CcNobody && holder != _ccNet.LocalId) CcOnNotice(holder, r);
            var m = _cm;
            if (m == null || m.No != no)
            {
                // granted something this game no longer wants (its screen closed before the answer came): give it back at once
                if (holder == _ccNet.LocalId) CcSend(CcRelease, no, _ccNet.LocalId, r);
                return;
            }
            CcVerdict(m, holder);
        }

        private static void CcOnLeft(byte id)
        {
            if (_ccNet == null) return;
            if (_ccNet.Mode == NetMode.Host)
            {
                for (int i = _ccTable.Count - 1; i >= 0; i--)
                {
                    var c = _ccTable[i];
                    if (c.By != id) continue;
                    _ccTable.RemoveAt(i);
                    CcNoticeAll(CcNobody, c.R);
                    CcLog($"host: player {id} left: {c.R.Key} is free again");
                }
            }
            for (int i = _ccKnown.Count - 1; i >= 0; i--) if (_ccKnown[i].Holder == id) _ccKnown.RemoveAt(i);
        }

        /// <summary>A friend is in that scene now (PlayerWatch): the host frees what they held elsewhere and tells them who works what there.</summary>
        private static void CcOnPlayerInWorld(byte id, string scene)
        {
            if (_ccNet == null || _ccNet.Mode != NetMode.Host || id == _ccNet.LocalId) return;
            for (int i = _ccTable.Count - 1; i >= 0; i--)
            {
                var c = _ccTable[i];
                if (c.By != id || c.R.Scene == scene) continue;
                _ccTable.RemoveAt(i);
                CcNoticeAll(CcNobody, c.R);
                CcLog($"host: player {id} changed place: {c.R.Key} is free again");
            }
            foreach (var c in _ccTable)
            {
                if (c.R.Scene != scene || c.By == id) continue;
                var w = _ccNet.Begin(Msg.CarcassClaim);
                w.Put(CcNotice); w.Put((ushort)0); w.Put(c.By); c.R.Write(w);
                _ccNet.SendTo(id, w, DeliveryMethod.ReliableOrdered);
            }
        }

        // ---------------- every frame ----------------
        private static void CcTick(string scene)
        {
            var net = _ccNet;
            if (net == null) return;
            if (net.Mode == NetMode.Off)
            {
                if (_cm != null || _ccTable.Count > 0 || _ccKnown.Count > 0) CcReset();
                _ccLive = false;
                return;
            }
            float now = CcNow;
            if (net.Mode == NetMode.Host) { try { CcSweep(now); } catch (Exception e) { CcFault("sweep", "the host's claim sweep: " + e.Message); } }
            bool live = false;
            try { live = scene != null && net.IsConnected && Instance != null && Instance.SharedWorld; } catch { }
            _ccLive = live;
            var m = _cm;
            // a change of place (or the world not shared here any more): whatever this game held there is over
            if (m != null && (!live || m.R.Scene != scene))
            {
                try { CcReleaseMine(scene == null ? "a loading screen or the menu" : !live ? "the world is not shared here now" : "changed place"); }
                catch (Exception e) { CcFault("leave", "giving a claim back on a change of place: " + e.Message); }
            }
            if (!live) return;
            if (_ccResend != null && now >= _ccResendAt)
            {
                var b = _ccResend; _ccResend = null;
                Instance?.CcResendNow(b, "kept: a friend's older state came in just after our work");
            }
            if (now < _ccNextWatch) return;
            _ccNextWatch = now + 0.1f;
            try { CcWatch(now); } catch (Exception e) { CcFault("watch", "the harvest screen watch: " + e.Message); }
        }

        /// <summary>Ten times a second: the screen's carcass, the answer's wait, renewals, the waiting button press, giving back.</summary>
        private static void CcWatch(float now)
        {
            var p = CcPanelUp();
            BodyHarvest pb = null; IntPtr pptr = IntPtr.Zero;
            try { if (p != null) { pb = p.m_BodyHarvest; if (pb != null) pptr = pb.Pointer; } } catch { pb = null; }
            var m = _cm;
            // the screen is open on a carcass we have not asked for (its opening hook did not see it)
            if (pb != null && (m == null || m.Test || m.Ptr != pptr) && CcWorldCarcass(pb, p)) { CcStart(pb, false); m = _cm; }
            if (m == null) return;
            if (m.Test)
            {
                if (m.State == CcRefused) { _cm = null; return; }
                if (m.State == CcPending && now - m.AskedAt >= CcAnswerWait) CcAllow(m, "test");
                if (now >= m.TestUntil) { CcReleaseMine("test claim over"); return; }
                CcKeep(m, now);
                return;
            }
            bool onIt = pb != null && pptr == m.Ptr;
            if (m.State == CcRefused)
            {
                if (onIt) CcEnforce(m); else _cm = null; // closed: it never was ours, nothing to give back
                return;
            }
            if (m.State == CcPending && now - m.AskedAt >= CcAnswerWait) CcAllow(m, "screen");
            // should the game hide the screen while its job runs (the hands' animation), the job still holds the carcass
            // (for a minute at most after the job was last seen on screen: a flag left over on a closed screen never holds it)
            if (!onIt && now - m.WorkSeenAt < 60f && CcHiddenJobOn(m.Ptr)) { m.ClosedAt = -1f; CcKeep(m, now); return; }
            if (onIt)
            {
                m.ClosedAt = -1f;
                bool working = false;
                try { working = p.IsHarvestingOrQuartering(); } catch { }
                if (working) { m.Worked = true; m.WorkSeenAt = now; }
                CcKeep(m, now);
                if (m.Deferred != 0 && m.State != CcPending) CcRunDeferred(m, p, working);
                return;
            }
            // the screen closed (done or cancelled) or shows another carcass: give it back a moment later, once what is
            // left on the carcass has surely gone out (the flush in CcReleaseMine sends it first in any case)
            if (m.ClosedAt < 0f) { m.ClosedAt = now; return; }
            if (now - m.ClosedAt >= CcReleaseDelay) CcReleaseMine(m.Worked ? "done" : "screen closed");
        }

        /// <summary>The Harvest / Quarter press that waited for the host's answer is made now, the way the button makes it.</summary>
        private static void CcRunDeferred(CcMine m, Panel_BodyHarvest p, bool working)
        {
            byte act = m.Deferred; m.Deferred = 0;
            if (working || CcNow - m.DeferredAt > 5f) return; // already at work, or pressed long ago: the player presses again if still wanted
            _ccPassing = true;
            try
            {
                if (act == CcQuarter) p.OnQuarter(); else p.OnHarvest();
                CcDeferredRun++;
                CcLog($"the {(act == CcQuarter ? "quarter" : "harvest")} press on {m.R.Key} that waited for the host's answer was made now ({(m.State == CcGranted ? "granted" : "no answer: going on")})");
            }
            catch (Exception e) { CcFault("deferred", "pressing the harvest button for the player: " + e.Message); }
            finally { _ccPassing = false; }
        }

        // ---------------- test command and state line ----------------
        private static readonly List<BodyHarvest> _ccListed = new();

        private static string CcWord(byte st) => st == CcGranted ? "granted" : st == CcRefused ? "refused" : st == CcAllowed ? "allowed(no answer)" : "pending";

        private static string CcMineText()
        {
            var m = _cm;
            if (m == null) return "-";
            return $"{m.R.Key}:{CcWord(m.State)}{(m.State == CcRefused ? ":" + m.Holder : "")}{(m.Worked ? ":worked" : "")}{(m.Test ? ":test" : "")}{(m.Deferred != 0 ? ":press_waiting" : "")}{(m.ClosedAt >= 0f ? ":closing" : "")}:{(CcNow - m.AskedAt).ToString("0.0", CultureInfo.InvariantCulture)}s";
        }

        private static string CcStateText()
        {
            var sb = new StringBuilder();
            sb.Append($"live={_ccLive} hooks={_ccHooksOk}/{_ccHooksWanted} mine={CcMineText()}");
            sb.Append($" asked={CcAsked} granted={CcGrantedN} refused={CcRefusedN} quick_refused={CcQuickRefused} no_answer={CcNoAnswer} deferred={CcDeferred} deferred_run={CcDeferredRun}");
            sb.Append($" released={CcReleased} late_refusals={CcLate} stale_ignored={CcStale} resent={CcResent} close_calls={CcCloseCalls} gone_closed={CcGoneClosed} errors={CcErrors}");
            float now = CcNow;
            if (_ccNet != null && _ccNet.Mode == NetMode.Host)
            {
                sb.Append($" host_granted={CcHostGranted} host_refused={CcHostRefused} expired={CcExpired} table={_ccTable.Count}");
                foreach (var c in _ccTable) sb.Append($" [{c.By}:{c.R.Key}:{(now - c.At).ToString("0.0", CultureInfo.InvariantCulture)}s]");
            }
            else
            {
                sb.Append($" known={_ccKnown.Count}");
                foreach (var k in _ccKnown) sb.Append($" [{k.Holder}:{k.R.Key}]");
            }
            sb.Append($" last={CcLast}");
            return sb.ToString();
        }

        private static List<(BodyHarvest B, float D)> CcNear(Vector3 from, float radius)
        {
            var res = new List<(BodyHarvest, float)>();
            foreach (var b in UnityEngine.Object.FindObjectsOfType<BodyHarvest>())
            {
                try
                {
                    if (b == null || !IsCarcass(b)) continue;
                    float d = Vector3.Distance(b.transform.position, from);
                    if (d <= radius) res.Add((b, d));
                }
                catch { }
            }
            res.Sort((x, y) => x.Item2.CompareTo(y.Item2));
            return res;
        }

        /// <summary>target: #n (from this game's last list), a part of the animal's kind, or nothing / "nearest" (within 10 m).</summary>
        private static BodyHarvest CcResolve(string t, Vector3 from, out string why)
        {
            why = null;
            if (string.Equals(t, "nearest", StringComparison.OrdinalIgnoreCase)) t = null;
            if (!string.IsNullOrEmpty(t) && t[0] == '#' && int.TryParse(t.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            {
                if (n < 1 || n > _ccListed.Count) { why = $"no #{n} in this game's last list ({_ccListed.Count} carcasses): run carcclaim list first"; return null; }
                var lb = _ccListed[n - 1];
                try { if (lb != null && IsCarcass(lb)) return lb; } catch { }
                why = $"#{n} is no carcass any more"; return null;
            }
            BodyHarvest best = null; float bestD = 10f;
            foreach (var (b, d) in CcNear(from, 10f))
            {
                try
                {
                    if (!string.IsNullOrEmpty(t) && KindOf(b.gameObject).IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (d < bestD) { bestD = d; best = b; }
                }
                catch { }
            }
            if (best == null) why = $"no carcass{(string.IsNullOrEmpty(t) ? "" : " like " + t)} within 10 m (tpcarcass <kind> 1.5 first)";
            return best;
        }

        private static BodyHarvestInteraction CcInteractionOf(BodyHarvest b)
        {
            BodyHarvestInteraction bi = null;
            try { bi = b.GetComponent<BodyHarvestInteraction>(); } catch { }
            if (bi == null) { try { bi = b.GetComponentInChildren<BodyHarvestInteraction>(); } catch { } }
            if (bi == null) { try { bi = b.GetComponentInParent<BodyHarvestInteraction>(); } catch { } }
            return bi;
        }

        private static string CcClaimOn(IntPtr ptr)
        {
            var m = _cm;
            if (m != null && !m.Test && m.Ptr == ptr) return CcWord(m.State) + (m.State == CcRefused ? " by " + CcWho(m.Holder) : "");
            if (ptr == _ccRefusalPtr && CcNow - _ccRefusalAt < 15f) return (_ccRefusalQuick ? "refused before the screen opened, by " : "refused by ") + CcWho(_ccRefusalBy);
            return "none";
        }

        // carcclaim list [m] | ask [#n|kind] [seconds] | release | open [#n|kind] | press harvest|quarter | close | state
        private static TestHarness.Res CcCommand(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
            if (sub == "state") return TestHarness.Ok(CcStateText());
            if (sub == "release")
            {
                var m = _cm;
                if (m == null) return TestHarness.Ok("nothing held");
                string k = m.R.Key, st = CcWord(m.State);
                CcReleaseMine("test command");
                return TestHarness.Ok($"{k} given back (it was {st})");
            }
            if (!WorldSync.InGame()) return TestHarness.Fail("not in game");
            var me = GameManager.GetPlayerTransform();
            if (me == null) return TestHarness.Fail("no player");
            var inv = CultureInfo.InvariantCulture;
            switch (sub)
            {
                case "list":
                {
                    float radius = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, inv, out var v) ? Mathf.Clamp(v, 1f, 500f) : 15f;
                    var rows = CcNear(me.position, radius);
                    _ccListed.Clear();
                    var sb = new StringBuilder();
                    sb.Append($"live={_ccLive} carcasses={rows.Count} within {radius.ToString("0", inv)} m");
                    int i = 0;
                    foreach (var (b, d) in rows)
                    {
                        _ccListed.Add(b); i++;
                        var cr = CcRefOf(b); var s = SigOf(b);
                        var m = _cm;
                        string holder = m != null && m.Ptr == b.Pointer && (m.State == CcGranted || m.State == CcAllowed) ? "me" : CcKnownHolder(cr) is byte h && h != CcNobody ? h.ToString(inv) : "-";
                        sb.Append($" | #{i} {cr.Key} meat={(s.MeatG / 1000f).ToString("0.00", inv)} hide={s.Hide} gut={s.Gut} dist={d.ToString("0.0", inv)} works_it={holder}");
                    }
                    sb.Append(" | mine=").Append(CcMineText());
                    return TestHarness.Ok(sb.ToString());
                }
                case "ask":
                {
                    if (!_ccLive) return TestHarness.Fail("no shared world is being played here");
                    if (CcPanelUp() != null) return TestHarness.Fail("the harvest screen is open: its own claim counts (carcclaim close first)");
                    var b = CcResolve(a.Length > 1 ? a[1] : null, me.position, out string why);
                    if (b == null) return TestHarness.Fail(why);
                    float secs = a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, inv, out var s2) ? Mathf.Clamp(s2, 1f, 600f) : 20f;
                    CcStart(b, true, secs);
                    var m = _cm;
                    if (m == null) return TestHarness.Fail("the claim could not be started");
                    return TestHarness.Until(CcAnswerWait + 2f, () => m.State != CcPending, _ =>
                    {
                        if (m.State == CcGranted) return TestHarness.Ok($"{m.R.Key} granted (held {secs.ToString("0", inv)} s, renewed every {CcKeepEvery.ToString("0", inv)} s; carcclaim release gives it back)");
                        if (m.State == CcRefused) return TestHarness.Ok($"{m.R.Key} refused: {CcWho(m.Holder)} works it");
                        return TestHarness.Fail($"{m.R.Key}: no answer from the host ({CcWord(m.State)})");
                    });
                }
                case "open":
                {
                    if (!_ccLive) return TestHarness.Fail("no shared world is being played here");
                    string blocked = TestHarness.GuardBlocked();
                    if (blocked != null) return TestHarness.Fail(blocked);
                    var b = CcResolve(a.Length > 1 ? a[1] : null, me.position, out string why);
                    if (b == null) return TestHarness.Fail(why);
                    var ptr = b.Pointer; string key = CcRefOf(b).Key; float t0 = CcNow;
                    var bi = CcInteractionOf(b);
                    bool opened; string how;
                    // the player's own way in: the game opens its screen (or our check refuses it); all after that is the real path
                    try
                    {
                        if (bi != null) { opened = bi.PerformInteraction(); how = "interaction"; }
                        else { b.InteractWithBodyHarvest(false); opened = true; how = "InteractWithBodyHarvest"; }
                    }
                    catch (Exception e) { return TestHarness.Fail("opening the harvest screen: " + e.Message); }
                    return TestHarness.Until(6f, () =>
                    {
                        var m = _cm;
                        if (m != null && !m.Test && m.Ptr == ptr && (m.State == CcGranted || m.State == CcAllowed)) return true;
                        // refused (before it opened, or by the host's answer): done once the screen is closed again
                        return _ccRefusalPtr == ptr && _ccRefusalAt >= t0 && CcPanelOn(ptr, out _) == null;
                    }, _ =>
                    {
                        bool screen = CcPanelOn(ptr, out _) != null;
                        return TestHarness.Ok($"{key} {how}={opened} screen={(screen ? "open" : "closed")} claim={CcClaimOn(ptr)}");
                    });
                }
                case "press":
                {
                    string act = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                    if (act != "harvest" && act != "quarter") return TestHarness.Fail("usage: carcclaim press harvest|quarter");
                    var p = CcPanelUp();
                    if (p == null) return TestHarness.Fail("the harvest screen is not open (carcclaim open first)");
                    bool was = false; try { was = p.IsHarvestingOrQuartering(); } catch { }
                    if (was) return TestHarness.Fail("a job already runs on the harvest screen");
                    int ran0 = CcDeferredRun;
                    // pressed the way the button presses it: through the claim check (a refused claim does nothing)
                    try { if (act == "quarter") p.OnQuarter(); else p.OnHarvest(); }
                    catch (Exception e) { return TestHarness.Fail($"pressing {act}: " + e.Message); }
                    return TestHarness.Later(1f, () =>
                    {
                        var p2 = CcPanelUp();
                        bool working = false; try { working = p2 != null && p2.IsHarvestingOrQuartering(); } catch { }
                        var m = _cm;
                        string claim = m == null ? "none" : CcWord(m.State) + (m.State == CcRefused ? " by " + CcWho(m.Holder) : "") + (m.Deferred != 0 ? ", press waiting" : "");
                        return TestHarness.Ok($"{act} pressed: job={(working ? "running" : "not started")} screen={(p2 != null ? "open" : "closed")} claim={claim} press_made_after_answer={CcDeferredRun > ran0}");
                    });
                }
                case "close":
                {
                    var p = CcPanelUp();
                    if (p == null) return TestHarness.Ok("the harvest screen was not open");
                    try { p.OnCancel(); } catch (Exception e) { return TestHarness.Fail("Cancel: " + e.Message); }
                    return TestHarness.Until(2f, () => CcPanelUp() == null, ok => ok
                        ? TestHarness.Ok("closed with the game's Cancel; the claim is given back a second later")
                        : TestHarness.Fail("still open after the game's Cancel"));
                }
            }
            return TestHarness.Fail("usage: carcclaim list [m] | ask [#n|kind] [seconds] | release | open [#n|kind] | press harvest|quarter | close | state");
        }
    }
}
