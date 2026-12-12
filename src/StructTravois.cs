using System;
using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using Il2CppTLD.BigCarry;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    internal sealed partial class StructureSync
    {
        internal const byte KTravois = 8;
        internal TravoisKind Travois => _travois;
        private TravoisKind _travois;

        // =========================================================================================================
        // travois (2.x big carry)
        // The game: a TravoisBigCarryItem lies in the world (static list s_ActiveBigCarryItems; region save
        // m_BigCarrySystemSceneSerialized) with a Container; BigCarrySystem.Instance.CarriedItem is the one this game's
        // player pulls (it travels with them between regions: global save m_BigCarrySystemSerialized). Its full state
        // is BigCarryItem.Serialize(): name, place, and m_ItemDataSerialized (condition, hours, the serialized container).
        // Shared here: carrying one takes it out of the friends' worlds (else a friend could pick up the copy left behind
        // and the travois and everything in it would be doubled); dropping it puts it into the friends' worlds with its
        // state and contents (BigCarrySystem.FindOrCreateBigCarryItem(guid, asset) + Deserialize, the game's load path);
        // packing it into the bag takes it away. Carrying and packing are claimed: one player at a time.
        // A friend's figure shows the Carry pose (wp1); the travois itself is not drawn behind them while it is pulled.
        // =========================================================================================================
        internal sealed class TravoisKind : Kind
        {
            private sealed class Seen { public string Key; public Vector3 Pos; public float FirstSeen; public bool Told; }
            private readonly Dictionary<IntPtr, Seen> _seen = new();
            private string _carrying = "";                                   // guid of the travois this game's player pulls now
            private readonly List<(string Key, float At)> _dropped = new();   // dropped here: sent once it has come to rest
            private readonly HashSet<string> _making = new();
            private readonly List<(Vector3 Pos, float Until)> _strayCheck = new();
            private float _nextStray;

            public TravoisKind(StructureSync s) : base(s, KTravois, "travois") { }

            private static BigCarrySystem Sys() { try { return BigCarrySystem.Instance; } catch { return null; } }
            internal static Il2CppSystem.Collections.Generic.List<TravoisBigCarryItem> All() { try { return TravoisBigCarryItem.s_ActiveBigCarryItems; } catch { return null; } }
            private static string KeyOfItem(BigCarryItem b) { try { return b.GUID ?? ""; } catch { return ""; } }

            private static BigCarryItem Carried() { try { return Sys()?.CarriedItem; } catch { return null; } }
            private static bool CarriedHere(BigCarryItem b) { var c = Carried(); return c != null && b != null && c.Pointer == b.Pointer; }

            public override int CountHere() { var l = All(); return l == null ? 0 : l.Count; }
            // the travois pulled into the next region stays "carried" (not news); what was seen of this region is forgotten
            public override void Clear() { _seen.Clear(); _dropped.Clear(); _making.Clear(); _strayCheck.Clear(); }

            public override void Snapshot(float now)
            {
                _seen.Clear();
                var c = Carried();
                _carrying = c != null ? KeyOfItem(c) : "";
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var t = list[i]; if (t == null) continue;
                    _seen[t.Pointer] = new Seen { Key = KeyOfItem(t), Pos = t.transform.position, FirstSeen = now, Told = true };
                }
            }

            private TravoisBigCarryItem Find(string key)
            {
                if (string.IsNullOrEmpty(key)) return null;
                var list = All(); if (list == null) return null;
                for (int i = 0; i < list.Count; i++) { var t = list[i]; if (t != null && KeyOfItem(t) == key) return t; }
                return null;
            }

            public override void Watch(float now, Vector3 me)
            {
                // ---- what this game's player pulls ----
                var c = Carried();
                string g = c != null ? KeyOfItem(c) : "";
                if (g != _carrying)
                {
                    if (!string.IsNullOrEmpty(g) && c.TryCast<TravoisBigCarryItem>() != null)
                    {
                        // picked up to pull: gone from the friends' worlds while it is pulled
                        S.SendState(this, WGone, g, c.transform.position, w => w.Put((byte)1), "carried");
                        foreach (var kv in _seen) if (kv.Value.Key == g) kv.Value.Told = true;
                    }
                    if (!string.IsNullOrEmpty(_carrying)) _dropped.Add((_carrying, now + 1.5f));
                    _carrying = g;
                }
                // ---- dropped: once it rests, the friends get it here with what it holds ----
                for (int i = _dropped.Count - 1; i >= 0; i--)
                {
                    if (now < _dropped[i].At) continue;
                    var key = _dropped[i].Key; _dropped.RemoveAt(i);
                    var t = Find(key);
                    if (t == null || CarriedHere(t)) continue; // packed into the bag (told below) or picked up again
                    Tell(t, Remember(t), "dropped");
                }
                // ---- travois on the ground here ----
                var list = All(); if (list == null) return;
                var alive = S._alive; alive.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var t = list[i]; if (t == null) continue;
                    var ptr = t.Pointer; alive.Add(ptr);
                    if (!_seen.TryGetValue(ptr, out var s)) { _seen[ptr] = new Seen { Key = KeyOfItem(t), Pos = t.transform.position, FirstSeen = now }; continue; }
                    if (CarriedHere(t)) { s.Told = true; continue; }
                    s.Pos = t.transform.position;
                    if (s.Told) continue;
                    // one set down here from the bag (or dropped): told once it rests, by the player who stands at it
                    if (now - s.FirstSeen < 1.5f) continue;
                    if ((s.Pos - me).sqrMagnitude > 8f * 8f) { s.Told = true; continue; }
                    Tell(t, s, "set down");
                }
                foreach (var ptr in new List<IntPtr>(_seen.Keys))
                {
                    if (alive.Contains(ptr)) continue;
                    var s = _seen[ptr]; _seen.Remove(ptr);
                    // packed into this game's player's bag (pulled ones are told when picked up)
                    if (s.Told && !string.IsNullOrEmpty(s.Key) && s.Key != _carrying && (s.Pos - me).sqrMagnitude < 5f * 5f && !S.RecentlyGone(Id, s.Key))
                    {
                        S.NoteGone(Id, s.Key);
                        S.SendState(this, WGone, s.Key, s.Pos, w => w.Put((byte)2), "packed into the bag");
                    }
                }
                CleanStrays(now);
            }

            private Seen Remember(TravoisBigCarryItem t)
            {
                if (!_seen.TryGetValue(t.Pointer, out var s)) _seen[t.Pointer] = s = new Seen { FirstSeen = Time.realtimeSinceStartup };
                s.Key = KeyOfItem(t); s.Pos = t.transform.position; s.Told = true;
                return s;
            }

            private void Tell(TravoisBigCarryItem t, Seen s, string why, byte to = Free)
            {
                string key = KeyOfItem(t);
                if (string.IsNullOrEmpty(key)) { Once("travois no guid", "Structures: a travois without a guid cannot be shared"); return; }
                BigCarryItemSaveData d = null;
                try { d = t.Serialize(); } catch (Exception e) { Once("travois save", "Structures: Travois Serialize: " + e.Message); return; }
                if (d == null) return;
                string name = "", data = ""; bool active = true; Vector3 pos = t.transform.position; Quaternion rot = t.transform.rotation;
                try { name = d.m_Name ?? ""; data = d.m_ItemDataSerialized ?? ""; active = d.m_ActiveSelf; } catch { }
                string asset = ""; try { asset = t.m_AssetReference?.AssetGUID ?? ""; } catch { }
                if (s != null) { s.Key = key; s.Pos = pos; s.Told = true; }
                S.SendState(this, WState, key, pos, w => { w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w); w.Put(asset); w.Put(name); w.Put(active); w.Put(data); }, why, to);
            }

            /// <summary>Before this game's player pulls or packs a travois: one player at a time.</summary>
            internal bool MayTake(TravoisBigCarryItem t)
            {
                if (t == null || !S.SharedNow() || !S.Ready) return true;
                string key = KeyOfItem(t);
                if (string.IsNullOrEmpty(key)) return true;
                if (S.ClaimedByOther(KTravois, key, out var who)) { Blocked++; CoopMod.Hud(L.T($"{who} bu kızağı alıyor", $"{who} is already taking this travois")); return false; }
                var item = t;
                S.Claim(KTravois, key, () => CarriedHere(item), null);
                return true;
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                var sys = Sys();
                if (sys == null) return op.Tries < 2 ? Result.Retry : Result.Failed;
                if (op.What == WGone)
                {
                    var t = Find(op.Key);
                    if (t == null) return Result.Same;
                    if (CarriedHere(t)) { CoopMod.Log($"Structures: a friend took the travois {Short(op.Key)} this game's player is pulling: kept here"); return Result.Same; }
                    _seen.Remove(t.Pointer);
                    try { sys.RemoveItem(t); } catch { }
                    try { UnityEngine.Object.Destroy(t.gameObject); } catch (Exception e) { Once("travois remove", "Structures: removing a travois: " + e.Message); }
                    CoopMod.Log($"Structures: travois {Short(op.Key)} taken away here (a friend {(r.AvailableBytes > 0 && r.GetByte() == 2 ? "packed it" : "is pulling it")})");
                    return Result.Done;
                }
                var rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                string asset = r.GetString(); string name = r.GetString(); bool active = r.GetBool(); string data = r.GetString();
                var here = Find(op.Key);
                if (here != null && CarriedHere(here)) return Result.Same;
                BigCarryItem item = here;
                bool made = false;
                if (item == null)
                {
                    if (string.IsNullOrEmpty(asset)) return Result.Failed;
                    if (!_making.Add(op.Key)) return op.Tries < 4 ? Result.Retry : Result.Failed; // asked once; the game may make it a moment later
                    try { item = sys.FindOrCreateBigCarryItem(op.Key, asset, out made); }
                    catch (Exception e) { Once("travois make", "Structures: FindOrCreateBigCarryItem: " + e.Message); return Result.Failed; }
                    if (item == null) return op.Tries < 4 ? Result.Retry : Result.Failed;
                    // the system's own list is what this game saves with the region: it must hold the friend's travois
                    try
                    {
                        var known = sys.m_BigCarryItems;
                        if (known != null && !known.ContainsKey(op.Key)) { sys.AddItem(item, false); CoopMod.Log($"Structures: travois {Short(op.Key)} added to the game's list (so it is saved)"); }
                    }
                    catch (Exception e) { Once("travois list", "Structures: big carry list: " + e.Message); }
                }
                // a new one gets its state as the friend's game saves it (with its load), the way the game loads a region's
                // travois; one already here keeps its load (the container sync keeps that the same) and is only moved
                if (here == null)
                {
                    try
                    {
                        var d = new BigCarryItemSaveData();
                        d.m_Name = name; d.m_Position = op.Pos; d.m_Rotation = rot; d.m_ActiveSelf = active; d.m_ItemDataSerialized = data;
                        item.Deserialize(d, false);
                    }
                    catch (Exception e) { Once("travois load", "Structures: travois state: " + e.Message); }
                }
                else if (Vector3.Distance(here.transform.position, op.Pos) < 1f) { Remember(here); return Result.Same; }
                try { item.SetPositionAndRotation(op.Pos, rot); } catch { try { item.transform.position = op.Pos; item.transform.rotation = rot; } catch { } }
                try { if (!item.gameObject.activeSelf && active) item.gameObject.SetActive(true); } catch { }
                var tt = item.TryCast<TravoisBigCarryItem>();
                if (tt != null) Remember(tt);
                // the item sync may lay the friend's travois down as a loose travois item too: that copy is taken away
                _strayCheck.Add((op.Pos, Time.realtimeSinceStartup + 12f));
                CoopMod.Log($"Structures: travois {Short(op.Key)} {(here == null ? (made ? "made" : "found") : "moved")} at {P(op.Pos)} (a friend set it down)");
                return Result.Done;
            }

            private void CleanStrays(float now)
            {
                if (_strayCheck.Count == 0 || now < _nextStray) return;
                _nextStray = now + 2f;
                for (int i = _strayCheck.Count - 1; i >= 0; i--)
                {
                    var (pos, until) = _strayCheck[i];
                    if (now > until) { _strayCheck.RemoveAt(i); continue; }
                    try
                    {
                        foreach (var gi in UnityEngine.Object.FindObjectsOfType<GearItem>())
                        {
                            if (gi == null || gi.m_InPlayerInventory || !gi.gameObject.activeInHierarchy) continue;
                            if (!ItemSync.PrefabName(gi.gameObject).StartsWith("GEAR_Travois", StringComparison.OrdinalIgnoreCase)) continue;
                            if (Vector3.Distance(gi.transform.position, pos) > 2.5f) continue;
                            try { if (gi.IsInsideContainer()) continue; } catch { }
                            if (gi.GetComponentInParent<BigCarryItem>() != null) continue; // the travois's own item
                            Applying = true; ItemSync.Applying = true;
                            try { GearManager.DestroyGearObject(gi); } finally { Applying = false; ItemSync.Applying = false; }
                            CoopMod.Log("Structures: took away a loose travois item lying where a friend's travois was set down (the travois is here already)");
                            _strayCheck.RemoveAt(i);
                            break;
                        }
                    }
                    catch (Exception e) { Once("travois stray", "Structures: travois stray check: " + e.Message); _strayCheck.RemoveAt(i); }
                }
            }

            public override int Resend(byte to)
            {
                var list = All(); if (list == null) return 0;
                int n = 0;
                for (int i = 0; i < list.Count; i++) { var t = list[i]; if (t == null || CarriedHere(t)) continue; Tell(t, null, "catch-up", to); n++; }
                return n;
            }

            private List<(TravoisBigCarryItem Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(TravoisBigCarryItem, string, Vector3)>();
                var list = All(); if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    var t = list[i]; if (t == null) continue;
                    var p = t.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((t, KeyOfItem(t), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count; i++)
                {
                    int items = 0; try { var c = l[i].Obj.Container; if (c != null) { var li = new Il2CppSystem.Collections.Generic.List<GearItem>(); c.GetItems(li); items = li.Count; } } catch { }
                    sb.Append($"travois#{i} {Short(l[i].Key)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m items {items}{(CarriedHere(l[i].Obj) ? " pulled by me" : "")} | ");
                }
                if (!string.IsNullOrEmpty(_carrying)) sb.Append($"pulling travois {Short(_carrying)} | ");
            }

            // struct do travois <target> send   (tells the friends where it is and what it holds, as after a drop)
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var l = Near(me, 100f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no travois like " + target + " within 100 m");
                if (state != "send") return TestHarness.Fail("states: send");
                Tell(l[i].Obj, Remember(l[i].Obj), "dropped (test)");
                return TestHarness.Ok($"travois {Short(l[i].Key)} sent");
            }
        }
    }
}
