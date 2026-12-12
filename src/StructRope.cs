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
        internal RopeKind Ropes => _ropes;
        internal LockKind Locks => _locks;

        /// <summary>A friend on a climbing rope hanging from near pos (WP1's activity says Climb), by name; null if none.</summary>
        internal string FriendClimbing(Vector3 pos)
        {
            foreach (var f in _friends)
            {
                ActivityKind act = ActivityKind.None;
                try { act = ActivityApi.Of(f.Id); } catch { }
                if (act != ActivityKind.Climb) continue;
                if (Flat(f.Pos, pos) < 6f && f.Pos.y < pos.y + 3f && f.Pos.y > pos.y - 80f) return NameOf(f.Id);
            }
            return null;
        }

        // =========================================================================================================
        // climbing ropes
        // The game: RopeAnchorPoint objects (static list s_RopeAnchorPoints), part of the region (they have guids);
        // m_RopeDeployed / m_RopeSnapped, saved per region (m_RopeAnchorPointsSerialized). Deploying or taking a rope
        // is an action with a progress bar (m_ActionState) that ends in ActionFinished(); the rope item is taken from or
        // given to the player there. A friend's change is shown with SetRopeActiveState(state, false) (false: not this
        // player's interaction, so no rope item moves) and SnapRope() for a snapped one.
        // =========================================================================================================
        internal sealed class RopeKind : Kind
        {
            private struct Sig { public bool Deployed, Snapped; }
            private readonly Dictionary<IntPtr, Sig> _seen = new();

            public RopeKind(StructureSync s) : base(s, KRope, "rope") { }

            internal static Il2CppSystem.Collections.Generic.List<RopeAnchorPoint> All() { try { return RopeAnchorPoint.s_RopeAnchorPoints; } catch { return null; } }
            private static Sig SigOf(RopeAnchorPoint a) { var s = new Sig(); try { s.Deployed = a.m_RopeDeployed; s.Snapped = a.m_RopeSnapped; } catch { } return s; }
            /// <summary>Anchors belong to the region: their guid is the same in every game (never a new one); else their place.</summary>
            private static string KeyOfAnchor(RopeAnchorPoint a) { var k = KeyOf(a.gameObject, false); return string.IsNullOrEmpty(k) ? "pos:" + P(a.transform.position) : k; }

            public override int CountHere() { var l = All(); return l == null ? 0 : l.Count; }
            public override void Clear() => _seen.Clear();

            public override void Snapshot(float now)
            {
                _seen.Clear();
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++) { var a = list[i]; if (a != null) _seen[a.Pointer] = SigOf(a); }
            }

            public override void Watch(float now, Vector3 me)
            {
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i]; if (a == null) continue;
                    var cur = SigOf(a);
                    if (!_seen.TryGetValue(a.Pointer, out var old)) { _seen[a.Pointer] = cur; continue; }
                    if (cur.Deployed == old.Deployed && cur.Snapped == old.Snapped) continue;
                    _seen[a.Pointer] = cur;
                    // a rope changes only by this game's player (deployed, taken back, or it snapped under them): near it
                    if ((a.transform.position - me).sqrMagnitude > 60f * 60f) continue;
                    Tell(a, cur.Snapped && !old.Snapped ? "snapped" : cur.Deployed ? "deployed" : "taken");
                }
            }

            private void Tell(RopeAnchorPoint a, string why, byte to = Free)
            {
                var sig = SigOf(a);
                if (to == Free) _seen[a.Pointer] = sig;
                S.SendState(this, WState, KeyOfAnchor(a), a.transform.position, w => { w.Put(sig.Deployed); w.Put(sig.Snapped); }, why, to);
            }

            /// <summary>The action (deploy or take) ended here: tell at once (the watcher would a moment later).</summary>
            internal void OnActionFinished(RopeAnchorPoint a)
            {
                if (a == null || !S.Ready || !S.SharedNow()) return;
                var cur = SigOf(a);
                if (_seen.TryGetValue(a.Pointer, out var old) && old.Deployed == cur.Deployed && old.Snapped == cur.Snapped) return;
                Tell(a, cur.Deployed ? "deployed" : "taken");
            }

            /// <summary>
            /// Before this game's player deploys or takes a rope: never take a rope a friend is climbing, and only one player
            /// at a time on one anchor (two takes at once would give two ropes).
            /// </summary>
            internal bool MayUse(RopeAnchorPoint a)
            {
                if (a == null || !S.SharedNow() || !S.Ready) return true;
                string key = KeyOfAnchor(a);
                bool deployed = false; try { deployed = a.m_RopeDeployed; } catch { }
                if (deployed && S.FriendClimbing(a.transform.position) is string who)
                { Blocked++; CoopMod.Hud(L.T($"{who} bu ipe tırmanıyor: şimdi toplayamazsın", $"{who} is on this rope: you cannot take it now")); return false; }
                if (S.ClaimedByOther(KRope, key, out var owner))
                { Blocked++; CoopMod.Hud(L.T($"{owner} bu ip bağlama noktasını kullanıyor", $"{owner} is already using this rope anchor")); return false; }
                var anchor = a;
                S.Claim(KRope, key, () => { try { return anchor != null && anchor.m_ActionState != RopeAnchorActionState.None; } catch { return false; } },
                        () => { try { anchor.CancelAction(); } catch { } });
                return true;
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                bool deployed = r.GetBool(); bool snapped = r.GetBool();
                var a = Find(op.Key, op.Pos);
                if (a == null) return op.Tries < 2 ? Result.Retry : Result.NotFound;
                // this game's player hangs on that rope: change it once they are off it (taking it away would drop them)
                if (ClimbingOn(a)) return Result.Busy;
                // both started on one anchor and the friend finished first: this game's own deploy/take is undone
                // (a second take would give a second rope; a second deploy would use up a second rope)
                try
                {
                    var act = a.m_ActionState;
                    if ((act == RopeAnchorActionState.Take && !deployed) || (act == RopeAnchorActionState.Deploy && deployed))
                    {
                        a.CancelAction();
                        CoopMod.Hud(L.T("Arkadaşın bunu senden önce yaptı", "A friend did this before you"));
                    }
                }
                catch { }
                var cur = SigOf(a);
                if (cur.Deployed == deployed && cur.Snapped == snapped) { _seen[a.Pointer] = cur; return Result.Same; }
                if (cur.Deployed != deployed) { try { a.SetRopeActiveState(deployed, false); } catch (Exception e) { Once("rope set", "Structures: SetRopeActiveState: " + e.Message); } }
                if (snapped && !SigOf(a).Snapped) { try { a.SnapRope(); } catch (Exception e) { Once("rope snap", "Structures: SnapRope: " + e.Message); } }
                // the save reads these two flags: make sure they say what the friend's game says
                try { if (a.m_RopeDeployed != deployed) a.m_RopeDeployed = deployed; } catch { }
                try { if (a.m_RopeSnapped != snapped) a.m_RopeSnapped = snapped; } catch { }
                _seen[a.Pointer] = SigOf(a);
                CoopMod.Log($"Structures: rope at {P(op.Pos)} is now {(snapped ? "snapped" : deployed ? "deployed" : "taken back")} (a friend's doing)");
                return Result.Done;
            }

            private RopeAnchorPoint Find(string key, Vector3 pos)
            {
                if (!string.IsNullOrEmpty(key) && !key.StartsWith("pos:"))
                {
                    try { var a = RopeAnchorPoint.FindByGuid(key); if (a != null) return a; } catch { }
                    var b = ByKey<RopeAnchorPoint>(key);
                    if (b != null) return b;
                }
                var list = All(); if (list == null) return null;
                RopeAnchorPoint best = null; float bd = 1.5f;
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i]; if (a == null) continue;
                    float d = Vector3.Distance(a.transform.position, pos);
                    if (d < bd) { bd = d; best = a; }
                }
                return best;
            }

            private static bool ClimbingOn(RopeAnchorPoint a)
            {
                if (ControlMode() != PlayerControlMode.Climbing) return false;
                try
                {
                    var rope = GameManager.GetPlayerClimbRopeComponent()?.m_Rope;
                    if (rope == null) return true;
                    var r1 = a.m_Rope; var r2 = a.m_RopeShort;
                    return (r1 != null && r1.Pointer == rope.Pointer) || (r2 != null && r2.Pointer == rope.Pointer);
                }
                catch { return true; }
            }

            public override int Resend(byte to)
            {
                var list = All(); if (list == null) return 0;
                int n = 0;
                for (int i = 0; i < list.Count; i++) { var a = list[i]; if (a == null) continue; Tell(a, "catch-up", to); n++; }
                return n;
            }

            private List<(RopeAnchorPoint Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(RopeAnchorPoint, string, Vector3)>();
                var list = All(); if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i]; if (a == null) continue;
                    var p = a.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((a, KeyOfAnchor(a), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count; i++)
                {
                    var s = SigOf(l[i].Obj);
                    sb.Append($"rope#{i} {Short(l[i].Key)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m {(s.Snapped ? "snapped" : s.Deployed ? "deployed" : "not deployed")} | ");
                }
            }

            // struct do rope <target> deploy|take|snap  (as if this game's player did it; no rope item moves)
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var l = Near(me, 300f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no rope anchor like " + target + " within 300 m");
                var a = l[i].Obj;
                try
                {
                    if (state == "deploy") a.SetRopeActiveState(true, false);
                    else if (state == "take") a.SetRopeActiveState(false, false);
                    else if (state == "snap") a.SnapRope();
                    else return TestHarness.Fail("states: deploy, take, snap");
                    if (state == "deploy" && !a.m_RopeDeployed) a.m_RopeDeployed = true;
                    if (state == "take" && a.m_RopeDeployed) a.m_RopeDeployed = false;
                }
                catch (Exception e) { return TestHarness.Fail(e.Message); }
                Tell(a, state + " (test)");
                var s = SigOf(a);
                return TestHarness.Ok($"rope {Short(l[i].Key)} {(s.Snapped ? "snapped" : s.Deployed ? "deployed" : "not deployed")}");
            }
        }

        // =========================================================================================================
        // locks (forced open with a prybar, or opened with a key or a code)
        // The game: a Lock component on a container, a door (OpenClose) or a door to another region (LoadScene); its
        // state (Locked / Unlocked / Broken) is saved with that object (m_LockSerialized, region save). Forcing ends in
        // Lock.FinishForceLock(true) (also LockedInteraction.FinishForceLock), which sets the state (SetLockState).
        // A door locked on both sides names its other side (m_CompanionLockGuid); the game keeps the companions it
        // opened in a GLOBAL list (Lock.m_UnlockedCompanionGuids, m_LockCompanionsSerialized): sent to everybody.
        // Opening and closing doors is wp12's (OpenClose); only the lock is here.
        // =========================================================================================================
        internal sealed class LockKind : Kind
        {
            private readonly Dictionary<IntPtr, byte> _seen = new();
            private readonly Dictionary<IntPtr, (byte State, float At)> _told = new();
            private Lock[] _locks; private float _nextList;

            public LockKind(StructureSync s) : base(s, KLock, "lock") { }

            public override int CountHere() => _locks?.Length ?? 0;
            public override void Clear() { _seen.Clear(); _told.Clear(); _locks = null; _nextList = 0f; }

            private void Refresh(float now)
            {
                if (_locks != null && now < _nextList) return;
                _nextList = now + 10f;
                try { _locks = UnityEngine.Object.FindObjectsOfType<Lock>(); } catch { _locks = null; }
            }

            private static byte StateOf(Lock l) { try { return (byte)(int)l.m_LockState; } catch { return 255; } }

            public override void Snapshot(float now)
            {
                _seen.Clear(); _nextList = 0f;
                Refresh(now);
                if (_locks == null) return;
                foreach (var l in _locks) if (l != null) _seen[l.Pointer] = StateOf(l);
            }

            public override void Watch(float now, Vector3 me)
            {
                Refresh(now);
                if (_locks == null) return;
                foreach (var l in _locks)
                {
                    if (l == null) continue;
                    byte cur = StateOf(l);
                    if (!_seen.TryGetValue(l.Pointer, out var old)) { _seen[l.Pointer] = cur; continue; }
                    if (cur == old) continue;
                    _seen[l.Pointer] = cur;
                    // opened by this game's player (forced, a key, a code): they stand at it. A lock never locks again by itself.
                    Vector3 p; try { p = l.transform.position; } catch { continue; }
                    if (old == (byte)LockState.Locked && cur != (byte)LockState.Locked && (p - me).sqrMagnitude < 8f * 8f) Tell(l, "opened (seen)");
                }
            }

            private void Tell(Lock l, string why, byte to = Free)
            {
                byte st = StateOf(l);
                float now = Time.realtimeSinceStartup;
                if (to == Free)
                {
                    // the game's moment can come through more than one hook: tell it once
                    if (_told.TryGetValue(l.Pointer, out var t) && t.State == st && now - t.At < 3f) return;
                    _told[l.Pointer] = (st, now);
                    _seen[l.Pointer] = st;
                }
                string comp = ""; try { comp = l.m_CompanionLockGuid ?? ""; } catch { }
                S.SendState(this, WState, KeyOf(l.gameObject, false), l.transform.position, w => { w.Put(st); w.Put(comp); }, why, to);
                if (to == Free && !string.IsNullOrEmpty(comp)) S.SendGlobalSoon(GCompanion, "", 0.5f);
            }

            // ---- from the hooks ----
            internal void OnForced(Lock l, bool complete)
            {
                if (!complete || l == null || !S.Ready || !S.SharedNow()) return;
                if (StateOf(l) == (byte)LockState.Locked) return;
                Tell(l, "forced");
            }

            private IntPtr _setPtr; private byte _setOld = 255;
            internal void BeforeSet(Lock l) { _setPtr = l.Pointer; _setOld = StateOf(l); }
            internal void AfterSet(Lock l)
            {
                if (l == null || l.Pointer != _setPtr) return;
                byte old = _setOld; _setPtr = IntPtr.Zero;
                if (!S.Ready || !S.SharedNow() || old != (byte)LockState.Locked || StateOf(l) == (byte)LockState.Locked) return;
                try { if (Vector3.Distance(GameManager.GetPlayerTransform().position, l.transform.position) > 8f) return; } catch { return; }
                Tell(l, "opened");
            }

            /// <summary>(integration, wp12's keypads) a friend opened a keypad: its lock opens here the way a friend's lock change is
            /// applied (under the applying flag, remembered as seen: nothing is told back; the keypad message reached everybody).</summary>
            internal void OpenForKeypad(Lock l)
            {
                if (l == null) return;
                bool was = Applying;
                Applying = true;
                try
                {
                    try { l.SetLockState(LockState.Unlocked); } catch (Exception e) { Once("keypad lock", "Structures: SetLockState (keypad): " + e.Message); }
                    try { if (StateOf(l) == (byte)LockState.Locked) l.m_LockState = LockState.Unlocked; } catch { }
                    _seen[l.Pointer] = StateOf(l);
                }
                finally { Applying = was; }
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                byte st = r.GetByte();
                var l = Find(op.Key, op.Pos);
                if (l == null) return op.Tries < 3 ? Result.Retry : Result.NotFound;
                byte cur = StateOf(l);
                if (cur == st) { _seen[l.Pointer] = cur; return Result.Same; }
                try { l.SetLockState((LockState)st); } catch (Exception e) { Once("lock set", "Structures: SetLockState: " + e.Message); }
                try { if (StateOf(l) != st) l.m_LockState = (LockState)st; } catch { }
                // the forcing was played on the friend's game; here the lock just gives, heard where it is
                if (st != (byte)LockState.Locked)
                {
                    try { if (Vector3.Distance(GameManager.GetPlayerTransform().position, l.transform.position) < 40f) l.PlayUnlockAudio(); } catch { }
                }
                _seen[l.Pointer] = StateOf(l);
                CoopMod.Log($"Structures: lock at {P(op.Pos)} is now {(LockState)st} (a friend opened it)");
                return Result.Done;
            }

            private Lock Find(string key, Vector3 pos)
            {
                var byKey = ByKey<Lock>(key);
                if (byKey != null) return byKey;
                Refresh(Time.realtimeSinceStartup);
                if (_locks == null) return null;
                Lock best = null; float bd = 0.6f;
                foreach (var c in _locks)
                {
                    if (c == null) continue;
                    float d;
                    try { d = Vector3.Distance(c.transform.position, pos); } catch { continue; }
                    if (d < bd) { bd = d; best = c; }
                }
                return best;
            }

            /// <summary>The companions this game opened, one guid per line (the global list as it is now).</summary>
            internal static string CompanionList()
            {
                var sb = new StringBuilder();
                try
                {
                    var l = Lock.m_UnlockedCompanionGuids;
                    for (int i = 0; l != null && i < l.Count; i++) { var g = l[i]; if (!string.IsNullOrEmpty(g)) sb.Append(g).Append('\n'); }
                }
                catch { }
                return sb.ToString();
            }

            /// <summary>Receiver: add the friend's opened companions to this game's global list; one in this region opens now.</summary>
            internal static bool ApplyCompanion(string list)
            {
                var mine = Lock.m_UnlockedCompanionGuids;
                if (mine == null) return false;
                int added = 0;
                foreach (var g in (list ?? "").Split('\n'))
                {
                    var t = g.Trim();
                    if (t.Length == 0 || mine.Contains(t)) continue;
                    mine.Add(t); added++;
                }
                if (added == 0) return false;
                int opened = 0;
                foreach (var l in UnityEngine.Object.FindObjectsOfType<Lock>())
                {
                    try
                    {
                        if (l == null || !l.IsLocked()) continue;
                        l.MaybeUnlockDueToCompanionBeingUnlocked();
                        if (!l.IsLocked()) opened++;
                    }
                    catch { }
                }
                CoopMod.Log($"Structures: {added} companion lock(s) a friend opened are now open in this game too ({opened} in this region)");
                return true;
            }

            public override int Resend(byte to)
            {
                Refresh(Time.realtimeSinceStartup);
                if (_locks == null) return 0;
                int n = 0;
                // only opened locks are news: a locked one is locked in every copy of the region
                foreach (var l in _locks) { if (l == null || StateOf(l) == (byte)LockState.Locked) continue; Tell(l, "catch-up", to); n++; }
                return n;
            }

            private List<(Lock Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                Refresh(Time.realtimeSinceStartup);
                var res = new List<(Lock, string, Vector3)>();
                if (_locks == null) return res;
                foreach (var l in _locks)
                {
                    if (l == null) continue;
                    Vector3 p; try { p = l.transform.position; } catch { continue; }
                    if (Vector3.Distance(p, me) <= dist) res.Add((l, KeyOf(l.gameObject, false), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, Mathf.Min(dist, 30f));
                for (int i = 0; i < l.Count && i < 12; i++)
                    sb.Append($"lock#{i} {Short(l[i].Key)} {ItemSync.PrefabName(l[i].Obj.gameObject)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m {(LockState)StateOf(l[i].Obj)} | ");
            }

            // struct do lock <target> unlock|break|lock  (as if this game's player opened it; no tool is used)
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var l = Near(me, 60f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no lock like " + target + " within 60 m");
                var k = l[i].Obj;
                LockState want = state == "unlock" ? LockState.Unlocked : state == "break" ? LockState.Broken : state == "lock" ? LockState.Locked : (LockState)(-1);
                if ((int)want < 0) return TestHarness.Fail("states: unlock, break, lock");
                try { k.SetLockState(want); if (k.m_LockState != want) k.m_LockState = want; } catch (Exception e) { return TestHarness.Fail(e.Message); }
                if (want != LockState.Locked) { try { k.UnlockCompanionLock(); } catch { } }
                Tell(k, state + " (test)");
                return TestHarness.Ok($"lock {Short(l[i].Key)} {ItemSync.PrefabName(k.gameObject)} now {k.m_LockState}");
            }
        }
    }
}
