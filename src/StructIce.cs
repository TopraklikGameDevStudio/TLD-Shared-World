using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Il2Cpp;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    internal sealed partial class StructureSync
    {
        internal IceKind Ice => _ice;
        internal SnareKind Snares => _snares;

        // =========================================================================================================
        // ice fishing holes
        // The game: IceFishingHole objects (static list s_IceFishingHoles): the region's own holes (with guids) and,
        // in 2.x, holes a player cuts (m_IsUserPlaced, made by IceFishingHole.CreateIceFishingHole(asset, position)).
        // NormalizedFrozen goes up with time after m_MinutesSinceLastClearing (the same in every game: shared clock);
        // clearing ends in Panel_IceFishingHoleClear.OnBreakIceComplete(success) -> IceFishingHole.ClearHole().
        // Saved per region (m_IceFishingHolesSerialized). Fishing one hole is claimed: one player at a time.
        // Tip-ups (passive fishing) are left to the region save: see the wp4 report.
        // =========================================================================================================
        internal sealed class IceKind : Kind
        {
            private sealed class Seen { public float Frozen; public float FirstSeen; public bool Told; }
            private readonly Dictionary<IntPtr, Seen> _seen = new();
            private readonly HashSet<string> _making = new();   // friend's holes asked of the game once (it may make them a moment later)
            private Panel_IceFishing _panel; private Panel_IceFishingHoleClear _clear;
            private float _claimTestUntil;

            public IceKind(StructureSync s) : base(s, KIce, "ice") { }

            internal static Il2CppSystem.Collections.Generic.List<IceFishingHole> All() { try { return IceFishingHole.s_IceFishingHoles; } catch { return null; } }
            private static float Frozen(IceFishingHole h) { try { return h.NormalizedFrozen; } catch { return 1f; } }
            private static bool User(IceFishingHole h) { try { return h.m_IsUserPlaced; } catch { return false; } }
            /// <summary>The region's holes keep their own guid (never a new one); a player's new hole gets one if it has none.</summary>
            private static string KeyOfHole(IceFishingHole h, bool attach)
            {
                var k = KeyOf(h.gameObject, attach && User(h));
                return string.IsNullOrEmpty(k) ? "pos:" + P(h.transform.position) : k;
            }

            private Panel_IceFishing FishPanel() { if (_panel == null) { try { _panel = InterfaceManager.GetPanel<Panel_IceFishing>(); } catch { } } return _panel; }
            private Panel_IceFishingHoleClear ClearPanel() { if (_clear == null) { try { _clear = InterfaceManager.GetPanel<Panel_IceFishingHoleClear>(); } catch { } } return _clear; }

            public override int CountHere() { var l = All(); return l == null ? 0 : l.Count; }
            public override void Clear() { _seen.Clear(); _making.Clear(); }

            public override void Snapshot(float now)
            {
                _seen.Clear();
                var list = All(); if (list == null) return;
                for (int i = 0; i < list.Count; i++) { var h = list[i]; if (h != null) _seen[h.Pointer] = new Seen { Frozen = Frozen(h), FirstSeen = now, Told = true }; }
            }

            /// <summary>The hole this game's player is cutting right now (2.x: making a new hole), or null.</summary>
            private IceFishingHole CuttingNew()
            {
                try { var p = ClearPanel(); if (p != null && p.IsEnabled() && p.m_IsBuildingHole) return p.m_IceFishingHole; } catch { _clear = null; }
                return null;
            }

            public override void Watch(float now, Vector3 me)
            {
                var list = All(); if (list == null) return;
                IceFishingHole placing = null; try { placing = GameManager.GetPlayerManagerComponent()?.m_ObjectToPlaceIceFishingHole; } catch { }
                var cutting = CuttingNew();
                for (int i = 0; i < list.Count; i++)
                {
                    var h = list[i]; if (h == null) continue;
                    var ptr = h.Pointer; float fz = Frozen(h);
                    if (!_seen.TryGetValue(ptr, out var s)) { _seen[ptr] = new Seen { Frozen = fz, FirstSeen = now, Told = !User(h) }; continue; }
                    var pos = h.transform.position;
                    if (!s.Told)
                    {
                        // a hole this game's player cut (the clear panel's hook normally tells first): not while placed or still cut
                        bool busy = (placing != null && placing.Pointer == ptr) || (cutting != null && cutting.Pointer == ptr);
                        if (busy || now - s.FirstSeen < 1.5f) { s.Frozen = fz; continue; }
                        if ((pos - me).sqrMagnitude > 15f * 15f || fz > 0.5f) { s.Told = true; s.Frozen = fz; continue; }
                        Tell(h, s, "cut (seen)");
                        continue;
                    }
                    // cleared here; freezing over again runs on the shared clock in every game and is not news
                    if (s.Frozen > 0.05f && fz < 0.02f && (pos - me).sqrMagnitude < 15f * 15f) Tell(h, s, "cleared (seen)");
                    else s.Frozen = fz;
                }
            }

            private Seen Remember(IceFishingHole h)
            {
                if (!_seen.TryGetValue(h.Pointer, out var s)) _seen[h.Pointer] = s = new Seen { FirstSeen = Time.realtimeSinceStartup };
                s.Frozen = Frozen(h); s.Told = true;
                return s;
            }

            private void Tell(IceFishingHole h, Seen s, string why, byte to = Free)
            {
                string key = KeyOfHole(h, true);
                float fz = Frozen(h), minutes = 0f; bool user = User(h);
                try { minutes = h.m_MinutesSinceLastClearing; } catch { }
                string asset = "";
                if (user) { try { asset = h.AssetReference?.AssetGUID ?? ""; } catch { } }
                if (s != null) { s.Frozen = fz; s.Told = true; }
                S.SendState(this, WState, key, h.transform.position, w => { w.Put(fz); w.Put(minutes); w.Put(user); w.Put(asset); }, why, to);
            }

            // ---- from the hooks ----
            private IceFishingHole _breaking; private bool _breakingNew;
            internal void BeforeBreak(Panel_IceFishingHoleClear p) { try { _breaking = p.m_IceFishingHole; _breakingNew = p.m_IsBuildingHole; } catch { _breaking = null; } }
            internal void AfterBreak(bool success)
            {
                var h = _breaking; _breaking = null;
                if (!success || h == null || !S.Ready || !S.SharedNow()) return;
                Tell(h, Remember(h), _breakingNew ? "cut" : "cleared");
            }

            /// <summary>
            /// The player uses a hole (IceFishingHole.PerformInteraction): a cleared hole a friend fishes at stays theirs;
            /// else this game's player claims it. Clearing a frozen hole is never refused (two clearing it changes nothing).
            /// </summary>
            internal bool MayUse(IceFishingHole h)
            {
                if (h == null || !S.SharedNow() || !S.Ready || Frozen(h) > 0.05f) return true;
                string key = KeyOfHole(h, true);
                if (S.ClaimedByOther(KIce, key, out var who)) { Blocked++; CoopMod.Hud(L.T($"{who} bu delikte balık tutuyor", $"{who} is fishing at this hole")); return false; }
                ClaimHole(h, key);
                return true;
            }

            /// <summary>The fishing screen opened at a hole (also reached without the hole's own interaction): the same rule, after the fact.</summary>
            internal void OnLaunched(IceFishingHole h)
            {
                if (h == null || !S.SharedNow() || !S.Ready) return;
                string key = KeyOfHole(h, true);
                if (S.ClaimedByOther(KIce, key, out var who))
                {
                    Blocked++;
                    CoopMod.Hud(L.T($"{who} bu delikte balık tutuyor", $"{who} is fishing at this hole"));
                    StopFishing(h);
                    return;
                }
                if (!S.HoldsClaim(KIce, key)) ClaimHole(h, key);
            }

            private void ClaimHole(IceFishingHole h, string key)
            {
                var hole = h;
                S.Claim(KIce, key, () => InUse(hole), () => StopFishing(hole));
            }

            private bool InUse(IceFishingHole h)
            {
                try
                {
                    if (h == null) return false;
                    var p = FishPanel();
                    if (p != null && p.IsEnabled() && p.m_IceFishingHole != null && p.m_IceFishingHole.Pointer == h.Pointer) return true;
                    var mine = GameManager.GetPlayerManagerComponent()?.m_IceFishingHole;
                    return mine != null && mine.Pointer == h.Pointer && h.m_State == FishingState.ActiveFishing;
                }
                catch { return false; }
            }

            private void StopFishing(IceFishingHole h)
            {
                try { if (h != null && h.m_State == FishingState.ActiveFishing) h.CancelFishing(true); } catch { }
                try { var p = FishPanel(); if (p != null && p.IsEnabled()) p.OnCancel(); } catch { }
            }

            /// <summary>Is this game's player fishing right now (for the friends' view of their figure)?</summary>
            internal bool FishingNow()
            {
                try
                {
                    var h = GameManager.GetPlayerManagerComponent()?.m_IceFishingHole;
                    return h != null && h.m_State == FishingState.ActiveFishing;
                }
                catch { return false; }
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                float fz = r.GetFloat(); float minutes = r.GetFloat(); bool user = r.GetBool();
                string asset = r.AvailableBytes > 0 ? r.GetString() : "";
                var h = Find(op.Key, op.Pos);
                bool made = false;
                if (h == null)
                {
                    if (!user || string.IsNullOrEmpty(asset)) return op.Tries < 2 ? Result.Retry : Result.NotFound;
                    // a hole a friend cut: asked of the game once (it may load the hole and make it a moment later)
                    if (_making.Add(op.Key)) h = Make(op.Key, op.Pos, asset);
                    if (h == null) return op.Tries < 4 ? Result.Retry : Result.Failed;
                    made = true;
                }
                if (made || string.IsNullOrEmpty(KeyOf(h.gameObject, false))) { if (user) SetKey(h.gameObject, op.Key); }
                float cur = Frozen(h);
                if (!made && Mathf.Abs(cur - fz) < 0.02f) { Remember(h); return Result.Same; }
                // cleared: the game's own way (its ice breaks here too); then the friend's exact amount
                if (fz < 0.02f && cur > 0.02f) { try { h.ClearHole(); } catch (Exception e) { Once("ice clear", "Structures: ClearHole: " + e.Message); } }
                if (Mathf.Abs(Frozen(h) - fz) > 0.02f) { try { h.SetNormalizedFrozen(fz); } catch (Exception e) { Once("ice frozen", "Structures: SetNormalizedFrozen: " + e.Message); } }
                try { h.m_MinutesSinceLastClearing = minutes; } catch { }
                Remember(h);
                CoopMod.Log($"Structures: ice hole at {P(op.Pos)} {(made ? "made (a friend cut it)" : "")} now {F(Frozen(h) * 100f, "0")}% frozen");
                return Result.Done;
            }

            private IceFishingHole Find(string key, Vector3 pos)
            {
                if (!string.IsNullOrEmpty(key) && !key.StartsWith("pos:"))
                {
                    try { var h = IceFishingHole.FindIceFishingHoleByGuid(key); if (h != null) return h; } catch { }
                    var b = ByKey<IceFishingHole>(key);
                    if (b != null) return b;
                }
                var list = All(); if (list == null) return null;
                IceFishingHole best = null; float bd = 0.75f;
                for (int i = 0; i < list.Count; i++)
                {
                    var h = list[i]; if (h == null) continue;
                    float d = Vector3.Distance(h.transform.position, pos);
                    if (d < bd) { bd = d; best = h; }
                }
                return best;
            }

            private static IceFishingHole Make(string key, Vector3 pos, string asset)
            {
                IceFishingHole h = null;
                try { h = IceFishingHole.CreateIceFishingHole(new UnityEngine.AddressableAssets.AssetReference(asset), pos); }
                catch (Exception e) { Once("ice make", "Structures: a friend's new ice hole could not be made here (" + e.Message + "); it arrives with the region hand-over"); }
                return h;
            }

            public override int Resend(byte to)
            {
                var list = All(); if (list == null) return 0;
                int n = 0;
                // the region's frozen-over holes are the same in every copy; cleared ones and cut ones are news
                for (int i = 0; i < list.Count; i++) { var h = list[i]; if (h == null || (Frozen(h) > 0.95f && !User(h))) continue; Tell(h, null, "catch-up", to); n++; }
                return n;
            }

            private List<(IceFishingHole Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                var res = new List<(IceFishingHole, string, Vector3)>();
                var list = All(); if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    var h = list[i]; if (h == null) continue;
                    var p = h.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((h, KeyOfHole(h, false), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count && i < 12; i++)
                {
                    string claim = S.ClaimedByOther(KIce, l[i].Key, out var who) ? " fished by " + who : "";
                    string state = "?"; try { state = l[i].Obj.m_State.ToString(); } catch { }
                    sb.Append($"ice#{i} {Short(l[i].Key)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m frozen {F(Frozen(l[i].Obj) * 100f, "0")}%{(User(l[i].Obj) ? " cut by a player" : "")} {state}{claim} | ");
                }
            }

            // struct do ice <target> clear|freeze|claim
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var l = Near(me, 300f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no ice fishing hole like " + target + " within 300 m");
                var h = l[i].Obj;
                if (state == "claim")
                {
                    if (S.ClaimedByOther(KIce, l[i].Key, out var who)) return TestHarness.Fail("held by " + who);
                    _claimTestUntil = Time.realtimeSinceStartup + 20f;
                    S.Claim(KIce, l[i].Key, () => Time.realtimeSinceStartup < _claimTestUntil, () => CoopMod.Log("Structures: test claim lost"));
                    return TestHarness.Ok($"claimed {Short(l[i].Key)} for 20 s (see: struct claims, on both games)");
                }
                try
                {
                    if (state == "clear") { h.ClearHole(); if (Frozen(h) > 0.02f) h.SetNormalizedFrozen(0f); h.m_MinutesSinceLastClearing = 0f; }
                    else if (state == "freeze") h.SetNormalizedFrozen(1f);
                    else return TestHarness.Fail("states: clear, freeze, claim");
                }
                catch (Exception e) { return TestHarness.Fail(e.Message); }
                Tell(h, Remember(h), state + " (test)");
                return TestHarness.Ok($"ice hole {Short(l[i].Key)} now {F(Frozen(h) * 100f, "0")}% frozen");
            }
        }

        // =========================================================================================================
        // snares
        // The game: a snare is a gear item (placed and picked up through ItemSync); its SnareItem state (Default / Set /
        // Broken / WithRabbit) and m_HoursAtLastRoll are saved with the item. While Set, every m_HoursBeforeRoll hours
        // the game rolls (CheckForCatch -> DoRoll): a dead rabbit at the snare (SpawnDeadRabbitOnSnare) or broken.
        // Each game would roll on its own: here only the game with the lowest id in the region rolls (the host when
        // there); the others skip their roll (prefix) and follow its result. Players' own actions (set, take the rabbit,
        // reset) are sent by whoever does them.
        // =========================================================================================================
        internal sealed class SnareKind : Kind
        {
            /// <summary>Does this game roll its snares now (alone in the region, or the lowest id in it)? Read by the roll prefixes.</summary>
            internal static bool RollHere = true;
            internal static int RollsSkipped;

            private struct Sig { public byte State; public float Hours; }
            private readonly Dictionary<IntPtr, Sig> _seen = new();
            private readonly Dictionary<IntPtr, float> _newAt = new();
            private static readonly Dictionary<IntPtr, float> _rabbitAt = new();   // when this game last put a rabbit into a snare (2.60 loads it a moment later)
            private SnareItem[] _snares; private float _nextList;

            public SnareKind(StructureSync s) : base(s, KSnare, "snare") { }

            public override int CountHere() => _snares?.Length ?? 0;
            public override void Clear() { _seen.Clear(); _newAt.Clear(); _snares = null; _nextList = 0f; }

            private void Refresh(float now, bool force = false)
            {
                if (!force && _snares != null && now < _nextList) return;
                _nextList = now + 4f;
                try { _snares = UnityEngine.Object.FindObjectsOfType<SnareItem>(); } catch { _snares = null; }
            }

            private static GearItem GearOf(SnareItem s) { try { return s.m_GearItem ?? s.GetComponent<GearItem>(); } catch { return null; } }
            private static bool InWorld(SnareItem s)
            {
                try
                {
                    var gi = GearOf(s);
                    if (gi != null && gi.m_InPlayerInventory) return false;
                    return s.gameObject.activeInHierarchy;
                }
                catch { return false; }
            }
            private static Sig SigOf(SnareItem s) { var g = new Sig(); try { g.State = (byte)(int)s.m_State; g.Hours = s.m_HoursAtLastRoll; } catch { } return g; }
            private static string KeyOfSnare(SnareItem s, bool attach) { var gi = GearOf(s); return KeyOf(gi != null ? gi.gameObject : s.gameObject, attach); }

            public override void Snapshot(float now)
            {
                _seen.Clear(); _newAt.Clear();
                Refresh(now, true);
                if (_snares == null) return;
                foreach (var s in _snares) if (s != null) _seen[s.Pointer] = SigOf(s);
            }

            private void Remember(SnareItem s) { _seen[s.Pointer] = SigOf(s); _newAt.Remove(s.Pointer); }

            public override void Watch(float now, Vector3 me)
            {
                Refresh(now);
                if (_snares == null) return;
                foreach (var s in _snares)
                {
                    if (s == null || !InWorld(s)) continue; // in a bag: its state is no news
                    var ptr = s.Pointer;
                    var cur = SigOf(s);
                    if (!_seen.TryGetValue(ptr, out var old)) { _seen[ptr] = cur; _newAt[ptr] = now; continue; }
                    if (_newAt.TryGetValue(ptr, out var t0))
                    {
                        // a snare that came into the world here (this game's player set it, or a friend's arrived): its state
                        // goes out once the item sync has given the item its guid
                        if (now - t0 < 1.2f) { _seen[ptr] = cur; continue; }
                        _newAt.Remove(ptr);
                        _seen[ptr] = cur;
                        if (cur.State != (byte)SnareState.Default && (s.transform.position - me).sqrMagnitude < 6f * 6f) Tell(s, "set");
                        continue;
                    }
                    if (cur.State == old.State && Mathf.Abs(cur.Hours - old.Hours) < 0.01f) continue;
                    string why = cur.State == old.State ? "rolled (nothing caught)" : ((SnareState)cur.State) switch
                    {
                        SnareState.WithRabbit => "caught a rabbit",
                        SnareState.Broken => "broke",
                        SnareState.Set => "set",
                        _ => "sprung or emptied",
                    };
                    Tell(s, why);
                }
            }

            private void Tell(SnareItem s, string why, byte to = Free)
            {
                var sig = SigOf(s);
                bool rabbit = sig.State == (byte)SnareState.WithRabbit && RabbitNear(s) != null;
                string text = ""; try { text = s.Serialize() ?? ""; } catch { }
                if (to == Free) Remember(s);
                S.SendState(this, WState, KeyOfSnare(s, true), s.transform.position, w => { w.Put(sig.State); w.Put(sig.Hours); w.Put(rabbit); w.Put(text); }, why, to);
            }

            public override Result Apply(Op op, NetDataReader r)
            {
                byte st = r.GetByte(); float hours = r.GetFloat(); bool rabbit = r.GetBool();
                var s = Find(op.Key, op.Pos);
                // the snare item itself may still be on its way (item sync): wait a little for it
                if (s == null) return op.Tries < 8 ? Result.Retry : Result.NotFound;
                var cur = SigOf(s);
                // a rabbit is put in only for a catch heard live: a waited-for change may be older than the copy loaded here,
                // where somebody may have taken that rabbit already (it would be a second one)
                bool wantRabbit = rabbit && !op.Queued && st == (byte)SnareState.WithRabbit && RabbitNear(s) == null;
                if (cur.State == st && Mathf.Abs(cur.Hours - hours) < 0.01f && !wantRabbit) { Remember(s); return Result.Same; }
                if (cur.State != st)
                {
                    try { s.SetState((SnareState)st); } catch (Exception e) { Once("snare set", "Structures: SnareItem.SetState: " + e.Message); }
                    try { if (SigOf(s).State != st) { s.m_State = (SnareState)st; s.RefreshMeshes(); } } catch { }
                }
                try { s.m_HoursAtLastRoll = hours; } catch { }
                // the rabbit the rolling game put in the snare (SetState may already have made it: looked for first)
                if (wantRabbit && RabbitNear(s) == null) SpawnRabbit(s);
                Remember(s);
                CoopMod.Log($"Structures: snare at {P(op.Pos)} is now {(SnareState)SigOf(s).State}{(wantRabbit ? " with a rabbit" : "")} (from player {op.From})");
                return Result.Done;
            }

            private SnareItem Find(string key, Vector3 pos)
            {
                var byKey = ByKey<SnareItem>(key);
                if (byKey != null && InWorld(byKey)) return byKey;
                Refresh(Time.realtimeSinceStartup, true);
                if (_snares == null) return null;
                SnareItem best = null; float bd = 0.75f;
                foreach (var s in _snares)
                {
                    if (s == null || !InWorld(s)) continue;
                    float d = Vector3.Distance(s.transform.position, pos);
                    if (d < bd) { bd = d; best = s; }
                }
                return best;
            }

            /// <summary>A dead rabbit lying at the snare (where the game puts the caught one), or null.</summary>
            private static BaseAi RabbitNear(SnareItem s)
            {
                Vector3 p;
                try { var sp = s.m_RabbitSpawnPoint; p = sp != null ? sp.transform.position : s.transform.position; } catch { return null; }
                try
                {
                    foreach (var ai in UnityEngine.Object.FindObjectsOfType<BaseAi>())
                    {
                        if (ai == null || Vector3.Distance(ai.transform.position, p) > 1.5f) continue;
                        if (!ItemSync.PrefabName(ai.gameObject).StartsWith("WILDLIFE_Rabbit", StringComparison.OrdinalIgnoreCase)) continue;
                        if (ai.GetAiMode() == AiMode.Dead) return ai;
                    }
                }
                catch { }
                return null;
            }

            // 2.55: SpawnDeadRabbitOnSnare(GameObject m_RabbitPrefab); 2.60: SpawnDeadRabbitOnSnare(AssetReferenceBaseAi m_RabbitAssetReference)
            private static MethodInfo _spawn; private static PropertyInfo _rabbit; private static bool _looked;
            private static void SpawnRabbit(SnareItem s)
            {
                const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                if (!_looked)
                {
                    _looked = true;
                    try
                    {
                        _rabbit = typeof(SnareItem).GetProperty("m_RabbitAssetReference", Inst) ?? typeof(SnareItem).GetProperty("m_RabbitPrefab", Inst);
                        foreach (var m in typeof(SnareItem).GetMethods(Inst))
                            if (m.Name == "SpawnDeadRabbitOnSnare" && m.GetParameters().Length == 1 && _rabbit != null && m.GetParameters()[0].ParameterType == _rabbit.PropertyType) { _spawn = m; break; }
                    }
                    catch { }
                    if (_spawn == null) CoopMod.Log("Structures: this game version has no way to put a rabbit in a snare from here: a friend's catch shows as the snare only");
                }
                if (_spawn == null) return;
                float now = Time.realtimeSinceStartup;
                if (_rabbitAt.TryGetValue(s.Pointer, out var at) && now - at < 30f) return; // one is on its way already
                _rabbitAt[s.Pointer] = now;
                try
                {
                    var arg = _rabbit.GetValue(s);
                    if (arg == null) { Once("snare rabbit none", "Structures: the snare has no rabbit prefab to put in"); return; }
                    _spawn.Invoke(s, new[] { arg });
                    CoopMod.Log("Structures: put the rabbit a friend's game caught into the snare here");
                }
                catch (Exception e) { Once("snare rabbit", "Structures: SpawnDeadRabbitOnSnare: " + (e.InnerException ?? e).Message); }
            }

            public override int Resend(byte to)
            {
                Refresh(Time.realtimeSinceStartup, true);
                if (_snares == null) return 0;
                int n = 0;
                foreach (var s in _snares) { if (s == null || !InWorld(s)) continue; Tell(s, "catch-up", to); n++; }
                return n;
            }

            private List<(SnareItem Obj, string Key, Vector3 Pos)> Near(Vector3 me, float dist)
            {
                Refresh(Time.realtimeSinceStartup, true);
                var res = new List<(SnareItem, string, Vector3)>();
                if (_snares == null) return res;
                foreach (var s in _snares)
                {
                    if (s == null || !InWorld(s)) continue;
                    var p = s.transform.position;
                    if (Vector3.Distance(p, me) <= dist) res.Add((s, KeyOfSnare(s, false), p));
                }
                SortByDistance(res, me);
                return res;
            }

            public override void List(StringBuilder sb, Vector3 me, float dist)
            {
                var l = Near(me, dist);
                for (int i = 0; i < l.Count; i++)
                {
                    var g = SigOf(l[i].Obj);
                    sb.Append($"snare#{i} {Short(l[i].Key)} {F(Vector3.Distance(l[i].Pos, me), "0.0")} m {(SnareState)g.State} last roll {F(g.Hours, "0.0")} h{(RabbitNear(l[i].Obj) != null ? " rabbit lying there" : "")} | ");
                }
                if (l.Count > 0) sb.Append($"snares roll here: {RollHere} | ");
            }

            // struct do snare <target> set|default|broken|rabbit|roll
            public override TestHarness.Res Do(string target, string state, Vector3 me)
            {
                var l = Near(me, 200f);
                int i = Pick(l, target, me);
                if (i < 0) return TestHarness.Fail("no snare in the world like " + target + " within 200 m");
                var s = l[i].Obj;
                try
                {
                    switch (state)
                    {
                        case "set": s.SetState(SnareState.Set); break;
                        case "default": s.SetState(SnareState.Default); break;
                        case "broken": s.SetState(SnareState.Broken); break;
                        case "rabbit": s.SetState(SnareState.WithRabbit); if (RabbitNear(s) == null) SpawnRabbit(s); break;
                        case "roll":
                            if (!RollHere) return TestHarness.Fail("this game does not roll snares here (a friend with a lower id is in the region)");
                            s.DoRoll(); break;
                        default: return TestHarness.Fail("states: set, default, broken, rabbit, roll");
                    }
                }
                catch (Exception e) { return TestHarness.Fail(e.Message); }
                Tell(s, state + " (test)");
                var g = SigOf(s);
                return TestHarness.Ok($"snare {Short(l[i].Key)} now {(SnareState)g.State}{(RabbitNear(s) != null ? " with a rabbit" : "")}");
            }
        }
    }
}
