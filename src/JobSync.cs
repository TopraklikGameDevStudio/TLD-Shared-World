using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>What kind of job a player does (sent with JobNote, TimeJumpAsk and TimeJumped). Protocol numbers: only add.</summary>
    internal static class JobKind
    {
        public const byte Unknown = 0, BreakDown = 1, Craft = 2, Harvest = 3, Quarter = 4, Read = 5, Repair = 6, Sharpen = 7, Clean = 8,
            CutUp = 9, Fish = 10, IceHole = 11, StartFire = 12, Map = 13, Shelter = 14, ShelterWork = 15, Mill = 16, Rope = 17,
            Cook = 18, EatDrink = 19, Stunned = 20, ProgressBar = 21, Rest = 22, FirstAid = 23, Water = 24, OpenCan = 25;
        internal const byte Count = 26;
    }

    /// <summary>
    /// Jobs, books and research (0.15), around WorkTime (which keeps the one clock right):
    ///  - which job this player is doing, read from the game's own state while WorkTime sees the clock race: the job the
    ///    game's "time is passing" box shows (AccelTimePopup.m_activeAccelerator: breaking down, crafting, carcass harvest
    ///    and quartering, reading/repairing/sharpening/cleaning in the inventory, cutting up items, the milling machine,
    ///    snow shelters, cooking), else the generic progress bar (fishing, breaking ice, starting a fire, eating), charcoal
    ///    mapping, ropes, lying stunned after a struggle. Nothing is hooked for this: it is only looked at during a job.
    ///  - friends hear when a long job starts ("Ali is reading (1 h)", at most once a minute per friend) and, through
    ///    WorkTime, how it ended ("Ali read for 1 hour: the clock moved 1 hour for everybody");
    ///  - while reading, the figure the friends see reads (ActivityApi, WP1 draws it);
    ///  - recipes and blueprints one player learns from a found item are learned by everybody playing at that moment
    ///    (the card is gone for the others once it is taken; skills, research and what each knew before stay their own);
    ///  - helpers for the book's own reading progress (it lives on the book item and must travel with it: WP9).
    /// Single player and an unconnected game: nothing here runs (WorkTime sees no job outside a session).
    /// </summary>
    internal static class JobSync
    {
        private static CoopMod _mod;
        /// <summary>Recipes and blueprints found by one player are learned by everybody playing (test command "job share on|off").</summary>
        internal static bool ShareKnowledge = true;
        private const float LongJobMin = 30f;       // game minutes: friends hear when a job at least this long starts
        private const float StartLineEvery = 60f;   // real seconds: at most one start line per friend this often
        private const byte NoteStart = 1, NoteEnd = 2;
        private const byte KnowRecipe = 1, KnowBlueprint = 2;

        // ---- the local job (while WorkTime sees one) ----
        internal static byte LiveKind, Kind;        // what the game shows right now / the most specific kind seen during this job
        internal static float Planned;              // game minutes the job was set up for (0 = not known)
        internal static string Label = "-", What = "-";
        private static bool _noteSent, _readSet;
        private static float _nextSense, _nextRead;

        // ---- friends' jobs as last heard ----
        internal sealed class RemoteJob { public byte Kind; public float Planned, Since; public string Scene; }
        internal static readonly Dictionary<byte, RemoteJob> Remote = new();
        private static readonly Dictionary<byte, float> _lineShown = new();

        // ---- recipes and blueprints ----
        private static bool _applying;
        private static readonly Queue<float> _shareTimes = new();
        private static float _shareMutedUntil;
        private static readonly List<(byte From, byte What, string Name)> _learnLater = new();

        // ---- state dump ----
        internal static int NotesSent, NotesHeard, StartLines, Shared, Learned, LearnSkipped, LearnFailed, Errors, HooksOk, HooksAll, ReadPings;
        internal static string Last = "-", LastLearn = "-";
        private static readonly HashSet<string> _said = new();

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += id => { Remote.Remove(id); _lineShown.Remove(id); };
            mod.Net.OnStopped += () => { Remote.Clear(); _lineShown.Clear(); _learnLater.Clear(); };
            CoopMod.AddTick("Jobs", Tick);
            ApplyHooks(mod.HarmonyInstance);
            RegisterCommands();
            TestHarness.AddState("job_local", LocalLine);
            TestHarness.AddState("job_remote", RemoteLine);
            TestHarness.AddState("job_counts", () => $"notes_sent={NotesSent} heard={NotesHeard} start_lines={StartLines} read_pings={ReadPings} shared={Shared} learned={Learned} skipped={LearnSkipped} failed={LearnFailed} errors={Errors} hooks={HooksOk}/{HooksAll} share={(ShareKnowledge ? "on" : "off")} last={Last}");
            TestHarness.AddState("job_learn", () => LastLearn);
            CoopMod.Log("Jobs: friends hear long jobs start and end, a reader is seen reading, recipes and blueprints found are learned by everybody playing");
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            Last = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Jobs: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static bool Connected() { try { return _mod != null && _mod.Net.Mode != NetMode.Off && _mod.Net.IsConnected; } catch { return false; } }
        private static bool SharedWorld() { try { return Connected() && _mod.Items.SharedWorld; } catch { return false; } }

        private static string NameOf(byte id)
        {
            try { if (_mod.Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name; } catch { }
            return L.T("Oyuncu ", "Player ") + id;
        }

        // =====================================================================================
        // every frame
        // =====================================================================================
        private static void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            var w = WorkTime.Instance;
            bool on = scene != null && w != null && w.JobOn;
            if (on)
            {
                if (now >= _nextSense) { _nextSense = now + 0.25f; SenseNow(w); }
                // the friends' figure of this player reads (WP1 draws it): reading is the one job this module knows best
                if (LiveKind == JobKind.Read)
                {
                    if (now >= _nextRead) { _nextRead = now + 1f; try { ActivityApi.SetLocal(ActivityKind.Read, 0, 1.5f); _readSet = true; ReadPings++; } catch (Exception e) { Oops("read activity", e); } }
                }
                else if (_readSet) EndRead();
                // the friends hear about it once its kind and length are known (or after a moment, whatever it is)
                if (!_noteSent && ((Kind != JobKind.Unknown && Planned > 0f) || now - w.JobStartAt > 1.5f)) { _noteSent = true; SendNote(NoteStart, Kind, Planned, scene); }
            }
            else if (_readSet) EndRead();

            if (_learnLater.Count > 0 && scene != null && SharedWorld()) LearnPending();
            if (Remote.Count > 0)
            {
                // an end note that never came (a dropped connection): forget a job after a quarter of an hour
                List<byte> old = null;
                foreach (var kv in Remote) if (now - kv.Value.Since > 900f) (old ??= new List<byte>()).Add(kv.Key);
                if (old != null) foreach (var id in old) Remote.Remove(id);
            }
        }

        private static void EndRead()
        {
            _readSet = false;
            try { ActivityApi.SetLocal(ActivityKind.None, 0, 0f); } catch { }
        }

        /// <summary>WorkTime: a job of this player's began (the clock races).</summary>
        internal static void OnJobStart()
        {
            Kind = LiveKind = JobKind.Unknown; Planned = 0f; Label = "-"; What = "-";
            _noteSent = false; _nextSense = 0f;
        }

        /// <summary>WorkTime: the job is over (counts = it moves the world's clock).</summary>
        internal static void OnJobEnd(byte kind, float jobMin, bool counts)
        {
            if (_noteSent && Connected()) SendNote(NoteEnd, kind, jobMin, CoopMod.CurrentScene());
            _noteSent = false; LiveKind = JobKind.Unknown;
            if (_readSet) EndRead();
            if (counts) Last = $"{KindName(kind)} {jobMin:0} game min";
        }

        private static void SenseNow(WorkTime w)
        {
            try
            {
                var s = Sense(w);
                LiveKind = s.Kind;
                bool specific = s.Kind != JobKind.Unknown && s.Kind != JobKind.ProgressBar;
                if (specific && (Kind == JobKind.Unknown || Kind == JobKind.ProgressBar)) Kind = s.Kind;
                else if (Kind == JobKind.Unknown && s.Kind == JobKind.ProgressBar) Kind = JobKind.ProgressBar;
                if (s.Planned > 0f && s.Kind == Kind) Planned = s.Planned;
                if (!string.IsNullOrEmpty(s.Label)) Label = s.Label;
                if (!string.IsNullOrEmpty(s.What)) What = s.What;
            }
            catch (Exception e) { Oops("sense", e); }
        }

        // =====================================================================================
        // which job is it? (read from the game's own state; every member used exists on 2.55 and 2.60)
        // =====================================================================================
        internal struct Sensed { public byte Kind; public float Planned; public string Label, What; }
        private static Sensed S(byte k, float planned = 0f, string what = null, string label = null) => new() { Kind = k, Planned = planned, What = what, Label = label };

        internal static Sensed Sense(WorkTime w)
        {
            AccelTimePopup pop = null;
            try { var hud = InterfaceManager.GetPanel<Panel_HUD>(); pop = hud != null ? hud.m_AccelTimePopup : null; } catch { }
            // 1. the job the game's own "time is passing" box shows
            try
            {
                var acc = pop != null ? pop.m_activeAccelerator : null;
                if (acc != null) { var p = FromProvider(acc, w); if (p.Kind != JobKind.Unknown) return p; }
            }
            catch (Exception e) { Oops("sense provider", e); }
            // 2. charcoal mapping and ropes pass time without a panel of their own
            try { var c = CharcoalItem.m_CharcoalItemInUseForSurvey; if (c != null && c.m_TimeAccelerated) return S(JobKind.Map, c.m_SurveyGameMinutes); } catch { }
            try { var rope = pop != null ? pop.m_ActiveRopeAnchorPoint : null; if (rope != null && rope.m_TimeAccelerated) return S(JobKind.Rope); } catch { }
            // 3. the game's generic progress bar: fishing, breaking ice, starting a fire, eating and drinking, forcing a lock ...
            try { var g = FromProgressBar(w); if (g.Kind != JobKind.Unknown) return g; } catch (Exception e) { Oops("sense progress bar", e); }
            // 4. lying stunned after a struggle (the game passes time then too)
            try { var ps = GameManager.GetPlayerStruggleComponent(); if (ps != null && ps.m_HasStartedAcceleratingTimeWhileStunned) return S(JobKind.Stunned); } catch { }
            return S(JobKind.Unknown);
        }

        private static Sensed FromProvider(Il2CppTLD.UI.IAccelerateTimeProvider acc, WorkTime w)
        {
            var ex = acc.TryCast<Panel_Inventory_Examine>();
            if (ex != null)
            {
                string what = null; try { what = ex.m_GearItem != null ? ex.m_GearItem.DisplayName : null; } catch { }
                if (ex.m_ReadInProgress) return S(JobKind.Read, ex.m_HoursToRead * 60f, what);
                float est = 0f; try { if (ex.m_ProgressBarTimeSeconds > 0f) est = Estimate(w, ex.m_ElapsedProgressBarSeconds / ex.m_ProgressBarTimeSeconds); } catch { }
                if (ex.m_RepairInProgress) return S(JobKind.Repair, est, what);
                if (ex.m_SharpenInProgress) return S(JobKind.Sharpen, est, what);
                if (ex.m_CleanInProgress) return S(JobKind.Clean, est, what);
                if (ex.m_HarvestInProgress) return S(JobKind.CutUp, est, what);
                return S(JobKind.ProgressBar, est, what);
            }
            var bd = acc.TryCast<Panel_BreakDown>();
            if (bd != null) return S(JobKind.BreakDown, bd.m_DurationHours * 60f);
            var cr = acc.TryCast<Panel_Crafting>();
            if (cr != null)
            {
                float planned = 0f; try { var op = cr.m_CraftingOperation; if (op != null) planned = op.m_HoursToSpendCrafting * 60f; } catch { }
                string what = null; try { var bp = cr.SelectedBPI; if (bp != null) what = bp.GetDisplayedNameWithCount(); } catch { }
                return S(JobKind.Craft, planned, what);
            }
            var bh = acc.TryCast<Panel_BodyHarvest>();
            if (bh != null)
            {
                bool quarter = false; try { quarter = bh.m_CurrentHarvestAction == Panel_BodyHarvest.HarvestAction.Quartering; } catch { }
                float planned = 0f; try { planned = bh.m_HarvestTimeMinutes; } catch { }
                return S(quarter ? JobKind.Quarter : JobKind.Harvest, planned);
            }
            var hv = acc.TryCast<Panel_Harvest>();
            if (hv != null) return S(JobKind.CutUp, Estimate(w, Fraction(() => hv.GetActionProgress())));
            var rp = acc.TryCast<Panel_Repair>();
            if (rp != null) return S(JobKind.Repair, Estimate(w, Fraction(() => rp.GetActionProgress())));
            var ml = acc.TryCast<Panel_Milling>();
            if (ml != null) return S(JobKind.Mill, Estimate(w, Fraction(() => ml.GetActionProgress())));
            var sb = acc.TryCast<Panel_SnowShelterBuild>();
            if (sb != null) return S(JobKind.Shelter, sb.m_DurationHours * 60f);
            var si = acc.TryCast<Panel_SnowShelterInteract>();
            if (si != null) return S(JobKind.ShelterWork, Estimate(w, Fraction(() => si.GetActionProgress())));
            var ck = acc.TryCast<Panel_Cooking>();
            if (ck != null) return S(JobKind.Cook, Estimate(w, Fraction(() => ck.GetActionProgress())));
            if (acc.TryCast<Panel_Rest>() != null) return S(JobKind.Rest);
            return S(JobKind.Unknown);
        }

        private static bool _tryGetBroken;
        /// <summary>A panel only if the game has loaded it already (a panel that is not loaded runs no job; asking for it must not load it).</summary>
        private static T Loaded<T>(bool fallBackToGet) where T : Panel_Base
        {
            if (!_tryGetBroken)
            {
                try { return InterfaceManager.TryGetPanel<T>(out var p) ? p : null; }
                catch (Exception e) { _tryGetBroken = true; Oops("panel lookup", e); }
            }
            if (!fallBackToGet) return null;
            try { return InterfaceManager.GetPanel<T>(); } catch { return null; }
        }

        private static Sensed FromProgressBar(WorkTime w)
        {
            var gp = Loaded<Panel_GenericProgressBar>(true);
            if (gp == null || !gp.IsEnabled()) return S(JobKind.Unknown);
            string label = null; try { var l = gp.m_ProgressBarNameLabel; if (l != null) label = l.text; } catch { }
            // the bar's own numbers give the game time: its real seconds at the speed-up it set
            float planned = 0f;
            try
            {
                if (gp.m_TimeAccelerated && gp.m_DayLengthScaleAccelerated > 0f && gp.m_DayLengthScaleOriginal > 0f)
                    planned = gp.m_ProgressBarDurationSeconds * w.Rate() * (gp.m_DayLengthScaleOriginal / gp.m_DayLengthScaleAccelerated) * 60f;
            }
            catch { }
            byte k = JobKind.ProgressBar;
            try { if (On(gp.m_EatingObjects) || On(gp.m_DrinkingObjects) || On(gp.m_SubtitleAltEatingObjects) || On(gp.m_SubtitleAltDrinkingObjects)) k = JobKind.EatDrink; } catch { }
            if (k == JobKind.ProgressBar) { try { if (Fire.IsStartingFireUIInProgress()) k = JobKind.StartFire; } catch { } }
            if (k == JobKind.ProgressBar)
            {
                try { var hc = Loaded<Panel_IceFishingHoleClear>(false); if (hc != null && hc.m_IsClearingIce) k = JobKind.IceHole; } catch { }
            }
            if (k == JobKind.ProgressBar)
            {
                try { var f = Loaded<Panel_IceFishing>(false); if (f != null && f.IsFishing()) { k = JobKind.Fish; if (f.m_HoursToFish > 0) planned = f.m_HoursToFish * 60f; } } catch { }
            }
            // the panel that started the bar, if it stays open under it
            if (k == JobKind.ProgressBar) { try { var fa = Loaded<Panel_FirstAid>(false); if (fa != null && fa.IsEnabled()) k = JobKind.FirstAid; } catch { } }
            if (k == JobKind.ProgressBar) { try { var pw = Loaded<Panel_PickWater>(false); if (pw != null && pw.IsEnabled()) k = JobKind.Water; } catch { } }
            if (k == JobKind.ProgressBar) { try { var co = Loaded<Panel_CanOpening>(false); if (co != null && co.IsEnabled()) k = JobKind.OpenCan; } catch { } }
            return S(k, planned, null, label);
        }

        private static bool On(GameObject go) { try { return go != null && go.activeInHierarchy; } catch { return false; } }

        private static float Fraction(Func<UIProgressBar> get)
        {
            try { var b = get(); return b != null ? b.value : 0f; } catch { return 0f; }
        }

        /// <summary>The job's planned game minutes from how far its bar is and how much time it has passed so far.</summary>
        private static float Estimate(WorkTime w, float fraction)
        {
            if (w == null || fraction < 0.08f || fraction > 0.97f) return 0f;
            float gain = w.JobGainMin();
            return gain > 0.5f ? gain / fraction : 0f;
        }

        // =====================================================================================
        // texts (Turkish and English)
        // =====================================================================================
        private static readonly string[] _nowTr = { "iş yapıyor", "bir şey parçalıyor", "bir şey yapıyor", "leşten et çıkarıyor", "leşi parçalara ayırıyor", "okuyor", "tamir ediyor", "bileme yapıyor", "silah temizliyor", "bir eşyayı söküyor", "balık tutuyor", "buz kırıyor", "ateş yakıyor", "harita çıkarıyor", "kar sığınağı yapıyor", "kar sığınağıyla uğraşıyor", "tezgâhta çalışıyor", "iple uğraşıyor", "yemek hazırlıyor", "yiyip içiyor", "sersem yatıyor", "iş yapıyor", "dinleniyor", "ilk yardım yapıyor", "su alıyor", "konserve açıyor" };
        private static readonly string[] _nowEn = { "is busy with a job", "is breaking something down", "is crafting", "is harvesting a carcass", "is quartering a carcass", "is reading", "is repairing", "is sharpening", "is cleaning a gun", "is cutting up an item", "is fishing", "is breaking ice", "is starting a fire", "is mapping", "is building a snow shelter", "is working on a snow shelter", "is at the milling machine", "is working on a rope", "is preparing food", "is eating", "is lying stunned", "is busy with a job", "is resting", "is doing first aid", "is taking water", "is opening a can" };
        // Turkish past, third person ("okudu"); the player's own line adds "n" ("okudun")
        private static readonly string[] _pastTr = { "iş yaptı", "parçalama yaptı", "üretim yaptı", "et çıkardı", "leş parçaladı", "kitap okudu", "tamir yaptı", "bileme yaptı", "silah temizledi", "eşya söktü", "balık tuttu", "buz kırdı", "ateş yaktı", "harita çıkardı", "kar sığınağı yaptı", "kar sığınağıyla uğraştı", "tezgâhta çalıştı", "iple uğraştı", "yemek hazırladı", "yemek yedi", "sersem yattı", "iş yaptı", "dinlendi", "ilk yardım yaptı", "su aldı", "konserve açtı" };
        private static readonly string[] _pastEn = { "worked for {0}", "broke something down ({0})", "crafted for {0}", "harvested a carcass ({0})", "quartered a carcass ({0})", "read for {0}", "repaired for {0}", "sharpened for {0}", "cleaned a gun ({0})", "cut up an item ({0})", "fished for {0}", "broke ice ({0})", "started a fire ({0})", "mapped the area ({0})", "built a snow shelter ({0})", "worked on a snow shelter ({0})", "worked at the milling machine ({0})", "worked on a rope ({0})", "prepared food ({0})", "ate ({0})", "lay stunned ({0})", "worked for {0}", "rested ({0})", "did first aid ({0})", "took water ({0})", "opened a can ({0})" };
        private static readonly string[] _names = { "job", "breaking down", "crafting", "carcass harvest", "quartering", "reading", "repairing", "sharpening", "gun cleaning", "cutting up an item", "fishing", "breaking ice", "starting a fire", "mapping", "snow shelter", "snow shelter work", "milling machine", "rope", "cooking", "eating/drinking", "stunned", "progress bar job", "resting", "first aid", "taking water", "opening a can" };

        private static int K(byte kind) => kind < JobKind.Count ? kind : 0;
        internal static string KindName(byte kind) => _names[K(kind)];

        /// <summary>Game minutes as players read them: whole minutes under an hour, then hours (and minutes, to five).</summary>
        private static int Round(float min) => min >= 60f ? Mathf.RoundToInt(min / 5f) * 5 : Mathf.Max(1, Mathf.RoundToInt(min));
        internal static string Dur(float min, bool shortForm = false)
        {
            int m = Round(min);
            if (m < 60) return L.T($"{m} dk", $"{m} min");
            int h = m / 60, r = m % 60;
            if (r == 0) return shortForm ? L.T($"{h} sa", $"{h} h") : L.T($"{h} saat", h == 1 ? "1 hour" : $"{h} hours");
            return L.T($"{h} sa {r} dk", $"{h} h {r} min");
        }

        /// <summary>"Ali okuyor (1 sa)" / "Ali is reading (1 h)".</summary>
        internal static string StartLine(string name, byte kind, float planned) =>
            L.T($"{name} {_nowTr[K(kind)]} ({Dur(planned, true)})", $"{name} {_nowEn[K(kind)]} ({Dur(planned, true)})");

        /// <summary>"Ali 1 saat kitap okudu: saat herkes için 1 saat ilerledi." / "Ali read for 1 hour: the clock moved 1 hour for everybody."</summary>
        internal static string FriendLine(string name, byte kind, float jobMin, float movedMin) =>
            L.T($"{name} {Dur(jobMin)} {_pastTr[K(kind)]}: saat herkes için {Dur(movedMin)} ilerledi.",
                $"{name} {string.Format(_pastEn[K(kind)], Dur(jobMin))}: the clock moved {Dur(movedMin)} for everybody.");

        /// <summary>"1 saat kitap okudun: saat herkes için 1 saat ilerledi." / "You read for 1 hour: the clock moved 1 hour for everybody."</summary>
        internal static string OwnLine(byte kind, float jobMin, float movedMin) =>
            L.T($"{Dur(jobMin)} {_pastTr[K(kind)]}n: saat herkes için {Dur(movedMin)} ilerledi.",
                $"You {string.Format(_pastEn[K(kind)], Dur(jobMin))}: the clock moved {Dur(movedMin)} for everybody.");

        // =====================================================================================
        // friends hear about long jobs (Msg.JobNote)
        // =====================================================================================
        private static void SendNote(byte state, byte kind, float minutes, string scene)
        {
            try
            {
                if (!Connected()) return;
                var w = _mod.Net.Begin(Msg.JobNote);
                w.Put(_mod.Net.LocalId); w.Put(state); w.Put(kind); w.Put(minutes); w.Put(scene ?? "");
                _mod.Net.Send(w, DeliveryMethod.ReliableOrdered);
                NotesSent++;
            }
            catch (Exception e) { Oops("job note", e); }
        }

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg == Msg.JobNote) OnNote(from, r);
            else if (msg == Msg.KnowledgeShare) OnKnowledge(from, r);
        }

        private static void OnNote(byte from, NetDataReader r)
        {
            byte id = r.GetByte(), state = r.GetByte(), kind = r.GetByte(); float minutes = r.GetFloat(); string scene = r.GetString();
            if (_mod.Net.Mode == NetMode.Host)
            {
                id = from; // a client speaks for itself only
                var w = _mod.Net.Begin(Msg.JobNote);
                w.Put(id); w.Put(state); w.Put(kind); w.Put(minutes); w.Put(scene ?? "");
                _mod.Net.Send(w, DeliveryMethod.ReliableOrdered, id);
            }
            if (id == _mod.Net.LocalId || Network.RelayOnly) return;
            NotesHeard++;
            float now = Time.realtimeSinceStartup;
            if (state == NoteEnd) { Remote.Remove(id); return; }
            Remote[id] = new RemoteJob { Kind = kind, Planned = minutes, Since = now, Scene = scene };
            // a heads-up only for long jobs (the clock will jump when they end), never more than once a minute per friend
            if (minutes < LongJobMin || !WorldSync.InGame()) return;
            if (_lineShown.TryGetValue(id, out var t) && now - t < StartLineEvery) return;
            _lineShown[id] = now; StartLines++;
            string line = StartLine(NameOf(id), kind, minutes);
            CoopMod.Log("HUD: " + line);
            try { HUDMessage.AddMessage(line, 4f, false, true); } catch { }
        }

        // =====================================================================================
        // recipes and blueprints: what one player learns from a found item, everybody playing learns (Msg.KnowledgeShare)
        // =====================================================================================
        private static void ApplyHooks(HarmonyLib.Harmony h)
        {
            int ok = 0, all = 0;
            void Hook(Type t, string name, Type[] args, string postfix)
            {
                all++;
                try
                {
                    var m = HarmonyLib.AccessTools.Method(t, name, args);
                    if (m == null) throw new MissingMethodException(t.Name + "." + name);
                    HookGuard.Patch(h, m, postfix: new HarmonyLib.HarmonyMethod(typeof(JobSync), postfix));
                    ok++;
                }
                catch (Exception e) { CoopMod.Log($"Jobs: could not hook {t.Name}.{name} ({e.Message}): what one player learns there stays theirs"); }
            }
            Hook(typeof(Il2CppTLD.Cooking.RecipeBook), nameof(Il2CppTLD.Cooking.RecipeBook.UnlockRecipe), new[] { typeof(Il2CppTLD.Cooking.RecipeData) }, nameof(RecipeUnlockedPostfix));
            Hook(typeof(Il2CppTLD.Gear.BlueprintManager), nameof(Il2CppTLD.Gear.BlueprintManager.UnlockWithNotification), new[] { typeof(Il2CppTLD.Gear.BlueprintData) }, nameof(BlueprintUnlockedPostfix));
            Hook(typeof(Il2CppTLD.Gear.BlueprintManager), nameof(Il2CppTLD.Gear.BlueprintManager.UnlockSilent), new[] { typeof(Il2CppTLD.Gear.BlueprintData) }, nameof(BlueprintUnlockedPostfix));
            HooksOk = ok; HooksAll = all;
            CoopMod.Log($"Jobs: {ok} of {all} hooks in place (recipes and blueprints found by one player are learned by everybody playing)");
        }

        // Applied by hand (ApplyHooks). Postfixes: they only look at what the game has just done.
        private static void RecipeUnlockedPostfix(Il2CppTLD.Cooking.RecipeData recipe, bool __result)
        {
            if (_applying || !__result || _mod == null || _mod.Net.Mode == NetMode.Off) return;
            try { if (recipe != null) Share(KnowRecipe, recipe.name, RecipeTitle(recipe)); } catch (Exception e) { Oops("recipe hook", e); }
        }

        private static void BlueprintUnlockedPostfix(Il2CppTLD.Gear.BlueprintData bp)
        {
            if (_applying || _mod == null || _mod.Net.Mode == NetMode.Off) return;
            try { if (bp != null) Share(KnowBlueprint, bp.name, BlueprintTitle(bp)); } catch (Exception e) { Oops("blueprint hook", e); }
        }

        private static void Share(byte what, string name, string title)
        {
            if (!ShareKnowledge || string.IsNullOrEmpty(name) || !SharedWorld() || !WorldSync.InGame() || WorldSync.Loading()) return;
            float now = Time.realtimeSinceStartup;
            if (now < _shareMutedUntil) return;
            // a burst is the game setting up its lists (a load, a new game), not a player finding a card
            while (_shareTimes.Count > 0 && now - _shareTimes.Peek() > 10f) _shareTimes.Dequeue();
            if (_shareTimes.Count >= 6)
            {
                _shareMutedUntil = now + 60f; _shareTimes.Clear();
                CoopMod.Log("Jobs: many recipes/blueprints unlocked at once (the game setting up?): not shared for a minute");
                return;
            }
            _shareTimes.Enqueue(now);
            var w = _mod.Net.Begin(Msg.KnowledgeShare);
            w.Put(_mod.Net.LocalId); w.Put(what); w.Put(name);
            _mod.Net.Send(w, DeliveryMethod.ReliableOrdered);
            Shared++;
            LastLearn = $"shared {(what == KnowRecipe ? "recipe" : "blueprint")} {name} ({title})";
            CoopMod.Log("Jobs: " + LastLearn);
        }

        private static void OnKnowledge(byte from, NetDataReader r)
        {
            byte id = r.GetByte(), what = r.GetByte(); string name = r.GetString();
            if (_mod.Net.Mode == NetMode.Host)
            {
                id = from;
                var w = _mod.Net.Begin(Msg.KnowledgeShare);
                w.Put(id); w.Put(what); w.Put(name);
                _mod.Net.Send(w, DeliveryMethod.ReliableOrdered, id);
            }
            if (id == _mod.Net.LocalId || Network.RelayOnly || !ShareKnowledge || string.IsNullOrEmpty(name)) return;
            if (!SharedWorld() || !WorldSync.InGame() || WorldSync.Loading())
            {
                if (_learnLater.Count < 64) _learnLater.Add((id, what, name));
                return;
            }
            Learn(id, what, name);
        }

        private static void LearnPending()
        {
            if (WorldSync.Loading()) return;
            var list = _learnLater.ToArray(); _learnLater.Clear();
            foreach (var x in list) Learn(x.From, x.What, x.Name);
        }

        /// <summary>Learn a recipe or blueprint a friend found (the game's own unlock; nothing happens if it is known already).</summary>
        internal static string Learn(byte from, byte what, string name)
        {
            string title = name, result;
            _applying = true;
            try
            {
                if (what == KnowRecipe)
                {
                    var book = Il2CppTLD.Cooking.RecipeBook.Instance;
                    if (book == null) return Failed("no recipe book in this game");
                    var recipe = FindRecipe(book, name);
                    if (recipe == null) return Failed("recipe " + name + " is not in this game");
                    title = RecipeTitle(recipe);
                    if (book.IsRecipeUnlocked(recipe)) { LearnSkipped++; return LastLearn = $"recipe {name} already known"; }
                    book.UnlockRecipe(recipe);
                    result = $"learned recipe {name} from {NameOf(from)}";
                    Hud(L.T($"{NameOf(from)} bir tarif buldu: {title}. Sen de öğrendin.", $"{NameOf(from)} found a recipe: {title}. You know it now too."));
                }
                else
                {
                    var bm = Il2CppTLD.Gear.BlueprintManager.Instance;
                    if (bm == null) return Failed("no blueprint manager in this game");
                    var bp = FindBlueprint(bm, name);
                    if (bp == null) return Failed("blueprint " + name + " is not in this game");
                    title = BlueprintTitle(bp);
                    bool locked = true; try { locked = bp.IsLocked(false); } catch { }
                    if (!locked) { LearnSkipped++; return LastLearn = $"blueprint {name} already known"; }
                    bm.UnlockSilent(bp);
                    result = $"learned blueprint {name} from {NameOf(from)}";
                    Hud(L.T($"{NameOf(from)} bir üretim planı buldu: {title}. Sen de öğrendin.", $"{NameOf(from)} found a blueprint: {title}. You know it now too."));
                }
                Learned++;
                LastLearn = result;
                CoopMod.Log("Jobs: " + result);
                return result;
            }
            catch (Exception e) { Oops("learn " + name, e); return Failed(e.Message); }
            finally { _applying = false; }
        }

        private static string Failed(string why) { LearnFailed++; LastLearn = "could not learn: " + why; CoopMod.Log("Jobs: " + LastLearn); return LastLearn; }

        private static Il2CppTLD.Cooking.RecipeData FindRecipe(Il2CppTLD.Cooking.RecipeBook book, string name)
        {
            var all = book.AllRecipes;
            for (int i = 0; all != null && i < all.Count; i++)
            {
                var r = all[i];
                try { if (r != null && string.Equals(r.name, name, StringComparison.OrdinalIgnoreCase)) return r; } catch { }
            }
            return null;
        }

        private static Il2CppTLD.Gear.BlueprintData FindBlueprint(Il2CppTLD.Gear.BlueprintManager bm, string name)
        {
            var all = bm.GetAllBlueprints();
            for (int i = 0; all != null && i < all.Count; i++)
            {
                var b = all[i];
                try { if (b != null && string.Equals(b.name, name, StringComparison.OrdinalIgnoreCase)) return b; } catch { }
            }
            return null;
        }

        private static string RecipeTitle(Il2CppTLD.Cooking.RecipeData r)
        {
            try { var t = r.m_RecipeName != null ? r.m_RecipeName.Text() : null; if (!string.IsNullOrEmpty(t)) return t; } catch { }
            try { return r.name; } catch { return "?"; }
        }

        private static string BlueprintTitle(Il2CppTLD.Gear.BlueprintData b)
        {
            try { var t = b.GetDisplayedNameWithCount(); if (!string.IsNullOrEmpty(t)) return t; } catch { }
            try { return b.name; } catch { return "?"; }
        }

        private static void Hud(string s)
        {
            CoopMod.Log("HUD: " + s);
            try { if (WorldSync.InGame()) HUDMessage.AddMessage(s, 5f, false, true); } catch { }
        }

        // =====================================================================================
        // books: the reading progress lives on the book item (ResearchItem.m_ElapsedHours, saved inside the gear item).
        // Hand-over sends the whole item and keeps it; WP9's drop/pick-up and container paths must carry it too: these
        // two helpers are for them.
        // =====================================================================================
        /// <summary>Hours already read in this research book, or -1 if it is no research book.</summary>
        internal static float BookHours(GearItem gi)
        {
            try { var ri = gi != null ? gi.m_ResearchItem : null; return ri != null ? ri.m_ElapsedHours : -1f; } catch { return -1f; }
        }

        /// <summary>Set how far this research book has been read (the book a friend dropped, as it was in their hands).</summary>
        internal static bool SetBookHours(GearItem gi, float hours)
        {
            try
            {
                var ri = gi != null ? gi.m_ResearchItem : null;
                if (ri == null || hours < 0f) return false;
                ri.m_ElapsedHours = Mathf.Clamp(hours, 0f, Mathf.Max(0f, ri.m_TimeRequirementHours));
                return true;
            }
            catch { return false; }
        }

        // =====================================================================================
        // the state dump and the test commands
        // =====================================================================================
        private static string LocalLine()
        {
            var w = WorkTime.Instance;
            if (w == null) return "-";
            string pend = w.JumpPending ? " waiting_for_host" : "";
            if (!w.JobOn) return $"none (last: {Last}){pend}";
            return FormattableString.Invariant($"kind={KindName(Kind)} live={KindName(LiveKind)} planned_min={Planned:0} gain_min={w.JobGainMin():0.0} label='{Label}' what='{What}' note_sent={_noteSent} reading_shown={_readSet}{pend}");
        }

        private static string RemoteLine()
        {
            if (Remote.Count == 0) return "none";
            var sb = new StringBuilder();
            float now = Time.realtimeSinceStartup;
            foreach (var kv in Remote) sb.Append(FormattableString.Invariant($"{NameOf(kv.Key)}({kv.Key}): {KindName(kv.Value.Kind)} {kv.Value.Planned:0} min for {now - kv.Value.Since:0} s in {kv.Value.Scene}; "));
            return sb.ToString().TrimEnd(' ', ';');
        }

        private static bool TryF(string s, out float v) => float.TryParse((s ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        internal static byte ParseKind(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            if (byte.TryParse(s, out var b) && b < JobKind.Count) return b;
            for (byte i = 0; i < JobKind.Count; i++) if (_names[i].StartsWith(s, StringComparison.Ordinal) || _names[i].Replace(" ", "").StartsWith(s, StringComparison.Ordinal)) return i;
            return JobKind.Unknown;
        }

        private static float WorldNow()
        {
            var w = WorkTime.Instance;
            if (w != null && w.WorldHours >= 0f) return w.WorldHours;
            try { return GameManager.GetUniStorm().GetElapsedHours(); } catch { return -1f; }
        }

        private static float LocalNow() { try { return GameManager.GetUniStorm().GetElapsedHours(); } catch { return -1f; } }

        private static void RegisterCommands()
        {
            // job list | job kind | job sim <min> [kind] | job accel <min> [sec] | job both <min> [sec] | job note <kind> <min>
            // job books | job share on|off | job learn recipe|blueprint <name> | job known recipe|blueprint [filter]
            TestHarness.Register("job", a =>
            {
                string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
                var w = WorkTime.Instance;
                if (w == null) return TestHarness.Fail("no job time module");
                switch (sub)
                {
                    case "list":
                    case "state":
                    {
                        var sb = new StringBuilder();
                        w.WriteState(sb);
                        string work = sb.ToString().Replace("\n", " ; ");
                        int cut = work.IndexOf("work_trace", StringComparison.Ordinal);
                        if (cut > 0) work = work.Substring(0, cut);
                        return TestHarness.Ok($"local: {LocalLine()} | friends: {RemoteLine()} | {work.Trim(' ', ';')}");
                    }
                    case "kind":
                    {
                        var s = Sense(w);
                        return TestHarness.Ok(FormattableString.Invariant($"now={KindName(s.Kind)} planned_min={s.Planned:0} label='{s.Label}' what='{s.What}' | this job: {LocalLine()}"));
                    }
                    case "sim":
                    {
                        // sim <min> [kind]: a job of that many game minutes has just ended, counted through the real path
                        // (this game's clock is put ahead by it, as a job leaves it; the host moves the world's clock)
                        float min = a.Length > 1 && TryF(a[1], out var mv) ? mv : 30f;
                        byte kind = a.Length > 2 ? ParseKind(a[2]) : JobKind.Unknown;
                        float w0 = WorldNow(), l0 = LocalNow();
                        string no = w.Simulate(min, kind);
                        if (no != null) return TestHarness.Fail(no);
                        return TestHarness.Until(25f, () => !w.JumpPending, ok => ok
                            ? TestHarness.Ok(FormattableString.Invariant($"job {min:0} min ({KindName(kind)}): world {w0:0.000} -> {WorldNow():0.000} h (+{(WorldNow() - w0) * 60f:0} min), local {l0:0.000} -> {LocalNow():0.000}; {w.Last}"))
                            : TestHarness.Fail("the host did not answer in 25 s: " + w.Last), 0.25f);
                    }
                    case "accel":
                    case "both":
                    {
                        // accel <min> [sec]: the game's own speed-up (as its jobs do it), seen and counted by the real detection.
                        // both <min> [sec]: the same, then waits until things settle and gives the world's whole move: run it as
                        // "all job both 60 3" (every game at once): the world must move about 60 min in all, not 120.
                        float min = a.Length > 1 && TryF(a[1], out var mv) ? Mathf.Clamp(mv, 5f, 600f) : 30f;
                        float sec = a.Length > 2 && TryF(a[2], out var sv) ? Mathf.Clamp(sv, 0.5f, 30f) : 3f;
                        string guard = TestHarness.GuardBlocked();
                        if (guard != null) return TestHarness.Fail(guard + " (guard off skips this check)");
                        if (w.JobOn) return TestHarness.Fail("a job is running");
                        float w0 = WorldNow(), t0 = Time.realtimeSinceStartup; int jobs0 = w.Jobs;
                        float normal = w.Rate();
                        try { GameManager.GetTimeOfDayComponent().AccelerateTime(min, sec); } catch (Exception e) { return TestHarness.Fail("the game refused: " + e.Message); }
                        return TestHarness.Until(sec + 25f, () => w.Jobs > jobs0 && !w.JobOn && !w.JumpPending, ok =>
                        {
                            if (!ok) return TestHarness.Fail($"jobs {jobs0}->{w.Jobs} on={w.JobOn} waiting={w.JumpPending}; {w.Last}");
                            string seen = FormattableString.Invariant($"seen as a job of {w.LastJobMin:0} min ({KindName(Kind)})");
                            if (sub == "accel") return TestHarness.Ok(FormattableString.Invariant($"{seen}; world +{(WorldNow() - w0) * 60f:0} min; {w.Last}"));
                            return TestHarness.Later(8f, () =>
                            {
                                // the world's move beyond its normal pace since the command began
                                float extra = (WorldNow() - w0 - (Time.realtimeSinceStartup - t0) * normal) * 60f;
                                return TestHarness.Ok(FormattableString.Invariant($"{seen}; the world moved {extra:0} min beyond its normal pace in all (one job of {min:0} min: about {min:0}); {w.Last}"));
                            });
                        }, 0.25f);
                    }
                    case "note":
                    {
                        // tell the friends a job started (as a real one would), to see their line
                        byte kind = a.Length > 1 ? ParseKind(a[1]) : JobKind.Read;
                        float min = a.Length > 2 && TryF(a[2], out var mv) ? mv : 60f;
                        if (!Connected()) return TestHarness.Fail("not connected");
                        SendNote(NoteStart, kind, min, CoopMod.CurrentScene());
                        return TestHarness.Later(4f, () => { SendNote(NoteEnd, kind, min, CoopMod.CurrentScene()); return TestHarness.Ok($"told the friends: {KindName(kind)} {min:0} min (ended after 4 s)"); });
                    }
                    case "books":
                    {
                        var sb = new StringBuilder(); int n = 0;
                        try
                        {
                            var items = GameManager.GetInventoryComponent().m_Items;
                            for (int i = 0; items != null && i < items.Count; i++)
                            {
                                GearItem g = null; try { g = items[i].m_GearItem; } catch { }
                                float hrs = BookHours(g);
                                if (hrs < 0f) continue;
                                n++;
                                int need = 0; try { need = g.m_ResearchItem.m_TimeRequirementHours; } catch { }
                                string nm = "?"; try { nm = ItemSync.PrefabName(g.gameObject); } catch { }
                                sb.Append(FormattableString.Invariant($"{nm} {hrs:0.00}/{need} h; "));
                            }
                        }
                        catch (Exception e) { return TestHarness.Fail(e.Message); }
                        return TestHarness.Ok($"{n} research book(s) in the bag: {sb.ToString().TrimEnd(' ', ';')}");
                    }
                    case "bookhours":
                    {
                        // bookhours <prefab> <hours>: set the reading progress of that book in the bag (to test that it travels)
                        if (a.Length < 3 || !TryF(a[2], out var hv)) return TestHarness.Fail("usage: job bookhours <prefab> <hours>");
                        var items = GameManager.GetInventoryComponent().m_Items;
                        for (int i = 0; items != null && i < items.Count; i++)
                        {
                            GearItem g = null; try { g = items[i].m_GearItem; } catch { }
                            string nm = null; try { nm = ItemSync.PrefabName(g.gameObject); } catch { }
                            if (g == null || !string.Equals(nm, a[1], StringComparison.OrdinalIgnoreCase)) continue;
                            return SetBookHours(g, hv) ? TestHarness.Ok($"{nm}: {BookHours(g):0.00} h read") : TestHarness.Fail(nm + " is no research book");
                        }
                        return TestHarness.Fail("no " + a[1] + " in the bag");
                    }
                    case "share":
                        if (a.Length > 1) ShareKnowledge = a[1].ToLowerInvariant() != "off";
                        return TestHarness.Ok("recipe/blueprint sharing " + (ShareKnowledge ? "on" : "off"));
                    case "learn":
                    {
                        // learn recipe|blueprint <name>: unlock it here the game's own way (the hook then tells the friends)
                        if (a.Length < 3) return TestHarness.Fail("usage: job learn recipe|blueprint <name>");
                        bool recipe = a[1].ToLowerInvariant().StartsWith("r");
                        int shared0 = Shared;
                        try
                        {
                            if (recipe)
                            {
                                var book = Il2CppTLD.Cooking.RecipeBook.Instance; var r = book != null ? FindRecipe(book, a[2]) : null;
                                if (r == null) return TestHarness.Fail("no recipe " + a[2]);
                                bool was = book.IsRecipeUnlocked(r);
                                bool now = book.UnlockRecipe(r);
                                return TestHarness.Ok($"recipe {a[2]}: known before={was}, unlocked now={now}, shared={Shared - shared0}");
                            }
                            var bm = Il2CppTLD.Gear.BlueprintManager.Instance; var b = bm != null ? FindBlueprint(bm, a[2]) : null;
                            if (b == null) return TestHarness.Fail("no blueprint " + a[2]);
                            bool lockedBefore = b.IsLocked(false);
                            bm.UnlockWithNotification(b);
                            return TestHarness.Ok($"blueprint {a[2]}: locked before={lockedBefore}, after={b.IsLocked(false)}, shared={Shared - shared0}");
                        }
                        catch (Exception e) { return TestHarness.Fail(e.Message); }
                    }
                    case "known":
                    {
                        // known recipe|blueprint [filter]: what this game knows (names to use with "learn", and to compare both games)
                        bool recipe = a.Length < 2 || a[1].ToLowerInvariant().StartsWith("r");
                        string like = a.Length > 2 ? a[2].ToLowerInvariant() : null;
                        var sb = new StringBuilder(); int known = 0, all = 0;
                        try
                        {
                            if (recipe)
                            {
                                var book = Il2CppTLD.Cooking.RecipeBook.Instance; var list = book != null ? book.AllRecipes : null;
                                for (int i = 0; list != null && i < list.Count; i++)
                                {
                                    var r = list[i]; if (r == null) continue; all++;
                                    bool k = book.IsRecipeUnlocked(r); if (k) known++;
                                    if (like == null || r.name.ToLowerInvariant().Contains(like)) sb.Append(r.name).Append(k ? "+ " : "- ");
                                }
                            }
                            else
                            {
                                var bm = Il2CppTLD.Gear.BlueprintManager.Instance; var list = bm != null ? bm.GetAllBlueprints() : null;
                                for (int i = 0; list != null && i < list.Count; i++)
                                {
                                    var b = list[i]; if (b == null) continue; all++;
                                    bool k = !b.IsLocked(false); if (k) known++;
                                    if (like != null && b.name.ToLowerInvariant().Contains(like)) sb.Append(b.name).Append(k ? "+ " : "- ");
                                }
                            }
                        }
                        catch (Exception e) { return TestHarness.Fail(e.Message); }
                        string text = sb.ToString(); if (text.Length > 1500) text = text.Substring(0, 1500) + "...";
                        return TestHarness.Ok($"{(recipe ? "recipes" : "blueprints")}: {known} of {all} known; {text.Trim()}");
                    }
                }
                return TestHarness.Fail("usage: job list|kind|sim <min> [kind]|accel <min> [sec]|both <min> [sec]|note <kind> <min>|books|bookhours <prefab> <h>|share on|off|learn recipe|blueprint <name>|known recipe|blueprint [filter]");
            });
        }
    }
}
