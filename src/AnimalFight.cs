using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// 0.15, "animals in the fight" (the second half of AnimalSync): every player sees the same animal do the same thing.
    ///   - Show: a puppet used to walk after its owner's animal only; whatever that animal did (stalk, charge, hold its
    ///     ground, struggle with a player, feed, sleep) the puppet stood or ran with its everyday animation, in silence.
    ///     Now the owner's mode goes into the puppet's animator (the game's own "AiState" number, once it is known to be
    ///     the AI mode on this game version), the struggle / passing attack / howl / stun triggers are fired when the
    ///     owner's animal enters those modes, and the mode's own sounds (growl, chase, feeding ...) play at the puppet.
    ///     In a struggle the puppet stays where its owner has the animal, facing the same way; where no animation comes,
    ///     it lunges in place instead. The setting HayvanDovusAnimasyonu off keeps only the lunge and the sounds.
    ///   - Guards: a struggle animation carries the game's reactions for the player it is made for (attaching the camera,
    ///     the bite, the mauled player's cries). On a puppet those would reach the player of this game, so they are
    ///     stopped for puppets: animation events are off while it shows a fight, and the game's handlers skip puppets.
    ///   - Reactions: animals this game runs hear a friend's gunshot the game's own way (CoopEvents.RemoteShot, wp2), and
    ///     a predator going for this game's player turns away from a friend's lit torch or flare.
    ///   - The animal a player struggles with is reported as struggling whatever mode its AI is in (bears, moose, cougars).
    ///   - Hand-overs with 3-4 players: an animal called back from one friend for another goes on to that friend at once.
    ///   - Fewer state packets: still animals are sent twice a second, only to friends in the region; "no animals" is said too.
    /// Nothing here runs outside a shared world; every call into the game is guarded and a failure is said once.
    /// </summary>
    internal sealed partial class AnimalSync
    {
        // ---- numbers ----
        private const float StruggleNearM = 3.5f;   // a struggling animal's reported spot is believed this close to its player
        private const float StillEvery = 0.5f;      // an animal that does not move or change: one state this often
        private const float PassOnWait = 6f;        // called back for another player: how long that wish stands
        private const float SoundRangeM = 90f;      // mode sounds are only played for puppets this near the local player
        private const float LightEvery = 0.3f;      // how often the torch rule looks around
        private const float LocalListEvery = 3f;    // the host is elsewhere: how often this game's own animals are listed
        private float _nextEmptySend;

        // ---- counters for the state dump ----
        internal int StatesSent, StatesSkipped, StatesEmpty, PassedOn;
        internal int Shows, ShowTriggers, ShowSounds, ShowBobs;
        internal int ShotsHeard, ShotsQuiet, ShotsElsewhere, ShotReactions, LightFled, LightBrave;
        internal string ShotLast = "-", LightLast = "-", ShowLast = "-";

        // ---- switches ----
        /// <summary>Test override of what puppets show: -1 = the setting decides, 0 = nothing (as before 0.15), 1 = lunge and sounds only, 2 = the game's animations too.</summary>
        internal static int TestShowLevel = -1;
        internal static bool ModeSounds = true, ShotReact = true, LightRule = true, GuardOn = true;
        private MelonPreferences_Entry<bool> _animSetting;
        private bool _animOn = true; private float _nextSettingRead;
        /// <summary>0 = puppets show nothing of their owner's mode, 1 = a lunge in a struggle and the mode sounds, 2 = also the game's own animations.</summary>
        internal int ShowLevel => TestShowLevel >= 0 ? TestShowLevel : (_animOn ? 2 : 1);
        // is the animator's AiState number the AI mode, as assumed? 0 not known yet, 1 yes, -1 no (nothing is written), 2 could not be read (assumed yes)
        private int _animCalib, _calibYes, _calibNo; private float _nextCalib;

        /// <summary>One line in CoopMod (under the WP10 marker): the 0.15 setting, listeners, guards, test commands and state lines.</summary>
        internal static void Install(CoopMod mod)
        {
            var me = Instance;
            if (me == null) { CoopMod.Log("Animals 0.15: the animal module is missing, nothing installed"); return; }
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop");
                if (cat != null) me._animSetting = cat.CreateEntry("HayvanDovusAnimasyonu", true, "Animals fighting a friend are shown with the game's own animations (a wolf's struggle, a charge); off = in a struggle the animal only lunges in place (switch off if your camera or controls act up while you watch a friend's struggle) / Arkadasinla bogusan hayvan oyunun kendi animasyonlariyla gosterilir (kurt bogusmasi, saldiri); kapatilirsa hayvan bogusmada sadece yerinde atilir (arkadasinin bogusmasini izlerken kameran veya kontrollerin tuhaflasirsa kapat)");
                me._animOn = me._animSetting == null || me._animSetting.Value;
            }
            catch (Exception e) { CoopMod.Log("Animals 0.15: setting HayvanDovusAnimasyonu: " + e.Message); }
            CoopEvents.RemoteShot += me.OnRemoteShot;
            EffectSync.RemoteBang += me.OnRemoteBang; // (integration) a friend's noise maker is loud when it goes off, not when it is thrown
            try { me.ApplyCatchHooks(mod.HarmonyInstance); } catch (Exception e) { CoopMod.Log("Animals 0.15: catch hooks: " + e.Message); }
            try { me.ApplyFightGuards(mod.HarmonyInstance); } catch (Exception e) { CoopMod.Log("Animals 0.15: guards: " + e.Message); }
            TestHarness.Register("animal", me.TestCommand);
            var ci = CultureInfo.InvariantCulture;
            TestHarness.AddState("animal_show", () => string.Format(ci, "level={0} calib={1} shows={2} triggers={3} sounds={4} lunges={5} held={6} guards={7}/{8} guard_stops={9} last=[{10}]",
                me.ShowLevel, me._animCalib, me.Shows, me.ShowTriggers, me.ShowSounds, me.ShowBobs, me.HeldCount(), GuardHooks, GuardHooksWanted, GuardStops, me.ShowLast));
            TestHarness.AddState("animal_react", () => string.Format(ci, "shots_heard={0} quiet={1} elsewhere={2} reactions={3} last_shot=[{4}] light_fled={5} light_brave={6} last_light=[{7}] stun_handovers={8} caught={9} catch_refused={10}",
                me.ShotsHeard, me.ShotsQuiet, me.ShotsElsewhere, me.ShotReactions, me.ShotLast, me.LightFled, me.LightBrave, me.LightLast, me.StunHandovers, me.Caught, me.CatchRefused));
            TestHarness.AddState("animal_net", () => string.Format(ci, "states_sent={0} states_skipped={1} empty_beats={2} passed_on={3} handovers={4} handover_fails={5} engage_friend={6} engage_host={7} strays_removed={8}",
                me.StatesSent, me.StatesSkipped, me.StatesEmpty, me.PassedOn, me.Handovers, me.HandoverFails, me.EngageFriend, me.EngageHost, me.StraysRemoved));
            CoopMod.Log($"Animals 0.15: friends' fights shown on puppets ({(me.ShowLevel >= 2 ? "the game's animations" : "lunge only")}), friends' shots and torches heeded, {GuardHooks} of {GuardHooksWanted} puppet guards in place");
        }

        private int HeldCount() { int n = 0; foreach (var p in _byAi.Values) if (p.Held) n++; return n; }

        // =============================== every frame (from Update) ===============================
        private float _nextLight, _nextLocalList;
        private BaseAi[] _localList;
        private readonly List<BaseAi> _run = new();
        private readonly List<(byte Id, Vector3 Pos, byte Light)> _lights = new();
        private readonly Dictionary<IntPtr, float> _lightUntil = new();

        private void FightTick()
        {
            if (_net.Mode == NetMode.Off) return;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextSettingRead) { _nextSettingRead = now + 2f; try { _animOn = _animSetting == null || _animSetting.Value; } catch { _animOn = true; } }
            if (!InShared) { _localList = null; return; }
            if (now < _nextLight) return;
            _nextLight = now + LightEvery;
            if (LightRule) LightTick(now);
        }

        // =============================== the local player's struggle partner ===============================
        private int _partnerFrame = -1; private IntPtr _partnerPtr;

        /// <summary>The animal this game's player is struggling with right now (its address), or zero. Looked up once a frame.</summary>
        private IntPtr LocalPartner()
        {
            int f = Time.frameCount;
            if (f == _partnerFrame) return _partnerPtr;
            _partnerFrame = f; _partnerPtr = IntPtr.Zero;
            try
            {
                var ps = GameManager.GetPlayerStruggleComponent();
                if (ps != null && ps.InStruggle()) { var p = ps.m_PartnerBaseAi; if (p != null) _partnerPtr = p.Pointer; }
            }
            catch { }
            return _partnerPtr;
        }

        /// <summary>
        /// The mode an animal this game runs is reported in: its own, but "struggle" while it has this game's player in a
        /// struggle, whatever its AI calls that moment (a bear's maul, a moose's or a cougar's attack). The struggle on this
        /// game is the one truth for the puppets elsewhere, and an animal in it never changes hands.
        /// </summary>
        private byte ReportedMode(BaseAi ai, AiMode m)
        {
            if (m != AiMode.Dead && m != AiMode.Struggle)
            {
                var p = LocalPartner();
                if (p != IntPtr.Zero && p == ai.Pointer) return (byte)(int)AiMode.Struggle;
            }
            return (byte)(int)m;
        }

        /// <summary>Which animal, for ActivityKind.Struggle and the struggle effects (Contracts.AnimalArg).</summary>
        internal static byte ArgOf(BaseAi ai)
        {
            try
            {
                if (ai == null) return AnimalArg.None;
                var st = ai.m_AiSubType;
                if (st == AiSubType.Wolf) return AnimalArg.Wolf;
                if (st == AiSubType.Bear) return AnimalArg.Bear;
                if (st == AiSubType.Moose) return AnimalArg.Moose;
                if (st == AiSubType.Cougar) return AnimalArg.Cougar;
            }
            catch { }
            return AnimalArg.Other;
        }

        /// <summary>
        /// For the other packages (figure pose, struggle sounds): the animal that struggles with that player as this game
        /// shows it (its body here, puppet or real), or false. Cheap enough for a few calls a second.
        /// </summary>
        internal static bool TryStruggleAnimal(byte player, out Vector3 pos, out float yaw, out byte animalArg)
        {
            pos = default; yaw = 0f; animalArg = AnimalArg.None;
            var me = Instance;
            if (me == null || me._net.Mode == NetMode.Off) return false;
            try
            {
                BaseAi ai = null;
                if (player == me._net.LocalId) { if (me._inStruggle) ai = me._strugglePartner; }
                else
                {
                    foreach (var p in me._byAi.Values)
                        if (p.Owner == player && p.Mode == (byte)(int)AiMode.Struggle && !p.Dead && p.Ai != null) { ai = p.Ai; break; }
                }
                if (ai == null) return false;
                var t = ai.transform; pos = t.position; yaw = t.eulerAngles.y; animalArg = ArgOf(ai);
                return true;
            }
            catch { return false; }
        }

        // =============================== hand-overs: on to the next player ===============================
        /// <summary>
        /// Host: an animal that was called back from one friend because another player is the one it should deal with
        /// (nearest, or noticed by its puppet there) does not wait at the host for the rules to come round again, where
        /// the host's own game could send it after the host in the meantime: it goes on to that player at once.
        /// </summary>
        private void PassOn(HostAnimal ha, float now)
        {
            byte to = ha.NextTo; ha.NextTo = 255;
            if (to == 255 || to == Protocol.HostId || now > ha.NextToUntil || !_on) return;
            if (ha.Ai == null || ha.Pup != null || ha.Pending != 0 || ha.NoHandover || ha.Pinned || Refusing(to, now)) return;
            bool cand = false;
            foreach (var c in _cands) if (c.Id == to) { cand = true; break; }
            if (!cand) return;                                   // gone, down, or in another region by now
            AiMode m; try { m = ha.Ai.GetAiMode(); } catch { return; }
            if (!CanChangeHands(m)) return;                      // it came home fleeing (or dead): it stays
            if (Offer(ha, to, $"it was called back for player {to}", false, now)) { ha.HoldUntil = now + SensedHold; PassedOn++; }
        }

        // =============================== puppets show what their owner's animal does ===============================
        /// <summary>0 = nothing to show, 1 = shown while the puppet moves too, 2 = shown only once it stands where its owner has it.</summary>
        private static byte ShowKindOf(AiMode m)
        {
            switch (m)
            {
                case AiMode.Stalking: case AiMode.Attack: case AiMode.Flee: case AiMode.HideAndSeek: case AiMode.PassingAttack: case AiMode.HoldGround:
                    return 1;
                case AiMode.Feeding: case AiMode.Sleep: case AiMode.Struggle: case AiMode.Stunned: case AiMode.ScratchingAntlers: case AiMode.Howl:
                    return 2;
                default:
                    return 0;
            }
        }

        /// <summary>Fight moments whose animations carry the game's reactions for the player they are made for: no animation events then.</summary>
        private static bool FightClip(AiMode m) => m == AiMode.Struggle || m == AiMode.PassingAttack;

        /// <summary>Every frame for a puppet, right after the game updated it (from the Update hook): cheap when there is nothing to show.</summary>
        private void Show(Puppet pup, BaseAi ai)
        {
            float now = Time.realtimeSinceStartup;
            int level = ShowLevel;
            byte m = now < pup.ForceUntil ? pup.ForceMode : pup.Mode;
            byte kind = level <= 0 ? (byte)0 : ShowKindOf((AiMode)m);
            if (kind == 0) m = 0;
            if (m != pup.ShownMode || (kind != 0 && level != pup.ShownLevel)) ShowChange(pup, ai, (AiMode)pup.ShownMode, (AiMode)m, kind, level, now);
            if (kind == 0)
            {
                if (_animCalib == 0 && now >= _nextCalib) Calibrate(ai, now);
                return;
            }
            bool near = true;
            if (kind == 2)
            {
                var p = ai.transform.position;
                float dx = p.x - pup.Target.x, dz = p.z - pup.Target.z;
                near = dx * dx + dz * dz < 2.25f;
            }
            bool struggle = m == (byte)(int)AiMode.Struggle;
            pup.Held = near && struggle;
            if (!near) { Unwrite(pup, ai); return; }             // still on its way there: it runs like any puppet
            bool anim = level >= 2;
            if (!pup.Started)
            {
                // the moment it stands where its owner has it: the animation begins (once per mode)
                pup.Started = true; pup.CheckAt = now + 0.8f;
                if (anim)
                {
                    pup.BaseHash = StateHash(ai);
                    if (FightClip((AiMode)m)) QuietEvents(pup, ai, true);
                    if (pup.Trig != 0 && HasParam(ai, pup.Trig))
                    {
                        try { ai.AnimSetTrigger(pup.Trig); ShowTriggers++; pup.Fired = true; }
                        catch (Exception e) { Once("trig", "Animal show (trigger): " + e.Message); }
                    }
                }
            }
            if (anim && _animCalib > 0)
            {
                // (every frame: the game writes this number from the puppet's own mode in its update, ours comes after it)
                try
                {
                    if (pup.AiStateId == 0) pup.AiStateId = ai.m_AnimParameter_AiState;
                    if (pup.AiOk == 0) pup.AiOk = (sbyte)(HasParam(ai, pup.AiStateId) ? 1 : -1);
                    if (pup.AiOk > 0) { ai.AnimSetInt(pup.AiStateId, m); pup.Wrote = m; }
                }
                catch (Exception e) { _animCalib = -1; CoopMod.Log("Animals: the animator's AiState cannot be written here (" + e.Message + "): puppets only get the game's triggers"); }
            }
            if (!struggle) return;
            if (anim)
            {
                // the struggle animation leans on how the fight goes (the tap bar on its owner's game): here a slow back and forth
                // (written every frame only where the animator has it: Unity complains about a missing parameter each time)
                if (pup.TapOk == 0) pup.TapOk = (sbyte)(HasParam(ai, ai.m_AnimParameter_TapMeter) ? 1 : -1);
                if (pup.TapOk > 0) { try { ai.AnimSetFloat(ai.m_AnimParameter_TapMeter, 0.5f + 0.3f * Mathf.Sin(now * 3f)); } catch { pup.TapOk = -1; } }
                if (now >= pup.CheckAt)
                {
                    // did the animator go anywhere? If not (another animal build, a missing trigger), the puppet at least lunges at
                    // the player; looked at again now and then (an animator out of sight may not have moved yet)
                    pup.CheckAt = now + 1.5f;
                    int h = StateHash(ai);
                    bool still = h == pup.BaseHash;
                    if (still && !pup.Bob) ShowBobs++;
                    pup.Bob = still;
                    if (!pup.Checked)
                    {
                        pup.Checked = true; pup.Clip = ClipName(ai);
                        Once("struggle-anim" + KindOf(ai), $"{KindOf(ai)} puppet in a struggle: animation '{pup.Clip}' ({(still ? "nothing changed: it lunges in place instead" : "its animator went into the struggle")})");
                    }
                }
            }
            else if (!pup.Bob) { pup.Bob = true; ShowBobs++; }
            if (pup.Bob)
            {
                float s = Mathf.Max(0f, Mathf.Sin((now - pup.ShowSince) * 7f)) * 0.25f, y = pup.Yaw * Mathf.Deg2Rad;
                pup.HoldOff = new Vector3(Mathf.Sin(y) * s, 0f, Mathf.Cos(y) * s);
            }
            else pup.HoldOff = Vector3.zero;
        }

        private void ShowChange(Puppet pup, BaseAi ai, AiMode from, AiMode to, byte kind, int level, float now)
        {
            // ---- out of the old mode ----
            if (from == AiMode.Struggle && pup.Fired) { try { ai.AnimSetTrigger(ai.m_AnimParameter_StruggleEnd); ShowTriggers++; } catch { } }
            StopLoop(pup);
            QuietEvents(pup, ai, false);
            pup.Fired = false; pup.Started = false; pup.Trig = 0; pup.Bob = false; pup.Checked = false; pup.Held = false; pup.HoldOff = Vector3.zero;
            pup.ShownMode = (byte)(int)to; pup.ShowKind = kind; pup.ShownLevel = level; pup.ShowSince = now;
            if (kind == 0) { Unwrite(pup, ai); return; }
            // ---- into the new one ----
            if (level >= 2)
            {
                try
                {
                    switch (to)
                    {
                        case AiMode.Struggle: pup.Trig = ai.m_AnimParameter_StruggleStart; break;
                        case AiMode.PassingAttack: pup.Trig = ai.m_AnimParameter_Trigger_PassingAttack; break;
                        case AiMode.Howl: pup.Trig = ai.m_AnimParameter_Howl_Trigger; break;
                        case AiMode.Stunned: pup.Trig = ai.m_AnimParameter_Stunned_Trigger; break;
                    }
                }
                catch { }
            }
            Shows++;
            ShowLast = $"{KindOf(ai)} {pup.Id} {from}->{to}";
            if (ModeSounds) { try { PlayModeSound(pup, ai, to); } catch (Exception e) { Once("modesound", "Animal sounds at puppets: " + e.Message); } }
        }

        /// <summary>The animator gets the puppet's own mode back (the game only writes it when it thinks it changed).</summary>
        private void Unwrite(Puppet pup, BaseAi ai)
        {
            if (pup.Wrote < 0) return;
            pup.Wrote = -1;
            try { if (pup.AiStateId != 0) ai.AnimSetInt(pup.AiStateId, (int)ai.GetAiMode()); } catch { }
        }

        /// <summary>The puppet stops showing anything (it is let go, taken over, dead or gone). Safe on a destroyed body.</summary>
        private void EndShow(Puppet pup)
        {
            StopLoop(pup);
            var ai = pup.Ai;
            if (pup.ShownMode != 0 || pup.Wrote >= 0 || pup.EventsOff)
            {
                try
                {
                    if (ai != null)
                    {
                        if (pup.Fired && pup.ShownMode == (byte)(int)AiMode.Struggle) ai.AnimSetTrigger(ai.m_AnimParameter_StruggleEnd);
                        Unwrite(pup, ai);
                    }
                }
                catch { }
            }
            // (a body that becomes a living animal again must have its animation events back)
            QuietEvents(pup, ai, false);
            pup.Held = false; pup.HoldOff = Vector3.zero; pup.Bob = false; pup.Trig = 0; pup.ForceUntil = 0f; pup.Started = false;
            pup.ShownMode = 0; pup.ShowKind = 0; pup.Fired = false; pup.Wrote = -1; pup.TapOk = 0; pup.AiOk = 0; // (its body may change: asked again)
        }

        private static void StopLoop(Puppet pup)
        {
            if (pup.LoopId == 0) return;
            GameSound.Stop(pup.LoopId, 300); pup.LoopId = 0;
        }

        /// <summary>
        /// Is the animator's "AiState" number really the AI's mode on this game version? Looked at on puppets that show
        /// nothing (their own mode, their own number), a few times; only then is anything written into it.
        /// </summary>
        private void Calibrate(BaseAi ai, float now)
        {
            _nextCalib = now + 0.2f;
            try
            {
                var an = ai.m_Animator;
                if (an == null || !an.isActiveAndEnabled || !HasParam(ai, ai.m_AnimParameter_AiState)) return;
                int have = an.GetInteger(ai.m_AnimParameter_AiState), mode = (int)ai.GetAiMode();
                if (have == mode) _calibYes++; else _calibNo++;
                if (_calibYes >= 5) { _animCalib = 1; CoopMod.Log("Animals: puppets show their owner's attack, struggle, feeding and sleep animations (the animator's AiState is the AI mode here)"); }
                else if (_calibNo >= 25)
                {
                    _animCalib = -1;
                    CoopMod.Log($"Animals: the animator's AiState is not the AI mode on this game version (it says {have} in mode {mode}): puppets only get the game's triggers (struggle, howl, stun) and lunge where nothing changes");
                }
            }
            catch (Exception e)
            {
                _animCalib = 2;
                CoopMod.Log("Animals: the animator's AiState could not be read (" + e.Message + "): written as the AI mode without the check");
            }
        }

        /// <summary>Does this animal's animator have that parameter (a trigger or the struggle's tap bar)? Asked once, before writing it.</summary>
        private static bool HasParam(BaseAi ai, int hash)
        {
            try
            {
                var an = ai.m_Animator;
                if (an == null || hash == 0) return false;
                int n = an.parameterCount;
                for (int i = 0; i < n; i++) { var p = an.GetParameter(i); if (p != null && p.nameHash == hash) return true; }
            }
            catch { }
            return false;
        }

        private static int StateHash(BaseAi ai)
        {
            try { var an = ai.m_Animator; return an != null ? an.GetCurrentAnimatorStateInfo(0).fullPathHash : 0; } catch { return 0; }
        }

        private static string ClipName(BaseAi ai)
        {
            try
            {
                var an = ai.m_Animator; if (an == null) return "-";
                var clips = an.GetCurrentAnimatorClipInfo(0);
                if (clips == null || clips.Length == 0) return "-";
                var c = clips[0].clip;
                return c != null ? c.name : "-";
            }
            catch { return "?"; }
        }

        /// <summary>
        /// The game plays an animal's growl, chase, feeding ... sound when its AI enters the mode; a puppet's AI never
        /// does, so it was silent where its owner's animal was not. Played at the puppet from the animal's own sound
        /// names; anything that goes on is stopped when the mode ends. (The sounds of the struggle itself are wp2's,
        /// at the friend's figure; footsteps and howls come from the puppet's own animation.)
        /// </summary>
        private void PlayModeSound(Puppet pup, BaseAi ai, AiMode to)
        {
            var me = GameManager.GetPlayerTransform();
            if (me == null || (me.position - ai.transform.position).sqrMagnitude > SoundRangeM * SoundRangeM) return;
            if (ai.GetAiMode() == to) return;                    // its own AI is in that mode here: the game plays it itself
            string once = null, loop = null;
            switch (to)
            {
                case AiMode.Stalking: once = ai.m_EnterStalkingAudio; loop = ai.m_StalkingAudio; break;
                case AiMode.Attack: once = ai.m_EnterAttackModeAudio; loop = ai.m_ChasingAudio; break;
                case AiMode.HoldGround: loop = ai.m_HoldGroundAudio; break;
                case AiMode.HideAndSeek: loop = ai.m_HideAndSeekAudio; break;
                case AiMode.Feeding: loop = ai.m_FeedingAudio; break;
                case AiMode.Sleep: loop = ai.m_SleepingAudio; break;
                case AiMode.Flee:
                    // (only the hunters: the game itself often keeps this one quiet for prey, and prey flees all the time)
                    if (!pup.PredKnown) { pup.PredKnown = true; pup.Pred = PredatorKind(ai); }
                    if (pup.Pred) loop = ai.m_EnterFleeModeAudio;
                    break;
                default: return;
            }
            var go = ai.gameObject;
            if (!string.IsNullOrEmpty(once) && GameSound.Play(once, go) != 0) ShowSounds++;
            if (!string.IsNullOrEmpty(loop)) { pup.LoopId = GameSound.Play(loop, go); if (pup.LoopId != 0) ShowSounds++; }
        }

        // =============================== guards: what a puppet's animation must not do here ===============================
        internal static int GuardHooks, GuardHooksWanted, GuardStops;
        internal static bool Active => Instance != null && Instance._net.Mode != NetMode.Off;

        /// <summary>
        /// The game's own reactions to an animal's attack and struggle, which its animations call (camera attached to the
        /// animal, the bite, the moose's stomp, the mauled player's muffled cries, the struggle sounds), are made for the
        /// player of the game the animal fights. A puppet only shows another game's fight: for it they are skipped
        /// (FightGuard). Each hook on its own, so a game version without one loses only that one.
        /// </summary>
        private void ApplyFightGuards(HarmonyLib.Harmony h)
        {
            string[] plain =
            {
                "OnStruggle", "OnBearBreakStruggle", "OnMooseStartStompAttack", "OnAnimationEvent_MooseButtHeadAttackComplete",
                "OnAnimationEvent_PlayMauledMuffle", "OnAnimationEvent_StopMauledMuffle", "OnAnimationEvent_SpearDisengageReady",
                "OnSpearStruggleEnd", "AttackStartAnimationDone", "MaybeApplyAttack", "PlayMeleeAttackAudio",
            };
            // (Not hooked: OnAnimationEvent_SpearStruggleComplete and PlayStruggleAudio(string). The game compiles them to the
            // very same machine code as OnSpearStruggleEnd and OnAudioStruggleEvent (2.55 and 2.61 checked), which ARE
            // guarded, so the guard on those covers them too; a second hook on the same code crashed the game at its first
            // scene load (0.15.0). HookGuard now refuses any target whose code is shared, OnStruggle included where it is
            // the game's empty body.)
            foreach (var n in plain) GuardHook(h, typeof(BaseAi), n, Type.EmptyTypes, nameof(FightGuard.Puppet));
            GuardHook(h, typeof(BaseAi), "OnPlayerAttach", new[] { typeof(float) }, nameof(FightGuard.Puppet));
            GuardHook(h, typeof(BaseAi), "OnPlayerDetach", new[] { typeof(float) }, nameof(FightGuard.Puppet));
            GuardHook(h, typeof(BaseAi), "OnAudioStruggleEvent", new[] { typeof(string) }, nameof(FightGuard.Puppet));
            GuardHook(h, typeof(BaseAi), "TriggerCallback", null, nameof(FightGuard.PuppetHandled)); // (found by name: one overload; it answers a bool)
            // (The animator's state behaviours are not hooked: those that touch the player sit on the player's own animator,
            // and a hook there would run on every move the player makes. Animation events are switched off instead while a
            // puppet shows a fight, see QuietEvents; if a puppet's fight still reaches this game's player or camera, the
            // setting HayvanDovusAnimasyonu off leaves the animator alone altogether.)
            CoopMod.Log($"Animals 0.15: {GuardHooks} of {GuardHooksWanted} puppet guards in place (a friend's animal shown here cannot reach this game's player or camera)");
        }

        private static void GuardHook(HarmonyLib.Harmony h, Type t, string name, Type[] args, string prefix)
        {
            GuardHooksWanted++;
            try
            {
                var m = args == null ? AccessTools.Method(t, name) : AccessTools.Method(t, name, args);
                if (m == null) { CoopMod.Log($"Animals 0.15: {t.Name}.{name} is not in this game version: that guard is left out"); return; }
                HookGuard.Patch(h, m, prefix: new HarmonyMethod(typeof(FightGuard), prefix));
                GuardHooks++;
            }
            catch (Exception e) { CoopMod.Log($"Animals 0.15: guard {t.Name}.{name}: {e.Message}"); }
        }

        /// <summary>Animation events off (on) on a puppet's animator: a fight's events are for the player of the game that runs it.</summary>
        private void QuietEvents(Puppet pup, BaseAi ai, bool quiet)
        {
            if (quiet == pup.EventsOff) return;
            if (!quiet) pup.EventsOff = false;               // (whatever happens below, it is not ours to put back twice)
            try
            {
                var an = ai != null ? ai.m_Animator : null;
                if (an == null) return;
                // only an animator we really switched off counts as ours: what it was is put back, never guessed
                if (quiet) { pup.EventsWere = an.fireEvents; an.fireEvents = false; pup.EventsOff = true; }
                else an.fireEvents = pup.EventsWere;
            }
            catch (Exception e) { Once("events", "Animal show (animation events): " + e.Message); }
        }

        // =============================== a friend's shot ===============================
        /// <summary>The animals whose AI runs on this game as part of the shared world (with the host elsewhere: all of this game's).</summary>
        private void RunHere(List<BaseAi> into, bool predatorsOnly)
        {
            into.Clear();
            if (_net.Mode == NetMode.Host)
            {
                foreach (var ha in _hostAnimals.Values)
                    if (ha.Pup == null && ha.Ai != null && (!predatorsOnly || ha.Predator)) into.Add(ha.Ai);
                return;
            }
            if (IsFollowing)
            {
                foreach (var p in _mineByAi.Values)
                {
                    if (p.Ai == null) continue;
                    if (predatorsOnly) { if (!p.PredKnown) { p.PredKnown = true; p.Pred = PredatorKind(p.Ai); } if (!p.Pred) continue; }
                    into.Add(p.Ai);
                }
                return;
            }
            // the host is in another region: every animal here runs on this game alone (a short list, looked up now and then)
            float now = Time.realtimeSinceStartup;
            if (_localList == null || now >= _nextLocalList) { _nextLocalList = now + LocalListEvery; _localList = UnityEngine.Object.FindObjectsOfType<BaseAi>(); }
            foreach (var ai in _localList)
            {
                if (ai == null) continue;
                if (predatorsOnly && !PredatorKind(ai)) continue;
                into.Add(ai);
            }
        }

        /// <summary>
        /// wp2 heard a friend's shot here. The game tells its animals about the local player's shot with an "audio event";
        /// the animals this game runs get the same event for the friend's shot, from where the friend fired, and decide
        /// by their own rules (hearing range, flee, or go for the shooter). Puppets are left out: their owner's game
        /// hears the same shot. Bows, stones and thrown things make no such noise in the game either: a stone or a
        /// flare landing next to a puppet on the thrower's game is passed on from there (AnimalReact).
        /// </summary>
        private void OnRemoteShot(byte shooter, Vector3 from, Vector3 dir, byte weapon)
        {
            if (!ShotReact || _net.Mode == NetMode.Off || !InShared) return;
            // (integration) a thrown noise maker is quiet in flight: its bang comes as EffectSync.RemoteBang (OnRemoteBang)
            bool loud = weapon == WeaponArg.Rifle || weapon == WeaponArg.Revolver || weapon == WeaponArg.FlareGun
                        || weapon == WeaponArg.Shotgun;
            if (!loud) { ShotsQuiet++; return; }
            HeardLoud(shooter, from, weapon);
        }

        /// <summary>(integration) A friend's noise maker went off in this scene (wp2 raises it once per bang, receivers only).</summary>
        private void OnRemoteBang(byte thrower, Vector3 at)
        {
            if (!ShotReact || _net.Mode == NetMode.Off || !InShared) return;
            HeardLoud(thrower, at, WeaponArg.NoiseMaker);
        }

        private void HeardLoud(byte shooter, Vector3 from, byte weapon)
        {
            // (wp2 only raises it for a shot in this region; checked again, cheaply, as a shot elsewhere must never scare animals here)
            try { if (CoopMod.Instance.Players.TryGetState(shooter, out var sc, out _) && sc != CoopMod.CurrentScene()) { ShotsElsewhere++; return; } } catch { }
            ShotsHeard++;
            try
            {
                int n = HearShot(shooter, from, null, out int inRange, out int count);
                ShotLast = count < 0
                    ? string.Format(CultureInfo.InvariantCulture, "player {0} weapon {1}: the host is elsewhere, every animal here was told the game's own way", shooter, weapon)
                    : string.Format(CultureInfo.InvariantCulture, "player {0} weapon {1}: {2} animal(s) run here, {3} in hearing range, {4} changed what they do", shooter, weapon, count, inRange, n);
                if (n > 0) CoopMod.Log("Animals heard a friend's shot: " + ShotLast);
            }
            catch (Exception e) { Once("shot", "Animals (a friend's shot): " + e.Message); }
        }

        private bool _audioEventBroken;
        private GameObject SenderFor(byte shooter, Vector3 from)
        {
            try { var root = CoopMod.Instance.Players.RootOf(shooter); if (root != null) return root.gameObject; } catch { }
            return GameSound.Emitter("animal:shot", from);
        }

        /// <summary>Let the animals this game runs (or only one) hear a gunshot at that place. Answers how many changed what they do.</summary>
        private int HearShot(byte shooter, Vector3 from, BaseAi only, out int inRange, out int count)
        {
            inRange = 0; count = 0;
            var sender = SenderFor(shooter, from);
            if (sender == null) return 0;
            if (only != null) { _run.Clear(); _run.Add(only); }
            else if (_net.Mode == NetMode.Client && !IsFollowing && !_audioEventBroken)
            {
                // the host is elsewhere: every animal here is this game's own and none is a puppet, so the game's own call for a shot does
                _run.Clear();
                try { GameAudioManager.NotifyAiAudioEvent(sender, from, GameAudioAiEvent.Gunshot); count = -1; return 0; }
                catch (Exception e) { _audioEventBroken = true; CoopMod.Log("Animals: the game's call for a shot cannot be used here (" + e.Message + "): a simple flee rule instead"); }
                RunHere(_run, false);
            }
            else RunHere(_run, false);
            count = _run.Count;
            int changed = 0;
            foreach (var ai in _run)
            {
                try
                {
                    if (ai == null) continue;
                    var before = ai.GetAiMode();
                    if (before == AiMode.Dead || before == AiMode.Struggle) continue;
                    float hear = 0f; try { hear = ai.m_HearRifleRange; } catch { }
                    bool heard = hear > 0f && Vector3.Distance(ai.transform.position, from) <= hear;
                    if (heard) inRange++;
                    if (!_audioEventBroken)
                    {
                        try { ai.ProcessAudioEvent(sender, from, GameAudioAiEvent.Gunshot); }
                        catch (Exception e)
                        {
                            _audioEventBroken = true;
                            CoopMod.Log("Animals: an animal cannot be told about a shot on this game version (" + e.Message + "): a simple flee rule instead");
                        }
                    }
                    // (the fallback: within its hearing it runs from the shot, unless it is already fighting)
                    if (_audioEventBroken && heard && before != AiMode.Attack && before != AiMode.Flee && before != AiMode.Stunned)
                    {
                        try { ai.m_FleeFromPos = from; } catch { }
                        ai.SetAiMode(AiMode.Flee);
                    }
                    if (ai.GetAiMode() != before) { changed++; ShotReactions++; }
                }
                catch (Exception e) { Once("shot1", "Animals (a friend's shot, one animal): " + e.Message); }
            }
            return changed;
        }

        // =============================== a friend's stone: the stunned rabbit ===============================
        internal int StunHandovers, Caught, CatchRefused;
        private readonly HashSet<IntPtr> _takenHere = new();   // client: caught bodies, which this game's cleanup leaves alone

        /// <summary>
        /// Host: a rabbit or ptarmigan (any prey) a friend's stone just stunned goes to that friend's game. Only the game
        /// that runs an animal lets its player pick it up (its own stunned animal); a puppet can never be grabbed.
        /// </summary>
        private void StunnedBy(HostAnimal ha, byte from)
        {
            if (from == Protocol.HostId || ha.Predator || !_on || ha.Ai == null || ha.Pup != null || ha.Pending != 0 || ha.NoHandover) return;
            float now = Time.realtimeSinceStartup;
            if (Refusing(from, now) || !_net.Remotes.ContainsKey(from)) return;
            try { if (ha.Ai.GetAiMode() != AiMode.Stunned) return; } catch { return; } // (the stun did not take here: nothing to catch)
            if (Offer(ha, from, $"player {from}'s stone stunned it", false, now)) { StunHandovers++; ha.HoldUntil = now + SensedHold; }
        }

        /// <summary>
        /// Client, from the game's own "pick up the stunned animal" (WildlifeItem.PickupWildlifeItem, before it runs): a
        /// shared animal this game runs is in this player's hands now, so it leaves the shared world for everybody (the
        /// host takes its copy away, no carcass anywhere); from here on the game's own catch goes on untouched (kill: the
        /// carcass is this player's; release: the rabbit is this game's alone and goes with the others' cleanup).
        /// </summary>
        internal void TakenByHand(WildlifeItem wi)
        {
            if (_net.Mode != NetMode.Client || !InShared || wi == null) return;
            BaseAi ai = null; try { ai = wi.m_BaseAi; } catch { }
            if (ai == null || !_mineByAi.TryGetValue(ai.Pointer, out var pup)) return;
            DropMine(pup);
            _takenHere.Add(ai.Pointer);
            pup.Taken = true; pup.Dead = true; pup.DiedAt = -100f; pup.OddSince = -1f;
            Caught++;
            SendNote(pup.Id, pup.Round, Taken, 0, "caught by hand", default);
            CoopMod.Log($"{KindOf(ai)} {pup.Id} was caught by this player: it leaves the shared world (the host takes its copy away)");
        }

        /// <summary>Host: an animal leaves the world for everybody, without a carcass (caught in a friend's hands).</summary>
        private void RemoveHostAnimal(HostAnimal ha, string why)
        {
            var ai = ha.Ai; string kind = KindOf(ai);
            if (ha.Pup != null) { Release(ha.Pup); ha.Pup = null; _away.Remove(ha); }
            try { if (ai != null) _hostAnimals.Remove(ai.Pointer); } catch { }
            _hostById.Remove(ha.Id);
            var g = _net.Begin(Msg.AnimalGone); g.Put(_hostScene ?? ""); g.Put(ha.Id);
            _net.Send(g, DeliveryMethod.ReliableOrdered);
            // (no longer a puppet here, so the game's own removal is not held back)
            try { if (ai != null) ai.Despawn(); } catch { try { UnityEngine.Object.Destroy(ai.gameObject); } catch { } }
            CoopMod.Log($"{kind} {ha.Id} left the world: {why}");
        }

        /// <summary>The two hooks of the catch (each on its own: a game version without one loses only that).</summary>
        private void ApplyCatchHooks(HarmonyLib.Harmony h)
        {
            GuardHooksWanted += 2;
            try
            {
                var m = AccessTools.Method(typeof(WildlifeItem), "PickupWildlifeItem", Type.EmptyTypes);
                if (m != null) { HookGuard.Patch(h, m, prefix: new HarmonyMethod(typeof(CatchHooks), nameof(CatchHooks.Pickup))); GuardHooks++; }
                else CoopMod.Log("Animals 0.15: WildlifeItem.PickupWildlifeItem is not in this game version: a friend's caught rabbit stays in the others' worlds");
            }
            catch (Exception e) { CoopMod.Log("Animals 0.15: catch hook: " + e.Message); }
            try
            {
                var m = AccessTools.Method(typeof(WildlifeItemInteraction), "PerformInteraction", Type.EmptyTypes);
                if (m != null) { HookGuard.Patch(h, m, prefix: new HarmonyMethod(typeof(CatchHooks), nameof(CatchHooks.Interact))); GuardHooks++; }
            }
            catch (Exception e) { CoopMod.Log("Animals 0.15: catch guard: " + e.Message); }
        }

        /// <summary>Is this a body that only follows another game's animal (for the catch guard).</summary>
        internal static bool IsPuppetOf(WildlifeItemInteraction wi)
        {
            try { var ai = wi.m_BaseAi; return ai != null && _puppets.Contains(ai.Pointer); } catch { return false; }
        }

        // =============================== a friend's torch or flare ===============================
        private Vector3 _fakeLightPos; private byte _fakeLight; private float _fakeLightUntil;   // test command "animal fakelight"

        /// <summary>
        /// The game keeps wolves off a player who holds a lit torch or flare, and off a lit one lying on the ground; it
        /// knows nothing of the torch in a friend's hand (here that is only a light on a figure, LightSync). Hand-overs do
        /// not cover it: a wolf going for this game's player runs on this game, and the friend with the torch stands next
        /// to them. So a predator this game runs that is after this game's player and comes within the game's own "lit
        /// torch/flare on the ground" distance of such a friend makes the game's choice at once: by the animal's own chance
        /// it presses on (and ignores that light for a while), else it turns and flees from the light. (The game lets it
        /// stand off and growl first; that standing-off needs the game's own torch object and is left out.)
        /// A wolf going for the friend with the torch runs on the friend's game, where the torch is the game's own.
        /// </summary>
        private void LightTick(float now)
        {
            _lights.Clear();
            string scene = CoopMod.CurrentScene();
            try
            {
                foreach (var s in CoopMod.Instance.Players.Snapshot())
                    if (s.HasState && s.Scene == scene && s.Age < 3f && (s.Light == LightSync.Torch || s.Light == LightSync.Flare)) _lights.Add((s.Id, s.Pos, s.Light));
            }
            catch { }
            if (now < _fakeLightUntil) _lights.Add((255, _fakeLightPos, _fakeLight));
            if (_lights.Count == 0) { if (_lightUntil.Count > 0) _lightUntil.Clear(); return; }
            RunHere(_run, true);
            foreach (var ai in _run)
            {
                try
                {
                    if (ai == null) continue;
                    var mode = ai.GetAiMode();
                    if (mode != AiMode.Stalking && mode != AiMode.Attack && mode != AiMode.HideAndSeek) continue;
                    if (TargetOf(ai) != _net.LocalId) continue;
                    if (mode == AiMode.Attack && ai.m_IgnoreFlaresAndFireWhenAttacking) continue;
                    var ptr = ai.Pointer;
                    if (_lightUntil.TryGetValue(ptr, out var until) && now < until) continue;
                    var pos = ai.transform.position;
                    foreach (var l in _lights)
                    {
                        bool torch = l.Light == LightSync.Torch;
                        float r = torch ? ai.m_HoldGroundDistanceFromTorchOnGround : ai.m_HoldGroundDistanceFromFlareOnGround;
                        if (r <= 0f) r = torch ? ai.m_HoldGroundDistanceFromTorch : ai.m_HoldGroundDistanceFromFlare;
                        if (r <= 0f) continue;                   // this kind of animal does not mind it
                        r = Mathf.Min(r, 15f);
                        float d = Vector3.Distance(pos, l.Pos);
                        if (d > r) continue;
                        float chance = torch ? ai.m_ChanceAttackOnTorchTimeout : ai.m_ChanceAttackOnFlareTimeout;
                        if (chance > 1f) chance /= 100f;         // (the game keeps some chances in percent)
                        string what = torch ? "torch" : "flare", kind = KindOf(ai);
                        if (UnityEngine.Random.value < chance)
                        {
                            _lightUntil[ptr] = now + 30f; LightBrave++;
                            LightLast = string.Format(CultureInfo.InvariantCulture, "{0} presses on past player {1}'s {2} ({3:0.0} m)", kind, l.Id, what, d);
                        }
                        else
                        {
                            _lightUntil[ptr] = now + 15f; LightFled++;
                            try { ai.m_FleeFromPos = l.Pos; } catch { }
                            ai.SetAiMode(AiMode.Flee);
                            LightLast = string.Format(CultureInfo.InvariantCulture, "{0} turned away from player {1}'s {2} ({3:0.0} m, was {4})", kind, l.Id, what, d, mode);
                        }
                        CoopMod.Log("Animals: " + LightLast);
                        break;
                    }
                }
                catch (Exception e) { Once("light", "Animals (a friend's torch): " + e.Message); }
            }
        }

        // =============================== test commands ===============================
        private static BaseAi Nearest(string kind, Func<BaseAi, bool> pick, out float dist)
        {
            BaseAi best = null; dist = float.MaxValue;
            Vector3 from; try { from = GameManager.GetPlayerTransform().position; } catch { return null; }
            foreach (var ai in UnityEngine.Object.FindObjectsOfType<BaseAi>())
            {
                try
                {
                    if (ai == null || ai.GetAiMode() == AiMode.Dead) continue;
                    if (!string.IsNullOrEmpty(kind) && Kind(ai.gameObject).IndexOf(kind, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (pick != null && !pick(ai)) continue;
                    float d = Vector3.Distance(ai.transform.position, from);
                    if (d < dist) { dist = d; best = ai; }
                }
                catch { }
            }
            return best;
        }

        private string PuppetLine(Puppet pup, BaseAi ai)
        {
            var ci = CultureInfo.InvariantCulture;
            string own = "?", param = "?", err = "?", yawErr = "?", events = "?";
            try { own = ai.GetAiMode().ToString(); } catch { }
            try { var an = ai.m_Animator; if (an != null) { param = an.GetInteger(ai.m_AnimParameter_AiState).ToString(ci); events = an.fireEvents ? "on" : "off"; } } catch { }
            try
            {
                var t = ai.transform;
                err = Vector3.Distance(t.position, pup.Target).ToString("0.00", ci);
                yawErr = Mathf.Abs(Mathf.DeltaAngle(t.eulerAngles.y, pup.Yaw)).ToString("0", ci);
            }
            catch { }
            return string.Format(ci, "{0} id={1} owner={2} hostmode={3} own_mode={4} shown={5} level={6} held={7} lunge={8} trigger_fired={9} aistate_param={10} wrote={11} clip={12} state={13} events={14} loop_sound={15} err={16} yaw_err={17} target={18}",
                KindOf(ai), pup.Id, pup.Owner, (AiMode)pup.Mode, own, (AiMode)pup.ShownMode, pup.ShownLevel, pup.Held, pup.Bob, pup.Fired, param, pup.Wrote, ClipName(ai), StateHash(ai),
                events, pup.LoopId != 0, err, yawErr, pup.TargetId == NoTarget ? "none" : pup.TargetId == OtherTarget ? "other" : "player" + pup.TargetId);
        }

        private static Vector3 InFront(float dist)
        {
            var t = GameManager.GetPlayerTransform();
            var f = t.forward; f.y = 0f; f = f.sqrMagnitude > 0.01f ? f.normalized : Vector3.forward;
            return t.position + f * dist;
        }

        /// <summary>
        /// "animal react &lt;kind&gt; [dist]"   as if a friend fired a rifle dist m (default 10) from the nearest such animal that runs here
        /// "animal shot [dist] [weapon]"   as if wp2 heard a friend's shot dist m (default 20) in front of this player: every animal that runs here hears it
        /// "animal stun &lt;kind&gt;"           as a stone that stuns the nearest such animal: a puppet's stun goes to its owner (a friend's stunned prey then comes here)
        /// "animal puppetinfo [kind]"       the nearest puppet: what its owner's animal does and what the body here shows
        /// "animal show &lt;kind&gt; &lt;mode&gt; [s]"  the nearest puppet shows that mode for s seconds (default 6), as if its owner reported it
        /// "animal anim off|lunge|on|auto"  what puppets show of their owner's mode (0.14 behaviour / lunge and sounds / animations too / the setting)
        /// "animal fakelight torch|flare [dist] [s]"  a friend's lit torch or flare dist m (default 3) in front of this player for s seconds (default 30)
        /// "animal sounds|shots|lights|guard on|off"  switch the mode sounds, the reaction to friends' shots, the torch rule, the puppet guards
        /// "animal trigger &lt;kind&gt; &lt;name&gt;"   fire an animator trigger by name on the nearest such animal (to explore the game's animations)
        /// </summary>
        private TestHarness.Res TestCommand(string[] a)
        {
            var ci = CultureInfo.InvariantCulture;
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            try
            {
                switch (sub)
                {
                    case "anim":
                    {
                        string w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        if (w == "off") TestShowLevel = 0; else if (w == "lunge") TestShowLevel = 1; else if (w == "on") TestShowLevel = 2; else if (w == "auto") TestShowLevel = -1;
                        else return TestHarness.Fail("usage: animal anim off|lunge|on|auto");
                        return TestHarness.Ok($"level={ShowLevel} (setting HayvanDovusAnimasyonu={_animOn})");
                    }
                    case "sounds": case "shots": case "lights": case "guard":
                    {
                        string w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        if (w != "on" && w != "off") return TestHarness.Fail($"usage: animal {sub} on|off");
                        bool on = w == "on";
                        if (sub == "sounds") ModeSounds = on; else if (sub == "shots") ShotReact = on; else if (sub == "lights") LightRule = on; else GuardOn = on;
                        return TestHarness.Ok($"{sub}={on}");
                    }
                }
                if (!WorldSync.InGame()) return TestHarness.Fail("not in the game");
                switch (sub)
                {
                    case "react":
                    {
                        if (a.Length < 2) return TestHarness.Fail("usage: animal react <kind> [dist]");
                        float dist = 10f;
                        if (a.Length > 2 && float.TryParse(a[2].Replace(',', '.'), NumberStyles.Float, ci, out var v)) dist = Mathf.Clamp(v, 0f, 500f);
                        var ai = Nearest(a[1], x => !_puppets.Contains(x.Pointer), out var d);
                        if (ai == null)
                        {
                            var any = Nearest(a[1], null, out _);
                            if (any == null) return TestHarness.Fail("no live animal like " + a[1]);
                            byte o = TestOwnerOf(any);
                            return TestHarness.Fail($"the nearest {KindOf(any)} runs on {(o == Protocol.HostId ? "the host's" : $"player {o}'s")} game, not here: send the command there");
                        }
                        var at = ai.transform.position; var me = GameManager.GetPlayerTransform().position;
                        var dir = me - at; dir.y = 0f;
                        dir = dir.sqrMagnitude > 0.01f ? dir.normalized : Vector3.forward;
                        var from = at + dir * dist;
                        byte shooter = 255;
                        foreach (var id in _net.Remotes.Keys) { shooter = id; break; }
                        var before = ai.GetAiMode(); float hear = -1f; try { hear = ai.m_HearRifleRange; } catch { }
                        HearShot(shooter, from, ai, out int inRange, out _);
                        string kind = KindOf(ai);
                        return TestHarness.Later(1.5f, () =>
                        {
                            string after; try { after = ai == null ? "gone" : ai.GetAiMode().ToString(); } catch { after = "gone"; }
                            return TestHarness.Ok(string.Format(ci, "{0} dist={1:0.0} shot_at={2:0.0}m hear_range={3:0} in_range={4} mode={5}->{6} reacted={7}{8}",
                                kind, d, dist, hear, inRange > 0, before, after, after != before.ToString(), TestInfo(ai)));
                        });
                    }
                    case "shot":
                    {
                        float dist = 20f; byte weapon = WeaponArg.Rifle;
                        if (a.Length > 1 && float.TryParse(a[1].Replace(',', '.'), NumberStyles.Float, ci, out var v)) dist = Mathf.Clamp(v, 0f, 500f);
                        if (a.Length > 2 && byte.TryParse(a[2], out var wb)) weapon = wb;
                        byte shooter = 255;
                        foreach (var id in _net.Remotes.Keys) { shooter = id; break; }
                        int heard0 = ShotsHeard, react0 = ShotReactions;
                        var from = InFront(dist);
                        // (straight to this module's listener: other listeners of RemoteShot are not woken by a test)
                        OnRemoteShot(shooter, from, Vector3.forward, weapon);
                        return TestHarness.Later(1.5f, () => TestHarness.Ok(string.Format(ci, "weapon={0} at={1:0.0}m heard={2} reactions_now={3} [{4}]",
                            weapon, dist, ShotsHeard > heard0, ShotReactions - react0, ShotLast)));
                    }
                    case "puppetinfo":
                    {
                        string kind = a.Length > 1 ? a[1] : "";
                        int held = HeldCount(), showing = 0;
                        foreach (var p in _byAi.Values) if (p.ShownMode != 0) showing++;
                        string head = string.Format(ci, "puppets={0} showing={1} held={2} level={3} calib={4} guard_stops={5}", _byAi.Count, showing, held, ShowLevel, _animCalib, GuardStops);
                        var ai = Nearest(kind, x => _byAi.ContainsKey(x.Pointer), out var d);
                        if (ai == null) return TestHarness.Ok(head + " nearest=none");
                        return TestHarness.Ok(head + string.Format(ci, " nearest=[{0} dist={1:0.0}]", PuppetLine(_byAi[ai.Pointer], ai), d));
                    }
                    case "show":
                    {
                        if (a.Length < 3 || !Enum.TryParse<AiMode>(a[2], true, out var mode)) return TestHarness.Fail("usage: animal show <kind> <mode> [seconds]   (mode: Struggle, Attack, Stalking, HoldGround, Feeding, Sleep, Flee, Howl, Stunned, PassingAttack)");
                        float secs = 6f;
                        if (a.Length > 3 && float.TryParse(a[3].Replace(',', '.'), NumberStyles.Float, ci, out var v)) secs = Mathf.Clamp(v, 1f, 60f);
                        var ai = Nearest(a[1], x => _byAi.ContainsKey(x.Pointer), out var d);
                        if (ai == null) return TestHarness.Fail("no puppet like " + a[1] + " here (puppets follow another game's animal; on the host only animals a friend's game runs)");
                        var pup = _byAi[ai.Pointer];
                        if (ShowKindOf(mode) == 0) return TestHarness.Fail($"{mode} is not a mode puppets show");
                        pup.ForceMode = (byte)(int)mode; pup.ForceUntil = Time.realtimeSinceStartup + secs;
                        return TestHarness.Later(Mathf.Min(secs - 0.3f, 1.5f), () =>
                        {
                            string line; try { line = PuppetLine(pup, ai); } catch (Exception e) { line = e.Message; }
                            bool ok = pup.ShownMode == (byte)(int)mode || ShowLevel == 0;
                            return ok ? TestHarness.Ok($"dist={d.ToString("0.0", ci)} for {secs.ToString("0", ci)} s: {line}") : TestHarness.Fail("the puppet does not show it: " + line);
                        });
                    }
                    case "stun":
                    {
                        // as a stone that stuns it does: on a puppet the stun goes to the game that runs it (a client's stunned prey then comes here)
                        if (a.Length < 2) return TestHarness.Fail("usage: animal stun <kind>");
                        var ai = Nearest(a[1], null, out var d);
                        if (ai == null) return TestHarness.Fail("no live animal like " + a[1]);
                        bool puppet = _puppets.Contains(ai.Pointer); string kind = KindOf(ai);
                        ai.Stun(ai.transform.position);
                        return TestHarness.Until(5f, () => { try { return ai != null && !_puppets.Contains(ai.Pointer) && ai.GetAiMode() == AiMode.Stunned; } catch { return false; } }, ok =>
                        {
                            string line; try { line = $"{kind} dist={d.ToString("0.0", ci)} was_puppet={puppet} mode={(ai == null ? "gone" : ai.GetAiMode().ToString())}{TestInfo(ai)}"; } catch (Exception e) { line = e.Message; }
                            return ok ? TestHarness.Ok("stunned here, this player can pick it up: " + line) : TestHarness.Fail("not stunned on this game within 5 s: " + line);
                        });
                    }
                    case "fakelight":
                    {
                        string w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        if (w != "torch" && w != "flare") return TestHarness.Fail("usage: animal fakelight torch|flare [dist] [seconds]");
                        float dist = 3f, secs = 30f;
                        if (a.Length > 2 && float.TryParse(a[2].Replace(',', '.'), NumberStyles.Float, ci, out var v)) dist = Mathf.Clamp(v, 0f, 30f);
                        if (a.Length > 3 && float.TryParse(a[3].Replace(',', '.'), NumberStyles.Float, ci, out var s)) secs = Mathf.Clamp(s, 1f, 300f);
                        _fakeLight = w == "torch" ? LightSync.Torch : LightSync.Flare; _fakeLightPos = InFront(dist); _fakeLightUntil = Time.realtimeSinceStartup + secs;
                        return TestHarness.Ok(string.Format(ci, "a friend's {0} {1:0.0} m in front of this player for {2:0} s (shown as player 255 in the log)", w, dist, secs));
                    }
                    case "trigger":
                    {
                        if (a.Length < 3) return TestHarness.Fail("usage: animal trigger <kind> <animator trigger name>");
                        var ai = Nearest(a[1], null, out var d);
                        if (ai == null) return TestHarness.Fail("no live animal like " + a[1]);
                        var an = ai.m_Animator;
                        if (an == null) return TestHarness.Fail("it has no animator");
                        string beforeClip = ClipName(ai); int h0 = StateHash(ai);
                        an.SetTrigger(a[2]);
                        return TestHarness.Later(0.8f, () => TestHarness.Ok(string.Format(ci, "{0} dist={1:0.0} trigger={2} clip={3}->{4} state_changed={5}", KindOf(ai), d, a[2], beforeClip, ClipName(ai), StateHash(ai) != h0)));
                    }
                    default:
                        return TestHarness.Fail("usage: animal react <kind> [dist] | shot [dist] [weapon] | stun <kind> | puppetinfo [kind] | show <kind> <mode> [s] | anim off|lunge|on|auto | fakelight torch|flare [dist] [s] | sounds|shots|lights|guard on|off | trigger <kind> <name>");
                }
            }
            catch (Exception e) { return TestHarness.Fail(e.Message); }
        }
    }

    // ---------------- 0.15 catch (applied by hand in AnimalSync.ApplyCatchHooks) ----------------
    internal static class CatchHooks
    {
        // before the game picks a stunned animal up: a shared one this game runs leaves the shared world (the game's code always runs)
        internal static void Pickup(WildlifeItem __instance)
        {
            try { if (AnimalSync.Active) AnimalSync.Instance.TakenByHand(__instance); } catch { }
        }

        // A skipping prefix, on purpose: a puppet only shows another game's animal, and picking it up here would make a
        // second rabbit (the real one goes on where it runs). Only the game that runs it lets its player grab it.
        internal static bool Interact(WildlifeItemInteraction __instance, ref bool __result)
        {
            try
            {
                if (!AnimalSync.Active || __instance == null || !AnimalSync.IsPuppetOf(__instance)) return true;
                __result = false;
                AnimalSync.Instance.CatchRefused++;
                CoopMod.Hud(L.T("Bu hayvanı şu an bir arkadaşının oyunu yönetiyor; yakalayamazsın.", "A friend's game runs this animal right now: you can't grab it."));
                return false;
            }
            catch { return true; }
        }
    }

    // ---------------- 0.15 guards (applied by hand in AnimalSync.ApplyFightGuards) ----------------
    // Skipping prefixes, on purpose and only for puppets: a puppet shows an animal that another game runs, and the game's
    // reactions to that animal's attack or struggle (camera attached to it, the bite, the stomp, the mauled player's
    // muffled cries, the struggle sounds) belong to the player of that game. Here they would hit this game's player,
    // who is not in that fight (wp2 plays the struggle sounds at the friend's figure). Every other animal passes through.
    internal static class FightGuard
    {
        internal static bool Puppet(BaseAi __instance)
        {
            try
            {
                if (!AnimalSync.GuardOn || !AnimalSync.Active || __instance == null || !AnimalSync.IsPuppet(__instance.Pointer)) return true;
                AnimalSync.GuardStops++;
                return false;
            }
            catch { return true; }
        }

        // the same for the one that answers whether it handled the animation's callback: "handled", so nothing else steps in
        internal static bool PuppetHandled(BaseAi __instance, ref bool __result)
        {
            try
            {
                if (!AnimalSync.GuardOn || !AnimalSync.Active || __instance == null || !AnimalSync.IsPuppet(__instance.Pointer)) return true;
                AnimalSync.GuardStops++;
                __result = true;
                return false;
            }
            catch { return true; }
        }
    }
}
