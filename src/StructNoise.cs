using System;
using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    internal sealed partial class StructureSync
    {
        internal const byte KNoise = 9;
        private NoiseKind _noise;

        /// <summary>(integration, for wp12's keypads) see LockKind.OpenForKeypad; falls back to the game's own call.</summary>
        internal static void OpenLockForKeypad(Lock l)
        {
            var s = Instance;
            if (s != null && s._locks != null) s._locks.OpenForKeypad(l);
            else l.SetLockState(LockState.Unlocked);
        }

        /// <summary>(integration, for EffectSync) see NoiseKind.BurnsNear.</summary>
        internal static bool FriendNoiseBurnsNear(Vector3 pos, float r = 6f)
        {
            try { var s = Instance; return s != null && s._noise != null && s._noise.BurnsNear(pos, r); } catch { return false; }
        }

        // =========================================================================================================
        // noise makers (thrown and burning)
        // The game: a NoiseMakerItem is a gear item; lit (Ignite) its wick burns (WickLit), then it goes off (Detonate ->
        // HasDetonated: a bang, animals near it flee, a player next to it is hurt). Throwing one is an item throw: the
        // item sync lays a copy of it at the friends' feet, but an unlit one, which would stay there as a free, unused
        // noise maker. Here: a lit one this game's player threw is followed; its lit state goes to the friends (loaded
        // into their copy with Deserialize, the game's load path, so it burns and goes off there too), and when it goes
        // off a copy that did not light is taken away and the bang is heard where it was (GameSound).
        // =========================================================================================================
        internal sealed class NoiseKind : Kind
        {
            private const byte Fresh = 0, WickLit = 1, Detonate = 2, HasDetonated = 4, Wet = 5;
            private sealed class Track { public NoiseMakerItem Item; public IntPtr Ptr; public string Key; public Vector3 Pos; public byte State; public float Until; }
            private readonly List<Track> _mine = new();          // lit noise makers this game's player threw
            private readonly HashSet<IntPtr> _theirs = new();    // ones lit here from a friend's message (never told back)
            private NoiseMakerItem[] _all; private float _nextList;

            public NoiseKind(StructureSync s) : base(s, KNoise, "noise") { }

            public override int CountHere() => _all?.Length ?? 0;
            public override void Clear() { _mine.Clear(); _theirs.Clear(); _all = null; _nextList = 0f; }
            public override void Snapshot(float now) { Clear(); }

            private static byte StateOf(NoiseMakerItem n) { try { return (byte)(int)n.m_State; } catch { return 255; } }
            private static GearItem GearOf(NoiseMakerItem n) { try { return n.m_GearItem ?? n.GetComponent<GearItem>(); } catch { return null; } }
            private static bool InWorld(NoiseMakerItem n)
            {
                try { var gi = GearOf(n); return (gi == null || !gi.m_InPlayerInventory) && n.gameObject.activeInHierarchy; } catch { return false; }
            }

            public override void Watch(float now, Vector3 me)
            {
                if (now >= _nextList)
                {
                    _nextList = now + 1f;
                    try { _all = UnityEngine.Object.FindObjectsOfType<NoiseMakerItem>(); } catch { _all = null; }
                    if (_all != null)
                        foreach (var n in _all)
                        {
                            if (n == null) continue;
                            byte st = StateOf(n);
                            if (st != WickLit && st != Detonate) continue;
                            var ptr = n.Pointer;
                            if (_theirs.Contains(ptr) || _mine.Exists(t => t.Ptr == ptr) || !InWorld(n)) continue;
                            if ((n.transform.position - me).sqrMagnitude > 40f * 40f) continue;
                            var gi = GearOf(n);
                            var t = new Track { Item = n, Ptr = ptr, Key = KeyOf(gi != null ? gi.gameObject : n.gameObject, true), Pos = n.transform.position, State = st, Until = now + 240f };
                            _mine.Add(t);
                            Tell(n, t.Key, "lit and thrown");
                        }
                }
                for (int i = _mine.Count - 1; i >= 0; i--)
                {
                    var t = _mine[i];
                    bool gone = t.Item == null || now > t.Until;
                    byte st = gone ? HasDetonated : StateOf(t.Item);
                    if (!gone) { try { t.Pos = t.Item.transform.position; } catch { gone = true; } }
                    if (!gone && st != HasDetonated && st != Wet && st != Fresh) { t.State = st; continue; }
                    _mine.RemoveAt(i);
                    // put out again (unlit): it is an ordinary item again, the item sync's copy stays what it is
                    if (!gone && st == Fresh) continue;
                    // fell into water: ruined here, so ruined in the friends' games too
                    if (!gone && st == Wet) { Tell(t.Item, t.Key, "went out in water"); continue; }
                    // went off (or vanished while burning): the friends' unlit copies go, the bang is heard there
                    S.SendState(this, WGone, t.Key, t.Pos, w => w.Put(true), "went off");
                }
            }

            /// <summary>(integration) A friend's noise maker lit here, about to go off or just gone off, within r m of pos? Then the
            /// game's own bang is heard here and wp2 does not play another one.</summary>
            internal bool BurnsNear(Vector3 pos, float r)
            {
                var all = _all;
                if (all == null || _theirs.Count == 0) return false;
                foreach (var n in all)
                {
                    try
                    {
                        if (n == null || !_theirs.Contains(n.Pointer)) continue;
                        byte st = StateOf(n);
                        if (st != WickLit && st != Detonate && st != HasDetonated) continue;
                        if ((n.transform.position - pos).sqrMagnitude <= r * r) return true;
                    }
                    catch { }
                }
                return false;
            }

            private void Tell(NoiseMakerItem n, string key, string why, byte to = Free)
            {
                byte st = StateOf(n);
                string text = ""; try { text = n.Serialize() ?? ""; } catch { }
                S.SendState(this, WState, key, n.transform.position, w => { w.Put(st); w.Put(text); }, why, to);
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                var n = Find(op.Key, op.Pos);
                if (op.What == WGone)
                {
                    // (a waited-for one went off long ago: its unlit copy still goes, without a bang now)
                    bool bang = r.AvailableBytes > 0 && r.GetBool() && !op.Queued;
                    bool litHere = n != null && _theirs.Contains(n.Pointer) && StateOf(n) != Fresh;
                    if (n != null && !litHere)
                    {
                        // the item sync's unlit copy: it went off on the thrower's game, so it is no free noise maker here
                        var gi = GearOf(n);
                        try { if (gi != null) GearManager.DestroyGearObject(gi); else UnityEngine.Object.Destroy(n.gameObject); }
                        catch (Exception e) { Once("noise remove", "Structures: removing a noise maker: " + e.Message); }
                    }
                    // (integration) the bang's sound and flash are wp2's (EffectSync plays it on every game in the scene, from the
                    // thrower's own detonation); a copy burning here goes off by itself with the game's own bang
                    CoopMod.Log($"Structures: a friend's noise maker {(bang ? "went off" : "went out")} at {P(op.Pos)}{(n != null && !litHere ? " (its unlit copy here taken away)" : "")}");
                    return Result.Done;
                }
                byte st = r.GetByte(); string text = r.AvailableBytes > 0 ? r.GetString() : "";
                if (op.Queued) return Result.Same; // burning was a moment's thing: over by the time this region was loaded
                // the thrown item itself may still be on its way (item sync)
                if (n == null) return op.Tries < 8 ? Result.Retry : Result.NotFound;
                _theirs.Add(n.Pointer);
                if (StateOf(n) == st) return Result.Same;
                if (!string.IsNullOrEmpty(text)) { try { n.Deserialize(text); } catch (Exception e) { Once("noise load", "Structures: noise maker state: " + e.Message); } }
                if (StateOf(n) == Fresh && st == WickLit) { try { n.Ignite(); } catch (Exception e) { Once("noise ignite", "Structures: NoiseMakerItem.Ignite: " + e.Message); } }
                CoopMod.Log($"Structures: a friend's thrown noise maker is {(StateOf(n) == Fresh ? "shown unlit (its bang is played when it goes off)" : "burning here too")}");
                return Result.Done;
            }

            private NoiseMakerItem Find(string key, Vector3 pos)
            {
                var byKey = ByKey<NoiseMakerItem>(key);
                if (byKey != null && InWorld(byKey)) return byKey;
                NoiseMakerItem best = null; float bd = 3f;
                try
                {
                    foreach (var n in UnityEngine.Object.FindObjectsOfType<NoiseMakerItem>())
                    {
                        if (n == null || !InWorld(n)) continue;
                        float d = Vector3.Distance(n.transform.position, pos);
                        if (d < bd) { bd = d; best = n; }
                    }
                }
                catch { }
                return best;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                foreach (var t in _mine) sb.Append($"noise (mine) {Short(t.Key)} {F(Vector3.Distance(t.Pos, me), "0.0")} m state {t.State} | ");
            }

            // struct do noise nearest light   (lights the nearest noise maker lying in the world, as if thrown lit)
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                if (state != "light") return TestHarness.Fail("states: light");
                var n = Find("", me);
                if (n == null) return TestHarness.Fail("no noise maker lying within 3 m");
                try { n.Ignite(); } catch (Exception e) { return TestHarness.Fail("Ignite: " + e.Message); }
                _nextList = 0f;
                return TestHarness.Ok($"lit: state {StateOf(n)} (it is followed and sent within a second)");
            }
        }
    }
}
