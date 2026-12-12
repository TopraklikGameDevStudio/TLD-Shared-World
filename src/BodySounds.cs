using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// The survivor's own sounds at the friend's figure (0.15, WP14): when this game plays one of its player's body
    /// sounds - pain from an affliction, a cough, panting, shivering, the tired / hungry / cold lines, eating and
    /// drinking, first aid - or the tool sound of a job (sawing, cutting, crafting, repairing, fishing ...), its name
    /// goes to the friends, and their games play the same sound at this player's figure (within a few tens of metres).
    ///
    /// Only names from a fixed list are ever sent or played (never music, interface, ambience or anything global), the
    /// receiver checks the list again, and every sound can be muted per kind (settings ArkadasVucutSesleri,
    /// ArkadasYemeSesleri, ArkadasIsSesleri: the answer to bug 14 "game sounds out of sync" if one of them bothers).
    /// Loops (job tools, eating) are stopped when the game stops them here, when the job is over, when their sender
    /// stops saying "still playing", on a scene change and when the friend leaves.
    ///
    /// Not here, on purpose (one source per moment): shots, throws, struggles and sudden hurt (WP2), footsteps (WP11),
    /// the downed player's sounds (WP6). A pain sound within a moment of sudden damage is left to WP2's hurt effect.
    /// The game's sound calls are hooked only once a session has been started in this run of the game.
    /// </summary>
    internal static class BodySounds
    {
        internal const byte CatNone = 0, CatVoice = 1, CatEat = 2, CatJob = 3;
        private const byte OpPlay = 1, OpStop = 2, OpAlive = 3, OpStopAll = 4;
        private const float PainQuietSeconds = 1.6f, PainDelay = 0.2f, OneShotLife = 15f, AliveEvery = 2f, AliveTimeout = 7f, LoopCap = 900f;

        /// <summary>
        /// How far each kind is played (m). The game may mix its player's voice and job sounds without distance (they are
        /// meant to be heard as one's own): then a friend inside this range is heard at full loudness, so it is kept short.
        /// </summary>
        internal static float VoiceRange = 25f, EatRange = 12f, JobRange = 35f;
        /// <summary>Test switches: send this game's sounds / play the friends' sounds at all.</summary>
        internal static bool SendOn = true, PlayOn = true;

        internal sealed class Entry { public string Name; public uint Id; public byte Cat; public bool Pain, Loopy; }

        // ---------------------------------------------------------------------------------
        // the list: what counts as this player's body or job sound (upper case event names of Il2CppAK.EVENTS)
        // ---------------------------------------------------------------------------------
        private static readonly string[] VoicePrefix = { "PLAY_VO", "PLAY_EXERTION" };
        private static readonly HashSet<string> VoiceExact = new(StringComparer.Ordinal)
        {
            "PLAY_HUNGERSTOMACHGROWL", "PLAY_VERYHUNGRY", "PLAY_STARVING", "PLAY_VERYTHIRSTY", "PLAY_THIRSTDRYMOUTH",
            "PLAY_FATIGUEVERYTIRED", "PLAY_FATIGUEYAWN", "PLAY_FREEZING", "PLAY_VERYCOLD", "PLAY_COLDTEETHCHATTERING",
            "PLAY_HYPOTHERMIA", "PLAY_FOODPOISONING", "PLAY_DYSENTERY", "PLAY_INFECTION", "PLAY_BLEEDING", "PLAY_BLEEDINGSERIOUS",
            "PLAY_HEADACHE_ELECTROSTATICFOG", "PLAY_HEADACHE_ENERGYBOOST", "PLAY_CHEMICALPOISONINGAFFLICTIONVO",
            "PLAY_CHEMICALPOISONINGRISKGAINEDVO", "PLAY_CHEMICALPOISONINGRISKLOSTVO", "PLAY_SUFFOCATIONCOUGH",
            "PLAY_GENERALINJURYLOW", "PLAY_INTERACTIVETRAVOIS_PICKUP_VO", "PLAY_INTERACTIVETRAVOIS_PUTDOWN_VO",
        };
        private static readonly string[] EatPrefix = { "PLAY_EAT", "PLAY_DRINK", "PLAY_FIRSTAID" };
        private static readonly HashSet<string> EatExact = new(StringComparer.Ordinal) { "PLAY_STIMPACK" };
        private static readonly string[] JobPrefix =
        {
            "PLAY_CRAFTING", "PLAY_HARVESTING", "PLAY_HARVESTCARCASS_", "PLAY_BREAKDOWN", "PLAY_REPAIRING", "PLAY_SHARPENING",
            "PLAY_RIFLECLEANING", "PLAY_RESEARCHBOOK", "PLAY_MAPCHARCOALWRITING", "PLAY_ICEBREAKINGCHOPPING", "PLAY_FISHINGLOOP",
            "PLAY_FISHCATCH", "PLAY_FISHLINESNAP", "PLAY_FISHRELEASE", "PLAY_SALTDEPOSITSCRAPING", "PLAY_SNDACTIONFIRE",
            "PLAY_BOLTCUTTING", "PLAY_LOCKERPRYOPEN", "PLAY_CLOTHESTEARING", "PLAY_SPRAYPAINTCAN_SPRAY", "PLAY_SPRAYPAINTCAN_ERASE",
            "PLAY_MILLINGMACHINEREPAIR", "PLAY_LEANTOSHELTER_BUILD", "PLAY_ROCKCACHE",
        };
        // other modules own these moments (WP2: hurt, throws, falls of the body; WP6: death), or they are no body sound
        private static readonly string[] Never =
        {
            "PLAY_EXERTIONTHROW", "PLAY_EXERTIONDAMAGE", "PLAY_PLAYERDAMAGE", "PLAY_BODYFALL", "PLAY_PLAYERDEATH", "PLAY_PLAYERDIE",
            "PLAY_ROCKCACHEOPEN", "PLAY_ROCKCACHECLOSE", "PLAY_SNDACTIONFIREBLUEFLARE", "PLAY_SNDACTIONFIREFLARE", "PLAY_SNDACTIONFIRETORCH",
        };
        // pain that may be the game's reaction to sudden damage: left to WP2 within a moment of a condition drop
        private static readonly string[] PainPrefix =
        {
            "PLAY_EXERTIONPAIN", "PLAY_GENERALINJURY", "PLAY_VOLAND", "PLAY_VOBURNDAMAGE", "PLAY_VOBURNSTEAMDAMAGE", "PLAY_VOELECTRICALDAMAGE",
        };
        // voice sounds that may loop until the game stops them
        private static readonly string[] LoopyVoice = { "PLAY_COLDTEETHCHATTERING" };

        private static readonly List<string> _claims = new();
        private static readonly HashSet<string> _deny = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, byte> _allow = new(StringComparer.Ordinal);

        /// <summary>
        /// Another module plays these sounds itself (e.g. Claim("PLAY_BREAKDOWN") if WP3 plays the breakdown sound at the
        /// object): never relayed here, so nothing is heard twice. A prefix of upper case event names.
        /// </summary>
        internal static void Claim(string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return;
            prefix = prefix.ToUpperInvariant();
            if (_claims.Contains(prefix)) return;
            _claims.Add(prefix);
            _tablesBuilt = false;
            CoopMod.Log($"Body sounds: {prefix}* is played by another module and is not relayed");
        }

        internal static byte Classify(string n, out bool pain, out bool loopy)
        {
            pain = false; loopy = false;
            if (string.IsNullOrEmpty(n) || !n.StartsWith("PLAY_", StringComparison.Ordinal)) return CatNone;
            if (_deny.Contains(n)) return CatNone;
            foreach (var p in _claims) if (n.StartsWith(p, StringComparison.Ordinal)) return CatNone;
            foreach (var p in Never) if (n.StartsWith(p, StringComparison.Ordinal)) return CatNone;
            byte cat;
            if (_allow.TryGetValue(n, out var forced)) cat = forced;
            else if (VoiceExact.Contains(n) || StartsAny(n, VoicePrefix)) cat = CatVoice;
            else if (EatExact.Contains(n) || StartsAny(n, EatPrefix)) cat = CatEat;
            else if (StartsAny(n, JobPrefix)) cat = CatJob;
            else return CatNone;
            pain = StartsAny(n, PainPrefix);
            loopy = cat != CatVoice || StartsAny(n, LoopyVoice);
            return cat;
        }

        private static bool StartsAny(string n, string[] prefixes)
        {
            foreach (var p in prefixes) if (n.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static string CatName(byte c) => c == CatVoice ? "voice" : c == CatEat ? "eat" : c == CatJob ? "job" : "none";

        // ---------------------------------------------------------------------------------
        // the tables, made once from the game's own event list
        // ---------------------------------------------------------------------------------
        private static readonly Dictionary<uint, Entry> _byId = new();
        private static readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);
        private static readonly Dictionary<uint, string> _stopFamilies = new(); // STOP_X id -> "PLAY_X" (stops those loops)
        private static bool _tablesBuilt; private static int _eventCount;

        /// <summary>The Wwise id of an event name (FNV-1, lower case: as GameSound.Id), without making a new string.</summary>
        private static uint Fnv(string s)
        {
            uint h = 2166136261u;
            int a = 0, b = s.Length;
            while (a < b && s[a] <= ' ') a++;
            while (b > a && s[b - 1] <= ' ') b--;
            for (int i = a; i < b; i++)
            {
                char ch = s[i];
                if (ch >= 'A' && ch <= 'Z') ch = (char)(ch + 32);
                h *= 16777619u; h ^= (byte)ch;
            }
            return h;
        }

        private static void EnsureTables()
        {
            if (_tablesBuilt) return;
            _tablesBuilt = true;
            _byId.Clear(); _byName.Clear(); _stopFamilies.Clear();
            var stops = new List<(string Name, uint Id)>();
            try
            {
                var props = typeof(Il2CppAK.EVENTS).GetProperties(BindingFlags.Public | BindingFlags.Static);
                _eventCount = props.Length;
                int mismatch = 0;
                foreach (var p in props)
                {
                    string n = p.Name.ToUpperInvariant();
                    if (n.StartsWith("STOP_", StringComparison.Ordinal)) { stops.Add((n, Fnv(n))); continue; }
                    byte cat = Classify(n, out bool pain, out bool loopy);
                    if (cat == CatNone) continue;
                    var e = new Entry { Name = n, Id = Fnv(n), Cat = cat, Pain = pain, Loopy = loopy };
                    _byId[e.Id] = e; _byName[n] = e;
                    // the game's own number for it, in case it is not the hash of the name
                    try { if (p.GetValue(null) is uint real && real != 0 && real != e.Id) { _byId[real] = e; mismatch++; } } catch { }
                }
                foreach (var (n, id) in stops)
                {
                    string family = "PLAY_" + n.Substring(5);
                    foreach (var e in _byName.Values) if (e.Name.StartsWith(family, StringComparison.Ordinal)) { _stopFamilies[id] = family; break; }
                }
                CoopMod.Log($"Body sounds: {_byName.Count} of {_eventCount} game sounds are relayed (voice {Count(CatVoice)}, eating {Count(CatEat)}, jobs {Count(CatJob)}), {_stopFamilies.Count} stop event(s)"
                    + (mismatch > 0 ? $", {mismatch} with a game number other than the name's hash" : ""));
            }
            catch (Exception e) { Oops("reading the game's sound list (nothing is relayed)", e); }
        }

        private static int Count(byte cat) { int n = 0; foreach (var e in _byName.Values) if (e.Cat == cat) n++; return n; }

        // ---------------------------------------------------------------------------------
        // state
        // ---------------------------------------------------------------------------------
        private static CoopMod _mod;
        private static int _mainThread;
        /// <summary>A shared world is played right now: the hooks look at the game's sounds only then (read every call: keep it a field).</summary>
        internal static volatile bool Live;
        private static bool _blocked, _alone = true; // another module's moment (down, struggle) / no friend in this scene
        private static bool _replaying;              // we are playing a friend's sound ourselves: never send it back
        private static string _scene;
        private static float _hurtAt = -100f, _lastHp = -1f; private static bool _wasStruggling;
        private static float _nextState, _nextChecks, _nextAlive, _nextFollow, _idleSince = -1f;
        private static bool _stopHookWorks, _resendLoops; private static float _resendSince = -1f;
        private static float _budget = 8f, _budgetAt;
        private static ushort _token;
        private static readonly HashSet<string> _said = new();

        private sealed class LocalRec { public ushort Token; public Entry E; public uint Playing; public IntPtr Source; public float At; public bool Sent; }
        private static readonly List<LocalRec> _local = new();           // this player's sounds, oldest first
        private struct Pending { public Entry E; public GameObject Go; public uint Playing; public float At; }
        private static readonly List<Pending> _pain = new();             // pain sounds waiting a moment (sudden damage?)

        private struct Out { public byte Op; public ushort Token; public string Name; public byte Flags; }
        private static readonly List<Out> _outbox = new();               // sent from the tick, never from inside a game call

        private sealed class RemoteRec { public byte From; public ushort Token; public Entry E; public uint Playing; public float Started, LastAlive; public bool Loopy; public string Key; }
        private static readonly List<RemoteRec> _remote = new();
        private static readonly Dictionary<byte, (string Name, float At)> _lastHeard = new();
        private static readonly Dictionary<byte, (IntPtr Root, Transform Head)> _heads = new();
        private static readonly string[] _keys = new string[512];

        private static MelonPreferences_Entry<bool> _voiceOn, _eatOn, _jobOn, _shareOn;
        /// <summary>The setting VucutSesleriniPaylas: off = this game's sound calls are never hooked and nothing of ours is sent.</summary>
        private static bool ShareSetting { get { try { return _shareOn == null || _shareOn.Value; } catch { return true; } } }

        // counters for the state dump
        internal static int Heard, Sent, Relayed, Received, Played, PlayFailed, Far, MutedCount, Refused, Missed, Suppressed,
            PainSuppressed, OwnIgnored, NotBusy, Deduped, RateDropped, StopsSeen, StopsSent, IdleStops, Errors, Bad;
        internal static string LastSent = "-", LastPlayed = "-", LastError = "-";

        // =====================================================================================
        // install
        // =====================================================================================
        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            _mainThread = Environment.CurrentManagedThreadId;
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop") ?? MelonPreferences.CreateCategory("TLDCoop", "TLD Ortak Dunya");
                _voiceOn = cat.CreateEntry("ArkadasVucutSesleri", true, "Hear your friends' body sounds at their figure: coughing, pain, shivering, panting, tired, hungry and cold lines / Arkadaslarinin vucut seslerini figurlerinde duy: oksuruk, aci, titreme, nefes nefese kalma, yorgunluk, aclik ve usume sozleri");
                _eatOn = cat.CreateEntry("ArkadasYemeSesleri", true, "Hear your friends eating, drinking and using first aid / Arkadaslarinin yemek yerken, icerken ve ilk yardim yaparken cikardigi sesleri duy");
                _jobOn = cat.CreateEntry("ArkadasIsSesleri", true, "Hear the tools of your friends' jobs: sawing, cutting, crafting, repairing, fishing, writing a map / Arkadaslarinin islerinin alet seslerini duy: testere, kesme, yapma, onarma, balik, harita cizme");
                _shareOn = cat.CreateEntry("VucutSesleriniPaylas", true, "Let your friends hear your survivor's body, eating and job sounds (off = the mod does not look at the game's sounds at all) / Karakterinin vucut, yemek ve is seslerini arkadaslarin duysun (kapatilirsa mod oyunun seslerine hic bakmaz)");
            }
            catch (Exception e) { CoopMod.Log("Body sounds: the settings could not be made (" + e.Message + "); every kind is heard"); }
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += id => { try { RemoteStopAll(id); _lastHeard.Remove(id); _heads.Remove(id); } catch { } };
            mod.Net.OnStopped += () => { try { Reset(); } catch { } };
            CoopEvents.PlayerInWorld += (id, scene) => { if (scene != null && scene == _scene) _resendLoops = true; };
            CoopMod.AddTick("Body sounds", Tick);
            RegisterCommands();
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Body sounds: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static void Reset()
        {
            StopAllRemote();
            _local.Clear(); _pain.Clear(); _outbox.Clear(); _lastHeard.Clear(); _heads.Clear();
            Live = false; _scene = null; _idleSince = -1f;
        }

        // =====================================================================================
        // hooks (placed the first time a session is on: a game that never plays together is never touched)
        // =====================================================================================
        private static readonly List<(string What, bool Ok)> _hooks = new();
        private static readonly List<(string What, MethodBase Target, string Patch)> _placed = new();
        private static bool _hooksTried;
        internal static string HookText { get { int ok = 0; foreach (var h in _hooks) if (h.Ok) ok++; return _hooksTried ? $"{ok}/{_hooks.Count}" : "not yet"; } }

        private static MethodBase FindMethod(Type t, string name, string firstParam, int count)
        {
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name) continue;
                ParameterInfo[] ps;
                try { ps = m.GetParameters(); } catch { continue; }
                if (ps.Length != count) continue;
                string tn;
                try { tn = ps[0].ParameterType.Name; } catch { continue; }
                if (tn == firstParam) return m;
            }
            return null;
        }

        private static void EnsureHooks()
        {
            if (_hooksTried) return;
            _hooksTried = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var h = _mod.HarmonyInstance;
            var pt = typeof(BodySoundPatches);
            void Hook(string what, Func<MethodBase> find, string prefix, string postfix)
            {
                bool ok = false;
                try
                {
                    var m = find();
                    if (m == null) throw new MissingMethodException("not in this game version");
                    HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(pt, prefix) : null, postfix: postfix != null ? new HarmonyMethod(pt, postfix) : null);
                    _placed.Add((what, m, prefix ?? postfix));
                    ok = true;
                }
                catch (Exception e) { CoopMod.Log($"Body sounds: could not hook {what} ({e.Message})"); }
                _hooks.Add((what, ok));
            }
            var gam = typeof(GameAudioManager); var pv = typeof(PlayerVoice);
            // the survivor's voice lines (PlayerVoice posts them with a callback: the "voice" call of the audio manager)
            Hook("GameAudioManager.PlayVoiceWithPositionTracking", () => FindMethod(gam, "PlayVoiceWithPositionTracking", "String", 3), null, nameof(BodySoundPatches.VoicePost));
            Hook("PlayerVoice.Play(name)", () => FindMethod(pv, "Play", "String", 4), null, nameof(BodySoundPatches.VoiceByName));
            Hook("PlayerVoice.Play(id)", () => FindMethod(pv, "Play", "UInt32", 5), null, nameof(BodySoundPatches.VoiceById));
            Hook("PlayerVoice.Play(event)", () => FindMethod(pv, "Play", "Event", 4), null, nameof(BodySoundPatches.VoiceByEvent));
            // everything else the game plays (eating, first aid, job tools, panting, shivering ...)
            Hook("GameAudioManager.PlaySound(name)", () => FindMethod(gam, "PlaySound", "String", 2), null, nameof(BodySoundPatches.ByName));
            Hook("GameAudioManager.PlaySound(id)", () => FindMethod(gam, "PlaySound", "UInt32", 2), null, nameof(BodySoundPatches.ById));
            Hook("GameAudioManager.PlaySound(event)", () => FindMethod(gam, "PlaySound", "Event", 2), null, nameof(BodySoundPatches.ByEvent));
            Hook("GameAudioManager.Play3DSound(name)", () => FindMethod(gam, "Play3DSound", "String", 2), null, nameof(BodySoundPatches.ByName));
            Hook("GameAudioManager.Play3DSound(id)", () => FindMethod(gam, "Play3DSound", "UInt32", 2), null, nameof(BodySoundPatches.ById));
            Hook("GameAudioManager.Play3DSound(event)", () => FindMethod(gam, "Play3DSound", "Event", 2), null, nameof(BodySoundPatches.ByEvent));
            Hook("GameAudioManager.PlaySoundWithPositionTracking(name)", () => FindMethod(gam, "PlaySoundWithPositionTracking", "String", 4), null, nameof(BodySoundPatches.ByName));
            Hook("GameAudioManager.PlaySoundWithPositionTracking(event)", () => FindMethod(gam, "PlaySoundWithPositionTracking", "Event", 4), null, nameof(BodySoundPatches.ByEvent));
            // how the game stops a loop (a job's tool sound, eating): the friends' copies stop with it
            Hook("GameAudioManager.StopPlayingID", () => FindMethod(gam, "StopPlayingID", "UInt32&", 2), nameof(BodySoundPatches.StopId), null);
            Hook("PlayerVoice.Stop", () => FindMethod(pv, "Stop", "UInt32", 1), nameof(BodySoundPatches.VoiceStop), null);
            Hook("GameAudioManager.StopAllSoundsFromGameObject", () => FindMethod(gam, "StopAllSoundsFromGameObject", "GameObject", 1), nameof(BodySoundPatches.StopAllOn), null);
            int n = 0; foreach (var x in _hooks) if (x.Ok) n++;
            CoopMod.Log($"Body sounds: {n} of {_hooks.Count} hooks in place ({watch.ElapsedMilliseconds} ms; placed now that a session is on)");
        }

        // =====================================================================================
        // what the hooks see (main thread only; cheap: a hash and a table look-up for anything not on the list)
        // =====================================================================================
        private static float _watchUntil = -1f;
        private static readonly Dictionary<uint, int> _watched = new();

        // where a sound was seen: the audio manager's ordinary calls, its voice call (how PlayerVoice really plays a
        // line), or PlayerVoice.Play itself (which may only queue the line: then it is taken when it really plays)
        internal const byte ViaAudio = 0, ViaVoicePost = 1, ViaPlayerVoice = 2;
        private static bool _voicePostSeen;

        internal static void HeardName(string name, GameObject go, uint playing, byte via)
        {
            if (string.IsNullOrEmpty(name) || Environment.CurrentManagedThreadId != _mainThread) return;
            HeardId(Fnv(name), go, playing, via);
        }

        internal static void HeardId(uint id, GameObject go, uint playing, byte via)
        {
            if (id == 0 || Environment.CurrentManagedThreadId != _mainThread) return;
            try
            {
                if (_byId.TryGetValue(id, out var e))
                {
                    if (via == ViaVoicePost) _voicePostSeen = true;
                    // once the voice call is known to work, a PlayerVoice.Play that did not start (queued, refused) is not relayed
                    if (via == ViaPlayerVoice && playing == 0 && _voicePostSeen) return;
                    LocalPlay(e, go, playing);
                }
                else if (_stopFamilies.TryGetValue(id, out var family)) LocalStopFamily(family);
                if (_watchUntil > 0f) Watch(id);
            }
            catch (Exception ex) { Oops("looking at a sound the game played", ex); }
        }

        private static readonly Dictionary<Type, PropertyInfo> _idProps = new();
        private static readonly Dictionary<Type, PropertyInfo> _nameProps = new();

        internal static void HeardEvent(Il2CppObjectBase ev, GameObject go, uint playing, byte via)
        {
            if (ev == null || Environment.CurrentManagedThreadId != _mainThread) return;
            uint id = 0;
            try
            {
                // a Wwise event object: its Id (the event's number), else its Name
                var t = ev.GetType();
                if (!_idProps.TryGetValue(t, out var p)) { p = t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance); _idProps[t] = p; }
                if (p != null && p.GetValue(ev) is uint u) id = u;
                if (id == 0)
                {
                    if (!_nameProps.TryGetValue(t, out var np)) { np = t.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance); _nameProps[t] = np; }
                    if (np != null && np.GetValue(ev) is string s && s.Length > 0) id = Fnv(s);
                }
            }
            catch (Exception e) { Oops("reading a Wwise event's number", e); return; }
            HeardId(id, go, playing, via);
        }

        internal static void HeardStop(uint playing)
        {
            if (playing == 0 || _local.Count == 0 || _replaying || Environment.CurrentManagedThreadId != _mainThread) return;
            try
            {
                for (int i = _local.Count - 1; i >= 0; i--)
                {
                    var r = _local[i];
                    if (r.Playing != playing) continue;
                    _local.RemoveAt(i);
                    StopsSeen++;
                    if (r.E.Loopy) _stopHookWorks = true;
                    if (r.Sent) Enqueue(OpStop, r.Token, null, 0);
                }
            }
            catch (Exception e) { Oops("a stop the game made", e); }
        }

        internal static void HeardStopAll(GameObject go)
        {
            if (go == null || _local.Count == 0 || _replaying || Environment.CurrentManagedThreadId != _mainThread) return;
            try
            {
                IntPtr p = go.Pointer;
                for (int i = _local.Count - 1; i >= 0; i--)
                {
                    var r = _local[i];
                    if (r.Source != p) continue;
                    _local.RemoveAt(i);
                    StopsSeen++;
                    if (r.Sent) Enqueue(OpStop, r.Token, null, 0);
                }
            }
            catch (Exception e) { Oops("a stop-all the game made", e); }
        }

        private static void LocalStopFamily(string family)
        {
            for (int i = _local.Count - 1; i >= 0; i--)
            {
                var r = _local[i];
                if (!r.E.Name.StartsWith(family, StringComparison.Ordinal)) continue;
                _local.RemoveAt(i);
                StopsSeen++;
                if (r.Sent) Enqueue(OpStop, r.Token, null, 0);
            }
        }

        private static void Watch(uint id)
        {
            if (Time.realtimeSinceStartup > _watchUntil) return;
            if (_watched.Count < 400) { _watched.TryGetValue(id, out int c); _watched[id] = c + 1; }
        }

        /// <summary>Is this one of the mod's own sound objects (a friend's step, shot, voice ... played here)? Then it is no sound of this player.</summary>
        private static bool IsOurs(GameObject go)
        {
            try
            {
                var t = go.transform;
                for (int i = 0; i < 8 && t != null; i++, t = t.parent)
                {
                    var n = t.name;
                    if (n != null && n.StartsWith("TLDCoop", StringComparison.Ordinal)) return true;
                }
                return false;
            }
            catch { return true; } // cannot tell: silence is better than an echo
        }

        private static void LocalPlay(Entry e, GameObject go, uint playing)
        {
            if (_replaying || !SendOn || !ShareSetting) return;
            float now = Time.realtimeSinceStartup;
            // the same sound seen by two hooks (PlayerVoice, then the audio manager it calls): relayed once
            for (int i = _local.Count - 1; i >= 0; i--)
            {
                var r = _local[i];
                if (now - r.At > 0.3f) break;
                if (r.E != e) continue;
                if (r.Playing == 0) r.Playing = playing;
                if (r.Source == IntPtr.Zero && go != null) r.Source = go.Pointer;
                Deduped++;
                return;
            }
            foreach (var pp in _pain) if (pp.E == e && now - pp.At < 0.3f) { Deduped++; return; }
            if (go != null && IsOurs(go)) { OwnIgnored++; return; }
            // the mod itself is putting a friend's change into this world right now: whatever the game plays is not ours
            if (ItemSync.Applying) { OwnIgnored++; return; }
            Heard++;
            if (_blocked) { Suppressed++; return; }
            // a tool sound is this player's only while they work (else it is the world being changed for a friend)
            if (e.Cat == CatJob && !LocalBusyNow()) { NotBusy++; return; }
            if (e.Pain)
            {
                if (now - _hurtAt < PainQuietSeconds) { PainSuppressed++; return; }
                // the condition drop of sudden damage may be seen a frame after its pain sound: wait a moment
                _pain.Add(new Pending { E = e, Go = go, Playing = playing, At = now });
                return;
            }
            Record(e, go, playing, now);
        }

        private static void Record(Entry e, GameObject go, uint playing, float now)
        {
            // alone in this scene: a one-shot is heard by nobody; a loop is kept, a friend who arrives gets it then
            if (_alone && !e.Loopy) return;
            var r = new LocalRec { Token = NextToken(), E = e, Playing = playing, Source = go != null ? go.Pointer : IntPtr.Zero, At = now };
            _local.Add(r);
            if (_alone) return;
            if (!TakeBudget(now)) { RateDropped++; return; }
            r.Sent = true;
            Enqueue(OpPlay, r.Token, e.Name, (byte)(e.Loopy ? 1 : 0));
            LastSent = e.Name;
        }

        private static ushort NextToken() { _token++; if (_token == 0) _token = 1; return _token; }

        /// <summary>At most 8 sounds at once and 4 a second after that: a flood is never sent.</summary>
        private static bool TakeBudget(float now)
        {
            _budget = Mathf.Min(8f, _budget + (now - _budgetAt) * 4f);
            _budgetAt = now;
            if (_budget < 1f) return false;
            _budget -= 1f;
            return true;
        }

        private static void Enqueue(byte op, ushort token, string name, byte flags) => _outbox.Add(new Out { Op = op, Token = token, Name = name, Flags = flags });

        // =====================================================================================
        // every frame
        // =====================================================================================
        private static void Tick(string scene)
        {
            var net = _mod.Net;
            if (net.Mode == NetMode.Off)
            {
                if (_watchUntil > 0f) return; // "vo seen" without a session (test): the hooks only look, nothing else runs
                if (Live || _remote.Count > 0 || _local.Count > 0) Reset();
                return;
            }
            if (ShareSetting) EnsureHooks();
            EnsureTables();
            float now = Time.realtimeSinceStartup;

            if (scene != _scene)
            {
                // a new scene (or a loading screen): nothing of the old one plays on, here or at the friends'
                if (_local.Count > 0 && net.IsConnected) Enqueue(OpStopAll, 0, null, 0);
                _local.Clear(); _pain.Clear();
                StopAllRemote();
                _heads.Clear();
                _scene = scene; _idleSince = -1f; _lastHp = -1f;
            }
            if (now >= _nextState)
            {
                _nextState = now + 0.25f;
                bool live = false;
                try { live = scene != null && net.IsConnected && _mod.Items.SharedWorld && !WorldSync.Loading(); } catch { }
                Live = live;
                bool blocked = false, struggling = false;
                if (live)
                {
                    try { blocked = DownedSync.Instance != null && DownedSync.Instance.LocalDowned; } catch { }
                    try { var ps = GameManager.GetPlayerStruggleComponent(); struggling = ps != null && ps.InStruggle(); } catch { }
                    try { _alone = _mod.Players.CountInScene(scene) == 0; } catch { _alone = true; }
                }
                // the end of a struggle is WP2's moment too (cries, the wounds): pain right after it is theirs
                if (_wasStruggling && !struggling) _hurtAt = now;
                _wasStruggling = struggling;
                _blocked = blocked || struggling;
            }
            if (Live)
            {
                // sudden damage: a condition drop no affliction can make in one frame (one field read)
                try
                {
                    float hp = GameManager.GetConditionComponent().m_CurrentHP;
                    if (_lastHp >= 0f && _lastHp - hp >= 0.75f) _hurtAt = now;
                    _lastHp = hp;
                }
                catch { }
                if (_pain.Count > 0) FlushPain(now);
            }
            if (_resendLoops)
            {
                // a friend has just arrived in this scene: the loops going on now are told again (same tokens: harmless
                // twice). Their arrival may be seen a moment before they count as "here": wait up to 3 s for that.
                if (_resendSince < 0f) _resendSince = now;
                if (Live && !_alone)
                {
                    _resendLoops = false; _resendSince = -1f;
                    foreach (var r in _local) if (r.E.Loopy) { r.Sent = true; Enqueue(OpPlay, r.Token, r.E.Name, 1); }
                }
                else if (now - _resendSince > 3f) { _resendLoops = false; _resendSince = -1f; }
            }
            if (now >= _nextChecks) { _nextChecks = now + 0.5f; LocalChecks(now); RemoteChecks(now); }
            if (now >= _nextAlive) { _nextAlive = now + AliveEvery; SendAlive(); }
            if (now >= _nextFollow) { _nextFollow = now + 0.1f; Follow(); }
            Flush();
        }

        private static void FlushPain(float now)
        {
            for (int i = _pain.Count - 1; i >= 0; i--)
            {
                var p = _pain[i];
                if (now - p.At < PainDelay) continue;
                _pain.RemoveAt(i);
                if (_hurtAt >= p.At - PainQuietSeconds) { PainSuppressed++; continue; }
                if (_blocked) { Suppressed++; continue; }
                GameObject go = null;
                try { if (p.Go != null) go = p.Go; } catch { }
                Record(p.E, go, p.Playing, now);
            }
        }

        private static float _busyAt = -10f; private static bool _busy;

        /// <summary>
        /// Is the local player busy with a job right now: WP1's activity, another module's word, a menu, or one of the
        /// game's job panels open (asked only when a tool sound plays or a loop is running; kept for 0.2 s).
        /// </summary>
        private static bool LocalBusyNow()
        {
            float now = Time.realtimeSinceStartup;
            if (now - _busyAt < 0.2f) return _busy;
            _busyAt = now;
            _busy = BusyNow();
            return _busy;
        }

        private static bool BusyNow()
        {
            try { if (ActivityApi.Local() != ActivityKind.None) return true; } catch { }
            try { if (CoopEvents.LocalBusy()) return true; } catch { }
            try { if (InterfaceManager.IsOverlayActiveImmediate()) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_GenericProgressBar>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_BreakDown>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_BodyHarvest>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_Crafting>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_Inventory_Examine>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_IceFishing>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_SnowShelterBuild>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_FireStart>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_FeedFire>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_SprayPaint>())) return true; } catch { }
            try { if (Open(InterfaceManager.GetPanel<Panel_Cooking>())) return true; } catch { }
            return false;
        }

        private static bool Open(Panel_Base p) => p != null && p.IsEnabled();

        private static void LocalChecks(float now)
        {
            bool anyLoop = false;
            for (int i = _local.Count - 1; i >= 0; i--)
            {
                var r = _local[i];
                if (!r.E.Loopy)
                {
                    if (now - r.At > OneShotLife) _local.RemoveAt(i); // played out by itself, here and there
                    continue;
                }
                if (now - r.At > LoopCap) { _local.RemoveAt(i); if (r.Sent) Enqueue(OpStop, r.Token, null, 0); continue; }
                anyLoop = true;
            }
            if (!anyLoop) { _idleSince = -1f; return; }
            // a stop the hooks did not see: the job is over when the player has not been busy for a while
            // (short while the game's stops have never been seen this session, long once they are known to arrive)
            if (LocalBusyNow()) { _idleSince = -1f; return; }
            if (_idleSince < 0f) { _idleSince = now; return; }
            if (now - _idleSince < (_stopHookWorks ? 20f : 3f)) return;
            for (int i = _local.Count - 1; i >= 0; i--)
            {
                var r = _local[i];
                if (!r.E.Loopy || now - r.At < 1f) continue;
                _local.RemoveAt(i);
                IdleStops++;
                if (r.Sent) Enqueue(OpStop, r.Token, null, 0);
            }
        }

        private static readonly List<ushort> _aliveList = new();
        private static void SendAlive()
        {
            if (!Live || _alone || _local.Count == 0) return;
            _aliveList.Clear();
            foreach (var r in _local) if (r.E.Loopy && r.Sent && _aliveList.Count < 32) _aliveList.Add(r.Token);
            if (_aliveList.Count == 0) return;
            try
            {
                var net = _mod.Net;
                var w = net.Begin(Msg.BodySound);
                w.Put(net.LocalId); w.Put(OpAlive); w.Put((byte)_aliveList.Count);
                foreach (var t in _aliveList) w.Put(t);
                net.Send(w, DeliveryMethod.Sequenced); // said again in 2 s: a lost one is harmless
            }
            catch (Exception e) { Oops("saying which loops still play", e); }
        }

        private static void Flush()
        {
            if (_outbox.Count == 0) return;
            var net = _mod.Net;
            if (!net.IsConnected) { _outbox.Clear(); return; }
            try
            {
                foreach (var o in _outbox)
                {
                    var w = net.Begin(Msg.BodySound);
                    Encode(w, net.LocalId, o.Op, o.Token, o.Name, o.Flags, null);
                    net.Send(w, DeliveryMethod.ReliableOrdered);
                    if (o.Op == OpPlay) Sent++; else if (o.Op == OpStop || o.Op == OpStopAll) StopsSent++;
                }
            }
            catch (Exception e) { Oops("sending", e); }
            _outbox.Clear();
        }

        // id, op, then: play = token, event name, flags (1 = it may loop) | stop = token | alive = n, n x token | stop all = nothing
        private static void Encode(NetDataWriter w, byte id, byte op, ushort token, string name, byte flags, ushort[] list)
        {
            w.Put(id); w.Put(op);
            switch (op)
            {
                case OpPlay: w.Put(token); w.Put(name ?? ""); w.Put(flags); break;
                case OpStop: w.Put(token); break;
                case OpAlive:
                    int n = list == null ? 0 : Math.Min(list.Length, 32);
                    w.Put((byte)n);
                    for (int i = 0; i < n; i++) w.Put(list[i]);
                    break;
            }
        }

        // =====================================================================================
        // a friend's sounds, played here at their figure
        // =====================================================================================
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.BodySound) return;
            try
            {
                if (r.AvailableBytes < 2) { Bad++; return; }
                byte id = r.GetByte(), op = r.GetByte();
                ushort token = 0; string name = null; byte flags = 0; ushort[] list = null;
                switch (op)
                {
                    case OpPlay:
                        if (r.AvailableBytes < 4) { Bad++; return; }
                        token = r.GetUShort(); name = r.GetString(80); flags = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
                        break;
                    case OpStop:
                        if (r.AvailableBytes < 2) { Bad++; return; }
                        token = r.GetUShort();
                        break;
                    case OpAlive:
                    {
                        int n = r.AvailableBytes > 0 ? r.GetByte() : 0;
                        n = Math.Min(n, Math.Min(32, r.AvailableBytes / 2));
                        list = new ushort[n];
                        for (int i = 0; i < n; i++) list[i] = r.GetUShort();
                        break;
                    }
                    case OpStopAll: break;
                    default: Bad++; return;
                }
                var net = _mod.Net;
                if (net.Mode == NetMode.Host)
                {
                    id = from; // a client speaks for itself only
                    var w = net.Begin(Msg.BodySound);
                    Encode(w, id, op, token, name, flags, list);
                    net.Send(w, op == OpAlive ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered, id);
                    Relayed++;
                }
                if (id == net.LocalId || Network.RelayOnly) return;
                float now = Time.realtimeSinceStartup;
                switch (op)
                {
                    case OpPlay: RemotePlay(id, token, name, flags, now); break;
                    case OpStop: RemoteStop(id, token); break;
                    case OpAlive: foreach (var rr in _remote) if (rr.From == id && Array.IndexOf(list, rr.Token) >= 0) rr.LastAlive = now; break;
                    case OpStopAll: RemoteStopAll(id); break;
                }
            }
            catch (Exception e) { Bad++; Oops("reading a friend's sound", e); }
        }

        private static void RemotePlay(byte id, ushort token, string name, byte flags, float now)
        {
            Received++;
            if (string.IsNullOrEmpty(name)) { Refused++; return; }
            EnsureTables();
            // only what is on this game's own list is ever played, whatever a friend sends
            if (!_byName.TryGetValue(name.ToUpperInvariant(), out var e)) { Refused++; if (_said.Add("refused " + name)) CoopMod.Log($"Body sounds: a friend's {name} is not on this game's list: not played (said once)"); return; }
            int mine = 0;
            foreach (var x in _remote)
            {
                if (x.From != id) continue;
                if (x.Token == token) return; // told again (a newcomer arrived): already here
                mine++;
            }
            if (mine >= 16) { Refused++; return; }
            _lastHeard[id] = (e.Name, now);
            var rr = new RemoteRec { From = id, Token = token, E = e, Started = now, LastAlive = now, Loopy = e.Loopy || (flags & 1) != 0 };
            if (PlayOn) TryStart(rr);
            if (rr.Playing != 0 || rr.Loopy) _remote.Add(rr);
            else Missed++;
        }

        private static string KeyOf(byte id, bool job)
        {
            int i = id * 2 + (job ? 1 : 0);
            return _keys[i] ??= job ? $"vo:{id}:job" : $"vo:{id}";
        }

        private static float RangeOf(byte cat) => cat == CatVoice ? VoiceRange : cat == CatEat ? EatRange : JobRange;

        internal static bool Muted(byte cat)
        {
            try
            {
                if (cat == CatVoice) return _voiceOn != null && !_voiceOn.Value;
                if (cat == CatEat) return _eatOn != null && !_eatOn.Value;
                if (cat == CatJob) return _jobOn != null && !_jobOn.Value;
            }
            catch { }
            return false;
        }

        private static Vector3 Listener()
        {
            try { var t = GameManager.GetPlayerTransform(); if (t != null) return t.position; } catch { }
            return new Vector3(float.MaxValue / 4f, 0f, 0f);
        }

        /// <summary>Near the friend's mouth: the figure's head joint, else a person's height above their feet.</summary>
        private static Vector3 MouthOf(byte id, Transform root)
        {
            try
            {
                // looked up once per drawn body (the capsule has no head joint: then the fallback, without searching again)
                IntPtr rp = root.Pointer;
                if (!_heads.TryGetValue(id, out var c) || c.Root != rp) { c = (rp, root.Find("Hips/Spine/Head")); _heads[id] = c; }
                if (c.Head != null) return c.Head.position + root.forward * 0.12f;
            }
            catch { }
            return root.position + Vector3.up * 1.55f + root.forward * 0.12f;
        }

        /// <summary>At the friend's working hands: the figure's right hand, else in front of their chest.</summary>
        private static Vector3 HandsOf(byte id, Transform root)
        {
            try { var hand = _mod.Players.HandOf(id, out _, out _, out _); if (hand != null) return hand.position; } catch { }
            return root.position + Vector3.up * 1.0f + root.forward * 0.35f;
        }

        private static bool TryStart(RemoteRec rr)
        {
            if (Muted(rr.E.Cat)) { MutedCount++; return false; }
            var root = _mod.Players.RootOf(rr.From);
            if (root == null) return false; // not drawn here (another scene, or not heard from)
            float range = RangeOf(rr.E.Cat);
            if ((root.position - Listener()).sqrMagnitude > range * range) { Far++; return false; }
            bool job = rr.E.Cat == CatJob;
            rr.Key = KeyOf(rr.From, job);
            var go = GameSound.Emitter(rr.Key, job ? HandsOf(rr.From, root) : MouthOf(rr.From, root));
            if (go == null) { PlayFailed++; return false; }
            if (!job) Persona.Set(go, Vitals.Of(rr.From).Voice);
            _replaying = true;
            try { rr.Playing = GameSound.Play(rr.E.Name, go); }
            finally { _replaying = false; }
            if (rr.Playing == 0) { PlayFailed++; return false; }
            Played++; LastPlayed = $"{rr.E.Name} of player {rr.From}";
            return true;
        }

        private static void StopRemote(RemoteRec rr)
        {
            if (rr.Playing == 0) return;
            _replaying = true;
            try { GameSound.Stop(rr.Playing, 300); }
            finally { _replaying = false; }
            rr.Playing = 0;
        }

        private static void RemoteStop(byte id, ushort token)
        {
            for (int i = _remote.Count - 1; i >= 0; i--)
            {
                var rr = _remote[i];
                if (rr.From != id || rr.Token != token) continue;
                StopRemote(rr);
                _remote.RemoveAt(i);
            }
        }

        private static void RemoteStopAll(byte id)
        {
            for (int i = _remote.Count - 1; i >= 0; i--)
            {
                var rr = _remote[i];
                if (rr.From != id) continue;
                StopRemote(rr);
                _remote.RemoveAt(i);
            }
        }

        private static void StopAllRemote()
        {
            foreach (var rr in _remote) { try { StopRemote(rr); } catch { } }
            _remote.Clear();
        }

        private static void RemoteChecks(float now)
        {
            if (_remote.Count == 0) return;
            var me = Listener();
            for (int i = _remote.Count - 1; i >= 0; i--)
            {
                var rr = _remote[i];
                try
                {
                    var root = _mod.Players.RootOf(rr.From);
                    if (!rr.Loopy)
                    {
                        // a one-shot plays out by itself; gone with its friend, or after a while in case it loops after all
                        if (root == null || now - rr.Started > OneShotLife) { StopRemote(rr); _remote.RemoveAt(i); }
                        continue;
                    }
                    if (now - rr.LastAlive > AliveTimeout || now - rr.Started > LoopCap) { StopRemote(rr); _remote.RemoveAt(i); continue; }
                    float range = RangeOf(rr.E.Cat);
                    float d2 = root != null ? (root.position - me).sqrMagnitude : float.MaxValue;
                    if (rr.Playing != 0)
                    {
                        if (root == null || !PlayOn || Muted(rr.E.Cat) || d2 > (range + 10f) * (range + 10f)) StopRemote(rr);
                    }
                    else if (root != null && PlayOn && !Muted(rr.E.Cat) && d2 <= range * range) TryStart(rr);
                }
                catch (Exception e) { Oops("keeping a friend's sound", e); StopRemote(rr); _remote.RemoveAt(i); }
            }
        }

        /// <summary>The sounds move with the friend (a few times a second is enough for a voice or a tool).</summary>
        private static void Follow()
        {
            if (_remote.Count == 0) return;
            for (int i = 0; i < _remote.Count; i++)
            {
                var rr = _remote[i];
                if (rr.Playing == 0 || rr.Key == null) continue;
                // one move per emitter: skip if an earlier record already moved the same one
                bool done = false;
                for (int j = 0; j < i; j++) if (_remote[j].Playing != 0 && ReferenceEquals(_remote[j].Key, rr.Key)) { done = true; break; }
                if (done) continue;
                try
                {
                    var root = _mod.Players.RootOf(rr.From);
                    if (root == null) continue;
                    GameSound.Emitter(rr.Key, rr.E.Cat == CatJob ? HandsOf(rr.From, root) : MouthOf(rr.From, root));
                }
                catch { }
            }
        }

        // =====================================================================================
        // the survivor's voice: male or female, as the friend plays
        // =====================================================================================
        private static class Persona
        {
            private static MethodInfo _setSwitch; private static bool _looked, _broken;
            private static readonly object[] _args = new object[3];

            /// <summary>Sets the game's PLAYERGENDER switch on our emitter (voice 0 male, 1 female; anything else: the game's default).</summary>
            internal static void Set(GameObject go, byte voice)
            {
                if (voice > 1 || go == null || _broken) return;
                if (!_looked)
                {
                    _looked = true;
                    _setSwitch = FindSetSwitch();
                    if (_setSwitch == null) { _broken = true; CoopMod.Log("Body sounds: the sound engine's switch call was not found: a friend's voice is the game's default voice"); return; }
                }
                try
                {
                    try { GameAudioManager.EnsureEmitterIsRegistered(go); } catch { }
                    _args[0] = Il2CppAK.SWITCHES.PLAYERGENDER.GROUP;
                    _args[1] = voice == 1 ? Il2CppAK.SWITCHES.PLAYERGENDER.SWITCH.FEMALE : Il2CppAK.SWITCHES.PLAYERGENDER.SWITCH.MALE;
                    _args[2] = go;
                    _setSwitch.Invoke(null, _args);
                }
                catch (Exception e) { _broken = true; Oops("setting a friend's voice (male/female)", e); }
                finally { _args[2] = null; }
            }

            // AkSoundEngine lives in an assembly this mod is not built against: found by name at run time
            private static MethodInfo FindSetSwitch()
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType("Il2Cpp.AkSoundEngine", false) ?? asm.GetType("AkSoundEngine", false); } catch { }
                    if (t == null) continue;
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (m.Name != "SetSwitch") continue;
                        ParameterInfo[] ps;
                        try { ps = m.GetParameters(); } catch { continue; }
                        if (ps.Length == 3 && ps[0].ParameterType == typeof(uint) && ps[1].ParameterType == typeof(uint) && ps[2].ParameterType == typeof(GameObject)) return m;
                    }
                }
                return null;
            }
        }

        // =====================================================================================
        // test commands and state lines
        // =====================================================================================
        private static byte CatOf(string w) => w == "voice" || w == "ses" ? CatVoice : w == "eat" || w == "yemek" ? CatEat : w == "job" || w == "is" ? CatJob : CatNone;

        private static string Counts() =>
            $"hooks={HookText} live={Live} alone={_alone} blocked={_blocked} heard={Heard} sent={Sent} stops_seen={StopsSeen} stops_sent={StopsSent} idle_stops={IdleStops} "
            + $"pain_quiet={PainSuppressed} suppressed={Suppressed} own_ignored={OwnIgnored} not_busy={NotBusy} deduped={Deduped} rate_dropped={RateDropped} "
            + $"received={Received} relayed={Relayed} played={Played} play_failed={PlayFailed} far={Far} muted={MutedCount} refused={Refused} missed={Missed} "
            + $"my_loops={LoopCount()} friends_loops={_remote.Count} last_sent={LastSent} last_played={LastPlayed} errors={Errors} bad={Bad} last_error={LastError}";

        private static int LoopCount() { int n = 0; foreach (var r in _local) if (r.E.Loopy) n++; return n; }

        private static string MuteText() => $"voice={(Muted(CatVoice) ? "muted" : "on")} eat={(Muted(CatEat) ? "muted" : "on")} job={(Muted(CatJob) ? "muted" : "on")} ranges={VoiceRange:0}/{EatRange:0}/{JobRange:0} m";

        private static void RegisterCommands()
        {
            TestHarness.AddState("body_sounds", Counts);
            TestHarness.AddState("body_sounds_settings", MuteText);
            // vo | vo <EVENT> | vo here <EVENT> [dist] | vo stop | vo mute|unmute voice|eat|job | vo range voice|eat|job <m>
            // vo seen [seconds] | vo hooks | vo wait <id> <EVENT>|any [timeout] | vo allow <EVENT> voice|eat|job | vo deny <EVENT> | vo send on|off | vo list [prefix]
            TestHarness.Register("vo", a =>
            {
                string k = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                EnsureTables();
                switch (k)
                {
                    case "": return TestHarness.Ok(Counts() + " | " + MuteText());
                    case "hooks": EnsureHooks(); return TestHarness.Ok("hooks in place " + HookText + ": " + HooksDetail());
                    case "unhook":
                    {
                        // test only: take hooks off again (those whose name contains the word), if one is suspected to upset the game's sound
                        if (a.Length < 2) return TestHarness.Fail("usage: vo unhook <part of a hook's name, e.g. StopPlayingID>");
                        int n = 0;
                        for (int i = _placed.Count - 1; i >= 0; i--)
                        {
                            var (what, target, patch) = _placed[i];
                            if (what.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) < 0) continue;
                            try
                            {
                                _mod.HarmonyInstance.Unpatch(target, AccessTools.Method(typeof(BodySoundPatches), patch));
                                _placed.RemoveAt(i); n++;
                                CoopMod.Log($"Body sounds: hook {what} taken off (test)");
                            }
                            catch (Exception e) { return TestHarness.Fail($"could not take {what} off: {e.Message}"); }
                        }
                        return n > 0 ? TestHarness.Ok($"{n} hook(s) taken off; {_placed.Count} left") : TestHarness.Fail("no placed hook matches " + a[1]);
                    }
                    case "send":
                        if (a.Length > 1) SendOn = a[1].ToLowerInvariant() != "off";
                        return TestHarness.Ok($"sending this player's sounds: {(SendOn ? "on" : "off")}");
                    case "play":
                        if (a.Length > 1) PlayOn = a[1].ToLowerInvariant() != "off";
                        return TestHarness.Ok($"playing friends' sounds: {(PlayOn ? "on" : "off")}");
                    case "stop":
                    {
                        int mine = 0;
                        for (int i = _local.Count - 1; i >= 0; i--) { if (_local[i].Sent) mine++; }
                        if (_local.Count > 0) Enqueue(OpStopAll, 0, null, 0);
                        _local.Clear();
                        int theirs = _remote.Count;
                        StopAllRemote();
                        return TestHarness.Ok($"stopped {mine} of mine at the friends' and {theirs} of theirs here");
                    }
                    case "mute": case "unmute":
                    {
                        byte c = a.Length > 1 ? CatOf(a[1].ToLowerInvariant()) : CatNone;
                        var entry = c == CatVoice ? _voiceOn : c == CatEat ? _eatOn : c == CatJob ? _jobOn : null;
                        if (entry == null) return TestHarness.Fail("usage: vo mute|unmute voice|eat|job");
                        entry.Value = k == "unmute"; // the player's setting; saved with the game's other settings
                        return TestHarness.Ok(MuteText());
                    }
                    case "range":
                    {
                        byte c = a.Length > 2 ? CatOf(a[1].ToLowerInvariant()) : CatNone;
                        if (c == CatNone || !float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var m)) return TestHarness.Fail("usage: vo range voice|eat|job <metres>");
                        m = Mathf.Clamp(m, 2f, 150f);
                        if (c == CatVoice) VoiceRange = m; else if (c == CatEat) EatRange = m; else JobRange = m;
                        return TestHarness.Ok(MuteText());
                    }
                    case "allow":
                    {
                        byte c = a.Length > 2 ? CatOf(a[2].ToLowerInvariant()) : CatNone;
                        if (a.Length < 3 || c == CatNone) return TestHarness.Fail("usage: vo allow <EVENT> voice|eat|job (this game only: do it on every game)");
                        string n = a[1].ToUpperInvariant();
                        _deny.Remove(n); _allow[n] = c; _tablesBuilt = false; EnsureTables();
                        return _byName.ContainsKey(n) ? TestHarness.Ok($"{n} is relayed as {CatName(c)} on this game") : TestHarness.Fail($"{n} is not one of the game's sounds");
                    }
                    case "deny":
                    {
                        if (a.Length < 2) return TestHarness.Fail("usage: vo deny <EVENT>");
                        string n = a[1].ToUpperInvariant();
                        _allow.Remove(n); _deny.Add(n); _tablesBuilt = false; EnsureTables();
                        return TestHarness.Ok($"{n} is not relayed any more on this game");
                    }
                    case "list":
                    {
                        string pre = a.Length > 1 ? a[1].ToUpperInvariant() : "";
                        var sb = new StringBuilder(); int n = 0;
                        foreach (var e in _byName.Values)
                        {
                            if (pre.Length > 0 && !e.Name.StartsWith(pre, StringComparison.Ordinal)) continue;
                            if (n++ < 60) sb.Append(e.Name).Append('(').Append(CatName(e.Cat)).Append(e.Loopy ? ",loop" : "").Append(e.Pain ? ",pain" : "").Append(") ");
                        }
                        return TestHarness.Ok($"{n} relayed sound(s){(pre.Length > 0 ? " starting with " + pre : "")}: {sb}{(n > 60 ? "..." : "")}");
                    }
                    case "here":
                    {
                        // play a sound N m ahead of the local player, on this game only (is it heard from there? 3D or not?)
                        if (a.Length < 2) return TestHarness.Fail("usage: vo here <EVENT> [dist=3]");
                        float d = a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) ? Mathf.Clamp(dv, 0f, 80f) : 3f;
                        var t = GameManager.GetPlayerTransform();
                        if (t == null) return TestHarness.Fail("no player");
                        var at = t.position + t.forward * d + Vector3.up * 1.5f;
                        uint id;
                        _replaying = true;
                        try { id = GameSound.PlayAt("vo:test", a[1], at); } finally { _replaying = false; }
                        return id != 0 ? TestHarness.Ok($"{a[1]} plays {d:0.#} m ahead (playing id {id})") : TestHarness.Fail($"{a[1]} did not play");
                    }
                    case "seen":
                    {
                        // which sounds the game plays (through the hooked calls) during the next seconds: to grow or check the list
                        EnsureHooks();
                        float s = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sv) ? Mathf.Clamp(sv, 1f, 120f) : 20f;
                        _watched.Clear();
                        bool wasLive = Live;
                        _watchUntil = Time.realtimeSinceStartup + s;
                        if (!Live) Live = true; // also in single player (test only): the hooks look, nothing is sent
                        return TestHarness.Later(s, () =>
                        {
                            _watchUntil = -1f;
                            if (!wasLive && _mod.Net.Mode == NetMode.Off) { Live = false; _local.Clear(); _pain.Clear(); }
                            return TestHarness.Ok(SeenText());
                        });
                    }
                    case "wait":
                    {
                        if (a.Length < 3 || !byte.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var wid)) return TestHarness.Fail("usage: vo wait <id> <EVENT>|any [timeout=20]");
                        string want = a[2].ToUpperInvariant();
                        float timeout = a.Length > 3 && float.TryParse(a[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var tv) ? Mathf.Clamp(tv, 1f, 300f) : 20f;
                        float t0 = Time.realtimeSinceStartup;
                        return TestHarness.Until(timeout, () => _lastHeard.TryGetValue(wid, out var h) && h.At >= t0 && (want == "ANY" || h.Name == want),
                            ok => ok ? TestHarness.Ok($"heard {_lastHeard[wid].Name} from player {wid}; played={Played} far={Far} muted={MutedCount}")
                                     : TestHarness.Fail($"nothing{(want == "ANY" ? "" : " like " + want)} from player {wid} within {timeout:0} s; received={Received} refused={Refused}"));
                    }
                }
                // vo <EVENT>: this player "makes" that sound: it goes to the friends as if the game had played it here
                string ev = a[0].ToUpperInvariant();
                if (!_byName.TryGetValue(ev, out var entry2)) return TestHarness.Fail($"{ev} is not on the list (vo list, vo allow <EVENT> voice|eat|job)");
                if (!_mod.Net.IsConnected) return TestHarness.Fail("not connected");
                var rec = new LocalRec { Token = NextToken(), E = entry2, At = Time.realtimeSinceStartup, Sent = true };
                if (entry2.Loopy) _local.Add(rec); // stopped by "vo stop", when idle, or with the scene
                Enqueue(OpPlay, rec.Token, entry2.Name, (byte)(entry2.Loopy ? 1 : 0));
                LastSent = entry2.Name;
                return TestHarness.Ok($"{entry2.Name} ({CatName(entry2.Cat)}{(entry2.Loopy ? ", loop" : "")}) sent to the friends");
            });
        }

        private static string HooksDetail()
        {
            var sb = new StringBuilder();
            foreach (var (w, ok) in _hooks)
            {
                bool still = false;
                foreach (var p in _placed) if (p.What == w) { still = true; break; }
                sb.Append(w).Append('=').Append(!ok ? "MISSING" : still ? "ok" : "taken-off").Append(' ');
            }
            return sb.ToString();
        }

        private static Dictionary<uint, string> _allNames;
        private static string NameOfId(uint id)
        {
            if (_allNames == null)
            {
                _allNames = new Dictionary<uint, string>();
                try
                {
                    foreach (var p in typeof(Il2CppAK.EVENTS).GetProperties(BindingFlags.Public | BindingFlags.Static))
                    {
                        string n = p.Name.ToUpperInvariant();
                        _allNames[Fnv(n)] = n;
                        try { if (p.GetValue(null) is uint real && real != 0) _allNames[real] = n; } catch { }
                    }
                }
                catch { }
            }
            return _allNames.TryGetValue(id, out var s) ? s : "#" + id.ToString(CultureInfo.InvariantCulture);
        }

        private static string SeenText()
        {
            if (_watched.Count == 0) return "no sound passed the hooked calls (hooks " + HookText + ")";
            var list = new List<(string Name, int N)>();
            foreach (var kv in _watched) list.Add((NameOfId(kv.Key), kv.Value));
            list.Sort((x, y) => y.N.CompareTo(x.N));
            var sb = new StringBuilder();
            sb.Append(list.Count).Append(" different sound(s), * = relayed: ");
            int shown = 0;
            foreach (var (n, c) in list)
            {
                if (shown++ >= 50) { sb.Append("..."); break; }
                sb.Append(n).Append(_byName.ContainsKey(n) ? "*" : "").Append(" x").Append(c).Append(", ");
            }
            return sb.ToString();
        }
    }

    /// <summary>The hooks of BodySounds (placed by hand in BodySounds.EnsureHooks, each on its own). Every body starts with the cheap "live" check.</summary>
    internal static class BodySoundPatches
    {
        // GameAudioManager.PlaySound / Play3DSound / PlaySoundWithPositionTracking (name, object, ...)
        internal static void ByName(string __0, GameObject __1, uint __result) { if (BodySounds.Live) BodySounds.HeardName(__0, __1, __result, BodySounds.ViaAudio); }
        // the same with the event's number
        internal static void ById(uint __0, GameObject __1, uint __result) { if (BodySounds.Live) BodySounds.HeardId(__0, __1, __result, BodySounds.ViaAudio); }
        // the same with a Wwise event object (its type is in an assembly this mod is not built against)
        internal static void ByEvent(Il2CppObjectBase __0, GameObject __1, uint __result) { if (BodySounds.Live) BodySounds.HeardEvent(__0, __1, __result, BodySounds.ViaAudio); }
        // GameAudioManager.PlayVoiceWithPositionTracking(name, object, callback): a voice line really starting
        internal static void VoicePost(string __0, GameObject __1, uint __result) { if (BodySounds.Live) BodySounds.HeardName(__0, __1, __result, BodySounds.ViaVoicePost); }
        // PlayerVoice.Play(name / number / event, ...): the survivor's voice (may only queue the line)
        internal static void VoiceByName(string __0, uint __result) { if (BodySounds.Live) BodySounds.HeardName(__0, null, __result, BodySounds.ViaPlayerVoice); }
        internal static void VoiceById(uint __0, uint __result) { if (BodySounds.Live) BodySounds.HeardId(__0, null, __result, BodySounds.ViaPlayerVoice); }
        internal static void VoiceByEvent(Il2CppObjectBase __0, uint __result) { if (BodySounds.Live) BodySounds.HeardEvent(__0, null, __result, BodySounds.ViaPlayerVoice); }
        // the game stopping a sound: prefixes, so the playing id is read before it is cleared
        internal static void StopId(ref uint __0) { if (BodySounds.Live) BodySounds.HeardStop(__0); }
        internal static void VoiceStop(uint __0) { if (BodySounds.Live) BodySounds.HeardStop(__0); }
        internal static void StopAllOn(GameObject __0) { if (BodySounds.Live) BodySounds.HeardStopAll(__0); }
    }
}
