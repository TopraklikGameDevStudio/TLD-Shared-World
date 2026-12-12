using System;
using System.Collections.Generic;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// The friend as a person: an adult in winter gear, about 1.78 m tall standing. It is put together at run time
    /// on a small skeleton of joints: a modelled, skinned body out of the mod's own DLL (SkinnedBody.cs) when that can
    /// be built, else Unity's own basic shapes (nothing is loaded from disk, so nothing can be missing). Either way
    /// it is moved by what the other player does: walking and running from the speed the figure really
    /// moves at, crouching, lying on its side when downed, on its back when asleep, sitting while passing time, one
    /// arm raised for a carried light, the head following where they look.
    ///
    /// How a pose is made: a handful of weights (crouch, sit, on the back, on the side, light, gait) glide towards
    /// what the player is doing, and the joint angles are worked out from those weights every frame. Nothing is ever
    /// switched from one frame to the next, so nothing pops. Since 0.15 the numbers are worked out in FigurePose.cs
    /// (plain maths, no Unity): it also lays what the player is doing over the body (harvesting, aiming, reading ...,
    /// see ActivityKind) and plays short pulses (a gun's kick, a flinch, a wave, a nod); this class turns the joints.
    ///
    /// Axes as Unity has them: x right, y up, z forward. A limb hangs down from its joint; turning the joint about x
    /// by a negative angle swings the limb forward. The shapes hang under the joints and carry their own size, the
    /// joints themselves are never scaled, so a turned joint cannot skew anything.
    /// </summary>
    internal sealed class Figure
    {
        // ---- for the state dump ----
        internal static int LastParts;
        internal static string ShaderName = "-";
        /// <summary>How the last figure was built: "skinned: N verts, M tris, P parts" or "primitives (why)".</summary>
        internal static string Kind = "-";
        /// <summary>Why the skinned body was not used the last time it was tried ("-" = it was used, or never tried).</summary>
        internal static string MeshError = "-";

        // ---- which body: the modelled, skinned one when it can be built, else the 30 basic shapes ----
        internal const int KindAuto = 0, KindSkinned = 1, KindPrimitives = 2;
        internal static string KindName(int kind) => kind == KindSkinned ? "skinned" : kind == KindPrimitives ? "primitives" : "auto";
        // a skinned body that could not be built is not tried again for every figure (unless it is asked for by name)
        private static string _skinnedBroken;

        // ---- body measures (metres) ----
        private const float Thigh = 0.43f, Shin = 0.40f, FootH = 0.09f, HipSocket = 0.02f;
        private const float StandHips = HipSocket + Thigh + Shin + FootH; // 0.94

        // ---- colours: what is painted with what ----
        internal const int Parka = 0, Trousers = 1, Hat = 2, Cuff = 3, Pack = 4, Mitts = 5, Boots = 6, Scarf = 7, Skin = 8, Hair = 9, Bedroll = 10, Colours = 11;
        private static readonly string[] ColourNames = { "Parka", "Trousers", "Hat", "Cuff", "Pack", "Mitts", "Boots", "Scarf", "Skin", "Hair", "Bedroll" };
        internal static string ColourName(int colour) => colour >= 0 && colour < Colours ? ColourNames[colour] : "colour" + colour;
        internal const int Sets = 3;
        // muted, like clothes that have been outdoors for a while; no glow anywhere, so the scene's own light decides
        // how the figure looks (dark at night, warm next to a fire)
        private static readonly float[][] Palette =
        {
            //        parka              trousers           hat                cuff               pack               mitts              boots              scarf              skin
            new[] { 0.13f,0.17f,0.23f, 0.40f,0.37f,0.31f, 0.47f,0.16f,0.13f, 0.36f,0.12f,0.10f, 0.25f,0.26f,0.17f, 0.20f,0.14f,0.10f, 0.11f,0.09f,0.08f, 0.44f,0.43f,0.40f, 0.74f,0.58f,0.47f },
            new[] { 0.16f,0.23f,0.16f, 0.34f,0.34f,0.36f, 0.60f,0.46f,0.17f, 0.46f,0.35f,0.13f, 0.31f,0.22f,0.15f, 0.13f,0.13f,0.14f, 0.16f,0.11f,0.08f, 0.33f,0.20f,0.17f, 0.70f,0.55f,0.45f },
            new[] { 0.31f,0.14f,0.12f, 0.20f,0.22f,0.27f, 0.56f,0.56f,0.52f, 0.42f,0.42f,0.40f, 0.19f,0.19f,0.21f, 0.30f,0.24f,0.16f, 0.10f,0.10f,0.10f, 0.19f,0.25f,0.31f, 0.77f,0.61f,0.50f },
        };
        private const float CuffShade = 0.77f; // the turned-up edge of a hat is that much darker than the hat

        /// <summary>Which of the colour sets a player gets: by id, so two friends never look the same.</summary>
        internal static int SetFor(byte id) => id % Sets;

        /// <summary>
        /// A colour of one of the fixed outfits. Hair is the same dark brown in every set; the bedroll has the set's
        /// scarf colour (it is a colour of its own so that it stays as it is when the scarf is another one, or off).
        /// </summary>
        internal static Color BaseColour(int set, int colour)
        {
            if (colour == Hair) return Rgb(0.16f, 0.11f, 0.08f);
            if (colour == Bedroll) colour = Scarf;
            var p = Palette[((set % Sets) + Sets) % Sets]; int i = colour * 3;
            return Rgb(p[i], p[i + 1], p[i + 2]);
        }

        // (filled in field by field: no call into the game is needed to make a colour)
        internal static Color Rgb(float r, float g, float b) { Color c = default; c.r = r; c.g = g; c.b = b; c.a = 1f; return c; }

        // ---- joints ----
        private Transform _root, _hips, _spine, _head, _pack, _shL, _elL, _handL, _shR, _elR, _hipL, _knL, _anL, _hipR, _knR, _anR;
        /// <summary>The right hand: where a carried light is held.</summary>
        internal Transform Hand { get; private set; }
        /// <summary>How many things are drawn: basic shapes, or parts of the skinned body.</summary>
        internal int Parts { get; private set; }
        internal int ColourSet { get; private set; }
        /// <summary>How this figure was built (see Kind).</summary>
        internal string KindText { get; private set; } = "-";
        internal bool Skinned => _body != null;

        private readonly Material[] _mat = new Material[Colours];
        private readonly bool[] _matMade = new bool[Colours];
        private readonly List<GameObject> _made = new();
        private readonly List<(GameObject Go, int Colour)> _shapes = new();   // the basic shapes, by colour (to take a hat off)
        private SkinnedBody _body;

        // ---- what the figure wears (all on, nothing tinted = one of the fixed outfits) ----
        private bool _hat = true, _scarf = true, _mitts = true;
        private readonly bool[] _tinted = new bool[Colours];
        private readonly Color[] _tint = new Color[Colours];

        // ---- what the figure is doing: worked out by FigurePose (plain numbers), turned into joint turns here ----
        private readonly FigurePose _pose = new(UnityEngine.Random.value * 50f);
        private readonly PoseRot[] _turns = new PoseRot[16];
        private float _packShown = -1f;
        /// <summary>One-off movements played on any figure (for the state dump).</summary>
        internal static int PulsesPlayed;

        /// <summary>Metres per second the figure is really moving at (smoothed), from where it was drawn frame to frame.</summary>
        internal float Speed => _pose.Speed;
        /// <summary>Where the head looks, degrees, down is positive (smoothed).</summary>
        internal float LookPitch => _pose.LookPitch;
        /// <summary>For the state dump: the activity layers ("kind/arg@weight") and the pulses running.</summary>
        internal string PoseText => _pose.LayerText + " pulses=" + _pose.PulseText;

        // =====================================================================================
        // building
        // =====================================================================================
        /// <summary>
        /// Builds the figure under root (which stands on the ground at the feet). kind: KindAuto = the skinned body if
        /// it can be built, else the basic shapes; KindSkinned = try the skinned body even if it failed before;
        /// KindPrimitives = the basic shapes. Throws if not even a basic shape can be made.
        /// </summary>
        internal static Figure Build(Transform root, int colourSet, int kind = KindAuto)
        {
            var f = new Figure { ColourSet = ((colourSet % Sets) + Sets) % Sets };
            try { f.Make(root, kind); }
            catch (Exception e) { f.Destroy(); Kind = "not built (" + SkinnedBody.Short(e) + ")"; throw; }
            LastParts = f.Parts;
            Kind = f.KindText;
            return f;
        }

        private void Make(Transform root, int kind)
        {
            _root = root;
            MakeJoints(root);
            string why = TrySkinned(root, kind);
            if (why == null) return;
            MakeShapes();
            KindText = "primitives (" + why + ")";
        }

        /// <summary>The skeleton: 16 joints in their rest pose (nothing turned, nothing scaled). The skinned body's file is modelled on exactly these.</summary>
        private void MakeJoints(Transform root)
        {
            _hips = Joint("Hips", root, 0f, StandHips, 0f);
            _spine = Joint("Spine", _hips, 0f, 0.06f, 0f);                      // the upper body turns at the small of the back
            _pack = Joint("Pack", _spine, 0f, 0.25f, -0.145f);                  // the backpack is taken off to sleep: its own joint, so it can shrink away
            _head = Joint("Head", _spine, 0f, 0.50f, 0.01f);
            ArmJoints(-1f, out _shL, out _elL, out _handL);
            ArmJoints(1f, out _shR, out _elR, out var hand);
            Hand = hand;
            LegJoints(-1f, out _hipL, out _knL, out _anL);
            LegJoints(1f, out _hipR, out _knR, out _anR);
        }

        private void ArmJoints(float side, out Transform shoulder, out Transform elbow, out Transform hand)
        {
            shoulder = Joint(side < 0f ? "ShoulderL" : "ShoulderR", _spine, 0.235f * side, 0.435f, 0f);
            elbow = Joint(side < 0f ? "ElbowL" : "ElbowR", shoulder, 0f, -0.29f, 0f);
            hand = Joint(side < 0f ? "HandL" : "HandR", elbow, 0f, -0.30f, 0.03f);
        }

        private void LegJoints(float side, out Transform hip, out Transform knee, out Transform ankle)
        {
            hip = Joint(side < 0f ? "HipL" : "HipR", _hips, 0.095f * side, -HipSocket, 0f);
            knee = Joint(side < 0f ? "KneeL" : "KneeR", hip, 0f, -Thigh, 0f);
            ankle = Joint(side < 0f ? "AnkleL" : "AnkleR", knee, 0f, -Shin, 0f);
        }

        /// <summary>
        /// The modelled body on the joints. Null = it stands; else why not (then nothing of the attempt is left, and
        /// the basic shapes are built).
        /// </summary>
        private string TrySkinned(Transform root, int kind)
        {
            if (kind == KindPrimitives) return "asked for";
            if (kind == KindAuto && _skinnedBroken != null) return "the skinned body failed before: " + _skinnedBroken;
            try
            {
                // in the order of the file's bones (SurvivorFile.BoneNames)
                var bones = new[] { _hips, _spine, _head, _pack, _shL, _elL, _handL, _shR, _elR, Hand, _hipL, _knL, _anL, _hipR, _knR, _anR };
                _body = SkinnedBody.Build(root, bones, MaterialFor);
                Parts = _body.Parts;
                KindText = FormattableString.Invariant($"skinned: {_body.Verts} verts, {_body.Tris} tris, {_body.Parts} parts");
                _skinnedBroken = null; MeshError = "-";
                return null;
            }
            catch (Exception e)
            {
                string why = SkinnedBody.Short(e);
                // nothing of the attempt stays: the body has taken its own objects and meshes away, the materials go here
                try { _body?.Destroy(); } catch { }
                _body = null;
                DestroyMaterials();
                Parts = 0;
                _skinnedBroken = why; MeshError = why;
                CoopMod.Log($"Skinned body not used: {why}. The figure is built from the basic shapes instead");
                return why;
            }
        }

        /// <summary>The 30 basic shapes on the joints: the figure as it was before the skinned body, and still is whenever that cannot be built.</summary>
        private void MakeShapes()
        {
            Shape(PrimitiveType.Sphere, _hips, 0f, -0.01f, 0f, 0.36f, 0.24f, 0.27f, Trousers);              // seat of the trousers

            // ---- upper body ----
            Shape(PrimitiveType.Capsule, _spine, 0f, 0.22f, 0f, 0.41f, 0.33f, 0.29f, Parka);                 // parka, a little bulky
            Shape(PrimitiveType.Cylinder, _spine, 0f, -0.06f, 0f, 0.42f, 0.095f, 0.30f, Parka);              // its hem, over the hips
            Shape(PrimitiveType.Sphere, _spine, 0f, 0.42f, 0f, 0.53f, 0.18f, 0.28f, Parka);                  // shoulders
            Shape(PrimitiveType.Sphere, _spine, 0f, 0.49f, -0.10f, 0.27f, 0.15f, 0.17f, Parka);              // hood, lying on the back of the neck
            Shape(PrimitiveType.Cylinder, _spine, 0f, 0.515f, 0.005f, 0.175f, 0.04f, 0.185f, Scarf);         // scarf
            Shape(PrimitiveType.Cube, _spine, -0.105f, 0.30f, 0.125f, 0.04f, 0.33f, 0.03f, Pack, -6f);       // pack straps
            Shape(PrimitiveType.Cube, _spine, 0.105f, 0.30f, 0.125f, 0.04f, 0.33f, 0.03f, Pack, -6f);

            // ---- backpack ----
            Shape(PrimitiveType.Cube, _pack, 0f, 0f, -0.085f, 0.30f, 0.40f, 0.17f, Pack);
            Shape(PrimitiveType.Cube, _pack, 0f, -0.07f, -0.19f, 0.20f, 0.16f, 0.05f, Pack);                 // outer pocket
            Shape(PrimitiveType.Cylinder, _pack, 0f, 0.235f, -0.075f, 0.125f, 0.165f, 0.125f, Bedroll, 0f, 90f); // bedroll on top

            // ---- head ----
            Shape(PrimitiveType.Sphere, _head, 0f, 0.13f, 0.005f, 0.19f, 0.23f, 0.21f, Skin);
            Shape(PrimitiveType.Sphere, _head, 0f, 0.115f, 0.108f, 0.03f, 0.04f, 0.035f, Skin);               // nose: shows which way they face
            Shape(PrimitiveType.Sphere, _head, 0f, 0.192f, -0.012f, 0.215f, 0.20f, 0.235f, Hat);              // wool toque
            Shape(PrimitiveType.Cylinder, _head, 0f, 0.192f, -0.008f, 0.222f, 0.028f, 0.24f, Cuff);           // its turned-up edge
            Shape(PrimitiveType.Sphere, _head, 0f, 0.302f, -0.02f, 0.065f, 0.065f, 0.065f, Cuff);             // bobble

            // ---- arms ----
            foreach (var (shoulder, elbow) in new[] { (_shL, _elL), (_shR, _elR) })
            {
                Shape(PrimitiveType.Capsule, shoulder, 0f, -0.145f, 0f, 0.125f, 0.165f, 0.125f, Parka);
                Shape(PrimitiveType.Capsule, elbow, 0f, -0.125f, 0f, 0.105f, 0.145f, 0.105f, Parka);
                Shape(PrimitiveType.Sphere, elbow, 0f, -0.30f, 0.005f, 0.095f, 0.14f, 0.11f, Mitts);
            }

            // ---- legs ----
            foreach (var (hip, knee, ankle) in new[] { (_hipL, _knL, _anL), (_hipR, _knR, _anR) })
            {
                Shape(PrimitiveType.Capsule, hip, 0f, -0.215f, 0f, 0.185f, 0.235f, 0.19f, Trousers);
                Shape(PrimitiveType.Capsule, knee, 0f, -0.19f, 0f, 0.15f, 0.21f, 0.155f, Trousers);
                Shape(PrimitiveType.Cylinder, ankle, 0f, 0.03f, 0f, 0.155f, 0.075f, 0.16f, Boots);               // boot shaft
                Shape(PrimitiveType.Capsule, ankle, 0f, -0.045f, 0.045f, 0.125f, 0.145f, 0.09f, Boots, 90f);      // the foot, lying forward
            }
        }

        private Transform Joint(string name, Transform parent, float x, float y, float z)
        {
            var go = new GameObject(name);
            _made.Add(go);
            var t = go.transform;
            t.SetParent(parent, false);
            t.localPosition = new Vector3(x, y, z);
            return t;
        }

        private void Shape(PrimitiveType type, Transform parent, float x, float y, float z, float sx, float sy, float sz, int colour, float turnX = 0f, float turnZ = 0f)
        {
            var go = GameObject.CreatePrimitive(type);
            _made.Add(go);
            // nothing of the figure may be in the way of the local player, of animals or of a bullet
            var col = go.GetComponent<Collider>();
            if (col != null)
            {
                try { col.enabled = false; } catch { } // off at once: taking it away only happens at the end of the frame
                UnityEngine.Object.Destroy(col);
            }
            var t = go.transform;
            t.SetParent(parent, false);
            t.localPosition = new Vector3(x, y, z);
            t.localScale = new Vector3(sx, sy, sz);
            if (turnX != 0f || turnZ != 0f) t.localRotation = Turn(turnX, 0f, turnZ);
            var r = go.GetComponent<Renderer>();
            if (r == null) return;
            Paint(r, colour);
            _shapes.Add((go, colour));
            Parts++;
        }

        // =====================================================================================
        // materials and colours
        // =====================================================================================
        /// <summary>
        /// The same way the old capsule got a look that the scene lights: the material Unity gives its basic shapes,
        /// in a copy of our own (one per colour, shared by every shape of that colour), with only its colour changed.
        /// </summary>
        private void Paint(Renderer r, int colour)
        {
            var m = _mat[colour];
            if (m != null) { r.sharedMaterial = m; return; }
            m = r.material;
            _mat[colour] = m; _matMade[colour] = true;
            Dress(m, colour);
        }

        /// <summary>
        /// The same material for a part of the skinned body, which has no basic shape to take it from: a basic shape
        /// is made for a moment, its material copied the proven way, and the shape thrown away again.
        /// </summary>
        private Material MaterialFor(int colour)
        {
            var m = _mat[colour];
            if (m != null) return m;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                try { var col = go.GetComponent<Collider>(); if (col != null) col.enabled = false; } catch { }
                go.transform.SetParent(_root, false);
                var r = go.GetComponent<Renderer>();
                if (r == null) throw new InvalidOperationException("a basic shape came without a renderer");
                m = r.material;
                if (m == null) throw new InvalidOperationException("a basic shape came without a material");
                _mat[colour] = m; _matMade[colour] = true;
                Dress(m, colour);
                return m;
            }
            finally
            {
                // never seen, never in the way: switched off now, gone at the end of the frame (the copy of the material stays, it is ours)
                try { go.SetActive(false); } catch { }
                try { UnityEngine.Object.Destroy(go); } catch { }
            }
        }

        private void Dress(Material m, int colour)
        {
            SetColour(m, colour);
            // cloth and wool, not plastic; a shader without these settings just keeps its own
            try { if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.06f); } catch { }
            try { if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.06f); } catch { }
            try { if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f); } catch { }
            try { var sh = m.shader; if (sh != null) ShaderName = sh.name; } catch { }
        }

        /// <summary>The colour a piece has right now: its own tint if it has one, else what the fixed outfit says.</summary>
        internal Color ColourOf(int colour)
        {
            // bare hands on the basic shapes: the mitts stay where they are and are painted as skin
            if (colour == Mitts && !_mitts && _body == null) return ColourOf(Skin);
            if (_tinted[colour]) return _tint[colour];
            if (colour == Cuff && _tinted[Hat]) { var h = _tint[Hat]; return Rgb(h.r * CuffShade, h.g * CuffShade, h.b * CuffShade); }
            return BaseColour(ColourSet, colour);
        }

        private void SetColour(Material m, int colour)
        {
            var c = ColourOf(colour);
            try { m.color = c; } catch { }
            try { if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c); } catch { }
        }

        private void Repaint(int colour) { if (_mat[colour] != null) SetColour(_mat[colour], colour); }
        private void RepaintAll() { for (int i = 0; i < Colours; i++) Repaint(i); }

        /// <summary>Another of the colour sets, on the figure as it stands (pieces with a tint of their own keep it).</summary>
        internal void SetColours(int set)
        {
            ColourSet = ((set % Sets) + Sets) % Sets;
            RepaintAll();
        }

        /// <summary>
        /// What is worn on the head, round the neck and on the hands. The skinned body has hair, a neck and bare hands
        /// underneath, so those parts are simply hidden; on the basic shapes the toque (with its edge and bobble) and
        /// the scarf are hidden and the mitts are painted as skin.
        /// </summary>
        internal void SetWorn(bool hat, bool scarf, bool mitts)
        {
            _hat = hat; _scarf = scarf; _mitts = mitts;
            if (_body != null)
            {
                _body.Show(Hat, hat); _body.Show(Cuff, hat);
                _body.Show(Scarf, scarf);
                _body.Show(Mitts, mitts);
            }
            else
            {
                foreach (var (go, colour) in _shapes)
                {
                    bool show = colour == Hat || colour == Cuff ? hat : colour != Scarf || scarf;
                    if (go != null && go.activeSelf != show) go.SetActive(show);
                }
            }
            Repaint(Mitts);
        }

        /// <summary>
        /// One piece in a colour of its own: parka 0, trousers 1, hat 2 (its edge, 3, follows as a darker shade unless
        /// it has a tint itself), mitts 5, boots 6, scarf 7; any other index works the same way.
        /// </summary>
        internal void SetTint(int colour, Color c)
        {
            if (colour < 0 || colour >= Colours) return;
            c.a = 1f;
            _tinted[colour] = true; _tint[colour] = c;
            Repaint(colour);
            if (colour == Hat) Repaint(Cuff);
        }

        /// <summary>Back to the colours of the fixed outfit.</summary>
        internal void ClearTints()
        {
            bool any = false;
            for (int i = 0; i < Colours; i++) { any |= _tinted[i]; _tinted[i] = false; }
            if (any) RepaintAll();
        }

        /// <summary>For the state dump: what is worn and which pieces have a colour of their own.</summary>
        internal string LookText
        {
            get
            {
                string worn = (_hat ? "hat" : "") + (_scarf ? (_hat ? "+" : "") + "scarf" : "") + (_mitts ? (_hat || _scarf ? "+" : "") + "mitts" : "");
                string tints = "";
                for (int i = 0; i < Colours; i++) if (_tinted[i]) tints += (tints.Length > 0 ? "," : "") + i + ":" + Hex(_tint[i]);
                return $"worn={(worn.Length > 0 ? worn : "none")} tints={(tints.Length > 0 ? tints : "-")}";
            }
        }

        internal static string Hex(Color c)
        {
            static int B(float v) => v <= 0f ? 0 : v >= 1f ? 255 : (int)(v * 255f + 0.5f);
            return $"#{B(c.r):x2}{B(c.g):x2}{B(c.b):x2}";
        }

        private void DestroyMaterials()
        {
            for (int i = 0; i < Colours; i++)
            {
                try { if (_mat[i] != null) UnityEngine.Object.Destroy(_mat[i]); } catch { }
                _mat[i] = null; _matMade[i] = false;
            }
        }

        /// <summary>
        /// For the state dump: are the things this figure made still there (materials made / still alive; for the
        /// skinned body its parts, whether a camera has them in view, and the size of the box they are drawn in).
        /// </summary>
        internal string BodyText
        {
            get
            {
                int made = 0, alive = 0;
                for (int i = 0; i < Colours; i++)
                {
                    if (!_matMade[i]) continue;
                    made++;
                    try { if (_mat[i] != null) alive++; } catch { }
                }
                string body = "";
                try { if (_body != null) body = _body.Report() + ", "; } catch { }
                return $"{body}{alive}/{made} materials alive";
            }
        }

        /// <summary>The copies of the material and the meshes of the skinned body are ours to clean up; the shapes and joints go with the root they hang under.</summary>
        internal void Destroy()
        {
            try { _body?.Destroy(); } catch { }
            _body = null;
            DestroyMaterials();
            foreach (var go in _made) { try { if (go != null) UnityEngine.Object.Destroy(go); } catch { } }
            _made.Clear();
            _shapes.Clear();
        }

        // =====================================================================================
        // posing (the numbers: FigurePose.cs)
        // =====================================================================================
        /// <summary>Forget where the figure was: it has been put somewhere else, that was not a stride.</summary>
        internal void Teleported() { _pose.Teleported(); }

        /// <summary>Play a one-off movement on top of whatever the figure does (FigureEvents.Recoil ... Nod).</summary>
        internal void Pulse(byte kind) { _pose.Pulse(kind); PulsesPlayed++; }

        /// <summary>
        /// One frame. x, z: where the figure's root is drawn now; yaw: the way it faces; the rest is what the other
        /// player is doing (activity: an ActivityKind number with its arg; limp 0 to 1). dt is real time, so the figure
        /// keeps moving while the game clock is paused or fast.
        /// </summary>
        internal void Animate(float dt, float x, float z, float yaw, bool crouch, bool downed, byte sleep, bool light, float lookPitch,
                              byte activity = 0, byte arg = 0, float limp = 0f)
        {
            var pose = _pose;
            pose.Step(dt, x, z, yaw, crouch, downed, sleep, light, lookPitch, activity, arg, limp);
            pose.Locals(_turns);
            var t = _turns;
            _hips.localPosition = new Vector3(pose.HipsX, pose.HipsY, pose.P[FigurePose.HZ]);
            _hips.localRotation = Q(t[0]);
            _spine.localRotation = Q(t[1]);
            _head.localRotation = Q(t[2]);
            _shL.localRotation = Q(t[4]); _elL.localRotation = Q(t[5]);
            _shR.localRotation = Q(t[7]); _elR.localRotation = Q(t[8]);
            _hipL.localRotation = Q(t[10]); _knL.localRotation = Q(t[11]); _anL.localRotation = Q(t[12]);
            _hipR.localRotation = Q(t[13]); _knR.localRotation = Q(t[14]); _anR.localRotation = Q(t[15]);

            // nobody sleeps on their backpack
            float pack = pose.Pack;
            if (MathF.Abs(pack - _packShown) > 0.004f)
            {
                _packShown = pack;
                bool show = pack > 0.03f;
                if (_body != null)
                {
                    // the pack is part of the skinned mesh and its joint is one of the mesh's bones: the joint stays
                    // switched on and only shrinks, to next to nothing (never to nothing: that is no size for a bone)
                    float size = show ? pack : 0.001f;
                    _pack.localScale = new Vector3(size, size, size);
                }
                else
                {
                    if (_pack.gameObject.activeSelf != show) _pack.gameObject.SetActive(show);
                    if (show) _pack.localScale = new Vector3(pack, pack, pack);
                }
            }
        }

        // (filled in field by field, like Rgb: no call into the game is needed to make a turn)
        private static Quaternion Q(PoseRot r) { Quaternion q = default; q.x = r.X; q.y = r.Y; q.z = r.Z; q.w = r.W; return q; }

        // ---- small maths, kept on this side so a frame costs as few calls into the game as possible ----
        private const float Deg = 0.017453292f;

        /// <summary>The turn Unity calls Euler(x, y, z) (about z first, then x, then y), in degrees.</summary>
        internal static Quaternion Turn(float x, float y, float z)
        {
            float hx = x * Deg * 0.5f, hy = y * Deg * 0.5f, hz = z * Deg * 0.5f;
            float sx = MathF.Sin(hx), cx = MathF.Cos(hx), sy = MathF.Sin(hy), cy = MathF.Cos(hy), sz = MathF.Sin(hz), cz = MathF.Cos(hz);
            Quaternion q = default;
            q.x = sx * cy * cz + cx * sy * sz;
            q.y = cx * sy * cz - sx * cy * sz;
            q.z = cx * cy * sz - sx * sy * cz;
            q.w = cx * cy * cz + sx * sy * sz;
            return q;
        }
    }
}
