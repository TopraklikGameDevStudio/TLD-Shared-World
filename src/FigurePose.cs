using System;

namespace TLDCoop
{
    /// <summary>A turn as Unity keeps one (x, y, z, w), worked out on plain numbers (the pose maths needs no Unity).</summary>
    internal struct PoseRot
    {
        public float X, Y, Z, W;
        public PoseRot(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        public static PoseRot Identity => new(0f, 0f, 0f, 1f);

        /// <summary>The turn Unity calls Euler(x, y, z) (about z first, then x, then y), in degrees.</summary>
        public static PoseRot Euler(float x, float y, float z)
        {
            const float H = 0.008726646f; // half a degree in radians
            float sx = MathF.Sin(x * H), cx = MathF.Cos(x * H), sy = MathF.Sin(y * H), cy = MathF.Cos(y * H), sz = MathF.Sin(z * H), cz = MathF.Cos(z * H);
            return new PoseRot(sx * cy * cz + cx * sy * sz, cx * sy * cz - sx * cy * sz, cx * cy * sz - sx * sy * cz, cx * cy * cz + sx * sy * sz);
        }

        /// <summary>b first, then a (as Unity's a * b).</summary>
        public static PoseRot operator *(PoseRot a, PoseRot b) => new(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

        /// <summary>The turn back (of a turn that is one: these all are).</summary>
        public PoseRot Inverse => new(-X, -Y, -Z, W);

        public PoseVec Apply(PoseVec v)
        {
            float tx = 2f * (Y * v.Z - Z * v.Y), ty = 2f * (Z * v.X - X * v.Z), tz = 2f * (X * v.Y - Y * v.X);
            return new PoseVec(v.X + W * tx + (Y * tz - Z * ty), v.Y + W * ty + (Z * tx - X * tz), v.Z + W * tz + (X * ty - Y * tx));
        }
    }

    internal struct PoseVec
    {
        public float X, Y, Z;
        public PoseVec(float x, float y, float z) { X = x; Y = y; Z = z; }
        public static PoseVec operator +(PoseVec a, PoseVec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static PoseVec operator -(PoseVec a, PoseVec b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static PoseVec operator *(PoseVec a, float k) => new(a.X * k, a.Y * k, a.Z * k);
        public float Dot(PoseVec b) => X * b.X + Y * b.Y + Z * b.Z;
        public float Length => MathF.Sqrt(X * X + Y * Y + Z * Z);
        public static PoseVec Lerp(PoseVec a, PoseVec b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
    }

    /// <summary>
    /// How the friend's figure stands and moves, as numbers (0.15: taken out of Figure.cs, which builds the body and
    /// turns its joints by what this works out). Nothing in here calls into Unity or the game: a frame costs no calls
    /// across, and the poses can be worked out and looked at outside the game.
    ///
    /// Every frame: the plain body (standing, crouching, sitting, asleep on the back, downed on the side) is blended
    /// from weights that glide towards what the player does; the walk or run is laid over it; then the activity
    /// (harvesting, aiming, reading ... see ActivityKind) fades in over that as a layer of its own, which owns only
    /// the parts of the body the work needs, so a friend who aims while walking keeps walking legs; last come the
    /// short pulses (a gun's kick, a throw, a flinch, a wave, a nod) on top of whatever the body does. A change of
    /// activity fades the old layer out while the new one fades in, so nothing is switched from one frame to the
    /// next and nothing pops. Where the hands must be at a place (a knife on the carcass, a spoon in the mouth, a
    /// rifle at the shoulder) a small two-joint reach (ArmTo) bends the arm there.
    ///
    /// Axes as Unity has them: x right, y up, z forward; the figure's root stands on the ground at its feet.
    /// </summary>
    internal sealed class FigurePose
    {
        // ---- one pose = these numbers (angles in degrees). "Pitch" of a limb is forward, "roll" is out to its own side ----
        internal const int HY = 0,      // height of the hips above the ground when the pose fixes it
                           HF = 1,      // 1 = the pose fixes the hips' height, 0 = the hips sit wherever the legs put them
                           HZ = 2,      // hips forward (+) or back (-) of the feet
                           BP = 3, BR = 4,          // whole body tipped over: backwards (-), onto its left side (+)
                           SP = 5,                  // upper body leaning forward
                           HP = 6, HR = 7,          // head: nod down (+), tilt to the left shoulder (+)
                           ALP = 8, ALR = 9, ALE = 10, ARP = 11, ARR = 12, ARE = 13,   // arms: pitch, roll, elbow bend
                           LLP = 14, LLR = 15, LLK = 16, LRP = 17, LRR = 18, LRK = 19, // legs: pitch, roll, knee bend
                           FLAT = 20,   // 1 = the feet are kept flat on the ground
                           // (0.15)
                           ALW = 21, ARW = 22,      // upper arm turned about its own length: a bent elbow then brings the forearm across the body
                           FL = 23, FR = 24,        // a foot turned on its ankle on top of FLAT, toes down (+): the tucked toes of a kneeling leg
                           ALY = 25, ARY = 26,      // a raised arm swung in towards the middle, about the upright
                           TW = 27,                 // upper body turned to its right (+) at the small of the back
                           HW = 28,                 // head turned to its right (+)
                           SR = 29,                 // upper body bent sideways, to its left (+)
                           N = 30;

        // ---- body measures (metres): the same numbers as Figure's joints and the skinned body's file ----
        internal const float Thigh = 0.43f, Shin = 0.40f, FootH = 0.09f, HipSocket = 0.02f;
        internal const float StandHips = HipSocket + Thigh + Shin + FootH; // 0.94
        private const float SpineUp = 0.06f, ShoulderX = 0.235f, ShoulderUp = 0.435f, UpperArm = 0.29f, Forearm = 0.30f, HeadUp = 0.50f, HeadFwd = 0.01f;

        // ---- the plain body (unchanged from 0.14.4; the numbers after FLAT are 0) ----
        private static readonly float[] StandP  = Full(StandHips, 0f,  0f,     0f,  0f,  2f,   0f,  0f,   3f,  7f, 12f,   3f,   7f, 12f,    0f, 2.5f,   2f,    0f, 2.5f,   2f, 1f);
        // (an arm's pitch is measured from the body it hangs on: with the back leaning forward by 38 it takes 38 to hang straight down)
        private static readonly float[] CrouchP = Full(StandHips, 0f, -0.14f,  0f,  0f, 38f, -24f,  0f,  46f,  8f, 50f,  46f,   8f, 50f,   74f,   5f, 122f,   74f,   5f, 122f, 1f);
        // on the ground with the knees up and the forearms on the knees (these leg angles put the seat on the ground by themselves)
        private static readonly float[] SitP    = Full(0.13f,     0f, -0.28f,  0f,  0f, 20f,  -8f,  0f,  55f, -5f, 55f,  55f,  -5f, 55f,  112f,   4f,  49f,  112f,   4f,  49f, 1f);
        // asleep: flat on the back, arms along the body
        private static readonly float[] BackP   = Full(0.16f,     1f,  0f,   -90f,  0f,  0f,  -4f,  0f, -10f,  9f,  4f, -10f,   9f,  4f,   -2f,   5f,   2f,   -2f,   5f,   2f, 0f);
        // downed: on the left side, rolled a little towards the back, knees drawn up, the upper arm fallen across the chest
        private static readonly float[] SideP   = Full(0.235f,    1f,  0f,   -10f, 90f,  6f,   8f, 42f,  62f,  2f, 48f,  40f, -62f, 42f,   24f,  10f,  38f,   52f, -24f,  72f, 0f);

        // ---- the lower body of the activities (0.15; only the hips and legs of these are used) ----
        // down on the right knee with the toes tucked under, the left foot flat in front: work on the ground
        private static readonly float[] KneelP = With(StandP, HY, 0.525f, HF, 1f, HZ, -0.04f, LLP, 88f, LLR, 5f, LLK, 92f, LRP, -6f, LRR, 4f, LRK, 98f, FLAT, 1f, FR, 104f);
        // squatting on both feet, knees apart: at a camp fire
        private static readonly float[] SquatP = With(StandP, HF, 0f, HZ, -0.12f, LLP, 88f, LLR, 11f, LLK, 140f, LRP, 88f, LRR, 11f, LRK, 140f, FLAT, 1f);
        // feet apart, knees bent, ready to strike or pull: breaking something down
        private static readonly float[] StanceP = With(StandP, HF, 0f, HZ, -0.05f, LLP, 22f, LLR, 9f, LLK, 34f, LRP, -2f, LRR, 9f, LRK, 22f, FLAT, 1f);
        // thrown on the back in a struggle, the pack under the shoulders, the left foot planted, the right knee up to kick
        private static readonly float[] FightP = With(StandP, HY, 0.17f, HF, 1f, HZ, 0f, BP, -80f, LLP, 30f, LLR, 8f, LLK, 52f, LRP, 44f, LRR, 8f, LRK, 74f, FLAT, 0f);
        // hanging on a rope by the hands, knees a little drawn up, feet loose
        private static readonly float[] HangP = With(StandP, HY, StandHips - 0.03f, HF, 1f, HZ, -0.02f, LLP, 30f, LLR, 4f, LLK, 58f, LRP, 30f, LRR, 4f, LRK, 58f, FLAT, 0f);
        // on a seat: thighs level, shins down. The hips stay at standing height: a seat in a car (or the like) is where
        // the game puts the player's eyes, and the eyes of a standing figure are where the camera is
        private static readonly float[] SeatP = With(StandP, HY, StandHips, HF, 1f, HZ, -0.02f, LLP, 86f, LLR, 6f, LLK, 84f, LRP, 86f, LRR, 6f, LRK, 84f, FLAT, 1f);

        private static float[] Full(params float[] first)
        {
            var a = new float[N];
            Array.Copy(first, a, Math.Min(first.Length, N));
            return a;
        }

        private static float[] With(float[] from, params float[] pairs)
        {
            var a = (float[])from.Clone();
            for (int i = 0; i + 1 < pairs.Length; i += 2) a[(int)pairs[i]] = pairs[i + 1];
            return a;
        }

        // ---- the activities, by the numbers of ActivityKind (the protocol's; kept here as plain numbers so this file needs nothing else) ----
        internal const byte Harvest = 1, BreakDown = 2, Craft = 3, Repair = 4, Read = 5, Cook = 6, FeedFire = 7, StartFire = 8, Fish = 9,
                            EatDrink = 10, Aim = 11, Struggle = 12, Climb = 13, Map = 14, Place = 15, Search = 16, Build = 17, Revive = 18,
                            Spray = 19, Carry = 20, Use = 21, Wave = 22, Sit = 23, KindCount = 24;
        // the args the poses look at (WeaponArg / AnimalArg numbers, and Activity.cs's own)
        private const byte WRifle = 1, WRevolver = 2, WBow = 3, WFlareGun = 4, WStone = 5, WSpear = 6, WNoiseMaker = 7, WThrown = 8, WShotgun = 9;
        private const byte ABear = 2;
        // the pulses (FigureEvents)
        internal const byte PRecoil = 1, PThrow = 2, PFlinch = 3, PWave = 4, PNod = 5;

        // =====================================================================================
        // what the figure is doing, frame to frame
        // =====================================================================================
        internal readonly float[] P = new float[N];
        /// <summary>Where the hips joint is: sideways sway and height above the feet (forward is P[HZ]).</summary>
        internal float HipsX, HipsY;
        /// <summary>The feet turned on their ankles (degrees about x, toes down +).</summary>
        internal float AnkleL, AnkleR;
        /// <summary>How big the backpack is drawn (nobody sleeps on their pack).</summary>
        internal float Pack = 1f;
        // The shoulders as turns. An arm bent by the reach (ArmTo) can be described by numbers far from the plain
        // pose's for nearly the same arm (a twist past half a turn, an elbow out to the side), and two turns of an arm
        // can be half a turn apart: averaged as numbers or as turns, arms could swing through the body or flip while
        // one activity fades into another. So while activities blend, each arm is blended where it is - the hand, the
        // elbow and the side the arm faces, as the chest sees them - and bent there once (SolveArm).
        private PoseRot _shL = PoseRot.Identity, _shR = PoseRot.Identity;
        private PoseVec _bzL = new(0f, 0f, 1f), _bzR = new(0f, 0f, 1f);       // the side each forearm folds to, last frame
        private PoseVec _sideL = new(-1f, 0f, -0.3f), _sideR = new(1f, 0f, -0.3f); // the side each elbow sticks out to, last frame
        private PoseVec _sideW = new(1f, 0f, -0.3f), _bzW = new(0f, 0f, 1f);       // the same for the right arm after the pulses (the wave)
        private const float ElbowTurnRate = 10.5f;   // radians per second an elbow may swing round to its other side (600 degrees)
        private float _limp;

        private float _wCrouch, _wSit, _wBack, _wSide, _wLight, _pitch;
        private float _speed, _fwd, _phase;
        private float _lx, _lz; private bool _hasLast;
        private readonly float _seed;
        private float _clock;

        /// <summary>Metres per second the figure is really moving at (smoothed), from where it was drawn frame to frame.</summary>
        internal float Speed => _speed;
        /// <summary>Where the head looks, degrees, down is positive (smoothed).</summary>
        internal float LookPitch => _pitch;

        internal FigurePose(float seed) { _seed = seed; Array.Copy(StandP, P, N); HipsY = StandHips; }

        /// <summary>Forget where the figure was: it has been put somewhere else, that was not a stride.</summary>
        internal void Teleported() { _hasLast = false; }

        // ---- the activity layers: the one asked for fades in, the others fade out ----
        private struct Layer { public byte Kind, Arg; public float W, Since; }
        private readonly Layer[] _layers = new Layer[8];   // (enough that a layer is faded out before its slot is needed again)
        private readonly float[] _base = new float[N], _acc = new float[N], _q = new float[N];

        // ---- the pulses ----
        private struct Pulsing { public byte Kind; public float T, Side; }
        private readonly Pulsing[] _pulses = new Pulsing[4];
        private int _pulseCount;
        /// <summary>Pulses started on this figure (for the state dump).</summary>
        internal int PulsesStarted => _pulseCount;

        /// <summary>
        /// Play a one-off movement (PRecoil ... PNod) on top of whatever the figure does. A pulse is never cut short (that
        /// would snap the body back in one frame): the same one asked for again before it has peaked is already
        /// happening and is left alone; after its peak the new one runs alongside the old one as it dies away.
        /// </summary>
        internal void Pulse(byte kind)
        {
            if (kind < PRecoil || kind > PNod) return;
            int free = -1;
            for (int i = 0; i < _pulses.Length; i++)
            {
                if (_pulses[i].Kind == kind && _pulses[i].T < PeakOf(kind)) return;
                if (_pulses[i].Kind == 0 && free < 0) free = i;
            }
            if (free < 0) return;   // four at once already: one more would not be seen anyway
            _pulseCount++;
            _pulses[free] = new Pulsing { Kind = kind, T = 0f, Side = ((_pulseCount * 7 + (int)_seed) & 1) == 0 ? -1f : 1f };
        }

        /// <summary>When a pulse is at its fullest (seconds after it began); a wave is "at its peak" for as long as the hand is up.</summary>
        private static float PeakOf(byte kind) => kind switch { PRecoil => 0.035f, PThrow => 0.3f, PFlinch => 0.05f, PWave => 1.5f, _ => 0.35f };

        /// <summary>For the state dump: the pulses running now ("kind@seconds"), or "-".</summary>
        internal string PulseText
        {
            get
            {
                string t = "";
                foreach (var pu in _pulses) if (pu.Kind != 0) t += (t.Length > 0 ? " " : "") + pu.Kind + "@" + pu.T.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                return t.Length > 0 ? t : "-";
            }
        }

        /// <summary>
        /// One frame. x, z: where the figure's root is drawn now; yaw: the way it faces; the rest is what the other
        /// player is doing (activity: an ActivityKind number, arg: what Activity.cs sends with it; limp: 0 to 1, how
        /// much the walk favours a hurt leg). dt is real time, so the figure keeps moving while the game clock is
        /// paused or fast.
        /// </summary>
        internal void Step(float dt, float x, float z, float yaw, bool crouch, bool downed, byte sleep, bool light, float lookPitch,
                           byte activity = 0, byte arg = 0, float limp = 0f)
        {
            if (dt < 0.0005f) dt = 0.0005f;
            if (dt > 0.1f) dt = 0.1f;
            _clock += dt;

            // ---- how fast is it really going (the legs follow what the eye sees, not what was sent) ----
            if (!_hasLast) { _lx = x; _lz = z; _hasLast = true; }
            float dx = x - _lx, dz = z - _lz; _lx = x; _lz = z;
            float inst = MathF.Sqrt(dx * dx + dz * dz) / dt;
            float yr = yaw * Deg;
            float instFwd = (dx * MathF.Sin(yr) + dz * MathF.Cos(yr)) / dt;
            if (inst > 12f) { inst = 0f; instFwd = 0f; } // a jump of the position, not a stride
            float k = 1f - MathF.Exp(-dt / 0.18f);
            _speed += (inst - _speed) * k;
            _fwd += (instFwd - _fwd) * k;

            // ---- glide towards what the player is doing ----
            bool lying = downed || sleep == 1, sitting = !downed && sleep == 2;
            Glide(ref _wSide, downed ? 1f : 0f, 3.5f, dt);
            Glide(ref _wBack, !downed && sleep == 1 ? 1f : 0f, 3f, dt);
            Glide(ref _wSit, sitting ? 1f : 0f, 3.5f, dt);
            Glide(ref _wCrouch, crouch && !lying && !sitting ? 1f : 0f, 7f, dt);
            Glide(ref _wLight, light ? 1f : 0f, 6f, dt);
            _pitch += (Clamp(lookPitch, -80f, 80f) - _pitch) * (1f - MathF.Exp(-10f * dt));

            float wC = Ease(_wCrouch), wSit = Ease(_wSit), wBack = Ease(_wBack), wSide = Ease(_wSide), wL = Ease(_wLight);
            float up = (1f - wSit) * (1f - wBack) * (1f - wSide);   // how much it is on its feet
            float lie = MathF.Max(wBack, wSide);

            var p = P;
            for (int i = 0; i < N; i++)
            {
                float v = StandP[i];
                v += (CrouchP[i] - v) * wC;
                v += (SitP[i] - v) * wSit;
                v += (BackP[i] - v) * wBack;
                v += (SideP[i] - v) * wSide;
                p[i] = v;
            }

            // ---- walking and running ----
            float gait = Ease(Clamp((_speed - 0.15f) / 0.45f, 0f, 1f)) * up;
            float run = Ease(Clamp((_speed - 2.6f) / 1.6f, 0f, 1f));
            float slow = Clamp(_speed / 1.6f, 0f, 1f);
            float swing = Lerp(Lerp(14f, 24f, slow), 34f, run);                 // how far a thigh swings
            float step = 2f * (Thigh + Shin) * MathF.Sin(swing * Deg) * Lerp(1.15f, 1.45f, run); // metres per step (a running step has air in it)
            // the stride follows the distance covered: faster means longer steps and a quicker beat, and walking
            // backwards runs the same steps the other way round
            float dir = _fwd < -0.25f && -_fwd > 0.5f * _speed ? -1f : 1f;
            _phase += dir * _speed / (2f * step) * 6.2831853f * dt;
            if (_phase > 6.2831853f) _phase -= 6.2831853f; else if (_phase < 0f) _phase += 6.2831853f;
            float s = MathF.Sin(_phase), c = MathF.Cos(_phase);
            float low = Lerp(1f, 0.6f, wC);                                      // crouched: shorter, flatter steps
            float A = swing * low, K = Lerp(46f, 82f, run) * Lerp(1f, 0.55f, wC), B = Lerp(Lerp(10f, 22f, slow), 36f, run) * low;
            float swL = Ease(MathF.Max(0f, c)), swR = Ease(MathF.Max(0f, -c));   // which leg is in the air, coming forward
            p[LLP] += gait * (A * s + 7f * run); p[LRP] += gait * (-A * s + 7f * run);
            p[LLK] += gait * (K * swL + 5f); p[LRK] += gait * (K * swR + 5f);
            p[ALP] += gait * -B * s; p[ARP] += gait * B * s;
            p[ALE] += gait * (Lerp(6f, 62f, run) + 8f * MathF.Max(0f, -s)); p[ARE] += gait * (Lerp(6f, 62f, run) + 8f * MathF.Max(0f, s));
            p[SP] += gait * Lerp(3f, 13f, run);
            p[TW] += -gait * Lerp(4f, 9f, run) * s;                              // shoulders turn against the hips
            // the foot in the air lets its toes hang while it is still behind and lifts them as it comes forward to land on the heel
            p[FL] += -gait * 16f * swL * s; p[FR] += gait * 16f * swR * s;

            // ---- standing still: breathing, shifting the weight, the head never quite still ----
            float still = (1f - gait) * up;
            float breath = MathF.Sin(_clock * 1.7f + _seed);
            float sway = MathF.Sin(_clock * 0.69f + _seed * 2f);
            p[SP] += 0.8f * breath * (still + wSit * (1f - lie)) + 0.7f * breath * wBack * (1f - wSide); // asleep: only the chest
            p[ALR] += 0.5f * breath * still; p[ARR] += 0.5f * breath * still;
            float lean = -1.2f * sway * still;
            p[BR] += lean; p[LLR] += lean; p[LRR] -= lean;                       // the hips tip, the legs stay on their feet
            HipsX = 0.012f * sway * still;
            p[HW] += 5f * MathF.Sin(_clock * 0.31f + _seed) * MathF.Sin(_clock * 0.17f + _seed * 3f) * still;

            // ---- looking up and down: mostly the head, a little of the back ----
            p[HP] += _pitch * 0.6f * (1f - lie);
            p[SP] += _pitch * 0.2f * up;

            // ---- a light in the right hand: forearm raised, held out in front, and that arm does not swing ----
            float hold = wL * (1f - lie);
            p[ARP] = Lerp(p[ARP], 42f + 0.9f * p[SP], hold); // (measured from the back: a leaning back takes the arm with it)
            p[ARR] = Lerp(p[ARR], 4f, hold);
            p[ARE] = Lerp(p[ARE], 72f, hold);

            // ---- a hurt leg (0.15, set from outside: RemotePlayers.SetGaitModifier) ----
            float hipsDip = 0f;
            Glide(ref _limp, Clamp(limp, 0f, 1f), 2f, dt);   // a limp comes and goes over a moment, never in one frame
            if (_limp > 0.001f)
            {
                float L = _limp;
                float lw = L * gait, ls = L * still;
                // walking: the right leg hardly bends as it swings and takes a short step, the body dips and leans over it while it carries
                float stanceR = Ease(MathF.Max(0f, c));
                p[LRK] -= lw * 0.6f * K * swR;
                p[LRP] += lw * 0.3f * A * s;
                p[BR] -= lw * 5f * stanceR;
                p[SP] += lw * 3f;
                hipsDip = lw * 0.03f * stanceR;
                // standing: the weight on the good leg
                p[BR] += ls * 2.5f; p[LRR] += ls * 3f; p[LRK] += ls * 9f; p[LRP] += ls * 4f;
            }

            // ---- what the player is doing (0.15) ----
            Layers(lying || sitting ? (byte)0 : activity, arg, dt);
            BlendLayers(gait, ElbowTurnRate * dt);

            // ---- one-off movements on top ----
            Pulses(dt, ElbowTurnRate * dt);

            // nothing bends the wrong way
            if (p[ALE] < 0f) p[ALE] = 0f; else if (p[ALE] > 165f) p[ALE] = 165f;
            if (p[ARE] < 0f) p[ARE] = 0f; else if (p[ARE] > 165f) p[ARE] = 165f;
            if (p[LLK] < 0f) p[LLK] = 0f; else if (p[LLK] > 165f) p[LLK] = 165f;
            if (p[LRK] < 0f) p[LRK] = 0f; else if (p[LRK] > 165f) p[LRK] = 165f;

            // ---- the hips sit where the longer-reaching leg puts them: that is the bob of a walk, and the drop of a crouch ----
            float onLegs = OnLegs(p);
            // running has both feet off the ground between steps: the body does not drop all the way with the legs
            onLegs += MathF.Max(0f, StandHips - 0.004f - onLegs) * 0.55f * run * gait * (1f - wC);
            HipsY = Lerp(onLegs, p[HY], Clamp(p[HF], 0f, 1f)) - hipsDip;
            float flat = Clamp(p[FLAT], 0f, 1f);
            // a planted foot stays level whatever the leg above it does
            AnkleL = flat * (p[LLP] - p[LLK]) + p[FL];
            AnkleR = flat * (p[LRP] - p[LRK]) + p[FR];
            Pack = 1f - wBack;

            // a number that is no number (it cannot come from these sums, but if it ever did, it would stay in the
            // remembered elbows for good): start again from standing, and count it
            if (float.IsNaN(HipsY + HipsX + p[SP] + p[HP] + p[BP] + _shL.W + _shR.W + _sideL.X + _sideR.X + _sideW.X + AnkleL + AnkleR)) Heal();
        }

        /// <summary>How often the pose had to start again from standing (for the state dump; 0 is right).</summary>
        internal int Healed;

        private void Heal()
        {
            Healed++;
            _wCrouch = _wSit = _wBack = _wSide = _wLight = _pitch = 0f;
            _speed = _fwd = _phase = 0f; _hasLast = false; _limp = 0f;
            Array.Clear(_layers, 0, _layers.Length);
            Array.Clear(_pulses, 0, _pulses.Length);
            Array.Copy(StandP, P, N);
            HipsX = 0f; HipsY = StandHips; AnkleL = AnkleR = 0f; Pack = 1f;
            _shL = ShoulderL(P); _shR = ShoulderR(P);
            _sideL = new PoseVec(-1f, 0f, -0.3f); _sideR = new PoseVec(1f, 0f, -0.3f); _sideW = _sideR;
            _bzL = _bzR = _bzW = new PoseVec(0f, 0f, 1f);
        }

        private static float OnLegs(float[] p)
        {
            float dropL = Thigh * MathF.Cos(p[LLP] * Deg) + Shin * MathF.Cos((p[LLP] - p[LLK]) * Deg);
            float dropR = Thigh * MathF.Cos(p[LRP] * Deg) + Shin * MathF.Cos((p[LRP] - p[LRK]) * Deg);
            return HipSocket + FootH + MathF.Max(dropL, dropR);
        }

        private static float HipsHeightOf(float[] q) => Lerp(OnLegs(q), q[HY], Clamp(q[HF], 0f, 1f));

        /// <summary>
        /// The turn of each of the 16 joints relative to its parent, in the order of SurvivorFile.BoneNames (Hips, Spine,
        /// Head, Pack, ShoulderL, ElbowL, HandL, ShoulderR, ElbowR, HandR, HipL, KneeL, AnkleL, HipR, KneeR, AnkleR).
        /// Figure turns its joints by exactly these (and puts the hips at HipsX, HipsY, P[HZ]).
        /// </summary>
        internal void Locals(PoseRot[] r)
        {
            var p = P;
            r[0] = PoseRot.Euler(p[BP], 0f, p[BR]);
            r[1] = PoseRot.Euler(p[SP], p[TW], p[SR]);
            r[2] = PoseRot.Euler(p[HP], p[HW], p[HR]);
            r[3] = PoseRot.Identity;
            r[4] = _shL;
            r[5] = PoseRot.Euler(-p[ALE], 0f, 0f);
            r[6] = PoseRot.Identity;
            r[7] = _shR;
            r[8] = PoseRot.Euler(-p[ARE], 0f, 0f);
            r[9] = PoseRot.Identity;
            r[10] = PoseRot.Euler(-p[LLP], 0f, -p[LLR]);
            r[11] = PoseRot.Euler(p[LLK], 0f, 0f);
            r[12] = PoseRot.Euler(AnkleL, 0f, 0f);
            r[13] = PoseRot.Euler(-p[LRP], 0f, p[LRR]);
            r[14] = PoseRot.Euler(p[LRK], 0f, 0f);
            r[15] = PoseRot.Euler(AnkleR, 0f, 0f);
        }

        // =====================================================================================
        // activity layers
        // =====================================================================================
        /// <summary>How quickly an activity's pose comes and goes (per second): a struggle is sudden, a rifle comes up fast, kneeling down takes a moment.</summary>
        private static float RateOf(byte kind) => kind switch
        {
            Struggle => 7f,
            Aim => 9f,
            Wave => 6f,
            Climb => 5f,
            EatDrink or Spray or Place or Search or Use or Map or Carry => 5f,
            _ => 3.5f,
        };

        private void Layers(byte kind, byte arg, float dt)
        {
            if (kind >= KindCount) kind = Use;   // a kind from a newer version: some work, at least
            int cur = -1;
            if (kind != 0)
            {
                for (int i = 0; i < _layers.Length; i++)
                    if (_layers[i].Kind == kind && _layers[i].Arg == arg) { cur = i; break; }
                if (cur < 0)
                {
                    // a free slot, else the faintest one gives way
                    cur = 0;
                    for (int i = 0; i < _layers.Length; i++)
                    {
                        if (_layers[i].Kind == 0) { cur = i; break; }
                        if (_layers[i].W < _layers[cur].W) cur = i;
                    }
                    _layers[cur] = new Layer { Kind = kind, Arg = arg, W = 0f, Since = _clock };
                }
            }
            for (int i = 0; i < _layers.Length; i++)
            {
                ref var l = ref _layers[i];
                if (l.Kind == 0) continue;
                float g = 1f - MathF.Exp(-RateOf(l.Kind) * dt);
                if (i == cur) { l.W += (1f - l.W) * g; if (l.W > 0.9995f) l.W = 1f; }
                else { l.W -= l.W * g; if (l.W < 0.002f) { l.W = 0f; l.Kind = 0; } }
            }
        }

        private void BlendLayers(float gait, float maxTurn)
        {
            var p = P;
            float total = 0f;
            for (int i = 0; i < _layers.Length; i++) if (_layers[i].Kind != 0) total += Ease(_layers[i].W);
            if (total < 0.0005f)
            {
                // the plain body: its arms go the same way as blended ones (bent where they are: the same arm), so
                // that nothing jumps when an activity starts or an elbow is still swinging round as one ends
                ArmSum lb = default, rb = default;
                lb.Add(ShoulderL(p), p[ALE], 1f); rb.Add(ShoulderR(p), p[ARE], 1f);
                _shL = SolveArm(lb, _sideL, _bzL, maxTurn, out p[ALE]);
                _shR = SolveArm(rb, _sideR, _bzR, maxTurn, out p[ARE]);
                Remember(_shL, p[ALE], ref _sideL, ref _bzL);
                Remember(_shR, p[ARE], ref _sideR, ref _bzR);
                return;
            }
            Array.Copy(p, _base, N);
            float norm = total > 1f ? 1f / total : 1f, keep = 1f - MathF.Min(total, 1f);
            for (int i = 0; i < N; i++) _acc[i] = _base[i] * keep;
            ArmSum l0 = default, r0 = default;
            if (keep > 0f) { l0.Add(ShoulderL(_base), _base[ALE], keep); r0.Add(ShoulderR(_base), _base[ARE], keep); }
            for (int li = 0; li < _layers.Length; li++)
            {
                var l = _layers[li];
                if (l.Kind == 0) continue;
                Array.Copy(_base, _q, N);
                Act(l.Kind, l.Arg, _clock - l.Since, _q, gait);
                float w = Ease(l.W) * norm;
                for (int i = 0; i < N; i++) _acc[i] += _q[i] * w;
                l0.Add(ShoulderL(_q), _q[ALE], w); r0.Add(ShoulderR(_q), _q[ARE], w);
            }
            Array.Copy(_acc, p, N);
            _shL = SolveArm(l0, _sideL, _bzL, maxTurn, out p[ALE]);
            _shR = SolveArm(r0, _sideR, _bzR, maxTurn, out p[ARE]);
            Remember(_shL, p[ALE], ref _sideL, ref _bzL);
            Remember(_shR, p[ARE], ref _sideR, ref _bzR);
        }

        /// <summary>Keeps the side an arm's elbow sticks out to and the side its forearm folds to (as the chest sees them).</summary>
        private static void Remember(PoseRot shoulder, float bend, ref PoseVec side, ref PoseVec fold)
        {
            var du = shoulder.Apply(new PoseVec(0f, -1f, 0f));
            var front = shoulder.Apply(new PoseVec(0f, 0f, 1f));
            float sb = MathF.Sin(bend * Deg), cb = MathF.Cos(bend * Deg);
            var hand = du * (UpperArm + Forearm * cb) + front * (Forearm * sb);
            var u = Norm(hand, du);
            var elbow = du * UpperArm;
            var off = elbow - u * elbow.Dot(u);
            // a straight arm has its elbow on the line to the hand: then the elbow points away from the fold
            side = off.Length > 0.002f ? Norm(off, side) : Norm(front * -1f - u * (-front.Dot(u)), side);
            fold = front;
        }

        /// <summary>An arm summed up where it is (as the chest sees it, from the shoulder): hand, elbow, the side it faces.</summary>
        private struct ArmSum
        {
            public PoseVec Hand, Elbow, Front;
            public void Add(PoseRot shoulder, float bend, float w)
            {
                var elbow = shoulder.Apply(new PoseVec(0f, -UpperArm, 0f));
                var hand = elbow + (shoulder * PoseRot.Euler(-bend, 0f, 0f)).Apply(new PoseVec(0f, -Forearm, 0f));
                Hand += hand * w; Elbow += elbow * w; Front += shoulder.Apply(new PoseVec(0f, 0f, 1f)) * w;
            }
        }

        /// <summary>
        /// The turn of a shoulder (and the elbow's bend) that puts the hand where the sum says, the elbow on its side.
        /// The forearm folds towards the side the arm faces; a nearly straight arm keeps facing that way.
        /// </summary>
        private static PoseRot SolveArm(ArmSum s, PoseVec lastSide, PoseVec lastFold, float maxTurn, out float bend)
        {
            const float a = UpperArm, b = Forearm;
            var h = s.Hand;
            float d = h.Length;
            bend = 0f;
            if (!(d > 1e-4f)) h = new PoseVec(0f, -1f, 0f);
            float dc = Clamp(d, 0.06f, a + b - 2e-5f);   // (an arm that is all but straight, like a sleeper's, stays as it is)
            var u = Norm(h, new PoseVec(0f, -1f, 0f));
            float cosA = Clamp((a * a + dc * dc - b * b) / (2f * a * dc), -1f, 1f), sinA = MathF.Sqrt(1f - cosA * cosA);
            // the elbow's side: where the summed elbow is, off the line to the hand. Two poses with their elbows on
            // opposite sides sum to an elbow on the line: then the side cannot jump across, it swings round at most
            // maxTurn per frame from where it was
            var prev = Norm(lastSide - u * lastSide.Dot(u), Norm(lastFold * -1f - u * (-lastFold.Dot(u)), new PoseVec(0f, 0f, -1f)));
            var el = s.Elbow - u * s.Elbow.Dot(u);
            float off = el.Length;
            var side = TurnTowards(prev, off > 0.003f ? el * (1f / off) : prev, u, maxTurn);
            var du = u * cosA + side * sinA;                      // the upper arm
            var df = Norm(u * dc - du * a, u);                   // the forearm
            bend = 180f - MathF.Acos(Clamp((a * a + b * b - dc * dc) / (2f * a * b), -1f, 1f)) * Rad;
            // which way the forearm folds: its own direction when the elbow is bent, the side the arm faces when it is not
            var fold = df - du * df.Dot(du);
            var face = s.Front - du * s.Front.Dot(du);
            var faceN = Norm(face, Norm(lastFold - du * lastFold.Dot(du), new PoseVec(0f, 0f, 1f)));
            var foldN = Norm(fold, faceN);
            float bent = Smooth01(MathF.Sin(bend * Deg), 0.1f, 0.35f);
            var bz = Norm(PoseVec.Lerp(faceN, foldN, bent), foldN);
            bz = Norm(bz - du * bz.Dot(du), faceN);
            return FromAxes(du, bz);
        }

        /// <summary>from turned towards to (both square to axis) by at most maxTurn radians, round the axis.</summary>
        private static PoseVec TurnTowards(PoseVec from, PoseVec to, PoseVec axis, float maxTurn)
        {
            float c = Clamp(from.Dot(to), -1f, 1f);
            if (MathF.Acos(c) <= maxTurn) return to;
            var perp = to - from * c;
            float pl = perp.Length;
            if (pl < 1e-4f)
            {
                // straight across: go round one way
                perp = new PoseVec(axis.Y * from.Z - axis.Z * from.Y, axis.Z * from.X - axis.X * from.Z, axis.X * from.Y - axis.Y * from.X);
                pl = perp.Length;
                if (pl < 1e-5f) return to;
            }
            perp = perp * (1f / pl);
            return Norm(from * MathF.Cos(maxTurn) + perp * MathF.Sin(maxTurn), to);
        }

        private static PoseVec Norm(PoseVec v, PoseVec fallback)
        {
            float l = v.Length;
            return l > 1e-5f ? v * (1f / l) : fallback;
        }

        /// <summary>The turn that hangs a limb along down (its own -y) and turns its own +z to front (front is square to down).</summary>
        private static PoseRot FromAxes(PoseVec down, PoseVec front)
        {
            var y = down * -1f;
            var z = front;
            var x = new PoseVec(y.Y * z.Z - y.Z * z.Y, y.Z * z.X - y.X * z.Z, y.X * z.Y - y.Y * z.X);
            float m00 = x.X, m01 = y.X, m02 = z.X, m10 = x.Y, m11 = y.Y, m12 = z.Y, m20 = x.Z, m21 = y.Z, m22 = z.Z;
            float tr = m00 + m11 + m22;
            PoseRot q;
            if (tr > 0f) { float t = MathF.Sqrt(tr + 1f) * 2f; q = new PoseRot((m21 - m12) / t, (m02 - m20) / t, (m10 - m01) / t, 0.25f * t); }
            else if (m00 > m11 && m00 > m22) { float t = MathF.Sqrt(1f + m00 - m11 - m22) * 2f; q = new PoseRot(0.25f * t, (m01 + m10) / t, (m02 + m20) / t, (m21 - m12) / t); }
            else if (m11 > m22) { float t = MathF.Sqrt(1f + m11 - m00 - m22) * 2f; q = new PoseRot((m01 + m10) / t, 0.25f * t, (m12 + m21) / t, (m02 - m20) / t); }
            else { float t = MathF.Sqrt(1f + m22 - m00 - m11) * 2f; q = new PoseRot((m02 + m20) / t, (m12 + m21) / t, 0.25f * t, (m10 - m01) / t); }
            return Unit(q);
        }

        private static PoseRot ShoulderL(float[] q) => PoseRot.Euler(-q[ALP], q[ALY], -q[ALR]) * PoseRot.Euler(0f, q[ALW], 0f);
        private static PoseRot ShoulderR(float[] q) => PoseRot.Euler(-q[ARP], -q[ARY], q[ARR]) * PoseRot.Euler(0f, -q[ARW], 0f);

        private static PoseRot Unit(PoseRot r)
        {
            float n = MathF.Sqrt(r.X * r.X + r.Y * r.Y + r.Z * r.Z + r.W * r.W);
            return n > 1e-6f ? new PoseRot(r.X / n, r.Y / n, r.Z / n, r.W / n) : PoseRot.Identity;
        }

        /// <summary>For the state dump: the activity layers as "kind/arg@weight", or "-".</summary>
        internal string LayerText
        {
            get
            {
                string t = "";
                foreach (var l in _layers) if (l.Kind != 0) t += (t.Length > 0 ? " " : "") + l.Kind + "/" + l.Arg + "@" + l.W.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                if (Healed > 0) t += (t.Length > 0 ? " " : "") + "healed=" + Healed;
                return t.Length > 0 ? t : "-";
            }
        }

        /// <summary>
        /// The pose of one activity, written over q (which holds the plain body with its walk): every number the work
        /// needs is set, the rest is left as it was. t = seconds since this activity began on this figure.
        /// </summary>
        private void Act(byte kind, byte arg, float t, float[] q, float gait)
        {
            float c = _clock + _seed;   // each figure's own clock: two friends at work do not move as one
            float in1 = Clamp(t / 0.8f, 0f, 1f);
            switch (kind)
            {
                case Harvest:
                {
                    Legs(q, KneelP);
                    q[SP] = 50f + 2f * MathF.Sin(c * 1.9f); q[TW] = 0f; q[SR] = 0f;
                    q[HP] = 16f; q[HW] = -5f * MathF.Sin(c * 0.4f); q[HR] = 0f;
                    var hold = new PoseVec(-0.12f, 0.36f, 0.47f);              // the other hand holds the carcass
                    if (arg == 1)
                    {
                        // quartering: hacking down with the hatchet (or the saw), slow up, quick down
                        float sd = Chop(c, 1.2f);
                        q[SP] -= 12f * (1f - sd);                                  // straighter while the arm is up
                        // the arm swings round the shoulder, from over it down onto the carcass (a straight line would pass through the shoulder)
                        ArmTo(q, true, Arc(Chest(q, ShoulderX, ShoulderUp, 0f), 0.56f, Lerp(-15f, 152f, sd), -12f), new PoseVec(1f, -0.1f, -0.6f));
                    }
                    else
                    {
                        // the knife saws along the carcass
                        float a = MathF.Sin(c * 6.9f), b = MathF.Cos(c * 6.9f);
                        ArmTo(q, true, new PoseVec(0.10f + 0.07f * a, 0.37f + 0.025f * MathF.Abs(b), 0.48f + 0.04f * b), new PoseVec(1f, -0.3f, -0.4f));
                    }
                    ArmTo(q, false, hold, new PoseVec(-1f, -0.3f, -0.4f));
                    break;
                }
                case BreakDown:
                {
                    Legs(q, StanceP);
                    q[SP] = 32f; q[TW] = 6f; q[SR] = 0f; q[HP] = 14f; q[HW] = -4f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // sawing: the saw goes to and fro, the other hand holds the piece
                        float a = MathF.Sin(c * 10f);
                        q[SP] += 2.5f * a;
                        ArmTo(q, true, new PoseVec(0.12f, 0.70f, 0.47f + 0.12f * a), new PoseVec(1f, -0.4f, -0.5f));
                        ArmTo(q, false, new PoseVec(-0.18f, 0.66f, 0.52f), new PoseVec(-1f, -0.5f, -0.2f));
                    }
                    else if (arg == 2)
                    {
                        // with bare hands: grip and tear, leaning back into each pull
                        float pull = Pull(c, 1.4f);
                        q[SP] -= 9f * pull;
                        ArmTo(q, true, new PoseVec(0.13f, 0.64f + 0.04f * pull, 0.54f - 0.15f * pull), new PoseVec(1f, -0.6f, -0.2f));
                        ArmTo(q, false, new PoseVec(-0.13f, 0.64f + 0.04f * pull, 0.54f - 0.15f * pull), new PoseVec(-1f, -0.6f, -0.2f));
                    }
                    else
                    {
                        // hacking with a hatchet: up over the shoulder, down onto the piece
                        float sd = Chop(c, 1.05f);
                        q[SP] += 10f * sd - 8f * (1f - sd);                       // up straight, then into the blow
                        ArmTo(q, true, Arc(Chest(q, ShoulderX, ShoulderUp, 0f), 0.56f, Lerp(-15f, 148f, sd), -10f), new PoseVec(1f, -0.1f, -0.5f));
                        ArmTo(q, false, new PoseVec(-0.17f, 0.64f, 0.54f), new PoseVec(-1f, -0.5f, -0.2f));
                    }
                    break;
                }
                case Craft:
                {
                    if (arg == 1)
                    {
                        // at a workbench: on the feet, hands busy at waist height
                        q[SP] = 14f + q[SP] * 0.2f; q[HP] = 28f; q[HW] = 0f;
                        ArmTo(q, true, new PoseVec(0.08f + 0.04f * MathF.Sin(c * 5f), 1.00f + 0.02f * MathF.Sin(c * 10f), 0.44f + 0.03f * MathF.Cos(c * 5f)), new PoseVec(1f, -0.6f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.10f, 0.99f + 0.02f * MathF.Sin(c * 3.3f), 0.42f), new PoseVec(-1f, -0.6f, -0.3f));
                    }
                    else
                    {
                        // out of the pack: down on one knee, the piece on the other knee
                        Legs(q, KneelP);
                        q[SP] = 30f; q[TW] = -6f; q[SR] = 0f; q[HP] = 26f; q[HW] = -6f; q[HR] = 0f;
                        ArmTo(q, true, new PoseVec(0.01f + 0.05f * MathF.Sin(c * 4.2f), 0.64f + 0.03f * MathF.Sin(c * 8.4f), 0.37f + 0.03f * MathF.Cos(c * 4.2f)), new PoseVec(0.6f, -1f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.11f, 0.62f, 0.37f), new PoseVec(-0.6f, -1f, -0.2f));
                    }
                    break;
                }
                case Repair:
                {
                    // sitting on the ground, the work in the lap
                    Legs(q, SitP);
                    q[SP] = 28f; q[TW] = 0f; q[SR] = 0f; q[HP] = 30f; q[HW] = 0f; q[HR] = 0f;
                    var lap = new PoseVec(0f, 0.44f, 0.16f);
                    var pr = new PoseVec(0.45f, -1f, -0.2f); var pll = new PoseVec(-0.45f, -1f, -0.2f);   // elbows in, close to the body
                    if (arg == 1)
                    {
                        // sharpening: the stone strokes along the blade
                        ArmTo(q, false, lap + new PoseVec(-0.09f, 0f, 0f), pll);
                        ArmTo(q, true, lap + new PoseVec(0.01f + 0.10f * Wave01(c, 0.75f), 0.01f, 0.02f), pr);
                    }
                    else if (arg == 2)
                    {
                        // cleaning a gun: the rod runs along the barrel across the lap
                        ArmTo(q, false, lap + new PoseVec(-0.17f, -0.02f, 0f), pll);
                        ArmTo(q, true, lap + new PoseVec(-0.04f + 0.20f * Wave01(c, 1.1f), 0f, 0.02f), pr);
                    }
                    else
                    {
                        // sewing: the needle in, the thread pulled out in an arc
                        float pl = Pull(c, 1.15f);
                        ArmTo(q, false, lap + new PoseVec(-0.07f, 0f, 0f), pll);
                        ArmTo(q, true, lap + new PoseVec(0.01f + 0.17f * pl, 0.20f * pl, 0.02f - 0.03f * pl), pr);
                    }
                    break;
                }
                case Read:
                {
                    // sitting with the book held up in both hands, now and then a page turned
                    Legs(q, SitP);
                    q[SP] = 22f; q[TW] = 0f; q[SR] = 0f; q[HP] = 30f + 1.5f * MathF.Sin(c * 0.5f); q[HW] = 0f; q[HR] = 0f;
                    float page = PageTurn(c, 7f);
                    var right = PoseVec.Lerp(new PoseVec(0.11f, 0.20f, 0.33f), new PoseVec(-0.06f, 0.26f, 0.35f), page);
                    ArmTo(q, false, Chest(q, -0.11f, 0.20f, 0.33f), new PoseVec(-0.4f, -1f, 0f));
                    ArmTo(q, true, Chest(q, right.X, right.Y, right.Z), new PoseVec(0.4f, -1f, 0f));
                    break;
                }
                case Cook:
                {
                    if (arg == 1)
                    {
                        // at a stove: standing, stirring, the other hand on the pot
                        q[SP] = 12f + q[SP] * 0.2f; q[HP] = 26f; q[HW] = 0f;
                        ArmTo(q, true, new PoseVec(0.08f + 0.05f * MathF.Cos(c * 5f), 0.98f, 0.46f + 0.05f * MathF.Sin(c * 5f)), new PoseVec(1f, -0.6f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.15f, 0.98f, 0.44f), new PoseVec(-1f, -0.6f, -0.3f));
                    }
                    else
                    {
                        // at a camp fire: squatting, stirring the pot in the fire, the other forearm on the knee
                        Legs(q, SquatP);
                        q[SP] = 30f; q[TW] = 4f; q[SR] = 0f; q[HP] = 22f; q[HW] = 0f; q[HR] = 0f;
                        ArmTo(q, true, new PoseVec(0.06f + 0.05f * MathF.Cos(c * 5f), 0.36f, 0.50f + 0.05f * MathF.Sin(c * 5f)), new PoseVec(1f, -0.4f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.16f, 0.42f, 0.30f), new PoseVec(-1f, -0.3f, -0.2f));
                    }
                    break;
                }
                case FeedFire:
                {
                    // squatting at the fire, putting fuel in: from the side, into the flames, back
                    Legs(q, SquatP);
                    q[SP] = 30f; q[TW] = 6f; q[SR] = 0f; q[HP] = 20f; q[HW] = 0f; q[HR] = 0f;
                    float f = Pull(c, 2.2f);
                    ArmTo(q, true, PoseVec.Lerp(new PoseVec(0.06f, 0.30f, 0.54f), new PoseVec(0.30f, 0.36f, 0.06f), f), new PoseVec(1f, -0.4f, -0.3f));
                    ArmTo(q, false, new PoseVec(-0.16f, 0.42f, 0.30f), new PoseVec(-1f, -0.3f, -0.2f));
                    break;
                }
                case StartFire:
                {
                    Legs(q, KneelP);
                    q[TW] = 0f; q[SR] = 0f; q[HW] = 0f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // the match is struck: down low, hands cupped round the tinder, blowing
                        q[SP] = 58f + 3f * MathF.Sin(c * 3.1f); q[HP] = 4f;
                        float strike = 0.012f * MathF.Sin(c * 14f) * (1f - in1);
                        ArmTo(q, true, new PoseVec(0.04f + strike, 0.28f, 0.43f), new PoseVec(1f, -0.2f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.04f, 0.28f, 0.43f), new PoseVec(-1f, -0.2f, -0.3f));
                    }
                    else
                    {
                        // laying the fire: arranging tinder and sticks
                        q[SP] = 44f; q[HP] = 14f;
                        ArmTo(q, true, new PoseVec(0.08f + 0.04f * MathF.Sin(c * 3f), 0.31f + 0.02f * MathF.Sin(c * 6f), 0.45f), new PoseVec(1f, -0.3f, -0.4f));
                        ArmTo(q, false, new PoseVec(-0.10f, 0.31f + 0.03f * MathF.Sin(c * 2.3f), 0.44f), new PoseVec(-1f, -0.3f, -0.4f));
                    }
                    break;
                }
                case Fish:
                {
                    // on one knee at the hole
                    Legs(q, KneelP);
                    q[TW] = 0f; q[SR] = 0f; q[HW] = 0f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // a fish on: pulling the line up hand over hand, leaning back
                        q[SP] = 14f; q[HP] = 26f;
                        float r1 = Wave01(c, 0.9f), r2 = Wave01(c + 0.45f, 0.9f);
                        ArmTo(q, true, new PoseVec(0.05f, 0.55f + 0.27f * r1, 0.40f - 0.06f * r1), new PoseVec(1f, -0.5f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.05f, 0.55f + 0.27f * r2, 0.40f - 0.06f * r2), new PoseVec(-1f, -0.5f, -0.3f));
                    }
                    else
                    {
                        // jigging the line: a quick lift, a slow fall; the other forearm on the knee
                        q[SP] = 26f; q[HP] = 30f;
                        ArmTo(q, true, new PoseVec(0.06f, 0.52f + 0.08f * Jig(c, 2.4f), 0.43f), new PoseVec(1f, -0.4f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.11f, 0.56f, 0.36f), new PoseVec(-1f, -0.4f, -0.2f));
                    }
                    break;
                }
                case EatDrink:
                {
                    // the legs stay as they are (standing, crouching, walking)
                    q[TW] = 0f; q[SR] = 0f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // drinking: the bottle at the mouth, the head going back
                        q[HP] = Lerp(q[HP] * 0.3f, -16f, in1); q[HW] = 0f;
                        ArmTo(q, true, Head(q, 0.02f, 0.04f, 0.17f), new PoseVec(1f, -0.6f, -0.2f));
                        ArmTo(q, false, Chest(q, -0.03f, 0.33f, 0.33f), new PoseVec(-1f, -0.8f, 0f));
                    }
                    else
                    {
                        // eating: one hand holds the food, the other takes a bite to the mouth now and then; chewing nods the head
                        float bite = Bite(c, 3.2f);
                        q[HP] = q[HP] * 0.5f + 10f - 6f * bite + 2.5f * bite * MathF.Sin(c * 9f); q[HW] = 0f;
                        var food = Chest(q, 0.02f, 0.25f, 0.31f);
                        var mouth = Head(q, 0.0f, 0.05f, 0.15f);
                        ArmTo(q, true, PoseVec.Lerp(food, mouth, bite), new PoseVec(1f, -0.8f, -0.1f));
                        ArmTo(q, false, Chest(q, -0.07f, 0.23f, 0.29f), new PoseVec(-1f, -0.8f, 0f));
                    }
                    break;
                }
                case Aim: AimPose(arg, q); break;
                case Struggle:
                {
                    // thrown on the back, the arms pushing the animal off, the legs kicking, the head turning away
                    Legs(q, FightP);
                    float n1 = Noise(c * 1.7f, 1f), n2 = Noise(c * 1.9f, 2f), n3 = Noise(c * 2.3f, 3f), n4 = Noise(c * 1.5f, 4f);
                    q[TW] = 8f * n1; q[SR] = 6f * n2;
                    q[HW] = 26f * Noise(c * 0.9f, 5f); q[HR] = 9f * n3;
                    if (arg == ABear)
                    {
                        // a bear: curled up, the arms over the head
                        q[SP] = 16f + 4f * n4; q[HP] = 30f;
                        q[LLP] = 74f + 6f * n1; q[LLK] = 112f; q[LRP] = 68f + 6f * n2; q[LRK] = 104f;
                        ArmTo(q, true, Chest(q, 0.10f + 0.03f * n2, 0.60f + 0.03f * n3, 0.20f), new PoseVec(1f, 0.2f, 0.4f));
                        ArmTo(q, false, Chest(q, -0.10f + 0.03f * n1, 0.60f + 0.03f * n4, 0.20f), new PoseVec(-1f, 0.2f, 0.4f));
                    }
                    else
                    {
                        q[SP] = 12f + 5f * n4; q[HP] = 18f + 8f * n3;
                        // the left foot stays planted (a little restless), the right leg kicks
                        q[LLK] += 7f * Noise(c * 2.1f, 6f); q[LRK] += 24f * Noise(c * 2.4f, 7f);
                        q[LLP] += 4f * Noise(c * 1.8f, 8f); q[LRP] += 14f * Noise(c * 2.0f, 9f);
                        ArmTo(q, true, Chest(q, 0.17f + 0.06f * n1, 0.50f + 0.09f * n2, 0.42f + 0.08f * n3), new PoseVec(1f, 0f, -0.2f));
                        ArmTo(q, false, Chest(q, -0.17f + 0.06f * n4, 0.48f + 0.09f * n3, 0.41f + 0.08f * n2), new PoseVec(-1f, 0f, -0.2f));
                    }
                    break;
                }
                case Climb:
                {
                    // hanging on the rope in front, hand over hand when going up or down, feet against it
                    Legs(q, HangP);
                    q[SP] = -4f; q[TW] = 0f; q[SR] = 0f; q[HP] = -20f; q[HW] = 0f; q[HR] = 0f;
                    const float RopeZ = 0.24f;
                    if (arg == 3)
                    {
                        // falling: arms and legs flung about
                        float n1 = Noise(c * 3f, 1f), n2 = Noise(c * 3.3f, 2f);
                        q[HP] = -30f; q[LLK] = 20f + 15f * n1; q[LRK] = 34f + 15f * n2; q[LLP] = 14f + 10f * n2; q[LRP] = -6f + 10f * n1;
                        ArmTo(q, true, new PoseVec(0.30f + 0.08f * n1, 1.78f + 0.08f * n2, 0.10f), new PoseVec(1f, -0.2f, -0.3f));
                        ArmTo(q, false, new PoseVec(-0.30f + 0.08f * n2, 1.80f + 0.08f * n1, 0.10f), new PoseVec(-1f, -0.2f, -0.3f));
                    }
                    else if (arg == 1 || arg == 2)
                    {
                        float ph = c / 1.4f * (arg == 1 ? 1f : -1f);
                        float hr = ClimbHand(ph), hl = ClimbHand(ph + 0.5f);
                        q[LLK] = 46f + 32f * Wave01(ph, 1f); q[LRK] = 46f + 32f * Wave01(ph + 0.5f, 1f);
                        q[LLP] = 22f + 24f * Wave01(ph, 1f); q[LRP] = 22f + 24f * Wave01(ph + 0.5f, 1f);
                        ArmTo(q, true, new PoseVec(0.035f, 1.66f + 0.28f * hr, RopeZ), new PoseVec(1f, -0.5f, -0.2f));
                        ArmTo(q, false, new PoseVec(-0.035f, 1.66f + 0.28f * hl, RopeZ), new PoseVec(-1f, -0.5f, -0.2f));
                    }
                    else
                    {
                        // holding still, one hand above the other
                        ArmTo(q, true, new PoseVec(0.035f, 1.93f, RopeZ), new PoseVec(1f, -0.5f, -0.2f));
                        ArmTo(q, false, new PoseVec(-0.035f, 1.74f, RopeZ), new PoseVec(-1f, -0.5f, -0.2f));
                    }
                    break;
                }
                case Map:
                {
                    // looking out over the land, then down at the map in the other hand to draw what was seen
                    float cyc = Wrap01(c / 7.5f) * 7.5f;
                    float look = Smooth01(cyc, 0f, 0.6f) * (1f - Smooth01(cyc, 3.8f, 4.5f));
                    q[TW] = 0f; q[SR] = 0f; q[HR] = 0f;
                    q[HW] = look * 38f * MathF.Sin(cyc * 0.9f);
                    q[HP] = Lerp(30f, q[HP] * 0.5f - 4f, look);
                    ArmTo(q, false, Chest(q, -0.10f, 0.25f, 0.31f), new PoseVec(-1f, -0.8f, 0f));
                    float draw = 1f - look;
                    ArmTo(q, true, Chest(q, 0.03f + 0.03f * draw * MathF.Sin(c * 9f), 0.26f + 0.02f * draw * MathF.Sin(c * 5f), 0.31f - 0.02f * look), new PoseVec(1f, -0.8f, 0f));
                    break;
                }
                case Place:
                {
                    // holding the thing out in front, bent over to set it down
                    q[LLK] += 10f; q[LRK] += 10f; q[LLP] += 5f; q[LRP] += 5f;
                    q[SP] = 24f; q[TW] = 0f; q[SR] = 0f; q[HP] = 26f; q[HW] = 0f; q[HR] = 0f;
                    float sw = 0.02f * MathF.Sin(c * 1.3f);
                    ArmTo(q, true, new PoseVec(0.13f + sw, 0.80f, 0.43f), new PoseVec(1f, -0.6f, -0.2f));
                    ArmTo(q, false, new PoseVec(-0.13f + sw, 0.80f, 0.43f), new PoseVec(-1f, -0.6f, -0.2f));
                    break;
                }
                case Search:
                {
                    // rummaging in a box or a locker in front: both hands, never still
                    q[SP] = 28f; q[TW] = 0f; q[SR] = 0f; q[HP] = 26f; q[HW] = 6f * MathF.Sin(c * 0.8f); q[HR] = 0f;
                    ArmTo(q, true, new PoseVec(0.12f + 0.05f * MathF.Cos(c * 4.4f), 0.86f + 0.04f * MathF.Sin(c * 8.8f), 0.48f + 0.06f * MathF.Sin(c * 4.4f)), new PoseVec(1f, -0.6f, -0.2f));
                    ArmTo(q, false, new PoseVec(-0.12f + 0.05f * MathF.Cos(c * 3.9f + 2f), 0.86f + 0.04f * MathF.Sin(c * 7.8f + 1f), 0.48f + 0.06f * MathF.Sin(c * 3.9f + 2f)), new PoseVec(-1f, -0.6f, -0.2f));
                    break;
                }
                case Build:
                {
                    // on one knee, scooping snow or setting stones with both arms in turn
                    Legs(q, KneelP);
                    q[SP] = 44f; q[TW] = 0f; q[SR] = 0f; q[HP] = 12f; q[HW] = 0f; q[HR] = 0f;
                    float sr = Pull(c, 1.6f), sl = Pull(c + 0.8f, 1.6f);
                    q[TW] = 6f * (sr - sl);
                    ArmTo(q, true, PoseVec.Lerp(new PoseVec(0.17f, 0.25f, 0.56f), new PoseVec(0.22f, 0.44f, 0.26f), sr), new PoseVec(1f, -0.3f, -0.3f));
                    ArmTo(q, false, PoseVec.Lerp(new PoseVec(-0.17f, 0.25f, 0.56f), new PoseVec(-0.22f, 0.44f, 0.26f), sl), new PoseVec(-1f, -0.3f, -0.3f));
                    break;
                }
                case Revive:
                {
                    // kneeling at the friend on the ground, both hands on them, pressing and lifting
                    Legs(q, KneelP);
                    float pump = Wave01(c, 0.8f);
                    q[SP] = 40f + 3f * pump; q[TW] = 0f; q[SR] = 0f; q[HP] = 24f; q[HW] = 0f; q[HR] = 0f;
                    ArmTo(q, true, new PoseVec(0.09f, 0.33f - 0.035f * pump, 0.48f), new PoseVec(1f, -0.2f, -0.3f));
                    ArmTo(q, false, new PoseVec(-0.09f, 0.33f - 0.035f * pump, 0.48f), new PoseVec(-1f, -0.2f, -0.3f));
                    break;
                }
                case Spray:
                {
                    // the can held out at a wall, painting in small circles
                    q[SP] = 6f + q[SP] * 0.3f; q[TW] = 4f; q[SR] = 0f; q[HP] = 4f; q[HW] = 4f; q[HR] = 0f;
                    ArmTo(q, true, Chest(q, 0.21f + 0.06f * MathF.Cos(c * 8f), 0.44f + 0.06f * MathF.Sin(c * 8f), 0.50f), new PoseVec(1f, -0.7f, 0f));
                    break;
                }
                case Carry:
                {
                    q[TW] *= 0.3f; q[SR] = 0f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // something carried on the right shoulder, both hands holding it there
                        q[SP] = 12f + q[SP] * 0.3f; q[BR] -= 3f; q[HW] = -8f;
                        ArmTo(q, true, Chest(q, 0.22f, 0.60f, -0.04f), new PoseVec(1f, -0.4f, 0.3f));
                        ArmTo(q, false, Chest(q, 0.02f, 0.50f, 0.16f), new PoseVec(-1f, -0.6f, 0f));
                    }
                    else
                    {
                        // pulling a travois: leaning into it, both hands back at the poles
                        q[SP] = 16f + q[SP] * 0.4f;
                        ArmTo(q, true, Chest(q, 0.27f, -0.12f, -0.12f), new PoseVec(1f, 0f, 0.4f));
                        ArmTo(q, false, Chest(q, -0.27f, -0.12f, -0.12f), new PoseVec(-1f, 0f, 0.4f));
                    }
                    break;
                }
                case Use:
                {
                    // something else that takes a while: hands busy in front
                    q[SP] = 16f + q[SP] * 0.3f; q[TW] = 0f; q[SR] = 0f; q[HP] = 26f; q[HW] = 0f; q[HR] = 0f;
                    ArmTo(q, true, new PoseVec(0.07f + 0.03f * MathF.Sin(c * 4.6f), 0.96f + 0.02f * MathF.Sin(c * 9.2f), 0.40f), new PoseVec(1f, -0.6f, -0.3f));
                    ArmTo(q, false, new PoseVec(-0.07f + 0.03f * MathF.Sin(c * 3.7f + 1f), 0.96f, 0.40f), new PoseVec(-1f, -0.6f, -0.3f));
                    break;
                }
                case Wave:
                {
                    // a hand raised high, waving
                    q[TW] = 0f; q[SR] = -3f; q[HR] = 0f;
                    ArmTo(q, true, Chest(q, 0.37f + 0.09f * MathF.Sin(c * 13f) * in1, 0.80f, 0.12f), new PoseVec(1f, -0.6f, 0.1f));
                    break;
                }
                case Sit:
                {
                    q[TW] = 0f; q[SR] = 0f; q[HR] = 0f;
                    if (arg == 1)
                    {
                        // in a snow shelter: sitting on the floor of it
                        Legs(q, SitP);
                        q[SP] = 18f; q[HP] = Lerp(q[HP], 0f, 0.5f);
                        q[ALP] = SitP[ALP]; q[ALR] = SitP[ALR]; q[ALE] = SitP[ALE]; q[ARP] = SitP[ARP]; q[ARR] = SitP[ARR]; q[ARE] = SitP[ARE];
                        q[ALW] = 0f; q[ARW] = 0f; q[ALY] = 0f; q[ARY] = 0f;
                    }
                    else
                    {
                        // on a seat (a car's: hands on the wheel; any other: hands on the thighs)
                        Legs(q, SeatP);
                        q[SP] = arg == 0 ? -6f : 2f; q[HP] = q[HP] * 0.6f;
                        var r = arg == 0 ? new PoseVec(0.17f, 1.22f, 0.40f) : new PoseVec(0.14f, 0.98f, 0.30f);
                        ArmTo(q, true, r, new PoseVec(1f, -1f, 0f));
                        ArmTo(q, false, new PoseVec(-r.X, r.Y, r.Z), new PoseVec(-1f, -1f, 0f));
                    }
                    break;
                }
                default:
                    // a kind this figure has no pose for: hands busy in front
                    Act(Use, 0, t, q, gait);
                    break;
            }
        }

        /// <summary>Aiming (arg = WeaponArg): the weapon points where the player looks; the legs keep walking.</summary>
        private void AimPose(byte arg, float[] q)
        {
            float pitch = Clamp(_pitch, -60f, 60f);
            float sp = MathF.Sin(pitch * Deg), cp = MathF.Cos(pitch * Deg);
            var aim = new PoseVec(0f, -sp, cp);                  // where the player looks (down is positive)
            q[SR] = 0f;
            // a shooter keeps the back fairly straight, also from a crouch; the head's own nod (HP) is on top of the
            // back's lean, so it is worked out to put the eyes where the player looks
            q[SP] = Clamp(q[SP], -10f, 16f);
            float lookFromBack = pitch - q[SP] - q[BP];
            switch (arg)
            {
                case WRevolver:
                case WFlareGun:
                {
                    // one arm straight out at eye height
                    q[TW] = 6f; q[HW] = -6f; q[HR] = 0f; q[HP] = lookFromBack;
                    var sh = Chest(q, ShoulderX, ShoulderUp, 0f);
                    ArmTo(q, true, sh + new PoseVec(-0.10f, 0.02f, 0f) + aim * 0.57f, new PoseVec(1f, -1f, 0f));
                    break;
                }
                case WBow:
                {
                    // side on: the bow arm straight out, the string drawn back to the cheek
                    q[TW] = 46f; q[HW] = -44f; q[HR] = -4f; q[HP] = lookFromBack;
                    var sh = Chest(q, -ShoulderX, ShoulderUp, 0f);
                    ArmTo(q, false, sh + new PoseVec(0.02f, 0f, 0f) + aim * 0.58f, new PoseVec(-0.3f, -1f, 0f));
                    ArmTo(q, true, Head(q, 0.07f, 0.0f, 0.06f), new PoseVec(1f, 0.25f, -1f));
                    break;
                }
                case WStone:
                case WNoiseMaker:
                case WThrown:
                {
                    // winding up to throw: the arm back over the shoulder, the other forward, the body turned
                    q[TW] = 26f; q[HW] = -24f; q[HR] = 0f; q[HP] = lookFromBack; q[SR] = -5f;
                    ArmTo(q, true, Chest(q, 0.33f, 0.60f, -0.20f), new PoseVec(1f, -0.4f, -0.2f));
                    ArmTo(q, false, Chest(q, -0.12f, 0.36f, 0.42f) + aim * 0.05f, new PoseVec(-1f, -0.5f, 0f));
                    break;
                }
                case WSpear:
                {
                    // the bear spear braced low in both hands, point forward, knees bent
                    q[LLK] += 22f; q[LRK] += 22f; q[LLP] += 12f; q[LRP] += 12f;
                    q[TW] = 14f; q[HW] = -12f; q[HR] = 0f; q[HP] = lookFromBack + 6f;
                    ArmTo(q, true, Chest(q, 0.20f, 0.10f, 0.10f), new PoseVec(1f, -0.3f, -0.5f));
                    ArmTo(q, false, Chest(q, -0.03f, 0.18f, 0.46f), new PoseVec(-1f, -0.8f, 0f));
                    break;
                }
                default:
                {
                    // a rifle or shotgun (and anything unknown): the stock at the right shoulder, the head down on it,
                    // the left hand well forward under the barrel
                    q[TW] = 18f; q[HW] = -15f; q[HR] = -7f; q[HP] = lookFromBack + 4f;   // (a little down onto the stock)
                    var pocket = Chest(q, 0.16f, 0.41f, 0.03f);
                    var down = new PoseVec(0f, -cp, -sp);                 // under the line of the barrel
                    ArmTo(q, true, pocket + aim * 0.19f + down * 0.05f + new PoseVec(-0.03f, 0f, 0f), new PoseVec(1f, -0.7f, -0.2f));
                    ArmTo(q, false, pocket + aim * 0.50f + down * 0.06f + new PoseVec(-0.07f, 0f, 0f), new PoseVec(-0.3f, -1f, 0f));
                    break;
                }
            }
        }

        // ---- the pulses: added on top of everything ----
        private void Pulses(float dt, float maxTurn)
        {
            var p = P;
            // the arms' share of the pulses: swings forward (pitch) and out (roll), and how far the right hand goes up to wave
            float lp = 0f, lr = 0f, rp = 0f, rr = 0f, wave = 0f, waveRoll = 0f;
            for (int i = 0; i < _pulses.Length; i++)
            {
                ref var pu = ref _pulses[i];
                if (pu.Kind == 0) continue;
                pu.T += dt;
                float t = pu.T, sd = pu.Side;
                switch (pu.Kind)
                {
                    case PRecoil:
                    {
                        // the gun kicks: arms and head up, shoulders back, settling within a third of a second
                        float e = t < 0.035f ? t / 0.035f : MathF.Exp(-(t - 0.035f) / 0.1f);
                        p[SP] -= 4f * e; p[HP] -= 5f * e; rp += 9f * e; lp += 7f * e; p[TW] += 3f * e; p[ARE] -= 6f * e;
                        if (t > 0.5f) pu.Kind = 0;
                        break;
                    }
                    case PThrow:
                    {
                        // the throwing arm comes over and down, the body turns into it
                        float u = Clamp(t / 0.55f, 0f, 1f), e = MathF.Sin(u * MathF.PI);
                        e *= e;                                      // no speed at either end: it starts and stops smoothly
                        float fwd = Ease(u);
                        rp += 115f * e * (0.4f + 0.6f * fwd); p[ARE] -= 45f * e; rr -= 6f * e;
                        p[TW] -= 26f * e; p[SP] += 9f * e; lp -= 20f * e;
                        if (t > 0.55f) pu.Kind = 0;
                        break;
                    }
                    case PFlinch:
                    {
                        // a jolt: back and to one side, head jerked, arms drawn in, knees giving a little
                        float e = t < 0.05f ? t / 0.05f : MathF.Exp(-(t - 0.05f) / 0.13f);
                        p[SP] -= 7f * e; p[SR] += 6f * sd * e; p[HP] -= 6f * e; p[HR] += 9f * sd * e; p[TW] += 5f * sd * e;
                        lp += 14f * e; rp += 14f * e; p[ALE] += 22f * e; p[ARE] += 22f * e;
                        p[LLK] += 7f * e; p[LRK] += 7f * e;
                        if (t > 0.6f) pu.Kind = 0;
                        break;
                    }
                    case PWave:
                    {
                        // a short wave of the right hand
                        float env = Smooth01(t, 0f, 0.3f) * (1f - Smooth01(t, 1.5f, 1.85f));
                        wave = MathF.Max(wave, env); waveRoll = 26f + 12f * MathF.Sin(t * 13f);
                        if (t > 1.85f) pu.Kind = 0;
                        break;
                    }
                    case PNod:
                    {
                        // a nod: down and up again
                        float u = Clamp(t / 0.7f, 0f, 1f);
                        p[HP] += 10f * MathF.Sin(u * MathF.PI);
                        if (t > 0.7f) pu.Kind = 0;
                        break;
                    }
                    default: pu.Kind = 0; break;
                }
            }
            // in the chest's frame, after the arm's own turn: forward about x, out to its own side about z
            if (lp != 0f || lr != 0f) _shL = PoseRot.Euler(-lp, 0f, -lr) * _shL;
            if (rp != 0f || rr != 0f) _shR = PoseRot.Euler(-rp, 0f, rr) * _shR;
            p[ALE] = Clamp(p[ALE], 0f, 165f); p[ARE] = Clamp(p[ARE], 0f, 165f);
            // the raised hand, blended where the hand is (the arm may be anywhere when the wave starts); run every frame,
            // waving or not, so the right elbow never jumps when a wave begins or ends
            ArmSum w = default;
            w.Add(_shR, p[ARE], 1f - wave);
            if (wave > 0f) w.Add(PoseRot.Euler(-150f, 0f, waveRoll), 38f, wave);
            _shR = SolveArm(w, _sideW, _bzW, maxTurn, out p[ARE]);
            Remember(_shR, p[ARE], ref _sideW, ref _bzW);
        }

        // =====================================================================================
        // reaching: where the body is, and an arm bent to a place
        // =====================================================================================
        private void ChestOf(float[] q, out PoseVec pos, out PoseRot rot)
        {
            var hipsRot = PoseRot.Euler(q[BP], 0f, q[BR]);
            pos = new PoseVec(0f, HipsHeightOf(q), q[HZ]) + hipsRot.Apply(new PoseVec(0f, SpineUp, 0f));
            rot = hipsRot * PoseRot.Euler(q[SP], q[TW], q[SR]);
        }

        /// <summary>A point given in the chest's own frame (from the small of the back: x right, y up, z forward), in the figure's frame.</summary>
        private PoseVec Chest(float[] q, float x, float y, float z)
        {
            ChestOf(q, out var pos, out var rot);
            return pos + rot.Apply(new PoseVec(x, y, z));
        }

        /// <summary>A point given in the head's own frame (from the neck joint), in the figure's frame.</summary>
        private PoseVec Head(float[] q, float x, float y, float z)
        {
            ChestOf(q, out var pos, out var rot);
            var neck = pos + rot.Apply(new PoseVec(0f, HeadUp, HeadFwd));
            var head = rot * PoseRot.Euler(q[HP], q[HW], q[HR]);
            return neck + head.Apply(new PoseVec(x, y, z));
        }

        /// <summary>
        /// Bends one arm so that its wrist is at target (figure frame, metres), the elbow out towards pole (a direction
        /// in the figure frame). A target out of reach gets the arm stretched towards it. Sets that arm's pitch, roll,
        /// twist and elbow (and no swing about the upright), so it blends with the plain poses' numbers.
        /// </summary>
        private void ArmTo(float[] q, bool right, PoseVec target, PoseVec pole)
        {
            ChestOf(q, out var cpos, out var crot);
            var inv = crot.Inverse;
            var shoulder = cpos + crot.Apply(new PoseVec(right ? ShoulderX : -ShoulderX, ShoulderUp, 0f));
            var t = inv.Apply(target - shoulder);            // the hand as the shoulder sees it, in the chest's frame
            var pl = inv.Apply(pole);
            const float a = UpperArm, b = Forearm;
            float d = t.Length;
            if (!(d > 1e-4f)) return;
            float dc = Clamp(d, 0.08f, a + b - 0.002f);
            var u = t * (1f / d);
            float cosA = Clamp((a * a + dc * dc - b * b) / (2f * a * dc), -1f, 1f), sinA = MathF.Sqrt(1f - cosA * cosA);
            // the elbow goes to the pole's side of the line from shoulder to hand
            var pp = pl - u * pl.Dot(u);
            float ppl = pp.Length;
            if (ppl < 1e-3f)
            {
                pp = new PoseVec(0f, -1f, 0f) - u * (-u.Y);
                ppl = pp.Length;
                if (ppl < 1e-3f) { pp = new PoseVec(right ? 1f : -1f, 0f, 0f); ppl = 1f; }
            }
            pp = pp * (1f / ppl);
            var du = u * cosA + pp * sinA;                    // the upper arm
            var df = u * dc - du * a;                         // the forearm, to the (reachable) hand
            float dfl = df.Length;
            df = dfl > 1e-5f ? df * (1f / dfl) : u;
            float bend = 180f - MathF.Acos(Clamp((a * a + b * b - dc * dc) / (2f * a * b), -1f, 1f)) * Rad;
            // the upper arm as a roll out to the side and a pitch forward (a hand overhead and a little back stays continuous)
            float zTurn = MathF.Asin(Clamp(du.X, -1f, 1f)) * Rad;
            float pitch = MathF.Atan2(du.Z, -du.Y) * Rad;
            if (pitch < -90f) pitch += 360f;
            // the turn of the upper arm about its length that puts the bent forearm where it must go
            var main = PoseRot.Euler(-pitch, 0f, zTurn);
            var fl = main.Inverse.Apply(df);
            float twist = MathF.Atan2(fl.X, fl.Z) * Rad;
            float sb = MathF.Sin(bend * Deg);
            if (sb < 0.15f) twist *= sb / 0.15f;               // a straight arm has no side to bend to
            if (float.IsNaN(pitch) || float.IsNaN(zTurn) || float.IsNaN(twist) || float.IsNaN(bend)) return;
            if (right) { q[ARP] = pitch; q[ARR] = zTurn; q[ARY] = 0f; q[ARW] = -twist; q[ARE] = bend; }
            else { q[ALP] = pitch; q[ALR] = -zTurn; q[ALY] = 0f; q[ALW] = twist; q[ALE] = bend; }
        }

        private static void Legs(float[] q, float[] from)
        {
            q[HY] = from[HY]; q[HF] = from[HF]; q[HZ] = from[HZ]; q[BP] = from[BP]; q[BR] = from[BR];
            for (int i = LLP; i <= LRK; i++) q[i] = from[i];
            q[FLAT] = from[FLAT]; q[FL] = from[FL]; q[FR] = from[FR];
        }

        // ---- motions (all smooth, all repeating) ----
        /// <summary>0..1..0 over a period, smooth.</summary>
        private static float Wave01(float t, float period) => 0.5f - 0.5f * MathF.Cos(t / period * 6.2831853f);
        private static float Wrap01(float v) => v - MathF.Floor(v);
        /// <summary>A strike: slowly up (0 = up) and quickly down (1 = struck), resting a moment at the bottom.</summary>
        private static float Chop(float t, float period)
        {
            float u = Wrap01(t / period);
            if (u < 0.55f) return 1f - Ease(u / 0.55f);          // lifting
            if (u < 0.75f) return Ease((u - 0.55f) / 0.2f);      // striking
            return 1f;                                           // on the piece
        }
        /// <summary>A pull: out quickly (to 1), back slowly, smooth at both ends.</summary>
        private static float Pull(float t, float period)
        {
            float u = Wrap01(t / period);
            return u < 0.35f ? Ease(u / 0.35f) : 1f - Ease((u - 0.35f) / 0.65f);
        }
        /// <summary>A jig of a fishing line: a quick lift, then a slow fall.</summary>
        private static float Jig(float t, float period)
        {
            float u = Wrap01(t / period);
            return u < 0.18f ? Ease(u / 0.18f) : 1f - Ease((u - 0.18f) / 0.82f);
        }
        /// <summary>A bite: to the mouth, a moment there, back down, a while at the food (1 = at the mouth).</summary>
        private static float Bite(float t, float period)
        {
            float u = Wrap01(t / period);
            if (u < 0.2f) return Ease(u / 0.2f);
            if (u < 0.45f) return 1f;
            if (u < 0.65f) return 1f - Ease((u - 0.45f) / 0.2f);
            return 0f;
        }
        /// <summary>A page turned every period seconds: the hand goes over (1) and comes back.</summary>
        private static float PageTurn(float t, float period)
        {
            float u = Wrap01(t / period) * period;
            return Smooth01(u, 0f, 0.45f) * (1f - Smooth01(u, 0.7f, 1.2f));
        }
        /// <summary>Hand over hand on a rope: up quickly while gripping loosely, then pulled down while the other hand moves.</summary>
        private static float ClimbHand(float ph)
        {
            float u = Wrap01(ph);
            return u < 0.5f ? Ease(u / 0.5f) : 1f - Ease((u - 0.5f) / 0.5f);
        }
        private static float Smooth01(float v, float from, float to) => Ease(Clamp((v - from) / (to - from), 0f, 1f));
        /// <summary>
        /// A point r metres from pivot (figure frame) in the upright plane through the figure's forward, turned by side
        /// degrees about the upright (+ = to the right): angle 0 = straight up, 90 = straight ahead, 180 = straight down.
        /// </summary>
        private static PoseVec Arc(PoseVec pivot, float r, float angle, float side)
        {
            float fwd = MathF.Sin(angle * Deg) * r;
            return pivot + new PoseVec(MathF.Sin(side * Deg) * fwd, MathF.Cos(angle * Deg) * r, MathF.Cos(side * Deg) * fwd);
        }
        /// <summary>A restless number between -1 and 1 that never repeats quickly (three waves that do not fit each other).</summary>
        private static float Noise(float t, float seed) =>
            (MathF.Sin(t * 1.0f + seed * 1.7f) * 0.5f + MathF.Sin(t * 2.31f + seed * 2.9f) * 0.3f + MathF.Sin(t * 4.13f + seed * 4.1f) * 0.2f);

        // ---- small maths ----
        internal const float Deg = 0.017453292f, Rad = 57.29578f;
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;
        private static float Ease(float t) => t * t * (3f - 2f * t);
        private static void Glide(ref float w, float to, float rate, float dt)
        {
            w += (to - w) * (1f - MathF.Exp(-rate * dt));
            if (w < 0.0005f) w = 0f; else if (w > 0.9995f) w = 1f;
        }
    }
}
