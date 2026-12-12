using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using Il2CppTLD.PDID;
using Il2CppTLD.Placement;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Safehouse customisation in the shared world (0.15, wp18): furniture and decorations that one player moves,
    /// stows in the bag, places, destroys, takes out of a box, or junk that one player clears, change the same way for
    /// every friend standing in that place. Two players cannot hold the same piece at once (the host decides).
    ///
    /// How the game does it (both 2.55 and 2.60, same members): every movable thing has a Placeable (guid = the object's
    /// own PDID guid, an addressable to rebuild it from); PlaceableManager keeps guid -> state (Active, Removed, OnPlayer,
    /// Inactive) and writes it into the region's save (m_PlacementListSerialized, with m_DecorationItemData for what stands
    /// on what, m_BrokenDecorationSaveData, m_JunkManagedSerialized). Region hand-over therefore carries the result to a
    /// player who arrives later; this module does the LIVE part, while two players are in the same place.
    ///
    /// Detecting is done twice on purpose: the game's own moments (SafehouseManager.Play*Audio, Inventory/Container
    /// Add/RemoveDecoration, JunkManager.ClearJunk) start a short look at that object, and while the local player is in
    /// customise mode the whole place is compared with what the friends were last told once a second. So whatever the
    /// game does (a vase that falls off a destroyed table, a whole stack moved at once) the friends get the end result,
    /// even where a hook name means something else than it seems. An object that is merely switched off (the game hides
    /// rooms you cannot see) is never taken for "gone": only the bag, Removed or a destroyed object count.
    /// Loose items lying on a moved piece of furniture move with it (Msg.DecorGear), since the item sync never sees that.
    /// Nothing here runs outside a shared world; every game call is guarded and a failure is said once and counted.
    /// </summary>
    internal static partial class DecorSync
    {
        // ops on the wire (Msg.DecorOp): part of the protocol, only add new ones at the end
        internal const byte OpPlaced = 1, OpGone = 2, OpDestroyed = 3, OpIntoBox = 4, OpOutOfBox = 5, OpJunk = 6, OpRepaired = 7;
        // claim kinds (Msg.DecorClaim)
        private const byte ClAsk = 1, ClRelease = 2, ClHeld = 3, ClFree = 4, ClDenied = 5;

        private const float ClaimTtl = 30f;        // host: a claim not refreshed for this long is free again
        private const float ClaimRefresh = 10f;    // holder: ask again this often while still holding
        private const float RecentKeep = 90f;      // a friend's change is applied again on arriving within this time (loading race)
        private const float SoundRange = 35f;      // a friend's decoration sounds are played within this distance
        private const float BoxReach = 6f;         // a container change counts as the player's own only this close
        private const float MovedMetres = 0.02f, MovedDegrees = 1.5f;

        internal static bool Applying;             // true while this module changes the world because of a friend's message
        private static CoopMod _mod;
        private static Network Net => _mod.Net;
        private static readonly HashSet<string> _said = new();

        // ---- counters for the state dump ----
        internal static int Sent, Received, Applied, Created, CreateFailed, Hidden, Removed, NotFound, Deferred, Conflicts,
            GearSent, GearMoved, BoxOps, JunkOps, Repairs, DropsBlocked, Errors, HooksOk, HooksAll,
            ClaimsAsked, ClaimsGranted, ClaimsDenied, Cancelled;
        internal static string Last = "-", LastError = "-";

        // =====================================================================================================
        // one change as sent, relayed and kept for a little while (for a friend still loading that place)
        // =====================================================================================================
        private sealed class Op
        {
            public byte Actor; public string Scene = ""; public byte Kind;
            public string Guid = "", Name = "", Addr = "", Parent = "", Box = "";
            public Vector3 From, Pos, Scale = Vector3.one, BoxPos;
            public Quaternion Rot = Quaternion.identity;
            public float At;

            public void Write(NetDataWriter w)
            {
                w.Put(Actor); w.Put(Scene ?? ""); w.Put(Kind);
                w.Put(Guid ?? ""); w.Put(Name ?? ""); w.Put(Addr ?? "");
                PutV(w, From); PutV(w, Pos);
                w.Put(Rot.x); w.Put(Rot.y); w.Put(Rot.z); w.Put(Rot.w);
                PutV(w, Scale);
                w.Put(Parent ?? ""); w.Put(Box ?? ""); PutV(w, BoxPos);
                // new fields go at the end: an older reader stops before them
            }

            public static Op Read(NetDataReader r)
            {
                var o = new Op { Actor = r.GetByte(), Scene = r.GetString(), Kind = r.GetByte(), Guid = r.GetString(), Name = r.GetString(), Addr = r.GetString() };
                o.From = GetV(r); o.Pos = GetV(r);
                o.Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                o.Scale = GetV(r);
                o.Parent = r.GetString(); o.Box = r.GetString(); o.BoxPos = GetV(r);
                return o;
            }

            public override string ToString() => $"{KindName(Kind)} {ShortName(Name)} {Short(Guid)} by {Actor} in {Scene}";
        }

        private static void PutV(NetDataWriter w, Vector3 v) { w.Put(v.x); w.Put(v.y); w.Put(v.z); }
        private static Vector3 GetV(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat());

        internal static string KindName(byte k) => k switch
        {
            OpPlaced => "placed", OpGone => "into-bag", OpDestroyed => "destroyed", OpIntoBox => "into-box", OpOutOfBox => "out-of-box",
            OpJunk => "junk-cleared", OpRepaired => "repaired", _ => "op" + k,
        };
        private static string Short(string guid) => string.IsNullOrEmpty(guid) ? "-" : (guid.Length > 8 ? guid.Substring(0, 8) : guid);
        private static string ShortName(string n) => string.IsNullOrEmpty(n) ? "?" : ItemSync.PrefabName2(n);

        // =====================================================================================================
        // install
        // =====================================================================================================
        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += OnRemoteLeft;
            mod.Net.OnStopped += OnStopped;
            CoopEvents.PlayerInWorld += OnPlayerInWorld;
            ApplyPatches(mod.HarmonyInstance);
            CoopMod.AddTick("Decor", Tick);
            RegisterCommands();
            TestHarness.AddState("decor", StateLine);
            FeedAudit();
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Decor: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        private static void SayOnce(string key, string line) { if (_said.Add(key)) CoopMod.Log("Decor: " + line); }

        /// <summary>A shared world is being played right now (rule 4: nothing in the world changes otherwise).</summary>
        private static bool Shared()
        {
            try { return _mod != null && _mod.Net.Mode != NetMode.Off && _mod.Net.IsConnected && _mod.Items != null && _mod.Items.SharedWorld; }
            catch { return false; }
        }

        internal static string NameOf(byte id)
        {
            try { if (_mod.Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name; } catch { }
            return L.T("Oyuncu ", "Player ") + id;
        }

        // =====================================================================================================
        // identity: the Placeable's guid (the same as the object's PDID guid in the saves), else the PDID guid
        // =====================================================================================================
        internal static Placeable PlaceableOf(Component c)
        {
            if (c == null) return null;
            try { var p = c.GetComponent<Placeable>(); if (p != null) return p; } catch { }
            // a root above that saves this piece, but never another piece's own (a vase must not take the table's guid)
            try { var pp = c.GetComponentInParent<Placeable>(); if (pp != null && pp.GetComponent<DecorationItem>() == null) return pp; } catch { }
            return null;
        }

        /// <summary>The decoration of a placeable (on the same object, else just below it); null for placeables that are not decorations.</summary>
        internal static DecorationItem DecoOf(Placeable p)
        {
            if (!Alive(p)) return null;
            try { var d = p.GetComponent<DecorationItem>(); if (d != null) return d; } catch { }
            try { return p.GetComponentInChildren<DecorationItem>(true); } catch { return null; }
        }

        /// <summary>The transform the game saves for a piece (the placeable's root), else the decoration's own.</summary>
        private static Transform Tr(DecorationItem di, Placeable p)
        {
            try { if (Alive(p)) return p.transform; } catch { }
            return di.transform;
        }

        /// <summary>
        /// Every decoration this game has loaded (also the ones switched off by room culling or lying in a container), from
        /// the placement manager's own table; the decorations' list if that table cannot be read. Pieces in our bag are left out.
        /// </summary>
        private static void ForEachPiece(Action<string, Placeable, DecorationItem> each)
        {
            bool done = false;
            try
            {
                var d = PlaceableManager.s_Placeables;
                if (d != null)
                {
                    foreach (var kv in d)
                    {
                        var info = kv.Value;
                        if (info == null) continue;
                        var p = info.m_Handle;
                        if (!Alive(p) || info.m_State == PlacementState.OnPlayer || info.m_State == PlacementState.Removed) continue;
                        var di = DecoOf(p);
                        if (!Alive(di)) continue; // a placeable that is not a decoration (items have their own sync)
                        string g = GuidOf(di, p); // the piece's own guid, the same one every other path uses
                        each(string.IsNullOrEmpty(g) ? kv.Key : g, p, di);
                    }
                    done = true;
                }
            }
            catch (Exception e) { Oops("placement table", e); }
            if (done) return;
            try
            {
                var list = DecorationItem.s_DecorationItems;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var di = list[i];
                    if (!Alive(di)) continue;
                    var p = PlaceableOf(di);
                    if (StateOf(p) == PlacementState.OnPlayer) continue;
                    each(GuidOf(di, p), p, di);
                }
            }
            catch (Exception e) { Oops("decoration list", e); }
        }

        internal static string GuidOf(DecorationItem di, Placeable p)
        {
            string g = null;
            try { if (p != null) g = p.m_Guid; } catch { }
            if (string.IsNullOrEmpty(g) && di != null) { try { g = ItemSync.GuidOf(di.gameObject); } catch { } }
            return g ?? "";
        }

        internal static string AddrOf(Placeable p)
        {
            try { var a = p != null ? p.m_Addressable : null; return a != null ? (a.AssetGUID ?? "") : ""; } catch { return ""; }
        }

        private static string FullName(Component c) { try { return c != null ? c.gameObject.name ?? "" : ""; } catch { return ""; } }

        private static bool SamePtr(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase a, Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b)
        {
            if (a == null || b == null) return a == null && b == null;
            try { return a.Pointer == b.Pointer; } catch { return false; }
        }

        private static bool Alive(UnityEngine.Object o) { try { return o != null; } catch { return false; } }

        /// <summary>What the game says about a placeable (null if it cannot be asked).</summary>
        private static PlacementState? StateOf(Placeable p)
        {
            if (!Alive(p)) return null;
            try { return PlaceableManager.GetPlacementState(p); } catch (Exception e) { Oops("placement state", e); return null; }
        }

        private static bool InMyBag(DecorationItem di)
        {
            if (!Alive(di)) return false;
            try { var inv = GameManager.GetInventoryComponent(); return inv != null && inv.DecorationInInventory(di); } catch { return false; }
        }

        /// <summary>The placement manager's entry for a guid (both ways of asking: one of them may be missing from the build).</summary>
        private static PlaceableManager.PlaceableInfo InfoOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            var d = PlaceableManager.s_Placeables;
            if (d == null) return null;
            try { if (d.TryGetValue(guid, out var info)) return info; return null; }
            catch (Exception e) { SayOnce("trygetvalue", "placement table TryGetValue: " + e.Message + " (asking another way)"); }
            try { return d.ContainsKey(guid) ? d[guid] : null; }
            catch (Exception e) { Oops("lookup by guid", e); return null; }
        }

        /// <summary>A decoration of this game by guid (hidden ones too), else by object name near where it stood.</summary>
        private static Placeable FindPlaceable(string guid, string name, Vector3 near, bool byPlace)
        {
            if (!string.IsNullOrEmpty(guid))
            {
                try
                {
                    var info = InfoOf(guid);
                    var h = info != null ? info.m_Handle : null;
                    if (Alive(h)) return h;
                }
                catch (Exception e) { Oops("lookup by guid", e); }
                try
                {
                    var go = PdidTable.GetGameObject(guid);
                    if (go != null) { var p = PlaceableOf(go.transform); if (p != null) return p; }
                }
                catch { }
            }
            if (!byPlace || string.IsNullOrEmpty(name) || near == Vector3.zero) return null;
            string want = ItemSync.PrefabName2(name);
            Placeable best = null; float bestD = 0.6f;
            try
            {
                var list = DecorationItem.s_DecorationItems;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var di = list[i];
                    if (!Alive(di)) continue;
                    if (ItemSync.PrefabName(di.gameObject) != want) continue;
                    float dd = Vector3.Distance(di.transform.position, near);
                    if (dd >= bestD) continue;
                    var p = PlaceableOf(di);
                    if (p != null) { best = p; bestD = dd; }
                }
            }
            catch (Exception e) { Oops("lookup by place", e); }
            return best;
        }

        // =====================================================================================================
        // hooks (each on its own; the count in place is logged)
        // =====================================================================================================
        private static readonly List<(string What, bool Ok)> _hooks = new();

        private static void ApplyPatches(HarmonyLib.Harmony h)
        {
            var t = typeof(DecorPatches);
            void Hook(string what, Func<System.Reflection.MethodBase> find, string prefix, string postfix)
            {
                bool ok = false;
                try
                {
                    var m = find();
                    if (m == null) throw new MissingMethodException("this game version has no such method");
                    HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(t, prefix) : null, postfix: postfix != null ? new HarmonyMethod(t, postfix) : null);
                    ok = true;
                }
                catch (Exception e) { CoopMod.Log($"Decor: could not hook {what} ({e.Message})"); }
                _hooks.Add((what, ok));
                HooksAll++; if (ok) HooksOk++;
            }
            var di = new[] { typeof(DecorationItem) };
            // the moments the game plays a decoration's sound: lifted, set down, into the bag, destroyed, dropped
            Hook("PlayPickupAudio", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.PlayPickupAudio), di), null, nameof(DecorPatches.PickupPost));
            Hook("PlayPlaceAudio", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.PlayPlaceAudio), new[] { typeof(DecorationItem), typeof(string) }), null, nameof(DecorPatches.PlacePost));
            Hook("PlayStowAudio", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.PlayStowAudio), di), null, nameof(DecorPatches.StowPost));
            Hook("PlayDestroyAudio", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.PlayDestroyAudio), di), null, nameof(DecorPatches.DestroyPost));
            Hook("PlayDropAudio", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.PlayDropAudio), di), null, nameof(DecorPatches.DropPost));
            // customise mode on/off (also polled: these only make it quicker)
            Hook("StartCustomizing", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.StartCustomizing), Type.EmptyTypes), null, nameof(DecorPatches.CustomizePost));
            Hook("StopCustomizing", () => AccessTools.Method(typeof(SafehouseManager), nameof(SafehouseManager.StopCustomizing), Type.EmptyTypes), null, nameof(DecorPatches.CustomizePost));
            // the bag (every way in or out ends here; loading the bag is told apart by its flag)
            Hook("Inventory.AddDecoration", () => AccessTools.Method(typeof(Inventory), nameof(Inventory.AddDecoration), new[] { typeof(DecorationItem), typeof(PlayerManager.InventoryInstantiateFlags) }), null, nameof(DecorPatches.InvAddPost));
            Hook("Inventory.RemoveDecoration", () => AccessTools.Method(typeof(Inventory), nameof(Inventory.RemoveDecoration), di), null, nameof(DecorPatches.InvRemovePost));
            // containers that hold decorations (furniture workbench result, decoration boxes)
            Hook("Container.AddDecorationItem", () => AccessTools.Method(typeof(Container), nameof(Container.AddDecorationItem), di), null, nameof(DecorPatches.BoxAddPost));
            Hook("Container.RemoveDecorationItem", () => AccessTools.Method(typeof(Container), nameof(Container.RemoveDecorationItem), di), null, nameof(DecorPatches.BoxRemovePost));
            // clutter cleared in customise mode
            Hook("JunkManager.MaybeClearJunk", () => AccessTools.Method(typeof(JunkManager), nameof(JunkManager.MaybeClearJunk), Type.EmptyTypes), null, nameof(DecorPatches.MaybeJunkPost));
            Hook("JunkManager.ClearJunk", () => AccessTools.Method(typeof(JunkManager), nameof(JunkManager.ClearJunk), Type.EmptyTypes), null, nameof(DecorPatches.JunkPost));
            // a broken decoration repaired (kitchen cabinet doors, roofs ...)
            Hook("BrokenDecoration.OnRepairSuccessful", () => AccessTools.Method(typeof(BrokenDecorationInteraction), nameof(BrokenDecorationInteraction.OnRepairSuccessful), Type.EmptyTypes), null, nameof(DecorPatches.RepairPost));
            // dropping a decoration from the bag makes a box only this game has: not in the shared world (see DropGuard)
            Hook("ItemDescriptionPage.CanDrop(decoration)", () => AccessTools.Method(typeof(ItemDescriptionPage), nameof(ItemDescriptionPage.CanDrop), di), null, nameof(DecorPatches.CanDropPost));
            Hook("Panel_Inventory.OnDropDecoration", () => AccessTools.Method(typeof(Panel_Inventory), nameof(Panel_Inventory.OnDropDecoration), di), nameof(DecorPatches.OnDropDecorationPre), null);
            CoopMod.Log($"Decor: {HooksOk} of {HooksAll} hooks in place (safehouse customisation is shared live in the same place)");
        }

        // =====================================================================================================
        // per frame
        // =====================================================================================================
        private static string _scene;
        private static float _sceneReadyAt, _nextHold, _nextCustom, _nextDiff, _diffUntil, _nextRehide, _nextExpiry, _nextNew, _nextPrune;
        private static bool _reapplied, _wasOn;

        private static void Tick(string scene)
        {
            if (_mod == null) return;
            if (_mod.Net.Mode == NetMode.Off) { if (_wasOn) ResetAll("co-op off"); return; }
            _wasOn = true;
            float now = Time.realtimeSinceStartup;
            if (Net.Mode == NetMode.Host && now >= _nextExpiry) { _nextExpiry = now + 5f; HostExpireClaims(now); }
            if (now >= _nextPrune) { _nextPrune = now + 30f; PruneRecent(now); }
            if (scene == null) { if (_scene != null) LeftScene("menu or loading"); return; }
            if (scene != _scene)
            {
                if (_scene != null) LeftScene("went to " + scene);
                _scene = scene; _sceneReadyAt = now + 3f; _reapplied = false;
                return;
            }
            if (now < _sceneReadyAt) return;
            if (WorldSync.Loading()) { _sceneReadyAt = now + 2f; return; }
            if (!Shared()) return;
            if (!_reapplied) { _reapplied = true; ReapplyRecent(scene, now); }
            if (now >= _nextHold) { _nextHold = now + 0.1f; PollHold(scene, now); }
            if (now >= _nextCustom) { _nextCustom = now + 0.5f; PollCustomizing(scene, now); }
            ResolveWatches(scene, now);
            if ((_customizing || now < _diffUntil) && now >= _nextDiff)
            {
                _nextDiff = now + 1f;
                if (_resnapAt > 0f) { if (now >= _resnapAt) { _resnapAt = -1f; Snapshot(scene); } } // after clearing junk: not one change per piece
                else Diff(scene, now, now >= _nextNew);
                if (now >= _nextNew) _nextNew = now + 3f;
            }
            else if (!_customizing && _knownScene != null && now > _diffUntil + 2f) { _known.Clear(); _knownScene = null; } // taken again next time
            if (now >= _nextRehide) { _nextRehide = now + 5f; Rehide(scene); }
            PendingCreates(scene, now);
        }

        private static void LeftScene(string why)
        {
            // whatever was held is set down or cancelled by the game itself on the way out
            if (_heldGuid != null) HoldEnd("left the place: " + why, false);
            if (_customizing) { _customizing = false; SendPresence(_scene, false); }
            _known.Clear(); _knownScene = null; _watch.Clear(); _pending.Clear();
            _scene = null;
        }

        private static void ResetAll(string why)
        {
            _wasOn = false;
            _heldDi = null; _heldGuid = null; _heldChain.Clear(); _gearAlong.Clear();
            _customizing = false; _friendsCustom.Clear(); _claims.Clear(); _myClaims.Clear();
            _known.Clear(); _knownScene = null; _watch.Clear(); _recent.Clear(); _hidden.Clear(); _pending.Clear();
            _scene = null;
            Last = "reset: " + why;
        }

        private static void OnStopped() { try { ResetAll("session ended"); } catch { } }

        private static void OnRemoteLeft(byte id)
        {
            try
            {
                _friendsCustom.Remove(id);
                var gone = new List<string>();
                foreach (var kv in _claims) if (kv.Value.By == id) gone.Add(kv.Key);
                foreach (var g in gone)
                {
                    _claims.Remove(g);
                    if (Net.Mode == NetMode.Host) BroadcastClaim(ClFree, id, "", g);
                }
            }
            catch (Exception e) { Oops("player left", e); }
        }

        private static void OnPlayerInWorld(byte id, string scene)
        {
            // a friend just arrived where I am arranging things: they should know at once
            try { if (_customizing && scene == _scene) SendPresence(_scene, true); } catch { }
        }

        // =====================================================================================================
        // what the local player holds in the hands (placement view): claims, activity, things lying on it
        // =====================================================================================================
        private static DecorationItem _heldDi;
        private static string _heldGuid, _heldName = "", _heldAddr = "";
        private static Vector3 _heldFrom; private static Quaternion _heldFromRot;
        private static bool _heldFromBag, _heldAsked, _heldDenied;
        private static float _heldSince, _nextClaimRefresh, _nextActivity, _nextChain;
        private static readonly HashSet<string> _heldChain = new();
        private sealed class Along { public GearItem Gi; public string Guid, Prefab; public int Iid; public Vector3 Pos; public Quaternion Rot; }
        private static readonly List<Along> _gearAlong = new();

        private static void PollHold(string scene, float now)
        {
            DecorationItem cur = null;
            try
            {
                var pm = GameManager.GetPlayerManagerComponent();
                if (pm != null && pm.IsInMeshPlacementMode()) cur = pm.m_ObjectToPlaceDecorationItem; // the field may stay set after
            }
            catch { }
            if (!Alive(cur)) cur = null;
            if (cur != null && (_heldDi == null || !SamePtr(cur, _heldDi))) { if (_heldDi != null) HoldEnd("another piece taken", true); HoldStart(cur, scene, now); }
            else if (cur == null && _heldDi != null && now - _heldSince > 0.3f) HoldEnd("set down", true); // the pick-up hook may come a frame before the placement view
            if (_heldDi == null) return;
            // what the figure shows friends, and keeping the claim alive while held
            if (now >= _nextActivity) { _nextActivity = now + 0.5f; try { ActivityApi.SetLocal(ActivityKind.Place, 0, 1.2f); } catch { } }
            if (_heldAsked && !_heldDenied && now >= _nextClaimRefresh) { _nextClaimRefresh = now + ClaimRefresh; Ask(_heldGuid, scene); }
            if (now >= _nextChain) { _nextChain = now + 0.5f; ReadChain(); }
        }

        /// <summary>Hook moment (PlayPickupAudio): the same as the poll finding it, only sooner, and the place it came from is exact.</summary>
        internal static void OnPickup(DecorationItem di)
        {
            if (!Shared() || Applying || !Alive(di)) return;
            if (_heldDi != null && SamePtr(di, _heldDi)) return;
            string scene = CoopMod.CurrentScene();
            if (scene == null) return;
            try { if (_heldDi != null) HoldEnd("another piece taken", true); HoldStart(di, scene, Time.realtimeSinceStartup); } catch (Exception e) { Oops("pick-up", e); }
        }

        private static void HoldStart(DecorationItem di, string scene, float now)
        {
            var p = PlaceableOf(di);
            _heldDi = di; _heldGuid = GuidOf(di, p); _heldName = FullName(di); _heldAddr = AddrOf(p);
            _heldSince = now; _heldAsked = false; _heldDenied = false; _heldChain.Clear(); _gearAlong.Clear();
            _heldFromBag = InMyBag(di) || StateOf(p) == PlacementState.OnPlayer;
            // where it stood: exact from the pick-up hook or the customise snapshot, else where it is at the first look
            // (a friend's game only uses it to find the piece by name and place when the guid is unknown there)
            var t0 = Tr(di, p);
            _heldFrom = t0.position; _heldFromRot = t0.rotation;
            if (_known.TryGetValue(_heldGuid, out var k) && k.InWorld) { _heldFrom = k.Pos; _heldFromRot = k.Rot; }
            Last = $"holding {ShortName(_heldName)} {Short(_heldGuid)}";
            if (string.IsNullOrEmpty(_heldGuid)) { SayOnce("noguid:" + ShortName(_heldName), $"{ShortName(_heldName)} has no guid: it is moved here only"); return; }
            if (_heldFromBag) return; // from our own bag: nobody else can be holding it
            // a friend holds it already (as the host told us): put it back at once
            if (_claims.TryGetValue(_heldGuid, out var c) && c.By != Net.LocalId && now - c.At < ClaimTtl) { Deny(c.By, "held by a friend (known here)"); return; }
            _heldAsked = true; _nextClaimRefresh = now + ClaimRefresh;
            Ask(_heldGuid, scene);
            SnapshotGearAlong(di);
            ReadChain(); _nextChain = now + 0.1f; // the game may build the carried stack a frame later: read it again soon
        }

        private static void HoldEnd(string why, bool resolve)
        {
            var di = _heldDi; string guid = _heldGuid;
            bool denied = _heldDenied;
            if (_heldAsked && !string.IsNullOrEmpty(guid)) Release(guid, _scene ?? "");
            _heldDi = null; _heldGuid = null; _heldAsked = false; _heldDenied = false;
            try { ActivityApi.SetLocal(ActivityKind.None, 0, 0f); } catch { }
            if (!resolve || string.IsNullOrEmpty(guid) || !Alive(di)) { _heldChain.Clear(); _gearAlong.Clear(); return; }
            // the end result goes out a moment later (set down, into the bag, or back where it was after a cancel)
            AddWatch(di, guid, _heldName, _heldAddr, _heldFrom, _heldFromRot, true, denied ? "cancelled" : why, 0.3f);
            foreach (var g in _heldChain)
            {
                if (g == guid) continue;
                var cp = FindPlaceable(g, null, Vector3.zero, false);
                if (cp == null) continue;
                var cdi = DecoOf(cp);
                if (cdi != null) AddWatch(cdi, g, FullName(cp), AddrOf(cp), Vector3.zero, Quaternion.identity, false, "stacked on " + Short(guid), 0.35f);
            }
            _heldChain.Clear();
            if (_gearAlong.Count > 0) { var copy = new List<Along>(_gearAlong); _gearAlong.Clear(); _gearDue = (copy, Time.realtimeSinceStartup + 0.4f); }
        }

        /// <summary>The pieces carried together with the held one (things standing on it), so friends' changes to them wait.</summary>
        private static void ReadChain()
        {
            try
            {
                var pm = GameManager.GetPlayerManagerComponent();
                var chain = pm != null ? pm.m_DecorationItemChain : null;
                if (chain == null) return;
                for (int i = 0; i < chain.Count; i++)
                {
                    var item = chain[i].m_Item;
                    if (!Alive(item)) continue;
                    string g = GuidOf(item, PlaceableOf(item));
                    if (!string.IsNullOrEmpty(g)) _heldChain.Add(g);
                }
            }
            catch (Exception e) { Oops("placement chain", e); }
        }

        private static bool HeldHere(string guid) => !string.IsNullOrEmpty(guid) && (guid == _heldGuid || _heldChain.Contains(guid));

        private static float _lastDenyHud = -10f;
        /// <summary>A friend holds this piece: the game puts ours back where it was (its own cancel).</summary>
        private static void Deny(byte holder, string why)
        {
            if (_heldDi == null || _heldDenied) return;
            _heldDenied = true;
            Cancelled++;
            bool done = false;
            try { var pm = GameManager.GetPlayerManagerComponent(); if (pm != null && pm.IsInMeshPlacementMode()) { pm.CancelPlaceMesh(); done = true; } }
            catch (Exception e) { Oops("cancel placement", e); }
            if (!done) { try { GameManager.GetPlayerManagerComponent()?.CancelPlacementMode(); done = true; } catch (Exception e) { Oops("cancel placement mode", e); } }
            CoopMod.Log($"Decor: {ShortName(_heldName)} {Short(_heldGuid)} is held by {NameOf(holder)} ({why}): put back{(done ? "" : " FAILED, the friend's result will win")}");
            float now = Time.realtimeSinceStartup;
            if (now - _lastDenyHud > 3f) { _lastDenyHud = now; CoopMod.Hud(L.T($"{NameOf(holder)} bunu taşıyor", $"{NameOf(holder)} is moving this")); }
        }

        // ---- loose items lying on a moved piece (the item sync does not see the game move them) ----
        private static (List<Along> List, float Due) _gearDue;

        private static void SnapshotGearAlong(DecorationItem di)
        {
            try
            {
                bool parent = false;
                try { parent = di.AllowAsStackingParent; } catch { }
                if (!parent) return;
                // the piece's own size (renderers), a little higher: what lies on it
                Bounds b = new(di.transform.position, Vector3.one * 0.5f);
                try
                {
                    var rs = di.GetRenderers();
                    bool first = true;
                    for (int i = 0; rs != null && i < rs.Count; i++)
                    {
                        var r = rs[i]; if (r == null) continue;
                        if (first) { b = r.bounds; first = false; } else b.Encapsulate(r.bounds);
                    }
                }
                catch { }
                b.Expand(new Vector3(0.1f, 0.6f, 0.1f));
                foreach (var gi in UnityEngine.Object.FindObjectsOfType<GearItem>())
                {
                    if (gi == null || gi.m_InPlayerInventory) continue;
                    var pos = gi.transform.position;
                    if (!b.Contains(pos)) continue;
                    _gearAlong.Add(new Along { Gi = gi, Guid = ItemSync.GuidOf(gi.gameObject) ?? "", Prefab = ItemSync.PrefabName(gi.gameObject), Iid = gi.m_InstanceID, Pos = pos, Rot = gi.transform.rotation });
                    if (_gearAlong.Count >= 40) break;
                }
            }
            catch (Exception e) { Oops("items lying on furniture", e); }
        }

        private static void SendGearAlong(string scene)
        {
            var (list, due) = _gearDue;
            if (list == null || Time.realtimeSinceStartup < due) return;
            _gearDue = (null, 0f);
            var moved = new List<(Along A, Vector3 Pos, Quaternion Rot)>();
            foreach (var a in list)
            {
                try
                {
                    if (!Alive(a.Gi) || a.Gi.m_InPlayerInventory) continue;
                    var p = a.Gi.transform.position; var r = a.Gi.transform.rotation;
                    if (Vector3.Distance(p, a.Pos) > 0.03f || Quaternion.Angle(r, a.Rot) > 2f) moved.Add((a, p, r));
                }
                catch { }
            }
            if (moved.Count == 0) return;
            var w = Net.Begin(Msg.DecorGear);
            w.Put(Net.LocalId); w.Put(scene); w.Put((ushort)moved.Count);
            foreach (var (a, p, r) in moved)
            {
                w.Put(a.Guid ?? ""); w.Put(a.Iid); w.Put(a.Prefab ?? "");
                PutV(w, a.Pos); PutV(w, p); w.Put(r.x); w.Put(r.y); w.Put(r.z); w.Put(r.w);
            }
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            GearSent += moved.Count;
            CoopMod.Log($"Decor: {moved.Count} loose item(s) moved along with the furniture, told the friends");
        }

        // =====================================================================================================
        // customise mode: friends in the same place get a line; while on, the place is compared once a second
        // =====================================================================================================
        private static bool _customizing;
        private static readonly Dictionary<byte, string> _friendsCustom = new(); // friend -> scene they customise in

        internal static void OnCustomizeHook() { _nextCustom = 0f; }

        private static void PollCustomizing(string scene, float now)
        {
            bool on = false;
            try { var sm = GameManager.GetSafehouseManager(); on = sm != null && sm.IsCustomizing(); } catch (Exception e) { Oops("customise mode", e); }
            if (on == _customizing) return;
            _customizing = on;
            SendPresence(scene, on);
            if (on)
            {
                Snapshot(scene);
                var here = new List<string>();
                foreach (var kv in _friendsCustom) if (kv.Value == scene) here.Add(NameOf(kv.Key));
                if (here.Count > 0) CoopMod.Hud(L.T($"Burayı {string.Join(", ", here)} ile birlikte düzenliyorsun: aynı eşyayı aynı anda iki kişi tutamaz", $"{string.Join(", ", here)} is arranging this place too: two people can't hold the same piece at once"));
                Last = "customising here";
            }
            else { _diffUntil = now + 3f; _nextDiff = now + 0.5f; Last = "stopped customising"; }
        }

        private static void SendPresence(string scene, bool on)
        {
            try
            {
                if (!Net.IsConnected) return;
                var w = Net.Begin(Msg.DecorPresence);
                w.Put(Net.LocalId); w.Put(scene ?? ""); w.Put(on);
                Net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Oops("send presence", e); }
        }

        // =====================================================================================================
        // what the friends were last told about each piece here (taken when customising starts, kept up to date)
        // =====================================================================================================
        private sealed class Known
        {
            public Placeable P; public DecorationItem Di; public string Name = "", Addr = "";
            public Vector3 Pos, Scale = Vector3.one; public Quaternion Rot = Quaternion.identity;
            public bool InWorld; // in the world (switched off by the game's room culling still counts)
            public bool Told;    // the friends know this state (customise snapshot, sent, or a friend's change applied)
        }
        private static readonly Dictionary<string, Known> _known = new();
        private static string _knownScene;

        private static void Snapshot(string scene)
        {
            _known.Clear(); _knownScene = scene;
            ForEachPiece((g, p, di) =>
            {
                if (string.IsNullOrEmpty(g) || _known.ContainsKey(g) || _known.Count >= 3000) return;
                try { var k = Read(di, p, null); k.Told = true; _known[g] = k; } catch (Exception e) { Oops("snapshot", e); }
            });
        }

        private static Known Read(DecorationItem di, Placeable p, Known into)
        {
            var k = into ?? new Known();
            k.P = p; k.Di = di; k.Name = FullName(Alive(p) ? p : di); k.Addr = AddrOf(p);
            var t = Tr(di, p);
            k.Pos = t.position; k.Rot = t.rotation; k.Scale = t.localScale;
            var st = StateOf(p);
            k.InWorld = st != PlacementState.OnPlayer && st != PlacementState.Removed && !InMyBag(di);
            return k;
        }

        private static void Remember(string guid, DecorationItem di, Placeable p)
        {
            if (string.IsNullOrEmpty(guid) || _knownScene == null || !Alive(di)) return;
            try { var k = Read(di, p, _known.TryGetValue(guid, out var old) ? old : null); k.Told = true; _known[guid] = k; } catch { }
        }

        private static void Forget(string guid, bool gone)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (_known.TryGetValue(guid, out var k)) k.InWorld = !gone;
        }

        /// <summary>Compare this place with what the friends were last told; send what changed (not what is in our hands).</summary>
        private static void Diff(string scene, float now, bool lookForNew)
        {
            if (_knownScene != scene) { Snapshot(scene); return; }
            // while something is in our hands, it and whatever stands on it follow the view: compared once it is set down
            if (_heldDi != null) return;
            var changes = new List<(string Guid, Known K, byte Kind)>();
            foreach (var kv in _known)
            {
                var k = kv.Value; string g = kv.Key;
                if (HeldHere(g)) continue;
                try
                {
                    if (!Alive(k.Di) || !Alive(k.P)) { if (k.InWorld) changes.Add((g, k, OpDestroyed)); continue; }
                    var st = StateOf(k.P);
                    bool bag = st == PlacementState.OnPlayer || (st != PlacementState.Active && InMyBag(k.Di)); // in the bag = OnPlayer; the bag list only to be sure
                    if (st == PlacementState.Removed) { if (k.InWorld) changes.Add((g, k, OpDestroyed)); continue; }
                    if (bag) { if (k.InWorld) changes.Add((g, k, OpGone)); continue; }
                    var t = Tr(k.Di, k.P);
                    if (!k.InWorld) { if (k.Di.gameObject.activeInHierarchy) changes.Add((g, k, OpPlaced)); continue; } // back in the world (from the bag)
                    if (Vector3.Distance(t.position, k.Pos) > MovedMetres || Quaternion.Angle(t.rotation, k.Rot) > MovedDegrees || (t.localScale - k.Scale).sqrMagnitude > 1e-4f)
                        changes.Add((g, k, OpPlaced));
                }
                catch (Exception e) { Oops("compare", e); }
            }
            foreach (var (g, k, kind) in changes)
            {
                var from = k.Pos;
                if (kind == OpPlaced) { Read(k.Di, k.P, k); SendPiece(OpPlaced, scene, g, k.Di, k.P, from); }
                else { k.InWorld = false; SendGone(kind, scene, g, k.Name, k.Addr, from); }
                k.Told = true;
            }
            if (!lookForNew) return;
            // pieces this game had not seen when customising began (they came into view, were built or loaded): noted
            // without sending. A piece the player brings into the world goes through their hands (placement view), and
            // that path sends it (HoldEnd), so nothing new is missed and walking from room to room sends nothing.
            ForEachPiece((g, p, di) =>
            {
                if (string.IsNullOrEmpty(g) || _known.ContainsKey(g) || HeldHere(g) || _known.Count >= 3000) return;
                try { _known[g] = Read(di, p, null); } catch (Exception e) { Oops("new pieces", e); }
            });
        }

        // =====================================================================================================
        // short looks at one piece after a game moment (outside customise mode too: taking or destroying from the
        // examine screen, a crafted piece set down)
        // =====================================================================================================
        private sealed class Watch
        {
            public DecorationItem Di; public Placeable P; public string Guid, Name, Addr, Why;
            public Vector3 From; public Quaternion FromRot; public bool FromKnown; public float Due; public int Tries;
        }
        private static readonly Dictionary<string, Watch> _watch = new();

        internal static void AddWatch(DecorationItem di, string guid, string name, string addr, Vector3 from, Quaternion fromRot, bool fromKnown, string why, float after)
        {
            if (string.IsNullOrEmpty(guid) || !Alive(di)) return;
            float due = Time.realtimeSinceStartup + after;
            if (_watch.TryGetValue(guid, out var w)) { w.Due = Mathf.Max(w.Due, due); w.Why = why; w.Di = di; return; }
            _watch[guid] = new Watch { Di = di, P = PlaceableOf(di), Guid = guid, Name = name, Addr = addr, From = from, FromRot = fromRot, FromKnown = fromKnown, Why = why, Due = due };
        }

        /// <summary>A game moment for a piece (the hooks): look at it shortly.</summary>
        internal static void OnMoment(DecorationItem di, string why, float after = 0.3f)
        {
            if (!Shared() || Applying || !Alive(di)) return;
            try
            {
                if (!WorldSync.Settled()) return; // the game restoring a save or a region, not the player
                var p = PlaceableOf(di);
                string g = GuidOf(di, p);
                if (string.IsNullOrEmpty(g)) { SayOnce("noguid:" + ShortName(FullName(di)), $"{ShortName(FullName(di))} has no guid: friends do not see it change"); return; }
                Vector3 from = Vector3.zero; Quaternion fromRot = Quaternion.identity; bool known = false;
                if (_known.TryGetValue(g, out var k) && k.InWorld) { from = k.Pos; fromRot = k.Rot; known = true; }
                AddWatch(di, g, FullName(di), AddrOf(p), from, fromRot, known, why, after);
            }
            catch (Exception e) { Oops("moment " + why, e); }
        }

        private static readonly List<string> _due = new();
        private static void ResolveWatches(string scene, float now)
        {
            SendGearAlong(scene);
            if (_watch.Count == 0) return;
            _due.Clear();
            foreach (var kv in _watch) if (now >= kv.Value.Due) _due.Add(kv.Key);
            foreach (var g in _due)
            {
                var w = _watch[g];
                if (HeldHere(g))
                {
                    // still in our hands: look again when it is set down (a long hold is given up after 5 minutes)
                    if (++w.Tries > 1000) _watch.Remove(g); else w.Due = now + 0.3f;
                    continue;
                }
                _watch.Remove(g);
                try { Resolve(scene, w); } catch (Exception e) { Oops("resolve", e); }
            }
        }

        private static void Resolve(string scene, Watch w)
        {
            _known.TryGetValue(w.Guid, out var k);
            bool wasInWorld = k == null || k.InWorld;
            if (!Alive(w.Di) || !Alive(w.P)) { if (wasInWorld) SendGone(OpDestroyed, scene, w.Guid, w.Name, w.Addr, w.From); Forget(w.Guid, true); return; }
            var st = StateOf(w.P);
            if (st == PlacementState.Removed) { if (wasInWorld) SendGone(OpDestroyed, scene, w.Guid, w.Name, w.Addr, w.From); Forget(w.Guid, true); return; }
            if (st == PlacementState.OnPlayer || InMyBag(w.Di)) { if (wasInWorld) SendGone(OpGone, scene, w.Guid, w.Name, w.Addr, w.From); Forget(w.Guid, true); return; }
            if (!w.Di.gameObject.activeInHierarchy) return; // switched off but not ours: a box or room culling (the box hook tells the rest)
            var t = Tr(w.Di, w.P);
            bool moved = !w.FromKnown || Vector3.Distance(t.position, w.From) > MovedMetres || Quaternion.Angle(t.rotation, w.FromRot) > MovedDegrees;
            if (k != null && k.Told && k.InWorld && Vector3.Distance(t.position, k.Pos) <= MovedMetres && Quaternion.Angle(t.rotation, k.Rot) <= MovedDegrees) moved = false; // friends know it so already
            if (!moved) return;
            SendPiece(OpPlaced, scene, w.Guid, w.Di, w.P, w.From);
            Remember(w.Guid, w.Di, w.P);
        }

        // =====================================================================================================
        // sending
        // =====================================================================================================
        private static void SendPiece(byte kind, string scene, string guid, DecorationItem di, Placeable p, Vector3 from)
        {
            try
            {
                var t = Tr(di, p);
                var op = new Op
                {
                    Actor = Net.LocalId, Scene = scene, Kind = kind, Guid = guid, Name = FullName(Alive(p) ? p : di), Addr = AddrOf(p),
                    From = from, Pos = t.position, Rot = t.rotation, Scale = t.localScale,
                };
                try { var parent = di.DecorationParent; if (Alive(parent)) op.Parent = GuidOf(parent, PlaceableOf(parent)); } catch { }
                Send(op);
            }
            catch (Exception e) { Oops("send piece", e); }
        }

        private static void SendGone(byte kind, string scene, string guid, string name, string addr, Vector3 from)
        {
            Send(new Op { Actor = Net.LocalId, Scene = scene, Kind = kind, Guid = guid, Name = name ?? "", Addr = addr ?? "", From = from, Pos = from });
        }

        private static void Send(Op op)
        {
            // our own change is newer than anything kept from friends for that piece: never apply theirs again over it
            if (op.Scene != null && _recent.TryGetValue(op.Scene, out var kept)) kept.Remove(KeyOf(op));
            if (!Net.IsConnected) return;
            var w = Net.Begin(Msg.DecorOp);
            op.Write(w);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
            Sent++;
            Last = "sent " + op;
            CoopMod.Log("Decor: " + Last + (op.Kind == OpPlaced ? $" at {op.Pos.x:0.00},{op.Pos.y:0.00},{op.Pos.z:0.00}" : ""));
        }

        // =====================================================================================================
        // receiving
        // =====================================================================================================
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.DecorOp && msg != Msg.DecorClaim && msg != Msg.DecorPresence && msg != Msg.DecorGear) return;
            if (_mod == null || _mod.Net.Mode == NetMode.Off) return;
            try
            {
                switch (msg)
                {
                    case Msg.DecorOp: ReceiveOp(from, r); break;
                    case Msg.DecorClaim: ReceiveClaim(from, r); break;
                    case Msg.DecorPresence: ReceivePresence(from, r); break;
                    case Msg.DecorGear: ReceiveGear(from, r); break;
                }
            }
            catch (Exception e) { Oops("message " + msg, e); }
        }

        private static void ReceiveOp(byte from, NetDataReader r)
        {
            var op = Op.Read(r);
            if (Net.Mode == NetMode.Host)
            {
                op.Actor = from; // a client speaks for itself only
                var w = Net.Begin(Msg.DecorOp); op.Write(w);
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (op.Actor == Net.LocalId || Network.RelayOnly) return;
            Received++;
            op.At = Time.realtimeSinceStartup;
            Keep(op);
            if (CanApplyIn(op.Scene)) ApplyOp(op, true);
        }

        /// <summary>This game stands in that place, has finished loading it and plays the shared world.</summary>
        private static bool CanApplyIn(string scene)
        {
            return !string.IsNullOrEmpty(scene) && scene == _scene && Time.realtimeSinceStartup >= _sceneReadyAt && Shared() && !WorldSync.Loading();
        }

        // ---- kept changes: a friend's change that reached us while we were still loading that place is applied again ----
        private static readonly Dictionary<string, Dictionary<string, Op>> _recent = new();
        private static void Keep(Op op)
        {
            if (!_recent.TryGetValue(op.Scene, out var d)) _recent[op.Scene] = d = new Dictionary<string, Op>();
            string key = KeyOf(op);
            d.Remove(key); d[key] = op; // newest last
            if (d.Count > 400) { string oldest = null; float t = float.MaxValue; foreach (var kv in d) if (kv.Value.At < t) { t = kv.Value.At; oldest = kv.Key; } if (oldest != null) d.Remove(oldest); }
        }

        /// <summary>Kept changes are only for a friend's change that crossed our loading: older ones are dropped.</summary>
        private static void PruneRecent(float now)
        {
            var emptyScenes = new List<string>();
            foreach (var kv in _recent)
            {
                var old = new List<string>();
                foreach (var e in kv.Value) if (now - e.Value.At > RecentKeep) old.Add(e.Key);
                foreach (var k in old) kv.Value.Remove(k);
                if (kv.Value.Count == 0) emptyScenes.Add(kv.Key);
            }
            foreach (var sc in emptyScenes) _recent.Remove(sc);
        }

        private static string KeyOf(Op op) => op.Kind == OpJunk ? "#junk" : op.Kind == OpRepaired ? "#rep:" + op.Guid : op.Kind == OpIntoBox || op.Kind == OpOutOfBox ? "#box:" + op.Guid : op.Guid;

        private static void ReapplyRecent(string scene, float now)
        {
            if (!_recent.TryGetValue(scene, out var d) || d.Count == 0) return;
            var list = new List<Op>();
            foreach (var op in d.Values) if (now - op.At <= RecentKeep) list.Add(op);
            list.Sort((a, b) => a.At.CompareTo(b.At));
            if (list.Count == 0) return;
            int n = 0;
            foreach (var op in list) { try { if (ApplyOp(op, false)) n++; } catch (Exception e) { Oops("apply again", e); } }
            CoopMod.Log($"Decor: arrived in {scene}: {n} of {list.Count} recent change(s) by friends applied again (harmless if the region copy had them)");
        }

        private static bool ApplyOp(Op op, bool live)
        {
            bool ok;
            Applying = true;
            try
            {
                switch (op.Kind)
                {
                    case OpPlaced: ok = ApplyPlaced(op, live); break;
                    case OpGone: ok = ApplyGone(op, false, live); break;
                    case OpDestroyed: ok = ApplyGone(op, true, live); break;
                    case OpIntoBox: ok = ApplyIntoBox(op); break;
                    case OpOutOfBox: ok = ApplyOutOfBox(op); break;
                    case OpJunk: ok = ApplyJunk(op); break;
                    case OpRepaired: ok = ApplyRepaired(op); break;
                    default: SayOnce("kind" + op.Kind, $"unknown change {op.Kind} from a newer version: ignored"); return false;
                }
            }
            catch (Exception e) { Oops("apply " + KindName(op.Kind), e); ok = false; }
            finally { Applying = false; }
            if (ok)
            {
                Applied++; Last = "applied " + op;
                CoopMod.Log($"Decor: applied {op}" + (op.Kind == OpPlaced ? $" at {op.Pos.x:0.00},{op.Pos.y:0.00},{op.Pos.z:0.00}" : "") + (live ? "" : " (again, on arriving)"));
            }
            return ok;
        }

        private static bool ApplyPlaced(Op op, bool live)
        {
            if (HeldHere(op.Guid)) { Deferred++; CoopMod.Log($"Decor: {op} not applied: it is in our hands (our result goes out when it is set down)"); return false; }
            var p = FindPlaceable(op.Guid, op.Name, op.From, op.From != Vector3.zero);
            bool created = false;
            if (p == null)
            {
                if (string.IsNullOrEmpty(op.Addr)) { NotFoundOnce(op, "no addressable to rebuild it from"); return false; }
                // applied again on arriving: the region copy may know better (broken down meanwhile): never rebuild what it removed
                if (!live && (KnownRemoved(op.Guid) || Time.realtimeSinceStartup - op.At > 30f)) return false;
                p = Create(op);
                if (p == null) return false; // a later look (PendingCreates) finishes it if the game builds it a moment later
                created = true;
            }
            var di = DecoOf(p);
            if (InMyBag(di)) { Conflict(op, "it is in MY bag"); return false; }
            if (StateOf(p) == PlacementState.OnPlayer)
            {
                // "on a player" here only because a friend's copy of this place said so (it is not in our bag): back into the world
                try { PlaceableManager.ReturnFromPlayer(p); } catch (Exception e) { Oops("back from a player (manager)", e); }
            }
            Place(p, di, op);
            if (created) Created++;
            if (live) PlaceSound(di, op);
            Remember(op.Guid, di, p);
            return true;
        }

        /// <summary>Put an existing piece where the friend set it down (shown again if it was hidden).</summary>
        private static void Place(Placeable p, DecorationItem di, Op op)
        {
            var go = p.gameObject;
            if (!go.activeSelf)
            {
                try { PlaceableManager.SetActive(p, true); } catch (Exception e) { Oops("show again (manager)", e); }
                if (!go.activeSelf) go.SetActive(true);
            }
            _hidden.Remove(op.Guid);
            var rot = op.Rot;
            if (Mathf.Abs(rot.x) + Mathf.Abs(rot.y) + Mathf.Abs(rot.z) + Mathf.Abs(rot.w) < 1e-4f) rot = Quaternion.identity; else rot = Quaternion.Normalize(rot);
            var t = go.transform;
            t.SetPositionAndRotation(op.Pos, rot);
            if (op.Scale.sqrMagnitude > 1e-6f && (op.Scale - t.localScale).sqrMagnitude > 1e-6f) t.localScale = op.Scale;
            if (di != null)
            {
                // what it stands on, as the friend's game decided (a vase on the table moves with the table later)
                try
                {
                    DecorationItem parent = null;
                    if (!string.IsNullOrEmpty(op.Parent)) { var pp = FindPlaceable(op.Parent, null, Vector3.zero, false); if (pp != null) parent = DecoOf(pp); }
                    var cur = di.DecorationParent;
                    if (!SamePtr(Alive(cur) ? cur : null, parent)) di.SetParent(parent);
                }
                catch (Exception e) { Oops("stacking parent", e); }
                Sectors(di, true);
            }
        }

        /// <summary>
        /// The game hides the rooms you cannot see (box sectors). A piece that changed room must be told to the new room,
        /// and a piece taken away must leave its room, or the room would switch it on again.
        /// </summary>
        private static void Sectors(DecorationItem di, bool add)
        {
            try
            {
                var bsm = BoxSectorManager.s_Instance;
                if (bsm == null) return;
                bsm.RemoveDecorationFromSystem(di);
                if (add) bsm.MaybeAddDecorationIntoSystem(di);
            }
            catch (Exception e) { Oops("rooms (box sectors)", e); }
        }

        /// <summary>The game knows this guid as removed for good (destroyed or broken down).</summary>
        private static bool KnownRemoved(string guid)
        {
            try { var info = InfoOf(guid); return info != null && info.m_State == PlacementState.Removed; }
            catch { return false; }
        }

        private static Placeable Create(Op op)
        {
            try
            {
                var data = new PlaceableSaveData
                {
                    m_ActiveSelf = true,
                    m_Name = string.IsNullOrEmpty(op.Name) ? "TLDCoop_Decoration" : op.Name,
                    m_Addressable = new AssetReferencePlaceable(op.Addr),
                    m_Position = op.Pos,
                    m_Rotation = Quaternion.Normalize(op.Rot),
                    m_Scale = op.Scale.sqrMagnitude > 1e-6f ? op.Scale : Vector3.one,
                };
                var p = Placeable.FindOrCreateAndDeserialize(op.Guid, data);
                if (Alive(p)) { CoopMod.Log($"Decor: built {ShortName(op.Name)} {Short(op.Guid)} from its addressable ({op})"); return p; }
                // the game may build it a moment later (addressables load): look again
                _pending[op.Guid] = (op, Time.realtimeSinceStartup + 1f, 0);
                CoopMod.Log($"Decor: {ShortName(op.Name)} {Short(op.Guid)} is being built, will look again");
                return null;
            }
            catch (Exception e) { CreateFailed++; Oops("build a piece", e); NotFoundOnce(op, "could not be built: " + e.Message); return null; }
        }

        private static readonly Dictionary<string, (Op Op, float Due, int Tries)> _pending = new();
        private static void PendingCreates(string scene, float now)
        {
            if (_pending.Count == 0) return;
            foreach (var g in new List<string>(_pending.Keys))
            {
                var (op, due, tries) = _pending[g];
                if (now < due) continue;
                if (op.Scene != scene) { _pending.Remove(g); continue; }
                var p = FindPlaceable(g, null, Vector3.zero, false);
                if (p != null)
                {
                    _pending.Remove(g);
                    Applying = true;
                    try { var di = DecoOf(p); Place(p, di, op); Created++; Remember(g, di, p); CoopMod.Log($"Decor: {ShortName(op.Name)} {Short(g)} is built now"); }
                    catch (Exception e) { Oops("finish building", e); }
                    finally { Applying = false; }
                }
                else if (tries >= 4) { _pending.Remove(g); CreateFailed++; NotFoundOnce(op, "the game did not build it"); }
                else _pending[g] = (op, now + 1.5f, tries + 1);
            }
        }

        // pieces hidden because a friend has them in the bag: kept hidden while we are here (the game may switch them on)
        private static readonly Dictionary<string, string> _hidden = new(); // guid -> scene

        private static bool ApplyGone(Op op, bool destroy, bool live)
        {
            if (HeldHere(op.Guid)) { Deferred++; CoopMod.Log($"Decor: {op} not applied: it is in our hands (our result goes out when it is set down)"); return false; }
            var p = FindPlaceable(op.Guid, op.Name, op.From, op.From != Vector3.zero);
            if (p == null) { Forget(op.Guid, true); return true; } // already gone here: that is the wanted end
            var di = DecoOf(p);
            if (InMyBag(di)) { Conflict(op, "it is in MY bag"); return false; }
            if (StateOf(p) == PlacementState.OnPlayer) { Forget(op.Guid, true); return true; } // not in this world already (a friend's bag)
            var go = p.gameObject;
            if (live && go.activeInHierarchy) GoneSound(op, go.transform.position, destroy);
            Hide(op.Guid, p, di, op.Scene);
            if (destroy)
            {
                try { PlaceableManager.Remove(p); Removed++; } catch (Exception e) { Oops("remove (manager)", e); }
                _hidden.Remove(op.Guid);
            }
            Forget(op.Guid, true);
            return true;
        }

        private static void Hide(string guid, Placeable p, DecorationItem di, string scene)
        {
            if (di != null) Sectors(di, false);
            var go = p.gameObject;
            try { PlaceableManager.SetActive(p, false); } catch (Exception e) { Oops("hide (manager)", e); }
            if (go.activeSelf) go.SetActive(false);
            _hidden[guid] = scene;
            Hidden++;
        }

        private static void Rehide(string scene)
        {
            if (_hidden.Count == 0) return;
            foreach (var kv in _hidden)
            {
                if (kv.Value != scene || HeldHere(kv.Key)) continue;
                try
                {
                    var p = FindPlaceable(kv.Key, null, Vector3.zero, false);
                    if (p == null || !p.gameObject.activeSelf) continue;
                    var di = DecoOf(p);
                    if (di != null && InMyBag(di)) continue;
                    Applying = true;
                    try { if (di != null) Sectors(di, false); p.gameObject.SetActive(false); } finally { Applying = false; }
                    CoopMod.Log($"Decor: {ShortName(FullName(p))} {Short(kv.Key)} came back on by itself: hidden again (a friend has it)");
                }
                catch (Exception e) { Oops("hide again", e); }
            }
        }

        private static void NotFoundOnce(Op op, string why)
        {
            NotFound++;
            if (_said.Add("nf:" + op.Guid + op.Kind)) CoopMod.Log($"Decor: {op}: not found here ({why})");
        }

        private static void Conflict(Op op, string why)
        {
            Conflicts++;
            CoopMod.Log($"Decor: CONFLICT {op}: {why} (two copies of one piece; left as it is)");
        }

        // ---- sounds of a friend's change, at the piece ----
        private static bool Near(Vector3 pos)
        {
            try { var me = GameManager.GetPlayerTransform(); return me != null && Vector3.Distance(me.position, pos) <= SoundRange; } catch { return false; }
        }

        private static void PlaceSound(DecorationItem di, Op op)
        {
            if (di == null || !Near(op.Pos)) return;
            try { var sm = GameManager.GetSafehouseManager(); if (sm != null) { sm.PlayPlaceAudio(di, ""); return; } }
            catch (Exception e) { Oops("place sound", e); }
            GameSound.PlayAt("decor:" + op.Actor, "PLAY_SAFEHOUSE_SCRIPTGAMEPLAY_PLACE", op.Pos);
        }

        private static void GoneSound(Op op, Vector3 pos, bool destroy)
        {
            if (!Near(pos)) return;
            GameSound.PlayAt("decor:" + op.Actor, destroy ? "PLAY_SAFEHOUSE_SCRIPTGAMEPLAY_DESTROY" : "PLAY_SAFEHOUSE_SCRIPTGAMEPLAY_STOW", pos);
        }

        // =====================================================================================================
        // containers holding decorations (the furniture workbench's result, decoration boxes)
        // =====================================================================================================
        internal static void OnBox(Container c, DecorationItem di, bool added)
        {
            if (!Shared() || Applying || c == null || !Alive(di)) return;
            try
            {
                if (!WorldSync.Settled()) return; // a region or a save being restored
                var me = GameManager.GetPlayerTransform();
                if (me == null || Vector3.Distance(me.position, c.transform.position) > BoxReach) return; // not this player's doing
                string scene = CoopMod.CurrentScene();
                var p = PlaceableOf(di);
                string g = GuidOf(di, p);
                string box = ItemSync.GuidOf(c.gameObject) ?? ""; // may be empty (a workbench's inner container): then found by its place
                if (string.IsNullOrEmpty(g)) { SayOnce("boxguid", "a decoration without a guid went into or out of a container: friends do not see it"); return; }
                var op = new Op { Actor = Net.LocalId, Scene = scene, Kind = added ? OpIntoBox : OpOutOfBox, Guid = g, Name = FullName(di), Addr = AddrOf(p), From = di.transform.position, Pos = c.transform.position, Rot = Quaternion.identity, Box = box, BoxPos = c.transform.position };
                Send(op);
                BoxOps++;
                Forget(g, true);
            }
            catch (Exception e) { Oops("container change", e); }
        }

        /// <summary>
        /// The container of a decoration change: by its guid, else the nearest one at that place. Never ItemSync.FindContainer:
        /// that one fills an unsearched container (the loot roll), which a decoration change must not do.
        /// </summary>
        private static Container FindBox(string guid, Vector3 pos)
        {
            if (!string.IsNullOrEmpty(guid))
            {
                try
                {
                    var go = PdidTable.GetGameObject(guid);
                    if (go != null) { var c = go.GetComponent<Container>() ?? go.GetComponentInChildren<Container>(true); if (c != null) return c; }
                }
                catch { }
            }
            Container best = null; float bestD = 0.75f;
            try
            {
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Container>())
                {
                    if (c == null) continue;
                    float d = Vector3.Distance(c.transform.position, pos);
                    if (d < bestD) { bestD = d; best = c; }
                }
            }
            catch (Exception e) { Oops("find container", e); }
            return best;
        }

        private static bool ApplyIntoBox(Op op)
        {
            var c = FindBox(op.Box, op.BoxPos);
            if (c == null) { NotFoundOnce(op, "container " + Short(op.Box) + " not here"); return false; }
            var list = c.m_DecorationItems;
            for (int i = 0; list != null && i < list.Count; i++) if (Alive(list[i]) && GuidOf(list[i], PlaceableOf(list[i])) == op.Guid) return true; // already in there
            var p = FindPlaceable(op.Guid, null, Vector3.zero, false);
            if (p == null)
            {
                if (string.IsNullOrEmpty(op.Addr)) { NotFoundOnce(op, "no addressable"); return false; }
                var build = new Op { Actor = op.Actor, Scene = op.Scene, Kind = OpPlaced, Guid = op.Guid, Name = op.Name, Addr = op.Addr, Pos = op.BoxPos, Rot = Quaternion.identity };
                p = Create(build);
                if (p == null) { _pending.Remove(op.Guid); NotFoundOnce(op, "could not be built for the container"); return false; }
                Created++;
            }
            var di = DecoOf(p);
            if (di == null) { NotFoundOnce(op, "not a decoration here"); return false; }
            if (InMyBag(di)) { Conflict(op, "it is in MY bag"); return false; }
            c.AddDecorationItem(di);
            if (p.gameObject.activeSelf) { Sectors(di, false); p.gameObject.SetActive(false); } // inside the container
            BoxOps++;
            return true;
        }

        private static bool ApplyOutOfBox(Op op)
        {
            var c = FindBox(op.Box, op.BoxPos);
            if (c == null) { NotFoundOnce(op, "container " + Short(op.Box) + " not here"); return false; }
            var list = c.m_DecorationItems;
            DecorationItem found = null;
            for (int i = 0; list != null && i < list.Count; i++) if (Alive(list[i]) && GuidOf(list[i], PlaceableOf(list[i])) == op.Guid) { found = list[i]; break; }
            if (found == null) return true; // not in there (any more): the wanted end
            c.RemoveDecorationItem(found);
            // now in the friend's hands or bag; where it is set down comes as its own change (until then kept off here)
            var p = PlaceableOf(found);
            if (p != null && Alive(found) && found.gameObject.activeSelf) Hide(op.Guid, p, found, op.Scene);
            else _hidden[op.Guid] = op.Scene;
            BoxOps++;
            return true;
        }

        // =====================================================================================================
        // clutter (junk) cleared, broken decorations repaired
        // =====================================================================================================
        private static float _lastJunkSent = -100f; private static string _lastJunkScene;

        internal static void OnJunk(bool fromMaybe)
        {
            if (!Shared() || Applying) return;
            try
            {
                if (!WorldSync.Settled()) return;
                // ClearJunk alone may also be the game restoring a cleared place: count it only in customise mode
                if (!fromMaybe && !_customizing) return;
                string scene = CoopMod.CurrentScene();
                float now = Time.realtimeSinceStartup;
                if (scene == _lastJunkScene && now - _lastJunkSent < 10f) return;
                _lastJunkScene = scene; _lastJunkSent = now;
                Send(new Op { Actor = Net.LocalId, Scene = scene, Kind = OpJunk });
                JunkOps++;
                _resnapAt = now + 1.5f; // the cleared pieces are not separate changes
            }
            catch (Exception e) { Oops("junk", e); }
        }
        private static float _resnapAt = -1f;

        private static bool ApplyJunk(Op op)
        {
            var jm = GameManager.GetJunkManager();
            if (jm == null) { NotFoundOnce(op, "no junk manager here"); return false; }
            if (jm.m_ClearedJunk) return true;
            jm.ClearJunk();
            JunkOps++;
            CoopMod.Log($"Decor: {NameOf(op.Actor)} cleared the clutter here: cleared here too");
            _resnapAt = Time.realtimeSinceStartup + 1.5f; // what it removed is not our change to send
            return true;
        }

        internal static void OnRepaired(BrokenDecorationInteraction b)
        {
            if (!Shared() || Applying || b == null) return;
            try
            {
                var go = b.gameObject;
                Send(new Op { Actor = Net.LocalId, Scene = CoopMod.CurrentScene(), Kind = OpRepaired, Guid = ItemSync.GuidOf(go) ?? "", Name = go.name ?? "", From = go.transform.position, Pos = go.transform.position });
                Repairs++;
            }
            catch (Exception e) { Oops("repair", e); }
        }

        private static bool ApplyRepaired(Op op)
        {
            var list = BrokenDecorationInteraction.s_BrokenDecorationItems;
            BrokenDecorationInteraction best = null; float bestD = 0.6f;
            string want = ItemSync.PrefabName2(op.Name);
            for (int i = 0; list != null && i < list.Count; i++)
            {
                var b = list[i];
                if (b == null) continue;
                var go = b.gameObject;
                if (!string.IsNullOrEmpty(op.Guid) && ItemSync.GuidOf(go) == op.Guid) { best = b; break; }
                if (ItemSync.PrefabName(go) != want) continue;
                float d = Vector3.Distance(go.transform.position, op.Pos);
                if (d < bestD) { bestD = d; best = b; }
            }
            if (best == null) { NotFoundOnce(op, "no such broken decoration here"); return false; }
            if (best.m_State == BrokenDecorationState.Repaired) return true;
            best.UpdateState(BrokenDecorationState.Repaired);
            Repairs++;
            CoopMod.Log($"Decor: {NameOf(op.Actor)} repaired {ShortName(op.Name)}: repaired here too");
            return true;
        }

        // =====================================================================================================
        // dropping a decoration from the bag: the game makes a decoration box that only this game would have. A friend who
        // stands in the same place holds a copy of it without the box, and if that friend leaves last, the copy handed on
        // has no box and the piece is lost for everybody. So the inventory's drop is not offered while a friend is here
        // (alone, or with friends elsewhere, it works as always: they get this place from us); placing works for everybody.
        // =====================================================================================================
        internal static bool DropBlocked()
        {
            try
            {
                if (_mod == null || _mod.Net.Mode == NetMode.Off || _mod.Items == null || !_mod.Items.SharedWorld) return false;
                // only a friend standing here NOW holds a copy of this place without the box; one who comes later gets ours
                string here = CoopMod.CurrentScene();
                foreach (var f in _mod.Players.Snapshot())
                    if (f.HasState && f.Age < 15f && f.Scene == here) return true;
                return false;
            }
            catch { return true; } // in doubt (co-op on, shared world): rather not
        }

        private static float _lastDropHud = -100f;
        internal static void SayDropBlocked()
        {
            DropsBlocked++;
            float now = Time.realtimeSinceStartup;
            if (now - _lastDropHud < 5f) return;
            _lastDropHud = now;
            CoopMod.Hud(L.T("Arkadaşın buradayken süs eşyası yere bırakılamaz: düzenleme modunda bir yere yerleştir", "While a friend is here, decorations can't be dropped: place them in customise mode instead"));
        }

        // =====================================================================================================
        // loose items that moved along with a friend's furniture
        // =====================================================================================================
        private static void ReceiveGear(byte from, NetDataReader r)
        {
            byte id = r.GetByte(); string scene = r.GetString(); int n = r.GetUShort();
            var items = new List<(string Guid, int Iid, string Prefab, Vector3 Old, Vector3 Pos, Quaternion Rot)>();
            for (int i = 0; i < n; i++)
                items.Add((r.GetString(), r.GetInt(), r.GetString(), GetV(r), GetV(r), new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat())));
            if (Net.Mode == NetMode.Host)
            {
                id = from;
                var w = Net.Begin(Msg.DecorGear);
                w.Put(id); w.Put(scene); w.Put((ushort)items.Count);
                foreach (var it in items) { w.Put(it.Guid); w.Put(it.Iid); w.Put(it.Prefab); PutV(w, it.Old); PutV(w, it.Pos); w.Put(it.Rot.x); w.Put(it.Rot.y); w.Put(it.Rot.z); w.Put(it.Rot.w); }
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (id == Net.LocalId || Network.RelayOnly || !CanApplyIn(scene)) return;
            GearItem[] all = null;
            int moved = 0;
            foreach (var it in items)
            {
                try
                {
                    GearItem gi = null;
                    if (!string.IsNullOrEmpty(it.Guid)) { try { var go = PdidTable.GetGameObject(it.Guid); if (go != null) gi = go.GetComponent<GearItem>(); } catch { } }
                    if (gi == null || gi.m_InPlayerInventory)
                    {
                        gi = null;
                        all ??= UnityEngine.Object.FindObjectsOfType<GearItem>();
                        float best = 0.75f;
                        foreach (var g in all)
                        {
                            if (g == null || g.m_InPlayerInventory || ItemSync.PrefabName(g.gameObject) != it.Prefab) continue;
                            if (it.Iid != 0 && g.m_InstanceID == it.Iid) { gi = g; break; }
                            float d = Vector3.Distance(g.transform.position, it.Old);
                            if (d < best) { best = d; gi = g; }
                        }
                    }
                    if (gi == null) { NotFound++; continue; }
                    ItemSync.Applying = true;
                    try { gi.transform.SetPositionAndRotation(it.Pos, Quaternion.Normalize(it.Rot)); } finally { ItemSync.Applying = false; }
                    moved++;
                }
                catch (Exception e) { Oops("move a loose item", e); }
            }
            GearMoved += moved;
            if (moved > 0) CoopMod.Log($"Decor: {moved} of {items.Count} loose item(s) moved along with {NameOf(id)}'s furniture");
        }

        // =====================================================================================================
        // presence (customise mode)
        // =====================================================================================================
        private static void ReceivePresence(byte from, NetDataReader r)
        {
            byte id = r.GetByte(); string scene = r.GetString(); bool on = r.GetBool();
            if (Net.Mode == NetMode.Host)
            {
                id = from;
                var w = Net.Begin(Msg.DecorPresence); w.Put(id); w.Put(scene); w.Put(on);
                Net.Send(w, DeliveryMethod.ReliableOrdered, from);
            }
            if (id == Net.LocalId) return;
            bool was = _friendsCustom.TryGetValue(id, out var wasScene) && wasScene == scene;
            if (on) _friendsCustom[id] = scene; else _friendsCustom.Remove(id);
            if (on && !was && scene == _scene && Shared())
                CoopMod.Hud(L.T($"{NameOf(id)} burayı düzenliyor", $"{NameOf(id)} is rearranging this place"));
        }

        // =====================================================================================================
        // claims: one pair of hands per piece. The host decides from ids alone (it may not have that place loaded):
        // the first asker wins; released when set down, on cancel, leaving the place, timeout and when the holder leaves.
        // =====================================================================================================
        private sealed class Claim { public byte By; public string Scene = ""; public float At; }
        private static readonly Dictionary<string, Claim> _claims = new();   // host: the table; clients: what the host told
        private static readonly HashSet<string> _myClaims = new();           // what this game asked for and holds

        private static void Ask(string guid, string scene)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (_myClaims.Add(guid)) ClaimsAsked++; // a refresh is not a new ask
            if (Net.Mode == NetMode.Host) { HostDecide(Net.LocalId, guid, scene); return; }
            var w = Net.Begin(Msg.DecorClaim);
            w.Put(ClAsk); w.Put(Net.LocalId); w.Put(scene ?? ""); w.Put(guid);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void Release(string guid, string scene)
        {
            _myClaims.Remove(guid);
            if (Net.Mode == NetMode.Host) { HostRelease(Net.LocalId, guid); return; }
            if (_claims.TryGetValue(guid, out var c) && c.By == Net.LocalId) _claims.Remove(guid);
            if (!Net.IsConnected) return;
            var w = Net.Begin(Msg.DecorClaim);
            w.Put(ClRelease); w.Put(Net.LocalId); w.Put(scene ?? ""); w.Put(guid);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void HostDecide(byte asker, string guid, string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (_claims.TryGetValue(guid, out var c) && c.By != asker && now - c.At < ClaimTtl)
            {
                ClaimsDenied++;
                if (asker == Net.LocalId) { if (_heldGuid == guid) Deny(c.By, "the host's table"); }
                else
                {
                    var w = Net.Begin(Msg.DecorClaim);
                    w.Put(ClDenied); w.Put(c.By); w.Put(scene ?? ""); w.Put(guid);
                    Net.SendTo(asker, w, DeliveryMethod.ReliableOrdered);
                }
                CoopMod.Log($"Decor: claim on {Short(guid)} by {NameOf(asker)} refused: {NameOf(c.By)} holds it");
                return;
            }
            bool fresh = c == null || c.By != asker;
            _claims[guid] = new Claim { By = asker, Scene = scene ?? "", At = now };
            if (fresh) { ClaimsGranted++; BroadcastClaim(ClHeld, asker, scene, guid); }
        }

        private static void HostRelease(byte by, string guid)
        {
            if (!_claims.TryGetValue(guid, out var c) || c.By != by) return;
            _claims.Remove(guid);
            BroadcastClaim(ClFree, by, c.Scene, guid);
        }

        private static void HostExpireClaims(float now)
        {
            if (_claims.Count == 0) return;
            var old = new List<string>();
            foreach (var kv in _claims) if (now - kv.Value.At >= ClaimTtl) old.Add(kv.Key);
            foreach (var g in old)
            {
                var c = _claims[g];
                if (c.By == Net.LocalId && _heldGuid == g) { c.At = now; continue; } // the host itself still holds it
                _claims.Remove(g);
                BroadcastClaim(ClFree, c.By, c.Scene, g);
                CoopMod.Log($"Decor: claim on {Short(g)} by {NameOf(c.By)} timed out");
            }
        }

        private static void BroadcastClaim(byte kind, byte who, string scene, string guid)
        {
            var w = Net.Begin(Msg.DecorClaim);
            w.Put(kind); w.Put(who); w.Put(scene ?? ""); w.Put(guid);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void ReceiveClaim(byte from, NetDataReader r)
        {
            byte kind = r.GetByte(); byte who = r.GetByte(); string scene = r.GetString(); string guid = r.GetString();
            float now = Time.realtimeSinceStartup;
            if (Net.Mode == NetMode.Host)
            {
                // a client asks or lets go for itself only
                // (r1) not for a player who has left meanwhile (an ask kept while the host loaded a region comes after the "left")
                if (kind == ClAsk) { if (Net.Remotes.ContainsKey(from)) HostDecide(from, guid, scene); }
                else if (kind == ClRelease) HostRelease(from, guid);
                return;
            }
            switch (kind)
            {
                case ClHeld:
                    _claims[guid] = new Claim { By = who, Scene = scene, At = now };
                    if (who == Net.LocalId) { ClaimsGranted++; break; }
                    if (_heldGuid == guid && !_heldFromBag) Deny(who, "the host gave it to them");
                    break;
                case ClFree:
                    if (_claims.TryGetValue(guid, out var c) && c.By == who) _claims.Remove(guid);
                    break;
                case ClDenied:
                    ClaimsDenied++;
                    _claims[guid] = new Claim { By = who, Scene = scene, At = now };
                    _myClaims.Remove(guid);
                    if (_heldGuid == guid) Deny(who, "the host said no");
                    break;
            }
        }
    }

    // =====================================================================================================
    // Harmony patches, applied by hand in DecorSync.ApplyPatches (each on its own). Every body starts with the cheap
    // mode check and never lets an exception reach the game.
    // =====================================================================================================
    internal static class DecorPatches
    {
        private static bool Off => CoopMod.Instance == null || CoopMod.Instance.Net == null || CoopMod.Instance.Net.Mode == NetMode.Off;

        internal static void PickupPost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnPickup(di); } catch { }
        }

        internal static void PlacePost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnMoment(di, "placed", 0.3f); } catch { }
        }

        internal static void StowPost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnMoment(di, "stowed", 0.3f); } catch { }
        }

        internal static void DestroyPost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnMoment(di, "destroyed", 0.5f); } catch { }
        }

        internal static void DropPost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnMoment(di, "dropped", 0.5f); } catch { }
        }

        internal static void CustomizePost()
        {
            if (Off) return;
            try { DecorSync.OnCustomizeHook(); } catch { }
        }

        internal static void InvAddPost(DecorationItem di, PlayerManager.InventoryInstantiateFlags flags)
        {
            if (Off || DecorSync.Applying) return;
            // the bag being restored from a save is not the player taking something
            // nor is a piece crafted straight into the bag (it was never in the world)
            try
            {
                const PlayerManager.InventoryInstantiateFlags notTaken = PlayerManager.InventoryInstantiateFlags.DeserializePlaceable
                    | PlayerManager.InventoryInstantiateFlags.CraftCompleted | PlayerManager.InventoryInstantiateFlags.CraftInProgress;
                if ((flags & notTaken) != 0) return;
                DecorSync.OnMoment(di, "into the bag", 0.3f);
            }
            catch { }
        }

        internal static void InvRemovePost(DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnMoment(di, "out of the bag", 0.6f); } catch { }
        }

        internal static void BoxAddPost(Container __instance, DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnBox(__instance, di, true); } catch { }
        }

        internal static void BoxRemovePost(Container __instance, DecorationItem di)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnBox(__instance, di, false); } catch { }
        }

        internal static void MaybeJunkPost(bool __result)
        {
            if (Off || DecorSync.Applying || !__result) return;
            try { DecorSync.OnJunk(true); } catch { }
        }

        internal static void JunkPost()
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnJunk(false); } catch { }
        }

        internal static void RepairPost(BrokenDecorationInteraction __instance)
        {
            if (Off || DecorSync.Applying) return;
            try { DecorSync.OnRepaired(__instance); } catch { }
        }

        /// <summary>The inventory's "drop" for a decoration is not offered in the shared world (see DecorSync.DropBlocked).</summary>
        internal static void CanDropPost(ref bool __result)
        {
            if (Off || !__result) return;
            try { if (DecorSync.DropBlocked()) __result = false; } catch { }
        }

        /// <summary>
        /// Skipping prefix, on purpose: a decoration dropped from the bag becomes a box that only this game has, so the piece
        /// could be lost for everybody when a friend's copy of the place is handed on. Only the inventory's drop is stopped;
        /// the game's own calls (death, recovery) are left alone.
        /// </summary>
        internal static bool OnDropDecorationPre()
        {
            if (Off) return true;
            try { if (DecorSync.DropBlocked()) { DecorSync.SayDropBlocked(); return false; } } catch { }
            return true;
        }
    }
}
