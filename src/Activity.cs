using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// What the local player is doing right now (0.15), so the friends' games can show it on this player's figure:
    /// harvesting a carcass, breaking something down, crafting, reading, aiming, struggling with a wolf, climbing...
    /// (the list is ActivityKind in Contracts.cs). It is worked out ten times a second from what the game itself
    /// keeps: the control mode of the player, the state of the first-person hands, and the panels of the jobs that
    /// are really running (an open menu alone is no job: the inventory is not crafting). It goes out with the player
    /// state (two bytes at the end of Msg.PlayerState), and RemotePlayers/Figure pose the friend's figure from it.
    ///
    /// Nothing here changes the game: every signal is only read, each one in its own try/catch ("probe"); a probe
    /// that keeps failing on this game version is switched off, said once, and counted for the state dump.
    /// The one thing that cannot be read is what the game's general progress bar is for (eating, a rock cache,
    /// fishing...): a few postfix hooks on the methods that start those jobs leave a tag for the bar that follows.
    /// Other modules that know better call ActivityApi.SetLocal (reviving a friend, reading): that wins while it lasts.
    ///
    /// The args sent with a kind (what the figure needs to know more):
    ///   Harvest 0 cutting, 1 quartering | BreakDown 0 hacking with a tool, 1 sawing, 2 bare hands
    ///   Craft 0 out of the pack, 1 at a workbench or forge | Repair 0 mending or sewing, 1 sharpening, 2 cleaning a gun
    ///   Cook 0 at a fire on the ground, 1 at a stove (a raised fire) | StartFire 0 laying it, 1 the match struck
    ///   Fish 0 jigging, 1 a fish on | EatDrink 0 eating, 1 drinking | Aim WeaponArg | Struggle AnimalArg
    ///   Climb 0 holding still, 1 going up, 2 going down, 3 falling | Carry 0 a travois, 1 something on the shoulder
    ///   Sit 0 in a vehicle, 1 in a snow shelter, 2 on another seat | the rest 0.
    /// </summary>
    internal static class Activity
    {
        private const float DetectEvery = 0.1f;   // ten times a second is plenty for a pose that glides in anyway
        private const float TagFresh = 2f;        // a tag is for the progress bar that starts within this many seconds
        private const float HoldAfter = 0.3f;     // a hold on something counts once it has lasted this long (a click is no job)
        private const float AimLinger = 0.35f;    // aiming is kept this long after its last sign (working the bolt, a blink of the zoom)
        private const float StoveAbove = 0.55f;   // a cooking place this much above the feet is a stove: the cook stands at it

        private static CoopMod _mod;
        private static bool _installed;

        // ---- what was found, what is forced, what is sent ----
        private static ActivityKind _detKind; private static byte _detArg; private static string _detWhy = "-";
        private static ActivityKind _ovKind; private static byte _ovArg; private static float _ovUntil; private static string _ovBy = "-";
        private static ActivityKind _sentKind = ActivityKind.None;
        private static float _nextDetect;
        internal static int Changes, Detections, Overrides, ProbeErrors, HooksOk, HooksWanted;
        internal static string LastProbeError = "-";

        // ---- the tag for the game's general progress bar ----
        private static ActivityKind _tagKind; private static byte _tagArg; private static float _tagAt = -100f;
        private static ActivityKind _barKind; private static byte _barArg; private static bool _barWas;
        private static bool _eatHooks;            // the eat/drink hooks are in place (else the fallback looks at what is being eaten)

        // ---- small memories of the probes ----
        private static float _holdSince = -1f, _aimUntil = -100f; private static byte _aimArg;
        private static bool _breakWas; private static byte _breakArg;

        /// <summary>What the friends are told now, without counting anything (an override that has run out is not used).</summary>
        private static void Effective(out ActivityKind kind, out byte arg)
        {
            kind = _detKind; arg = _detArg;
            if (_ovUntil > 0f && Time.realtimeSinceStartup < _ovUntil)
            {
                // a module that says "in a car: busy" while the player is seen sitting in it: the seat is the better picture
                if (!(_ovKind == ActivityKind.Use && _detKind == ActivityKind.Sit)) { kind = _ovKind; arg = _ovArg; }
            }
        }

        /// <summary>What goes out with the player state right now (counts changes for the state dump).</summary>
        internal static void ForSending(out byte kind, out byte arg)
        {
            if (_ovUntil > 0f && Time.realtimeSinceStartup >= _ovUntil) { _ovUntil = 0f; _ovKind = ActivityKind.None; _ovArg = 0; }
            Effective(out var k, out arg);
            if (k != _sentKind) Changes++;
            _sentKind = k;
            kind = (byte)k;
        }

        /// <summary>What the friends are told this player is doing (read only: anyone may ask, any time).</summary>
        internal static ActivityKind Current
        {
            get
            {
                if (_mod == null || _mod.Net.Mode == NetMode.Off) return ActivityKind.None;
                Effective(out var k, out _);
                return k;
            }
        }

        // =====================================================================================
        // set-up
        // =====================================================================================
        internal static void Install(CoopMod mod)
        {
            if (_installed) return;
            _installed = true; _mod = mod;

            ActivityApi.SetLocal = SetLocal;
            ActivityApi.Local = () => Current;
            ActivityApi.Of = id => { try { return (ActivityKind)_mod.Players.ActivityOf(id, out _); } catch { return ActivityKind.None; } };
            FigureEvents.Pulse = (id, kind) => { try { _mod.Players.Pulse(id, kind); } catch { } };

            ApplyHooks(mod.HarmonyInstance);
            SetUpWaveKey();

            mod.Net.OnStopped += () => { _ovUntil = 0f; _detKind = ActivityKind.None; _detArg = 0; _detWhy = "-"; _tagAt = -100f; _barWas = false; _breakWas = false; _holdSince = -1f; };
            CoopMod.AddTick("Activity", Tick);

            TestHarness.Register("activity", ActivityCmd);
            TestHarness.Register("figact", FigActCmd);
            TestHarness.Register("figpulse", FigPulseCmd);
            TestHarness.Register("figlimp", FigLimpCmd);
            TestHarness.AddState("activity", StateLine);
            TestHarness.AddState("activity_friends", FriendsLine);
            TestHarness.AddState("activity_probes", ProbeLine);
            TestHarness.AddState("activity_figures", FiguresLine);
            TestHarness.AddState("key_wave", () => _waveOn ? $"{_wave.Name} ({_wave.Note}) pressed={WavesSent}" : "off");
            CoopMod.Log($"Activity: the friends see what you are doing ({HooksOk} of {HooksWanted} job hooks in place; wave key {(_waveOn ? _wave.Name : "off")})");
        }

        private static void SetLocal(ActivityKind kind, byte arg, float seconds)
        {
            try
            {
                if (kind == ActivityKind.None || seconds <= 0f)
                {
                    _ovUntil = 0f; _ovKind = ActivityKind.None; _ovArg = 0;
                    return;
                }
                if (seconds > 600f) seconds = 600f; // nobody means "for ever": a caller that stops calling must not leave a pose behind
                if (_ovUntil <= 0f || kind != _ovKind) Overrides++;
                _ovKind = kind; _ovArg = arg; _ovUntil = Time.realtimeSinceStartup + seconds;
            }
            catch { }
        }

        private static void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (_mod == null || _mod.Net.Mode == NetMode.Off) return;   // single player: nothing is looked at
            WaveKey(scene, now);
            if (now < _nextDetect) return;
            _nextDetect = now + DetectEvery;
            if (scene == null) { _detKind = ActivityKind.None; _detArg = 0; _detWhy = "not playing"; return; }
            Detect(now, scene);
        }

        // =====================================================================================
        // detection
        // =====================================================================================
        private sealed class Probe
        {
            public string Name; public Func<Ctx, bool> Run;
            public int Fails, Hits; public bool Off; public string Error = "";
        }

        /// <summary>What one round of probes shares: read once, used by all.</summary>
        private sealed class Ctx
        {
            public float Now;
            public string Scene;
            public PlayerManager Pm;
            public PlayerControlMode Mode;
            public ActivityKind Kind; public byte Arg;
            public void Is(ActivityKind kind, byte arg = 0) { Kind = kind; Arg = arg; }
        }

        private static readonly Ctx _ctx = new();

        // in the order they win: what holds the whole body first, then running jobs, then open panels, then the hands
        private static readonly Probe[] Probes =
        {
            new() { Name = "struggle", Run = Struggle },
            new() { Name = "climb", Run = Climb },
            new() { Name = "seat", Run = Seat },
            new() { Name = "harvest", Run = Harvest },
            new() { Name = "breakdown", Run = BreakDownJob },
            new() { Name = "craft", Run = Craft },
            new() { Name = "examine", Run = Examine },
            new() { Name = "repair", Run = RepairPanels },
            new() { Name = "shelter", Run = Shelter },
            new() { Name = "icehole", Run = IceHole },
            new() { Name = "fishing", Run = Fishing },
            new() { Name = "ignite", Run = Ignite },
            new() { Name = "map", Run = Mapping },
            new() { Name = "progressbar", Run = ProgressBar },
            new() { Name = "revive", Run = ReviveHold },
            new() { Name = "hold", Run = Hold },
            new() { Name = "firestart", Run = FireStartPanel },
            new() { Name = "feedfire", Run = FeedFirePanel },
            new() { Name = "cook", Run = CookPanels },
            new() { Name = "container", Run = ContainerPanel },
            new() { Name = "spray", Run = Spray },
            new() { Name = "place", Run = Place },
            new() { Name = "carry", Run = Carry },
            new() { Name = "rope", Run = RopeWork },
            new() { Name = "aim", Run = Aim },
        };

        private static void Detect(float now, string scene)
        {
            var c = _ctx;
            c.Now = now; c.Scene = scene; c.Kind = ActivityKind.None; c.Arg = 0; c.Pm = null; c.Mode = PlayerControlMode.Normal;
            string why = "-";
            try
            {
                // lying on the ground waiting for a friend, or asleep: the figure lies, there is nothing else to show
                bool out_ = false;
                try { out_ = (_mod.Downed != null && _mod.Downed.LocalByte != 0) || SleepSync.LocalSleep() == 1; } catch { }
                if (out_) { _detKind = ActivityKind.None; _detArg = 0; _detWhy = "down or asleep"; return; }

                c.Pm = GameManager.GetPlayerManagerComponent();
                if (c.Pm == null) { _detKind = ActivityKind.None; _detArg = 0; _detWhy = "no player"; return; }
                c.Mode = c.Pm.m_ControlMode;
            }
            catch (Exception e) { ProbeFailed(null, e); _detKind = ActivityKind.None; _detArg = 0; _detWhy = "no player state"; return; }

            for (int i = 0; i < Probes.Length; i++)
            {
                var p = Probes[i];
                if (p.Off) continue;
                try
                {
                    if (!p.Run(c)) { if (p.Fails > 0 && p.Fails < 1000) p.Fails = 0; continue; }
                    p.Hits++; why = p.Name;
                    if (p.Fails > 0 && p.Fails < 1000) p.Fails = 0;
                    break;
                }
                catch (Exception e)
                {
                    ProbeFailed(p, e);
                    c.Kind = ActivityKind.None; c.Arg = 0;
                }
            }
            if (c.Kind != _detKind) Detections++;
            _detKind = c.Kind; _detArg = c.Arg; _detWhy = why;
        }

        private static void ProbeFailed(Probe p, Exception e)
        {
            ProbeErrors++;
            string name = p != null ? p.Name : "player";
            LastProbeError = name + ": " + e.Message;
            if (p == null) return;
            p.Error = e.Message;
            // one hiccup (a panel torn down in the middle of a frame) is nothing; the same failure five times in a row
            // is a member this game version does not have: that probe stops, the others carry on
            if (++p.Fails == 5)
            {
                p.Off = true; p.Fails = 1000;
                CoopMod.Log($"Activity: the '{name}' check does not work on this game version ({e.Message}); it is off, the rest goes on (said once)");
            }
        }

        // ---- panels. The game loads a panel when it is first needed (GetPanel loads it if it is not): a job that is
        //      running has its panel loaded, so the game is asked first whether the panel is loaded or on screen, and
        //      only then for the panel itself. Should that question fail on a game version, that panel is asked for
        //      the old way (once a second, which may load it the first time) and it is said once. ----
        private sealed class PanelOf<T> where T : Panel_Base
        {
            private T _p; private float _next; private bool _oldWay;

            /// <summary>The panel, only while it is on screen (null otherwise).</summary>
            public T Up(float now)
            {
                if (!_oldWay)
                {
                    bool on;
                    try { on = InterfaceManager.IsPanelEnabled<T>(); }
                    catch (Exception e) { OldWay(e); return Up(now); }
                    return on ? Fetch(now) : null;
                }
                var p = Fetch(now);
                return p != null && p.IsEnabled() ? p : null;
            }

            /// <summary>The panel if the game has it loaded, on screen or not (null otherwise).</summary>
            public T Loaded(float now)
            {
                if (!_oldWay)
                {
                    bool loaded;
                    try { loaded = InterfaceManager.IsPanelLoaded<T>(); }
                    catch (Exception e) { OldWay(e); return Loaded(now); }
                    return loaded ? Fetch(now) : null;
                }
                return Fetch(now);
            }

            private T Fetch(float now)
            {
                if (_p == null || now >= _next) { _next = now + 1f; _p = InterfaceManager.GetPanel<T>(); }
                return _p;
            }

            private void OldWay(Exception e)
            {
                _oldWay = true;
                CoopMod.Log($"Activity: whether {typeof(T).Name} is open cannot be asked without fetching it ({e.Message}); it is fetched once a second instead (said once)");
            }
        }

        private static readonly PanelOf<Panel_BodyHarvest> _pHarvest = new();
        private static readonly PanelOf<Panel_BreakDown> _pBreak = new();
        private static readonly PanelOf<Panel_Crafting> _pCraft = new();
        private static readonly PanelOf<Panel_Cooking> _pCook = new();
        private static readonly PanelOf<Panel_CookWater> _pCookWater = new();
        private static readonly PanelOf<Panel_Inventory_Examine> _pExamine = new();
        private static readonly PanelOf<Panel_Repair> _pRepair = new();
        private static readonly PanelOf<Panel_Milling> _pMilling = new();
        private static readonly PanelOf<Panel_Harvest> _pGearHarvest = new();
        private static readonly PanelOf<Panel_SnowShelterBuild> _pShelterBuild = new();
        private static readonly PanelOf<Panel_SnowShelterInteract> _pShelter = new();
        private static readonly PanelOf<Panel_IceFishingHoleClear> _pHoleClear = new();
        private static readonly PanelOf<Panel_GenericProgressBar> _pBar = new();
        private static readonly PanelOf<Panel_FireStart> _pFireStart = new();
        private static readonly PanelOf<Panel_FeedFire> _pFeedFire = new();
        private static readonly PanelOf<Panel_Container> _pContainer = new();

        // ---- the probes ----
        private static bool Struggle(Ctx c)
        {
            if (c.Mode != PlayerControlMode.Struggle) return false;
            var ps = GameManager.GetPlayerStruggleComponent();
            byte animal = AnimalArg.Other;
            var partner = ps != null ? ps.m_PartnerBaseAi : null;
            if (partner != null)
            {
                var kind = partner.m_AiSubType;   // (the same names and numbers on 2.55 and 2.60)
                if (kind == AiSubType.Wolf) animal = AnimalArg.Wolf;
                else if (kind == AiSubType.Bear) animal = AnimalArg.Bear;
                else if (kind == AiSubType.Moose) animal = AnimalArg.Moose;
                else if (kind == AiSubType.Cougar) animal = AnimalArg.Cougar;
            }
            c.Is(ActivityKind.Struggle, animal);
            return true;
        }

        /// <summary>The arg of Climb: 0 holding still, 1 going up, 2 going down, 3 falling.</summary>
        internal const byte ClimbHold = 0, ClimbUp = 1, ClimbDown = 2, ClimbFall = 3;

        private static bool Climb(Ctx c)
        {
            if (c.Mode != PlayerControlMode.Climbing) return false;
            byte arg = ClimbHold;
            var rope = GameManager.GetPlayerClimbRopeComponent();
            if (rope != null)
            {
                var st = rope.m_ClimbingState;
                arg = st == ClimbingState.Up ? ClimbUp : st == ClimbingState.Down ? ClimbDown : st == ClimbingState.Falling ? ClimbFall : ClimbHold;
            }
            c.Is(ActivityKind.Climb, arg);
            return true;
        }

        private static bool Seat(Ctx c)
        {
            // in a car (or another seat) the game puts the player's eyes where a seated person's are: a standing figure
            // would stand through the roof
            if (c.Mode == PlayerControlMode.InVehicle) { c.Is(ActivityKind.Sit, 0); return true; }
            if (c.Mode == PlayerControlMode.InSnowShelter) { c.Is(ActivityKind.Sit, 1); return true; }
            if (c.Mode == PlayerControlMode.InSeat) { c.Is(ActivityKind.Sit, 2); return true; }
            return false;
        }

        private static bool Harvest(Ctx c)
        {
            var p = _pHarvest.Up(c.Now);
            if (p == null) return false;
            var act = p.m_CurrentHarvestAction;
            if (act == Panel_BodyHarvest.HarvestAction.None) return false;
            c.Is(ActivityKind.Harvest, act == Panel_BodyHarvest.HarvestAction.Quartering ? (byte)1 : (byte)0);
            return true;
        }

        /// <summary>The arg of BreakDown: 0 hacking with a tool, 1 sawing, 2 with bare hands.</summary>
        internal const byte BreakHack = 0, BreakSaw = 1, BreakHands = 2;

        private static bool BreakDownJob(Ctx c)
        {
            var p = _pBreak.Up(c.Now);
            bool on = p != null && p.m_IsBreakingDown;
            if (!on) { _breakWas = false; return false; }
            if (!_breakWas)
            {
                // which tool, looked at once when the job starts (it cannot change while it runs)
                _breakWas = true; _breakArg = BreakHack;
                try
                {
                    var tool = p.GetSelectedTool();
                    if (tool == null) _breakArg = BreakHands;
                    else if ((tool.name ?? "").IndexOf("saw", StringComparison.OrdinalIgnoreCase) >= 0) _breakArg = BreakSaw; // GEAR_Hacksaw
                }
                catch { _breakArg = BreakHack; }
            }
            c.Is(ActivityKind.BreakDown, _breakArg);
            return true;
        }

        private static bool Craft(Ctx c)
        {
            var p = _pCraft.Loaded(c.Now);
            if (p != null)
            {
                var op = p.m_CraftingOperation;
                if (op != null && op._InProgress_k__BackingField)
                {
                    // at a workbench, forge... the player stands at it; crafting out of the pack is done down on one knee
                    byte at = 0;
                    try { var loc = op.m_Location; if (loc != null && loc.GetLocation() != CraftingLocation.Anywhere) at = 1; } catch { }
                    c.Is(ActivityKind.Craft, at);
                    return true;
                }
            }
            var cook = _pCook.Loaded(c.Now);
            if (cook != null)
            {
                var prep = cook.m_RecipePrepOperation;   // preparing a recipe at the fire is cooking
                if (prep != null && prep._InProgress_k__BackingField) { c.Is(ActivityKind.Cook, StoveOf(cook)); return true; }
            }
            return false;
        }

        /// <summary>The arg of Repair: 0 repairing or sewing, 1 sharpening, 2 cleaning a gun.</summary>
        internal const byte RepairMend = 0, RepairSharpen = 1, RepairClean = 2;

        private static bool Examine(Ctx c)
        {
            var p = _pExamine.Up(c.Now);
            if (p == null) return false;
            if (p.m_ReadInProgress) { c.Is(ActivityKind.Read); return true; }
            if (p.m_RepairInProgress) { c.Is(ActivityKind.Repair, RepairMend); return true; }
            if (p.m_SharpenInProgress) { c.Is(ActivityKind.Repair, RepairSharpen); return true; }
            if (p.m_CleanInProgress) { c.Is(ActivityKind.Repair, RepairClean); return true; }
            if (p.m_HarvestInProgress) { c.Is(ActivityKind.Craft, 0); return true; }   // taking an item apart for its materials: hands at work
            return false;
        }

        private static bool RepairPanels(Ctx c)
        {
            var r = _pRepair.Up(c.Now);
            if (r != null && r.m_RepairInProgress) { c.Is(ActivityKind.Repair, RepairMend); return true; }
            var m = _pMilling.Up(c.Now);
            if (m != null && m._m_MillingInProgress_k__BackingField) { c.Is(ActivityKind.Repair, RepairMend); return true; }
            var h = _pGearHarvest.Up(c.Now);
            if (h != null && h.m_HarvestInProgress) { c.Is(ActivityKind.Craft, 0); return true; }
            return false;
        }

        private static bool Shelter(Ctx c)
        {
            var b = _pShelterBuild.Up(c.Now);
            if (b != null && b.m_IsBuilding) { c.Is(ActivityKind.Build); return true; }
            var s = _pShelter.Up(c.Now);
            if (s != null && (s.m_IsRepairing || s.m_IsDismantling)) { c.Is(ActivityKind.Build); return true; }
            return false;
        }

        private static bool IceHole(Ctx c)
        {
            var p = _pHoleClear.Up(c.Now);
            if (p == null || !(p.m_IsClearingIce || p.m_IsBuildingHole)) return false;
            c.Is(ActivityKind.BreakDown, BreakHack);   // hacking the ice open looks like any other hacking
            return true;
        }

        private static bool Fishing(Ctx c)
        {
            // a hole next to the player that is being fished actively right now (each game has only its own player:
            // a hole in this state here is this player's)
            var h = FishingHole();
            if (h == null) return false;
            bool on = false;
            try { on = h._HasCaughtFish_k__BackingField; } catch { }
            c.Is(ActivityKind.Fish, on ? (byte)1 : (byte)0);
            return true;
        }

        private static bool Ignite(Ctx c)
        {
            bool lighting = c.Mode == PlayerControlMode.StartingFire;
            if (!lighting) { try { lighting = Fire.m_IsStartingFireUIInProgress; } catch { } }
            if (!lighting) return false;
            c.Is(ActivityKind.StartFire, 1);            // 1 = the match is struck, the tinder is being blown on
            return true;
        }

        private static bool Mapping(Ctx c)
        {
            var ch = CharcoalItem.m_CharcoalItemInUseForSurvey;
            if (ch == null || !ch.m_IsActive) return false;
            c.Is(ActivityKind.Map);
            return true;
        }

        private static bool ProgressBar(Ctx c)
        {
            var p = _pBar.Up(c.Now);
            if (p == null) { _barWas = false; return false; }
            if (!_barWas)
            {
                // the bar has just come up: what it is for was said by a hook a moment ago, or is worked out here
                _barWas = true;
                if (c.Now - _tagAt <= TagFresh) { _barKind = _tagKind; _barArg = _tagArg; }
                else { _barKind = ActivityKind.Use; _barArg = 0; GuessBar(c, p); }
                _tagAt = -100f;
            }
            else if (c.Now - _tagAt <= TagFresh && _tagKind != ActivityKind.None)
            {
                // a job that follows another without the bar going away in between (opening a tin, then eating)
                _barKind = _tagKind; _barArg = _tagArg; _tagAt = -100f;
            }
            c.Is(_barKind, _barArg);
            return true;
        }

        /// <summary>Without a tag: the bar's own eating or drinking signs, else what is being eaten.</summary>
        private static void GuessBar(Ctx c, Panel_GenericProgressBar p)
        {
            try
            {
                // the bar shows its stomach or its water drop only while eating or drinking
                if (Shown(p.m_DrinkingObjects) || Shown(p.m_SubtitleAltDrinkingObjects)) { _barKind = ActivityKind.EatDrink; _barArg = 1; return; }
                if (Shown(p.m_EatingObjects) || Shown(p.m_SubtitleAltEatingObjects)) { _barKind = ActivityKind.EatDrink; _barArg = 0; return; }
            }
            catch { }
            if (_eatHooks) return;
            // (only without the hooks: these fields may keep what was eaten last)
            try { if (c.Pm.m_FoodItemEaten != null || c.Pm.m_FoodItemOpened != null) { _barKind = ActivityKind.EatDrink; _barArg = 0; } } catch { }
        }

        private static bool Shown(GameObject go) => go != null && go.activeInHierarchy;

        private static IceFishingHole FishingHole()
        {
            var holes = IceFishingHole.s_IceFishingHoles;
            if (holes == null || holes.Count == 0) return null;
            var t = GameManager.GetPlayerTransform();
            if (t == null) return null;
            var me = t.position;
            for (int i = 0; i < holes.Count; i++)
            {
                var h = holes[i];
                if (h == null || h.m_State != FishingState.ActiveFishing) continue;
                if ((h.transform.position - me).sqrMagnitude < 25f) return h;
            }
            return null;
        }

        private static bool ReviveHold(Ctx c)
        {
            // F3 held next to a downed friend: the downed module lifts them (and may say so itself through SetLocal);
            // seen here too, so the kneeling shows even before that module says anything
            if ((GetAsyncKeyState(0x72) & 0x8000) == 0 || !Application.isFocused) return false;
            var t = GameManager.GetPlayerTransform();
            if (t == null) return false;
            var me = t.position;
            foreach (var r in _mod.Players.Snapshot())
            {
                if (!r.HasState || r.Downed == 0 || r.Scene != c.Scene || r.Age > 5f) continue;
                if ((r.Pos - me).sqrMagnitude <= DownedSync.ReviveRange * DownedSync.ReviveRange) { c.Is(ActivityKind.Revive); return true; }
            }
            return false;
        }

        private static bool Hold(Ctx c)
        {
            if (!c.Pm.m_IsHoldInteractionActive) { _holdSince = -1f; return false; }
            if (_holdSince < 0f) _holdSince = c.Now;
            if (c.Now - _holdSince < HoldAfter) return false;
            var kind = ActivityKind.Use;
            try
            {
                var what = c.Pm._ActiveInteraction_k__BackingField;
                if (what != null && what.TryCast<ContainerInteraction>() != null) kind = ActivityKind.Search;
            }
            catch { }
            c.Is(kind);
            return true;
        }

        private static bool FireStartPanel(Ctx c)
        {
            if (_pFireStart.Up(c.Now) == null) return false;
            c.Is(ActivityKind.StartFire, 0);            // 0 = laying the fire: kneeling at it, choosing tinder and fuel
            return true;
        }

        private static bool FeedFirePanel(Ctx c)
        {
            if (_pFeedFire.Up(c.Now) == null) return false;
            c.Is(ActivityKind.FeedFire);
            return true;
        }

        private static bool CookPanels(Ctx c)
        {
            // the cooking screens are opened at the fire itself: the player is tending it (the recipe book is the same
            // panel opened anywhere, and is no cooking)
            var p = _pCook.Up(c.Now);
            if (p != null && !p.m_ShowingAsRecipeBook) { c.Is(ActivityKind.Cook, StoveOf(p)); return true; }
            var w = _pCookWater.Up(c.Now);
            if (w != null)
            {
                byte high = 0;
                try { var pot = w.m_CookingPotInteractedWith; if (pot != null) high = Above(pot.transform.position.y); } catch { }
                c.Is(ActivityKind.Cook, high);
                return true;
            }
            return false;
        }

        /// <summary>1 if the cooking place of the cooking panel is a stove (well above the feet: the cook stands), else 0.</summary>
        private static byte StoveOf(Panel_Cooking p)
        {
            try
            {
                var slot = p.m_CookingSlot;
                if (slot != null) return Above(slot.transform.position.y);
                var pot = p.m_CookingPotInteractedWith;
                if (pot != null) return Above(pot.transform.position.y);
            }
            catch { }
            return 0;
        }

        private static byte Above(float y)
        {
            var t = GameManager.GetPlayerTransform();
            return t != null && y - t.position.y > StoveAbove ? (byte)1 : (byte)0;
        }

        private static bool ContainerPanel(Ctx c)
        {
            if (_pContainer.Up(c.Now) == null) return false;
            c.Is(ActivityKind.Search);
            return true;
        }

        private static bool Spray(Ctx c)
        {
            if (c.Mode == PlayerControlMode.PlaceDecal) { c.Is(ActivityKind.Spray); return true; }
            var anim = GameManager.GetPlayerAnimationComponent();
            if (anim != null && anim.m_State == PlayerAnimation.State.Spray) { c.Is(ActivityKind.Spray); return true; }
            return false;
        }

        private static bool Place(Ctx c)
        {
            // placing an item, and moving furniture about while customising a safehouse: holding a thing out to set it down
            if (c.Mode != PlayerControlMode.PlaceMesh && c.Mode != PlayerControlMode.PlaceMeshPending && c.Mode != PlayerControlMode.SafehouseCustomization) return false;
            c.Is(ActivityKind.Place);
            return true;
        }

        private static bool Carry(Ctx c)
        {
            if (c.Mode != PlayerControlMode.BigCarry) return false;
            byte arg = 0;   // a travois (pulled behind), unless what is carried is something else (carried on the shoulder)
            try
            {
                var sys = Il2CppTLD.BigCarry.BigCarrySystem._Instance_k__BackingField;
                var item = sys != null ? sys._CarriedItem_k__BackingField : null;
                if (item != null && item.TryCast<Il2CppTLD.BigCarry.TravoisBigCarryItem>() == null) arg = 1;
            }
            catch { }
            c.Is(ActivityKind.Carry, arg);
            return true;
        }

        private static bool RopeWork(Ctx c)
        {
            if (c.Mode != PlayerControlMode.DeployRope && c.Mode != PlayerControlMode.TakeRope) return false;
            c.Is(ActivityKind.Use);
            return true;
        }

        private static bool Aim(Ctx c)
        {
            byte weapon = WeaponOf(c.Pm.m_ItemInHands);
            bool aiming = false;
            if (c.Mode == PlayerControlMode.AimRevolver) { aiming = true; if (weapon == WeaponArg.None) weapon = WeaponArg.Revolver; }
            else if (c.Mode == PlayerControlMode.BearSpear) { aiming = true; weapon = WeaponArg.Spear; }
            else if (weapon != WeaponArg.None)
            {
                var anim = GameManager.GetPlayerAnimationComponent();
                var st = anim != null ? anim.m_State : PlayerAnimation.State.Hidden;
                bool thrown = weapon == WeaponArg.Stone || weapon == WeaponArg.NoiseMaker || weapon == WeaponArg.Thrown;
                if (st == PlayerAnimation.State.Throwing && thrown) aiming = true;         // the arm goes back before the throw
                else if (weapon != WeaponArg.Thrown)
                {
                    if (st == PlayerAnimation.State.ToAiming || st == PlayerAnimation.State.Aiming) aiming = true;
                    else if (weapon == WeaponArg.Bow)
                    {
                        var held = c.Pm.m_ItemInHands;
                        var bow = held != null ? held.m_BowItem : null;
                        if (bow != null) { var bs = bow.m_BowState; aiming = bs == BowState.ReadyToAim || bs == BowState.Aim; }
                    }
                    else
                    {
                        var fps = GameManager.GetVpFPSPlayer();
                        aiming = fps != null && fps.m_InZoom;
                    }
                }
            }
            if (aiming) { _aimUntil = c.Now + AimLinger; _aimArg = weapon; }
            else if (c.Now >= _aimUntil || weapon != _aimArg) return false;
            c.Is(ActivityKind.Aim, _aimArg);
            return true;
        }

        /// <summary>WeaponArg of what is in the hands (0 = nothing that is aimed or thrown).</summary>
        internal static byte WeaponOf(GearItem gi)
        {
            if (gi == null) return WeaponArg.None;
            var gun = gi.m_GunItem;
            if (gun != null)
            {
                switch ((int)gun.m_GunType)   // GunType: Revolver 0, Rifle 1, FlareGun 2, Camera 3, and Shotgun 4 on 2.60 (by number: 2.55 has no such name)
                {
                    case 0: return WeaponArg.Revolver;
                    case 1: return WeaponArg.Rifle;
                    case 2: return WeaponArg.FlareGun;
                    case 3: return WeaponArg.None;        // a camera is held up to the eye, not aimed
                    case 4: return WeaponArg.Shotgun;
                    default: return WeaponArg.Rifle;      // a gun of a later version: held like a long gun
                }
            }
            if (gi.m_BowItem != null) return WeaponArg.Bow;
            if (gi.m_StoneItem != null) return WeaponArg.Stone;
            if (gi.m_BearSpearItem != null) return WeaponArg.Spear;
            if (gi.m_NoiseMakerItem != null) return WeaponArg.NoiseMaker;
            if (gi.m_FlareItem != null || gi.m_TorchItem != null) return WeaponArg.Thrown;
            return WeaponArg.None;
        }

        // =====================================================================================
        // hooks: what the game's general progress bar is for
        // =====================================================================================
        /// <summary>A job has just been started that shows the general progress bar: the bar that comes up next is this.</summary>
        internal static void Tag(ActivityKind kind, byte arg = 0)
        {
            if (_mod == null || _mod.Net.Mode == NetMode.Off) return;
            _tagKind = kind; _tagArg = arg; _tagAt = Time.realtimeSinceStartup;
        }

        private static void ApplyHooks(HarmonyLib.Harmony h)
        {
            int eat = 0;
            if (Hook(h, "eat", () => AccessTools.Method(typeof(PlayerManager), nameof(PlayerManager.UseFoodInventoryItem), new[] { typeof(GearItem) }), nameof(ActivityPatches.FoodUsed))) eat++;
            if (Hook(h, "open and eat", () => AccessTools.Method(typeof(PlayerManager), nameof(PlayerManager.OpenAndUseFoodInventoryItem), new[] { typeof(GearItem), typeof(CanOpeningItem) }), nameof(ActivityPatches.FoodOpened))) eat++;
            if (Hook(h, "drink", () => AccessTools.Method(typeof(PlayerManager), nameof(PlayerManager.DrinkFromWaterSupply), new[] { typeof(WaterSupply), typeof(Il2CppTLD.IntBackedUnit.ItemLiquidVolume) }), nameof(ActivityPatches.DrinkStarted))) eat++;
            _eatHooks = eat == 3;
            Hook(h, "rock cache build", () => AccessTools.Method(typeof(RockCache), nameof(RockCache.OnBuild), Type.EmptyTypes), nameof(ActivityPatches.BuildStarted));
            Hook(h, "rock cache dismantle", () => AccessTools.Method(typeof(RockCache), nameof(RockCache.OnDismantle), Type.EmptyTypes), nameof(ActivityPatches.BuildStarted));
            Hook(h, "fishing", () => AccessTools.Method(typeof(IceFishingHole), nameof(IceFishingHole.StartActiveFishing), new[] { typeof(float), typeof(float) }), nameof(ActivityPatches.FishStarted));
            Hook(h, "fishing done", () => AccessTools.Method(typeof(IceFishingHole), nameof(IceFishingHole.OnActiveFishingComplete), new[] { typeof(bool), typeof(bool), typeof(float) }), nameof(ActivityPatches.FishDone));
        }

        private static bool Hook(HarmonyLib.Harmony h, string what, Func<System.Reflection.MethodInfo> find, string postfix)
        {
            HooksWanted++;
            try
            {
                var m = find();
                if (m == null) { CoopMod.Log($"Activity hook '{what}': the game has no such method here (that job shows as a general 'busy' pose)"); return false; }
                HookGuard.Patch(h, m, postfix: new HarmonyMethod(typeof(ActivityPatches), postfix));
                HooksOk++;
                return true;
            }
            catch (Exception e) { CoopMod.Log($"Activity hook '{what}': {e.Message}"); return false; }
        }

        // =====================================================================================
        // the wave key
        // =====================================================================================
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        private static readonly ModKeys.Key _wave = new() { Others = new[] { "G", "O", "U", "Y", "N", "L", "F2", "F12" } };
        private static MelonLoader.MelonPreferences_Entry<string> _waveSetting;
        private static bool _waveOn, _waveDown;
        private static float _waveCheck, _waveNext;
        internal static int WavesSent;
        private const float WaveSeconds = 2.4f;

        /// <summary>(integration) the settings menu changed SelamTusu: read it again.</summary>
        internal static void ReloadWaveKey() => SetUpWaveKey();

        private static void SetUpWaveKey()
        {
            try
            {
                var cat = MelonLoader.MelonPreferences.GetCategory("TLDCoop") ?? MelonLoader.MelonPreferences.CreateCategory("TLDCoop", "TLD Ortak Dunya");
                _waveSetting = cat.CreateEntry("SelamTusu", "G", "Wave key (a letter, a digit, F1, F2 or F12; empty = off): your figure waves at your friends. If the game or another key of the mod uses it, the mod picks a free one and logs it / Selam tusu (bir harf, bir rakam, F1, F2 ya da F12; bos = kapali): figurun arkadaslarina el sallar. Oyun ya da modun baska bir tusu bunu kullaniyorsa mod bos bir tusa gecer ve bunu gunluge yazar");
                string asked = (_waveSetting.Value ?? "").Trim().ToUpperInvariant();
                if (asked.Length == 0 || asked == "OFF" || asked == "-") { _waveOn = false; return; }
                if (!ModKeys.TryParse(asked, out int vk, out int unity) || (vk >= 0x72 && vk <= 0x7A))
                {
                    CoopMod.Log($"Wave key setting '{asked}' is not usable (a letter, a digit, F1, F2 or F12): using G");
                    asked = "G"; ModKeys.TryParse(asked, out vk, out unity);
                }
                _wave.Asked = asked; _wave.Name = asked; _wave.Vk = vk; _wave.Unity = unity;
                _waveOn = true;
            }
            catch (Exception e) { _waveOn = false; CoopMod.Log("Wave key: " + e.Message); }
        }

        /// <summary>Is this key free: not one the game has bound (as ModKeys last read them), not one of the mod's other keys.</summary>
        private static bool KeyFree(int vk, int unity, out string why)
        {
            why = null;
            if (vk == ModKeys.Whistle.Vk || vk == ModKeys.Give.Vk || vk == ModKeys.Talk.Vk) { why = "another key of the mod has"; return false; }
            string bound = ModKeys.GameKeys ?? "";
            if (bound.Length == 0 || bound.StartsWith("not read") || bound.StartsWith("could not")) return true; // not known (yet)
            string name = ((KeyCode)unity).ToString();
            foreach (var one in bound.Split(',')) if (one == name) { why = "the game uses"; return false; }
            return true;
        }

        /// <summary>Now and then, like the mod's other keys: move off a key the game (or the whistle, give or talk key) has taken.</summary>
        private static void KeepWaveKeyFree(float now)
        {
            if (now < _waveCheck) return;
            _waveCheck = now + 15f;
            var tries = new List<string> { _wave.Asked };
            tries.AddRange(_wave.Others);
            string whyAsked = null;
            foreach (var name in tries)
            {
                if (!ModKeys.TryParse(name, out int vk, out int unity) || (vk >= 0x72 && vk <= 0x7A)) continue;
                if (!KeyFree(vk, unity, out string why)) { if (name == _wave.Asked) whyAsked = why; continue; }
                if (_wave.Name != name) CoopMod.Log($"Wave key {_wave.Asked} is one {whyAsked ?? "that is taken"}: the mod uses {name} instead");
                _wave.Name = name; _wave.Vk = vk; _wave.Unity = unity;
                _wave.Note = name == _wave.Asked ? "free" : $"moved from {_wave.Asked}, which {whyAsked ?? "is taken"}";
                return;
            }
            _wave.Note = "no free key found";
        }

        private static void WaveKey(string scene, float now)
        {
            if (!_waveOn) return;
            KeepWaveKeyFree(now);
            bool down = (GetAsyncKeyState(_wave.Vk) & 0x8000) != 0;
            bool pressed = down && !_waveDown;
            _waveDown = down;
            if (!pressed || scene == null || now < _waveNext) return;
            if (!Application.isFocused || !_mod.Net.IsConnected) return;
            try { if (InterfaceManager.IsOverlayActiveImmediate()) return; } catch { }   // a menu, a name being typed: not a gesture
            try { if (_mod.Downed != null && _mod.Downed.LocalByte != 0) return; } catch { }
            _waveNext = now + WaveSeconds;
            WavesSent++;
            _ovBy = "wave key";
            SetLocal(ActivityKind.Wave, 0, WaveSeconds);
            CoopMod.Hud(L.T("El salladın", "You wave"));
        }

        // =====================================================================================
        // test commands and state lines
        // =====================================================================================
        internal static string Name(byte kind) => Enum.IsDefined(typeof(ActivityKind), kind) ? ((ActivityKind)kind).ToString() : "kind" + kind;

        /// <summary>A kind by name or number ("harvest", "Harvest", "1"); false if there is none like it.</summary>
        internal static bool TryKind(string s, out ActivityKind kind)
        {
            kind = ActivityKind.None;
            if (string.IsNullOrEmpty(s)) return false;
            if (byte.TryParse(s, out byte n)) { kind = (ActivityKind)n; return Enum.IsDefined(typeof(ActivityKind), n); }
            foreach (ActivityKind k in Enum.GetValues(typeof(ActivityKind)))
                if (string.Equals(k.ToString(), s, StringComparison.OrdinalIgnoreCase)) { kind = k; return true; }
            return false;
        }

        /// <summary>A pulse by name or number (recoil, throw, flinch, wave, nod); 0 if there is none like it.</summary>
        internal static byte PulseKind(string s)
        {
            switch ((s ?? "").ToLowerInvariant())
            {
                case "recoil": case "1": return FigureEvents.Recoil;
                case "throw": case "2": return FigureEvents.Throw;
                case "flinch": case "3": return FigureEvents.Flinch;
                case "wave": case "4": return FigureEvents.Wave;
                case "nod": case "5": return FigureEvents.Nod;
            }
            return 0;
        }

        private static string KindList()
        {
            var sb = new StringBuilder();
            foreach (ActivityKind k in Enum.GetValues(typeof(ActivityKind))) { if (sb.Length > 0) sb.Append('|'); sb.Append(k.ToString().ToLowerInvariant()); }
            return sb.ToString();
        }

        private static TestHarness.Res ActivityCmd(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            switch (sub)
            {
                case "":
                {
                    // what this player is doing as found right now, what is sent, and what each friend was last heard doing
                    if (_mod == null) return TestHarness.Fail("not installed");
                    bool playing = WorldSync.InGame();
                    if (playing) Detect(Time.realtimeSinceStartup, CoopMod.CurrentScene());
                    return TestHarness.Ok($"{StateLine()} | friends: {FriendsLine()}{(playing ? "" : " (not in a game: nothing detected)")}");
                }
                case "set":
                {
                    if (a.Length < 2) return TestHarness.Fail("usage: activity set <" + KindList() + "|number> [arg] [seconds=15]");
                    if (!TryKind(a[1], out var kind)) return TestHarness.Fail($"unknown activity '{a[1]}': {KindList()}");
                    byte arg = 0; float secs = 15f;
                    if (a.Length > 2 && !byte.TryParse(a[2], out arg)) return TestHarness.Fail("arg is a number from 0 to 255");
                    if (a.Length > 3 && !float.TryParse(a[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out secs)) return TestHarness.Fail("seconds is a number");
                    _ovBy = "test";
                    SetLocal(kind, arg, secs);
                    Effective(out var k, out byte ar);
                    string net = _mod != null && _mod.Net.IsConnected ? "sent with the player state" : "not connected: nobody sees it";
                    return TestHarness.Ok(kind == ActivityKind.None ? $"override cleared; now {k}/{ar}" : $"forced {k}/{ar} for {secs:0.#} s ({net})");
                }
                case "clear": case "off": SetLocal(ActivityKind.None, 0, 0f); return TestHarness.Ok("override cleared");
                case "probes": case "raw":
                {
                    if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                    Detect(Time.realtimeSinceStartup, CoopMod.CurrentScene());
                    return TestHarness.Ok(RawLine() + " | " + ProbeLine());
                }
                case "wave":
                {
                    _ovBy = "test";
                    SetLocal(ActivityKind.Wave, 0, WaveSeconds); WavesSent++;
                    return TestHarness.Ok($"waving for {WaveSeconds:0.#} s (key {(_waveOn ? _wave.Name : "off")})");
                }
                case "tag":
                {
                    // activity tag <kind> [arg]: as if a hook had just said what the next general progress bar is for
                    if (a.Length < 2 || !TryKind(a[1], out var kind)) return TestHarness.Fail("usage: activity tag <kind> [arg]");
                    byte arg = 0; if (a.Length > 2) byte.TryParse(a[2], out arg);
                    _tagKind = kind; _tagArg = arg; _tagAt = Time.realtimeSinceStartup;
                    return TestHarness.Ok($"the next progress bar within {TagFresh:0} s counts as {kind}/{arg}");
                }
                case "friend":
                {
                    // activity friend <id> [kind] [timeout]: what that friend is heard doing; with a kind, wait until it is that
                    if (_mod == null) return TestHarness.Fail("not installed");
                    if (a.Length < 2 || !byte.TryParse(a[1], out byte id)) return TestHarness.Fail("usage: activity friend <id> [kind] [timeoutSeconds=10]");
                    if (a.Length < 3) return TestHarness.Ok($"player {id}: {_mod.Players.ActivityTextOf(id)}");
                    if (!TryKind(a[2], out var want)) return TestHarness.Fail($"unknown activity '{a[2]}'");
                    float timeout = 10f;
                    if (a.Length > 3) float.TryParse(a[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out timeout);
                    return TestHarness.Until(Mathf.Clamp(timeout, 0.5f, 120f), () => _mod.Players.ActivityOf(id, out _) == (byte)want,
                        ok => ok ? TestHarness.Ok($"player {id} is seen doing {want}: {_mod.Players.ActivityTextOf(id)}")
                                 : TestHarness.Fail($"player {id} is not seen doing {want}: {_mod.Players.ActivityTextOf(id)}"));
                }
                default: return TestHarness.Fail("usage: activity | activity set <kind|number> [arg] [seconds] | activity clear | activity probes | activity wave | activity tag <kind> [arg] | activity friend <id> [kind] [timeout]");
            }
        }

        private static string StateLine()
        {
            float now = Time.realtimeSinceStartup;
            Effective(out var k, out byte a);
            string ov = _ovUntil > 0f && now < _ovUntil ? $"{_ovKind}/{_ovArg} by {_ovBy} for {_ovUntil - now:0.0}s more" : "none";
            return $"sent={k}/{a} detected={_detKind}/{_detArg} by={_detWhy} override={ov} changes={Changes} detections={Detections} overrides={Overrides}"
                 + $" hooks={HooksOk}/{HooksWanted} probe_errors={ProbeErrors} last_error={LastProbeError}";
        }

        private static string FriendsLine()
        {
            if (_mod == null) return "-";
            var sb = new StringBuilder();
            foreach (var id in _mod.Players.Ids())
            {
                byte k = _mod.Players.ActivityOf(id, out byte arg);
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(id).Append('=').Append(Name(k)).Append('/').Append(arg);
            }
            return sb.Length > 0 ? sb.ToString() : "nobody";
        }

        private static string FiguresLine()
        {
            if (_mod == null) return "-";
            var sb = new StringBuilder();
            foreach (var id in _mod.Players.Ids()) { if (sb.Length > 0) sb.Append(" | "); sb.Append(id).Append(": ").Append(_mod.Players.ActivityTextOf(id)); }
            sb.Append(sb.Length > 0 ? " | " : "").Append("pulses played=").Append(Figure.PulsesPlayed);
            return sb.ToString();
        }

        private static string ProbeLine()
        {
            var sb = new StringBuilder();
            foreach (var p in Probes)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p.Name).Append('=').Append(p.Off ? "OFF(" + p.Error + ")" : p.Hits.ToString());
            }
            return sb.ToString();
        }

        /// <summary>The raw signals, for finding out why something is not detected: control mode, hands, item, the bar.</summary>
        private static string RawLine()
        {
            var sb = new StringBuilder();
            void Add(string key, Func<object> get) { sb.Append(key).Append('='); try { sb.Append(get() ?? "null"); } catch (Exception e) { sb.Append("?(").Append(e.Message).Append(')'); } sb.Append(' '); }
            var pm = GameManager.GetPlayerManagerComponent();
            Add("mode", () => pm.m_ControlMode);
            Add("hands", () => GameManager.GetPlayerAnimationComponent().m_State);
            Add("zoom", () => GameManager.GetVpFPSPlayer().m_InZoom);
            Add("item", () => { var gi = pm.m_ItemInHands; return gi == null ? "none" : gi.name + " weapon=" + WeaponOf(gi); });
            Add("hold", () => pm.m_IsHoldInteractionActive);
            Add("bar", () => { var p = _pBar.Loaded(Time.realtimeSinceStartup); return p == null ? "not loaded" : p.IsEnabled() ? $"up as {_barKind}/{_barArg}" : "down"; });
            Add("tag", () => Time.realtimeSinceStartup - _tagAt <= TagFresh ? $"{_tagKind}/{_tagArg}" : "none");
            Add("eat_hooks", () => _eatHooks);
            Add("fishing_hole", () => FishingHole() != null);
            return sb.ToString().TrimEnd();
        }

        // ---- the preview figure (built-in "figure show"): an activity, a one-off movement, a limp ----
        private static TestHarness.Res FigActCmd(string[] a)
        {
            if (_mod == null) return TestHarness.Fail("not installed");
            if (a.Length < 1) return TestHarness.Fail("usage: figact <" + KindList() + "|number> [arg]   (none = back to the plain pose; combine with 'figure pose walk|crouch|...')");
            if (!TryKind(a[0], out var kind)) return TestHarness.Fail($"unknown activity '{a[0]}': {KindList()}");
            byte arg = 0;
            if (a.Length > 1 && !byte.TryParse(a[1], out arg)) return TestHarness.Fail("arg is a number from 0 to 255");
            string no = _mod.Players.PreviewActivity((byte)kind, arg);
            if (no != null) return TestHarness.Fail(no);
            int errors = RemotePlayers.FigureErrors;
            // long enough for the figure to have glided into the pose
            return TestHarness.Later(1.5f, () => RemotePlayers.FigureErrors == errors
                ? TestHarness.Ok(_mod.Players.PreviewLine())
                : TestHarness.Fail($"{_mod.Players.PreviewLine()} (new errors: {RemotePlayers.FigureLastError})"));
        }

        private static TestHarness.Res FigPulseCmd(string[] a)
        {
            if (_mod == null) return TestHarness.Fail("not installed");
            byte kind = a.Length > 0 ? PulseKind(a[0]) : (byte)0;
            if (kind == 0) return TestHarness.Fail("usage: figpulse <recoil|throw|flinch|wave|nod>   (on the preview figure; without one, on every friend's figure drawn here)");
            int errors = RemotePlayers.FigureErrors;
            int n = _mod.Players.PulsePreviewOrAll(kind, out string who);
            if (n == 0) return TestHarness.Fail("no figure to move (use: figure show, or have a friend in sight)");
            return TestHarness.Later(0.9f, () => RemotePlayers.FigureErrors == errors
                ? TestHarness.Ok($"{a[0].ToLowerInvariant()} played on {who}; pulses so far {Figure.PulsesPlayed}")
                : TestHarness.Fail($"new figure errors: {RemotePlayers.FigureLastError}"));
        }

        private static TestHarness.Res FigLimpCmd(string[] a)
        {
            // figlimp <0-1> [id]: the preview figure (or friend id's figure) limps that much; try with "figure pose walk"
            if (_mod == null) return TestHarness.Fail("not installed");
            if (a.Length < 1 || !float.TryParse(a[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float limp))
                return TestHarness.Fail("usage: figlimp <0-1> [friend id]");
            if (a.Length > 1)
            {
                if (!byte.TryParse(a[1], out byte id)) return TestHarness.Fail("friend id is a number");
                _mod.Players.SetGaitModifier(id, limp);
                return TestHarness.Ok($"player {id}: {_mod.Players.ActivityTextOf(id)}");
            }
            string no = _mod.Players.PreviewLimp(limp);
            return no != null ? TestHarness.Fail(no) : TestHarness.Later(1.5f, () => TestHarness.Ok(_mod.Players.PreviewLine()));
        }
    }

    /// <summary>Postfixes on the game methods that start a job under the general progress bar (applied by hand in Activity.ApplyHooks).</summary>
    internal static class ActivityPatches
    {
        // (each does next to nothing: one comparison when no shared world is played, a few assignments otherwise)
        // (arguments taken by position, __0: a parameter's name is not part of the game's promise)
        public static void FoodUsed(GearItem __0, bool __result)
        {
            var gi = __0;
            if (!__result || CoopMod.Instance == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            byte drink = 0;
            try { if (gi != null && (gi.m_WaterSupply != null || (gi.m_FoodItem != null && gi.m_FoodItem.m_IsDrink))) drink = 1; } catch { }
            Activity.Tag(ActivityKind.EatDrink, drink);
        }
        public static void FoodOpened() { Activity.Tag(ActivityKind.EatDrink, 0); }
        public static void DrinkStarted(bool __result) { if (__result) Activity.Tag(ActivityKind.EatDrink, 1); }
        public static void BuildStarted() { Activity.Tag(ActivityKind.Build); }
        public static void FishStarted() { Activity.Tag(ActivityKind.Fish); }
        public static void FishDone(bool __0)
        {
            bool success = __0;
            // the fish comes up through the hole: shown for a moment as "a fish on the line"
            try { if (success && CoopMod.Instance != null && CoopMod.Instance.Net.Mode != NetMode.Off) ActivityApi.SetLocal(ActivityKind.Fish, 1, 2.5f); } catch { }
        }
    }
}
