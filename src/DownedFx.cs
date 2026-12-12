using System;
using System.Collections.Generic;
using System.Globalization;
using Il2Cpp;
using Il2CppTLD.PDID;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// What is seen and heard around a downed player (0.15). DownedSync decides everything (who is down, who gets up,
    /// who dies); this file only shows it:
    ///   - a soft pulsing red light at a downed friend, and outdoors a faint beam above them when seen from farther away,
    ///     so they can be found in the dark; gone the moment they are up, dead, or out of the game;
    ///   - a sound at their place when they fall and when they are lifted, the bandage sound while somebody lifts them;
    ///   - for the one on the ground: the fall, a heartbeat (only if the game's own is silent), a laboured breath now and
    ///     then, and the helper's countdown ("Ali is reviving you [|||||.....] 3");
    ///   - after a co-op death: a small amber light at the gear that was left behind, for its owner and the friends,
    ///     until those very items have been picked up (they are followed by the game's own item guids, which the item
    ///     sync keeps the same on every game), and a line saying which way it is.
    /// Three messages (116-118) carry what the player state does not: the helper's hold, the cause, the gear piles.
    /// Everything here is decoration: if any of it fails it is logged once and left out, the rules do not depend on it.
    /// Nothing runs in single player: every tick returns at once while co-op is off.
    /// </summary>
    internal static class DownedFx
    {
        internal static bool Installed;
        private static CoopMod _mod; private static Network _net; private static RemotePlayers _players;
        private static readonly HashSet<string> _said = new();

        // ---- what is shown (the harness can switch each off to tell which one a problem comes from) ----
        internal static bool LightsOn = true, BeamsOn = true, SoundsOn = true;

        // ---- sounds: the game's own events (Il2CppAK.EVENTS, all six checked in 2.55 and 2.60) ----
        internal static string SoundFall = "PLAY_BODYFALLPLAYER";            // a body hits the ground
        internal static string SoundCry = "PLAY_PLAYERDEATHSCREAM";          // the cry that goes with it (friends only: it must carry)
        internal static string SoundUp = "PLAY_VOCATCHBREATH";               // back on their feet
        internal static string SoundBandage = "PLAY_FIRSTAIDBANDAGE";        // a friend's hands at work
        internal static string SoundBreath = "PLAY_VOBREATHELOWINTENSITYNOLOOP"; // on the ground, now and then
        internal static string SoundHeart = "PLAY_CONDITIONHEARTBEAT";       // the game's own low-condition heartbeat (a loop it stops by id)
        private const float CueRange = 200f, NearCueRange = 60f, BandageRange = 40f;
        // (GameSound keys are namespaced per package: everything here starts with "down:")

        // ---- counters for the state dump ----
        internal static int Cues, MarkersMade, MarkersGone, ProgressSent, ProgressGot, CausesGot, PilesMade, PilesHeard, PilesCleared, Errors, WhereSaid;
        internal static string LastCue = "-", BeamShader = "not looked for", LastPile = "-", LastWhere = "-";

        private static void Oops(string step, Exception e) { Errors++; if (_said.Add(step)) CoopMod.Log($"Downed effects ({step}): {e.Message} (said once)"); }
        private static string P(Vector3 p) => string.Format(CultureInfo.InvariantCulture, "{0:0.00},{1:0.00},{2:0.00}", p.x, p.y, p.z);
        private static bool Shared() { try { return _mod != null && _mod.Items != null && _mod.Items.SharedWorld; } catch { return false; } }
        private static bool Alive(GameObject go) { try { return go != null && go.transform != null; } catch { return false; } }
        private static void Line(string s, float seconds) { try { HUDMessage.AddMessage(s, seconds, true, true); } catch { } }
        private static bool TryMe(out Vector3 me)
        {
            me = default;
            try { var t = GameManager.GetPlayerTransform(); if (t != null) { me = t.position; return true; } } catch { }
            return false;
        }
        private static string Name(byte id)
        {
            try { if (_net.Remotes.TryGetValue(id, out var info) && !string.IsNullOrEmpty(info.Name)) return info.Name; } catch { }
            return L.T($"Oyuncu {id}", $"Player {id}");
        }

        // =====================================================================================
        // install
        // =====================================================================================
        internal static void Install(CoopMod mod)
        {
            if (Installed) return;
            _mod = mod; _net = mod.Net; _players = mod.Players;
            _net.OnMessage += OnMessage;
            _net.OnStopped += () => { try { ClearAll(true); } catch { } };
            _net.OnRemoteLeft += id => { try { Forget(id); } catch { } };
            // a newcomer has not heard of the piles that lie about: told at the next tick (not from inside the network code)
            _net.OnRemoteJoined += (id, name) => { if (_net.Mode == NetMode.Host) _greet.Add(id); };
            CoopMod.AddTick("Downed effects", Tick);
            RegisterTests();
            TestHarness.AddState("downfx", StateLine);
            TestHarness.AddState("downfx_piles", PilesLine);
            Installed = true;
            CoopMod.Log("Downed effects: ready (marker lights, sounds, the helper's countdown, gear pile markers)");
        }

        // =====================================================================================
        // markers: a light, and a beam above it for those farther away
        // =====================================================================================
        private sealed class Marker
        {
            public GameObject Root; public Light Light; public Transform Beam; public Renderer BeamR; public Material BeamM;
            public Color Colour; public float Intensity; public float Seed;
        }

        private static Shader _beamShader; private static bool _beamLooked, _tintColor;
        // plain, unlit, see-through shaders a Unity game keeps in its build (the first that exists is used; none: no beam, the light alone).
        // Not "UI/Default" (its depth test comes from the UI and can draw through walls) nor NGUI's "Unlit/Transparent Colored"
        // (no tint of its own: a white pole); the particle shader tints with _TintColor, the sprite shader with _Color.
        private static readonly string[] BeamShaders = { "Sprites/Default", "Legacy Shaders/Particles/Alpha Blended" };

        private static Shader FindBeamShader()
        {
            if (_beamLooked) return _beamShader;
            _beamLooked = true; BeamShader = "none found";
            foreach (var n in BeamShaders)
            {
                try { var sh = Shader.Find(n); if (sh != null) { _beamShader = sh; BeamShader = n; _tintColor = n.Contains("Particles"); break; } } catch { }
            }
            CoopMod.Log("Downed effects: beam shader " + BeamShader + (_beamShader == null ? " (markers are lights only)" : ""));
            return _beamShader;
        }

        private static Marker MakeMarker(string name, Color c, float intensity, float range, bool beam)
        {
            var m = new Marker { Colour = c, Intensity = intensity, Seed = UnityEngine.Random.value * 10f };
            m.Root = new GameObject(name);
            try
            {
                m.Light = m.Root.AddComponent<Light>();
                m.Light.type = LightType.Point;
                m.Light.shadows = LightShadows.None;
                m.Light.color = c; m.Light.range = range; m.Light.intensity = 0f;
            }
            catch (Exception e) { Oops("light", e); m.Light = null; }
            if (beam)
            {
                try
                {
                    var sh = FindBeamShader();
                    if (sh != null)
                    {
                        var g = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                        // (no collider: the beam must never stop a step, a shot, or the downed player's own ray tests)
                        try { var col = g.GetComponent<Collider>(); if (col != null) UnityEngine.Object.Destroy(col); } catch { }
                        g.name = name + "_Beam";
                        g.transform.SetParent(m.Root.transform, false);
                        m.Beam = g.transform; m.BeamR = g.GetComponent<Renderer>();
                        m.BeamM = new Material(sh);
                        try { m.BeamM.renderQueue = 3000; } catch { }
                        m.BeamR.material = m.BeamM;
                        try { m.BeamR.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; m.BeamR.receiveShadows = false; } catch { }
                        g.SetActive(false);
                    }
                }
                catch (Exception e) { Oops("beam", e); try { if (m.Beam != null) UnityEngine.Object.Destroy(m.Beam.gameObject); } catch { } m.Beam = null; m.BeamR = null; }
            }
            MarkersMade++;
            return m;
        }

        private static void Scrap(Marker m)
        {
            if (m == null) return;
            try { if (m.BeamM != null) UnityEngine.Object.Destroy(m.BeamM); } catch { }
            try { if (Alive(m.Root)) UnityEngine.Object.Destroy(m.Root); } catch { }
            m.Root = null; m.Light = null; m.Beam = null; m.BeamR = null; m.BeamM = null;
            MarkersGone++;
        }

        /// <summary>
        /// Put the marker at pos and let it breathe: the light swells and fades (period seconds), the beam shows only
        /// outdoors and from beyond beamFrom metres, gets a little wider with distance so it stays a thin line on screen,
        /// and never more than faint.
        /// </summary>
        private static void Pose(Marker m, Vector3 pos, float lift, float period, float viewerDist, float beamFrom, float beamAlpha, float now)
        {
            if (!Alive(m.Root)) return;
            m.Root.transform.position = pos + Vector3.up * lift;
            float wave = 0.5f + 0.5f * Mathf.Sin((now + m.Seed) * (Mathf.PI * 2f / Mathf.Max(0.3f, period)));
            try { if (m.Light != null) { m.Light.enabled = LightsOn; m.Light.intensity = m.Intensity * (0.35f + 0.65f * wave); } } catch { }
            if (m.Beam == null) return;
            // (indoors a 28 m beam would only stand through the ceiling into the floor above: the light is enough there)
            bool show = BeamsOn && !_indoor && viewerDist > beamFrom;
            try
            {
                var go = m.Beam.gameObject;
                if (go.activeSelf != show) go.SetActive(show);
                if (!show) return;
                const float height = 28f;
                float width = Mathf.Clamp(0.04f + viewerDist * 0.0035f, 0.08f, 0.6f);
                // (a Unity cylinder is 2 high and 1 wide; the root sits "lift" above the ground)
                m.Beam.localScale = new Vector3(width, height * 0.5f, width);
                m.Beam.localPosition = new Vector3(0f, height * 0.5f - lift, 0f);
                var c = m.Colour; c.a = beamAlpha * (0.6f + 0.4f * wave);
                m.BeamM.color = c;
                if (_tintColor) { var tc = c; tc.r *= 0.5f; tc.g *= 0.5f; tc.b *= 0.5f; m.BeamM.SetColor("_TintColor", tc); } // (that shader doubles its tint)
            }
            catch (Exception e) { Oops("beam pose", e); }
        }

        // ---- downed friends ----
        private static readonly Dictionary<byte, Marker> _downMarkers = new();
        private static readonly Dictionary<byte, (Vector3 Pos, float Left)> _downSeen = new();
        private static readonly HashSet<byte> _wasDown = new();
        // seen on their feet: a fall is cued only when it is seen happening (not for somebody already lying there when we
        // arrive or join), and a "lifted" note is not undone by an older "down" state still on its way
        private static readonly HashSet<byte> _seenUp = new();
        private static readonly Dictionary<byte, float> _liftedAt = new();
        private static readonly List<byte> _tmpIds = new();
        private static float _nextScan, _nextIndoorLook;
        private static bool _indoor;
        private static readonly Color Red = new Color(1f, 0.16f, 0.1f), Amber = new Color(1f, 0.72f, 0.2f);

        // ---- harness preview ----
        private static Marker _preview; private static Vector3 _previewPos; private static float _previewUntil; private static bool _previewPile;

        private static void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (scene == null || _net == null || _net.Mode == NetMode.Off || (!_net.IsConnected && _net.Mode != NetMode.Host))
            {
                if (_downMarkers.Count > 0 || _pileMarkersUp) ClearAll(false);
                TickLocalSounds(false, now);
                TickPreview(scene, now);
                return;
            }
            try { if (_greet.Count > 0) Greet(); } catch (Exception e) { Oops("greet", e); }
            if (now >= _nextIndoorLook)
            {
                _nextIndoorLook = now + 1f;
                try { var w = GameManager.GetWeatherComponent(); _indoor = w != null && w.IsIndoorEnvironment(); } catch { _indoor = false; }
            }
            if (now >= _nextScan)
            {
                _nextScan = now + 0.25f;
                try { Scan(scene, now); } catch (Exception e) { Oops("scan", e); }
                try { ScanPiles(scene, now); } catch (Exception e) { Oops("piles", e); }
            }
            if (TryMe(out var me))
            {
                foreach (var kv in _downMarkers)
                {
                    if (!_downSeen.TryGetValue(kv.Key, out var s)) continue;
                    Vector3 pos = s.Pos;
                    try { var root = _players.RootOf(kv.Key); if (root != null) pos = root.position; } catch { }
                    // the last minute beats faster
                    Pose(kv.Value, pos, 0.6f, s.Left < 60f ? 0.8f : 1.7f, Vector3.Distance(me, pos), 12f, 0.26f, now);
                }
                for (int i = 0; i < _piles.Count; i++)
                {
                    var p = _piles[i];
                    if (p.Marker == null) continue;
                    Pose(p.Marker, p.Pos, 0.45f, 3.2f, Vector3.Distance(me, p.Pos), 15f, 0.18f, now);
                }
            }
            bool down = false; try { down = _mod.Downed != null && _mod.Downed.LocalDowned; } catch { }
            TickLocalSounds(down, now);
            try { TickWhere(scene, now); } catch (Exception e) { Oops("where", e); }
            TickPreview(scene, now);
        }

        /// <summary>Four times a second: who is down in this region (markers), who just went down here (the cue).</summary>
        private static void Scan(string scene, float now)
        {
            var dn = _mod.Downed;
            bool shared = Shared();
            _downSeen.Clear();
            bool haveMe = TryMe(out var me);
            foreach (var r in _players.Snapshot())
            {
                bool lifted = _liftedAt.TryGetValue(r.Id, out var la) && now - la < 2.5f;
                bool down = shared && r.HasState && r.Downed != 0 && r.Age <= 10f && !lifted && (dn == null || !dn.IsGone(r.Id));
                if (!down)
                {
                    if (r.HasState && r.Downed == 0 && r.Age <= 10f) { _seenUp.Add(r.Id); _liftedAt.Remove(r.Id); }
                    _wasDown.Remove(r.Id);
                    continue;
                }
                if (_wasDown.Add(r.Id) && _seenUp.Remove(r.Id) && r.Scene == scene && haveMe && Vector3.Distance(me, r.Pos) <= CueRange)
                {
                    // seen standing, now down, here: the fall and the cry, from where they lie
                    Cue("down:fall:" + r.Id, SoundFall, r.Pos);
                    Cue("down:cry:" + r.Id, SoundCry, r.Pos + Vector3.up * 0.3f);
                }
                if (r.Scene != scene) continue;
                _downSeen[r.Id] = (r.Pos, Mathf.Max(0f, r.DownedLeft - r.Age));
                if (!_downMarkers.TryGetValue(r.Id, out var m) || !Alive(m.Root))
                {
                    // (a region change takes every object with it: made again here)
                    try { _downMarkers[r.Id] = MakeMarker("TLDCoop_DownedMarker_" + r.Id, Red, 2.0f, 10f, true); CoopMod.Log($"Downed effects: marker at player {r.Id}"); }
                    catch (Exception e) { Oops("marker", e); }
                }
            }
            if (_downMarkers.Count == _downSeen.Count) return;
            _tmpIds.Clear();
            foreach (var id in _downMarkers.Keys) if (!_downSeen.ContainsKey(id)) _tmpIds.Add(id);
            foreach (var id in _tmpIds) DropMarker(id, "up, dead, gone or elsewhere");
        }

        private static void DropMarker(byte id, string why)
        {
            if (!_downMarkers.TryGetValue(id, out var m)) return;
            Scrap(m); _downMarkers.Remove(id); _downSeen.Remove(id);
            CoopMod.Log($"Downed effects: marker at player {id} removed ({why})");
        }

        private static void Forget(byte id)
        {
            _wasDown.Remove(id); _seenUp.Remove(id); _liftedAt.Remove(id); _cause.Remove(id); _nextBandageAt.Remove(id);
            DropMarker(id, "left the game");
            if (_liftBy == id) _liftAt = -100f;
        }

        /// <summary>everything: the session ended. Else only what is drawn (left the game, a loading screen): the piles are remembered.</summary>
        private static void ClearAll(bool everything)
        {
            foreach (var m in _downMarkers.Values) Scrap(m);
            _downMarkers.Clear(); _downSeen.Clear();
            for (int i = 0; i < _piles.Count; i++) { Scrap(_piles[i].Marker); _piles[i].Marker = null; }
            _pileMarkersUp = false;
            if (!everything) return;
            _piles.Clear(); _wasDown.Clear(); _seenUp.Clear(); _liftedAt.Clear(); _cause.Clear(); _greet.Clear(); _nextBandageAt.Clear();
            _liftAt = -100f; _whereAt = -1f; _wherePile = null;
            StopHeart();
        }

        // =====================================================================================
        // sounds
        // =====================================================================================
        private static uint Cue(string key, string name, Vector3 pos)
        {
            if (!SoundsOn || string.IsNullOrEmpty(name)) return 0;
            uint id = 0;
            try { id = GameSound.PlayAt(key, name, pos); } catch (Exception e) { Oops("sound " + name, e); }
            if (id != 0) { Cues++; LastCue = name; }
            return id;
        }

        private static uint CueOnPlayer(string name)
        {
            if (!SoundsOn || string.IsNullOrEmpty(name)) return 0;
            uint id = 0;
            try
            {
                // on the player's own object: the game's voice settings (which survivor) live there
                var go = GameManager.GetPlayerObject();
                if (go != null) id = GameSound.Play(name, go);
            }
            catch (Exception e) { Oops("sound " + name, e); }
            if (id != 0) { Cues++; LastCue = name; }
            return id;
        }

        private static uint _heartId; private static float _nextHeartLook, _nextBreath;
        private static void StopHeart() { if (_heartId != 0) { GameSound.Stop(_heartId, 600); _heartId = 0; } }

        /// <summary>
        /// On the ground: a heartbeat and a breath now and then. The game plays its own heartbeat at low condition
        /// (Condition.m_HeartbeatAudioId), and a downed player is held at 2 %: ours only fills in when the game's is
        /// silent, and stops the moment the game's starts or the player is no longer down.
        /// </summary>
        private static void TickLocalSounds(bool down, float now)
        {
            if (!down) { if (_heartId != 0) StopHeart(); _nextBreath = 0f; return; }
            if (now >= _nextHeartLook)
            {
                _nextHeartLook = now + 2f;
                try
                {
                    uint games = 0;
                    var c = GameManager.GetConditionComponent();
                    if (c != null) games = c.m_HeartbeatAudioId;
                    if (games != 0) StopHeart();
                    else if (_heartId == 0) _heartId = CueOnPlayer(SoundHeart);
                }
                catch (Exception e) { Oops("heartbeat", e); }
            }
            if (_nextBreath <= 0f) _nextBreath = now + 6f;
            else if (now >= _nextBreath) { _nextBreath = now + 14f; CueOnPlayer(SoundBreath); }
        }

        // =====================================================================================
        // called by DownedSync (all safe to call before Install: they simply do nothing then)
        // =====================================================================================
        /// <summary>The local player went down: the fall is heard, the friends are told why.</summary>
        internal static void LocalWentDown(byte cause, string scene, Vector3 pos)
        {
            if (!Installed) return;
            CueOnPlayer(SoundFall);
            _nextBreath = 0f; _nextHeartLook = 0f; _liftAt = -100f;
            try
            {
                if (!_net.IsConnected) return;
                var w = _net.Begin(Msg.DownedCause); w.Put(_net.LocalId); w.Put(cause); w.Put(scene ?? ""); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
                _net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Oops("cause send", e); }
        }

        /// <summary>The local player was lifted by a friend.</summary>
        internal static void LocalGotUp()
        {
            if (!Installed) return;
            StopHeart(); _liftAt = -100f;
            CueOnPlayer(SoundUp);
        }

        /// <summary>The local player came to after a co-op death.</summary>
        internal static void LocalCameTo()
        {
            if (!Installed) return;
            StopHeart(); _liftAt = -100f;
            CueOnPlayer(SoundUp);
        }

        /// <summary>Nobody was left standing: the game's own death takes over, with its own sounds.</summary>
        internal static void LocalGameOver()
        {
            if (!Installed) return;
            StopHeart(); _liftAt = -100f;
        }

        /// <summary>A friend was lifted (their note says where): the marker goes at once, a breath of relief from there.</summary>
        internal static void RemoteLifted(byte id, string scene, Vector3 pos)
        {
            if (!Installed) return;
            _liftedAt[id] = Time.realtimeSinceStartup;
            DropMarker(id, "lifted");
            try
            {
                if (TryMe(out var me) && scene == CoopMod.CurrentScene() && Vector3.Distance(me, pos) <= NearCueRange) Cue("down:up:" + id, SoundUp, pos + Vector3.up);
            }
            catch (Exception e) { Oops("lifted cue", e); }
        }

        /// <summary>A friend's game ended for good: nothing to mark there any more.</summary>
        internal static void RemoteGone(byte id) { if (Installed) Forget(id); }

        // ---- the cause of a friend's fall (message 117) ----
        private static readonly Dictionary<byte, (byte Cause, float At)> _cause = new();
        internal static byte CauseOf(byte id) => _cause.TryGetValue(id, out var c) && Time.realtimeSinceStartup - c.At < 15f ? c.Cause : (byte)0;

        // ---- the helper's hold (message 116) ----
        private static byte _liftBy = DownedSync.Nobody; private static float _liftHeld, _liftAt = -100f;
        private static float _nextBandage;
        private static readonly Dictionary<byte, float> _nextBandageAt = new();

        /// <summary>Is a friend holding the key next to the local player right now, and for how long already.</summary>
        internal static bool BeingLifted(out byte helper, out float held)
        {
            float age = Time.realtimeSinceStartup - _liftAt;
            helper = _liftBy; held = _liftHeld + Mathf.Max(0f, age);
            return Installed && age < 1.6f && _liftBy != DownedSync.Nobody;
        }

        /// <summary>The local helper's hold: phase 1 = holding (once a second), 0 = let go, 2 = done. Tells everybody, and plays the bandage sound.</summary>
        internal static void HelperProgress(byte target, byte phase, float held)
        {
            if (!Installed || target == DownedSync.Nobody) return;
            try
            {
                if (phase == 1 && Time.realtimeSinceStartup >= _nextBandage)
                {
                    _nextBandage = Time.realtimeSinceStartup + 2.5f;
                    CueOnPlayer(SoundBandage);
                }
                if (!_net.IsConnected) return;
                var w = _net.Begin(Msg.ReviveProgress); w.Put(_net.LocalId); w.Put(target); w.Put(phase); w.Put((byte)Mathf.Clamp(Mathf.RoundToInt(held * 10f), 0, 250));
                _net.Send(w, DeliveryMethod.ReliableOrdered);
                ProgressSent++;
            }
            catch (Exception e) { Oops("progress send", e); }
        }

        // =====================================================================================
        // gear piles (message 118)
        // =====================================================================================
        private sealed class Pile
        {
            public byte Owner, Seq; public string Scene; public Vector3 Pos; public int Count; public string[] Guids;
            public float Since; public bool Seen, OwnerWasThere; public int Empty, Left = -1; public float NextLook; public Marker Marker;
        }
        private static readonly List<Pile> _piles = new();
        private static readonly List<byte> _greet = new();
        private static bool _pileMarkersUp, _pdidBroken;
        private static int _silentLooks;
        internal static int LookupErrors;
        private static string _pileScene; private static float _pileSceneAt;
        private static byte _seq = (byte)(Environment.TickCount64 / 1000 % 200);
        private const int MaxPiles = 12, MaxGuids = 128;
        private const float PileSpread = 10f;   // an item farther than this from the pile's middle was carried off: not part of it any more

        /// <summary>The local player left this gear at pos: marked here, and everybody is told. tellWhere: they came to elsewhere, say which way it is.</summary>
        internal static void LocalPile(string scene, Vector3 pos, int count, List<string> guids, bool tellWhere)
        {
            if (!Installed) return;
            byte seq = ++_seq;
            var arr = guids != null && guids.Count > 0 ? guids.GetRange(0, Math.Min(guids.Count, MaxGuids)).ToArray() : Array.Empty<string>();
            var p = AddPile(_net.LocalId, seq, scene, pos, count, arr);
            PilesMade++;
            SendPile(_net.LocalId, seq, 1, scene, pos, count, arr, DownedSync.Nobody);
            if (tellWhere && p != null) { _wherePile = p; _whereAt = Time.realtimeSinceStartup + 5f; }
        }

        private static Pile FindPile(byte owner, byte seq)
        {
            for (int i = 0; i < _piles.Count; i++) if (_piles[i].Owner == owner && _piles[i].Seq == seq) return _piles[i];
            return null;
        }

        private static Pile AddPile(byte owner, byte seq, string scene, Vector3 pos, int count, string[] guids)
        {
            var old = FindPile(owner, seq);
            if (old != null) return old; // (heard twice: a newcomer's greeting crossing a relay, a region copy: once is enough)
            while (_piles.Count >= MaxPiles) { Scrap(_piles[0].Marker); _piles.RemoveAt(0); }
            var p = new Pile { Owner = owner, Seq = seq, Scene = scene ?? "", Pos = pos, Count = count, Guids = guids ?? Array.Empty<string>(), Since = Time.realtimeSinceStartup };
            _piles.Add(p);
            LastPile = $"{owner}/{seq} {scene} {P(pos)} x{count}";
            CoopMod.Log($"Gear pile of player {owner} (no. {seq}): {count} item(s) in {scene} at {P(pos)}, {p.Guids.Length} followed by guid: marked");
            return p;
        }

        private static void RemovePile(Pile p, string why)
        {
            Scrap(p.Marker); p.Marker = null; _piles.Remove(p); PilesCleared++;
            if (_wherePile == p) { _wherePile = null; _whereAt = -1f; }
            CoopMod.Log($"Gear pile of player {p.Owner} (no. {p.Seq}) in {p.Scene}: marker removed ({why})");
        }

        private static void SendPile(byte owner, byte seq, byte what, string scene, Vector3 pos, int count, string[] guids, byte onlyTo)
        {
            try
            {
                if (!_net.IsConnected) return;
                var w = _net.Begin(Msg.GearPile);
                WritePile(w, owner, seq, what, scene, pos, count, guids);
                if (onlyTo != DownedSync.Nobody) _net.SendTo(onlyTo, w, DeliveryMethod.ReliableOrdered);
                else _net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Oops("pile send", e); }
        }

        private static void WritePile(NetDataWriter w, byte owner, byte seq, byte what, string scene, Vector3 pos, int count, string[] guids)
        {
            w.Put(owner); w.Put(seq); w.Put(what); w.Put(scene ?? ""); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z); w.Put((ushort)Mathf.Clamp(count, 0, 65000));
            int n = guids == null ? 0 : Math.Min(guids.Length, MaxGuids);
            w.Put((byte)n);
            for (int i = 0; i < n; i++) w.Put(guids[i] ?? "");
        }

        /// <summary>Host: a newcomer hears of every pile that still lies about.</summary>
        private static void Greet()
        {
            var ids = new List<byte>(_greet); _greet.Clear();
            if (_net.Mode != NetMode.Host) return;
            foreach (byte id in ids)
            {
                if (!_net.Remotes.ContainsKey(id)) continue;
                for (int i = 0; i < _piles.Count; i++) { var p = _piles[i]; SendPile(p.Owner, p.Seq, 1, p.Scene, p.Pos, p.Count, p.Guids, id); }
                if (_piles.Count > 0) CoopMod.Log($"Downed effects: told player {id} of {_piles.Count} gear pile(s)");
            }
        }

        /// <summary>
        /// Markers for the piles in this region, and "is it still there". A pile is picked up when none of its own items
        /// (followed by guid) still lies near it on this game. Only a game that has SEEN some of them there may say so (a
        /// game the items never reached must not take the marker away from everybody), and never on a loading screen or in
        /// the first seconds of a region (items are still being made or replaced by a region copy then). Where the items
        /// cannot be followed (no guids, or the game's guid table is not usable here), only the owner's own game decides:
        /// once they have stood at the pile and walked off again, it is theirs and done.
        /// </summary>
        private static void ScanPiles(string scene, float now)
        {
            if (_piles.Count == 0) { _pileMarkersUp = false; return; }
            if (scene != _pileScene) { _pileScene = scene; _pileSceneAt = now; }
            bool settled = now - _pileSceneAt > 6f;
            try { if (WorldSync.Loading()) { settled = false; _pileSceneAt = now; } } catch { }
            bool haveMe = TryMe(out var me);
            bool shared = Shared(), any = false;
            for (int i = _piles.Count - 1; i >= 0; i--)
            {
                var p = _piles[i];
                bool here = shared && p.Scene == scene;
                if (!here) { if (p.Marker != null) { Scrap(p.Marker); p.Marker = null; } continue; }
                if (p.Marker == null || !Alive(p.Marker.Root))
                {
                    try { p.Marker = MakeMarker($"TLDCoop_GearPile_{p.Owner}_{p.Seq}", Amber, 1.1f, 5f, true); }
                    catch (Exception e) { Oops("pile marker", e); }
                }
                any = true;
                if (!settled || !haveMe || now < p.NextLook) continue;
                p.NextLook = now + 2f;
                float d = Vector3.Distance(me, p.Pos);
                if (d > 60f || now - p.Since < 8f) continue;
                int left = CountLeft(p);
                p.Left = left;
                if (left > 0) { p.Seen = true; p.Empty = 0; continue; }
                if (left == 0 && p.Seen)
                {
                    if (++p.Empty >= 2) { SendPile(p.Owner, p.Seq, 0, p.Scene, p.Pos, 0, null, DownedSync.Nobody); RemovePile(p, "picked up"); }
                    continue;
                }
                // its items were never seen on this game (they cannot be followed here, or were gone before it came):
                // only the owner decides, by having been there
                if (p.Owner != _net.LocalId) continue;
                if (d <= 2.5f) p.OwnerWasThere = true;
                else if (p.OwnerWasThere && d > 15f) { SendPile(p.Owner, p.Seq, 0, p.Scene, p.Pos, 0, null, DownedSync.Nobody); RemovePile(p, "its owner was there and left (its items cannot be followed here)"); }
            }
            _pileMarkersUp = any;
        }

        /// <summary>How many of the pile's own items still lie near it on this game; -1 = cannot tell here.</summary>
        private static int CountLeft(Pile p)
        {
            if (_pdidBroken || p.Guids == null || p.Guids.Length == 0) return -1;
            int n = 0, answered = 0;
            foreach (var g in p.Guids)
            {
                if (string.IsNullOrEmpty(g)) continue;
                GameObject go;
                // (an id the game no longer knows may be answered with nothing or with an error, as the item sync also
                //  allows for: either way that item is not here)
                try { go = PdidTable.GetGameObject(g); answered++; }
                catch (Exception e) { LookupErrors++; if (_said.Add("item lookup by guid")) CoopMod.Log($"Downed effects: a look-up by guid failed ({e.Message}): counted as not here (said once)"); continue; }
                if (!Alive(go)) continue;
                try
                {
                    var gi = go.GetComponent<GearItem>();
                    if (gi == null || gi.m_InPlayerInventory || !go.activeInHierarchy) continue;   // taken (or being taken)
                    if ((go.transform.position - p.Pos).sqrMagnitude > PileSpread * PileSpread) continue;
                    n++;
                }
                catch { }
            }
            // a game that never answers a single look-up (a minute of tries near piles) cannot follow items at all
            if (answered > 0) _silentLooks = 0;
            else if (++_silentLooks >= 30)
            {
                _pdidBroken = true;
                CoopMod.Log("Downed effects: the game never answered a look-up by guid: gear pile markers here are cleared by their owner's visit only");
            }
            return n;
        }

        // ---- "which way is my gear": once, a few seconds after coming to (when the move to the safe place has settled) ----
        private static Pile _wherePile; private static float _whereAt = -1f;

        private static void TickWhere(string scene, float now)
        {
            if (_whereAt < 0f || now < _whereAt) return;
            _whereAt = -1f;
            var p = _wherePile; _wherePile = null;
            if (p == null || !_piles.Contains(p) || p.Scene != scene || !TryMe(out var me)) return;
            float d = Vector3.Distance(me, p.Pos);
            if (d < 3f) return;
            string dir = "";
            try { dir = DownedSync.Direction(p.Pos); } catch { }
            LastWhere = $"{d:0} m {dir}".Trim(); WhereSaid++;
            Line(L.T($"Eşyaların {d:0} m {dir}: sarı ışığın olduğu yerde.", $"Your gear is {d:0} m {dir}, where the yellow light is.").Replace("  ", " "), 6f);
        }

        /// <summary>The owner's nearest pile in this region, as a line for the harness.</summary>
        private static string WhereLine()
        {
            if (!TryMe(out var me)) return "not in a game";
            string scene = CoopMod.CurrentScene();
            Pile best = null; float bestD = float.MaxValue;
            foreach (var p in _piles) { if (p.Scene != scene) continue; float d = Vector3.Distance(me, p.Pos); if (d < bestD) { bestD = d; best = p; } }
            if (best == null) return "no gear pile in this region";
            string dir = ""; try { dir = DownedSync.Direction(best.Pos); } catch { }
            return $"pile {best.Owner}/{best.Seq}: {bestD:0.0} m {dir} at {P(best.Pos)}, items left here {best.Left} of {best.Count} (followed {best.Guids.Length})";
        }

        // =====================================================================================
        // messages
        // =====================================================================================
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.ReviveProgress && msg != Msg.DownedCause && msg != Msg.GearPile) return;
            try
            {
                bool host = _net.Mode == NetMode.Host;
                if (msg == Msg.ReviveProgress)
                {
                    byte helper = r.GetByte(), target = r.GetByte(), phase = r.GetByte(), tenths = r.GetByte();
                    if (host)
                    {
                        helper = from; // a client speaks only for itself
                        var w = _net.Begin(Msg.ReviveProgress); w.Put(helper); w.Put(target); w.Put(phase); w.Put(tenths);
                        _net.Send(w, DeliveryMethod.ReliableOrdered, from);
                    }
                    if (helper == _net.LocalId) return;
                    ProgressGot++;
                    float now = Time.realtimeSinceStartup;
                    if (target == _net.LocalId)
                    {
                        if (phase == 1)
                        {
                            // two friends at once: the one further along is shown
                            bool fresh = now - _liftAt < 1.6f;
                            if (!fresh || _liftBy == helper || tenths / 10f >= _liftHeld + (now - _liftAt)) { _liftBy = helper; _liftHeld = tenths / 10f; _liftAt = now; }
                        }
                        else if (_liftBy == helper) _liftAt = -100f;
                    }
                    if (phase != 1 || Netless()) return;
                    // the helper's hands at work, heard where they kneel (by the one on the ground and anybody near)
                    if (_nextBandageAt.TryGetValue(helper, out var next) && now < next) return;
                    _nextBandageAt[helper] = now + 2.5f;
                    try
                    {
                        if (_players.TryGetState(helper, out var s, out var pos) && s == CoopMod.CurrentScene() && TryMe(out var me) && Vector3.Distance(me, pos) <= BandageRange)
                        {
                            try { var root = _players.RootOf(helper); if (root != null) pos = root.position; } catch { }
                            Cue("down:bandage:" + helper, SoundBandage, pos + Vector3.up * 0.5f);
                        }
                    }
                    catch { }
                    return;
                }
                if (msg == Msg.DownedCause)
                {
                    byte id = r.GetByte(), cause = r.GetByte(); string scene = r.GetString();
                    var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    if (host)
                    {
                        id = from;
                        var w = _net.Begin(Msg.DownedCause); w.Put(id); w.Put(cause); w.Put(scene); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
                        _net.Send(w, DeliveryMethod.ReliableOrdered, from);
                    }
                    if (id == _net.LocalId) return;
                    CausesGot++;
                    _cause[id] = (cause, Time.realtimeSinceStartup);
                    return;
                }
                {
                    byte owner = r.GetByte(), seq = r.GetByte(), what = r.GetByte(); string scene = r.GetString();
                    var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    int count = r.GetUShort();
                    int ng = r.AvailableBytes > 0 ? r.GetByte() : 0;
                    var guids = new string[ng];
                    for (int i = 0; i < ng; i++) guids[i] = r.GetString();
                    if (host)
                    {
                        if (what == 1) owner = from; // a pile is announced by its owner only; anybody may report it picked up
                        var w = _net.Begin(Msg.GearPile);
                        WritePile(w, owner, seq, what, scene, pos, count, guids);
                        _net.Send(w, DeliveryMethod.ReliableOrdered, from);
                    }
                    PilesHeard++;
                    if (what == 1) AddPile(owner, seq, scene, pos, count, guids);
                    else { var p = FindPile(owner, seq); if (p != null) RemovePile(p, $"player {from} says it was picked up"); }
                }
            }
            catch (Exception e) { Oops("message " + msg, e); }
        }

        /// <summary>Not in a game, or co-op is off: nothing to hear.</summary>
        private static bool Netless() { try { return _net.Mode == NetMode.Off || !WorldSync.InGame(); } catch { return true; } }

        // =====================================================================================
        // the harness
        // =====================================================================================
        private static string StateLine()
        {
            bool lifted = BeingLifted(out byte by, out float held);
            return $"installed={Installed} lights={LightsOn} beams={BeamsOn} sounds={SoundsOn} beam_shader={BeamShader} indoor={_indoor} markers_up={_downMarkers.Count} markers_made={MarkersMade} markers_gone={MarkersGone}"
                + $" cues={Cues} last_cue={LastCue} heart={(_heartId != 0 ? "ours" : "-")} progress_sent={ProgressSent} progress_got={ProgressGot} being_lifted={(lifted ? by + " " + held.ToString("0.0", CultureInfo.InvariantCulture) + "s" : "-")}"
                + $" causes_got={CausesGot} where_said={WhereSaid} last_where={LastWhere} errors={Errors}";
        }

        private static string PilesLine()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"count={_piles.Count} made={PilesMade} heard={PilesHeard} cleared={PilesCleared} guid_lookup={(_pdidBroken ? "broken" : "ok")} lookup_errors={LookupErrors}");
            for (int i = 0; i < _piles.Count; i++)
            {
                var p = _piles[i];
                sb.Append($" | {p.Owner}/{p.Seq} {p.Scene} {P(p.Pos)} x{p.Count} followed={p.Guids.Length} left={p.Left} seen={p.Seen} marker={(p.Marker != null && Alive(p.Marker.Root))}");
            }
            return sb.ToString();
        }

        private static void TickPreview(string scene, float now)
        {
            if (_preview == null) return;
            if (scene == null || now >= _previewUntil || !Alive(_preview.Root)) { Scrap(_preview); _preview = null; return; }
            try
            {
                float d = TryMe(out var me) ? Vector3.Distance(me, _previewPos) : 0f;
                if (_previewPile) Pose(_preview, _previewPos, 0.45f, 3.2f, d, 15f, 0.18f, now);
                else Pose(_preview, _previewPos, 0.6f, 1.7f, d, 12f, 0.26f, now);
            }
            catch (Exception e) { Oops("preview", e); }
        }

        /// <summary>The game's damage kinds by the names the harness uses (moose has none of its own: it is a struggle).</summary>
        private static bool CauseSource(string name, out DamageSource src)
        {
            src = DamageSource.Unspecified;
            switch (name)
            {
                case "wolf": src = DamageSource.Wolf; return true;
                case "bear": src = DamageSource.Bear; return true;
                case "cougar": src = DamageSource.Cougar; return true;
                case "fall": src = DamageSource.Falling; return true;
                case "cold": src = DamageSource.Freezing; return true;
                case "hunger": src = DamageSource.Starving; return true;
                case "thirst": src = DamageSource.Dehydrated; return true;
                case "exhaustion": src = DamageSource.Exhausted; return true;
                case "bleed": src = DamageSource.BloodLoss; return true;
                case "infection": src = DamageSource.Infection; return true;
                case "sick": src = DamageSource.FoodPoisoning; return true;
                case "burns": src = DamageSource.Burns; return true;
                case "electric": src = DamageSource.Electrical; return true;
                case "ice": src = DamageSource.IceCracking; return true;
                case "air": src = DamageSource.Suffocating; return true;
                case "shot": src = DamageSource.BulletWound; return true;
                case "scurvy": src = DamageSource.Scurvy; return true;
                case "unknown": src = DamageSource.Unspecified; return true;
                default: return false;
            }
        }

        private static void RegisterTests()
        {
            // downfx                              -> the state line and the piles
            // downfx marker [id|here] [seconds]   -> preview the red marker at that player (or 6 m ahead) for a while
            // downfx pile [seconds]               -> preview the amber pile marker 6 m ahead
            // downfx pile add                     -> a real pile marker here (announced to everybody), following the loose items within 2.5 m
            // downfx pile clear                   -> remove every pile marker (told to everybody)
            // downfx where                        -> where the nearest pile in this region is from here
            // downfx sound <EVENT>                -> play a game sound 4 m ahead (to pick or check a cue)
            // downfx cue down|up|bandage|breath|heart -> play that cue as the mod would
            // downfx lights|beams|sounds on|off
            // downfx grace <seconds>              -> set the "nothing hurts" time of the local player (0 = off)
            // downfx down <cause>                 -> go down through the game's death with that cause (wolf, cold, fall, bleed ...): the friends' line says it
            // downfx hit <cause> [percent]        -> one non-deadly hit with that cause (default wolf, 10 %): held off during the grace after a revive
            // downfx limbo [hurt]                 -> is this the old co-op copy of bug 19; "hurt": take all condition and expect it spared
            // downfx off                          -> end the preview
            TestHarness.Register("downfx", a =>
            {
                string k = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                Vector3 ahead = default; bool inGame = false;
                try
                {
                    var t = GameManager.GetPlayerTransform();
                    if (t != null && WorldSync.InGame()) { inGame = true; var f = t.forward; f.y = 0f; ahead = t.position + f.normalized * 6f; }
                }
                catch { }
                var dn = _mod.Downed;
                switch (k)
                {
                    case "": return TestHarness.Ok(StateLine() + " ; piles: " + PilesLine());
                    case "marker":
                    case "pile":
                    {
                        if (!inGame) return TestHarness.Fail("not in a game");
                        bool pile = k == "pile";
                        string a1 = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                        if (pile && a1 == "add")
                        {
                            Vector3 here = GameManager.GetPlayerTransform().position;
                            var guids = new List<string>();
                            try
                            {
                                // (a test only: one look over every item in the scene)
                                foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>())
                                {
                                    if (g == null || g.m_InPlayerInventory) continue;
                                    if ((g.transform.position - here).sqrMagnitude > 2.5f * 2.5f) continue;
                                    var id = ItemSync.GuidOf(g.gameObject);
                                    if (!string.IsNullOrEmpty(id)) guids.Add(id);
                                }
                            }
                            catch (Exception e) { return TestHarness.Fail("could not look at the items here: " + e.Message); }
                            LocalPile(CoopMod.CurrentScene(), here, Math.Max(1, guids.Count), guids, false);
                            return TestHarness.Ok($"pile marker at {P(here)} following {guids.Count} loose item(s), announced; piles: {PilesLine()}");
                        }
                        if (pile && a1 == "clear")
                        {
                            int n = _piles.Count;
                            for (int i = _piles.Count - 1; i >= 0; i--) { var p = _piles[i]; SendPile(p.Owner, p.Seq, 0, p.Scene, p.Pos, 0, null, DownedSync.Nobody); RemovePile(p, "test"); }
                            return TestHarness.Ok($"{n} pile marker(s) removed");
                        }
                        Vector3 pos = ahead; float secs = 20f; string at = "6 m ahead";
                        int next = 1;
                        if (!pile && a.Length > 1 && byte.TryParse(a[1], out byte pid))
                        {
                            next = 2;
                            if (!_players.TryGetState(pid, out var s, out var pp)) return TestHarness.Fail($"no state of player {pid}");
                            if (s != CoopMod.CurrentScene()) return TestHarness.Fail($"player {pid} is in {s}, not here");
                            pos = pp; at = "player " + pid;
                        }
                        else if (a1 == "here") next = 2;
                        if (a.Length > next && float.TryParse(a[next], NumberStyles.Float, CultureInfo.InvariantCulture, out float sv)) secs = Mathf.Clamp(sv, 1f, 600f);
                        if (_preview != null) { Scrap(_preview); _preview = null; }
                        _preview = pile ? MakeMarker("TLDCoop_GearPile_Preview", Amber, 1.1f, 5f, true) : MakeMarker("TLDCoop_DownedMarker_Preview", Red, 2.0f, 10f, true);
                        _previewPos = pos; _previewPile = pile; _previewUntil = Time.realtimeSinceStartup + secs;
                        bool light = _preview.Light != null, beam = _preview.Beam != null;
                        return TestHarness.Later(0.3f, () => TestHarness.Ok($"{(pile ? "pile" : "downed")} marker at {at} {P(pos)} for {secs:0} s: light={light} beam={beam} (shader {BeamShader}; the beam shows outdoors from {(pile ? 15 : 12)} m away; indoor={_indoor})"));
                    }
                    case "where": return inGame ? TestHarness.Ok(WhereLine()) : TestHarness.Fail("not in a game");
                    case "off":
                        if (_preview != null) { Scrap(_preview); _preview = null; }
                        return TestHarness.Ok("preview off");
                    case "sound":
                    {
                        if (!inGame) return TestHarness.Fail("not in a game");
                        if (a.Length < 2) return TestHarness.Fail("which sound? (an event name of the game, e.g. PLAY_BODYFALLPLAYER)");
                        uint id = GameSound.PlayAt("down:test", a[1].ToUpperInvariant(), ahead - (ahead - GameManager.GetPlayerTransform().position) / 3f);
                        return id != 0 ? TestHarness.Ok($"{a[1].ToUpperInvariant()} playing (id {id})") : TestHarness.Fail($"{a[1]} did not play");
                    }
                    case "cue":
                    {
                        if (!inGame) return TestHarness.Fail("not in a game");
                        string which = a.Length > 1 ? a[1].ToLowerInvariant() : "down";
                        uint id;
                        switch (which)
                        {
                            case "down": id = Cue("down:test", SoundFall, ahead); Cue("down:test2", SoundCry, ahead); break;
                            case "up": id = Cue("down:test", SoundUp, ahead); break;
                            case "bandage": id = CueOnPlayer(SoundBandage); break;
                            case "breath": id = CueOnPlayer(SoundBreath); break;
                            case "heart": id = CueOnPlayer(SoundHeart); break;
                            default: return TestHarness.Fail("cue down|up|bandage|breath|heart");
                        }
                        if (which == "heart" && id != 0)
                        {
                            uint playing = id;
                            return TestHarness.Later(6f, () => { GameSound.Stop(playing, 300); return TestHarness.Ok("heartbeat played for 6 s and was stopped"); });
                        }
                        return id != 0 ? TestHarness.Ok($"cue {which} playing (sounds played so far {Cues})") : TestHarness.Fail($"cue {which} did not play (sounds {(SoundsOn ? "on" : "off")}; see the log for the event's name)");
                    }
                    case "lights":
                    case "beams":
                    case "sounds":
                    {
                        bool on = !(a.Length > 1 && a[1].ToLowerInvariant() == "off");
                        if (k == "lights") LightsOn = on; else if (k == "beams") BeamsOn = on; else SoundsOn = on;
                        return TestHarness.Ok($"{k} {(on ? "on" : "off")}");
                    }
                    case "grace":
                    {
                        if (dn == null) return TestHarness.Fail("no downed module");
                        float secs = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float sv) ? Mathf.Clamp(sv, 0f, 600f) : 0f;
                        dn.SetGrace(secs);
                        return TestHarness.Ok(secs > 0f ? $"nothing (with a named cause) hurts for {secs:0.0} s" : "grace off");
                    }
                    case "down":
                    {
                        if (!inGame) return TestHarness.Fail("not in a game");
                        if (dn == null) return TestHarness.Fail("no downed module");
                        string cname = a.Length > 1 ? a[1].ToLowerInvariant() : "unknown";
                        if (!CauseSource(cname, out var src)) return TestHarness.Fail("downfx down wolf|bear|cougar|fall|cold|hunger|thirst|exhaustion|bleed|infection|sick|burns|electric|ice|air|shot|scurvy|unknown");
                        if (dn.LocalDowned) return TestHarness.Fail("already down");
                        if (!dn.Guarded) return TestHarness.Fail($"the co-op death rules are off here ({dn.GuardWhy}): not done, the game's own death deletes the save");
                        var cond = GameManager.GetConditionComponent();
                        if (cond == null) return TestHarness.Fail("no condition in this game");
                        dn.SetGrace(0f); // (a named cause is held off during the grace after a revive)
                        int downs = dn.Downs, deaths = dn.Deaths, spared = dn.LimboSpared;
                        cond.AddHealth(-(cond.m_CurrentHP + cond.m_MaxHP), src);
                        return TestHarness.Until(4f, () => dn.Downs > downs || dn.Deaths > deaths || dn.LimboSpared > spared, ok =>
                        {
                            if (!ok) return TestHarness.Fail($"hurt with {src}, but the player is neither down nor back ({dn.Summary()})");
                            if (dn.LimboSpared > spared) return TestHarness.Ok($"spared: this is an old co-op copy that does not count (bug 19), condition {DownedSync.ConditionPercent():0.0} %");
                            return TestHarness.Ok($"down with cause {dn.DownCause} ({DownedSync.CauseText(dn.DownCause)}) via {dn.LastTrigger}: {dn.Summary()}");
                        }, 0.1f);
                    }
                    case "hit":
                    {
                        // one hit with a named cause, as an animal or the cold would give it (not enough to go down): shows the grace holding it off
                        if (!inGame) return TestHarness.Fail("not in a game");
                        if (dn == null) return TestHarness.Fail("no downed module");
                        string cname = a.Length > 1 ? a[1].ToLowerInvariant() : "wolf";
                        if (!CauseSource(cname, out var src)) return TestHarness.Fail("downfx hit <cause> [percent] (the causes of downfx down)");
                        float pct = a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pv) ? Mathf.Clamp(pv, 0.1f, 99f) : 10f;
                        var cond = GameManager.GetConditionComponent();
                        if (cond == null) return TestHarness.Fail("no condition in this game");
                        float before = DownedSync.ConditionPercent();
                        if (before - pct <= 1f) return TestHarness.Fail($"that would take (nearly) all condition ({before:0.0} %): use downfx down {cname}");
                        bool grace = DownedSync.GraceFast, down = dn.LocalDowned;
                        cond.AddHealth(-pct / 100f * cond.m_MaxHP, src);
                        return TestHarness.Later(0.3f, () =>
                        {
                            float after = DownedSync.ConditionPercent();
                            bool held = after >= before - 0.05f;
                            return TestHarness.Ok($"hit with {src} for {pct:0.0} %: condition {before:0.0} -> {after:0.0} % ({(held ? "held off" : "taken")}; grace was {(grace ? "on" : "off")}, down {down})");
                        });
                    }
                    case "limbo":
                    {
                        if (dn == null) return TestHarness.Fail("no downed module");
                        bool limbo = dn.InLimbo;
                        string line = $"limbo={(limbo ? "yes" : "no")} spared={dn.LimboSpared} mode={_net.Mode} shared={Shared()} rules={(dn.Guarded ? "on" : "off")} ({dn.GuardWhy})";
                        if (a.Length < 2 || a[1].ToLowerInvariant() != "hurt") return TestHarness.Ok(line);
                        if (!inGame) return TestHarness.Fail("not in a game");
                        if (!limbo) return TestHarness.Fail("not in an old co-op copy that does not count: " + line);
                        var cond = GameManager.GetConditionComponent();
                        if (cond == null) return TestHarness.Fail("no condition in this game");
                        int spared = dn.LimboSpared, downs = dn.Downs, deaths = dn.Deaths;
                        cond.AddHealth(-(cond.m_CurrentHP + cond.m_MaxHP), DamageSource.Unspecified);
                        return TestHarness.Until(4f, () => dn.LimboSpared > spared, ok => ok && dn.Downs == downs && dn.Deaths == deaths
                            ? TestHarness.Ok($"spared: no downed state, nothing dropped, condition {DownedSync.ConditionPercent():0.0} %")
                            : TestHarness.Fail($"not spared (spared {dn.LimboSpared}, downs {dn.Downs - downs}, co-op deaths {dn.Deaths - deaths}): {dn.Summary()}"), 0.1f);
                    }
                    default: return TestHarness.Fail("downfx [marker [id|here] [s] | pile [s|add|clear] | where | off | sound <EVENT> | cue down|up|bandage|breath|heart | lights|beams|sounds on|off | grace <s> | down <cause> | hit <cause> [%] | limbo [hurt]]");
                }
            });
        }
    }
}
