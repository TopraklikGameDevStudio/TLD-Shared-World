using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// A friend's body, seen (0.15, WP14): a bleeding friend leaves drops of blood that fall from them and lie on the
    /// ground for a while, so you can tell at a glance that they need a bandage. Driven only by what the friend's
    /// vitals say (Vitals.Bleeding), drawn only here (nothing is sent, nothing is saved, nothing touches the game's
    /// own decals): a few small spheres falling and flat discs on the ground, kept in a pool and gone with the scene.
    /// A limp would need a gait input from the figure (WP1): not faked here.
    /// </summary>
    internal static class BodyFx
    {
        internal static bool DropsOn = true;
        private const float Range = 35f, MarkLife = 40f, MarkFade = 6f;
        private const int MaxFalling = 4, MaxMarks = 24;

        private sealed class Drop { public GameObject Go; public Vector3 From, To, Normal; public float T0, Dur; }
        private sealed class Mark { public GameObject Go; public float Born, Size; }
        private sealed class Bleeder
        {
            public byte Id;
            public Vector3 Last; public bool HasLast;
            public float Walked, Spacing, NextStill;
            public readonly List<Drop> Falling = new();
            public readonly List<Mark> Marks = new();
        }

        private static CoopMod _mod;
        private static readonly Dictionary<byte, Bleeder> _bleeders = new();
        private static readonly List<byte> _gone = new();
        private static readonly Stack<GameObject> _spheres = new(), _discs = new();
        private static Material _mat;
        private static string _scene;
        private static float _nextLook;
        private static readonly HashSet<byte> _fake = new();       // test: these figures bleed here whatever their vitals say
        private static Transform _previewRoot; private static float _nextPreviewLook;
        private static readonly HashSet<string> _said = new();
        private static readonly System.Random _rng = new();

        internal static int DropsMade, MarksMade, Errors;
        internal static string LastError = "-";

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnRemoteLeft += id => { try { Forget(id); } catch { } };
            mod.Net.OnStopped += () => { try { ClearAll(); } catch { } };
            CoopMod.AddTick("Body effects", Tick);
            RegisterCommands();
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Body effects: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static float Rand(float a, float b) => a + (float)_rng.NextDouble() * (b - a);

        // =====================================================================================
        // every frame
        // =====================================================================================
        private static void Tick(string scene)
        {
            bool session = _mod.Net.Mode != NetMode.Off || _fake.Count > 0;
            if (!session || scene == null || !DropsOn)
            {
                if (_bleeders.Count > 0 || _spheres.Count > 0 || _discs.Count > 0) ClearAll();
                _scene = scene;
                return;
            }
            if (scene != _scene) { ClearAll(); _scene = scene; } // the old scene's objects went with it
            float now = Time.realtimeSinceStartup;
            if (now >= _nextLook) { _nextLook = now + 0.25f; Look(now); }
            if (_bleeders.Count > 0) Animate(now);
        }

        /// <summary>Who bleeds near here, and a new drop where one is due (four times a second).</summary>
        private static void Look(float now)
        {
            Vector3 me;
            try { var t = GameManager.GetPlayerTransform(); if (t == null) return; me = t.position; } catch { return; }
            List<byte> ids;
            try { ids = _mod.Players.Ids(); } catch { return; }
            if (_fake.Contains(RemotePlayers.PreviewId) && !ids.Contains(RemotePlayers.PreviewId)) ids.Add(RemotePlayers.PreviewId);
            List<(byte Id, Vector3 Pos, float Yaw, bool Crouch, bool Lying)> bodies = null;
            foreach (var id in ids)
            {
                try
                {
                    bool bleeding = _fake.Contains(id) || Vitals.Bleeding(id);
                    _bleeders.TryGetValue(id, out var b);
                    if (!bleeding) { if (b != null) b.HasLast = false; continue; }
                    Transform root = id == RemotePlayers.PreviewId && _fake.Contains(id) ? PreviewRoot(now) : _mod.Players.RootOf(id);
                    bool near = root != null && (root.position - me).sqrMagnitude < Range * Range;
                    if (!near)
                    {
                        if (b != null) b.HasLast = false; // the walk starts again when they come near again
                        continue;
                    }
                    if (b == null) { b = new Bleeder { Id = id, Spacing = Rand(0.7f, 1.4f), NextStill = now + Rand(0.5f, 1.5f) }; _bleeders[id] = b; }
                    bool crouch = false, lying = false;
                    bodies ??= _mod.Players.Bodies(_scene);
                    foreach (var body in bodies) if (body.Id == id) { crouch = body.Crouch; lying = body.Lying; break; }
                    Step(b, root, crouch, lying, now);
                }
                catch (Exception e) { Oops("a bleeding friend", e); }
            }
            // friends with nothing left to show are forgotten (their objects go back to the pool)
            _gone.Clear();
            foreach (var kv in _bleeders) if (kv.Value.Falling.Count == 0 && kv.Value.Marks.Count == 0 && !(_fake.Contains(kv.Key) || Vitals.Bleeding(kv.Key))) _gone.Add(kv.Key);
            foreach (var id in _gone) _bleeders.Remove(id);
        }

        private static void Step(Bleeder b, Transform root, bool crouch, bool lying, float now)
        {
            var p = root.position;
            float moved = 0f;
            if (b.HasLast)
            {
                float dx = p.x - b.Last.x, dz = p.z - b.Last.z;
                moved = Mathf.Sqrt(dx * dx + dz * dz);
                if (moved > 4f) moved = 0f; // put somewhere else: no trail across the gap
            }
            b.Last = p; b.HasLast = true;
            b.Walked += moved;
            // a drop every metre or so while walking, every few seconds standing (more often lying in it)
            bool due = b.Walked >= b.Spacing || now >= b.NextStill;
            if (!due) return;
            b.Walked = 0f; b.Spacing = Rand(0.7f, 1.4f);
            b.NextStill = now + (lying ? Rand(1.2f, 2.2f) : Rand(2.0f, 4.0f));
            Spawn(b, root, lying, crouch, now);
        }

        private static void Spawn(Bleeder b, Transform root, bool lying, bool crouch, float now)
        {
            if (b.Falling.Count >= MaxFalling) return;
            var p = root.position; var right = root.right; var fwd = root.forward;
            float h = lying ? 0.28f : crouch ? 0.62f : 0.95f;
            var from = p + Vector3.up * h + right * (lying ? Rand(-0.3f, 0.3f) : Rand(0.08f, 0.22f)) + fwd * Rand(-0.08f, 0.1f);
            Vector3 to = new Vector3(from.x, p.y, from.z), n = Vector3.up;
            try
            {
                if (Physics.Raycast(from, Vector3.down, out var hit, h + 1.5f, ~0, QueryTriggerInteraction.Ignore)) { to = hit.point; n = hit.normal; }
            }
            catch { }
            var go = Take(_spheres, PrimitiveType.Sphere);
            if (go == null) return;
            go.transform.position = from;
            go.transform.localScale = Vector3.one * Rand(0.018f, 0.026f);
            go.SetActive(true);
            float fall = Mathf.Max(0.05f, from.y - to.y);
            b.Falling.Add(new Drop { Go = go, From = from, To = to, Normal = n, T0 = now, Dur = Mathf.Sqrt(2f * fall / 9.81f) });
            DropsMade++;
        }

        private static void Animate(float now)
        {
            foreach (var b in _bleeders.Values)
            {
                for (int i = b.Falling.Count - 1; i >= 0; i--)
                {
                    var d = b.Falling[i];
                    try
                    {
                        if (d.Go == null) { b.Falling.RemoveAt(i); continue; }
                        float t = (now - d.T0) / Mathf.Max(0.05f, d.Dur);
                        if (t < 1f) { d.Go.transform.position = Vector3.Lerp(d.From, d.To, t * t); continue; }
                        Give(_spheres, d.Go);
                        b.Falling.RemoveAt(i);
                        Land(b, d.To, d.Normal, now);
                    }
                    catch (Exception e) { Oops("a falling drop", e); b.Falling.RemoveAt(i); }
                }
                for (int i = b.Marks.Count - 1; i >= 0; i--)
                {
                    var m = b.Marks[i];
                    try
                    {
                        if (m.Go == null) { b.Marks.RemoveAt(i); continue; }
                        float age = now - m.Born;
                        if (age >= MarkLife) { Give(_discs, m.Go); b.Marks.RemoveAt(i); continue; }
                        if (age > MarkLife - MarkFade)
                        {
                            float k = Mathf.Clamp01((MarkLife - age) / MarkFade);
                            m.Go.transform.localScale = new Vector3(m.Size * k, 0.0015f, m.Size * k);
                        }
                    }
                    catch (Exception e) { Oops("a blood mark", e); b.Marks.RemoveAt(i); }
                }
            }
        }

        private static void Land(Bleeder b, Vector3 at, Vector3 normal, float now)
        {
            if (b.Marks.Count >= MaxMarks) { var old = b.Marks[0]; b.Marks.RemoveAt(0); Give(_discs, old.Go); }
            var go = Take(_discs, PrimitiveType.Cylinder);
            if (go == null) return;
            float size = Rand(0.035f, 0.09f);
            var t = go.transform;
            t.position = at + normal * 0.003f;
            t.rotation = Quaternion.FromToRotation(Vector3.up, normal) * Quaternion.Euler(0f, Rand(0f, 360f), 0f);
            t.localScale = new Vector3(size, 0.0015f, size); // a cylinder 2 m tall at scale 1: a thin disc
            go.SetActive(true);
            b.Marks.Add(new Mark { Go = go, Born = now, Size = size });
            MarksMade++;
        }

        // =====================================================================================
        // the objects: basic shapes without colliders, one shared dark red material, pooled
        // =====================================================================================
        private static GameObject Take(Stack<GameObject> pool, PrimitiveType type)
        {
            while (pool.Count > 0)
            {
                var g = pool.Pop();
                if (g != null) return g;
            }
            try
            {
                var go = GameObject.CreatePrimitive(type);
                go.name = "TLDCoop_Blood";
                var col = go.GetComponent<Collider>();
                if (col != null)
                {
                    try { col.enabled = false; } catch { } // off at once: taking it away only happens at the end of the frame
                    UnityEngine.Object.Destroy(col);
                }
                var r = go.GetComponent<Renderer>();
                if (r != null)
                {
                    try { r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; } catch { }
                    if (_mat == null)
                    {
                        // the material Unity gives its basic shapes (known to be lit by the game: the figure uses it the same way), in a copy of ours
                        _mat = r.material;
                        try { _mat.hideFlags = HideFlags.DontUnloadUnusedAsset; } catch { }
                        var c = new Color(0.32f, 0.015f, 0.015f, 1f);
                        try { _mat.color = c; } catch { }
                        try { if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", c); } catch { }
                        try { if (_mat.HasProperty("_Glossiness")) _mat.SetFloat("_Glossiness", 0.55f); } catch { }
                        try { if (_mat.HasProperty("_Smoothness")) _mat.SetFloat("_Smoothness", 0.55f); } catch { }
                        try { if (_mat.HasProperty("_Metallic")) _mat.SetFloat("_Metallic", 0f); } catch { }
                    }
                    else r.sharedMaterial = _mat;
                }
                return go;
            }
            catch (Exception e) { Oops("making a drop of blood", e); DropsOn = false; CoopMod.Log("Body effects: blood drops are off from now on"); return null; }
        }

        private static void Give(Stack<GameObject> pool, GameObject go)
        {
            try { if (go == null) return; go.SetActive(false); if (pool.Count < 64) pool.Push(go); else UnityEngine.Object.Destroy(go); } catch { }
        }

        private static void DestroyAll(Stack<GameObject> pool)
        {
            while (pool.Count > 0) { var g = pool.Pop(); try { if (g != null) UnityEngine.Object.Destroy(g); } catch { } }
        }

        private static void Forget(byte id)
        {
            if (!_bleeders.TryGetValue(id, out var b)) return;
            foreach (var d in b.Falling) try { if (d.Go != null) UnityEngine.Object.Destroy(d.Go); } catch { }
            foreach (var m in b.Marks) try { if (m.Go != null) UnityEngine.Object.Destroy(m.Go); } catch { }
            _bleeders.Remove(id);
        }

        private static void ClearAll()
        {
            _gone.Clear(); _gone.AddRange(_bleeders.Keys);
            foreach (var id in _gone) Forget(id);
            DestroyAll(_spheres); DestroyAll(_discs);
        }

        /// <summary>The test figure's root (it is not one of the players), looked up once a second while a test needs it.</summary>
        private static Transform PreviewRoot(float now)
        {
            if (now < _nextPreviewLook) return _previewRoot != null && _previewRoot.gameObject.activeInHierarchy ? _previewRoot : null;
            _nextPreviewLook = now + 1f;
            try { var go = GameObject.Find("TLDCoop_Player_" + RemotePlayers.PreviewId); _previewRoot = go != null && go.activeInHierarchy ? go.transform : null; }
            catch { _previewRoot = null; }
            return _previewRoot;
        }

        // =====================================================================================
        // test commands and state lines
        // =====================================================================================
        private static string StateText()
        {
            var sb = new StringBuilder();
            sb.Append("drops_on=").Append(DropsOn).Append(" made=").Append(DropsMade).Append(" marks_made=").Append(MarksMade)
              .Append(" pool=").Append(_spheres.Count).Append('/').Append(_discs.Count).Append(" errors=").Append(Errors).Append(" last_error=").Append(LastError);
            foreach (var kv in _bleeders) sb.Append(" | ").Append(kv.Key).Append(": falling=").Append(kv.Value.Falling.Count).Append(" marks=").Append(kv.Value.Marks.Count);
            if (_fake.Count > 0) sb.Append(" | fake=").Append(string.Join(",", _fake));
            return sb.ToString();
        }

        private static void RegisterCommands()
        {
            TestHarness.AddState("body_fx", StateText);
            // bodyfx | bodyfx drops on|off | bodyfx fake <id> on|off (id 9 = the test figure of "figure show") | bodyfx wait <id> [timeout]
            TestHarness.Register("bodyfx", a =>
            {
                string k = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                if (k == "") return TestHarness.Ok(StateText());
                if (k == "drops")
                {
                    if (a.Length > 1) DropsOn = a[1].ToLowerInvariant() != "off";
                    return TestHarness.Ok("blood drops " + (DropsOn ? "on" : "off"));
                }
                if (k == "fake")
                {
                    if (a.Length < 2 || !byte.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return TestHarness.Fail("usage: bodyfx fake <id> on|off (9 = the test figure)");
                    bool on = a.Length < 3 || a[2].ToLowerInvariant() != "off";
                    if (on) _fake.Add(id); else _fake.Remove(id);
                    return TestHarness.Ok($"player {id} bleeds here: {(on ? "yes (test)" : "as their vitals say")}");
                }
                if (k == "wait")
                {
                    // two-game test: wait until a friend's drops are seen here
                    if (a.Length < 2 || !byte.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var wid)) return TestHarness.Fail("usage: bodyfx wait <id> [timeout=15]");
                    float timeout = a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var tv) ? Mathf.Clamp(tv, 1f, 120f) : 15f;
                    int before = DropsMade;
                    return TestHarness.Until(timeout, () => _bleeders.TryGetValue(wid, out var b) && (b.Falling.Count > 0 || b.Marks.Count > 0) && DropsMade > before,
                        ok => ok ? TestHarness.Ok($"player {wid} leaves blood here ({DropsMade - before} drop(s))")
                                 : TestHarness.Fail($"no drops from player {wid} within {timeout:0} s (bleeding={Vitals.Bleeding(wid)} drawn={_mod.Players.RootOf(wid) != null})"));
                }
                return TestHarness.Fail("usage: bodyfx | bodyfx drops on|off | bodyfx fake <id> on|off | bodyfx wait <id> [timeout]");
            });
        }
    }
}
