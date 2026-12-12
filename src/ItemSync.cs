using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using Il2CppTLD.PDID;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Stage 2: shared items. When someone picks an item up, drops one, or changes a container,
    /// the change is sent to everyone. Changes for a region you're not in wait until you get there.
    /// 0.15: the host settles races, items travel as the game saves them, arrows and quartering are shared, an item
    /// taken into the look-at-it view and put back comes back for the friends (ItemGuard.cs).
    /// </summary>
    internal sealed partial class ItemSync
    {
        internal static ItemSync Instance;
        private readonly Network _net;
        private readonly Func<bool> _worldShared;

        private abstract class Op { public string Scene; public abstract void Apply(); }

        private readonly Dictionary<string, List<Op>> _queued = new();
        private string _appliedScene;
        private float _sceneReadyAt;
        internal static bool Applying; // true while we change the world because of a remote message

        public ItemSync(Network net, Func<bool> worldShared)
        {
            Instance = this;
            _net = net;
            _worldShared = worldShared;
            _net.OnMessage += OnMessage;
            _net.OnStopped += () => { _queued.Clear(); _sentInitial.Clear(); ResetGuard(); };
            InitGround();
            InitGuard();
        }

        private bool Active => _net.IsConnected && _worldShared() && WorldSync.InGame();
        internal bool SharedWorld { get { try { return _worldShared(); } catch { return false; } } }

        // (0.15) the byte after the item in an ItemRemoved (an older reader stops before it): what kind of "gone" it is
        internal const byte RemovedTaken = 0, RemovedGone = 1, RemovedPersonal = 2;

        // ---------------- identity ----------------
        internal struct ItemRef
        {
            public string Guid; public int InstanceId; public string Prefab; public Vector3 Pos;
            public void Write(NetDataWriter w) { w.Put(Guid ?? ""); w.Put(InstanceId); w.Put(Prefab ?? ""); w.Put(Pos.x); w.Put(Pos.y); w.Put(Pos.z); }
            public static ItemRef Read(NetDataReader r) => new() { Guid = r.GetString(), InstanceId = r.GetInt(), Prefab = r.GetString(), Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()) };
        }

        internal static string PrefabName(GameObject go)
        {
            var n = go.name ?? "";
            int i = n.IndexOf('(');
            if (i > 0) n = n.Substring(0, i);
            return n.Trim();
        }

        /// <summary>Stack size (e.g. pills in an antibiotics bottle). The field can be empty, the getter isn't.</summary>
        internal static int UnitsOf(GearItem g)
        {
            try { var st = g.GetStackableItem(); if (st != null) return st.m_Units; } catch { }
            return 1;
        }

        internal static string PrefabName2(string n)
        {
            n ??= "";
            int i = n.IndexOf('(');
            if (i > 0) n = n.Substring(0, i);
            return n.Trim();
        }

        internal static string GuidOf(GameObject go)
        {
            try { return ObjectGuid.MaybeGetGuidFromGameObject(go); } catch { return null; }
        }

        private static ItemRef RefOf(GearItem gi) => new()
        {
            // (0.15) also the id this game gave it when the game's own table did not keep it
            Guid = Instance != null ? Instance.KnownGuid(gi.gameObject) : GuidOf(gi.gameObject),
            InstanceId = gi.m_InstanceID,
            Prefab = PrefabName(gi.gameObject),
            Pos = gi.transform.position,
        };

        private static GearItem Find(ItemRef r)
        {
            bool hasId = !string.IsNullOrEmpty(r.Guid);
            if (hasId)
            {
                try
                {
                    var go = PdidTable.GetGameObject(r.Guid);
                    if (go != null) { var g = go.GetComponent<GearItem>(); if (g != null && !g.m_InPlayerInventory && !InContainer(g)) return g; }
                }
                catch { }
                // (0.15) an item this game made or named under that id, should the game's own table not have it (never one in the bag)
                var made = Instance?.MadeHere(r.Guid);
                if (made != null && !InLocalBag(made) && !InContainer(made)) return made;
                // (0.15) the id is known and that item is already gone here: a second "it is gone" (the pick-up hook and
                // the thrown-item watcher can both say it) must not fall through to "the nearest one of that kind"
                if (Instance != null && Instance.GoneLately(r.Guid)) return null;
            }
            // GearManager.m_Gear does not hold every item in the scene, so look at all GearItems
            // TLD keeps its own item ids in the save, so two copies of the same save share them
            GearItem best = null; float bestD = 1.5f, nearestSame = float.MaxValue;
            var all = UnityEngine.Object.FindObjectsOfType<GearItem>();
            // (0.15) with an id in the message, an item here that has ANOTHER id is another item (two copies of one save share
            // their ids, and the mod gives each new item its own): it is never taken for this one, whatever lies nearest
            bool Fits(GearItem g)
            {
                try { if (g.IsInsideContainer()) return false; } catch { }
                if (!hasId) return true;
                var id = GuidOf(g.gameObject);
                return string.IsNullOrEmpty(id) || id == r.Guid;
            }
            if (r.InstanceId != 0)
                foreach (var g in all)
                    if (g != null && !g.m_InPlayerInventory && g.m_InstanceID == r.InstanceId && PrefabName(g.gameObject) == r.Prefab && Fits(g)) return g;
            foreach (var g in all)
            {
                if (g == null || g.m_InPlayerInventory) continue;
                if (PrefabName(g.gameObject) != r.Prefab) continue;
                float d = Vector3.Distance(g.transform.position, r.Pos);
                if (d < nearestSame) nearestSame = d;
                if (d < bestD && Fits(g)) { bestD = d; best = g; }
            }
            if (best == null)
                CoopMod.Log($"Find {r.Prefab}: id {r.InstanceId}, guid '{r.Guid}' not found here, nearest same item {(nearestSame == float.MaxValue ? "none" : nearestSame.ToString("0.00") + " m")} away");
            return best;
        }

        // ---------------- local events (from Harmony patches) ----------------
        internal void OnLocalPickup(GearItem gi)
        {
            if (Applying || !Active || gi == null || gi.m_InPlayerInventory) return;
            if (OwnedElsewhere(gi)) return;
            if (CookingOwnsPickup(gi)) return; // (0.15, wp5) charcoal from a fire, food/water out of a pot, a pot off a cooking place: the cooking/fire sync tells those
            if (InContainer(gi)) return; // (0.15) taken from a container's look-at-it view: the container watcher tells that one
            // (0.15) put down while it was being handed over and never shown to anybody: nobody has to lose it
            try { if (HandoverSync.Instance != null && HandoverSync.Instance.ForgetHeldDrop(gi)) return; } catch { }
            var r = RefOf(gi);
            float now = Time.realtimeSinceStartup;
            // the same item can come through more than one of the game's pick-up paths: tell the others once
            if (gi.Pointer == _lastTakePtr && now - _lastTakeAt < 3f) return;
            _lastTakePtr = gi.Pointer; _lastTakeAt = now;
            bool personal = IsPersonal(gi);
            NoteTake(r, now, personal);
            Untrack(gi);
            // (0.15) remembered for a put-back and for the host's verdict; false: this game is the host and a friend was first
            if (!NoteMyTake(gi, r, now, personal)) return;
            TakesSent++;
            var w = _net.Begin(Msg.ItemRemoved); w.Put(CoopMod.CurrentScene()); r.Write(w);
            w.Put(personal ? RemovedPersonal : RemovedTaken);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private IntPtr _lastTakePtr; private float _lastTakeAt;
        private readonly List<(ItemRef Ref, float At, bool Personal)> _recentTakes = new();
        internal int TakesSeenByInventory, TakesResent, TakesSent;

        private void NoteTake(ItemRef r, float now, bool personal = false)
        {
            _recentTakes.Add((r, now, personal));
            if (_recentTakes.Count > 200) _recentTakes.RemoveAt(0);
        }

        internal bool RecentlyTaken(string guid, string prefab, Vector3 pos, float now) => RecentlyTaken(guid, prefab, pos, now, out _);

        /// <summary>Did this game take that item from the ground lately (so it must not be made here again)?
        /// By its id; an item taken without an id stands for one item of its kind in that spot only (used up when matched),
        /// so a pile of the same things is not taken away along with the one that was picked up.</summary>
        internal bool RecentlyTaken(string guid, string prefab, Vector3 pos, float now, out bool personal)
        {
            personal = false;
            for (int i = _recentTakes.Count - 1; i >= 0; i--)
            {
                var (r, at, pers) = _recentTakes[i];
                if (now - at > 1800f) break;
                if (!string.IsNullOrEmpty(guid) && r.Guid == guid) { personal = pers; return true; }
            }
            for (int i = _recentTakes.Count - 1; i >= 0; i--)
            {
                var (r, at, pers) = _recentTakes[i];
                if (now - at > 1800f) break;
                if (string.IsNullOrEmpty(r.Guid) && r.Prefab == prefab && Vector3.Distance(r.Pos, pos) < 0.3f) { personal = pers; _recentTakes.RemoveAt(i); return true; }
            }
            return false;
        }

        /// <summary>Any item that goes into the bag from the world (every pick-up path the game has ends here).
        /// 0.14.4: a laid-out bedroll was picked up some other way than the hooked one, so the host kept its copy and the
        /// friend's game was given it again each time it entered the region (eight bedrolls).</summary>
        internal void OnInventoryAdd(GearItem gi)
        {
            if (Applying || !Active || gi == null) return;
            try
            {
                if (gi.m_InPlayerInventory) return;
                var go = gi.gameObject;
                if (go == null || !go.activeInHierarchy) return;
                if (string.IsNullOrEmpty(KnownGuid(go))) return;       // a new item (crafted, harvested): never lay in the world
                try { if (gi.IsInsideContainer()) return; } catch { }  // taken out of a container: the container sync tells
                try { if (go.GetComponentInParent<Container>() != null) return; } catch { }
                if (gi.Pointer == _lastTakePtr && Time.realtimeSinceStartup - _lastTakeAt < 3f) return;
                if (OwnedElsewhere(gi)) return;
                if (CookingOwnsPickup(gi)) return; // (0.15, wp5) see OnLocalPickup
                TakesSeenByInventory++;
                CoopMod.Log($"Took {PrefabName(go)} from the ground (seen as it went into the bag)");
                OnLocalPickup(gi);
            }
            catch (Exception e) { CoopMod.Log("Inventory hook: " + e.Message); }
        }

        /// <summary>The host still lists an item this game took lately: tell it again that it is gone.</summary>
        internal void ResendTake(string scene, string guid, int iid, string prefab, Vector3 pos)
        {
            TakesResent++;
            var r = new ItemRef { Guid = guid, InstanceId = iid, Prefab = prefab, Pos = pos };
            var w = _net.Begin(Msg.ItemRemoved); w.Put(scene); r.Write(w);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// An item is lying in the world (dropped, placed, landed, put back): everybody gets it there. full = it travels as
        /// the game saves it (water left, calories, pages read, rounds, fuel ...); quiet = one more step of a thrown item.
        /// True when it was sent.
        /// </summary>
        internal bool OnLocalDrop(GearItem dropped, bool quiet = false, bool full = true)
        {
            if (Applying || !Active || dropped == null) return false;
            if (OwnedElsewhere(dropped)) return false;
            if (CookingOwnsDrop(dropped)) return false; // (0.15, wp5) food into a pot, food or a pot onto a cooking place: the cooking sync tells those
            var go = dropped.gameObject;
            // (0.15) an item that is being handed over (V) and was put down meanwhile is not shown to anybody until the
            // answer is in: taken -> it never lay there; kept -> it is shown then
            try { if (HandoverSync.Instance != null && HandoverSync.Instance.HoldDrop(dropped)) { if (!quiet) CoopMod.Log($"Dropped {PrefabName(go)} while it is being handed over: shown to the friends only if it stays here"); return false; } } catch { }
            // (0.15) the arrow a bow lets go of is shown where it comes to rest (not at all while it sticks in an animal), never in flight
            if (!quiet && IsArrow(dropped) && BowInHands()) { TrackSilently(dropped, "arrow"); return false; }
            // (0.15) a friend picked it up while this player was placing it: put down here, it simply goes
            if (_takenWhilePlacing.Count > 0 && _takenWhilePlacing.TryGetValue(dropped.Pointer, out var takenAt) && _takenWhilePlacing.Remove(dropped.Pointer) && Time.realtimeSinceStartup - takenAt < 120f)
            {
                string shown = PrefabName(go); try { if (!string.IsNullOrEmpty(dropped.DisplayName)) shown = dropped.DisplayName; } catch { }
                bool was = Applying; Applying = true;
                try { GearManager.DestroyGearObject(dropped); } catch { } finally { Applying = was; }
                CoopMod.Log($"{PrefabName(go)} was taken by a friend while it was being placed here: removed");
                try { HUDMessage.AddMessage(L.T($"{shown}: arkadaşın aldı", $"{shown}: your friend took it"), 4f, true, true); } catch { }
                return false;
            }
            var guid = SharedIdFor(go);
            // dropped again right after it was picked up: the next pick-up of this very item is news again
            if (dropped.Pointer == _lastTakePtr) _lastTakePtr = IntPtr.Zero;
            ForgetMyTake(dropped);
            ClaimCleared(guid);
            DropsSent++;
            NoteLocalDrop(dropped);
            if (!quiet) CoopMod.Log($"Dropped {PrefabName(go)}");
            var w = _net.Begin(Msg.ItemSpawned);
            w.Put(CoopMod.CurrentScene());
            w.Put(guid);
            w.Put(PrefabName(go));
            var p = go.transform.position; var q = go.transform.rotation;
            w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
            w.Put(dropped.CurrentHP);
            w.Put(UnitsOf(dropped));
            byte lit = 0; try { lit = LightSync.LitKind(dropped); } catch { }
            w.Put(lit);
            string lightState = "";
            try
            {
                if (lit == LightSync.Flare) lightState = dropped.m_FlareItem.Serialize() ?? "";
                else if (lit == LightSync.Torch) lightState = dropped.m_TorchItem.Serialize() ?? "";
            }
            catch { }
            w.Put(lightState);
            if (lit != 0 && !quiet) CoopMod.Log($"Dropped a lit {PrefabName(go)} (light {lit})");
            // (0.15) the item as the game saves it; a flying item never (its physics state would make the copy fly on its own)
            string data = full ? FullState(dropped) : "";
            if (data.Length > 0) FullSent++;
            w.Put(data);
            w.Put((byte)0); // flags (1 = replace the copy that is there)
            _net.Send(w, DeliveryMethod.ReliableOrdered);
            if (!quiet || full) { try { SendDroppedCarcass(dropped); } catch { } }
            return true;
        }

        private readonly List<(GearItem Item, float At)> _pendingDrops = new();
        private readonly Dictionary<IntPtr, float> _takenWhilePlacing = new(); // (0.15) items a friend took while they were in the placement view here

        /// <summary>Placed or thrown items: send once they have come to rest.</summary>
        internal void DropLater(GearItem gi, float delay)
        {
            if (Applying || gi == null) return;
            // (0.15) two hooks of one game call (an item made at the feet) announce it once
            foreach (var (item, _) in _pendingDrops) { try { if (item != null && item.Pointer == gi.Pointer) return; } catch { } }
            _pendingDrops.Add((gi, Time.realtimeSinceStartup + delay));
        }

        private sealed class Tracked
        {
            public GearItem Item; public ItemRef Ref; public string Scene, Why; public Vector3 Sent; public float Quiet, Until, Next;
            public bool Silent, Shown, Hidden; public int Dead;
        }
        private readonly List<Tracked> _tracked = new();

        /// <summary>A thrown item: send it right away, then follow it until it comes to rest.</summary>
        internal void Track(GearItem gi)
        {
            if (Applying || gi == null || !Active) return;
            foreach (var t in _tracked) if (t.Item != null && t.Item.Pointer == gi.Pointer) return;
            if (OwnedElsewhere(gi)) return;
            try { if (gi.m_InPlayerInventory) return; } catch { return; } // (0.15) the hand's own item, not the copy that flies
            if (IsArrow(gi)) { TrackSilently(gi, "arrow"); return; }
            // (0.15) shown at once without the full state: the friends' copy is moved along and lands where this one lands
            bool shown = OnLocalDrop(gi, false, false);
            float now = Time.realtimeSinceStartup;
            _tracked.Add(new Tracked { Item = gi, Ref = RefOf(gi), Scene = CoopMod.CurrentScene(), Why = "thrown", Sent = gi.transform.position, Quiet = now, Until = now + 10f, Next = now + 0.15f, Shown = shown });
        }

        /// <summary>(0.15) An arrow, or what the game itself puts into the world (quarters, hide, guts, a broken arrow): shown
        /// once, as the game saves it, where it comes to rest; never while it flies or sticks in a living animal.</summary>
        internal void TrackSilently(GearItem gi, string why)
        {
            if (Applying || gi == null || !Active) return;
            foreach (var t in _tracked) if (t.Item != null && t.Item.Pointer == gi.Pointer) return;
            if (OwnedElsewhere(gi)) return;
            float now = Time.realtimeSinceStartup;
            Vector3 p; try { p = gi.transform.position; } catch { return; }
            _tracked.Add(new Tracked { Item = gi, Ref = RefOf(gi), Scene = CoopMod.CurrentScene(), Why = why, Sent = p, Quiet = now, Until = now + 15f, Next = now + 0.25f, Silent = true });
        }

        /// <summary>(0.15) Stop following an item (it was picked up, removed by a friend, handed over).</summary>
        internal void Untrack(GearItem gi)
        {
            if (gi == null) return;
            for (int i = _tracked.Count - 1; i >= 0; i--) { try { if (_tracked[i].Item != null && _tracked[i].Item.Pointer == gi.Pointer) _tracked.RemoveAt(i); } catch { } }
        }

        /// <summary>(0.15) Is this item followed until it comes to rest (it will be announced then)?</summary>
        internal bool IsTracked(GearItem gi)
        {
            if (gi == null) return false;
            foreach (var t in _tracked) { try { if (t.Item != null && t.Item.Pointer == gi.Pointer) return true; } catch { } }
            return false;
        }

        private void FollowTracked()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                var t = _tracked[i];
                if (now < t.Next) continue;
                t.Next = now + (t.Hidden ? 1f : 0.15f);
                // (0.15) a scene change or a loading screen is not the item's end: following just stops (nothing is said)
                if (t.Scene != CoopMod.CurrentScene()) { _tracked.RemoveAt(i); continue; }
                // the friends were shown this item in the world. If it is not there after all (it broke, it burnt up, it was the
                // copy that stayed in the hand, it went back into the bag) they are told so, instead of keeping a copy nobody
                // else has. Telling twice does no harm: the id is unknown there the second time.
                bool inBag = false;
                try { inBag = t.Item != null && (t.Item.m_InPlayerInventory || InLocalBag(t.Item)); } catch { }
                if (inBag) { if (t.Shown) SendGone(t.Ref, "went back into the bag"); _tracked.RemoveAt(i); continue; }
                bool dead;
                try { dead = t.Item == null || t.Item.gameObject == null; } catch { dead = true; }
                if (dead)
                {
                    // gone for good only when it stays gone and no loading screen explains it
                    if (++t.Dead < 2) continue;
                    if (t.Shown && !WorldSync.Loading()) SendGone(t.Ref, "is gone (it broke or was used up)");
                    _tracked.RemoveAt(i); continue;
                }
                t.Dead = 0;
                Vector3 p; bool active;
                try { active = t.Item.gameObject.activeInHierarchy; p = t.Item.transform.position; }
                catch { _tracked.RemoveAt(i); continue; }
                if (!active)
                {
                    // switched off: put into a container (the container sync tells), about to be destroyed (then the friends are
                    // told, above), or simply far away. Still off when the following ends: it lies there.
                    if (InContainer(t.Item)) { _tracked.RemoveAt(i); continue; }
                    if (now <= t.Until) continue;
                    if (t.Silent && !Embedded(t.Item)) OnLocalDrop(t.Item, true, true);
                    _tracked.RemoveAt(i); continue;
                }
                // (0.15) an arrow sticking in an animal runs away with it or stays in the carcass, where the shooter gets it back
                // when harvesting: a copy for the friends would be a second arrow. Shown only once it comes free.
                if (Embedded(t.Item))
                {
                    if (!t.Hidden)
                    {
                        t.Hidden = true; ArrowsEmbedded++; t.Until = now + 900f;
                        if (t.Shown) { SendGone(t.Ref, "sticks in an animal"); t.Shown = false; }
                        else CoopMod.Log($"{t.Ref.Prefab} sticks in an animal: not shown to the friends (the shooter gets it back when harvesting)");
                    }
                    t.Next = now + 1f;
                    if (now > t.Until) _tracked.RemoveAt(i);
                    continue;
                }
                if (t.Hidden) { t.Hidden = false; t.Sent = p; t.Quiet = now; t.Until = now + 10f; CoopMod.Log($"{t.Ref.Prefab} came free of the animal"); continue; }
                bool moved = (p - t.Sent).sqrMagnitude > 0.0025f;
                if (moved)
                {
                    if (!t.Silent && OnLocalDrop(t.Item, true, false)) t.Shown = true;
                    t.Sent = p; t.Quiet = now;
                    if (now <= t.Until) continue;
                }
                if (now - t.Quiet > 1.5f || now > t.Until)
                {
                    // final resting place (a silent one is shown now, as the game saves it)
                    if (t.Silent) { if (OnLocalDrop(t.Item, true, true)) CoopMod.Log($"{t.Ref.Prefab} ({t.Why}) came to rest: shown to the friends"); }
                    else { OnLocalDrop(t.Item, true, false); CoopMod.Log($"{t.Ref.Prefab} came to rest"); }
                    _tracked.RemoveAt(i);
                }
            }
        }

        // a freshly made flare resets itself on its first frame, so light it a moment later (and check)
        private sealed class Relit { public GearItem Item; public byte Kind; public string State; public float At; public int Tries; }
        private readonly List<Relit> _relights = new();

        internal void RelightSoon(GearItem gi, byte kind, string state)
        {
            if (gi == null) return;
            foreach (var r in _relights) if (r.Item != null && r.Item.Pointer == gi.Pointer) return;
            try { if (LightSync.LitKind(gi) == kind) return; } catch { }
            _relights.Add(new Relit { Item = gi, Kind = kind, State = state, At = Time.realtimeSinceStartup + 0.2f });
        }

        private void DoRelights()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _relights.Count - 1; i >= 0; i--)
            {
                var r = _relights[i];
                if (now < r.At) continue;
                bool done = true;
                try
                {
                    if (r.Item != null && r.Item.gameObject != null && LightSync.LitKind(r.Item) != r.Kind)
                    {
                        Applying = true;
                        try { LightSync.Relight(r.Item, r.Kind, r.State); } finally { Applying = false; }
                        if (LightSync.LitKind(r.Item) != r.Kind && ++r.Tries < 3) { done = false; r.At = now + 0.4f * r.Tries; }
                    }
                }
                catch (Exception e) { CoopMod.Log("Relight: " + e.Message); }
                if (done) _relights.RemoveAt(i);
            }
        }

        private void FlushPendingDrops()
        {
            DoRelights();
            FollowTracked();
            float now = Time.realtimeSinceStartup;
            for (int i = _pendingDrops.Count - 1; i >= 0; i--)
            {
                if (now < _pendingDrops[i].At) continue;
                var gi = _pendingDrops[i].Item;
                _pendingDrops.RemoveAt(i);
                try
                {
                    if (gi == null || gi.gameObject == null || !gi.gameObject.activeInHierarchy) continue;
                    if (gi.m_InPlayerInventory) continue; // (0.15) went into the bag after all
                }
                catch { continue; }
                OnLocalDrop(gi);
            }
        }

        private readonly HashSet<string> _sentInitial = new();

        /// <summary>First time this container is opened here: share what's inside (the loot roll).</summary>
        internal void OnLocalContainerOpened(Container c)
        {
            if (Applying || !Active || c == null) return;
            var key = ContainerKey(c);
            if (!_sentInitial.Add(key)) return;
            string text;
            try { text = c.Serialize(); } catch (Exception e) { CoopMod.Log("Container serialize: " + e.Message); return; }
            if (string.IsNullOrEmpty(text)) return;
            var w = _net.Begin(Msg.ContainerState);
            WriteContainer(w, c);
            w.Put(text);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>(0.15, for wp12's first-search claim) Are this container's contents already known to everybody?</summary>
        internal bool ContainerShared(Container c) { try { return c != null && _sentInitial.Contains(ContainerKey(c)); } catch { return false; } }

        /// <summary>(0.15, for wp12) Send this container's contents now (after the search that won the claim), once.</summary>
        internal void ShareContainerNow(Container c) { try { OnLocalContainerOpened(c); } catch (Exception e) { CoopMod.Log("Container share: " + e.Message); } }

        private static void WriteContainer(NetDataWriter w, Container c)
        {
            w.Put(CoopMod.CurrentScene());
            w.Put(GuidOf(c.gameObject) ?? "");
            var p = c.transform.position; w.Put(p.x); w.Put(p.y); w.Put(p.z);
        }

        internal static Container FindContainer(string guid, Vector3 pos)
        {
            Container c = null;
            if (!string.IsNullOrEmpty(guid))
            {
                try { var go = PdidTable.GetGameObject(guid); if (go != null) c = go.GetComponent<Container>(); } catch { }
            }
            if (c == null)
            {
                float best = 0.6f;
                foreach (var cand in UnityEngine.Object.FindObjectsOfType<Container>())
                {
                    float d = Vector3.Distance(cand.transform.position, pos);
                    if (d < best) { best = d; c = cand; }
                }
            }
            if (c != null && c.m_NotPopulated)
            {
                try { c.InstantiateContents(); } catch (Exception e) { CoopMod.Log("InstantiateContents: " + e.Message); }
            }
            return c;
        }

        private static string ContainerKey(Container c)
        {
            var g = GuidOf(c.gameObject);
            if (!string.IsNullOrEmpty(g)) return g;
            var p = c.transform.position;
            return $"{p.x:0.0},{p.y:0.0},{p.z:0.0}";
        }

        // ---------------- remote events ----------------
        private void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.ItemRemoved && msg != Msg.ItemSpawned && msg != Msg.ContainerState
                && msg != Msg.ContainerItemAdded && msg != Msg.ContainerItemRemoved && msg != Msg.FireState
                && msg != Msg.CarcassState && msg != Msg.CarcassGone && msg != Msg.CarcassRequest) return;
            if (msg == Msg.CarcassRequest) { if (_net.Mode == NetMode.Host && _worldShared()) { try { AnswerCarcassRequest(r); } catch (Exception e) { CoopMod.Log("Carcass request: " + e.Message); } } return; }
            if (!_worldShared()) return;

            // (0.15) the host decides who got an item two players reached for at the same moment: the second one is told to
            // give it back, and nobody else hears of that second pick-up (reads ahead in the message and puts it back)
            if (_net.Mode == NetMode.Host)
            {
                bool pass = true;
                try { pass = HostAllows(from, r, msg); } catch (Exception e) { if (_saidGuard.Add("allow")) CoopMod.Log("Item guard (host): " + e.Message + " (said once)"); }
                if (!pass) return;
            }

            // host relays everything to the other clients first (raw copy of the payload)
            if (_net.Mode == NetMode.Host)
            {
                var relay = _net.Begin(msg);
                relay.Put(r.RawData, r.Position, r.AvailableBytes);
                _net.Send(relay, DeliveryMethod.ReliableOrdered, from);
            }
            // a region copy that already contains this change was loaded meanwhile (scene hand-over): passing it on was all
            if (Network.RelayOnly) return;

            Op op = msg switch
            {
                Msg.ItemRemoved => RemoveOp.Read(r),
                Msg.ItemSpawned => SpawnOp.Read(r),
                Msg.ContainerState => ContainerOp.Read(r),
                Msg.FireState => FireOp.Read(r),
                Msg.CarcassState => CarcassOp.Read(r, false),
                Msg.CarcassGone => CarcassOp.Read(r, true),
                _ => ContainerItemOp.Read(r, msg == Msg.ContainerItemAdded),
            };
            // (0.15) a friend's change to a container this game watches: this game's own change to it since the last look goes
            // out first (otherwise the friend's change would be taken for ours, or ours be lost under it)
            if (op is ContainerItemOp cio && WorldSync.InGame() && cio.Scene == CoopMod.CurrentScene() && _appliedScene == cio.Scene && Time.realtimeSinceStartup >= _sceneReadyAt)
            {
                try { PreDiff(cio.Guid, cio.Pos); } catch (Exception e) { if (_saidGuard.Add("prediff")) CoopMod.Log("Container check before a friend's change: " + e.Message + " (said once)"); }
            }
            Enqueue(op);
        }

        /// <summary>Scene hand-over: a full copy of this region is about to be loaded, so changes waiting for it are already in it.</summary>
        internal int DropQueued(string scene)
        {
            if (scene == null || !_queued.TryGetValue(scene, out var list)) return 0;
            int n = list.Count; list.Clear();
            return n;
        }

        private void Enqueue(Op op)
        {
            if (WorldSync.InGame() && op.Scene == CoopMod.CurrentScene() && Time.realtimeSinceStartup >= _sceneReadyAt && _appliedScene == op.Scene)
            {
                SafeApply(op);
                return;
            }
            if (!_queued.TryGetValue(op.Scene ?? "", out var list)) _queued[op.Scene ?? ""] = list = new List<Op>();
            list.Add(op);
        }

        private static void SafeApply(Op op)
        {
            Applying = true;
            try { op.Apply(); }
            catch (Exception e) { CoopMod.Log($"Apply {op.GetType().Name} failed: {e.Message}"); }
            finally { Applying = false; }
        }

        // ---------------- container watcher ----------------
        // The game moves items in and out of containers through internal calls that Harmony can't see,
        // so we watch the open container window and compare its contents.
        private static bool _loggedTakeError, _loggedDiffError, _loggedCarcassError;
        private struct Snap { public int Iid; public string Prefab; public float Hp; public int Units; public GearItem Item; }
        private Panel_Container _panel;
        private float _nextPoll, _nextPanelSearch;
        private bool _wasOpen, _loggedInactive;

        private static List<Snap> Take(Container c)
        {
            var list = new List<Snap>();
            // items the game has already created
            var inst = new Il2CppSystem.Collections.Generic.List<GearItem>();
            c.GetItems(inst);
            for (int i = 0; i < inst.Count; i++)
            {
                var g = inst[i];
                if (g == null) continue;
                list.Add(new Snap { Iid = g.m_InstanceID, Prefab = PrefabName(g.gameObject), Hp = g.CurrentHP, Units = UnitsOf(g), Item = g });
            }
            // entries known only by name (not created yet) — GetItems() leaves these out
            try
            {
                var items = c.m_Items;
                for (int i = 0; items != null && i < items.Count; i++)
                {
                    var e = items[i];
                    if (e.m_GearItem == null && !string.IsNullOrEmpty(e.m_GearItemName))
                        list.Add(new Snap { Iid = 0, Prefab = PrefabName2(e.m_GearItemName), Hp = 100f, Units = 1 });
                }
            }
            catch (Exception ex) { if (!_loggedTakeError) { _loggedTakeError = true; CoopMod.Log("Reading container entries: " + ex.Message); } }
            return list;
        }

        // Every container near the player is compared with its last known contents, whether it is
        // changed through the container window, the search-and-take screen, or anything else.
        private readonly Dictionary<IntPtr, List<Snap>> _known = new();
        private readonly HashSet<IntPtr> _seenUnsearched = new();
        private readonly Dictionary<IntPtr, float> _searchedAt = new();
        private Container[] _all;
        private float _nextList;

        private void ResetContainers() { _known.Clear(); _seenUnsearched.Clear(); _searchedAt.Clear(); _all = null; _nextList = 0f; }

        /// <summary>After a remote change to a container, don't report it back as ours, and refresh the window.</summary>
        internal void ResnapIfWatched(Container c)
        {
            if (c == null) return;
            try { if (c.m_Inspected) _known[c.Pointer] = Take(c); } catch { }
            try { if (_panel != null && _panel.IsEnabled() && _panel.m_Container != null && _panel.m_Container.Pointer == c.Pointer) _panel.ForceRefresh(); }
            catch (Exception e) { CoopMod.Log("Container refresh: " + e.Message); }
        }

        private static string Names(List<Snap> l)
        {
            string names = "";
            foreach (var sn in l) names += sn.Prefab + (sn.Iid == 0 ? "(?)" : "") + (sn.Units != 1 ? "x" + sn.Units : "") + " ";
            return names;
        }

        private void WatchContainers()
        {
            float now = Time.realtimeSinceStartup;
            if (_panel == null && now >= _nextPanelSearch)
            {
                _nextPanelSearch = now + 1f;
                try { _panel = InterfaceManager.GetPanel<Panel_Container>(); } catch (Exception e) { CoopMod.Log("Container panel: " + e.Message); }
            }
            Container open = null;
            try { if (_panel != null && _panel.IsEnabled()) open = _panel.m_Container; } catch { _panel = null; }
            bool isOpen = open != null;
            if (isOpen != _wasOpen) { _wasOpen = isOpen; CoopMod.Log(isOpen ? $"Container window opened: {PrefabName(open.gameObject)}" : "Container window closed"); }

            if (now < _nextPoll) return;
            _nextPoll = now + 0.25f;
            if (_all == null || now >= _nextList)
            {
                _nextList = now + 5f;
                try { _all = UnityEngine.Object.FindObjectsOfType<Container>(); } catch (Exception e) { CoopMod.Log("Container list: " + e.Message); }
            }
            var pt = GameManager.GetPlayerTransform();
            if (pt == null) return;
            var me = pt.position;
            if (open != null) Check(open, now);
            if (_all == null) return;
            foreach (var c in _all)
            {
                if (c == null || (open != null && c.Pointer == open.Pointer)) continue;
                Vector3 cp;
                try { cp = c.transform.position; } catch { continue; }
                if ((cp - me).sqrMagnitude > 25f) continue; // 5 m
                Check(c, now);
            }
        }

        private void Check(Container c, float now)
        {
            var ptr = c.Pointer;
            bool search, insp;
            try { search = c.m_SearchInProgress; insp = c.m_Inspected; } catch { return; }
            if (!insp)
            {
                // right after loading, containers briefly look unsearched before the save is restored
                if (_appliedScene == CoopMod.CurrentScene() && now >= _sceneReadyAt) _seenUnsearched.Add(ptr);
                return;
            }
            if (search) return;
            if (!_known.TryGetValue(ptr, out var old))
            {
                if (_seenUnsearched.Contains(ptr))
                {
                    // searched here just now: let the found items settle, then share the result
                    if (!_searchedAt.TryGetValue(ptr, out var t)) { _searchedAt[ptr] = now; CoopMod.Log($"Searched {PrefabName(c.gameObject)} here"); return; }
                    if (now - t < 1f) return;
                }
                var first = Take(c);
                _known[ptr] = first;
                CoopMod.Log($"Watching {PrefabName(c.gameObject)}: {Names(first)}");
                OnLocalContainerOpened(c);
                return;
            }
            _known[ptr] = Diff(c, old);
        }

        private List<Snap> Diff(Container c, List<Snap> _snap)
        {
            List<Snap> cur;
            try { cur = Take(c); }
            catch (Exception ex) { if (!_loggedDiffError) { _loggedDiffError = true; CoopMod.Log("Container diff: " + ex); } return _snap; }
            var prefabs = new HashSet<string>();
            foreach (var o in _snap) prefabs.Add(o.Prefab);
            foreach (var n in cur) prefabs.Add(n.Prefab);
            foreach (var p in prefabs)
            {
                var olds = _snap.FindAll(x => x.Prefab == p);
                var news = cur.FindAll(x => x.Prefab == p);
                int oldUnits = 0, newUnits = 0;
                foreach (var x in olds) oldUnits += x.Units;
                foreach (var x in news) newUnits += x.Units;
                if (olds.Count == news.Count && oldUnits == newUnits) continue;
                if (news.Count < olds.Count)
                {
                    // removed: prefer reporting the ones that no longer exist by id
                    var gone = olds.FindAll(o => o.Iid == 0 || !news.Exists(n => n.Iid == o.Iid));
                    for (int k = 0; k < olds.Count - news.Count; k++) SendContainerItem(c, k < gone.Count ? gone[k] : olds[k], false);
                }
                else if (news.Count > olds.Count)
                {
                    var added = news.FindAll(n => n.Iid == 0 || !olds.Exists(o => o.Iid == n.Iid));
                    for (int k = 0; k < news.Count - olds.Count; k++) SendContainerItem(c, k < added.Count ? added[k] : news[k], true);
                }
                else
                {
                    // same count, different amount (part of a stack taken): replace one entry
                    for (int k = 0; k < news.Count; k++)
                    {
                        var o = olds.Find(x => x.Iid == news[k].Iid && x.Iid != 0);
                        if (o.Prefab != null && o.Units != news[k].Units) { SendContainerItem(c, o, false, partOfStack: true); SendContainerItem(c, news[k], true); break; }
                    }
                }
            }
            return cur;
        }

        private void SendContainerItem(Container c, Snap it, bool added, bool partOfStack = false)
        {
            if (Applying || !Active) return;
            var w = _net.Begin(added ? Msg.ContainerItemAdded : Msg.ContainerItemRemoved);
            CoopMod.Log($"Container {(added ? "+" : "-")} {it.Prefab} x{it.Units} @ {PrefabName(c.gameObject)}");
            WriteContainer(w, c);
            w.Put(it.Prefab); w.Put(it.Iid); w.Put(it.Hp); w.Put(it.Units);
            if (added)
            {
                // (0.15) what was put in travels as the game saves it (a bottle's water, a book's pages, a gun's rounds)
                string data = "";
                try { if (it.Item != null) data = FullState(it.Item); } catch { }
                w.Put(data);
            }
            else
            {
                // (0.15) 1 = only part of a stack was taken (the rest follows as an "added"): not a race the host settles
                w.Put(partOfStack ? (byte)1 : (byte)0);
                if (!partOfStack) { try { NoteBoxTake(c, it); } catch { } }
            }
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        public void Update()
        {
            if (!WorldSync.InGame()) { _appliedScene = null; _groundScene = null; return; }
            var scene = CoopMod.CurrentScene();
            if (scene != _appliedScene)
            {
                // new scene: give the game a few seconds to restore its own objects first
                _appliedScene = scene;
                ResetContainers(); ResetFires(); ResetCarcasses(); _groundScene = null;
                ResetGuardForScene();
                _sceneReadyAt = Time.realtimeSinceStartup + 4f;
                return;
            }
            // what friends changed here while we were elsewhere comes first, so the watchers below
            // never report our stale copy of something as news
            if (Time.realtimeSinceStartup >= _sceneReadyAt && scene != null && _queued.TryGetValue(scene, out var list) && list.Count > 0)
            {
                CoopMod.Log($"Applying {list.Count} queued change(s) for {scene}");
                foreach (var op in list) SafeApply(op);
                list.Clear();
            }
            if (Active)
            {
                _loggedInactive = false;
                try { WatchContainers(); } catch (Exception e) { CoopMod.Log("Container watch: " + e); }
                try { FlushPendingDrops(); } catch (Exception e) { CoopMod.Log("Pending drops: " + e.Message); }
                try { WatchCarcasses(); DoCarcassRetries(); } catch (Exception e) { if (!_loggedCarcassError) { _loggedCarcassError = true; CoopMod.Log("Carcass watch: " + e); } }
                try { WatchFires(); } catch (Exception e) { if (!_loggedFireError) { _loggedFireError = true; CoopMod.Log("Fire watch: " + e); } }
                try { TickGround(scene, Time.realtimeSinceStartup); } catch (Exception e) { CoopMod.Log("Ground items: " + e.Message); }
                try { TickGuard(Time.realtimeSinceStartup); } catch (Exception e) { if (_saidGuard.Add("tick")) CoopMod.Log("Item guard: " + e + " (said once)"); }
            }
            else if (_net.Mode != NetMode.Off && !_loggedInactive)
            {
                _loggedInactive = true;
                CoopMod.Log($"Item sync is OFF here (connected {_net.IsConnected}, shared world {_worldShared()})");
            }
        }

        // ---------------- operations ----------------
        private sealed class RemoveOp : Op
        {
            public ItemRef Ref; public byte Kind;
            public static RemoveOp Read(NetDataReader r)
            {
                var op = new RemoveOp { Scene = r.GetString(), Ref = ItemRef.Read(r) };
                if (r.AvailableBytes >= 1) op.Kind = r.GetByte();
                return op;
            }
            public override void Apply()
            {
                var me = Instance;
                bool knownGone = me.GoneLately(Ref.Guid);
                var gi = Find(Ref);
                me.NoteGone(Ref.Guid);
                if (gi == null) { if (!knownGone) CoopMod.Log($"Remove: {Ref.Prefab} not found"); return; }
                // (0.15) a note, a postcard, a recipe card: every player reads his own. A friend taking his does not take this
                // game's copy away; this player takes it himself (the friends keep theirs then).
                if (Kind == RemovedPersonal && IsPersonal(gi)) { me.PersonalKept++; CoopMod.Log($"Remove: {Ref.Prefab} is a collectible: it stays here until this player takes it"); return; }
                if (OwnedElsewhere(gi) || CookingOwnsLoose(gi)) { CoopMod.Log($"Remove: {Ref.Prefab} belongs to another module's sync here: left to it"); return; }
                // (0.15) never out of the hands of the local player: an item being looked at (the inspect view) that a friend got
                // first is taken away by the host's "give it back", which knows who was first
                try { var pm = GameManager.GetPlayerManagerComponent(); if (pm != null && pm.IsInspectModeActive()) { var ins = pm.GearItemBeingInspected(); if (ins != null && ins.Pointer == gi.Pointer) { CoopMod.Log($"Remove: {Ref.Prefab} is being looked at here: left to the host's decision"); return; } } } catch { }
                // (and never from under the placement view: the game would lose the object it is placing)
                try
                {
                    var pm = GameManager.GetPlayerManagerComponent();
                    if (pm != null && pm.IsInPlacementMode())
                    {
                        var pl = pm.m_ObjectToPlaceGearItem;
                        if (pl != null && pl.Pointer == gi.Pointer)
                        {
                            // the friend took it first: it goes the moment it is put down here (OnLocalDrop)
                            me._takenWhilePlacing[gi.Pointer] = Time.realtimeSinceStartup;
                            CoopMod.Log($"Remove: {Ref.Prefab} is being placed here: it goes once it is put down");
                            return;
                        }
                    }
                }
                catch { }
                me._lastRemoteRemoval = Time.realtimeSinceStartup;
                me.Untrack(gi);
                GearManager.DestroyGearObject(gi);
                me.RemovedHere++;
            }
        }

        private sealed class SpawnOp : Op
        {
            public string Guid, Prefab; public Vector3 Pos; public Quaternion Rot; public float Hp; public int Units; public byte Lit; public string LightState;
            public string Data = ""; public byte Flags; // (0.15) the item as the game saves it; flags: 1 = make it again from that, even if it is here
            public static SpawnOp Read(NetDataReader r)
            {
                var op = new SpawnOp
                {
                    Scene = r.GetString(), Guid = r.GetString(), Prefab = r.GetString(),
                    Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Hp = r.GetFloat(), Units = r.GetInt(),
                    Lit = r.AvailableBytes > 0 ? r.GetByte() : (byte)0,
                    LightState = r.AvailableBytes > 0 ? r.GetString() : "",
                };
                if (r.AvailableBytes >= 2) op.Data = r.GetString() ?? "";
                if (r.AvailableBytes >= 1) op.Flags = r.GetByte();
                return op;
            }
            public override void Apply()
            {
                var me = Instance;
                bool replace = (Flags & 1) != 0 && !string.IsNullOrEmpty(Data);
                if (!string.IsNullOrEmpty(Guid))
                {
                    GearItem hg = null;
                    try { var here = PdidTable.GetGameObject(Guid); if (here != null) hg = here.GetComponent<GearItem>(); } catch { }
                    if (hg == null) hg = me.MadeHere(Guid);
                    if (hg != null && InLocalBag(hg))
                    {
                        // (0.15) the id belongs to something in this player's bag. The bag is never touched from here. Lost the race
                        // for it (the host's "give it back" is waiting): the world copy is made beside it. Otherwise this game
                        // believes it has the item, so no second one is made (the host's claims keep the two apart).
                        if (!me.DenialWaiting(Guid)) { me.SpawnsHeldBack++; CoopMod.Log($"Spawn: {Prefab} with that id is in the bag here: not made a second time"); return; }
                        hg = null;
                    }
                    else if (hg != null && InContainer(hg)) hg = null; // a stale copy in a container is not the one lying out here
                    if (hg != null && replace)
                    {
                        // the host's copy in full replaces the plain one made from its ground list
                        try { me.Untrack(hg); GearManager.DestroyGearObject(hg); } catch { }
                        me.ForgetMade(Guid);
                        hg = null;
                    }
                    if (hg != null)
                    {
                        // already here (e.g. it was placed again somewhere else): just move it
                        hg.transform.position = Pos;
                        hg.transform.rotation = Rot;
                        me.NoteMade(Guid, hg);
                        if (Lit != 0) me.RelightSoon(hg, Lit, LightState);
                        return;
                    }
                    // (0.15) the same thing lies on that very spot here without an id (this game loaded it from a copy that was
                    // written before it got one): that IS the item, not a second one
                    var twin = replace ? null : me.TwinWithoutId(Prefab, Pos, Units);
                    if (twin != null)
                    {
                        try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(twin.gameObject, Guid); } catch { }
                        me.NoteMade(Guid, twin);
                        me.Adopted++;
                        CoopMod.Log($"Got dropped {Prefab}: the one already lying there was given its id (no second one made)");
                        if (Lit != 0) me.RelightSoon(twin, Lit, LightState);
                        return;
                    }
                }
                GearItem gi = null;
                if (!string.IsNullOrEmpty(Data))
                {
                    try { gi = GameCompat.InstantiateAndDeserializeGearItem(Prefab, Data); }
                    catch (Exception e) { if (me._saidGuard.Add("full:" + Prefab)) CoopMod.Log($"Spawn: {Prefab} could not be built from its full state ({e.Message}): built from condition and amount (said once per kind)"); }
                    bool bad = false;
                    try { bad = gi != null && (gi.m_InPlayerInventory || gi.gameObject == null); } catch { bad = true; }
                    if (bad) { try { GearManager.DestroyGearObject(gi); } catch { } gi = null; }
                    if (gi != null) me.MadeFull++;
                }
                if (gi == null)
                {
                    gi = GearItem.InstantiateGearItem(Prefab);
                    if (gi == null) { CoopMod.Log($"Spawn: unknown prefab {Prefab}"); return; }
                    try { gi.CurrentHP = Hp; } catch { }
                    try { var st = gi.GetStackableItem(); if (st != null && Units > 0) st.m_Units = Units; } catch { }
                    me.MadePlain++;
                }
                var go = gi.gameObject;
                go.transform.position = Pos;
                go.transform.rotation = Rot;
                if (!string.IsNullOrEmpty(Guid))
                {
                    try { if (GuidOf(go) != Guid) ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, Guid); } catch (Exception e) { CoopMod.Log("Spawn guid: " + e.Message); }
                    me.NoteMade(Guid, gi);
                }
                go.SetActive(true);
                CoopMod.Log($"Got dropped {Prefab}" + (replace ? " (the host's copy in full)" : ""));
                if (Lit != 0) me.RelightSoon(gi, Lit, LightState);
            }
        }

        private sealed class ContainerOp : Op
        {
            public string Guid, Text; public Vector3 Pos;
            public static ContainerOp Read(NetDataReader r) => new()
            {
                Scene = r.GetString(), Guid = r.GetString(),
                Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                Text = r.GetString(),
            };
            public override void Apply()
            {
                var c = FindContainer(Guid, Pos);
                if (c == null) { CoopMod.Log("Container not found at " + Pos); return; }
                Instance._sentInitial.Add(ContainerKey(c)); // its contents are now known on both sides
                if (c.m_Inspected) return; // already searched here: later changes arrive item by item
                var items = new Il2CppSystem.Collections.Generic.List<GearItem>();
                c.GetItems(items);
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    var gi = items[i];
                    c.RemoveGear(gi, false);
                    GearManager.DestroyGearObject(gi);
                }
                Compat.ClearGearToInstantiate(c);
                c.Deserialize(Text, new Il2CppSystem.Collections.Generic.List<GearItem>());
                Instance.ResnapIfWatched(c);
            }
        }

        private sealed class ContainerItemOp : Op
        {
            public bool Added; public string Guid, Prefab; public Vector3 Pos; public int Iid, Units; public float Hp;
            public string Data = ""; // (0.15) an added item as the game saves it
            public static ContainerItemOp Read(NetDataReader r, bool added)
            {
                var op = new ContainerItemOp
                {
                    Added = added, Scene = r.GetString(), Guid = r.GetString(),
                    Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Prefab = r.GetString(), Iid = r.GetInt(), Hp = r.GetFloat(), Units = r.GetInt(),
                };
                if (added && r.AvailableBytes >= 2) op.Data = r.GetString() ?? "";
                return op;
            }
            public override void Apply()
            {
                var c = FindContainer(Guid, Pos);
                CoopMod.Log($"Got container {(Added ? "+" : "-")} {Prefab} x{Units}" + (c == null ? " (container not found)" : ""));
                if (c == null) return;
                if (Added)
                {
                    GearItem gi = null;
                    if (!string.IsNullOrEmpty(Data))
                    {
                        try { gi = GameCompat.InstantiateAndDeserializeGearItem(Prefab, Data); }
                        catch (Exception e) { if (Instance._saidGuard.Add("cfull:" + Prefab)) CoopMod.Log($"Container add: {Prefab} could not be built from its full state ({e.Message}): built from condition and amount (said once per kind)"); }
                        bool bad = false;
                        try { bad = gi != null && gi.m_InPlayerInventory; } catch { bad = true; }
                        if (bad) { try { GearManager.DestroyGearObject(gi); } catch { } gi = null; }
                    }
                    if (gi == null)
                    {
                        gi = GearItem.InstantiateGearItem(Prefab);
                        if (gi == null) { CoopMod.Log("Container add: unknown prefab " + Prefab); return; }
                        try { gi.CurrentHP = Hp; } catch { }
                    }
                    try { var st = gi.GetStackableItem(); if (st != null && Units > 0) st.m_Units = Units; } catch { }
                    c.AddGear(gi);
                    Instance.ResnapIfWatched(c);
                    return;
                }
                try { c.InstantiateContents(); } catch { }
                var items = new Il2CppSystem.Collections.Generic.List<GearItem>();
                c.GetItems(items);
                GearItem match = null;
                for (int i = 0; i < items.Count && match == null; i++)
                    if (items[i] != null && items[i].m_InstanceID == Iid && PrefabName(items[i].gameObject) == Prefab) match = items[i];
                // no id match (items a friend put in get a new id here): the same kind with the same amount, else any of that kind
                for (int i = 0; i < items.Count && match == null; i++)
                    if (items[i] != null && PrefabName(items[i].gameObject) == Prefab && UnitsOf(items[i]) == Units) match = items[i];
                for (int i = 0; i < items.Count && match == null; i++)
                    if (items[i] != null && PrefabName(items[i].gameObject) == Prefab) match = items[i];
                if (match == null) { CoopMod.Log($"Container remove: {Prefab} not in container"); return; }
                c.RemoveGear(match, false);
                GearManager.DestroyGearObject(match);
                Instance.ResnapIfWatched(c);
            }
        }
    }

    // ---------------- Harmony patches ----------------
    // (old attribute patches, kept as they are: they exist on both game versions. New hooks are applied by hand in ItemGuard.cs.)
    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.ProcessPickupItemInteraction))]
    internal static class PickupPatch
    {
        private static void Prefix(GearItem item)
        {
            if (ItemSync.Instance == null || CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { ItemSync.Instance?.OnLocalPickup(item); } catch (Exception e) { CoopMod.Log("Pickup hook: " + e.Message); }
        }
    }

    // every way into the bag (picking up from the ground, from the inspect screen, a laid-out bedroll...) ends in AddGear
    [HarmonyPatch(typeof(Inventory), nameof(Inventory.AddGear), new[] { typeof(GearItem), typeof(bool) })]
    internal static class InventoryAddPatch
    {
        private static void Prefix(GearItem gi)
        {
            if (ItemSync.Instance == null || CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { ItemSync.Instance?.OnInventoryAdd(gi); } catch { }
        }
    }

    // placing an item with the placement view (from the bag or moving one on the ground)
    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.PlaceMeshInWorld))]
    internal static class PlacePatch
    {
        private static void Prefix(PlayerManager __instance, out GearItem __state)
        {
            __state = null;
            if (CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { __state = __instance.m_ObjectToPlaceGearItem; } catch { }
        }
        private static void Postfix(GearItem __state)
        {
            try { if (__state != null) { CoopMod.Log($"Placed {ItemSync.PrefabName(__state.gameObject)}"); ItemSync.Instance?.DropLater(__state, 0.3f); } }
            catch (Exception e) { CoopMod.Log("Place hook: " + e.Message); }
        }
    }

    // thrown flares, stones, etc.: the game makes a copy that flies off; send it once it has landed
    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.InstantiateCopyOfThrownObject))]
    internal static class ThrowPatch
    {
        private static void Postfix(GearItem __result)
        {
            if (CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { if (__result != null) { CoopMod.Log($"Threw {ItemSync.PrefabName(__result.gameObject)}"); ItemSync.Instance?.Track(__result); } }
            catch (Exception e) { CoopMod.Log("Throw hook: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.Throw))]
    internal static class ThrowStartPatch
    {
        private static void Prefix(GearItem gi)
        {
            if (CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { if (gi != null) CoopMod.Log($"Throwing {ItemSync.PrefabName(gi.gameObject)}"); } catch { }
        }
    }

    // the moment the item leaves the hand
    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.ReleaseThrownObject))]
    internal static class ThrowReleasePatch
    {
        private static void Postfix(PlayerManager __instance)
        {
            if (CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try
            {
                var gi = __instance.m_ThrownItem;
                CoopMod.Log($"Released thrown item: {(gi != null ? ItemSync.PrefabName(gi.gameObject) : "none")}");
                if (gi != null) ItemSync.Instance?.Track(gi);
            }
            catch (Exception e) { CoopMod.Log("Throw release hook: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(GearItem), nameof(GearItem.Drop))]
    internal static class DropPatch
    {
        private static void Postfix(GearItem __result)
        {
            if (CoopMod.Instance?.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off) return;
            try { ItemSync.Instance?.OnLocalDrop(__result); } catch (Exception e) { CoopMod.Log("Drop hook: " + e.Message); }
        }
    }

}
