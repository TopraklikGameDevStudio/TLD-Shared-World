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
        internal SprayKind Spray => _spray;

        // =========================================================================================================
        // spray paint marks
        // The game: a painted mark is a DecalProjectorInstance (guid, decal name, position, normal, scale, yaw, colour,
        // shape) kept by the DynamicDecalsManager in m_PlacedSprayPaintDecals and saved per region
        // (m_DynamicDecalsManagerSerialized). A friend's mark is made with CreateCustomDecal(...) (the call the game
        // uses for named decals) and put down with PlaceDownSprayPaintDecal (so it is kept, saved and mapped); an erased
        // one is removed by its guid (RemoveDynamicDecal). The GLOBAL "spray paint panel" save holds only the panel's
        // last chosen shape and a flag of one event: each player's own menu, not world state (left as it is).
        // Event glyphs ("Nowhere to Hide": lure, ward, ...) work on each game's own creatures and are not shared.
        // =========================================================================================================
        internal sealed class SprayKind : Kind
        {
            private readonly Dictionary<string, Vector3> _seen = new();
            private readonly HashSet<string> _here = new();
            private readonly List<DecalProjectorInstance> _marks = new();
            private int _lastCount = -1; private float _nextFull;

            public SprayKind(StructureSync s) : base(s, KSpray, "spray") { }

            private static DynamicDecalsManager Dm() { try { return GameManager.GetDynamicDecalsManager(); } catch { return null; } }

            private static bool IsMark(DecalProjectorInstance d)
            {
                try { int p = (int)d.m_ProjectileType; return p >= (int)ProjectileType.SprayPaint_Direction && p <= (int)ProjectileType.SprayPaint_Tools; } catch { return false; }
            }

            /// <summary>The painted marks of this region as the decal manager keeps them (finished ones; one being painted is left out).</summary>
            private List<DecalProjectorInstance> Marks(DynamicDecalsManager dm)
            {
                _marks.Clear();
                if (dm == null) return _marks;
                Il2CppSystem.Collections.Generic.List<DynamicDecalsManager.PlacedSprayPaintDecalInfo> list = null;
                try { list = dm.m_PlacedSprayPaintDecals; } catch { }
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    try
                    {
                        var info = list[i]; if (info == null) continue;
                        var d = info.m_ProjectorInstance;
                        if (d == null || !IsMark(d) || d.m_IsPlacing) continue;
                        _marks.Add(d);
                    }
                    catch { }
                }
                return _marks;
            }

            private static string GuidOf(DecalProjectorInstance d)
            {
                string g = null;
                try { g = d.m_Guid; } catch { }
                if (string.IsNullOrEmpty(g))
                {
                    g = System.Guid.NewGuid().ToString();
                    try { d.m_Guid = g; } catch { return null; }
                }
                return g;
            }

            private DecalProjectorInstance FindMark(DynamicDecalsManager dm, string guid)
            {
                foreach (var d in Marks(dm)) { try { if (d.m_Guid == guid) return d; } catch { } }
                return null;
            }

            public override int CountHere() => Marks(Dm()).Count;
            public override void Clear() { _seen.Clear(); _marks.Clear(); _lastCount = -1; _nextFull = 0f; }

            public override void Snapshot(float now)
            {
                _seen.Clear();
                foreach (var d in Marks(Dm())) { var g = GuidOf(d); if (g != null) { try { _seen[g] = d.m_Pos; } catch { } } }
            }

            public override void Watch(float now, Vector3 me)
            {
                var dm = Dm(); if (dm == null) return;
                // reading the list makes a copy of each entry: read it all only when it grew or shrank (or every 3 s)
                int count = -1;
                try { count = dm.m_PlacedSprayPaintDecals?.Count ?? 0; } catch { }
                if (count == _lastCount && now < _nextFull) return;
                _lastCount = count; _nextFull = now + 3f;
                _here.Clear();
                foreach (var d in Marks(dm))
                {
                    var g = GuidOf(d); if (g == null) continue;
                    _here.Add(g);
                    if (_seen.ContainsKey(g)) continue;
                    Vector3 p; try { p = d.m_Pos; } catch { continue; }
                    _seen[g] = p;
                    // painted by this game's player: they stand in front of it
                    if ((p - me).sqrMagnitude < 12f * 12f) Tell(d, g, "painted");
                }
                if (_seen.Count == _here.Count) return;
                foreach (var g in new List<string>(_seen.Keys))
                {
                    if (_here.Contains(g)) continue;
                    var p = _seen[g]; _seen.Remove(g);
                    // erased here (a mark that faded with time fades in every game: telling it changes nothing there)
                    if ((p - me).sqrMagnitude < 12f * 12f) S.SendState(this, WGone, g, p, null, "erased");
                }
            }

            private void Tell(DecalProjectorInstance d, string g, string why, byte to = Free)
            {
                string name = ""; int ptype = 0, proj = 0; Vector3 n = Vector3.up, sc = Vector3.one, pos = Vector3.zero; float yaw = 0f, born = 0f, life = 0f; Color c = Color.white; bool indoors = false;
                try
                {
                    name = d.m_DecalName ?? ""; ptype = (int)d.m_DecalProjectorType; proj = (int)d.m_ProjectileType;
                    pos = d.m_Pos; n = d.m_Normal; sc = d.m_Scale; yaw = d.m_Yaw; c = d.m_ColorTint; indoors = d.m_Indoors;
                    born = d.m_HoursAtCreateTime; life = d.m_LifeTimeHours;
                }
                catch (Exception e) { Once("spray read", "Structures: reading a spray paint mark: " + e.Message); return; }
                S.SendState(this, WState, g, pos, w =>
                {
                    w.Put(name); w.Put(ptype); w.Put(proj);
                    w.Put(n.x); w.Put(n.y); w.Put(n.z); w.Put(sc.x); w.Put(sc.y); w.Put(sc.z); w.Put(yaw);
                    w.Put(c.r); w.Put(c.g); w.Put(c.b); w.Put(c.a); w.Put(indoors); w.Put(born); w.Put(life);
                }, why, to);
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                var dm = Dm();
                if (dm == null) return op.Tries < 2 ? Result.Retry : Result.Failed;
                if (op.What == WGone)
                {
                    _seen.Remove(op.Key);
                    var old = FindMark(dm, op.Key);
                    if (old == null) return Result.Same;
                    try { dm.RemoveDecalFromMap(old); } catch { }
                    try { dm.RemoveDynamicDecal(op.Key); } catch (Exception e) { Once("spray erase", "Structures: RemoveDynamicDecal: " + e.Message); return Result.Failed; }
                    CoopMod.Log("Structures: a friend erased a spray paint mark: gone here too");
                    return Result.Done;
                }
                string name = r.GetString(); int ptype = r.GetInt(); int proj = r.GetInt();
                var n = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                var sc = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                float yaw = r.GetFloat();
                var c = new Color(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                bool indoors = r.GetBool(); float born = r.GetFloat(); float life = r.GetFloat();
                if (FindMark(dm, op.Key) != null) { _seen[op.Key] = op.Pos; return Result.Same; }
                DecalProjectorInstance d = null;
                try { d = dm.CreateCustomDecal(name, op.Pos, yaw, n, sc, (DecalProjectorType)ptype, indoors, (ProjectileType)proj); }
                catch (Exception e) { Once("spray make", "Structures: CreateCustomDecal: " + e.Message); return Result.Failed; }
                if (d == null) { Once("spray none", "Structures: the game made no decal for a friend's spray paint mark (" + name + ")"); return Result.Failed; }
                try { d.m_Guid = op.Key; } catch { }
                try { d.m_ColorTint = c; } catch { }
                try { d.m_HoursAtCreateTime = born; if (life > 0f) d.m_LifeTimeHours = life; } catch { }
                try { d.m_IsPlacing = false; d.m_RevealAmount = 1f; } catch { }
                // put down as a finished mark: kept, saved with the region, shown on the map like the friend's
                try { dm.PlaceDownSprayPaintDecal(d); } catch (Exception e) { Once("spray place", "Structures: PlaceDownSprayPaintDecal: " + e.Message); }
                _seen[op.Key] = op.Pos;
                CoopMod.Log($"Structures: a friend's spray paint mark ({(ProjectileType)proj}) is now here too at {P(op.Pos)}");
                return Result.Done;
            }

            public override int Resend(byte to)
            {
                int n = 0;
                foreach (var d in new List<DecalProjectorInstance>(Marks(Dm()))) { var g = GuidOf(d); if (g == null) continue; Tell(d, g, "catch-up", to); n++; }
                return n;
            }

            private List<(DecalProjectorInstance Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(DecalProjectorInstance, string, Vector3)>();
                foreach (var d in Marks(Dm()))
                {
                    Vector3 p; try { p = d.m_Pos; } catch { continue; }
                    if (Vector3.Distance(p, me) <= dist) res.Add((d, GuidOf(d), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count && i < 12; i++)
                {
                    string shape = "?"; try { shape = l[i].Obj.m_ProjectileType.ToString(); } catch { }
                    sb.Append($"spray#{i} {Short(l[i].Key)} {shape} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m | ");
                }
            }

            // struct do spray <target> paint|erase   (paint: a direction arrow on what the player looks at, within 4 m)
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var dm = Dm();
                if (dm == null) return TestHarness.Fail("no decal manager");
                if (state == "paint")
                {
                    var cam = GameManager.GetVpFPSCamera();
                    if (cam == null) return TestHarness.Fail("no camera");
                    var ct = cam.transform;
                    if (!Physics.Raycast(ct.position, ct.forward, out var hit, 4f)) return TestHarness.Fail("look at a wall, a rock or the ground within 4 m");
                    DecalProjectorInstance d;
                    try { d = dm.AddSprayPaintDecal(ProjectileType.SprayPaint_Direction, MaterialEffectType.MaterialEffect_Wood, hit.point, ct.forward); }
                    catch (Exception e) { return TestHarness.Fail("AddSprayPaintDecal: " + e.Message); }
                    if (d == null) return TestHarness.Fail("the game made no decal");
                    try { d.m_IsPlacing = false; d.m_RevealAmount = 1f; dm.PlaceDownSprayPaintDecal(d); } catch (Exception e) { return TestHarness.Fail("PlaceDownSprayPaintDecal: " + e.Message); }
                    var g = GuidOf(d);
                    if (g == null) return TestHarness.Fail("the mark has no guid");
                    _seen[g] = d.m_Pos;
                    Tell(d, g, "painted (test)");
                    return TestHarness.Ok($"mark {Short(g)} at {P(d.m_Pos)}");
                }
                if (state == "erase")
                {
                    var l = Near(me, 60f);
                    int i = Pick(l, target, me);
                    if (i < 0) return TestHarness.Fail("no spray paint mark like " + target + " within 60 m");
                    string g = l[i].Key;
                    try { dm.RemoveDecalFromMap(l[i].Obj); } catch { }
                    try { dm.RemoveDynamicDecal(g); } catch (Exception e) { return TestHarness.Fail(e.Message); }
                    _seen.Remove(g);
                    S.SendState(this, WGone, g, l[i].Pos, null, "erased (test)");
                    return TestHarness.Ok($"mark {Short(g)} erased");
                }
                return TestHarness.Fail("states: paint, erase");
            }
        }
    }
}
