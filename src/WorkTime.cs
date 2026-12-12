using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Jobs and the shared clock. Alone, harvesting a carcass, breaking down a crate, crafting, reading, repairing,
    /// fishing... fast-forward the clock: an hour goes by in a few seconds. With friends there is one clock.
    ///
    /// How it works (0.14.4, the players' choice after the first evenings together): every job runs exactly as the game
    /// runs it alone, at the game's own speed (a few seconds). This player's clock races through the job's time as usual,
    /// so hunger, cold and tiredness add up for the one who did the work. When the job is over, the world's clock moves on
    /// for everybody at once. Nobody waits, nothing is stretched. (Before 0.14.4 jobs were stretched to their real length
    /// or waited out afterwards: stretching piled up from one breakdown to the next, bug 20.)
    ///
    /// 0.15: the world's clock moves to an ABSOLUTE time, never by an amount. A job is measured from the world's clock at
    /// the moment it began plus how far the job moved this game's own clock (clock changes made by the mod itself are not
    /// counted). So two players who read for an hour at the same time move the world one hour, not two; a two-hour and a
    /// one-hour job side by side move it two hours; a job that ends after a friend's longer one moves nothing more.
    /// The host decides. A client asks with TimeJumpAsk ("the world should be at least here") and gets a JobAnswer; the
    /// host moves its own clock, or, while it is in a job of its own, the world's clock the friends are told (its own clock
    /// follows when its job ends: a host's clock is never moved under a job that is still running). Everybody hears
    /// TimeJumped, with who did what for how long.
    ///
    /// The shared clock: on the host its own clock, except while the host itself is at a job (then it runs on at normal
    /// speed from where the job began, plus what friends' jobs added); on a client the host's clock as last heard, carried
    /// on at normal speed. Sleeping and passing time are the shared sleep's business; a job that ends just before a sleep
    /// is counted before the sleep begins.
    /// </summary>
    internal sealed class WorkTime
    {
        internal static WorkTime Instance;
        private const float Tolerance = 0.05f;     // hours (3 game minutes): smaller differences are left alone
        private const float LongestJob = 24f;      // hours: a job that seems longer is not believed (crafting a coat, the longest, is ~15 h)
        private const float CalmAfter = 1.5f;      // real seconds of normal speed before a job counts as finished
        private const float AnswerWait = 15f;      // client: real seconds to wait for the host's answer
        private const float QueuedWait = 90f;      // ... once the host said it moves the clock as soon as it can (it is loading)
        private const float QueueKeep = 120f;      // host: real seconds a friend's ask is kept while this game cannot move its clock
        private const float AnnounceFrom = 10f;    // game minutes: shorter jumps are not announced on screen
        private const float LookBack = 0.3f;       // real seconds: a job noticed by its speed had already been running this long
        private const float HostCatchUp = 0.005f;  // hours (18 game seconds): the host's clock joins the world's clock it announced
        private const float MaxJobSeconds = 300f;  // real seconds: no job of the game keeps the clock fast longer than this
        private bool _saidLongJob;

        /// <summary>The host's answers to a TimeJumpAsk (Msg.JobAnswer).</summary>
        internal const byte AnsMoved = 1, AnsAlready = 2, AnsQueued = 3, AnsTooFar = 4, AnsNotHere = 5;

        private readonly Network _net;
        private readonly Func<bool> _on, _shared;
        private readonly Func<string> _myName;

        // ---- watching this game's clock ----
        private float _prevLocal = -1f, _prevAt;
        private bool _resetPrev;                   // the mod set the clock during this frame: the next step is not ours
        private bool _accel; private float _calmSince = -1f;
        private float _winStep, _winDt;
        private float _maxScale = -1f;
        private double _ownSum;                    // every step this game's own clock took (the mod's clock changes left out)
        private struct Sample { public float T; public double Sum; public float World; }
        private readonly Sample[] _ring = new Sample[40]; private int _ringN, _ringHead; private float _nextSample;
        private float _lastSetAt = -100f;          // host: when this game last moved its own clock (a friend's job)

        // ---- the world's clock ----
        private float _sharedHours = -1f;          // the world's clock as this game sees it
        private float _hostHours = -1f, _hostAt;   // client: last time the host spoke

        // ---- the job running here now ----
        private bool _jobOn;
        private float _jobBase, _jobStartAt; private double _jobSum0;

        // ---- client: asked the host to move the world's clock ----
        private bool _jumpPending; private float _jumpTarget, _jumpAskedAt, _jumpDeadline, _askMin; private int _askId; private byte _askKind;
        private int _answerFor; private float _answerUntil;   // settled by the clock before the answer came: its answer still gets its line

        // ---- host: friends' asks it cannot act on yet (loading a scene) ----
        private sealed class Ask { public byte From; public int Id; public float Target, Min, At; public byte Kind; }
        private readonly List<Ask> _queue = new();

        internal bool Busy;                        // (kept for the old wait; since 0.14.4 nobody waits)

        // ---- for the state dump ----
        internal float RatePerSecond;              // game hours per real second at normal speed
        internal int Jobs, Jumps, JumpsAsked, JumpsDone, JumpsRefused, Aborted, Already, QueuedAsks, SetBySync, Simulated, Short;
        internal float LastAheadMin, LeftSeconds, LastJumpMin, LastJobMin;
        internal string Last = "-";
        private readonly Queue<string> _trace = new();
        private float _traceUntil, _nextTrace;
        private void Trace(string line)
        {
            _trace.Enqueue($"{Time.realtimeSinceStartup:0.00} {line}");
            while (_trace.Count > 160) _trace.Dequeue();
        }

        public WorkTime(Network net, Func<bool> on, Func<bool> shared, Func<string> myName = null)
        {
            Instance = this; _net = net; _on = on; _shared = shared; _myName = myName ?? (() => "?");
            _net.OnMessage += OnMessage;
            _net.OnStopped += () => ForgetAll("the session ended");
        }

        /// <summary>Nothing to hook (jobs run as the game runs them, they are seen by the clock); the start-up log says how jobs work.</summary>
        internal static void ApplyPatches(HarmonyLib.Harmony h)
        {
            CoopMod.Log("Job time: jobs run at the game's own speed; when one ends, the world's clock moves for everybody to where the job brought it (jobs at the same time count once)");
        }

        // ---------------- when this runs ----------------
        /// <summary>Playing together right now (the host with somebody connected, a client in the shared world).</summary>
        private bool InSession()
        {
            try
            {
                if (!_on()) return false;
                if (_net.Mode == NetMode.Host) return _net.Remotes.Count > 0;
                return _net.Mode == NetMode.Client && _net.IsConnected && _shared();
            }
            catch { return false; }
        }

        /// <summary>... and in the world, past any loading.</summary>
        private bool Active()
        {
            try { return InSession() && WorldSync.InGame() && !WorldSync.Loading(); }
            catch { return false; }
        }

        internal float Rate() => RatePerSecond > 0f ? RatePerSecond : 24f / 4320f;

        /// <summary>A job of this player's is running (or has just ended and is not counted yet).</summary>
        internal bool JobOn => _jobOn;
        internal float JobStartAt => _jobStartAt;
        /// <summary>Client: the world's clock has been asked to move and the host has not answered yet.</summary>
        internal bool JumpPending => _jumpPending;
        /// <summary>The world's clock as this game sees it (game hours), or -1.</summary>
        internal float WorldHours => _sharedHours;

        /// <summary>Game minutes the running job has added so far beyond the clock's normal pace (0 when none).</summary>
        internal float JobGainMin()
        {
            if (!_jobOn) return 0f;
            float now = Time.realtimeSinceStartup;
            return Mathf.Max(0f, (float)((_ownSum - _jobSum0 - (now - _jobStartAt) * Rate()) * 60.0));
        }

        // ---------------- WorldSync asks (its file calls these) ----------------
        /// <summary>Client: the host's clock arrived (every second).</summary>
        internal void HostClock(float hours) { _hostHours = hours; _hostAt = Time.realtimeSinceStartup; }

        /// <summary>
        /// Client: may the time sync set this game's clock back to the host's now? Not during a job (its time is counted
        /// when it ends), nor while the host is moving the world's clock to where the job brought ours.
        /// </summary>
        internal bool HoldsAhead()
        {
            if (!Active()) return false;
            if (_accel || _jobOn || _jumpPending)
            {
                Trace($"time sync asks: hold (job={_jobOn} accel={_accel} jump={_jumpPending})");
                return true;
            }
            // a job may have begun since our own look this frame: its speed-up is already visible here
            try
            {
                var tod = GameManager.GetTimeOfDayComponent();
                if (_maxScale > 0f && tod != null && tod.GetDayLengthScale() < _maxScale * 0.5f) { Trace("time sync asks: hold (a job is speeding up the clock)"); return true; }
                if (_prevLocal >= 0f && RatePerSecond > 0f)
                {
                    float dt = Time.realtimeSinceStartup - _prevAt, d = GameManager.GetUniStorm().GetElapsedHours() - _prevLocal;
                    if (dt > 0f && d > dt * RatePerSecond * 4f && d > 0.00002f) { Trace("time sync asks: hold (the clock just ran fast)"); return true; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Client: the time sync has just set this game's clock: that change is no job of ours.</summary>
        internal void ClockSetBySync()
        {
            SetBySync++;
            Trace("clock set by the time sync" + (_jobOn ? " (during a job: not counted as the job's time)" : ""));
            _prevLocal = -1f; _winStep = 0f; _winDt = 0f;
        }

        /// <summary>Host: the clock the friends are told: its own, unless the host is in the middle of a job.</summary>
        internal void SharedForSending(ref float hours, ref float norm, ref int day)
        {
            if (_net.Mode != NetMode.Host || !(_jobOn || _accel) || _sharedHours < 0f) return;
            float delta = _sharedHours - hours;
            if (Mathf.Abs(delta) < 0.0001f || Mathf.Abs(delta) > LongestJob + 1f) return;
            hours = _sharedHours;
            Shift(ref norm, ref day, delta);
        }

        /// <summary>The friends see a player who is waiting out a job kneel at it (since 0.14.4 nobody waits).</summary>
        internal bool Kneeling => Busy;

        // ---------------- every frame ----------------
        public void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (!InSession())
            {
                if (_jobOn || _jumpPending || _queue.Count > 0 || _sharedHours >= 0f || _prevLocal >= 0f) ForgetAll("not playing together any more");
                return;
            }
            if (_net.Mode == NetMode.Host) ExpireQueue(now);

            UniStormWeatherSystem uni = null; TimeOfDay tod = null;
            try { uni = GameManager.GetUniStorm(); tod = GameManager.GetTimeOfDayComponent(); } catch { }
            if (!Active() || uni == null || tod == null)
            {
                // loading a scene, the main menu: no job can run; one that has just ended still counts
                if (_jobOn && uni != null) { try { FinishJob(now, uni, tod, "a loading screen came"); } catch (Exception e) { _jobOn = false; CoopMod.Log("Job time: " + e.Message); } }
                StopWatching();
                if (_net.Mode == NetMode.Client) { ClientWorld(now); SettleClient(now); }
                return;
            }

            float local = uni.GetElapsedHours();
            float r0 = Rate();

            if (SleepSync.LocalSleep() != 0)
            {
                // a job that ended just before the sleep counts first (its calm would never come: the sleep's own speed-up follows)
                if (_jobOn) FinishJob(now, uni, tod, "a sleep began");
                if (_net.Mode == NetMode.Host) { RunQueue(uni, tod, now); try { _sharedHours = uni.GetElapsedHours(); } catch { _sharedHours = local; } }
                else { ClientWorld(now); SettleClient(now); }
                StopWatching();
                return;
            }

            // normal speed: the slowest the clock has run (a job's speed-up only ever makes it faster); the normal day-length
            // scale is the largest seen while no job runs
            float sc = 1f;
            try { sc = tod.GetDayLengthScale(); } catch { }
            if (!_accel)
            {
                if (sc > _maxScale && sc < 1000f) _maxScale = sc;
                try
                {
                    float day = tod.GetDayLengthSeconds();
                    if (day > 60f && day < 1e7f) { float cand = 24f / day; RatePerSecond = RatePerSecond > 0f ? Mathf.Min(RatePerSecond, cand) : cand; }
                }
                catch { }
            }

            if (_prevLocal < 0f)
            {
                _resetPrev = false;
                _prevLocal = local; _prevAt = now;
                UpdateWorld(now, local, 0f, r0);
                PushSample(now, true);
                if (_net.Mode == NetMode.Host) RunQueue(uni, tod, now); else SettleClient(now);
                if (_resetPrev) { _resetPrev = false; _prevLocal = -1f; } // a friend's job just moved this clock: measure afresh
                return;
            }
            float dt = now - _prevAt; if (dt <= 0f) return;
            float step = local - _prevLocal;
            _ownSum += step;

            // is the clock running fast right now (a job passing time)? The game's jobs make the day shorter: the scale is
            // the sure sign; the measured speed catches anything else. The speed is judged over a quarter of a second:
            // single frames are uneven, a hitch looks like a speed-up.
            _winStep += step; _winDt += dt;
            bool fastByRate = false;
            if (_winDt >= 0.25f) { fastByRate = _winStep > _winDt * r0 * 4f; _winStep = 0f; _winDt = 0f; }
            bool fastNow = (_maxScale > 0f && sc < _maxScale * 0.5f) || fastByRate;
            if (_jobOn && now - _jobStartAt > MaxJobSeconds)
            {
                // no job of the game keeps the clock fast this long (fishing twelve hours takes about a minute): the normal speed
                // was measured wrong. Drop it uncounted and measure again, rather than hold this clock off the world's for good.
                if (!_saidLongJob) { _saidLongJob = true; CoopMod.Log($"Job time: the clock has looked fast for {MaxJobSeconds:0} s (day length scale {sc:0.####}, largest seen {_maxScale:0.####}): not a job; measuring the normal speed again (said once)"); }
                _jobOn = false; _accel = false; _calmSince = -1f; Short++;
                try { JobSync.OnJobEnd(0, 0f, false); } catch { }
                _maxScale = sc; RatePerSecond = 0f; fastNow = false;
                Last = "a speed-up that never ended was dropped (normal speed measured again)";
            }
            if (fastNow)
            {
                if (!_jobOn) StartJob(now, r0);
                _accel = true; _calmSince = -1f;
                _traceUntil = now + 15f;
            }
            else if (_accel)
            {
                if (_calmSince < 0f) _calmSince = now;
                if (now - _calmSince > CalmAfter) _accel = false;
            }

            UpdateWorld(now, local, dt, r0);
            if (_jobOn && !_accel) FinishJob(now, uni, tod, "the job is over");
            PushSample(now, false);
            if (_net.Mode == NetMode.Host) RunQueue(uni, tod, now); else SettleClient(now);

            if (now < _traceUntil && now >= _nextTrace)
            {
                _nextTrace = now + 0.2f;
                Trace(FormattableString.Invariant($"local={local:0.0000} world={_sharedHours:0.0000} own_min={(_jobOn ? (_ownSum - _jobSum0) * 60.0 : 0.0):0.0} step/dt={(step / dt) * 60f:0.00}min/s r0={r0 * 60f:0.000} sc={sc:0.0000} max={_maxScale:0.0000} accel={_accel} job={_jobOn} fast={fastNow} jump={_jumpPending}"));
            }
            if (_resetPrev) { _resetPrev = false; _prevLocal = -1f; }
            else { _prevLocal = local; _prevAt = now; }
        }

        /// <summary>The world's clock: the host's own (or, under its job, run on at normal speed); a client's the host's as last heard.</summary>
        private void UpdateWorld(float now, float local, float dt, float r0)
        {
            if (_net.Mode == NetMode.Host)
            {
                if (!_jobOn && !_accel) _sharedHours = local;
                else if (_sharedHours < 0f) _sharedHours = local;
                else _sharedHours += dt * r0;
            }
            else ClientWorld(now, local);
        }

        private void ClientWorld(float now, float local = -1f)
        {
            if (_hostAt > 0f) _sharedHours = _hostHours + (now - _hostAt) * Rate();
            else if (local >= 0f) _sharedHours = local;
        }

        private void PushSample(float now, bool force)
        {
            if (!force && now < _nextSample) return;
            _nextSample = now + 0.04f;
            _ring[_ringHead] = new Sample { T = now, Sum = _ownSum, World = _sharedHours };
            _ringHead = (_ringHead + 1) % _ring.Length;
            if (_ringN < _ring.Length) _ringN++;
        }

        /// <summary>The newest sample at least `back` seconds old (the oldest one if none is that old).</summary>
        private bool PickSample(float now, float back, out Sample s)
        {
            s = default;
            if (_ringN == 0) return false;
            for (int i = 1; i <= _ringN; i++)
            {
                var c = _ring[(_ringHead - i + _ring.Length) % _ring.Length];
                s = c;
                if (c.T <= now - back) return true;
            }
            return true; // the oldest one
        }

        private void StopWatching()
        {
            _accel = false; _calmSince = -1f; _prevLocal = -1f; _resetPrev = false; _winStep = 0f; _winDt = 0f; _ringN = 0;
        }

        private void ForgetAll(string why)
        {
            // asks this host still holds: the friends must not wait for them
            if (_queue.Count > 0 && _net.Mode == NetMode.Host) foreach (var a in _queue) Answer(a, AnsNotHere, 0f, 0f);
            _queue.Clear();
            bool had = _jobOn || _jumpPending;
            StopWatching();
            _jobOn = false; _jumpPending = false; _answerFor = 0; _sharedHours = -1f; _hostAt = 0f; _hostHours = -1f;
            // the normal speed is measured again in the next session (another save may run another day length)
            _maxScale = -1f; RatePerSecond = 0f;
            try { JobSync.OnJobEnd(0, 0f, false); } catch { }
            if (had) { Last = "job time stopped: " + why; CoopMod.Log("Job time: " + Last); }
        }

        // ---------------- a job ----------------
        private void StartJob(float now, float r0)
        {
            // the job began a little before its speed was noticed: measure it from just before
            float world = _sharedHours; double sum0 = _ownSum; float t0 = now;
            if (PickSample(now, LookBack, out var s))
            {
                t0 = s.T; sum0 = s.Sum;
                if (_net.Mode == NetMode.Host)
                {
                    // the host's own clock was the world's clock until now; if a friend's job moved it meanwhile, from there
                    world = _lastSetAt > s.T && _sharedHours >= 0f ? Mathf.Max(s.World, _sharedHours - (now - s.T) * r0) : s.World;
                    if (world >= 0f) _sharedHours = world + (now - s.T) * r0; // the friends are told the clock without this job's start
                }
                else world = Mathf.Max(s.World, _sharedHours - (now - s.T) * r0); // the host may have moved the world meanwhile
            }
            if (world < 0f) { try { world = GameManager.GetUniStorm().GetElapsedHours(); } catch { world = 0f; } }
            // a client whose last job is still being counted by the host goes on from where that job brought it
            if (_net.Mode == NetMode.Client && _jumpPending) world = Mathf.Max(world, _jumpTarget);
            _jobOn = true; _jobBase = world; _jobSum0 = sum0; _jobStartAt = t0;
            Jobs++;
            Last = $"a job started speeding up the clock at {now:0.0} s";
            Trace(FormattableString.Invariant($"job start: world={world:0.0000} looked back {now - t0:0.00} s"));
            try { JobSync.OnJobStart(); } catch { }
        }

        /// <summary>The job is over (or a sleep or a loading screen cuts it off): the world's clock goes to where it brought ours.</summary>
        private void FinishJob(float now, UniStormWeatherSystem uni, TimeOfDay tod, string why)
        {
            double own = _ownSum - _jobSum0;
            float target = _jobBase + (float)own;
            float jobMin = Mathf.Max(0f, (float)((own - (now - _jobStartAt) * Rate()) * 60.0));
            byte kind = 0; try { kind = JobSync.Kind; } catch { }
            _jobOn = false; _accel = false; _calmSince = -1f;
            LastJobMin = jobMin;
            bool counts = jobMin >= Tolerance * 60f;
            try { JobSync.OnJobEnd(kind, jobMin, counts); } catch { }
            Trace(FormattableString.Invariant($"job end ({why}): own {own * 60.0:0.0} min, job {jobMin:0.0} min, target {target:0.0000}"));
            // the host always settles: a friend's job may have moved the world's clock while this one ran, however short it was
            if (_net.Mode == NetMode.Host) { HostFinish(target, jobMin, kind, uni, tod, now, counts); return; }
            if (!counts) { Short++; Last = $"a short speed-up ({jobMin:0.0} game min): the world's clock stays"; return; }
            ClientAsk(target, jobMin, kind, uni, tod, now);
        }

        private void HostFinish(float target, float jobMin, byte kind, UniStormWeatherSystem uni, TimeOfDay tod, float now, bool counts = true)
        {
            float local = uni.GetElapsedHours();
            float before = _sharedHours >= 0f ? _sharedHours : local; // the world's clock as the friends were told it
            float world = Mathf.Max(before, target);
            if (world - before > LongestJob)
            {
                // not believable as a job: this game's clock is the world's clock, as it always was for the host
                world = local;
                CoopMod.Log($"Job time: a job of {jobMin:0} game min is not believable; the world's clock follows this game's");
            }
            try
            {
                // a friend's job moved the world past ours: our clock goes there too, even by a little (the friends were told it)
                if (world - local > HostCatchUp) SetClock(uni, tod, world - local, now);
                else if (local - world > Tolerance) world = local;                       // a step we did not count: our clock wins
            }
            catch (Exception e) { CoopMod.Log("Job time: moving this game's clock to the world's failed: " + e.Message); }
            _sharedHours = world;
            try { WorldSync.Instance?.SendTimeNow(); } catch { }
            float moved = (world - before) * 60f;
            LastAheadMin = jobMin;
            if (!counts)
            {
                Short++;
                Last = $"a short speed-up ({jobMin:0.0} game min): the world's clock stays" + (world - local > Tolerance ? " (this game's clock caught up with a friend's job)" : "");
            }
            else if (moved >= Tolerance * 60f)
            {
                Jumps++; LastJumpMin = moved;
                Announce(Protocol.HostId, _myName(), moved, kind, jobMin);
                Last = $"job of {jobMin:0} game min ({JobSync.KindName(kind)}) done: the world's clock moved on {moved:0} min for everybody";
                CoopMod.Log("Job time: " + Last);
                if (moved >= AnnounceFrom) Hud(JobSync.OwnLine(kind, jobMin, moved));
            }
            else
            {
                Already++;
                Last = $"job of {jobMin:0} game min ({JobSync.KindName(kind)}) done: a friend's job had already moved the world's clock past it";
                CoopMod.Log("Job time: " + Last);
            }
        }

        private void ClientAsk(float target, float jobMin, byte kind, UniStormWeatherSystem uni, TimeOfDay tod, float now)
        {
            float world = _sharedHours >= 0f ? _sharedHours : uni.GetElapsedHours();
            LastAheadMin = jobMin;
            if (target <= world + Tolerance)
            {
                Already++;
                Last = $"job of {jobMin:0} game min ({JobSync.KindName(kind)}) done: the world's clock is already past it";
                CoopMod.Log("Job time: " + Last);
                return;
            }
            if (target - world > LongestJob)
            {
                JumpsRefused++;
                Last = $"a job of {(target - world):0.0} h is not believable: this game follows the host's clock";
                CoopMod.Log("Job time: " + Last);
                return;
            }
            float local = uni.GetElapsedHours(), norm = 0f; int day = 0;
            try { norm = tod.GetNormalizedTime(); } catch { try { norm = uni.m_NormalizedTime; } catch { } }
            try { day = uni.GetDayNumber(); } catch { }
            Shift(ref norm, ref day, target - local);
            if (++_askId <= 0) _askId = 1;
            var w = _net.Begin(Msg.TimeJumpAsk);
            w.Put(target); w.Put(norm); w.Put(day); w.Put(jobMin);
            w.Put(_askId); w.Put(kind); // since 0.15 (read only if present)
            _net.Send(w, DeliveryMethod.ReliableOrdered);
            _jumpPending = true; _jumpTarget = target; _jumpAskedAt = now; _jumpDeadline = now + AnswerWait; _askMin = jobMin; _askKind = kind;
            JumpsAsked++;
            Last = FormattableString.Invariant($"job of {jobMin:0} game min ({JobSync.KindName(kind)}) done: asked the host to move the world's clock to {target:0.000} h");
            CoopMod.Log("Job time: " + Last);
        }

        /// <summary>Client: is the world's clock where our job asked it to be (or has the host given up)?</summary>
        private void SettleClient(float now)
        {
            if (!_jumpPending) return;
            if (_sharedHours >= 0f && _sharedHours >= _jumpTarget - Tolerance)
            {
                // the host's clock came before its answer (they travel on different channels): the answer still says how much it moved
                _jumpPending = false; JumpsDone++;
                _answerFor = _askId; _answerUntil = now + 20f;
                Last = $"the world's clock is where the job brought it ({_askMin:0} game min)";
                CoopMod.Log("Job time: " + Last);
            }
            else if (now > _jumpDeadline)
            {
                _jumpPending = false; JumpsRefused++;
                Last = "no answer from the host: this game follows the host's clock again (the job's time is not counted for the world)";
                CoopMod.Log("Job time: " + Last);
            }
        }

        // ---------------- messages ----------------
        private void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg == Msg.TimeJumpAsk && _net.Mode == NetMode.Host)
            {
                float h = r.GetFloat(), norm = r.GetFloat(); int day = r.GetInt(); float mins = r.GetFloat();
                int askId = r.AvailableBytes >= 4 ? r.GetInt() : 0;
                byte kind = r.AvailableBytes >= 1 ? r.GetByte() : (byte)0;
                OnAsk(new Ask { From = from, Id = askId, Target = h, Min = mins, Kind = kind, At = Time.realtimeSinceStartup });
            }
            else if (msg == Msg.TimeJumped && _net.Mode == NetMode.Client)
            {
                byte who = r.GetByte(); string name = r.GetString(); float mins = r.GetFloat();
                byte kind = r.AvailableBytes >= 1 ? r.GetByte() : (byte)0;
                float jobMin = r.AvailableBytes >= 4 ? r.GetFloat() : mins;
                if (who != _net.LocalId && mins >= AnnounceFrom) Hud(JobSync.FriendLine(name, kind, jobMin, mins));
                CoopMod.Log($"Job time: {name}'s job ({JobSync.KindName(kind)}, {jobMin:0} game min) moved the world's clock on {mins:0} game min");
            }
            else if (msg == Msg.JobAnswer && _net.Mode == NetMode.Client)
            {
                int askId = r.GetInt(); byte result = r.GetByte(); float world = r.GetFloat(); float moved = r.AvailableBytes >= 4 ? r.GetFloat() : 0f;
                OnAnswer(askId, result, world, moved);
            }
        }

        /// <summary>Host: a friend's job is over; the world's clock should be at least where it brought theirs.</summary>
        private void OnAsk(Ask a)
        {
            string who = NameOf(a.From);
            if (!InSession()) { Answer(a, AnsNotHere, 0f, 0f); CoopMod.Log($"Job time: {who} asked to move the clock, but this game is not in the shared world"); return; }
            UniStormWeatherSystem uni = null; TimeOfDay tod = null;
            try { uni = GameManager.GetUniStorm(); tod = GameManager.GetTimeOfDayComponent(); } catch { }
            if (!Active() || uni == null)
            {
                // loading a scene: moved as soon as this game is back in the world
                _queue.Add(a); QueuedAsks++;
                Answer(a, AnsQueued, 0f, 0f);
                CoopMod.Log($"Job time: {who}'s job ({a.Min:0} game min) waits until this game is back in the world");
                return;
            }
            ApplyAsk(a, uni, tod, Time.realtimeSinceStartup);
        }

        private void ApplyAsk(Ask a, UniStormWeatherSystem uni, TimeOfDay tod, float now)
        {
            string who = NameOf(a.From);
            try
            {
                // the friend's clock has gone on at normal speed since it asked (held there by its game, never set back):
                // so has the target (a few game seconds normally; the whole wait when the ask waited for a loading screen)
                a.Target += Mathf.Clamp(now - a.At, 0f, QueueKeep) * Rate(); a.At = now;
                float local = uni.GetElapsedHours();
                bool busy = _jobOn || _accel;
                float world = busy && _sharedHours >= 0f ? _sharedHours : local;
                float gain = a.Target - world;
                if (gain <= Tolerance)
                {
                    Already++;
                    Answer(a, AnsAlready, world, 0f);
                    CoopMod.Log($"Job time: {who}'s job ({JobSync.KindName(a.Kind)}, {a.Min:0} game min): the world's clock is already there");
                    return;
                }
                if (gain > LongestJob)
                {
                    JumpsRefused++;
                    Answer(a, AnsTooFar, world, 0f);
                    CoopMod.Log($"Job time: {who} asked to move the clock {gain:0.0} h on: not believable as a job, not done");
                    return;
                }
                // under a job of our own our clock must not jump: the world's clock (what the friends are told) moves now,
                // ours follows when our job ends
                if (busy) _sharedHours = a.Target;
                else { SetClock(uni, tod, a.Target - local, now); _sharedHours = a.Target; }
                try { WorldSync.Instance?.SendTimeNow(); } catch { }
                float moved = gain * 60f;
                Jumps++; LastJumpMin = moved;
                Announce(a.From, who, moved, a.Kind, a.Min);
                Answer(a, AnsMoved, a.Target, moved);
                Last = $"{who}'s job ({JobSync.KindName(a.Kind)}, {a.Min:0} game min): the world's clock moved on {moved:0} min" + (busy ? " (this game's own clock follows when its job ends)" : "");
                CoopMod.Log("Job time: " + Last);
                if (moved >= AnnounceFrom) Hud(JobSync.FriendLine(who, a.Kind, a.Min, moved));
            }
            catch (Exception e) { Answer(a, AnsNotHere, 0f, 0f); CoopMod.Log($"Job time: moving the clock on for {who} failed: {e.Message}"); }
        }

        private void RunQueue(UniStormWeatherSystem uni, TimeOfDay tod, float now)
        {
            if (_queue.Count == 0) return;
            var list = _queue.ToArray(); _queue.Clear();
            foreach (var a in list) ApplyAsk(a, uni, tod, now);
        }

        private void ExpireQueue(float now)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (now - _queue[i].At <= QueueKeep) continue;
                Answer(_queue[i], AnsNotHere, 0f, 0f);
                CoopMod.Log($"Job time: {NameOf(_queue[i].From)}'s job waited too long for this game to be back in the world; not counted");
                _queue.RemoveAt(i);
            }
        }

        /// <summary>Host: tell the friend who asked what became of it (askId 0 = an ask without id: nobody waits for an answer).</summary>
        private void Answer(Ask a, byte result, float world, float moved)
        {
            if (a.Id == 0) return;
            try
            {
                var w = _net.Begin(Msg.JobAnswer);
                w.Put(a.Id); w.Put(result); w.Put(world); w.Put(moved);
                _net.SendTo(a.From, w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { CoopMod.Log("Job time: answer failed: " + e.Message); }
        }

        /// <summary>Client: the host's answer to our ask.</summary>
        private void OnAnswer(int askId, byte result, float world, float moved)
        {
            float now = Time.realtimeSinceStartup;
            if (!_jumpPending && askId == _answerFor && askId != 0 && now < _answerUntil)
            {
                _answerFor = 0;
                if (result == AnsMoved && moved >= AnnounceFrom) Hud(JobSync.OwnLine(_askKind, _askMin, moved));
                CoopMod.Log($"Job time: the host's answer came after its clock: {(result == AnsMoved ? $"moved {moved:0} game min" : "answer " + result)}");
                return;
            }
            if (!_jumpPending || askId != _askId) { CoopMod.Log($"Job time: an answer to an older ask ({askId}, {result}) came late; ignored"); return; }
            _answerFor = 0;
            switch (result)
            {
                case AnsMoved:
                case AnsAlready:
                    // the world's clock is (at least) there now: take it as the host's clock until its next word
                    float heard = _hostAt > 0f ? _hostHours + (now - _hostAt) * Rate() : world;
                    if (world > heard) { _hostHours = world; _hostAt = now; _sharedHours = world; }
                    _jumpPending = false;
                    if (result == AnsMoved)
                    {
                        JumpsDone++;
                        Last = $"the host moved the world's clock on {moved:0} game min (job of {_askMin:0} game min)";
                        if (moved >= AnnounceFrom) Hud(JobSync.OwnLine(_askKind, _askMin, moved));
                    }
                    else { Already++; Last = $"job of {_askMin:0} game min: the world's clock was already past it"; }
                    CoopMod.Log("Job time: " + Last);
                    break;
                case AnsQueued:
                    _jumpDeadline = now + QueuedWait;
                    Last = "the host is loading: it moves the world's clock as soon as it is back";
                    CoopMod.Log("Job time: " + Last);
                    break;
                default:
                    _jumpPending = false; JumpsRefused++;
                    Last = result == AnsTooFar ? "the host did not believe a job that long: this game follows the host's clock again"
                                               : "the host is not in the shared world: this game follows the host's clock again (the job's time is not counted for the world)";
                    CoopMod.Log("Job time: " + Last);
                    break;
            }
        }

        /// <summary>Host: tell everybody whose job moved the clock, what it was and by how much.</summary>
        private void Announce(byte who, string name, float mins, byte kind, float jobMin)
        {
            if (_net.Mode != NetMode.Host) return;
            var w = _net.Begin(Msg.TimeJumped);
            w.Put(who); w.Put(name ?? "?"); w.Put(mins);
            w.Put(kind); w.Put(jobMin); // since 0.15 (read only if present)
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        // ---------------- helpers ----------------
        /// <summary>Move this game's clock by `delta` hours the way the time sync does (elapsed hours, day, time of day).</summary>
        private void SetClock(UniStormWeatherSystem uni, TimeOfDay tod, float delta, float now)
        {
            float h = uni.GetElapsedHours(), norm = 0f; int day = 0;
            try { norm = tod != null ? tod.GetNormalizedTime() : uni.m_NormalizedTime; } catch { try { norm = uni.m_NormalizedTime; } catch { } }
            try { day = uni.GetDayNumber(); } catch { }
            Shift(ref norm, ref day, delta);
            uni.SetElapsedHours(h + delta);
            if (uni.GetDayNumber() != day) uni.SetDayNumber(day);
            if (tod != null) tod.SetNormalizedTime(norm, true); else uni.SetNormalizedTime(norm, true);
            _prevLocal = -1f; _resetPrev = true; _lastSetAt = now; // that change is no job of ours
            Trace(FormattableString.Invariant($"this game's clock moved by {delta * 60f:0.0} min"));
        }

        /// <summary>Time of day and day number `deltaHours` later (or earlier).</summary>
        private static void Shift(ref float norm, ref int day, float deltaHours)
        {
            norm += deltaHours / 24f;
            int guard = 0;
            while (norm >= 1f && guard++ < 1000) { norm -= 1f; day++; }
            while (norm < 0f && guard++ < 1000) { norm += 1f; day--; }
        }

        private string NameOf(byte id) => _net.Remotes.TryGetValue(id, out var ri) && !string.IsNullOrEmpty(ri.Name) ? ri.Name : L.T($"Oyuncu {id}", $"Player {id}");

        private static void Hud(string s)
        {
            CoopMod.Log("HUD: " + s);
            try { if (WorldSync.InGame()) HUDMessage.AddMessage(s, 5f, false, true); } catch { }
        }

        /// <summary>F8 (or the harness): stop a wait. Since 0.14.4 nobody waits, so this only answers "nothing to stop".</summary>
        internal bool Abort()
        {
            if (!Busy) return false;
            Aborted++;
            Busy = false; LeftSeconds = 0f;
            Last = "wait over: F8";
            CoopMod.Log("Job time: " + Last);
            return true;
        }

        /// <summary>
        /// Test harness: a job of `minutes` game minutes has just ended, the way a real one leaves things (this game's
        /// clock ahead of the world's by its time), counted through the same path as a real job. Null = done, else why not.
        /// </summary>
        internal string Simulate(float minutes, byte kind)
        {
            if (!Active()) return "not playing together in the shared world right now";
            if (_jobOn || _accel) return "a job is running";
            if (_jumpPending) return "an earlier job is still waiting for the host's answer";
            if (minutes < 1f || minutes > LongestJob * 60f) return "minutes must be 1.." + (LongestJob * 60f).ToString("0");
            var uni = GameManager.GetUniStorm(); var tod = GameManager.GetTimeOfDayComponent();
            if (uni == null) return "no clock";
            float now = Time.realtimeSinceStartup, local = uni.GetElapsedHours();
            float world = _sharedHours >= 0f ? _sharedHours : local;
            float target = world + minutes / 60f;
            Simulated++;
            try { JobSync.OnJobStart(); JobSync.Kind = kind; } catch { }
            SetClock(uni, tod, target - local, now);
            try { JobSync.OnJobEnd(kind, minutes, true); } catch { }
            LastJobMin = minutes;
            if (_net.Mode == NetMode.Host) HostFinish(target, minutes, kind, uni, tod, now);
            else ClientAsk(target, minutes, kind, uni, tod, now);
            return null;
        }

        internal void WriteState(System.Text.StringBuilder sb)
        {
            bool on = false; try { on = _on(); } catch { }
            sb.Append("work_setting: ").Append(on ? "on" : "off").Append(" active=").Append(Active()).Append('\n');
            sb.Append("work_rate: ").Append(FormattableString.Invariant($"{RatePerSecond * 60f:0.000} game min per real s (day {(RatePerSecond > 0 ? 24f / RatePerSecond / 60f : 0):0.0} real min)")).Append('\n');
            float local = -1f; try { local = GameManager.GetUniStorm().GetElapsedHours(); } catch { }
            float ahead = local >= 0f && _sharedHours >= 0f ? (local - _sharedHours) * 60f : 0f;
            sb.Append("work_now: ").Append(FormattableString.Invariant($"accel={_accel} job={_jobOn} busy={Busy} jump_pending={_jumpPending} ahead_min={ahead:0.0}")).Append('\n');
            sb.Append("work_clock: ").Append(FormattableString.Invariant($"local={local:0.0000} world={_sharedHours:0.0000} host_heard={_hostHours:0.0000} ({(_hostAt > 0f ? Time.realtimeSinceStartup - _hostAt : -1f):0.0} s ago) scale_max={_maxScale:0.0000}")).Append('\n');
            if (_jobOn) sb.Append("work_job: ").Append(FormattableString.Invariant($"base={_jobBase:0.0000} own_min={(_ownSum - _jobSum0) * 60.0:0.0} gain_min={JobGainMin():0.0} kind={JobSync.KindName(JobSync.Kind)}")).Append('\n');
            if (_jumpPending) sb.Append("work_ask: ").Append(FormattableString.Invariant($"id={_askId} target={_jumpTarget:0.0000} job_min={_askMin:0} waiting {Time.realtimeSinceStartup - _jumpAskedAt:0.0} s")).Append('\n');
            if (_queue.Count > 0) sb.Append("work_queue: ").Append(_queue.Count).Append(" friend job(s) wait for this game to be back in the world\n");
            sb.Append("work_counts: ").Append($"jobs={Jobs} jumps={Jumps} asked={JumpsAsked} done={JumpsDone} refused={JumpsRefused} already={Already} queued={QueuedAsks} short={Short} simulated={Simulated} set_by_sync={SetBySync} last_job_min={LastJobMin:0} last_jump_min={LastJumpMin:0}").Append('\n');
            sb.Append("work_last: ").Append(Last).Append('\n');
            foreach (var t in _trace) sb.Append("work_trace: ").Append(t).Append('\n');
        }
    }
}
