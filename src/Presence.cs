using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Presence (0.15): the small signs that make a friend a person in the world rather than a moving figure.
    ///  - their steps are heard at their feet, on the surface they walk on, and leave prints in the snow;
    ///  - their name shows when the crosshair is on them (the game's own hover text);
    ///  - their breath shows in the cold;
    ///  - they are on the in-game map (PresenceMap.cs).
    /// Everything is worked out HERE from what this game already knows of a friend (the drawn figure's movement, the
    /// player state, the names of the session): nothing new goes over the network, so it works with a friend on an
    /// older build and cannot disagree between games. Nothing runs outside a session (the test figure counts as one).
    /// Each part switches itself off after a failure in the game's code, says so once and is counted in the state dump.
    /// </summary>
    internal static partial class Presence
    {
        // ---- switches (statics, no settings entry: the settings belong to the menu package; test commands flip them) ----
        internal static bool StepsOn = true, PrintsOn = true, BreathOn = true, NamesOn = false, MapOn = false, VoiceNodOn = true; // names and map markers: off unless the player turns them on (owner's choice; settings ArkadasAdlari, HaritadaArkadaslar)
        /// <summary>The game's event for a person's step. The surface comes from the material switch set on the emitter before it.</summary>
        internal static string StepEvent = "PLAY_FOOTSTEPS";
        private const string StepEventFallback = "PLAY_ENTITYFOOTSTEP";
        /// <summary>How far a running friend's steps are played (m). Walking 3/4 of it, crouched 2/5: the event has one loudness.</summary>
        internal static float StepRange = 22f;
        internal const float NameRange = 30f;

        private const float WalkStride = 0.75f, RunStride = 1.1f, CrouchStride = 0.6f, RunSpeed = 3.2f, MoveSpeed = 0.35f;

        private sealed class Walker
        {
            public byte Id;
            public Transform Root;          // the drawn body this frame (null = not drawn here)
            public bool Has;                // Last is a position of the same walk
            public Vector3 Last;
            public float Acc, Speed, LastSound;
            public bool Left;
            public bool Crouch, Lying, Away;
            public byte Downed, Sleep;
            public int Steps, Sounds, Prints;
            public string Tag = "-";
            public bool Talks;
            public float NextNod, NextBreath;
            public FootstepTrail Trail; public string TrailScene;
            public GameObject BreathGo; public object BreathPs; public int BreathKind;
        }

        private static CoopMod _mod;
        private static readonly Dictionary<byte, Walker> _walkers = new();
        private static readonly List<byte> _ids = new();
        private static readonly List<byte> _gone = new();
        private static float _nextIds, _nextState;
        private static Transform _previewRoot; private static float _nextPreviewLook;
        private static bool _wasActive;
        private static string _scene, _outdoorScene; private static bool _outdoor;
        private static readonly HashSet<string> _said = new();

        // counters for the state dump
        internal static int StepsSeen, StepsPlayed, StepsFar, StepsFailed, PrintsMade, PrintsSkipped, Breaths, Errors;
        internal static string LastError = "-", LastStep = "-";

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnRemoteLeft += id => { try { Forget(id); } catch { } };
            mod.Net.OnStopped += () => { try { ForgetAll(); MapClose("the session ended"); } catch { } };
            CoopMod.AddTick("Presence", Tick);
            CoopMod.AddLateTick("Presence names", NameTick);
            RegisterCommands();
            CoopMod.Log("Presence: friends' steps, names, breath and map markers are ready (nothing is sent: all from what this game sees)");
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Presence: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static bool Active()
        {
            try { return _mod != null && (_mod.Net.Mode != NetMode.Off || _mod.Players.PreviewOn); } catch { return false; }
        }

        /// <summary>The name a friend goes by here (the test figure is "Test").</summary>
        internal static string NameOf(byte id)
        {
            try
            {
                if (_mod.Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name;
                if (id == RemotePlayers.PreviewId && _mod.Players.PreviewOn) return "Test";
            }
            catch { }
            return L.T("Oyuncu ", "Player ") + id;
        }

        /// <summary>Is that friend being heard through the voice chat right now (asked of the voice module once a frame).</summary>
        internal static bool Talking(byte id) => _walkers.TryGetValue(id, out var w) && w.Talks;

        private static void Forget(byte id)
        {
            if (!_walkers.TryGetValue(id, out var w)) return;
            try { if (w.BreathGo != null) UnityEngine.Object.Destroy(w.BreathGo); } catch { }
            _walkers.Remove(id);
            _ids.Remove(id);
        }

        private static void ForgetAll()
        {
            _gone.Clear(); _gone.AddRange(_walkers.Keys);
            foreach (var id in _gone) Forget(id);
            _ids.Clear(); _nextIds = 0f;
        }

        // =====================================================================================
        // every frame
        // =====================================================================================
        private static void Tick(string scene)
        {
            bool active = scene != null && Active();
            if (!active)
            {
                if (_wasActive) { _wasActive = false; foreach (var w in _walkers.Values) { w.Has = false; w.Root = null; } NameClear(); }
                MapTick(null);
                return;
            }
            _wasActive = true;
            float now = Time.realtimeSinceStartup;
            if (scene != _scene)
            {
                // a new scene: the old walk is over, the trails belonged to the old scene's snow
                _scene = scene;
                foreach (var w in _walkers.Values) { w.Has = false; w.Trail = null; w.TrailScene = null; }
            }
            if (now >= _nextIds) { _nextIds = now + 1f; RefreshIds(); }
            if (now >= _nextState) { _nextState = now + 0.2f; RefreshStates(scene); }

            Vector3 ear = default; bool haveEar = false;
            try { var me = GameManager.GetPlayerTransform(); if (me != null) { ear = me.position; haveEar = true; } } catch { }
            float dt = Mathf.Max(Time.unscaledDeltaTime, 0.001f);

            for (int i = 0; i < _ids.Count; i++)
            {
                if (!_walkers.TryGetValue(_ids[i], out var w)) continue;
                try
                {
                    w.Root = RootOf(w.Id);
                    if (w.Root == null) { w.Has = false; continue; }
                    Walk(w, scene, dt, now, ear, haveEar);
                    if (BreathOn && haveEar) Breathe(w, scene, now, ear);
                    try { w.Talks = _mod.Voice != null && _mod.Voice.Talking(w.Id); } catch { w.Talks = false; }
                    if (VoiceNodOn && w.Talks && now >= w.NextNod)
                    {
                        // a small nod while they talk: the only sign of a voice this figure can give
                        w.NextNod = now + 1.4f;
                        try { FigureEvents.Pulse(w.Id, FigureEvents.Nod); } catch { }
                    }
                }
                catch (Exception e) { Oops("following a friend", e); }
            }
            MapTick(scene);
        }

        private static void RefreshIds()
        {
            try
            {
                _gone.Clear();
                var ids = _mod.Players.Ids();
                if (_mod.Players.PreviewOn) ids.Add(RemotePlayers.PreviewId);
                foreach (var id in _walkers.Keys) if (!ids.Contains(id)) _gone.Add(id);
                foreach (var id in _gone) Forget(id);
                _ids.Clear();
                foreach (var id in ids)
                {
                    if (!_walkers.ContainsKey(id)) _walkers[id] = new Walker { Id = id };
                    if (!_ids.Contains(id)) _ids.Add(id);
                }
            }
            catch (Exception e) { Oops("listing the friends", e); }
        }

        // crouched, lying, downed, asleep, away: asked a few times a second (the lists are made anew on every call)
        private static void RefreshStates(string scene)
        {
            try
            {
                foreach (var b in _mod.Players.Bodies(scene))
                    if (_walkers.TryGetValue(b.Id, out var w)) { w.Crouch = b.Crouch; w.Lying = b.Lying; }
                foreach (var s in _mod.Players.Snapshot())
                    if (_walkers.TryGetValue(s.Id, out var w)) { w.Downed = s.Downed; w.Sleep = s.Sleep; w.Away = s.Away; }
                if (_mod.Players.PreviewOn && _walkers.TryGetValue(RemotePlayers.PreviewId, out var p))
                {
                    // the test figure is not in those lists: its pose is in its state line
                    string line = _mod.Players.PreviewLine() ?? "";
                    p.Crouch = line.Contains(" pose=crouch"); p.Downed = line.Contains(" pose=down") ? (byte)1 : (byte)0;
                    p.Sleep = line.Contains(" pose=sleep") ? (byte)1 : (byte)0; p.Lying = p.Downed != 0 || p.Sleep == 1; p.Away = false;
                }
            }
            catch (Exception e) { Oops("reading the friends' states", e); }
        }

        private static Transform RootOf(byte id)
        {
            if (id != RemotePlayers.PreviewId || _mod.Net.Remotes.ContainsKey(id)) return _mod.Players.RootOf(id);
            // the test figure has no accessor of its own: found by the name RemotePlayers gives it, looked for now and then
            bool alive = false;
            try { alive = _previewRoot != null && _previewRoot.gameObject.activeSelf; } catch { }
            if (alive) return _previewRoot;
            float now = Time.realtimeSinceStartup;
            if (now < _nextPreviewLook) return null;
            _nextPreviewLook = now + 1f;
            try { var go = GameObject.Find("TLDCoop_Player_" + RemotePlayers.PreviewId); _previewRoot = go != null ? go.transform : null; } catch { _previewRoot = null; }
            return _previewRoot;
        }

        // =====================================================================================
        // steps: counted from the figure's real movement, played at its feet
        // =====================================================================================
        private static void Walk(Walker w, string scene, float dt, float now, Vector3 ear, bool haveEar)
        {
            var p = w.Root.position;
            if (!w.Has) { w.Has = true; w.Last = p; w.Acc = 0f; w.Speed = 0f; return; }
            float dx = p.x - w.Last.x, dz = p.z - w.Last.z;
            float d = MathF.Sqrt(dx * dx + dz * dz);
            w.Last = p;
            if (d > 2.5f) { w.Acc = 0f; w.Speed = 0f; return; }      // put somewhere else (the figure jumps beyond 8 m, a door, a lift): not a stride
            w.Speed += (d / dt - w.Speed) * 0.2f;
            if (w.Lying) { w.Acc = 0f; return; }
            if (w.Speed < MoveSpeed) return;                         // the figure settling on its spot is not walking
            w.Acc += d;
            bool run = !w.Crouch && w.Speed > RunSpeed;
            float stride = Stride(w.Crouch, run);
            if (w.Acc < stride) return;
            w.Acc %= stride;
            w.Left = !w.Left; w.Steps++; StepsSeen++;
            if (!haveEar) return;
            float range = w.Crouch ? StepRange * 0.4f : run ? StepRange : StepRange * 0.75f;
            float ex = p.x - ear.x, ey = p.y - ear.y, ez = p.z - ear.z;
            float d2 = ex * ex + ey * ey + ez * ez;
            if (d2 > range * range) { StepsFar++; return; }
            float yaw = 0f; try { yaw = w.Root.eulerAngles.y; } catch { }
            bool outdoor = Outdoor(scene);
            string tag = SurfaceAt(p, outdoor);
            w.Tag = tag;
            if (StepsOn && now - w.LastSound >= 0.16f)
            {
                w.LastSound = now;
                if (PlayStep(w, p, tag)) { w.Sounds++; StepsPlayed++; LastStep = FormattableString.Invariant($"player {w.Id} on {tag} at {MathF.Sqrt(d2):0.0} m ({(w.Crouch ? "crouched" : run ? "running" : "walking")})"); }
                else StepsFailed++;
            }
            if (PrintsOn && outdoor && IsSnow(tag)) Print(w, scene, p, yaw);
        }

        // The local player's own step lengths, read once from the game's step component: a friend then steps at the
        // game's cadence. Values that make no sense (or no component) leave the mod's own.
        private static float _walkStride = WalkStride, _runStride = RunStride, _crouchStride = CrouchStride; private static bool _strideRead;
        internal static string StrideText = "own";
        private static float Stride(bool crouch, bool run)
        {
            if (!_strideRead)
            {
                try
                {
                    var fs = GameManager.GetFootStepSoundsComponent();
                    if (fs != null)
                    {
                        _strideRead = true;
                        float wk = fs.m_WalkStepDistance, sp = fs.m_SprintStepDistance, cr = fs.m_CrouchWalkStepDistance;
                        if (wk > 0.3f && wk < 3f) _walkStride = wk;
                        if (sp > 0.3f && sp < 4f) _runStride = sp;
                        if (cr > 0.2f && cr < 3f) _crouchStride = cr;
                        StrideText = FormattableString.Invariant($"game walk={wk:0.00} sprint={sp:0.00} crouch={cr:0.00}");
                    }
                }
                catch { _strideRead = true; }
            }
            return crouch ? _crouchStride : run ? _runStride : _walkStride;
        }

        private static bool PlayStep(Walker w, Vector3 p, string tag)
        {
            try
            {
                var go = GameSound.Emitter("step:" + w.Id, new Vector3(p.x, p.y + 0.05f, p.z));
                if (go == null) return false;
                GameSound.Surface(tag, go);
                if (GameSound.Play(StepEvent, go) != 0) return true;
                // the player's own step event may not play on another object: the game's step for "entities" is tried once
                if (StepEvent != StepEventFallback && _said.Add("step fallback"))
                {
                    if (GameSound.Play(StepEventFallback, go) != 0)
                    {
                        CoopMod.Log($"Presence: {StepEvent} did not play at a friend's feet, {StepEventFallback} does: used from now on");
                        StepEvent = StepEventFallback;
                        return true;
                    }
                }
                return false;
            }
            catch (Exception e) { Oops("playing a step", e); return false; }
        }

        private static bool Outdoor(string scene)
        {
            if (scene == _outdoorScene) return _outdoor;
            _outdoorScene = scene; _outdoor = true;
            try { var we = GameManager.GetWeatherComponent(); if (we != null) _outdoor = !we.IsIndoorScene(); }
            catch { try { _outdoor = GameManager.IsOutDoorsScene(scene); } catch { } }
            return _outdoor;
        }

        private static bool _tagBroken;
        /// <summary>What the game calls the ground there (its material tag, the one its own steps use); snow outdoors and wood indoors if it does not say.</summary>
        private static string SurfaceAt(Vector3 p, bool outdoor)
        {
            if (!_tagBroken)
            {
                try
                {
                    string t = Utils.GetMaterialTagUnderPosition(new Vector3(p.x, p.y + 0.3f, p.z));
                    if (!string.IsNullOrEmpty(t) && t != "Untagged") return t;
                }
                catch (Exception e) { _tagBroken = true; Oops("asking the game for the ground's material", e); }
            }
            return outdoor ? "Snow" : "Wood";
        }

        private static bool IsSnow(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            return tag.IndexOf("snow", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // =====================================================================================
        // prints in the snow: a trail of the friend's own in the game's footprint system (the one animals use)
        // =====================================================================================
        private static bool _printsBroken;
        private static void Print(Walker w, string scene, Vector3 p, float yaw)
        {
            if (_printsBroken) return;
            try
            {
                var mgr = GameManager.GetFootstepTrailManager();
                if (mgr == null) { PrintsSkipped++; return; }
                float yr = yaw * 0.017453292f, side = w.Left ? -0.11f : 0.11f;
                // the foot is beside the middle of the body: right = (cos yaw, 0, -sin yaw)
                var foot = new Vector3(p.x + MathF.Cos(yr) * side, p.y + 0.9f, p.z - MathF.Sin(yr) * side);
                if (!Physics.Raycast(foot, Vector3.down, out var hit, 2.2f, ~0, QueryTriggerInteraction.Ignore)) { PrintsSkipped++; return; }
                float minY = 0.5f; try { minY = mgr.m_MinGroundNormalYForPlacement; } catch { }
                if (hit.normal.y < minY || MathF.Abs(hit.point.y - p.y) > 0.6f) { PrintsSkipped++; return; }
                if (w.Trail == null || w.TrailScene != scene)
                {
                    // "transient": the game does not write such trails into the save, and wears them away as its animals' trails
                    w.Trail = new FootstepTrail(FootstepTrailType.AiTransient, SnowImprintType.HumanFootprint);
                    w.TrailScene = scene;
                    mgr.AddFootstepTrail(w.Trail, false);
                    if (_said.Add("trail")) CoopMod.Log("Presence: a friend's footprints go into a trail of their own in the game's footprint system");
                }
                w.Trail.AddFootstep(p, hit.point, hit.normal, yaw, w.Left, 0, 0f);
                w.Prints++; PrintsMade++;
            }
            catch (Exception e)
            {
                _printsBroken = true; w.Trail = null;
                Oops("leaving a footprint (footprints are off from now on)", e);
            }
        }

        // =====================================================================================
        // breath in the cold: the game's own breath puff (the local player's prefab), at the friend's mouth
        // =====================================================================================
        private static bool _breathBroken;
        private static Type _psType; private static System.Reflection.MethodInfo _psPlay; private static bool _psLooked;

        private static void Breathe(Walker w, string scene, float now, Vector3 ear)
        {
            if (_breathBroken || now < w.NextBreath) return;
            w.NextBreath = now + (w.Speed > RunSpeed ? 1.6f : 3.6f) + (w.Id % 4) * 0.2f;
            try
            {
                var p = w.Root.position;
                float ex = p.x - ear.x, ez = p.z - ear.z;
                if (ex * ex + ez * ez > 25f * 25f) { HideBreath(w); return; }
                var br = GameManager.GetBreathComponent(); var we = GameManager.GetWeatherComponent();
                if (br == null || we == null) return;
                float temp = we.GetCurrentTemperature();
                int kind = temp <= br.m_FreezingBreathTempThreshold ? 3 : temp <= br.m_VeryColdBreathTempThreshold ? 2 : temp <= br.m_ColdBreathTempThreshold ? 1 : 0;
                if (kind == 0) { HideBreath(w); return; }
                if (w.BreathGo == null || w.BreathKind != kind)
                {
                    HideBreath(w);
                    try { if (w.BreathGo != null) UnityEngine.Object.Destroy(w.BreathGo); } catch { }
                    w.BreathGo = null; w.BreathPs = null;
                    var prefab = kind == 3 ? br.m_BreathFreezingPrefab : kind == 2 ? br.m_BreathVeryColdPrefab : br.m_BreathColdPrefab;
                    if (prefab == null) return;
                    w.BreathGo = UnityEngine.Object.Instantiate(prefab);
                    w.BreathGo.name = "TLDCoop_Breath_" + w.Id;
                    w.BreathKind = kind;
                    w.BreathPs = ParticlesOf(w.BreathGo);
                }
                float h = w.Lying ? 0.25f : w.Crouch ? 1.0f : 1.58f;
                var t = w.BreathGo.transform;
                var f = w.Root.forward;
                t.position = new Vector3(p.x + f.x * 0.2f, p.y + h, p.z + f.z * 0.2f);
                t.rotation = w.Root.rotation;
                if (!w.BreathGo.activeSelf) w.BreathGo.SetActive(true);
                if (w.BreathPs != null && _psPlay != null) _psPlay.Invoke(w.BreathPs, null);
                else { w.BreathGo.SetActive(false); w.BreathGo.SetActive(true); } // a puff that plays when it wakes
                Breaths++;
            }
            catch (Exception e) { _breathBroken = true; HideBreath(w); Oops("showing a friend's breath (breath is off from now on)", e); }
        }

        private static void HideBreath(Walker w)
        {
            try { if (w.BreathGo != null && w.BreathGo.activeSelf) w.BreathGo.SetActive(false); } catch { }
        }

        // The particle module is not among the assemblies this mod is built against: reached by name at run time.
        private static object ParticlesOf(GameObject go)
        {
            try
            {
                if (!_psLooked)
                {
                    _psLooked = true;
                    _psType = Type.GetType("UnityEngine.ParticleSystem, UnityEngine.ParticleSystemModule");
                    _psPlay = _psType?.GetMethod("Play", Type.EmptyTypes);
                }
                if (_psType == null || _psPlay == null) return null;
                var c = go.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.From(_psType), true);
                return c == null ? null : Activator.CreateInstance(_psType, c.Pointer);
            }
            catch { return null; }
        }

        // =====================================================================================
        // names: the game's hover text while the crosshair is on a friend
        // =====================================================================================
        internal static int NamesShown; internal static string NameNow = "-", NameMode = "hover";
        internal static int HoverState = (int)HoverTextState.None;
        private static bool _hoverShown, _hoverBroken; private static string _hoverText;
        private static Panel_HUD _hud; private static float _nextHudLook, _nextSight, _nextHudLine;
        private static byte _lookId = 255, _lastLineId = 255; private static bool _sightOk;

        private static void NameTick()
        {
            if (!_wasActive) return;
            try
            {
                byte id = 255; float dist = 0f;
                if (NamesOn && NameMode != "off" && !Overlay()) id = LookedAt(out dist);
                if (id == 255) { NameClear(); return; }
                if (!_walkers.TryGetValue(id, out var w)) return;
                string text = NameText(w);
                NameNow = FormattableString.Invariant($"{text} ({dist:0.0} m)");
                if (NameMode == "hover" && !_hoverBroken) { if (ShowHover(w, text)) return; }
                // the short line instead: once per look, not while the eyes stay on them
                float now = Time.realtimeSinceStartup;
                if (id != _lastLineId || now >= _nextHudLine)
                {
                    _lastLineId = id; _nextHudLine = now + 8f; NamesShown++;
                    try { HUDMessage.AddMessage(text, 2f, false, true); } catch { }
                }
            }
            catch (Exception e) { Oops("showing a friend's name", e); }
        }

        private static bool Overlay()
        {
            try { return InterfaceManager.IsOverlayActiveImmediate(); } catch { return false; }
        }

        /// <summary>The name, and one word on what they are doing when that matters.</summary>
        internal static string NameText(byte id) => _walkers.TryGetValue(id, out var w) ? NameText(w) : NameOf(id);
        private static string NameText(Walker w)
        {
            string n = NameOf(w.Id);
            if (w.Downed != 0) return n + L.T(" — yerde: F3'ü basılı tut", " — downed: hold F3");
            if (w.Sleep == 1) return n + L.T(" — uyuyor", " — sleeping");
            if (w.Sleep == 2) return n + L.T(" — dinleniyor", " — resting");
            if (w.Away) return n + L.T(" — uzakta", " — away");
            if (w.Talks) return n + L.T(" — konuşuyor", " — talking");
            return n;
        }

        /// <summary>
        /// Which friend the crosshair is on (255 = none). The figures have no colliders, so it is worked out: the line of
        /// sight against a body-sized shape at each figure, then one ray of the game's physics to see that nothing is in between.
        /// </summary>
        private static byte LookedAt(out float dist)
        {
            dist = 0f;
            Transform cam = null;
            try { var c = GameManager.GetVpFPSCamera(); if (c != null) cam = c.transform; } catch { }
            if (cam == null) return 255;
            var o = cam.position; var dir = cam.forward;
            byte best = 255; float bestT = NameRange;
            for (int i = 0; i < _ids.Count; i++)
            {
                if (!_walkers.TryGetValue(_ids[i], out var w) || w.Root == null) continue;
                Vector3 p;
                try { p = w.Root.position; } catch { continue; }
                // standing: a line from the shins to the head; lying: a low, wide shape around the spot
                float lo = w.Lying ? 0.3f : 0.25f, hi = w.Lying ? 0.3f : w.Crouch ? 1.1f : 1.7f, radius = w.Lying ? 0.9f : 0.42f;
                // nearest point of the ray to the upright segment: clamp the height the ray passes at
                float rx = p.x - o.x, rz = p.z - o.z;
                float t = rx * dir.x + rz * dir.z;                                  // along the ray, flat part first
                float flat = dir.x * dir.x + dir.z * dir.z;
                if (flat > 1e-4f) t /= flat; else t = (p.y + (lo + hi) * 0.5f - o.y) * (dir.y >= 0f ? 1f : -1f);
                if (t < 0.4f || t > NameRange) continue;
                float hx = o.x + dir.x * t, hy = o.y + dir.y * t, hz = o.z + dir.z * t;
                float cy = Mathf.Clamp(hy, p.y + lo, p.y + hi);
                float ddx = hx - p.x, ddy = hy - cy, ddz = hz - p.z;
                float miss = MathF.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                if (miss > radius + t * 0.006f) continue;                             // a little kinder far away
                if (t < bestT) { bestT = t; best = w.Id; }
            }
            if (best == 255) { _lookId = 255; return 255; }
            float now = Time.realtimeSinceStartup;
            if (best != _lookId || now >= _nextSight)
            {
                // is a wall, a hill or a tree in between? asked ten times a second at most; the ray starts beyond the player's own body
                _lookId = best; _nextSight = now + 0.1f; _sightOk = true;
                try
                {
                    float len = bestT - 0.6f - 0.5f;
                    if (len > 0.2f && Physics.Raycast(new Vector3(o.x + dir.x * 0.6f, o.y + dir.y * 0.6f, o.z + dir.z * 0.6f), dir, out _, len, ~0, QueryTriggerInteraction.Ignore)) _sightOk = false;
                }
                catch { }
            }
            dist = bestT;
            return _sightOk ? best : (byte)255;
        }

        private static Panel_HUD Hud()
        {
            float now = Time.realtimeSinceStartup;
            if (_hud == null && now >= _nextHudLook) { _nextHudLook = now + 2f; try { _hud = InterfaceManager.GetPanel<Panel_HUD>(); } catch { } }
            return _hud;
        }

        private static bool ShowHover(Walker w, string text)
        {
            var hud = Hud();
            if (hud == null) return false;
            try
            {
                GameObject mine = w.Root.gameObject;
                // the game has something of its own under the crosshair (an item in front of the friend): its text stays
                var theirs = hud.m_PreviousItemUnderCrosshairs;
                if (theirs != null && theirs != mine) { if (_hoverShown) { _hoverShown = false; _hoverText = null; } return true; }
                // the game clears the text in its own update when nothing of its own is there; this runs after it, every frame
                hud.SetHoverText(text, mine, (HoverTextState)HoverState);
                if (!_hoverShown || _hoverText != text) { NamesShown++; }
                _hoverShown = true; _hoverText = text;
                return true;
            }
            catch (Exception e)
            {
                _hoverBroken = true;
                Oops("the game's hover text (names are shown as a short line from now on)", e);
                return false;
            }
        }

        /// <summary>Take the name off again (only if it is still ours: the game may have put its own text there since).</summary>
        private static void NameClear()
        {
            NameNow = "-"; _lookId = 255;
            if (!_hoverShown) return;
            _hoverShown = false;
            string was = _hoverText; _hoverText = null;
            var hud = _hud;
            if (hud == null) return;
            try
            {
                if (hud.m_PreviousHoverText != was) return;
                try { hud.SetHoverText("", null, HoverTextState.None); } catch { }
                var box = hud.m_HoverTextObject;
                if (box != null && box.activeSelf && hud.m_PreviousHoverText == was)
                {
                    // the game did not take an empty text as "hide": hidden by hand, and forgotten so the next real text is drawn
                    box.SetActive(false);
                    hud.m_PreviousHoverText = ""; hud.m_PreviousItemUnderCrosshairs = null;
                }
            }
            catch (Exception e) { Oops("taking the name off the screen", e); }
        }

        // =====================================================================================
        // state
        // =====================================================================================
        private static string F(float v) => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        internal static string StateLine()
        {
            int drawn = 0; foreach (var w in _walkers.Values) if (w.Root != null) drawn++;
            return $"active={Active()} friends={_walkers.Count} drawn={drawn} errors={Errors} last_error={LastError}";
        }

        internal static string StepsLine()
            => $"on={StepsOn} event={StepEvent} range={F(StepRange)} seen={StepsSeen} played={StepsPlayed} far={StepsFar} failed={StepsFailed} last={LastStep}"
             + $" prints={(PrintsOn ? (_printsBroken ? "broken" : "on") : "off")} made={PrintsMade} skipped={PrintsSkipped}"
             + $" breath={(BreathOn ? (_breathBroken ? "broken" : "on") : "off")} puffs={Breaths} material_lookup={(_tagBroken ? "broken" : "ok")} stride={StrideText}";

        internal static string NamesLine()
            => $"on={NamesOn} mode={(NameMode == "hover" && _hoverBroken ? "hud (hover text failed)" : NameMode)} shown={NamesShown} now={NameNow} hover_up={_hoverShown}";

        internal static string WalkersLine()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var w in _walkers.Values)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(w.Id).Append(' ').Append(NameOf(w.Id)).Append(w.Root != null ? " drawn" : " not-drawn")
                  .Append(" speed=").Append(F(w.Speed)).Append(" steps=").Append(w.Steps).Append(" sounds=").Append(w.Sounds)
                  .Append(" prints=").Append(w.Prints).Append(" ground=").Append(w.Tag)
                  .Append(w.Crouch ? " crouched" : "").Append(w.Lying ? " lying" : "").Append(Talking(w.Id) ? " talking" : "");
            }
            return sb.Length == 0 ? "-" : sb.ToString();
        }
    }
}
