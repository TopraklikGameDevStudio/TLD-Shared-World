using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// What a friend's fight sounds and looks like (0.15). Every game tells the others, as small one-off messages,
    ///  - that its player fired (rifle, revolver, flare gun, the 2.60 shotgun), loosed an arrow or threw something: the
    ///    others hear the weapon's own sound from where the friend stands (far shots fainter, up to a cut-off), see a
    ///    muzzle flash and the figure's recoil or throw, and their animals are told (CoopEvents.RemoteShot, once per shot);
    ///  - where a fired flare round flies and lies burning: the others see a red light on the same path;
    ///  - that its player is in a struggle with an animal: the others hear the animal and the cries at the friend's figure
    ///    for as long as it lasts. WP1's activity (ActivityApi.Of(id) == Struggle) is the signal every module shares:
    ///    whichever of it and our own message comes first starts the sounds, and when the activity says it is over, it is
    ///    over. Our message adds what the activity cannot: which animal, the animal's own struggle sound, how it ended;
    ///  - that its player was hurt by something sudden (a bite, a fall, a bullet): the others hear the cry and see a flinch.
    /// Nothing here changes the world or is saved: it is sound, light and a twitch of the figure, so a lost or late
    /// message costs nothing and a repeated one plays at most once more. The sender never plays its own effect (the game
    /// already did), a receiver plays it only in the scene it happened in, and everything that lasts (struggle sounds,
    /// flare lights) ends by itself when the friend leaves, the scene changes or the messages stop coming.
    /// Sounds are the game's own Wwise events by name. Where it is not certain which event fits, an ordered list is
    /// tried and the first that plays is kept (logged once). The game posts most of these events only on the player
    /// himself, so whether a friend's copy is heard from the friend's place can only be judged in the game: the setting
    /// EfektSesleri replaces any list without a new build, ArkadasEfektleri switches all of it off on one game.
    /// </summary>
    internal static class EffectSync
    {
        // ---- the protocol's small numbers (never change one, only add) ----
        internal const byte FlagManufactured = 1, FlagFlare = 2, FlagDetonate = 4; // 4: a thrown noise maker went off (origin = where)
        internal const byte StruggleBegin = 1, StruggleGoing = 2, StruggleOver = 3;
        internal const byte EndUnknown = 0, EndFled = 1, EndKilled = 2, EndDown = 3, EndFree = 4;
        internal const byte HurtAnimal = 1, HurtFall = 2, HurtShot = 3, HurtBurn = 4, HurtElectric = 5, HurtOther = 6;
        internal const byte FlareFlying = 0, FlareLanded = 1, FlareOut = 2;

        /// <summary>A player id nobody has (clients are 1..249): the pretend friend of the test commands when no preview figure stands.</summary>
        internal const byte TestId = 250;

        // ---- limits ----
        private const float SendGap = 0.1f;            // the same weapon is not reported more often than this
        private const float StruggleShotGap = 0.6f;    // ... the revolver under a wolf: two of the game's calls may report one shot
        private const int SendBurst = 12;              // ... and no more than this many shots and throws in two seconds
        private const float HearGap = 0.05f;           // one friend's shots of one weapon are not played more often than this
        private const float HurtGap = 0.6f;            // cries are sent at most this often
        private const float HurtHear = 45f;            // a friend's cry is played only this near
        private const float StruggleKeep = 1.5f;       // "still going" is sent this often
        private const float StruggleSilence = 5f;      // a struggle nobody confirmed for this long is over here
        private const float StruggleActEnd = 0.5f;     // WP1's activity said "no struggle" this long: over
        private const float StruggleWaitAnimal = 0.4f; // a struggle seen first in the activity waits this long for the message naming the animal
        private const float StruggleLongest = 90f;     // no struggle lasts this long: never leave its sounds playing
        private const float StruggleHear = 60f;        // struggle sounds are played only for a friend this near
        private const float FlashUpTo = 250f;          // a muzzle flash farther away than this is not worth a light
        private const float FlareLongest = 300f;       // a flare light never stays longer than this
        private const float FlareAlone = 90f;          // ... and this long when its shooter says nothing about it (any more)
        private const int FlareMost = 6;

        private static CoopMod _mod;
        private static Network _net;
        private static RemotePlayers _players;
        private static bool _installed;
        private static int _hooksOk, _hooksAll;
        private static string _hooksMissing = "";
        private static readonly HashSet<string> _said = new();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ---- counters for the state dump ----
        internal static int Sent, Received, Played, Failed, Throttled, NotHere, TooFar, Errors, ShotsRaised;
        internal static string LastSent = "-", LastGot = "-", LastSound = "-", LastError = "-";

        // =====================================================================================================
        // install
        // =====================================================================================================

        internal static void Install(CoopMod mod)
        {
            if (_installed || mod == null) return;
            _installed = true;
            _mod = mod; _net = mod.Net; _players = mod.Players;
            Settings();
            _net.OnMessage += OnMessage;
            _net.OnRemoteLeft += id => { try { ForgetFriend(id); } catch { } };
            _net.OnStopped += () => { try { StopEverything("co-op stopped"); ResetLocal(); _endedNo.Clear(); _waitActOff.Clear(); } catch { } };
            ApplyHooks(mod.HarmonyInstance);
            CoopMod.AddTick("Effects", Tick);
            try { TestHarness.Register("fx", Command); TestHarness.AddState("fx", StateLine); TestHarness.AddState("fx_sounds", SoundLine); }
            catch (Exception e) { CoopMod.Log("Effects: test commands: " + e.Message); }
        }

        /// <summary>Every hook's first check: outside co-op nothing at all happens (single player stays exactly as it is).</summary>
        internal static bool Off => _net == null || _net.Mode == NetMode.Off;

        private static void ApplyHooks(HarmonyLib.Harmony h)
        {
            if (h == null) { CoopMod.Log("Effects: no Harmony instance, the game is not hooked: no shot, throw or hurt is noticed"); return; }
            // One hook per game method: the gun and bow hooks serve the friendly fire AND the shot effect (FriendlyFire.cs had
            // attribute patches for them until 0.14.4; those are gone, so no shot is ever seen twice).
            Hook(h, "GunItem.Fired", () => AccessTools.Method(typeof(GunItem), nameof(GunItem.Fired), new[] { typeof(GameObject) }), null, nameof(EffectHooks.GunFired));
            Hook(h, "BowItem.ShootArrow", () => AccessTools.Method(typeof(BowItem), "ShootArrow", Type.EmptyTypes), null, nameof(EffectHooks.BowShot));
            Hook(h, "PlayerManager.ReleaseThrownObject", () => AccessTools.Method(typeof(PlayerManager), nameof(PlayerManager.ReleaseThrownObject), Type.EmptyTypes), nameof(EffectHooks.ThrowBefore), nameof(EffectHooks.ThrowAfter));
            // the revolver fired from under a wolf may not go through the normal firing
            Hook(h, "PlayerStruggle.OnRevolverFired", () => AccessTools.Method(typeof(PlayerStruggle), "OnRevolverFired", Type.EmptyTypes), null, nameof(EffectHooks.StruggleRevolver));
            // a thrown noise maker going off (the moment the game hurts and scares what is in range)
            // (two of the game's steps of it, in case one is folded into the other: one throw is told as one bang either way)
            Hook(h, "NoiseMakerItem.PerformDetonation", () => AccessTools.Method(typeof(NoiseMakerItem), "PerformDetonation"), null, nameof(EffectHooks.NoiseMakerWentOff));
            Hook(h, "NoiseMakerItem.PerformDamageToAllInRange", () => AccessTools.Method(typeof(NoiseMakerItem), nameof(NoiseMakerItem.PerformDamageToAllInRange), Type.EmptyTypes), null, nameof(EffectHooks.NoiseMakerWentOff));
            // sudden damage: the three ways the game takes condition away (one may call another: one frame's losses become one cry)
            Hook(h, "Condition.AddHealth(3)", () => AccessTools.Method(typeof(Condition), nameof(Condition.AddHealth), new[] { typeof(float), typeof(DamageSource), typeof(bool) }), null, nameof(EffectHooks.Health));
            Hook(h, "Condition.AddHealth(2)", () => AccessTools.Method(typeof(Condition), nameof(Condition.AddHealth), new[] { typeof(float), typeof(DamageSource) }), null, nameof(EffectHooks.Health));
            Hook(h, "Condition.AddHealthWithNoHudNotification", () => AccessTools.Method(typeof(Condition), nameof(Condition.AddHealthWithNoHudNotification), new[] { typeof(float), typeof(DamageSource) }), null, nameof(EffectHooks.Health));
            CoopMod.Log($"Effects: {_hooksOk} of {_hooksAll} hooks in place" + (_hooksMissing.Length > 0 ? " (missing:" + _hooksMissing + ")" : ""));
        }

        private static void Hook(HarmonyLib.Harmony h, string name, Func<MethodBase> find, string prefix, string postfix)
        {
            _hooksAll++;
            try
            {
                var m = find();
                if (m == null) { _hooksMissing += " " + name; CoopMod.Log($"Effects: the game has no {name} here: that effect is not noticed"); return; }
                HookGuard.Patch(h, m,
                    prefix != null ? new HarmonyMethod(AccessTools.Method(typeof(EffectHooks), prefix)) : null,
                    postfix != null ? new HarmonyMethod(AccessTools.Method(typeof(EffectHooks), postfix)) : null);
                _hooksOk++;
            }
            catch (Exception e) { _hooksMissing += " " + name; CoopMod.Log($"Effects: {name} could not be hooked: {e.Message}"); }
        }

        // =====================================================================================================
        // settings: one switch, and the sound lists the owner can change without a new build
        // =====================================================================================================

        private static MelonPreferences_Entry<bool> _showSetting;
        private static MelonPreferences_Entry<string> _soundSetting;
        private static readonly Dictionary<string, string[]> _overrides = new();

        /// <summary>Are friends' effects played on this game (setting ArkadasEfektleri)? What this game sends goes out either way.</summary>
        internal static bool ShowOn { get { try { return _showSetting == null || _showSetting.Value; } catch { return true; } } }

        private static void Settings()
        {
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop") ?? MelonPreferences.CreateCategory("TLDCoop", "TLD Ortak Dunya");
                _showSetting = cat.CreateEntry("ArkadasEfektleri", true, "Friends' shots, struggles and cries are heard and seen here (weapon sounds, muzzle flash, flare light, the figure's recoil and flinch); off = none of it is played here (friendly fire and the animals' reactions still work) / Arkadaslarin atislari, hayvanla bogusmalari ve aci cigliklari burada duyulur ve gorulur (silah sesi, namlu alevi, isaret fisegi isigi, figurun sarsilmasi); kapatilirsa burada hicbiri calinmaz (dost atesi ve hayvanlarin tepkisi yine calisir)");
                _soundSetting = cat.CreateEntry("EfektSesleri", "", "Advanced, for testing: other game sounds for the effects, e.g. shot.rifle=PLAY_RIFLEFIRE|PLAY_RIFLEFIRESPOTLIGHT;hurt= (the first that plays is used, an empty list makes that effect silent). Empty = the mod's own choice; the list names are in the log ('Effects: sound for ...') and in 'fx evt' / Gelismis, test icin: efektler icin baska oyun sesleri, ornek shot.rifle=PLAY_RIFLEFIRE|PLAY_RIFLEFIRESPOTLIGHT;hurt= (ilk calabilen kullanilir, bos liste o efekti susturur). Bos = modun kendi secimi");
                ParseOverrides(_soundSetting.Value);
            }
            catch (Exception e) { CoopMod.Log("Effects: settings could not be made (the defaults are used): " + e.Message); }
        }

        /// <summary>"shot.rifle=A|B; hurt=" -> lists that replace the mod's own (an empty list silences that effect).</summary>
        private static void ParseOverrides(string text)
        {
            _overrides.Clear(); _works.Clear(); _worksName.Clear(); _retryAt.Clear(); _owned = null;
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var part in text.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = part.Substring(0, eq).Trim().ToLowerInvariant();
                var names = new List<string>();
                foreach (var n in part.Substring(eq + 1).Split('|', ',')) { var s = n.Trim(); if (s.Length > 0) names.Add(s.ToUpperInvariant()); }
                _overrides[key] = names.ToArray();
            }
            CoopMod.Log("Effects: sound lists from the setting EfektSesleri: " + OverridesText());
        }

        private static string OverridesText()
        {
            if (_overrides.Count == 0) return "none";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _overrides) { if (sb.Length > 0) sb.Append(';'); sb.Append(kv.Key).Append('=').Append(string.Join("|", kv.Value)); }
            return sb.ToString();
        }

        // =====================================================================================================
        // small helpers
        // =====================================================================================================

        private static void Once(string key, string text) { if (_said.Add(key)) CoopMod.Log("Effects: " + text + " (said once)"); }
        private static void Problem(string where, Exception e) { Errors++; LastError = where + ": " + e.Message; Once("err " + where, where + ": " + e.Message); }

        /// <summary>Is a shared world being played right now (the only time anything is sent)?</summary>
        private static bool Active()
        {
            try { return _net != null && _net.Mode != NetMode.Off && _net.IsConnected && _mod.Items != null && _mod.Items.SharedWorld; }
            catch { return false; }
        }

        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f) && MathF.Abs(f) < 1e7f;
        private static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);

        private static bool Listener(out Vector3 pos)
        {
            pos = default;
            try { var t = GameManager.GetPlayerTransform(); if (t == null) return false; pos = t.position; return true; }
            catch { return false; }
        }

        /// <summary>Where the local player looks from, and which way (a shot or a throw leaves along this line).</summary>
        private static bool Aim(out Vector3 origin, out Vector3 dir)
        {
            origin = default; dir = Vector3.forward;
            try
            {
                var cam = GameManager.GetMainCamera();
                if (cam != null) { origin = cam.transform.position; dir = cam.transform.forward; return true; }
            }
            catch { }
            try
            {
                var t = GameManager.GetPlayerTransform();
                if (t != null) { origin = t.position + Vector3.up * 1.5f; dir = t.forward; return true; }
            }
            catch { }
            return false;
        }

        // Emitter keys, namespaced "fx:" (another module's sounds live on emitters of their own) and made once per id.
        private const int KShot = 0, KAnim = 1, KVo = 2, KHit = 3;
        private static readonly string[] _keyKinds = { "fx:shot:", "fx:anim:", "fx:vo:", "fx:hit:" };
        private static readonly string[][] _keys = new string[4][];
        private static string Key(int kind, byte id)
        {
            var arr = _keys[kind] ??= new string[256];
            return arr[id] ??= _keyKinds[kind] + id.ToString(Inv);
        }

        internal static string WeaponName(byte w) => w switch
        {
            WeaponArg.Rifle => "rifle", WeaponArg.Revolver => "revolver", WeaponArg.Bow => "bow", WeaponArg.FlareGun => "flaregun",
            WeaponArg.Stone => "stone", WeaponArg.Spear => "spear", WeaponArg.NoiseMaker => "noisemaker", WeaponArg.Thrown => "thrown",
            WeaponArg.Shotgun => "shotgun", _ => "weapon" + w,
        };
        internal static byte WeaponFromWord(string s) => (s ?? "").ToLowerInvariant() switch
        {
            "rifle" => WeaponArg.Rifle, "revolver" or "pistol" => WeaponArg.Revolver, "bow" or "arrow" => WeaponArg.Bow,
            "flaregun" or "flare" => WeaponArg.FlareGun, "stone" or "rock" => WeaponArg.Stone, "spear" => WeaponArg.Spear,
            "noisemaker" or "noise" => WeaponArg.NoiseMaker, "thrown" or "torch" or "throw" => WeaponArg.Thrown, "shotgun" => WeaponArg.Shotgun,
            _ => WeaponArg.None,
        };
        internal static string AnimalName(byte a) => a switch { AnimalArg.Wolf => "wolf", AnimalArg.Bear => "bear", AnimalArg.Moose => "moose", AnimalArg.Cougar => "cougar", AnimalArg.Other => "animal", _ => "none" };
        internal static byte AnimalFromWord(string s) => (s ?? "").ToLowerInvariant() switch { "wolf" => AnimalArg.Wolf, "bear" => AnimalArg.Bear, "moose" => AnimalArg.Moose, "cougar" => AnimalArg.Cougar, _ => AnimalArg.Other };
        internal static string EndName(byte e) => e switch { EndFled => "animal fled", EndKilled => "animal died", EndDown => "player down", EndFree => "broke free", _ => "unknown" };
        internal static string CauseName(byte c) => c switch { HurtAnimal => "animal", HurtFall => "fall", HurtShot => "shot", HurtBurn => "burn", HurtElectric => "electric", _ => "other" };
        private static bool IsGun(byte w) => w == WeaponArg.Rifle || w == WeaponArg.Revolver || w == WeaponArg.FlareGun || w == WeaponArg.Shotgun;
        private static bool IsThrow(byte w) => w == WeaponArg.Stone || w == WeaponArg.Spear || w == WeaponArg.NoiseMaker || w == WeaponArg.Thrown;

        /// <summary>How far a friend's shot or throw is played at all (cut-off; guns are heard across a valley, a bow or a throw only nearby).</summary>
        internal static float HearRange(byte w) => w switch
        {
            WeaponArg.Rifle => 1200f, WeaponArg.Shotgun => 900f, WeaponArg.Revolver => 800f, WeaponArg.FlareGun => 500f, WeaponArg.Bow => 40f, _ => 25f,
        };

        /// <summary>
        /// Where a gunshot heard from dist metres away is put: near ones where they are, far ones on the same line but closer,
        /// so the game's own fade-out (made for the player's own gun) does not swallow them; the whistle does the same. Up to
        /// 30 m as it is, beyond that squeezed so the weapon's cut-off lands at 90 m: the direction stays right, farther is fainter.
        /// </summary>
        internal static float HeardDistance(float dist, byte weapon)
        {
            float cut = HearRange(weapon);
            if (!IsGun(weapon) || dist <= 30f || cut <= 30f) return dist;
            return 30f + (Mathf.Min(dist, cut) - 30f) * (60f / (cut - 30f));
        }

        /// <summary>Only a plain PLAY_ event name from a friend's game is played: never music, ambience, a muffle of the whole mix or anything odd.</summary>
        internal static bool SafeEvent(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 64 || !s.StartsWith("PLAY_", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (char ch in s)
                if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')) return false;
            string u = s.ToUpperInvariant();
            return u.IndexOf("MUSIC", StringComparison.Ordinal) < 0 && u.IndexOf("MUFFLE", StringComparison.Ordinal) < 0
                && u.IndexOf("AMBIENCE", StringComparison.Ordinal) < 0 && u.IndexOf("MENU", StringComparison.Ordinal) < 0;
        }

        // =====================================================================================================
        // sounds: the first of a short list that plays
        // =====================================================================================================

        private static readonly Dictionary<string, int> _works = new();        // list -> index into its names that played last
        private static readonly Dictionary<string, string> _worksName = new(); // list -> that event's name ("none": nothing played)
        private static readonly Dictionary<string, float> _retryAt = new();    // list -> when to try again after nothing played

        private static string[] Names(string list, string[] defaults) => _overrides.TryGetValue(list, out var o) ? o : defaults;

        /// <summary>
        /// Play the first event of the list's names that the game plays, on our object go if given, else on the emitter of
        /// key moved to pos. What worked is kept for that list; when it stops working (a sound bank changed with the scene)
        /// the list is tried again, and when nothing plays it is tried again after 30 s. 0 = nothing played.
        /// </summary>
        private static uint PlayList(string list, string[] defaults, string key, GameObject go, Vector3 pos)
        {
            try
            {
                var names = Names(list, defaults);
                if (names == null || names.Length == 0) return 0; // silenced by the setting
                if (_works.TryGetValue(list, out int k) && k >= 0 && k < names.Length)
                {
                    uint again = go != null ? GameSound.Play(names[k], go) : GameSound.PlayAt(key, names[k], pos);
                    if (again != 0) { Played++; LastSound = names[k]; return again; }
                    _works.Remove(list);
                }
                float now = Time.realtimeSinceStartup;
                if (_retryAt.TryGetValue(list, out float at) && now < at) { Failed++; return 0; }
                for (int i = 0; i < names.Length; i++)
                {
                    if (string.IsNullOrEmpty(names[i])) continue;
                    uint id = go != null ? GameSound.Play(names[i], go) : GameSound.PlayAt(key, names[i], pos);
                    if (id == 0) continue;
                    if (!_worksName.TryGetValue(list, out var was) || was != names[i])
                        CoopMod.Log($"Effects: sound for {list}: {names[i]}" + (i > 0 ? $" (choice {i + 1} of {names.Length})" : ""));
                    _works[list] = i; _worksName[list] = names[i]; _retryAt.Remove(list);
                    Played++; LastSound = names[i];
                    return id;
                }
                _works.Remove(list); _worksName[list] = "none"; _retryAt[list] = now + 30f;
                Failed++;
                Once("nosound " + list, $"no sound for {list}: none of {string.Join(", ", names)} played");
                return 0;
            }
            catch (Exception e) { Problem("sound " + list, e); return 0; }
        }

        private static uint PlayFirst(string list, string key, Vector3 pos, string[] defaults) => PlayList(list, defaults, key, null, pos);
        private static uint PlayOn(string list, GameObject go, string[] defaults) => go == null ? 0u : PlayList(list, defaults, null, go, default);

        /// <summary>Play one exact event a friend's game named (the animal's own sound), unless the owner chose a list for it.</summary>
        private static uint PlayNamed(string list, string name, string key, Vector3 pos)
        {
            if (string.IsNullOrEmpty(name) || _overrides.ContainsKey(list)) return 0;
            uint id = GameSound.PlayAt(key, name, pos);
            if (id != 0) { Played++; LastSound = name; if (_said.Add("named " + list + name)) CoopMod.Log($"Effects: sound for {list}: {name} (named by the friend's game)"); }
            return id;
        }

        private static void StopOn(string key, List<uint> ids)
        {
            if (ids != null)
            {
                for (int i = 0; i < ids.Count; i++) GameSound.Stop(ids[i], 300);
                ids.Clear();
            }
            // whatever else still sounds from that emitter (an event that started a loop of its own)
            try { var go = GameSound.Emitter(key, Vector3.zero); if (go != null) GameAudioManager.StopAllSoundsFromGameObject(go); }
            catch (Exception e) { Problem("stop sounds", e); }
        }

        // The game's own event names: every one checked in Il2CppAK.EVENTS of 2.55 AND 2.60, except PLAY_SHOTGUNFIRE (2.60 only,
        // as the shotgun itself; on a 2.55 game the rifle's is tried next). The first that plays is used.
        private static readonly string[] RifleFire = { "PLAY_RIFLEFIRE", "PLAY_RIFLEFIRESPOTLIGHT" };
        private static readonly string[] RevolverFire = { "PLAY_REVOLVERFIRE", "PLAY_RIFLEFIRE" };
        private static readonly string[] FlareGunFire = { "PLAY_FLAREGUNFIRE", "PLAY_REVOLVERFIRE" };
        private static readonly string[] ShotgunFire = { "PLAY_SHOTGUNFIRE", "PLAY_RIFLEFIRE" };
        private static readonly string[] BowRelease = { "PLAY_BOWRELEASE", "PLAY_BOWMANUFACTUREDRELEASE" };
        private static readonly string[] BowManufacturedRelease = { "PLAY_BOWMANUFACTUREDRELEASE", "PLAY_BOWRELEASE" };
        private static readonly string[] ThrowSounds = { "PLAY_THROW", "PLAY_EXERTIONTHROW" };
        private static readonly string[] BangSounds = { "PLAY_NOISEMAKERDETONATE" };
        private static readonly string[] CrySounds = { "PLAY_PLAYERDAMAGE", "PLAY_EXERTIONPAINMAC", "PLAY_EXERTIONDAMAGEHIGHMAC" };
        private static readonly string[] CryHardSounds = { "PLAY_EXERTIONDAMAGEHIGHMAC", "PLAY_PLAYERDAMAGE", "PLAY_EXERTIONPAINMAC" };
        private static readonly string[] FallSounds1 = { "PLAY_VOLANDINJURYLEVEL1", "PLAY_VOLANDLEVEL2", "PLAY_BODYFALLPLAYER" };
        private static readonly string[] FallSounds2 = { "PLAY_VOLANDINJURYLEVEL2", "PLAY_VOLANDINJURYLEVEL1", "PLAY_BODYFALLPLAYER" };
        private static readonly string[] FallSounds3 = { "PLAY_VOLANDINJURYLEVEL3", "PLAY_VOLANDINJURYLEVEL2", "PLAY_BODYFALLPLAYER" };
        private static readonly string[] BurnSounds = { "PLAY_VOBURNDAMAGE", "PLAY_PLAYERDAMAGE" };
        private static readonly string[] ElectricSounds = { "PLAY_VOELECTRICALDAMAGE", "PLAY_PLAYERDAMAGE" };
        private static readonly string[] BulletHitSounds = { "PLAY_BULLETIMPACTS", "PLAY_BODYHITHEAVY" };
        private static readonly string[] ArrowHitSounds = { "PLAY_ARROWWOODIMPACTSBLEND", "PLAY_BODYHITHEAVY" };
        private static readonly string[] MeHitSounds = { "PLAY_BODYHITHEAVY", "PLAY_BULLETIMPACTS" };
        private static readonly string[] TearSounds = { "PLAY_CLOTHESTEARING" };
        private static readonly string[] FlareFlySounds = { "PLAY_FLAREGUNPROJECTILE" };
        private static readonly string[] FlareLandSounds = { "PLAY_FLAREGUNIMPACT" };
        private static readonly string[] FlareBurnSounds = { "PLAY_FLARELOOP" };
        // The lasting sound of a struggle when the friend's game did not name the animal's own (BaseAi.m_StruggleAudio):
        // the animal's attack and grapple calls, which the game plays on the animal in the world.
        private static readonly string[] WolfStruggle = { "PLAY_WOLFGRAPPLE", "PLAY_WOLFATTACK", "PLAY_WOLFGROWLLOOP" };
        private static readonly string[] BearStruggle = { "PLAY_BEARSTRUGGLE", "PLAY_BEARATTACK" };
        private static readonly string[] MooseStruggle = { "PLAY_MOOSEATTACK", "PLAY_MOOSEANGRY" };
        private static readonly string[] CougarStruggle = { "PLAY_COUGAR_AI_STRUGGLE", "PLAY_COUGAR_TIMELINE_STRUGGLE", "PLAY_COUGAR_AI_ENTERATTACKMODE" };
        // Bites and blows repeated while it lasts: each is played by its own name in turn (variety).
        private static readonly string[] WolfBites = { "PLAY_WOLFSCUFF", "PLAY_WOLFSTRUGGLEATTACK1", "PLAY_WOLFATTACK", "PLAY_WOLFSTRUGGLEATTACK3", "PLAY_WOLFSCUFF", "PLAY_WOLFSTRUGGLEATTACK5" };
        private static readonly string[] BearBites = { "PLAY_SNDANIMALBEARGROWL1", "PLAY_BEARATTACK", "PLAY_SNDANIMALBEARGROWL2", "PLAY_SNDANIMALBEARGROWL5" };
        private static readonly string[] MooseBites = { "PLAY_MOOSEHOOFSTOMP", "PLAY_MOOSESNORT", "PLAY_MOOSE_HEADBUTT_01", "PLAY_MOOSEANGRY" };
        private static readonly string[] CougarBites = { "PLAY_COUGAR_ANIMATION_SWIPEATTACK", "PLAY_COUGAR_TIMELINE_SWIPEATTACK" };

        private static string ShotList(byte weapon, byte flags) => weapon switch
        {
            WeaponArg.Rifle => "shot.rifle", WeaponArg.Revolver => "shot.revolver", WeaponArg.FlareGun => "shot.flaregun", WeaponArg.Shotgun => "shot.shotgun",
            WeaponArg.Bow => (flags & FlagManufactured) != 0 ? "shot.bow.manufactured" : "shot.bow",
            WeaponArg.Stone => "shot.stone", WeaponArg.Spear => "shot.spear", WeaponArg.NoiseMaker => "shot.noisemaker", _ => "shot.thrown",
        };
        private static string[] ShotSounds(byte weapon, byte flags) => weapon switch
        {
            WeaponArg.Rifle => RifleFire, WeaponArg.Revolver => RevolverFire, WeaponArg.FlareGun => FlareGunFire, WeaponArg.Shotgun => ShotgunFire,
            WeaponArg.Bow => (flags & FlagManufactured) != 0 ? BowManufacturedRelease : BowRelease,
            _ => ThrowSounds,
        };
        private static string[] StruggleSounds(byte animal) => animal switch { AnimalArg.Bear => BearStruggle, AnimalArg.Moose => MooseStruggle, AnimalArg.Cougar => CougarStruggle, _ => WolfStruggle };
        private static string[] BiteSounds(byte animal) => animal switch { AnimalArg.Bear => BearBites, AnimalArg.Moose => MooseBites, AnimalArg.Cougar => CougarBites, _ => WolfBites };

        /// <summary>Every list this file may play with its default names (for "fx evt", "fx sounds" and Owns).</summary>
        internal static List<(string List, string[] Names)> AllLists()
        {
            var l = new List<(string, string[])>();
            foreach (byte w in new[] { WeaponArg.Rifle, WeaponArg.Revolver, WeaponArg.FlareGun, WeaponArg.Shotgun, WeaponArg.Bow, WeaponArg.Stone, WeaponArg.Spear, WeaponArg.NoiseMaker, WeaponArg.Thrown })
                l.Add((ShotList(w, 0), ShotSounds(w, 0)));
            l.Add(("shot.bow.manufactured", BowManufacturedRelease));
            l.Add(("bang.noisemaker", BangSounds));
            foreach (byte a in new[] { AnimalArg.Wolf, AnimalArg.Bear, AnimalArg.Moose, AnimalArg.Cougar })
            {
                l.Add(("struggle." + AnimalName(a), StruggleSounds(a)));
                l.Add(("bite." + AnimalName(a), BiteSounds(a)));
            }
            l.Add(("struggle.tear", TearSounds)); l.Add(("struggle.cry", CrySounds));
            l.Add(("hurt", CrySounds)); l.Add(("hurt.hard", CryHardSounds)); l.Add(("hurt.fall1", FallSounds1)); l.Add(("hurt.fall2", FallSounds2)); l.Add(("hurt.fall3", FallSounds3));
            l.Add(("hurt.burn", BurnSounds)); l.Add(("hurt.electric", ElectricSounds));
            l.Add(("hit.bullet", BulletHitSounds)); l.Add(("hit.arrow", ArrowHitSounds)); l.Add(("hit.me", MeHitSounds));
            l.Add(("flare.fly", FlareFlySounds)); l.Add(("flare.land", FlareLandSounds)); l.Add(("flare.burn", FlareBurnSounds));
            return l;
        }

        /// <summary>Every event name the effects may play (defaults and the owner's lists).</summary>
        internal static List<string> AllSoundNames()
        {
            var all = new List<string>();
            foreach (var (_, names) in AllLists()) foreach (var s in names) if (!string.IsNullOrEmpty(s) && !all.Contains(s)) all.Add(s);
            foreach (var o in _overrides.Values) foreach (var s in o) if (!all.Contains(s)) all.Add(s);
            return all;
        }

        private static HashSet<string> _owned;
        /// <summary>
        /// Is this game sound one the effects play for a friend (a shot, a struggle, a cry)? WP14's relay of the survivor's own
        /// voice leaves these to EffectSync, so a friend's cry is never heard twice.
        /// </summary>
        internal static bool Owns(string eventName)
        {
            if (string.IsNullOrEmpty(eventName)) return false;
            if (_owned == null)
            {
                var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in AllSoundNames()) h.Add(n);
                _owned = h;
            }
            return _owned.Contains(eventName);
        }

        // =====================================================================================================
        // the local player: shots and throws
        // =====================================================================================================

        private static readonly float[] _sentAt = new float[16];
        private static readonly Queue<float> _burst = new();
        private static byte _flareNo;

        /// <summary>
        /// The local player's weapon fired, or a throw left the hand, just now: tell the others. projectile = what the
        /// game shot (the flare round, when the flare gun fired), force = a test send (does not need the shared world).
        /// </summary>
        internal static string LocalShot(byte weapon, byte flags, GameObject projectile, bool force = false)
        {
            try
            {
                if (_net == null || weapon == WeaponArg.None) return "not installed";
                if (force ? !_net.IsConnected : !Active()) return "not in a shared world";
                float now = Time.realtimeSinceStartup;
                int wi = weapon & 15;
                // the revolver under a wolf can be reported by two of the game's calls a moment apart: it is one shot
                float gap = weapon == WeaponArg.Revolver && _inStruggle ? StruggleShotGap : SendGap;
                if (!force && now - _sentAt[wi] < gap) { Throttled++; return "too soon after the last one"; }
                while (_burst.Count > 0 && now - _burst.Peek() > 2f) _burst.Dequeue();
                if (_burst.Count >= SendBurst) { Throttled++; return "too many in two seconds"; }
                if (!Aim(out var origin, out var dir)) return "no camera";
                _sentAt[wi] = now; _burst.Enqueue(now);
                string scene = CoopMod.CurrentScene() ?? "";
                byte flareNo = 0; float flareSpeed = 0f;
                if (weapon == WeaponArg.FlareGun)
                {
                    flags |= FlagFlare;
                    if (++_flareNo == 0) _flareNo = 1;
                    flareNo = _flareNo;
                    flareSpeed = WatchMyFlare(projectile, flareNo, scene, origin);
                }
                var w = _net.Begin(Msg.FxShot);
                w.Put(_net.LocalId); w.Put(weapon); w.Put(flags); w.Put(scene);
                w.Put(origin.x); w.Put(origin.y); w.Put(origin.z);
                w.Put(dir.x); w.Put(dir.y); w.Put(dir.z);
                w.Put(flareNo); w.Put(flareSpeed);
                // not ordered: a shot must not wait behind a region's state that is still on its way
                _net.Send(w, DeliveryMethod.ReliableUnordered);
                Sent++;
                LastSent = string.Format(Inv, "shot {0} in {1} at {2:0.0},{3:0.0},{4:0.0}", WeaponName(weapon), scene, origin.x, origin.y, origin.z);
                return "sent " + LastSent;
            }
            catch (Exception e) { Problem("send shot", e); return "error: " + e.Message; }
        }

        /// <summary>What kind of throw is this item (a stone, a noise maker, a spear, or anything else: torch, flare)?</summary>
        internal static byte ThrowKind(GearItem gi)
        {
            try
            {
                if (gi == null) return WeaponArg.Thrown;
                if (gi.m_StoneItem != null) return WeaponArg.Stone;
                if (gi.m_NoiseMakerItem != null) return WeaponArg.NoiseMaker;
                if (gi.m_BearSpearItem != null) return WeaponArg.Spear;
            }
            catch { }
            return WeaponArg.Thrown;
        }

        /// <summary>The camera (a "gun" for the game: GunType Camera) must never count as a shot.</summary>
        internal static bool IsCamera(GunItem g)
        {
            try { return g.m_GunType.ToString().IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { return false; }
        }

        internal static byte WeaponOfGun(GunItem g)
        {
            byte k = FriendlyFire.KindOf(g);
            return k switch { FriendlyFire.Revolver => WeaponArg.Revolver, FriendlyFire.Flare => WeaponArg.FlareGun, FriendlyFire.Shotgun => WeaponArg.Shotgun, _ => WeaponArg.Rifle };
        }

        // ---- a thrown noise maker going off: told by the game whose player threw it ----
        private static float _noiseThrownAt = -100f; private static Vector3 _noiseThrownFrom;

        /// <summary>The local player threw a noise maker just now (its bang, a few seconds later, is this player's to tell).</summary>
        internal static void NoiseMakerThrown()
        {
            _noiseThrownAt = Time.realtimeSinceStartup;
            if (!Listener(out _noiseThrownFrom)) _noiseThrownAt = -100f;
        }

        /// <summary>
        /// A noise maker went off in this game. Only one this player threw a moment ago, near where they threw it, is told: a copy
        /// of a friend's that the item sync might ever light here must never be reported back.
        /// </summary>
        internal static void LocalNoiseMakerWentOff(NoiseMakerItem nm)
        {
            float now = Time.realtimeSinceStartup;
            if (now - _noiseThrownAt > 45f) return;
            Vector3 at;
            try { at = nm.transform.position; } catch { return; }
            if (!Finite(at) || Vector3.Distance(at, _noiseThrownFrom) > 80f) return;
            _noiseThrownAt = -100f; // one throw, one bang
            SendBang(at, false);
        }

        private static string SendBang(Vector3 at, bool force)
        {
            try
            {
                if (_net == null) return "not installed";
                if (force ? !_net.IsConnected : !Active()) return "not in a shared world";
                string scene = CoopMod.CurrentScene() ?? "";
                var w = _net.Begin(Msg.FxShot);
                w.Put(_net.LocalId); w.Put(WeaponArg.NoiseMaker); w.Put(FlagDetonate); w.Put(scene);
                w.Put(at.x); w.Put(at.y); w.Put(at.z);
                w.Put(0f); w.Put(1f); w.Put(0f);
                w.Put((byte)0); w.Put(0f);
                _net.Send(w, DeliveryMethod.ReliableUnordered);
                Sent++;
                LastSent = string.Format(Inv, "noise maker went off in {0} at {1:0.0},{2:0.0},{3:0.0}", scene, at.x, at.y, at.z);
                return "sent " + LastSent;
            }
            catch (Exception e) { Problem("send bang", e); return "error: " + e.Message; }
        }

        // =====================================================================================================
        // a friend's shot or throw
        // =====================================================================================================

        private static readonly Dictionary<int, float> _heardAt = new(); // (id, kind of effect) -> when last played

        private static bool TooSoon(byte id, int kind, float gap)
        {
            float now = Time.realtimeSinceStartup;
            int key = id | (kind << 8);
            if (_heardAt.TryGetValue(key, out float at) && now - at < gap) { Throttled++; return true; }
            _heardAt[key] = now;
            return false;
        }

        private static void OnShot(byte id, byte weapon, byte flags, string scene, Vector3 origin, Vector3 dir, byte flareNo, float flareSpeed)
        {
            Received++;
            LastGot = $"shot {WeaponName(weapon)} by player {id} in {scene}";
            if (weapon == WeaponArg.None || weapon > 15 || !Finite(origin) || !Finite(dir)) return;
            if (dir.sqrMagnitude < 1e-4f) dir = Vector3.forward; else dir.Normalize();
            if (!WorldSync.InGame() || scene != CoopMod.CurrentScene()) { NotHere++; return; }
            if ((flags & FlagDetonate) != 0) { OnBang(id, origin); return; }
            if (TooSoon(id, weapon, HearGap)) return;
            // The animals of this game hear it wherever we stand in the scene: WP10 decides who heard it, from where it was
            // fired. Once per shot, here only (the shooter's own game never gets its shot back).
            ShotsRaised++;
            CoopEvents.RaiseRemoteShot(id, origin, dir, weapon);
            if (!ShowOn) return;
            // where the friend is drawn here, if they are (their figure may lag a step behind the place they fired from)
            Vector3 at = origin; Transform root = null;
            try { root = _players.RootOf(id); if (root != null) at = root.position + Vector3.up * 1.4f; } catch { }
            ShowShot(id, weapon, flags, at, dir, root != null);
            if ((flags & FlagFlare) != 0 && flareNo != 0) StartFlare(id, flareNo, scene, origin + dir * 0.8f, dir, flareSpeed, false, false);
        }

        /// <summary>Sound, flash and the figure's movement for a shot by player id heard here (at = where the gun is).</summary>
        private static string ShowShot(byte id, byte weapon, byte flags, Vector3 at, Vector3 dir, bool drawn)
        {
            try
            {
                if (!Listener(out var me)) return "no player";
                float dist = Vector3.Distance(me, at);
                if (dist > HearRange(weapon)) { TooFar++; return string.Format(Inv, "too far to hear ({0:0} m)", dist); }
                Vector3 soundAt = at;
                if (IsGun(weapon) && dist > 30f) soundAt = me + (at - me) / dist * HeardDistance(dist, weapon);
                string list = ShotList(weapon, flags);
                uint played = PlayFirst(list, Key(KShot, id), soundAt, ShotSounds(weapon, flags));
                bool flash = false;
                if (IsGun(weapon) && dist < FlashUpTo)
                {
                    Vector3 muzzle = at + dir * 0.6f;
                    try { var hand = drawn ? _players.HandOf(id, out _, out _, out _) : null; if (hand != null) muzzle = hand.position + dir * 0.5f; } catch { }
                    flash = Flash(id, muzzle, weapon);
                }
                if (drawn || id == RemotePlayers.PreviewId) { try { FigureEvents.Pulse(id, IsThrow(weapon) ? FigureEvents.Throw : FigureEvents.Recoil); } catch { } }
                return string.Format(Inv, "{0} by player {1} at {2:0} m (heard at {3:0} m): sound {4}, flash {5}", WeaponName(weapon), id, dist, Vector3.Distance(me, soundAt),
                    played != 0 ? (_worksName.TryGetValue(list, out var n) ? n : "played") : "NOT played", flash ? "yes" : "no");
            }
            catch (Exception e) { Problem("show shot", e); return "error: " + e.Message; }
        }

        /// <summary>
        /// A friend's noise maker went off here (thrower id, where). Raised once per bang on every receiving game in that scene;
        /// WP10 may let its animals hear it as they hear the game's own (RemoteShot keeps its meaning: shots and throws).
        /// </summary>
        internal static event Action<byte, Vector3> RemoteBang;
        internal static int BangsHeard;

        private static void OnBang(byte id, Vector3 at)
        {
            if (TooSoon(id, 0x20, 0.3f)) return;
            BangsHeard++;
            var h = RemoteBang;
            if (h != null)
                foreach (Action<byte, Vector3> one in h.GetInvocationList())
                {
                    try { one(id, at); } catch (Exception e) { CoopMod.Log("Remote bang listener: " + e.Message); }
                }
            // (integration) one bang: a friend's copy lit here by the structure sync (wp4) goes off by itself with the game's own sound
            if (ShowOn && !StructureSync.FriendNoiseBurnsNear(at)) ShowBang(id, at);
        }

        /// <summary>The bang where it went off (a far one squeezed nearer, like a gunshot) and its flash.</summary>
        private static string ShowBang(byte id, Vector3 at)
        {
            try
            {
                if (!Listener(out var me)) return "no player";
                float dist = Vector3.Distance(me, at);
                const float cut = 300f;
                if (dist > cut) { TooFar++; return string.Format(Inv, "too far to hear ({0:0} m)", dist); }
                Vector3 soundAt = dist <= 30f ? at : me + (at - me) / dist * (30f + (dist - 30f) * (60f / (cut - 30f)));
                uint played = PlayFirst("bang.noisemaker", Key(KShot, id), soundAt, BangSounds);
                bool flash = dist < FlashUpTo && Flash(id, at + Vector3.up * 0.3f, 0);
                return string.Format(Inv, "noise maker of player {0} at {1:0} m: sound {2}, flash {3}", id, dist,
                    played != 0 ? (_worksName.TryGetValue("bang.noisemaker", out var n) ? n : "played") : "NOT played", flash ? "yes" : "no");
            }
            catch (Exception e) { Problem("show bang", e); return "error: " + e.Message; }
        }

        // ---- muzzle flash: a light for a few hundredths of a second ----
        private sealed class FlashLight { public GameObject Go; public Light Light; public float Start, Length, Peak; public bool On; }
        private static readonly Dictionary<byte, FlashLight> _flashes = new();
        private static int _flashesOn;

        private static bool Flash(byte id, Vector3 at, byte weapon)
        {
            try
            {
                _flashes.TryGetValue(id, out var f);
                bool alive = false;
                try { alive = f != null && f.Go != null && f.Go.transform != null && f.Light != null; } catch { }
                if (!alive)
                {
                    if (f != null && f.On) { f.On = false; _flashesOn--; }
                    f = new FlashLight { Go = new GameObject("TLDCoop_MuzzleFlash_" + id) };
                    f.Light = f.Go.AddComponent<Light>();
                    f.Light.type = LightType.Point;
                    f.Light.shadows = LightShadows.None;
                    _flashes[id] = f;
                }
                f.Go.transform.position = at;
                // weapon None = a noise maker's bang: bigger and a little longer than a muzzle flash
                bool flare = weapon == WeaponArg.FlareGun, shotgun = weapon == WeaponArg.Shotgun, bang = weapon == WeaponArg.None;
                f.Light.color = flare ? new Color(1f, 0.45f, 0.3f) : bang ? new Color(1f, 0.9f, 0.75f) : new Color(1f, 0.82f, 0.55f);
                f.Light.range = flare ? 14f : bang ? 18f : shotgun ? 12f : 10f;
                f.Peak = flare ? 3.5f : bang ? 6f : shotgun ? 5.5f : 4.5f;
                f.Length = flare ? 0.12f : bang ? 0.15f : 0.07f;
                f.Start = Time.realtimeSinceStartup;
                f.Light.intensity = f.Peak;
                f.Light.enabled = true;
                if (!f.On) { f.On = true; _flashesOn++; }
                return true;
            }
            catch (Exception e) { Problem("muzzle flash", e); return false; }
        }

        private static void TickFlashes(float now)
        {
            if (_flashesOn <= 0) return;
            foreach (var f in _flashes.Values)
            {
                if (!f.On) continue;
                float k = (now - f.Start) / f.Length;
                try
                {
                    if (k >= 1f) { f.Light.intensity = 0f; f.Light.enabled = false; }   // off: nothing glows on
                    else f.Light.intensity = f.Peak * (1f - k);
                }
                catch { k = 1f; } // the scene took the light away: it is off
                if (k >= 1f) { f.On = false; _flashesOn--; }
            }
        }

        // =====================================================================================================
        // the flare gun's round: a red light on a ballistic path, burning where it lands
        // =====================================================================================================
        // The game's own round is NOT made on the friends' games: a FlareGunRoundItem scares and hurts animals
        // (MaybeScareWildlife, InflictDamage) and FlareGunRoundManager saves every round with the scene, so a copy would
        // scare and hurt the same animals twice and leave a second round in the friend's save. A light on the same path,
        // told by the shooter's game where the real round is, looks the same and changes nothing.

        // ---- the local player's own round: where the game's real one is, told to the others ----
        private sealed class MyFlare
        {
            public byte No; public string Scene; public GameObject Go; public FlareGunRoundItem Item;
            public float Born, NextLook, NextKeep, StillFor, LandedAt; public Vector3 Last, Muzzle; public bool Landed;
        }
        private static readonly List<MyFlare> _myFlares = new();

        /// <summary>Follow the round the game just fired (if it can be found). Answers its launch speed (0 = not known).</summary>
        private static float WatchMyFlare(GameObject projectile, byte no, string scene, Vector3 muzzle)
        {
            var f = new MyFlare { No = no, Scene = scene, Born = Time.realtimeSinceStartup, Muzzle = muzzle, Last = muzzle };
            float speed = 0f;
            try
            {
                if (projectile != null)
                {
                    f.Item = projectile.GetComponent<FlareGunRoundItem>();
                    if (f.Item != null) { f.Go = projectile; speed = f.Item.m_ReleaseVelocity; }
                }
            }
            catch { }
            // not handed over by the game: it is looked for among the game's flare rounds on the next frames (FindMyFlare)
            if (_myFlares.Count >= 4) _myFlares.RemoveAt(0);
            _myFlares.Add(f);
            return Finite(speed) ? Mathf.Clamp(speed, 0f, 200f) : 0f;
        }

        private static void FindMyFlare(MyFlare f)
        {
            try
            {
                var list = FlareGunRoundManager.m_FlareGunRoundItems;
                if (list == null) return;
                // the newest round near the muzzle that no other watch has
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var it = list[i];
                    if (it == null) continue;
                    var go = it.gameObject;
                    if (go == null) continue;
                    bool taken = false;
                    foreach (var o in _myFlares) if (o != f && o.Item != null && o.Item.Pointer == it.Pointer) { taken = true; break; }
                    if (taken) continue;
                    if (Vector3.Distance(go.transform.position, f.Muzzle) > 60f) continue;
                    f.Item = it; f.Go = go; f.Last = go.transform.position;
                    return;
                }
            }
            catch (Exception e) { Problem("find flare round", e); }
        }

        private static void SendFlare(MyFlare f, byte state, Vector3 pos)
        {
            try
            {
                if (!_net.IsConnected) return;
                var w = _net.Begin(Msg.FxFlare);
                w.Put(_net.LocalId); w.Put(f.No); w.Put(state); w.Put(f.Scene);
                w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
                _net.Send(w, state == FlareFlying ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered);
                if (state != FlareFlying) { Sent++; LastSent = $"flare {f.No} {(state == FlareLanded ? "landed" : "burnt out")}"; }
            }
            catch (Exception e) { Problem("send flare", e); }
        }

        private static void TickMyFlares(float now, string scene)
        {
            for (int i = _myFlares.Count - 1; i >= 0; i--)
            {
                var f = _myFlares[i];
                if (now < f.NextLook) continue;
                f.NextLook = now + 0.2f;
                // the player left the scene (the round stays behind: the others' lights burn out on their own clock), or co-op ended
                if (scene != f.Scene || !_net.IsConnected) { _myFlares.RemoveAt(i); continue; }
                if (f.Go == null)
                {
                    if (now - f.Born > 1.5f) { _myFlares.RemoveAt(i); Once("noflare", "the flare gun's round was not found in the game: friends see it on a path worked out from the shot"); continue; }
                    FindMyFlare(f);
                    if (f.Go == null) continue;
                }
                Vector3 pos; bool gone = false;
                try { pos = f.Go.transform.position; gone = !f.Go.activeInHierarchy; }
                catch { pos = f.Last; gone = true; } // the game took the round away
                if (gone || now - f.Born > FlareLongest) { SendFlare(f, FlareOut, pos); _myFlares.RemoveAt(i); continue; }
                if (!f.Landed)
                {
                    float moved = Vector3.Distance(pos, f.Last);
                    f.StillFor = moved < 0.05f ? f.StillFor + 0.2f : 0f;
                    f.Last = pos;
                    if ((f.StillFor >= 0.4f && now - f.Born > 0.5f) || now - f.Born > 20f)
                    {
                        f.Landed = true; f.LandedAt = now; f.NextKeep = now + 5f;
                        SendFlare(f, FlareLanded, pos);
                    }
                    else SendFlare(f, FlareFlying, pos);
                    continue;
                }
                bool burning = true;
                try { burning = f.Item == null || f.Item.IsBurning(); } catch { }
                // "not burning" is only believed a little after the landing (the round may say so while it still settles)
                if (!burning && now - f.LandedAt > 3f) { SendFlare(f, FlareOut, pos); _myFlares.RemoveAt(i); continue; }
                // again every 5 s: a friend who arrives in the scene later sees it burn too
                if (now >= f.NextKeep) { f.NextKeep = now + 5f; SendFlare(f, FlareLanded, pos); }
            }
        }

        // ---- a friend's round: the light drawn here ----
        private sealed class Flare
        {
            public byte Id, No; public string Scene; public GameObject Go; public Light Light; public Renderer Ball;
            public Vector3 Pos, Vel; public bool Flying = true, Reported, Out;
            public Vector3 RepPos, RepVel; public float RepAt, Born, OutAt; public uint FlySound, BurnSound; public bool Test;
        }
        private static readonly List<Flare> _flares = new();
        private static readonly Dictionary<int, float> _flareDone = new(); // (id, number) -> when it burnt out here (never lit again)
        internal static int FlaresShown;

        private static void StartFlare(byte id, byte no, string scene, Vector3 from, Vector3 dir, float speed, bool test, bool landed)
        {
            try
            {
                foreach (var o in _flares) if (o.Id == id && o.No == no && !o.Out) return; // already here
                while (_flares.Count >= FlareMost) RemoveFlare(0);
                if (!Finite(speed) || speed < 5f) speed = 45f;   // not told: about what the game's round does
                speed = Mathf.Clamp(speed, 10f, 150f);
                float now = Time.realtimeSinceStartup;
                var f = new Flare { Id = id, No = no, Scene = scene, Pos = from, Vel = landed ? Vector3.zero : dir * speed, Born = now, Test = test };
                f.Go = new GameObject("TLDCoop_FlareRound_" + id + "_" + no);
                f.Go.transform.position = from;
                f.Light = f.Go.AddComponent<Light>();
                f.Light.type = LightType.Point;
                f.Light.shadows = LightShadows.None;
                f.Light.color = new Color(1f, 0.22f, 0.14f);
                f.Light.range = 40f;
                f.Light.intensity = 5f;
                try
                {
                    // a small bright ball, so the round is also seen in daylight (the same way LightSync draws a carried light)
                    var g = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    var col = g.GetComponent<Collider>();
                    if (col != null) { try { col.enabled = false; } catch { } UnityEngine.Object.Destroy(col); }
                    g.transform.SetParent(f.Go.transform, false);
                    g.transform.localScale = new Vector3(0.14f, 0.14f, 0.14f);
                    f.Ball = g.GetComponent<Renderer>();
                    if (f.Ball != null)
                    {
                        var m = f.Ball.material;
                        m.color = new Color(1f, 0.3f, 0.2f);
                        try { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", new Color(4f, 0.8f, 0.5f)); } catch { }
                        try { f.Ball.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; f.Ball.receiveShadows = false; } catch { }
                    }
                }
                catch { }
                _flares.Add(f);
                FlaresShown++;
                if (landed)
                {
                    f.Flying = false; f.Reported = true; f.RepPos = from; f.RepAt = now;
                    f.BurnSound = PlayOn("flare.burn", f.Go, FlareBurnSounds);
                }
                else f.FlySound = PlayOn("flare.fly", f.Go, FlareFlySounds);
            }
            catch (Exception e) { Problem("flare light", e); }
        }

        private static void OnFlare(byte id, byte no, byte state, string scene, Vector3 pos)
        {
            if (!Finite(pos) || no == 0) return;
            Flare f = null;
            foreach (var o in _flares) if (o.Id == id && o.No == no) { f = o; break; }
            float now = Time.realtimeSinceStartup;
            int key = id << 8 | no;
            if (f == null)
            {
                if (state == FlareOut) { _flareDone[key] = now; return; }
                // a round that burns where it fell, fired before we came here (or its shot was missed): light it now
                if (state != FlareLanded || !ShowOn || !WorldSync.InGame() || scene != CoopMod.CurrentScene()) return;
                if (_flareDone.TryGetValue(key, out float doneAt) && now - doneAt < 600f) return;
                StartFlare(id, no, scene, pos, Vector3.zero, 0f, false, true);
                return;
            }
            if (f.Out || scene != f.Scene) return;
            if (state == FlareOut) { BurnOut(f, now); return; }
            if (state == FlareFlying && !f.Flying && f.Reported) return; // an old report that arrived after the landing
            if (f.Reported && state == FlareFlying && now - f.RepAt > 0.02f) f.RepVel = (pos - f.RepPos) / (now - f.RepAt);
            else f.RepVel = Vector3.zero;
            f.RepPos = pos; f.RepAt = now; f.Reported = true;
            if (state == FlareLanded && f.Flying) Land(f, pos, false);
            else if (state == FlareFlying) f.Flying = true;
        }

        private static void Land(Flare f, Vector3 at, bool here)
        {
            f.Flying = false; f.Vel = Vector3.zero;
            if (here) f.Pos = at;
            GameSound.Stop(f.FlySound, 150); f.FlySound = 0;
            PlayOn("flare.land", f.Go, FlareLandSounds);
            if (f.BurnSound == 0) f.BurnSound = PlayOn("flare.burn", f.Go, FlareBurnSounds);
        }

        private static void BurnOut(Flare f, float now)
        {
            if (f.Out) return;
            f.Out = true; f.OutAt = now;
            _flareDone[f.Id << 8 | f.No] = now;
            GameSound.Stop(f.FlySound, 300); GameSound.Stop(f.BurnSound, 800);
            f.FlySound = 0; f.BurnSound = 0;
        }

        private static void RemoveFlare(int i)
        {
            if (i < 0 || i >= _flares.Count) return;
            var f = _flares[i];
            _flares.RemoveAt(i);
            _flareDone[f.Id << 8 | f.No] = Time.realtimeSinceStartup;
            GameSound.Stop(f.FlySound, 100); GameSound.Stop(f.BurnSound, 100);
            try { if (f.Go != null) { GameAudioManager.StopAllSoundsFromGameObject(f.Go); UnityEngine.Object.Destroy(f.Go); } } catch { }
        }

        private static void TickFlares(float now, float dt, string scene)
        {
            for (int i = _flares.Count - 1; i >= 0; i--)
            {
                var f = _flares[i];
                try
                {
                    bool alive = false;
                    try { alive = f.Go != null && f.Go.transform != null; } catch { }
                    if (!alive || scene != f.Scene) { RemoveFlare(i); continue; }
                    float age = now - f.Born;
                    if (f.Out)
                    {
                        float k = (now - f.OutAt) / 1.5f;   // dies down, then is gone
                        if (k >= 1f) { RemoveFlare(i); continue; }
                        f.Light.intensity = 3f * (1f - k);
                        continue;
                    }
                    // told by the shooter's game where the real round is: follow that; else our own path
                    bool told = f.Reported && now - f.RepAt < (f.Flying ? 1f : 15f);
                    if (age > FlareLongest || (!told && age > FlareAlone)) { BurnOut(f, now); continue; }
                    if (told)
                    {
                        Vector3 target = f.Flying ? f.RepPos + f.RepVel * Mathf.Min(now - f.RepAt, 0.4f) : f.RepPos;
                        float gap = Vector3.Distance(f.Pos, target);
                        f.Pos = Vector3.MoveTowards(f.Pos, target, Mathf.Max(30f, gap * 12f) * dt);
                        if (f.Flying) f.Vel = f.RepVel;
                    }
                    else if (f.Flying)
                    {
                        f.Vel += Vector3.down * 9.81f * dt;
                        Vector3 move = f.Vel * dt; float len = move.magnitude;
                        bool hit = false;
                        try
                        {
                            if (len > 1e-4f && Physics.Raycast(f.Pos, move / len, out var h, len + 0.05f, ~0, QueryTriggerInteraction.Ignore))
                            { Land(f, h.point + h.normal * 0.08f, true); hit = true; }
                        }
                        catch { }
                        if (!hit)
                        {
                            f.Pos += move;
                            if (age > 12f) Land(f, f.Pos, true); // flew out of the world: it hangs there and burns out
                        }
                    }
                    f.Go.transform.position = f.Pos;
                    // a flare flickers
                    float flick = 0.85f + 0.3f * Mathf.PerlinNoise(now * 9f, f.No * 3.7f);
                    f.Light.intensity = (f.Flying ? 5f : 3.6f) * flick;
                }
                catch (Exception e) { Problem("flare tick", e); RemoveFlare(i); }
            }
        }

        // =====================================================================================================
        // struggles
        // =====================================================================================================

        // ---- the local player's ----
        private static bool _inStruggle; private static byte _myAnimal, _myStruggleNo; private static BaseAi _myPartner;
        private static string _myAnimalSound = "";
        private static float _nextStruggleLook, _nextStruggleKeep, _myStruggleBegan, _nextFakeActivity;
        private static byte _fakeAnimal; private static float _fakeUntil; private static bool _fakeActivity;   // a test's pretend struggle
        internal static int StrugglesSent; internal static string LastStruggle = "-";

        private static byte AnimalOf(PlayerStruggle ps, BaseAi partner)
        {
            try
            {
                if (partner != null)
                {
                    // AiSubType: None, Wolf, Bear, Stag, Rabbit, Moose, Cougar: the same members in the same order on 2.55 and 2.60
                    switch (partner.m_AiSubType)
                    {
                        case AiSubType.Wolf: return AnimalArg.Wolf;
                        case AiSubType.Bear: return AnimalArg.Bear;
                        case AiSubType.Moose: return AnimalArg.Moose;
                        case AiSubType.Cougar: return AnimalArg.Cougar;
                    }
                }
            }
            catch { }
            try
            {
                if (ps != null)
                {
                    if (ps.InStruggleWIthBear()) return AnimalArg.Bear;
                    if (ps.InStruggleWithMoose()) return AnimalArg.Moose;
                    if (ps.InStruggleWithCougar()) return AnimalArg.Cougar;
                    if (ps.InStruggleWIthWolf()) return AnimalArg.Wolf;
                }
            }
            catch { }
            return AnimalArg.Other;
        }

        /// <summary>The struggle sound the animal itself makes (its own setting: right for every animal and game version); "" if unknown.</summary>
        private static string AnimalSoundOf(BaseAi partner)
        {
            try { var s = partner != null ? partner.m_StruggleAudio : null; return SafeEvent(s) ? s : ""; }
            catch { return ""; }
        }

        private static void SendStruggle(byte what, byte animal, byte ended)
        {
            try
            {
                if (!_net.IsConnected) return;
                Listener(out var pos);
                var w = _net.Begin(Msg.FxStruggle);
                w.Put(_net.LocalId); w.Put(_myStruggleNo); w.Put(what); w.Put(animal); w.Put(ended); w.Put(CoopMod.CurrentScene() ?? "");
                w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
                w.Put(what == StruggleOver ? "" : _myAnimalSound ?? "");
                _net.Send(w, what == StruggleGoing ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered);
                if (what != StruggleGoing) { Sent++; LastSent = what == StruggleBegin ? $"struggle with {AnimalName(animal)} began" : $"struggle over ({EndName(ended)})"; }
            }
            catch (Exception e) { Problem("send struggle", e); }
        }

        private static void TickMyStruggle(float now, string scene)
        {
            if (now < _nextStruggleLook) return;
            _nextStruggleLook = now + 0.1f;
            bool on = false, fake = false; PlayerStruggle ps = null;
            try
            {
                if (scene != null && _net.IsConnected && WorldSync.InGame())
                {
                    if (_fakeAnimal != 0 && now < _fakeUntil) { on = true; fake = true; }
                    else if (Active()) { ps = GameManager.GetPlayerStruggleComponent(); on = ps != null && ps.InStruggle(); }
                }
            }
            catch (Exception e) { Problem("struggle check", e); }
            if (on && !_inStruggle)
            {
                _inStruggle = true;
                if (++_myStruggleNo == 0) _myStruggleNo = 1; // 0 means "number not known yet" on the receiving side
                _myStruggleBegan = now; _myPartner = null; _myAnimalSound = "";
                if (fake) _myAnimal = _fakeAnimal;
                else { try { _myPartner = ps.m_PartnerBaseAi; } catch { } _myAnimal = AnimalOf(ps, _myPartner); _myAnimalSound = AnimalSoundOf(_myPartner); }
                StrugglesSent++;
                SendStruggle(StruggleBegin, _myAnimal, EndUnknown);
                _nextStruggleKeep = now + StruggleKeep; _nextFakeActivity = 0f;
                CoopMod.Log($"Effects: struggle {_myStruggleNo} with a {AnimalName(_myAnimal)} began{(fake ? " (test)" : "")}" + (_myAnimalSound.Length > 0 ? $", its sound {_myAnimalSound}" : "") + ": friends are told");
            }
            else if (!on && _inStruggle)
            {
                _inStruggle = false;
                byte ended = EndUnknown;
                try
                {
                    bool down = false;
                    try { var dn = _mod.Downed; down = (dn != null && dn.LocalDowned) || DownedSync.DownFast || DownedSync.ConditionPercent() <= 0.01f; } catch { }
                    if (down) ended = EndDown;
                    else if (_fakeAnimal != 0) ended = EndFree;
                    else if (_myPartner != null)
                    {
                        var mode = _myPartner.GetAiMode();
                        ended = mode == AiMode.Dead || _myPartner.m_CurrentHP <= 0f ? EndKilled : mode == AiMode.Flee ? EndFled : EndFree;
                    }
                }
                catch { } // the animal is gone with the struggle: "unknown" is as good
                _myPartner = null; _fakeAnimal = 0;
                SendStruggle(StruggleOver, _myAnimal, ended);
                if (_fakeActivity) { _fakeActivity = false; try { ActivityApi.SetLocal(ActivityKind.None, 0, 0f); } catch { } }
                LastStruggle = string.Format(Inv, "{0} for {1:0.0} s, {2}", AnimalName(_myAnimal), now - _myStruggleBegan, EndName(ended));
                CoopMod.Log($"Effects: struggle {_myStruggleNo} over: {LastStruggle}");
            }
            else if (on)
            {
                // the partner may be known only a moment after the struggle began: then the friends hear the right animal
                if (!fake && (_myAnimal == AnimalArg.Other || _myAnimalSound.Length == 0))
                {
                    BaseAi p = null; try { p = ps.m_PartnerBaseAi; } catch { }
                    if (p != null)
                    {
                        byte a = AnimalOf(ps, p); string snd = AnimalSoundOf(p);
                        if (a != _myAnimal || snd != _myAnimalSound) { _myPartner = p; _myAnimal = a; _myAnimalSound = snd; _nextStruggleKeep = 0f; }
                    }
                }
                if (now >= _nextStruggleKeep) { _nextStruggleKeep = now + StruggleKeep; SendStruggle(StruggleGoing, _myAnimal, EndUnknown); }
                // a test's pretend struggle: the friend's figure shows it too (WP1 detects real ones by itself)
                if (fake && now >= _nextFakeActivity) { _nextFakeActivity = now + 0.5f; _fakeActivity = true; try { ActivityApi.SetLocal(ActivityKind.Struggle, _myAnimal, 1.2f); } catch { } }
            }
        }

        /// <summary>Co-op is off: forget the local player's struggle and what waits to be sent (nothing can be sent now).</summary>
        private static void ResetLocal()
        {
            if (!_inStruggle && _fakeAnimal == 0 && !_hurtPending && !_fakeActivity) return;
            _inStruggle = false; _myPartner = null; _fakeAnimal = 0; _hurtPending = false;
            if (_fakeActivity) { _fakeActivity = false; try { ActivityApi.SetLocal(ActivityKind.None, 0, 0f); } catch { } }
        }

        // ---- a friend's ----
        private sealed class Struggle
        {
            public byte Id, No, Animal; public string AnimalSound = "";
            public float Born, Heard, StartAt, Until, NextBite, NextCry, NextFlinch, ActOffSince = -1f;
            public int Bite; public bool Sounding, Test, ActSeen;
            public Vector3 Pos; public readonly List<uint> Animals = new(), Voice = new();
        }
        private static readonly Dictionary<byte, Struggle> _struggles = new();
        private static readonly Dictionary<byte, byte> _endedNo = new();   // friend -> the number of their last struggle that ended here
        private static readonly HashSet<byte> _waitActOff = new();        // friends whose activity must drop before it may start a struggle here again
        private static readonly List<byte> _ids = new();
        internal static int StrugglesHeard, StrugglesStopped; internal static string LastStop = "-";

        private static void OnStruggle(byte id, byte no, byte what, byte animal, byte ended, string scene, Vector3 pos, string sound)
        {
            if (what != StruggleGoing) { Received++; LastGot = what == StruggleBegin ? $"struggle of player {id} with a {AnimalName(animal)} began" : $"struggle of player {id} over ({EndName(ended)})"; }
            if (no == 0) return;
            if (what == StruggleOver)
            {
                // (a friend who went down is heard falling and crying out through WP6's downed effects: nothing is added here)
                if (_struggles.TryGetValue(id, out var old) && !old.Test && (old.No == no || old.No == 0))
                    EndStruggle(id, EndName(ended), true);
                _endedNo[id] = no;
                _waitActOff.Add(id); // WP1's activity may say "struggle" a moment longer: it must not start the sounds again
                return;
            }
            if (_endedNo.TryGetValue(id, out byte done) && done == no) return; // a late "still going" of a struggle that ended
            if (!WorldSync.InGame() || scene != CoopMod.CurrentScene())
            {
                if (_struggles.TryGetValue(id, out var gone) && !gone.Test) EndStruggle(id, "not in this scene", false);
                if (what == StruggleBegin) NotHere++;
                return;
            }
            if (!SafeEvent(sound)) sound = "";
            float now = Time.realtimeSinceStartup;
            if (_struggles.TryGetValue(id, out var s) && !s.Test)
            {
                if (s.No == no || s.No == 0)
                {
                    s.No = no; s.Heard = now; if (Finite(pos)) s.Pos = pos;
                    bool knownAnimal = animal != AnimalArg.None && animal != AnimalArg.Other;
                    if ((knownAnimal && animal != s.Animal) || (sound.Length > 0 && sound != s.AnimalSound))
                    {
                        // now it is known which animal it is: its sounds start again with the right one
                        if (knownAnimal) s.Animal = animal;
                        if (sound.Length > 0) s.AnimalSound = sound;
                        if (s.Sounding) Silence(s);
                    }
                    return;
                }
                EndStruggle(id, "a new one began", true);
            }
            BeginStruggle(id, no, animal, sound, Finite(pos) ? pos : default, false, 0f, 0f);
        }

        private static Struggle BeginStruggle(byte id, byte no, byte animal, string sound, Vector3 pos, bool test, float wait, float seconds)
        {
            float now = Time.realtimeSinceStartup;
            var s = new Struggle
            {
                Id = id, No = no, Animal = animal == AnimalArg.None ? AnimalArg.Other : animal, AnimalSound = sound ?? "",
                Born = now, Heard = now, StartAt = now + wait, Until = test ? now + seconds : 0f, Pos = pos, Test = test,
            };
            _struggles[id] = s;
            StrugglesHeard++;
            return s;
        }

        /// <summary>
        /// That friend's struggle is over here: every sound of it stops (safe to call for anybody at any time). final = it is
        /// really over (not only out of our scene): its number is not started again, nor by the activity until it drops.
        /// </summary>
        private static void EndStruggle(byte id, string why, bool final)
        {
            if (!_struggles.TryGetValue(id, out var s)) return;
            _struggles.Remove(id);
            Silence(s);
            if (final && !s.Test)
            {
                if (s.No != 0) _endedNo[id] = s.No;
                _waitActOff.Add(id);
            }
            StrugglesStopped++; LastStop = $"player {id}: {why}";
        }

        private static void Silence(Struggle s)
        {
            if (!s.Sounding && s.Animals.Count == 0 && s.Voice.Count == 0) return;
            s.Sounding = false;
            StopOn(Key(KAnim, s.Id), s.Animals);
            StopOn(Key(KVo, s.Id), s.Voice);
        }

        private static void Remember(List<uint> ids, uint id)
        {
            if (id == 0) return;
            if (ids.Count >= 24) { GameSound.Stop(ids[0], 100); ids.RemoveAt(0); }
            ids.Add(id);
        }

        /// <summary>WP1's activity of every friend, 10 times a second: a struggle starts here when it says so, and ends when it stops saying so.</summary>
        private static float _nextSignalLook;
        private static void TickStruggleSignals(float now, string scene)
        {
            if (now < _nextSignalLook) return;
            _nextSignalLook = now + 0.1f;
            if (_net.Remotes.Count == 0) return;
            foreach (var id in _net.Remotes.Keys)
            {
                if (id == _net.LocalId) continue;
                bool act;
                try { act = ActivityApi.Of(id) == ActivityKind.Struggle; } catch { act = false; }
                if (_struggles.TryGetValue(id, out var s))
                {
                    if (s.Test) continue;
                    if (act) { s.ActSeen = true; s.ActOffSince = -1f; }
                    else if (s.ActSeen)
                    {
                        if (s.ActOffSince < 0f) s.ActOffSince = now;
                        else if (now - s.ActOffSince >= StruggleActEnd) EndStruggle(id, "the activity says it is over", true);
                    }
                    continue;
                }
                if (!act) { _waitActOff.Remove(id); continue; }
                if (_waitActOff.Contains(id)) continue;
                // the activity says "struggle" before our own message came (or without it): start, and wait a moment for the animal's name
                string where; Vector3 at;
                try { if (!_players.TryGetState(id, out where, out at)) continue; } catch { continue; }
                if (where != scene) continue;
                var ns = BeginStruggle(id, 0, AnimalArg.Other, "", at, false, StruggleWaitAnimal, 0f);
                ns.ActSeen = true;
            }
        }

        private static void TickStruggles(float now)
        {
            if (_struggles.Count == 0) return;
            _ids.Clear();
            foreach (var k in _struggles.Keys) _ids.Add(k);
            bool haveMe = Listener(out var me);
            bool show = ShowOn;
            for (int i = 0; i < _ids.Count; i++)
            {
                byte id = _ids[i];
                if (!_struggles.TryGetValue(id, out var s)) continue;
                try
                {
                    if (s.Test) { if (now >= s.Until) { EndStruggle(id, "test over", false); continue; } }
                    else
                    {
                        bool msgFresh = s.No != 0 && now - s.Heard <= StruggleSilence;
                        // (a flicker of the activity is not an end: the signal scan ends it after StruggleActEnd)
                        bool actLive = s.ActSeen && (s.ActOffSince < 0f || now - s.ActOffSince < StruggleActEnd + 0.2f);
                        if (!msgFresh && !actLive) { EndStruggle(id, "no word for " + StruggleSilence.ToString("0", Inv) + " s", true); continue; }
                    }
                    if (now - s.Born > StruggleLongest) { EndStruggle(id, "longer than any struggle", true); continue; }
                    if (now < s.StartAt) continue;
                    // at the friend's figure while it is drawn here; not drawn = not heard (the struggle itself goes on)
                    Vector3 at; bool drawn;
                    if (s.Test) { at = s.Pos; drawn = true; }
                    else
                    {
                        var root = _players.RootOf(id);
                        drawn = root != null;
                        at = drawn ? root.position : s.Pos;
                    }
                    at += Vector3.up * 0.6f;
                    bool near = show && haveMe && drawn && (me - at).sqrMagnitude <= StruggleHear * StruggleHear;
                    if (!near) { if (s.Sounding) Silence(s); continue; }
                    string an = AnimalName(s.Animal);
                    bool animal = s.Animal != AnimalArg.Other;
                    if (!s.Sounding)
                    {
                        s.Sounding = true;
                        if (animal)
                        {
                            string list = "struggle." + an;
                            uint a = PlayNamed(list, s.AnimalSound, Key(KAnim, id), at);
                            if (a == 0) a = PlayFirst(list, Key(KAnim, id), at, StruggleSounds(s.Animal));
                            Remember(s.Animals, a);
                        }
                        if (s.Animal != AnimalArg.Moose) Remember(s.Voice, PlayFirst("struggle.tear", Key(KVo, id), at, TearSounds));
                        s.NextBite = now + UnityEngine.Random.Range(1.2f, 2.2f);
                        s.NextCry = now + UnityEngine.Random.Range(0.6f, 1.4f);
                        s.NextFlinch = now + 0.4f;
                    }
                    else
                    {
                        // the sounds stay with the friend
                        GameSound.Emitter(Key(KAnim, id), at);
                        GameSound.Emitter(Key(KVo, id), at);
                    }
                    if (animal && now >= s.NextBite)
                    {
                        var bites = Names("bite." + an, BiteSounds(s.Animal));
                        if (bites.Length > 0)
                        {
                            // each is tried by its own name in turn (one the game lacks is skipped, logged once by GameSound)
                            uint b = GameSound.PlayAt(Key(KAnim, id), bites[s.Bite++ % bites.Length], at);
                            if (b != 0) { Played++; Remember(s.Animals, b); } else Failed++;
                        }
                        s.NextBite = now + (s.Animal == AnimalArg.Bear ? UnityEngine.Random.Range(3.5f, 5.5f) : UnityEngine.Random.Range(2.2f, 3.8f));
                    }
                    if (now >= s.NextCry)
                    {
                        Remember(s.Voice, PlayFirst("struggle.cry", Key(KVo, id), at, CrySounds));
                        s.NextCry = now + UnityEngine.Random.Range(2.5f, 4.5f);
                    }
                    if (now >= s.NextFlinch)
                    {
                        if (!s.Test || id == RemotePlayers.PreviewId) { try { FigureEvents.Pulse(id, FigureEvents.Flinch); } catch { } }
                        s.NextFlinch = now + UnityEngine.Random.Range(0.9f, 1.8f);
                    }
                }
                catch (Exception e) { Problem("struggle tick", e); EndStruggle(id, "error", true); }
            }
        }

        // =====================================================================================================
        // hurt
        // =====================================================================================================

        private static bool _hurtPending; private static byte _hurtCause, _hurtBucket;
        private static float _hurtSentAt = -10f;
        internal static int HurtsSent, HurtsHeard;
        private static readonly Dictionary<byte, float> _hitFlinchAt = new(); // friend -> when our shot made them flinch here

        private static byte CauseOf(DamageSource c)
        {
            // DamageSource: the same members in the same order on 2.55 and 2.60
            switch (c)
            {
                case DamageSource.Wolf: case DamageSource.Bear: case DamageSource.Cougar: return HurtAnimal;
                case DamageSource.Falling: return HurtFall;
                case DamageSource.BulletWound: return HurtShot;
                case DamageSource.Burns: return HurtBurn;
                case DamageSource.Electrical: return HurtElectric;
                // a moose's blow and other one-off losses come without a clear cause
                case DamageSource.Unspecified: case DamageSource.Player: case DamageSource.NoiseMaker: case DamageSource.IceCracking: return HurtOther;
                // cold, hunger, thirst, illness, bleeding ...: they take a little at a time and nobody cries out
                default: return 0;
            }
        }

        internal static byte Bucket(float hp) => hp >= 30f ? (byte)3 : hp >= 10f ? (byte)2 : (byte)1;

        /// <summary>The game took hp condition points from the local player because of cause (from the hook: only notes it, cheap).</summary>
        internal static void LocalDamage(float hp, DamageSource cause)
        {
            if (DownedSync.DownFast) return; // the downed rules took this damage away: nothing hurt
            // (integration) the same for wp6's grace after a revive / a co-op death: its prefix holds off every named cause
            if (DownedSync.GraceFast && DownedSync.GuardCached && cause != DamageSource.Unspecified) return;
            byte c = CauseOf(cause);
            if (c == 0) return;
            // sudden damage only: a struggle takes small slices (it has its own cries), the cold and hunger take less still
            if (hp < (c == HurtOther ? 5f : 1.5f)) return;
            QueueHurt(c, Bucket(hp));
        }

        /// <summary>
        /// Noted here, sent from the next tick: the damage hooks run inside the game's (and other modules') code, where no
        /// message should be written, and every loss of one frame becomes one cry (the worst of them).
        /// </summary>
        private static void QueueHurt(byte cause, byte bucket)
        {
            if (!_hurtPending || bucket > _hurtBucket) { _hurtCause = cause; _hurtBucket = bucket; }
            _hurtPending = true;
        }

        private static void TickHurt()
        {
            if (!_hurtPending) return;
            _hurtPending = false;
            if (!Active() || _inStruggle) return; // in a struggle the friends already hear the cries of it
            try { var dn = _mod.Downed; if (dn != null && dn.LocalDowned) return; } catch { } // on the ground nothing hurts any more
            LocalHurt(_hurtCause, _hurtBucket, false);
        }

        internal static string LocalHurt(byte cause, byte bucket, bool force)
        {
            try
            {
                if (_net == null) return "not installed";
                if (force ? !_net.IsConnected : !Active()) return "not in a shared world";
                float now = Time.realtimeSinceStartup;
                if (!force && now - _hurtSentAt < HurtGap) { Throttled++; return "too soon after the last one"; }
                _hurtSentAt = now;
                var w = _net.Begin(Msg.FxHurt);
                w.Put(_net.LocalId); w.Put(cause); w.Put(bucket); w.Put(CoopMod.CurrentScene() ?? "");
                _net.Send(w, DeliveryMethod.ReliableUnordered);
                Sent++; HurtsSent++;
                LastSent = $"hurt ({CauseName(cause)}, {bucket})";
                return "sent " + LastSent;
            }
            catch (Exception e) { Problem("send hurt", e); return "error: " + e.Message; }
        }

        private static void OnHurt(byte id, byte cause, byte bucket, string scene)
        {
            Received++; HurtsHeard++;
            LastGot = $"player {id} hurt ({CauseName(cause)}, {bucket}) in {scene}";
            if (!WorldSync.InGame() || scene != CoopMod.CurrentScene()) { NotHere++; return; }
            if (!ShowOn || TooSoon(id, 100, 0.3f)) return;
            Transform root = null;
            try { root = _players.RootOf(id); } catch { }
            if (root == null) { NotHere++; return; } // not drawn here: nothing to cry from
            // our own shot already made this friend flinch when it landed (HitFeedback): only the cry is added
            bool flinch = !(cause == HurtShot && _hitFlinchAt.TryGetValue(id, out float t) && Time.realtimeSinceStartup - t < 1.5f);
            ShowHurt(id, cause, bucket, root.position + Vector3.up * 1.5f, flinch);
        }

        private static string ShowHurt(byte id, byte cause, byte bucket, Vector3 at, bool pulse)
        {
            try
            {
                if (!Listener(out var me)) return "no player";
                float dist = Vector3.Distance(me, at);
                if (dist > HurtHear) { TooFar++; return string.Format(Inv, "too far to hear ({0:0} m)", dist); }
                string list; string[] names;
                switch (cause)
                {
                    case HurtFall: list = bucket >= 3 ? "hurt.fall3" : bucket == 2 ? "hurt.fall2" : "hurt.fall1"; names = bucket >= 3 ? FallSounds3 : bucket == 2 ? FallSounds2 : FallSounds1; break;
                    case HurtBurn: list = "hurt.burn"; names = BurnSounds; break;
                    case HurtElectric: list = "hurt.electric"; names = ElectricSounds; break;
                    default: list = bucket >= 3 ? "hurt.hard" : "hurt"; names = bucket >= 3 ? CryHardSounds : CrySounds; break;
                }
                uint played = PlayFirst(list, Key(KVo, id), at, names);
                if (pulse) { try { FigureEvents.Pulse(id, FigureEvents.Flinch); } catch { } }
                return string.Format(Inv, "player {0} hurt ({1}, {2}) at {3:0} m: sound {4}", id, CauseName(cause), bucket, dist,
                    played != 0 ? (_worksName.TryGetValue(list, out var n) ? n : "played") : "NOT played");
            }
            catch (Exception e) { Problem("show hurt", e); return "error: " + e.Message; }
        }

        // ---- friendly fire: the hit felt on both sides (called by FriendlyFire) ----

        /// <summary>The shooter's side: the bullet or arrow is heard landing on the friend, who flinches at once.</summary>
        internal static void HitFeedback(byte target, Vector3 hitPoint, Vector3 feet, byte ffWeapon)
        {
            try
            {
                if (!Finite(hitPoint)) hitPoint = feet + Vector3.up * 1.2f;
                bool arrow = ffWeapon == FriendlyFire.Arrow;
                string key = Key(KHit, target);
                try { var em = GameSound.Emitter(key, hitPoint); if (em != null) GameSound.Surface("Flesh", em); } catch { }
                uint played = 0;
                if (!arrow)
                {
                    // the gun in the hands names the impact the game itself plays for its bullets
                    string own = null;
                    try { var pm = GameManager.GetPlayerManagerComponent(); var gi = pm != null ? pm.m_ItemInHands : null; var g = gi != null ? gi.m_GunItem : null; if (g != null) own = g.m_ImpactAudio; } catch { }
                    if (SafeEvent(own)) played = PlayNamed("hit.bullet", own, key, hitPoint);
                }
                if (played == 0) PlayFirst(arrow ? "hit.arrow" : "hit.bullet", key, hitPoint, arrow ? ArrowHitSounds : BulletHitSounds);
                _hitFlinchAt[target] = Time.realtimeSinceStartup;
                FigureEvents.Pulse(target, FigureEvents.Flinch);
            }
            catch (Exception e) { Problem("hit feedback", e); }
        }

        /// <summary>The friend's side: the screen pulses with pain (the mod gives this damage, not an animal the game knows), and the others hear the cry.</summary>
        internal static void LocalHit(float dmgPercent)
        {
            try { var fx = GameManager.GetCameraEffects(); if (fx != null) fx.PainPulse(1f); }
            catch (Exception e) { Problem("pain pulse", e); }
            try { if (Listener(out var me)) PlayFirst("hit.me", "fx:hit:me", me + Vector3.up * 1.2f, MeHitSounds); } catch { }
            QueueHurt(HurtShot, Bucket(dmgPercent)); // the damage hook has usually noted it already: the two become one cry
        }

        // =====================================================================================================
        // messages
        // =====================================================================================================

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.FxShot && msg != Msg.FxStruggle && msg != Msg.FxHurt && msg != Msg.FxFlare) return;
            try
            {
                bool host = _net.Mode == NetMode.Host;
                bool apply = !Network.RelayOnly;
                switch (msg)
                {
                    case Msg.FxShot:
                    {
                        byte id = r.GetByte(), weapon = r.GetByte(), flags = r.GetByte(); string scene = r.GetString();
                        var o = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        var d = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        byte flareNo = 0; float speed = 0f;
                        if (r.AvailableBytes >= 5) { flareNo = r.GetByte(); speed = r.GetFloat(); }
                        if (host)
                        {
                            id = from; // a client speaks only for itself
                            var w = _net.Begin(Msg.FxShot);
                            w.Put(id); w.Put(weapon); w.Put(flags); w.Put(scene);
                            w.Put(o.x); w.Put(o.y); w.Put(o.z); w.Put(d.x); w.Put(d.y); w.Put(d.z); w.Put(flareNo); w.Put(speed);
                            _net.Send(w, DeliveryMethod.ReliableUnordered, id);
                        }
                        if (id == _net.LocalId || !apply) return; // never a second copy for the shooter
                        OnShot(id, weapon, flags, scene, o, d, flareNo, speed);
                        break;
                    }
                    case Msg.FxStruggle:
                    {
                        byte id = r.GetByte(), no = r.GetByte(), what = r.GetByte(), animal = r.GetByte(), ended = r.GetByte(); string scene = r.GetString();
                        var p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        string sound = r.AvailableBytes >= 2 ? r.GetString() : "";
                        if (host)
                        {
                            id = from;
                            var w = _net.Begin(Msg.FxStruggle);
                            w.Put(id); w.Put(no); w.Put(what); w.Put(animal); w.Put(ended); w.Put(scene); w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(sound ?? "");
                            _net.Send(w, what == StruggleGoing ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered, id);
                        }
                        if (id == _net.LocalId || !apply) return;
                        OnStruggle(id, no, what, animal, ended, scene, p, sound);
                        break;
                    }
                    case Msg.FxHurt:
                    {
                        byte id = r.GetByte(), cause = r.GetByte(), bucket = r.GetByte(); string scene = r.GetString();
                        if (host)
                        {
                            id = from;
                            var w = _net.Begin(Msg.FxHurt);
                            w.Put(id); w.Put(cause); w.Put(bucket); w.Put(scene);
                            _net.Send(w, DeliveryMethod.ReliableUnordered, id);
                        }
                        if (id == _net.LocalId || !apply) return;
                        OnHurt(id, cause, bucket, scene);
                        break;
                    }
                    case Msg.FxFlare:
                    {
                        byte id = r.GetByte(), no = r.GetByte(), state = r.GetByte(); string scene = r.GetString();
                        var p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        if (host)
                        {
                            id = from;
                            var w = _net.Begin(Msg.FxFlare);
                            w.Put(id); w.Put(no); w.Put(state); w.Put(scene); w.Put(p.x); w.Put(p.y); w.Put(p.z);
                            _net.Send(w, state == FlareFlying ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered, id);
                        }
                        if (id == _net.LocalId || !apply) return;
                        OnFlare(id, no, state, scene, p);
                        break;
                    }
                }
            }
            catch (Exception e) { Problem("message " + msg, e); }
        }

        // =====================================================================================================
        // every frame
        // =====================================================================================================

        private static string _scene; private static float _lastTick;

        private static void Tick(string scene)
        {
            if (_net == null) return;
            float now = Time.realtimeSinceStartup;
            float dt = Mathf.Clamp(now - _lastTick, 0f, 0.1f);
            _lastTick = now;
            if (scene != _scene)
            {
                // another scene (or the menu): nothing of the old one may go on sounding or glowing
                _scene = scene;
                StopEverything(scene == null ? "left the game" : "scene change");
            }
            try { TickFlashes(now); } catch (Exception e) { Problem("flash tick", e); }
            if (_flares.Count > 0) TickFlares(now, dt, scene);
            if (_net.Mode != NetMode.Off && scene != null) { try { TickStruggleSignals(now, scene); } catch (Exception e) { Problem("struggle signals", e); } }
            try { TickStruggles(now); } catch (Exception e) { Problem("struggle tick", e); }
            if (_checkQueue.Count > 0 || _checkStopAt > 0f) { try { TickSoundCheck(now); } catch (Exception e) { Problem("sound check", e); } }
            if (_net.Mode == NetMode.Off) { ResetLocal(); return; }
            try { TickMyStruggle(now, scene); } catch (Exception e) { Problem("my struggle", e); }
            try { TickHurt(); } catch (Exception e) { Problem("hurt", e); }
            if (_myFlares.Count > 0) { try { TickMyFlares(now, scene); } catch (Exception e) { Problem("my flares", e); } }
        }

        /// <summary>Stop every sound and light of this module that lasts (friends' struggles, flare rounds, flashes, the sound check).</summary>
        internal static void StopEverything(string why)
        {
            try
            {
                _ids.Clear();
                foreach (var k in _struggles.Keys) _ids.Add(k);
                for (int i = 0; i < _ids.Count; i++) EndStruggle(_ids[i], why, false);
                for (int i = _flares.Count - 1; i >= 0; i--) RemoveFlare(i);
                foreach (var f in _flashes.Values) { try { if (f.Light != null) { f.Light.intensity = 0f; f.Light.enabled = false; } } catch { } f.On = false; }
                _flashesOn = 0;
                _myFlares.Clear();
                if (_checkQueue.Count > 0 || _checkStopAt > 0f || _checkIds.Count > 0) { _checkQueue.Clear(); _checkStopAt = 0f; StopOn("fx:check", _checkIds); }
            }
            catch (Exception e) { Problem("stop everything", e); }
        }

        /// <summary>A friend left: their struggle stops, their flares burn out on our clock, and their id may come back as a new player.</summary>
        private static void ForgetFriend(byte id)
        {
            EndStruggle(id, "left", false);
            _endedNo.Remove(id); _waitActOff.Remove(id); _hitFlinchAt.Remove(id);
            foreach (var f in _flares) if (f.Id == id) f.Reported = false;
            var gone = new List<int>();
            foreach (var k in _flareDone.Keys) if ((k >> 8) == id) gone.Add(k);
            foreach (var k in gone) _flareDone.Remove(k);
        }

        // =====================================================================================================
        // test commands and state
        // =====================================================================================================

        private static readonly Queue<string> _checkQueue = new();
        private static readonly List<uint> _checkIds = new();
        private static float _checkNext, _checkStopAt; private static int _checkOk, _checkBad; private static string _checkMissing = "";

        private static void TickSoundCheck(float now)
        {
            if (_checkStopAt > 0f && now >= _checkStopAt) { _checkStopAt = 0f; StopOn("fx:check", _checkIds); }
            if (_checkQueue.Count == 0 || now < _checkNext) return;
            _checkNext = now + 1.2f;
            StopOn("fx:check", _checkIds); // the one before (a loop would go on)
            string name = _checkQueue.Dequeue();
            uint id = GameSound.PlayAt("fx:check", name, Ahead(4f, 1.4f));
            if (id != 0) { _checkOk++; _checkIds.Add(id); } else { _checkBad++; _checkMissing += " " + name; }
            CoopMod.Log($"Effects: sound check {name}: {(id != 0 ? "plays" : "DOES NOT PLAY")}");
            if (_checkQueue.Count == 0)
            {
                CoopMod.Log($"Effects: sound check done: {_checkOk} play, {_checkBad} do not" + (_checkBad > 0 ? " (" + _checkMissing.Trim() + ")" : ""));
                _checkStopAt = now + 2.5f;
            }
        }

        /// <summary>A point dist metres in front of the local player, up metres above their feet.</summary>
        private static Vector3 Ahead(float dist, float up)
        {
            Vector3 p = default, fwd = Vector3.forward;
            try
            {
                var t = GameManager.GetPlayerTransform();
                if (t != null) { p = t.position; fwd = t.forward; }
                var cam = GameManager.GetMainCamera();
                if (cam != null) fwd = cam.transform.forward;
            }
            catch { }
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward; else fwd.Normalize();
            return p + fwd * dist + Vector3.up * up;
        }

        private static byte TestFriend() { try { return _players != null && _players.PreviewOn ? RemotePlayers.PreviewId : TestId; } catch { return TestId; } }
        private static bool TryF(string s, out float f) => float.TryParse(s, NumberStyles.Float, Inv, out f);
        private static bool Has(string[] a, string word) { foreach (var s in a) if (string.Equals(s, word, StringComparison.OrdinalIgnoreCase)) return true; return false; }

        private static byte CauseFromWord(string s) => (s ?? "").ToLowerInvariant() switch
        {
            "animal" or "wolf" or "bear" or "attack" => HurtAnimal, "fall" => HurtFall, "shot" or "bullet" => HurtShot, "burn" => HurtBurn, "electric" => HurtElectric, _ => HurtOther,
        };

        private static byte FfWeaponFromWord(string s) => (s ?? "").ToLowerInvariant() switch
        {
            "revolver" or "pistol" => FriendlyFire.Revolver, "flare" or "flaregun" => FriendlyFire.Flare, "arrow" or "bow" => FriendlyFire.Arrow, "shotgun" => FriendlyFire.Shotgun, _ => FriendlyFire.Rifle,
        };

        private static TestHarness.Res Command(string[] a)
        {
            try
            {
                string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "state";
                if (sub == "state") return TestHarness.Ok(StateLine());
                if (sub == "stop") { StopEverything("test"); return TestHarness.Ok("every lasting sound and light of the effects stopped"); }
                if (sub == "evt") return EvtCommand(a);
                if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                switch (sub)
                {
                    case "shot":
                    {
                        // fx shot <rifle|revolver|flaregun|shotgun|bow|stone|spear|noisemaker|thrown> [dist=6] [noanimals]: as if a friend fired from dist m ahead
                        byte w = WeaponFromWord(a.Length > 1 ? a[1] : "rifle");
                        if (w == WeaponArg.None) return TestHarness.Fail("which weapon? rifle, revolver, flaregun, shotgun, bow, stone, spear, noisemaker, thrown");
                        if (!ShowOn) return TestHarness.Fail("friends' effects are switched off on this game (setting ArkadasEfektleri)");
                        float dist = a.Length > 2 && TryF(a[2], out var d) ? Mathf.Clamp(d, 1f, 3000f) : 6f;
                        Vector3 at = Ahead(dist, 1.4f);
                        Listener(out var me);
                        // the pretend friend faces us and fires a little past us (to the right, slightly up)
                        Vector3 dir = (me + Vector3.up * 1.4f - at); dir.y = 0f;
                        if (dir.sqrMagnitude < 1e-4f) dir = Vector3.forward; else dir.Normalize();
                        dir = (Quaternion.Euler(0f, 25f, 0f) * dir + Vector3.up * 0.25f).normalized;
                        byte id = TestFriend();
                        string res = ShowShot(id, w, 0, at, dir, false);
                        bool animals = !Has(a, "noanimals");
                        if (animals) { ShotsRaised++; CoopEvents.RaiseRemoteShot(id, at, dir, w); }
                        if (w == WeaponArg.FlareGun) { if (++_flareNo == 0) _flareNo = 1; StartFlare(id, _flareNo, CoopMod.CurrentScene() ?? "", at + dir * 0.8f, dir, 0f, true, false); }
                        res += animals ? ", animals told (shooter " + id + ")" : "";
                        return res.Contains("NOT played") || res.StartsWith("error") || res.StartsWith("too far") || res.StartsWith("no ") ? TestHarness.Fail(res) : TestHarness.Ok(res + (w == WeaponArg.FlareGun ? ", a flare round flies" : ""));
                    }
                    case "struggle":
                    {
                        // fx struggle start <wolf|bear|moose|cougar> [dist=4] [seconds=20] | fx struggle end: a pretend friend's struggle, heard here
                        string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        byte id = TestFriend();
                        if (what == "end" || what == "stop")
                        {
                            byte who = _struggles.TryGetValue(RemotePlayers.PreviewId, out var ps0) && ps0.Test ? RemotePlayers.PreviewId : TestId;
                            if (!_struggles.TryGetValue(who, out var ts) || !ts.Test) return TestHarness.Fail("no test struggle is going on");
                            EndStruggle(who, "test end", false);
                            return TestHarness.Later(0.5f, () => TestHarness.Ok($"struggle sounds stopped; {StateLine()}"));
                        }
                        if (what != "start" && what != "begin") return TestHarness.Fail("fx struggle start <wolf|bear|moose|cougar> [dist] [seconds] | fx struggle end");
                        if (!ShowOn) return TestHarness.Fail("friends' effects are switched off on this game (setting ArkadasEfektleri)");
                        byte animal = AnimalFromWord(a.Length > 2 ? a[2] : "wolf");
                        float dist = a.Length > 3 && TryF(a[3], out var d) ? Mathf.Clamp(d, 1f, 60f) : 4f;
                        float secs = a.Length > 4 && TryF(a[4], out var sv) ? Mathf.Clamp(sv, 2f, 80f) : 20f;
                        if (_struggles.TryGetValue(id, out var old) && !old.Test) return TestHarness.Fail($"player {id} is in a real struggle here");
                        EndStruggle(id, "test restart", false);
                        BeginStruggle(id, 0, animal, "", Ahead(dist, 0f), true, 0f, secs);
                        return TestHarness.Later(1.0f, () =>
                        {
                            bool on = _struggles.TryGetValue(id, out var s) && s.Sounding;
                            string list = "struggle." + AnimalName(animal);
                            string snd = _worksName.TryGetValue(list, out var n) ? n : "none";
                            return on && snd != "none" ? TestHarness.Ok($"a {AnimalName(animal)} struggle sounds {dist.ToString("0.#", Inv)} m ahead ({snd}); it stops by itself after {secs.ToString("0", Inv)} s or with 'fx struggle end'")
                                : TestHarness.Fail($"the struggle sound did not start (sounding={on}, sound={snd})");
                        });
                    }
                    case "hurt":
                    {
                        // fx hurt [animal|fall|shot|burn|electric|other] [1-3] [dist=4]: a pretend friend cries out
                        if (!ShowOn) return TestHarness.Fail("friends' effects are switched off on this game (setting ArkadasEfektleri)");
                        byte cause = CauseFromWord(a.Length > 1 ? a[1] : "animal");
                        byte bucket = a.Length > 2 && byte.TryParse(a[2], out var b) ? (byte)Mathf.Clamp(b, 1, 3) : (byte)2;
                        float dist = a.Length > 3 && TryF(a[3], out var d) ? Mathf.Clamp(d, 1f, 200f) : 4f;
                        string res = ShowHurt(TestFriend(), cause, bucket, Ahead(dist, 1.5f), TestFriend() == RemotePlayers.PreviewId);
                        return res.Contains("NOT played") || res.StartsWith("error") || res.StartsWith("too far") || res.StartsWith("no ") ? TestHarness.Fail(res) : TestHarness.Ok(res);
                    }
                    case "bang":
                    {
                        // fx bang [dist=15]: a pretend friend's noise maker goes off dist m ahead
                        if (!ShowOn) return TestHarness.Fail("friends' effects are switched off on this game (setting ArkadasEfektleri)");
                        float dist = a.Length > 1 && TryF(a[1], out var d) ? Mathf.Clamp(d, 1f, 400f) : 15f;
                        string res = ShowBang(TestFriend(), Ahead(dist, 0.2f));
                        return res.Contains("NOT played") || res.StartsWith("error") || res.StartsWith("too far") || res.StartsWith("no ") ? TestHarness.Fail(res) : TestHarness.Ok(res);
                    }
                    case "hit":
                    {
                        // fx hit: what being shot by a friend feels like here (no damage)
                        LocalHit(0f);
                        return TestHarness.Ok("pain pulse and impact sound played here" + (Active() ? "; friends are told (hurt, shot)" : ""));
                    }
                    case "ff":
                    {
                        // fx ff <rifle|revolver|flare|arrow|shotgun> [aim]: friendly fire as if this player's weapon fired now (aim: at the nearest friend's chest)
                        var ff = FriendlyFire.Instance;
                        if (ff == null) return TestHarness.Fail("no friendly fire module");
                        byte wb = FfWeaponFromWord(a.Length > 1 ? a[1] : "rifle");
                        if (Has(a, "aim"))
                        {
                            var bodies = _players.Bodies(CoopMod.CurrentScene() ?? "");
                            if (bodies.Count == 0) return TestHarness.Fail("no friend in this scene to aim at");
                            var cam0 = GameManager.GetMainCamera();
                            if (cam0 == null) return TestHarness.Fail("no camera");
                            var to = bodies[0].Pos + Vector3.up * 1.1f - cam0.transform.position;
                            float yaw = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg, pitch = -Mathf.Atan2(to.y, new Vector2(to.x, to.z).magnitude) * Mathf.Rad2Deg;
                            GameManager.GetVpFPSCamera().SetAngle(yaw, pitch);
                            return TestHarness.Later(0.4f, () => { string r1 = ff.Shot(wb); return r1.StartsWith("hit") ? TestHarness.Ok(r1) : TestHarness.Fail(r1); });
                        }
                        string r0 = ff.Shot(wb);
                        return r0.StartsWith("hit") ? TestHarness.Ok(r0) : TestHarness.Fail(r0);
                    }
                    case "sound":
                    {
                        // fx sound <EVENT_NAME> [dist=4]: play one game sound event ahead (stopped after 8 s if it is a loop)
                        if (a.Length < 2) return TestHarness.Fail("fx sound <EVENT_NAME> [dist]");
                        float dist = a.Length > 2 && TryF(a[2], out var d) ? Mathf.Clamp(d, 0f, 2000f) : 4f;
                        StopOn("fx:check", _checkIds);
                        uint id = GameSound.PlayAt("fx:check", a[1], Ahead(dist, 1.4f));
                        if (id != 0) { _checkIds.Add(id); _checkStopAt = Time.realtimeSinceStartup + 8f; }
                        return id != 0 ? TestHarness.Ok($"{a[1]} plays {dist.ToString("0.#", Inv)} m ahead (stopped after 8 s if it is a loop)") : TestHarness.Fail($"{a[1]} does not play");
                    }
                    case "sounds":
                    {
                        // fx sounds: every event name the effects may use, one after the other (1.2 s apart); the result is in the log and the state
                        _checkQueue.Clear(); _checkOk = 0; _checkBad = 0; _checkMissing = ""; _checkStopAt = 0f;
                        var all = AllSoundNames();
                        foreach (var n in all) _checkQueue.Enqueue(n);
                        _checkNext = 0f;
                        float wait = all.Count * 1.2f + 1f;
                        return TestHarness.Later(wait, () => _checkBad == 0 ? TestHarness.Ok($"all {_checkOk} sound events play") : TestHarness.Fail($"{_checkOk} play, {_checkBad} do not: {_checkMissing.Trim()}"));
                    }
                    case "send":
                    {
                        // fx send shot <weapon> | fx send bang [dist] | fx send struggle start <animal> [seconds] | fx send struggle end | fx send hurt [cause] [1-3]: real messages, as if this player did it
                        if (!_net.IsConnected) return TestHarness.Fail("not connected");
                        string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        if (what == "shot")
                        {
                            byte w = WeaponFromWord(a.Length > 2 ? a[2] : "rifle");
                            if (w == WeaponArg.None) return TestHarness.Fail("which weapon?");
                            string res = LocalShot(w, 0, null, true);
                            return res.StartsWith("sent") ? TestHarness.Ok(res) : TestHarness.Fail(res);
                        }
                        if (what == "struggle")
                        {
                            string how = a.Length > 2 ? a[2].ToLowerInvariant() : "";
                            if (how == "end" || how == "stop")
                            {
                                if (_fakeAnimal == 0) return TestHarness.Fail("no test struggle was sent");
                                _fakeUntil = 0f;
                                return TestHarness.Until(2f, () => !_inStruggle, ok => ok ? TestHarness.Ok("struggle over sent: " + LastStruggle) : TestHarness.Fail("the struggle did not end"));
                            }
                            if (how != "start" && how != "begin") return TestHarness.Fail("fx send struggle start <animal> [seconds=20] | fx send struggle end");
                            if (_inStruggle) return TestHarness.Fail("a struggle is already going on");
                            _fakeAnimal = AnimalFromWord(a.Length > 3 ? a[3] : "wolf");
                            float secs = a.Length > 4 && TryF(a[4], out var sv) ? Mathf.Clamp(sv, 1f, 80f) : 20f;
                            _fakeUntil = Time.realtimeSinceStartup + secs;
                            byte fa = _fakeAnimal;
                            return TestHarness.Until(2f, () => _inStruggle, ok => ok ? TestHarness.Ok($"struggle with a {AnimalName(fa)} sent; it ends after {secs.ToString("0", Inv)} s or with 'fx send struggle end'") : TestHarness.Fail("the struggle did not start (not in a game?)"));
                        }
                        if (what == "bang")
                        {
                            string res = SendBang(Ahead(a.Length > 2 && TryF(a[2], out var bd) ? Mathf.Clamp(bd, 1f, 300f) : 15f, 0.2f), true);
                            return res.StartsWith("sent") ? TestHarness.Ok(res) : TestHarness.Fail(res);
                        }
                        if (what == "hurt")
                        {
                            byte cause = CauseFromWord(a.Length > 2 ? a[2] : "animal");
                            byte bucket = a.Length > 3 && byte.TryParse(a[3], out var b) ? (byte)Mathf.Clamp(b, 1, 3) : (byte)2;
                            string res = LocalHurt(cause, bucket, true);
                            return res.StartsWith("sent") ? TestHarness.Ok(res) : TestHarness.Fail(res);
                        }
                        return TestHarness.Fail("fx send shot <weapon> | fx send bang [dist] | fx send struggle start <animal> [seconds] | fx send struggle end | fx send hurt [cause] [1-3]");
                    }
                }
                return TestHarness.Fail("fx state|shot|bang|struggle|hurt|hit|ff|send|sound|sounds|evt|stop");
            }
            catch (Exception e) { return TestHarness.Fail("error: " + e.Message); }
        }

        /// <summary>
        /// fx evt: every sound list with what plays for it now. fx evt &lt;list&gt;: that one. fx evt &lt;list&gt; A|B: use these
        /// events for it ("none" = silent, "-" = the mod's own again); kept in the setting EfektSesleri.
        /// </summary>
        private static TestHarness.Res EvtCommand(string[] a)
        {
            var lists = AllLists();
            if (a.Length < 2)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var (l, n) in lists) sb.Append(l).Append('=').Append(string.Join("|", Names(l, n))).Append(" [").Append(_worksName.TryGetValue(l, out var w) ? w : "-").Append("] ");
                return TestHarness.Ok(sb.ToString().TrimEnd());
            }
            string list = a[1].ToLowerInvariant();
            string[] defaults = null;
            foreach (var (l, n) in lists) if (l == list) { defaults = n; break; }
            if (defaults == null) return TestHarness.Fail("no such list: " + list + " (fx evt shows them)");
            if (a.Length >= 3)
            {
                string v = a[2].Trim();
                if (v == "-") _overrides.Remove(list);
                else if (v.Equals("none", StringComparison.OrdinalIgnoreCase)) _overrides[list] = Array.Empty<string>();
                else
                {
                    var names = new List<string>();
                    foreach (var s in v.Split('|', ',')) { var t = s.Trim(); if (t.Length > 0) names.Add(t.ToUpperInvariant()); }
                    _overrides[list] = names.ToArray();
                }
                _works.Remove(list); _worksName.Remove(list); _retryAt.Remove(list); _owned = null;
                try { if (_soundSetting != null) _soundSetting.Value = _overrides.Count == 0 ? "" : OverridesText(); } catch { }
                CoopMod.Log("Effects: sound list " + list + " set by a test: " + string.Join("|", Names(list, defaults)));
            }
            return TestHarness.Ok($"{list}={string.Join("|", Names(list, defaults))}{(_overrides.ContainsKey(list) ? " (own choice)" : " (default)")} plays={(_worksName.TryGetValue(list, out var x) ? x : "-")}");
        }

        internal static string StateLine()
        {
            var ff = FriendlyFire.Instance;
            return $"hooks={_hooksOk}/{_hooksAll}{(_hooksMissing.Length > 0 ? " missing:" + _hooksMissing.Trim().Replace(' ', ',') : "")} show={(ShowOn ? "on" : "off")} sound_lists_changed={_overrides.Count}"
                 + $" sent={Sent} received={Received} played={Played} failed={Failed} throttled={Throttled} not_here={NotHere} too_far={TooFar} errors={Errors} shots_raised={ShotsRaised}"
                 + $" struggle_now={(_inStruggle ? AnimalName(_myAnimal) : "no")} struggles_sent={StrugglesSent} struggles_heard={StrugglesHeard} struggles_sounding={_struggles.Count} struggles_stopped={StrugglesStopped}"
                 + $" hurts_sent={HurtsSent} hurts_heard={HurtsHeard} bangs_heard={BangsHeard} flares_shown={FlaresShown} flares_now={_flares.Count} my_flares={_myFlares.Count} ff_doubles={(ff != null ? ff.Doubles : 0)}"
                 + $" last_sent=[{LastSent}] last_got=[{LastGot}] last_sound={LastSound} last_struggle=[{LastStruggle}] last_stop=[{LastStop}] last_error=[{LastError}]";
        }

        /// <summary>Which event plays for which effect (as found so far), and the result of the last "fx sounds".</summary>
        internal static string SoundLine()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _worksName) { if (sb.Length > 0) sb.Append(' '); sb.Append(kv.Key).Append('=').Append(kv.Value); }
            if (sb.Length == 0) sb.Append("nothing played yet");
            if (_checkOk + _checkBad > 0) sb.Append($" check: {_checkOk} play, {_checkBad} do not{(_checkBad > 0 ? " (" + _checkMissing.Trim() + ")" : "")}");
            if (_overrides.Count > 0) sb.Append(" setting: ").Append(OverridesText());
            return sb.ToString();
        }
    }

    /// <summary>The game hooks of the effects (and of the friendly fire). Applied by hand in EffectSync.ApplyHooks; each is cheap and never throws.</summary>
    internal static class EffectHooks
    {
        private static bool _saidGun, _saidBow, _saidThrow, _saidHealth;
        private static GearItem _thrown;

        internal static void GunFired(GunItem __instance, GameObject __0)
        {
            if (EffectSync.Off) return;
            try
            {
                // only this player's own gun (an animal-held or remote one never fires through here, but be sure)
                var pm = GameManager.GetPlayerManagerComponent();
                var held = pm != null ? pm.m_ItemInHands : null;
                if (held == null || held.m_GunItem == null || held.m_GunItem.Pointer != __instance.Pointer) return;
                if (EffectSync.IsCamera(__instance)) return; // a photo is not a shot
                try { FriendlyFire.Instance?.Shot(FriendlyFire.KindOf(__instance)); }
                catch (Exception e) { if (!_saidGun) { _saidGun = true; CoopMod.Log("Friendly fire (gun): " + e.Message); } }
                EffectSync.LocalShot(EffectSync.WeaponOfGun(__instance), 0, __0);
            }
            catch (Exception e) { if (!_saidGun) { _saidGun = true; CoopMod.Log("Effects (gun hook): " + e.Message); } }
        }

        internal static void BowShot(BowItem __instance)
        {
            if (EffectSync.Off) return;
            try
            {
                try { FriendlyFire.Instance?.Shot(FriendlyFire.Arrow); }
                catch (Exception e) { if (!_saidBow) { _saidBow = true; CoopMod.Log("Friendly fire (bow): " + e.Message); } }
                byte flags = 0;
                try { if (__instance != null && __instance.gameObject.name.IndexOf("Manufactured", StringComparison.OrdinalIgnoreCase) >= 0) flags = EffectSync.FlagManufactured; } catch { }
                EffectSync.LocalShot(WeaponArg.Bow, flags, null);
            }
            catch (Exception e) { if (!_saidBow) { _saidBow = true; CoopMod.Log("Effects (bow hook): " + e.Message); } }
        }

        // what leaves the hand is read before the game lets go of it (afterwards the field may be empty)
        internal static void ThrowBefore(PlayerManager __instance)
        {
            if (EffectSync.Off) return;
            try { _thrown = __instance.m_ThrownItem; if (_thrown == null) _thrown = __instance.m_ItemInHands; }
            catch { _thrown = null; }
        }

        internal static void ThrowAfter()
        {
            if (EffectSync.Off) { _thrown = null; return; }
            try
            {
                byte kind = EffectSync.ThrowKind(_thrown); _thrown = null;
                if (kind == WeaponArg.NoiseMaker) EffectSync.NoiseMakerThrown();
                EffectSync.LocalShot(kind, 0, null);
            }
            catch (Exception e) { _thrown = null; if (!_saidThrow) { _saidThrow = true; CoopMod.Log("Effects (throw hook): " + e.Message); } }
        }

        internal static void NoiseMakerWentOff(NoiseMakerItem __instance)
        {
            if (EffectSync.Off) return;
            try { if (__instance != null) EffectSync.LocalNoiseMakerWentOff(__instance); }
            catch (Exception e) { if (!_saidThrow) { _saidThrow = true; CoopMod.Log("Effects (noise maker hook): " + e.Message); } }
        }

        internal static void StruggleRevolver()
        {
            if (EffectSync.Off) return;
            try { EffectSync.LocalShot(WeaponArg.Revolver, 0, null); } catch { }
        }

        internal static void Health(float __0, DamageSource __1)
        {
            if (__0 >= 0f || EffectSync.Off) return; // most calls: nothing lost, or no co-op
            try { EffectSync.LocalDamage(-__0, __1); }
            catch (Exception e) { if (!_saidHealth) { _saidHealth = true; CoopMod.Log("Effects (damage hook): " + e.Message); } }
        }
    }
}
