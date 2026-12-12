using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Il2Cpp;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    internal sealed partial class StructureSync
    {
        internal ShelterKind Shelters => _shelters;
        internal CacheKind Caches => _caches;

        // =========================================================================================================
        // snow shelters
        // The game: SnowShelter objects, listed in the static SnowShelterManager.m_SnowShelters and saved per region
        // (m_SnowShelterManagerSerialized: position, rotation, guid and SnowShelter.Serialize() = condition + hours).
        // Built: SnowShelter.BuildFinished(); dismantled: SnowShelter.DismantleFinished(); repaired: RepairFinished().
        // A friend's shelter is made the way the game loads one: SnowShelterManager.InstantiateSnowShelter(), placed,
        // given its guid, Deserialize(state); its own Start puts it in the manager's list (checked after 2 s).
        // =========================================================================================================
        internal sealed class ShelterKind : Kind
        {
            private sealed class Seen { public string Key; public Vector3 Pos; public float Cond; public float FirstSeen; public bool Told; }
            private readonly Dictionary<IntPtr, Seen> _seen = new();
            private readonly List<(SnowShelter Ss, float At)> _check = new();
            private Panel_SnowShelterBuild _build; private Panel_SnowShelterInteract _interact;

            public ShelterKind(StructureSync s) : base(s, KShelter, "shelter") { }

            internal static Il2CppSystem.Collections.Generic.List<SnowShelter> All() { try { return SnowShelterManager.m_SnowShelters; } catch { return null; } }
            private static float Cond(SnowShelter ss) { try { return ss.GetNormalizedCondition(); } catch { return 0f; } }

            public override int CountHere() { var l = All(); return l == null ? 0 : l.Count; }
            public override void Clear() { _seen.Clear(); _check.Clear(); }

            public override void Snapshot(float now)
            {
                _seen.Clear();
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var ss = list[i]; if (ss == null) continue;
                    _seen[ss.Pointer] = new Seen { Key = KeyOf(ss.gameObject, false), Pos = ss.transform.position, Cond = Cond(ss), FirstSeen = now, Told = true };
                }
            }

            private Panel_SnowShelterBuild BuildPanel() { if (_build == null) { try { _build = InterfaceManager.GetPanel<Panel_SnowShelterBuild>(); } catch { } } return _build; }
            private Panel_SnowShelterInteract InteractPanel() { if (_interact == null) { try { _interact = InterfaceManager.GetPanel<Panel_SnowShelterInteract>(); } catch { } } return _interact; }

            /// <summary>Is this game's player placing or building a shelter (alsoRepair: or repairing / dismantling one)?</summary>
            internal bool BuildingNow(bool alsoRepair)
            {
                try { var p = BuildPanel(); if (p != null && (p.IsEnabled() || p.IsBuilding())) return true; } catch { _build = null; }
                if (alsoRepair)
                {
                    try { var q = InteractPanel(); if (q != null && q.IsEnabled() && (q.IsRepairing() || q.IsDismantling())) return true; } catch { _interact = null; }
                    return false;
                }
                var m = ControlMode();
                return m == PlayerControlMode.PlaceMesh || m == PlayerControlMode.PlaceMeshPending;
            }

            private Seen Remember(SnowShelter ss, bool told)
            {
                if (!_seen.TryGetValue(ss.Pointer, out var s)) _seen[ss.Pointer] = s = new Seen { FirstSeen = Time.realtimeSinceStartup };
                s.Key = KeyOf(ss.gameObject, false); s.Pos = ss.transform.position; s.Cond = Cond(ss);
                if (told) s.Told = true;
                return s;
            }

            public override void Watch(float now, Vector3 me)
            {
                var list = All(); if (list == null) return;
                bool building = BuildingNow(false);
                var alive = S._alive; alive.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var ss = list[i]; if (ss == null) continue;
                    var ptr = ss.Pointer; alive.Add(ptr);
                    if (!_seen.TryGetValue(ptr, out var s)) { _seen[ptr] = new Seen { Pos = ss.transform.position, Cond = Cond(ss), FirstSeen = now }; continue; }
                    var pos = ss.transform.position;
                    if (!s.Told)
                    {
                        // a shelter this game's player built (the BuildFinished hook normally tells first); not while one is placed or built
                        if (building || now - s.FirstSeen < 2f) continue;
                        if ((pos - me).sqrMagnitude > 25f * 25f) { s.Told = true; continue; } // not this player's doing
                        Tell(ss, s, "built (seen)");
                        continue;
                    }
                    float c = Cond(ss);
                    // decay is the same in every game (shared clock and weather): only a repair is news
                    if (c > s.Cond + 0.03f && (pos - me).sqrMagnitude < 15f * 15f) Tell(ss, s, "repaired (seen)");
                    else s.Cond = c;
                }
                foreach (var ptr in new List<IntPtr>(_seen.Keys))
                {
                    if (alive.Contains(ptr)) continue;
                    var s = _seen[ptr]; _seen.Remove(ptr);
                    // dismantled here (the DismantleFinished hook normally tells first)
                    string key = KeyOrPlace(s.Key, s.Pos);
                    if (s.Told && (s.Pos - me).sqrMagnitude < 15f * 15f && !S.RecentlyGone(Id, key))
                        SendGone(key, s.Pos, "dismantled (seen)");
                }
                // a shelter made from a friend's message must be in the manager's list, or this game would not save it
                for (int i = _check.Count - 1; i >= 0; i--)
                {
                    if (now < _check[i].At) continue;
                    var ss = _check[i].Ss; _check.RemoveAt(i);
                    try
                    {
                        if (ss == null) continue;
                        bool listed = false;
                        for (int j = 0; j < list.Count && !listed; j++) listed = list[j] != null && list[j].Pointer == ss.Pointer;
                        if (!listed) { SnowShelterManager.Add(ss); CoopMod.Log("Structures: a friend's snow shelter was not in the game's list yet: added (so it is saved)"); }
                    }
                    catch (Exception e) { Once("shelter list", "Structures: snow shelter list: " + e.Message); }
                }
            }

            private void Tell(SnowShelter ss, Seen s, string why, byte to = Free)
            {
                string key = KeyOf(ss.gameObject, true);
                var t = ss.transform; var pos = t.position; var rot = t.rotation;
                string text = ""; try { text = ss.Serialize() ?? ""; } catch { }
                if (s != null) { s.Key = key; s.Pos = pos; s.Cond = Cond(ss); s.Told = true; }
                S.SendState(this, WState, key, pos, w => { w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w); w.Put(text); }, why, to);
            }

            private void SendGone(string key, Vector3 pos, string why)
            {
                if (string.IsNullOrEmpty(key)) return;
                S.NoteGone(Id, key);
                S.SendState(this, WGone, key, pos, null, why);
            }

            // ---- from the hooks (the game's own moments) ----
            internal void OnBuilt(SnowShelter ss) { if (ss != null && S.Ready && S.SharedNow()) Tell(ss, Remember(ss, true), "built"); }
            internal void OnRepaired(SnowShelter ss) { if (ss != null && S.Ready && S.SharedNow()) Tell(ss, Remember(ss, true), "repaired"); }
            private string _goingKey; private Vector3 _goingPos; private IntPtr _goingPtr;
            internal void BeforeDismantle(SnowShelter ss) { _goingPtr = ss.Pointer; _goingKey = KeyOrPlace(KeyOf(ss.gameObject, false), ss.transform.position); _goingPos = ss.transform.position; }
            internal void AfterDismantle(SnowShelter ss)
            {
                // (no Unity null test: the game may already have destroyed it; its pointer still tells which one it was)
                if (ReferenceEquals(ss, null) || _goingPtr == IntPtr.Zero || ss.Pointer != _goingPtr) return;
                _seen.Remove(_goingPtr);
                if (S.Ready && S.SharedNow()) SendGone(_goingKey, _goingPos, "dismantled");
                _goingPtr = IntPtr.Zero;
            }

            /// <summary>Taking a shelter down while a friend sits in it would pull it away over their head: refused, and only one dismantles.</summary>
            internal bool MayDismantle(Panel_SnowShelterInteract panel)
            {
                if (!S.SharedNow() || !S.Ready) return true;
                var ss = panel.m_SnowShelter;
                if (ss == null) return true;
                var who = S.FriendNear(ss.transform.position, 2.0f);
                if (who != null) { Blocked++; CoopMod.Hud(L.T($"{who} sığınağın içinde: şimdi sökemezsin", $"{who} is inside this shelter: you cannot take it down now")); return false; }
                string key = KeyOf(ss.gameObject, true);
                if (S.ClaimedByOther(KShelter, key, out var owner)) { Blocked++; CoopMod.Hud(L.T($"{owner} bu sığınağı söküyor", $"{owner} is already taking this shelter down")); return false; }
                var p = panel;
                S.Claim(KShelter, key, () => { try { return p != null && p.IsEnabled(); } catch { return false; } }, () => { try { p.OnCancel(); } catch { } });
                return true;
            }

            // ---- a friend's change ----
            public override Result Apply(Op op, NetDataReader r)
            {
                if (op.What == WGone)
                {
                    var g = Find(op.Key, op.Pos, 1.5f);
                    if (g == null) return Result.Same; // already gone
                    if (Occupied(g))
                    {
                        if (op.Tries == 0) CoopMod.Hud(L.T("Arkadaşın içinde olduğun sığınağı söktü: çıkınca kaybolacak", "A friend took down the shelter you are in: it goes when you come out"));
                        return Result.Busy;
                    }
                    Remove(g);
                    return Result.Done;
                }
                var rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                string text = r.AvailableBytes > 0 ? r.GetString() : "";
                var ss = Find(op.Key, op.Pos, 1.0f);
                if (ss == null)
                {
                    ss = Make(op.Key, op.Pos, rot, text);
                    if (ss == null) return op.Tries < 3 ? Result.Retry : Result.Failed;
                    Remember(ss, true);
                    CoopMod.Log($"Structures: made the snow shelter a friend built at {P(op.Pos)}");
                    return Result.Done;
                }
                if (string.IsNullOrEmpty(KeyOf(ss.gameObject, false))) SetKey(ss.gameObject, op.Key);
                float before = Cond(ss);
                if (!string.IsNullOrEmpty(text)) { try { ss.Deserialize(text); } catch (Exception e) { Once("shelter state", "Structures: snow shelter state: " + e.Message); } }
                Remember(ss, true);
                return Mathf.Abs(Cond(ss) - before) > 0.004f ? Result.Done : Result.Same;
            }

            private SnowShelter Find(string key, Vector3 pos, float r)
            {
                var byKey = ByKey<SnowShelter>(key);
                if (byKey != null) return byKey;
                var list = All(); if (list == null) return null;
                SnowShelter best = null; float bd = r;
                for (int i = 0; i < list.Count; i++)
                {
                    var ss = list[i]; if (ss == null) continue;
                    float d = Vector3.Distance(ss.transform.position, pos);
                    if (d < bd) { bd = d; best = ss; }
                }
                return best;
            }

            private SnowShelter Make(string key, Vector3 pos, Quaternion rot, string text)
            {
                var mgr = GameManager.GetSnowShelterManager();
                if (mgr == null) return null;
                SnowShelter ss = null;
                try { ss = mgr.InstantiateSnowShelter(); } catch (Exception e) { Once("shelter make", "Structures: InstantiateSnowShelter: " + e.Message); }
                if (ss == null)
                {
                    try
                    {
                        var prefab = mgr.GetOrLoadSnowShelterPrefab();
                        if (prefab != null) { var made = UnityEngine.Object.Instantiate(prefab.gameObject); made.name = prefab.gameObject.name; ss = made.GetComponent<SnowShelter>(); }
                    }
                    catch (Exception e) { Once("shelter prefab", "Structures: snow shelter prefab: " + e.Message); }
                }
                if (ss == null) { Once("shelter none", "Structures: the game gave no snow shelter to place (prefab not loaded?)"); return null; }
                var go = ss.gameObject;
                go.transform.position = pos; go.transform.rotation = rot;
                if (!go.activeSelf) go.SetActive(true);
                SetKey(go, key);
                // its state as the friend's game saves it, loaded the way the game loads a saved shelter (made, then loaded)
                if (!string.IsNullOrEmpty(text)) { try { ss.Deserialize(text); } catch (Exception e) { Once("shelter load", "Structures: snow shelter state: " + e.Message); } }
                _check.Add((ss, Time.realtimeSinceStartup + 2f));
                return ss;
            }

            private static bool Occupied(SnowShelter ss)
            {
                try
                {
                    var mgr = GameManager.GetSnowShelterManager();
                    if (mgr != null)
                    {
                        var occ = mgr.GetPlayerOccupiedSnowShelter();
                        if (occ != null && occ.Pointer == ss.Pointer) return true;
                        var pend = mgr.m_PendingPlayerOccupiedSnowShelter;
                        if (pend != null && pend.Pointer == ss.Pointer) return true;
                    }
                }
                catch { }
                if (ControlMode() != PlayerControlMode.InSnowShelter) return false;
                try { return Vector3.Distance(GameManager.GetPlayerTransform().position, ss.transform.position) < 2.5f; } catch { return true; }
            }

            private void Remove(SnowShelter ss)
            {
                _seen.Remove(ss.Pointer);
                try { SnowShelterManager.Remove(ss); } catch { }
                try { UnityEngine.Object.Destroy(ss.gameObject); } catch (Exception e) { Once("shelter remove", "Structures: removing a snow shelter: " + e.Message); }
                CoopMod.Log("Structures: took away the snow shelter a friend dismantled");
            }

            public override int Resend(byte to)
            {
                var list = All(); if (list == null) return 0;
                int n = 0;
                for (int i = 0; i < list.Count; i++) { var ss = list[i]; if (ss == null) continue; Tell(ss, null, "catch-up", to); n++; }
                return n;
            }

            private List<(SnowShelter Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(SnowShelter, string, Vector3)>();
                var list = All(); if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    var ss = list[i]; if (ss == null) continue;
                    var p = ss.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((ss, KeyOf(ss.gameObject, false), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count; i++)
                {
                    bool ruined = false; try { ruined = l[i].Obj.IsRuined(); } catch { }
                    sb.Append($"shelter#{i} {Short(l[i].Key)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m cond {F(Cond(l[i].Obj) * 100f, "0")}%{(ruined ? " ruined" : "")} | ");
                }
            }

            // struct do shelter <target> build|dismantle|cond<percent>
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                if (state == "build")
                {
                    var pt = GameManager.GetPlayerTransform();
                    var fwd = pt.forward; fwd.y = 0f; fwd = fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward;
                    var pos = me + fwd * 3.5f;
                    var ss = Make(System.Guid.NewGuid().ToString(), pos, Quaternion.LookRotation(-fwd), "");
                    if (ss == null) return TestHarness.Fail("the game made no shelter");
                    Tell(ss, Remember(ss, true), "built (test)");
                    return TestHarness.Ok($"shelter {Short(KeyOf(ss.gameObject, false))} at {P(pos)}");
                }
                var l = Near(me, 200f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no snow shelter like " + target + " within 200 m");
                var o = l[i];
                if (state == "dismantle" || state == "remove")
                {
                    if (S.FriendNear(o.Pos, 2.0f) is string who) return TestHarness.Fail(who + " is inside it");
                    string key = KeyOf(o.Obj.gameObject, true);
                    Remove(o.Obj);
                    SendGone(key, o.Pos, "dismantled (test)");
                    return TestHarness.Ok($"shelter {Short(key)} taken down");
                }
                if (state.StartsWith("cond") && float.TryParse(state.Substring(4), System.Globalization.NumberStyles.Float, Inv, out var pct))
                {
                    try { o.Obj.m_CurrentHP = o.Obj.m_MaxHP * Mathf.Clamp01(pct / 100f); } catch (Exception e) { return TestHarness.Fail(e.Message); }
                    Tell(o.Obj, Remember(o.Obj, true), "repaired (test)");
                    return TestHarness.Ok($"shelter {Short(o.Key)} condition {F(Cond(o.Obj) * 100f, "0")}%");
                }
                return TestHarness.Fail("states: build, dismantle, cond<percent>");
            }
        }

        // =========================================================================================================
        // rock caches
        // The game: RockCache objects (static RockCacheManager.s_RockCacheList), saved per region (m_RockCacheSerialized:
        // position, rotation, guid, RockCache.Serialize()); their contents are a Container (ItemSync's container sync).
        // GLOBAL save: RockCacheManager.SerializeGlobal() (m_RockCacheInfoSerialized) lists every cache of the world with
        // its name and note (the journal and the map), and caches destroyed per region.
        // Built: RockCache.BuildFinished(); dismantled: DismantleFinished(); list changes: Add/RemoveRockCacheInfo,
        // UpdateRockCacheName/UserText. A friend's cache is made from the manager's prefab, Activate(guid), Deserialize.
        // =========================================================================================================
        internal sealed class CacheKind : Kind
        {
            private sealed class Seen { public string Key; public Vector3 Pos; public float FirstSeen; public bool Told; }
            private readonly Dictionary<IntPtr, Seen> _seen = new();
            private readonly List<(RockCache Rc, float At)> _check = new();

            public CacheKind(StructureSync s) : base(s, KCache, "cache") { }

            internal static Il2CppSystem.Collections.Generic.List<RockCache> All() { try { return RockCacheManager.s_RockCacheList; } catch { return null; } }
            internal static string KeyOfCache(RockCache rc, bool attach)
            {
                string g = null;
                try { g = rc.GetGuid(); } catch { }
                if (string.IsNullOrEmpty(g)) g = KeyOf(rc.gameObject, attach);
                return g ?? "";
            }

            public override int CountHere() { var l = All(); return l == null ? 0 : l.Count; }
            public override void Clear() { _seen.Clear(); _check.Clear(); }

            public override void Snapshot(float now)
            {
                _seen.Clear();
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var rc = list[i]; if (rc == null) continue;
                    _seen[rc.Pointer] = new Seen { Key = KeyOfCache(rc, false), Pos = rc.transform.position, FirstSeen = now, Told = true };
                }
            }

            public override void Watch(float now, Vector3 me)
            {
                var list = All(); if (list == null) return;
                var m = ControlMode();
                bool placing = m == PlayerControlMode.PlaceMesh || m == PlayerControlMode.PlaceMeshPending;
                var alive = S._alive; alive.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var rc = list[i]; if (rc == null) continue;
                    var ptr = rc.Pointer; alive.Add(ptr);
                    if (!_seen.TryGetValue(ptr, out var s)) { _seen[ptr] = new Seen { Pos = rc.transform.position, FirstSeen = now }; continue; }
                    if (s.Told) continue;
                    // one this game's player built (the BuildFinished hook normally tells first)
                    if (placing || now - s.FirstSeen < 2f) continue;
                    bool user = false; try { user = rc.IsUserPlaced(); } catch { }
                    if (!user || (rc.transform.position - me).sqrMagnitude > 20f * 20f) { s.Told = true; continue; }
                    Tell(rc, s, "built (seen)");
                    S.SendGlobalSoon(GCacheInfo, s.Key);
                }
                foreach (var ptr in new List<IntPtr>(_seen.Keys))
                {
                    if (alive.Contains(ptr)) continue;
                    var s = _seen[ptr]; _seen.Remove(ptr);
                    string key = KeyOrPlace(s.Key, s.Pos);
                    if (s.Told && (s.Pos - me).sqrMagnitude < 15f * 15f && !S.RecentlyGone(Id, key))
                    {
                        SendGone(key, s.Pos, "dismantled (seen)");
                        if (!string.IsNullOrEmpty(s.Key)) S.SendGlobalSoon(GCacheInfo, s.Key);
                    }
                }
                for (int i = _check.Count - 1; i >= 0; i--)
                {
                    if (now < _check[i].At) continue;
                    var rc = _check[i].Rc; _check.RemoveAt(i);
                    try
                    {
                        if (rc == null) continue;
                        bool listed = false;
                        for (int j = 0; j < list.Count && !listed; j++) listed = list[j] != null && list[j].Pointer == rc.Pointer;
                        if (!listed) { RockCacheManager.Add(rc); CoopMod.Log("Structures: a friend's rock cache was not in the game's list yet: added (so it is saved)"); }
                    }
                    catch (Exception e) { Once("cache list", "Structures: rock cache list: " + e.Message); }
                }
            }

            private Seen Remember(RockCache rc, bool told)
            {
                if (!_seen.TryGetValue(rc.Pointer, out var s)) _seen[rc.Pointer] = s = new Seen { FirstSeen = Time.realtimeSinceStartup };
                s.Key = KeyOfCache(rc, false); s.Pos = rc.transform.position;
                if (told) s.Told = true;
                return s;
            }

            private void Tell(RockCache rc, Seen s, string why, byte to = Free)
            {
                string key = KeyOfCache(rc, true);
                var t = rc.transform; var pos = t.position; var rot = t.rotation;
                string text = ""; try { text = rc.Serialize() ?? ""; } catch { }
                if (s != null) { s.Key = key; s.Pos = pos; s.Told = true; }
                S.SendState(this, WState, key, pos, w => { w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w); w.Put(text); }, why, to);
            }

            private void SendGone(string key, Vector3 pos, string why)
            {
                if (string.IsNullOrEmpty(key)) return;
                S.NoteGone(Id, key);
                S.SendState(this, WGone, key, pos, null, why);
            }

            // ---- from the hooks ----
            internal void OnBuilt(RockCache rc)
            {
                if (rc == null || !S.Ready || !S.SharedNow()) return;
                var s = Remember(rc, true);
                Tell(rc, s, "built");
                S.SendGlobalSoon(GCacheInfo, s.Key);
            }
            private IntPtr _goingPtr; private string _goingKey; private Vector3 _goingPos;
            internal void BeforeDismantle(RockCache rc) { _goingPtr = rc.Pointer; _goingKey = KeyOrPlace(KeyOfCache(rc, false), rc.transform.position); _goingPos = rc.transform.position; }
            internal void AfterDismantle(RockCache rc)
            {
                if (ReferenceEquals(rc, null) || _goingPtr == IntPtr.Zero || rc.Pointer != _goingPtr) return;
                _seen.Remove(_goingPtr);
                if (S.Ready && S.SharedNow()) { SendGone(_goingKey, _goingPos, "dismantled"); if (!_goingKey.StartsWith("pos:")) S.SendGlobalSoon(GCacheInfo, _goingKey); }
                _goingPtr = IntPtr.Zero;
            }
            /// <summary>The game changed the world's rock cache list (name, note, added, removed): its entry goes to everybody.</summary>
            internal void OnListChanged(string guid) { if (!string.IsNullOrEmpty(guid) && S.Ready && S.SharedNow()) S.SendGlobalSoon(GCacheInfo, guid, 1.5f); }

            /// <summary>Two players dismantling one cache at once would both get its rocks and sticks back: one at a time.</summary>
            internal bool MayDismantle(RockCache rc)
            {
                if (rc == null || !S.SharedNow() || !S.Ready) return true;
                string key = KeyOfCache(rc, true);
                if (S.ClaimedByOther(KCache, key, out var owner)) { Blocked++; CoopMod.Hud(L.T($"{owner} bu taş zulasını söküyor", $"{owner} is already taking this rock cache down")); return false; }
                var cache = rc;
                S.Claim(KCache, key, () => BusyAt(cache), () => { try { InterfaceManager.GetPanel<Panel_GenericProgressBar>()?.Cancel(); } catch { } });
                return true;
            }

            private static bool BusyAt(RockCache rc)
            {
                try
                {
                    if (rc == null) return false;
                    var bar = InterfaceManager.GetPanel<Panel_GenericProgressBar>();
                    return bar != null && bar.IsEnabled() && Vector3.Distance(GameManager.GetPlayerTransform().position, rc.transform.position) < 6f;
                }
                catch { return false; }
            }

            // ---- a friend's change ----
            public override Result Apply(Op op, NetDataReader r)
            {
                if (op.What == WGone)
                {
                    var g = Find(op.Key, op.Pos, 1.0f);
                    if (g == null) return Result.Same;
                    int left = 0;
                    try { var c = g.m_Container; if (c != null) { var items = new Il2CppSystem.Collections.Generic.List<GearItem>(); c.GetItems(items); left = items.Count; } } catch { }
                    if (left > 0) CoopMod.Log($"Structures: a friend dismantled a rock cache that still holds {left} item(s) here (it was empty on their side): taken away with it");
                    _seen.Remove(g.Pointer);
                    try { RockCacheManager.Remove(g); } catch { }
                    try { UnityEngine.Object.Destroy(g.gameObject); } catch (Exception e) { Once("cache remove", "Structures: removing a rock cache: " + e.Message); }
                    CoopMod.Log("Structures: took away the rock cache a friend dismantled");
                    return Result.Done;
                }
                var rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                string text = r.AvailableBytes > 0 ? r.GetString() : "";
                var rc = Find(op.Key, op.Pos, 1.0f);
                if (rc != null) { Remember(rc, true); return Result.Same; }
                rc = Make(op.Key, op.Pos, rot, text);
                if (rc == null) return op.Tries < 2 ? Result.Retry : Result.Failed;
                Remember(rc, true);
                CoopMod.Log($"Structures: made the rock cache a friend built at {P(op.Pos)}");
                return Result.Done;
            }

            private RockCache Find(string key, Vector3 pos, float r)
            {
                var list = All();
                if (list != null && !string.IsNullOrEmpty(key))
                    for (int i = 0; i < list.Count; i++) { var rc = list[i]; if (rc != null && KeyOfCache(rc, false) == key) return rc; }
                var byKey = ByKey<RockCache>(key);
                if (byKey != null) return byKey;
                if (list == null) return null;
                RockCache best = null; float bd = r;
                for (int i = 0; i < list.Count; i++)
                {
                    var rc = list[i]; if (rc == null) continue;
                    float d = Vector3.Distance(rc.transform.position, pos);
                    if (d < bd) { bd = d; best = rc; }
                }
                return best;
            }

            private RockCache Make(string key, Vector3 pos, Quaternion rot, string text)
            {
                RockCache prefab = null;
                try { prefab = GameManager.GetRockCacheManager()?.m_RockCachePrefab; } catch { }
                if (prefab == null) { Once("cache prefab", "Structures: no rock cache prefab in this game"); return null; }
                GameObject go;
                try { go = UnityEngine.Object.Instantiate(prefab.gameObject, pos, rot); go.name = prefab.gameObject.name; }
                catch (Exception e) { Once("cache make", "Structures: making a rock cache: " + e.Message); return null; }
                var rc = go.GetComponent<RockCache>();
                if (rc == null) { UnityEngine.Object.Destroy(go); return null; }
                if (!go.activeSelf) go.SetActive(true);
                // set up as the game sets up a saved cache: its guid first, then its saved state. The rock cache manager files a
                // cache under its guid and scene (RockCacheManager.AddRockCacheInfo); a cache made here has neither until they are
                // set, and the game's own call then met a null key (0.15 two-game test)
                try { if (string.IsNullOrEmpty(rc.m_Guid)) rc.m_Guid = key; } catch { }
                try { if (string.IsNullOrEmpty(rc.m_SceneName)) rc.m_SceneName = CoopMod.CurrentScene(); } catch { }
                try { rc.Activate(key); } catch (Exception e) { Once("cache activate", "Structures: RockCache.Activate: " + e.Message); }
                if (!string.IsNullOrEmpty(text)) { try { rc.Deserialize(text); } catch (Exception e) { Once("cache load", "Structures: rock cache state: " + e.Message); } }
                if (KeyOfCache(rc, false) != key) SetKey(go, key);
                _check.Add((rc, Time.realtimeSinceStartup + 2f));
                return rc;
            }

            public override int Resend(byte to)
            {
                var list = All(); if (list == null) return 0;
                int n = 0;
                for (int i = 0; i < list.Count; i++) { var rc = list[i]; if (rc == null) continue; Tell(rc, null, "catch-up", to); n++; }
                return n;
            }

            private List<(RockCache Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(RockCache, string, Vector3)>();
                var list = All(); if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    var rc = list[i]; if (rc == null) continue;
                    var p = rc.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((rc, KeyOfCache(rc, false), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count; i++)
                {
                    string name = "?"; try { name = RockCacheManager.GetRockCacheName(l[i].Obj); } catch { }
                    int items = 0; try { var c = l[i].Obj.m_Container; if (c != null) { var li = new Il2CppSystem.Collections.Generic.List<GearItem>(); c.GetItems(li); items = li.Count; } } catch { }
                    sb.Append($"cache#{i} {Short(l[i].Key)} \"{name}\" {F(Vector3.Distance(l[i].Pos, me), "0.0")} m items {items} | ");
                }
            }

            // struct do cache <target> build|dismantle
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                if (state == "build")
                {
                    var pt = GameManager.GetPlayerTransform();
                    var fwd = pt.forward; fwd.y = 0f; fwd = fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward;
                    var pos = me + fwd * 2.5f;
                    string key = System.Guid.NewGuid().ToString();
                    var rc = Make(key, pos, Quaternion.LookRotation(-fwd), "");
                    if (rc == null) return TestHarness.Fail("the game made no rock cache");
                    try { RockCacheManager.AddRockCacheInfo(rc); } catch (Exception e) { CoopMod.Log("Structures: test cache list entry: " + e.Message); }
                    var s = Remember(rc, true);
                    Tell(rc, s, "built (test)");
                    S.SendGlobalSoon(GCacheInfo, s.Key);
                    return TestHarness.Ok($"rock cache {Short(s.Key)} at {P(pos)}");
                }
                var l = Near(me, 200f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no rock cache like " + target + " within 200 m");
                var o = l[i];
                if (state == "dismantle" || state == "remove")
                {
                    string key = KeyOfCache(o.Obj, true);
                    try { RockCacheManager.RemoveRockCacheInfo(o.Obj); } catch { }
                    _seen.Remove(o.Obj.Pointer);
                    try { RockCacheManager.Remove(o.Obj); } catch { }
                    UnityEngine.Object.Destroy(o.Obj.gameObject);
                    SendGone(key, o.Pos, "dismantled (test)");
                    S.SendGlobalSoon(GCacheInfo, key);
                    return TestHarness.Ok($"rock cache {Short(key)} taken down");
                }
                return TestHarness.Fail("states: build, dismantle");
            }

            // ---- the world's rock cache list (global save) ----
            private const string ListKey = "m_SerializedRockCacheInfoList", DestroyedKey = "m_SerializedDestroyedRockCacheInScene", IndexKey = "m_RockCacheIndex";
            private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

            /// <summary>Sender: the list entry of one cache as the game saves it ("" = not listed), and "destroyedScene|nameCounter".</summary>
            internal static bool GlobalEntry(string guid, out string entry, out string extra)
            {
                entry = ""; extra = "";
                string text = RockCacheManager.SerializeGlobal();
                if (string.IsNullOrEmpty(text)) return false;
                var o = JsonNode.Parse(text) as JsonObject;
                if (o == null) return false;
                if (o[ListKey] is JsonArray list)
                    foreach (var e in list) if (e is JsonObject eo && Str(eo, "m_Guid") == guid) { entry = eo.ToJsonString(JsonOut); break; }
                string destroyed = "";
                if (o[DestroyedKey] is JsonArray dl)
                    foreach (var e in dl) if (e is JsonObject eo && Str(eo, "m_Guid") == guid) { destroyed = Str(eo, "m_SceneName") ?? ""; break; }
                extra = destroyed + "|" + Index(o).ToString(Inv);
                return true;
            }

            /// <summary>Receiver: put the friend's entry of that cache into this game's list (replacing ours), then load the list.</summary>
            internal static bool ApplyGlobalEntry(string guid, string entry, string extra)
            {
                if (string.IsNullOrEmpty(guid)) return false;
                string text = RockCacheManager.SerializeGlobal();
                var o = (string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text) as JsonObject) ?? new JsonObject();
                if (!(o[ListKey] is JsonArray list)) { list = new JsonArray(); o[ListKey] = list; }
                for (int i = list.Count - 1; i >= 0; i--) if (list[i] is JsonObject eo && Str(eo, "m_Guid") == guid) list.RemoveAt(i);
                if (!string.IsNullOrEmpty(entry)) list.Add(JsonNode.Parse(entry));
                var parts = (extra ?? "").Split('|');
                string destroyed = parts.Length > 0 ? parts[0] : "";
                if (!string.IsNullOrEmpty(destroyed))
                {
                    if (!(o[DestroyedKey] is JsonArray dl)) { dl = new JsonArray(); o[DestroyedKey] = dl; }
                    bool there = false;
                    foreach (var e in dl) if (e is JsonObject eo && Str(eo, "m_Guid") == guid) { there = true; break; }
                    if (!there) dl.Add(new JsonObject { ["m_SceneName"] = destroyed, ["m_Guid"] = guid });
                }
                if (parts.Length > 1 && int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, Inv, out var idx) && idx > Index(o)) o[IndexKey] = idx;
                string merged = o.ToJsonString(JsonOut);
                if (merged == text) return false;
                RockCacheManager.DeserializeGlobal(merged);
                CoopMod.Log($"Structures: the world's rock cache list now has {list.Count} cache(s) (a friend's change to {Short(guid)})");
                return true;
            }

            private static string Str(JsonObject o, string key) { try { return o[key]?.GetValue<string>(); } catch { return null; } }
            private static int Index(JsonObject o) { try { return o[IndexKey]?.GetValue<int>() ?? 0; } catch { return 0; } }
        }

        /// <summary>An object's guid, or its place when it has none (the receiver then finds it by place).</summary>
        internal static string KeyOrPlace(string key, Vector3 pos) => string.IsNullOrEmpty(key) ? "pos:" + P(pos) : key;

        // =========================================================================================================
        // "this game already told that one as gone" (a hook tells first; the watcher must not tell it again)
        // =========================================================================================================
        private readonly Dictionary<string, float> _toldGone = new();
        internal void NoteGone(byte kind, string key) { _toldGone[kind + "|" + key] = Time.realtimeSinceStartup; if (_toldGone.Count > 200) _toldGone.Clear(); }
        internal bool RecentlyGone(byte kind, string key) => _toldGone.TryGetValue(kind + "|" + key, out var at) && Time.realtimeSinceStartup - at < 30f;
    }
}
