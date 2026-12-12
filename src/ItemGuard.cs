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
    /// 0.15 (wp9): nothing duplicated, nothing lost. The parts of the item sync that guard every item's way:
    ///   * The host settles a race: two players who reach for the same item (on the ground or in a container) at the same
    ///     moment both believe they have it. The host hears both; the first counts, the second is told to give it back
    ///     (Msg.ItemDenied: it leaves his bag with a short line on the screen) and nobody else hears of that second pick-up.
    ///   * An item taken into the look-at-it view and put back (or whose placing was called off) lies in the world again:
    ///     the friends, who were told it was taken, get it back.
    ///   * A dropped item travels as the game saves it (water left, calories, pages read, rounds, fuel), not only with
    ///     condition and amount; a client asks the host for the full state of what its ground list made plain.
    ///   * One shared id per item, even where the game's own id table does not keep it; a second "it is gone" for the same
    ///     id never removes a neighbour of the same kind, and an item that has another id is never taken for it.
    ///   * Arrows (where they come to rest; not while they stick in an animal), broken arrows and what quartering leaves on
    ///     the ground become shared items.
    ///   * Notes, postcards, recipe cards and other collectibles are personal: a friend taking his copy leaves yours.
    ///   * Other modules may claim the items whose moments they sync themselves (wp5: a pot on a cooking slot, charcoal).
    /// </summary>
    internal sealed partial class ItemSync
    {
        // ---- counters for the state dump ----
        internal int DropsSent, FullSent, GoneSent, PutBacks, ArrowsFired, ArrowsEmbedded, Adopted, MadeFull, MadePlain, SpawnsHeldBack;
        internal int DeniedByHost, LostRaces, TakenBack, FullAsked, FullAnswered, GuidAttachFailed, NewFromGame, RemovedHere, PersonalKept, SpawnsRefused;
        internal string LastDenied = "-", LastTakenBack = "-", AuditLast = "-";
        internal float AuditAt = -1f;
        internal int HooksOk, HooksWanted;
        private readonly HashSet<string> _saidGuard = new();

        private void InitGuard()
        {
            _net.OnMessage += OnGuardMessage;
            _net.OnRemoteLeft += id => { try { ForgetPlayer(id); } catch { } };
        }

        /// <summary>The connection is over: nothing of this session's claims, takes and ids is true any more.</summary>
        private void ResetGuard()
        {
            _claims.Clear(); _boxTakes.Clear(); _deniedFor.Clear(); _myTakes.Clear(); _myBoxTakes.Clear(); _denials.Clear();
            _ownGuids.Clear(); _madeByGuid.Clear(); _gone.Clear(); _handledIds.Clear();
            ResetGuardForScene();
        }

        /// <summary>A new scene: what was being followed in the last one is not there any more (ids and takes are kept:
        /// they belong to items, and items in the bag travel along).</summary>
        private void ResetGuardForScene()
        {
            _twins = null; _tracked.Clear(); _pendingDrops.Clear(); _takenWhilePlacing.Clear();
            _diffDepth = 0; _diffBefore = null;
        }

        // =====================================================================================
        // items whose moments another module syncs itself (wp5: a pot on a cooking slot, charcoal from a fire ...)
        // =====================================================================================
        private static readonly List<(string Who, Func<GearItem, bool> Owns)> _owners = new();
        private static readonly Dictionary<string, float> _handledIds = new(); // shared id -> until when (real time)
        private static readonly HashSet<string> _saidOwner = new();

        /// <summary>
        /// For other modules: an item for which owns(item) is true is left to that module. ItemSync never announces its
        /// pick-up, drop, placing or throw, and never removes or moves it because of a friend's item message. owns() is
        /// called on every pick-up, drop and throw: keep it cheap, never throw.
        /// </summary>
        internal static void AddOwner(string who, Func<GearItem, bool> owns) { if (owns != null) _owners.Add((who ?? "?", owns)); }

        /// <summary>For other modules: the item with this shared id is theirs for the next seconds (e.g. charcoal the moment
        /// it is made from a fire, before the game puts it into the bag).</summary>
        internal static void HandledElsewhere(string guid, float seconds = 30f)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (_handledIds.Count > 500) _handledIds.Clear();
            _handledIds[guid] = Time.realtimeSinceStartup + Mathf.Clamp(seconds, 1f, 3600f);
        }

        /// <summary>Not an item the item sync announces or removes: another module's (see AddOwner), or the game's own stand-in
        /// for something held (the first-person dummy of a carried body or travois).</summary>
        internal static bool OwnedElsewhere(GearItem gi)
        {
            if (gi == null) return false;
            try { if (gi.IsDummy()) return true; } catch { }
            if (_handledIds.Count > 0)
            {
                string id = null; try { id = GuidOf(gi.gameObject); } catch { }
                if (!string.IsNullOrEmpty(id) && _handledIds.TryGetValue(id, out var until))
                {
                    if (Time.realtimeSinceStartup < until) return true;
                    _handledIds.Remove(id);
                }
            }
            for (int i = 0; i < _owners.Count; i++)
            {
                try { if (_owners[i].Owns(gi)) return true; }
                catch (Exception e) { if (_saidOwner.Add(_owners[i].Who)) CoopMod.Log($"Items: the owner check of {_owners[i].Who} failed ({e.Message}): ignored (said once)"); }
            }
            return false;
        }

        // =====================================================================================
        // one shared id per item
        // =====================================================================================
        private readonly Dictionary<int, string> _ownGuids = new();        // Unity object id -> the id this game knows it by
        private readonly Dictionary<string, GearItem> _madeByGuid = new(); // shared id -> the item (made or named here)
        private readonly Dictionary<string, float> _gone = new();          // shared id -> when it was removed here

        /// <summary>The item's shared id: the game's own, else the one this game gave it (the game's table may not have
        /// kept it), else "".</summary>
        internal string KnownGuid(GameObject go)
        {
            var guid = GuidOf(go);
            if (!string.IsNullOrEmpty(guid)) return guid;
            int uid = 0; try { uid = go.GetInstanceID(); } catch { }
            return uid != 0 && _ownGuids.TryGetValue(uid, out var known) ? known : "";
        }

        /// <summary>The item's shared id; a new one if it has none. The same object always gets the same id, also when
        /// the game's table refused it (otherwise every further message about it would make one more copy elsewhere).</summary>
        internal string SharedIdFor(GameObject go)
        {
            var guid = KnownGuid(go);
            if (!string.IsNullOrEmpty(guid)) return guid;
            guid = System.Guid.NewGuid().ToString();
            try { ObjectGuid.MaybeAttachObjectGuidAndRegister(go, guid); } catch (Exception e) { if (_saidGuard.Add("attach")) CoopMod.Log("Attach guid: " + e.Message + " (said once)"); }
            if (GuidOf(go) != guid) { try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, guid); } catch { } }
            if (GuidOf(go) != guid)
            {
                GuidAttachFailed++;
                if (_saidGuard.Add("attach2")) CoopMod.Log($"The game did not keep the shared id of {PrefabName(go)}: the mod's own list is used for it (said once)");
            }
            Remember(go, guid);
            try { var gi = go.GetComponent<GearItem>(); if (gi != null) NoteMade(guid, gi); } catch { }
            return guid;
        }

        private void Remember(GameObject go, string guid)
        {
            int uid = 0; try { uid = go.GetInstanceID(); } catch { }
            if (uid == 0) return;
            if (_ownGuids.Count > 4000) _ownGuids.Clear();
            _ownGuids[uid] = guid;
        }

        private void NoteMade(string guid, GearItem gi)
        {
            if (string.IsNullOrEmpty(guid) || gi == null) return;
            if (_madeByGuid.Count > 4000) _madeByGuid.Clear();
            _madeByGuid[guid] = gi;
            _gone.Remove(guid);
            try { Remember(gi.gameObject, guid); } catch { }
        }

        private void ForgetMade(string guid) { if (!string.IsNullOrEmpty(guid)) _madeByGuid.Remove(guid); }

        /// <summary>The item this game made or named under that id, if it still exists (wherever it is now: check!).</summary>
        internal GearItem MadeHere(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !_madeByGuid.TryGetValue(guid, out var gi)) return null;
            if (Alive(gi)) return gi;
            _madeByGuid.Remove(guid);
            return null;
        }

        private void NoteGone(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (_gone.Count > 1000) _gone.Clear();
            _gone[guid] = Time.realtimeSinceStartup;
        }

        internal bool GoneLately(string guid) => !string.IsNullOrEmpty(guid) && _gone.TryGetValue(guid, out var at) && Time.realtimeSinceStartup - at < 120f;

        private static bool Alive(GearItem gi) { try { return gi != null && gi.gameObject != null; } catch { return false; } }

        internal static bool InLocalBag(GearItem gi)
        {
            try
            {
                if (gi == null) return false;
                if (gi.m_InPlayerInventory) return true;
                var inv = GameManager.GetInventoryComponent();
                var items = inv != null ? inv.m_Items : null;
                for (int i = 0; items != null && i < items.Count; i++)
                {
                    var g = items[i].m_GearItem;
                    if (g != null && g.Pointer == gi.Pointer) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool InContainer(GearItem g)
        {
            try { if (g.IsInsideContainer()) return true; } catch { }
            try { return g.m_InsideContainer; } catch { return false; }
        }

        /// <summary>Lying in the world right now: switched on, not carried, not in a container.</summary>
        private static bool LooseNow(GearItem g)
        {
            try
            {
                if (g == null || g.m_InPlayerInventory) return false;
                var go = g.gameObject;
                if (go == null || !go.activeInHierarchy) return false;
                if (InContainer(g)) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>Sticking in an animal or a carcass (an arrow): not a loose item anybody else could pick up.</summary>
        internal static bool Embedded(GearItem gi)
        {
            // (only arrows stick in things: everything else is answered without walking up the hierarchy)
            try { var a = gi.m_ArrowItem; if (a == null) return false; if (a.m_EmbeddedInAi != null) return true; } catch { return false; }
            try
            {
                var t = gi.transform.parent;
                if (t == null) return false;
                return t.GetComponentInParent<BaseAi>() != null || t.GetComponentInParent<BodyHarvest>() != null;
            }
            catch { return false; }
        }

        private static bool IsArrow(GearItem gi) { try { return gi != null && gi.m_ArrowItem != null; } catch { return false; } }

        /// <summary>Carried as a big item (a travois, a body on the shoulders): it moves with the player, it is not lying there.</summary>
        private static bool Carried(GearItem gi)
        {
            try { var b = gi.GetComponent<Il2CppTLD.BigCarry.BigCarryItem>(); return b != null && b.IsCarried; } catch { return false; }
        }

        private static bool BowInHands()
        {
            try { var pm = GameManager.GetPlayerManagerComponent(); var h = pm != null ? pm.m_ItemInHands : null; return h != null && h.m_BowItem != null; }
            catch { return false; }
        }

        /// <summary>A note, a postcard, a matchbook, a recipe card: a collectible every player reads and keeps for himself.</summary>
        internal static bool IsPersonal(GearItem gi) { try { return gi != null && gi.m_NarrativeCollectibleItem != null; } catch { return false; } }

        /// <summary>Units of that kind in the local bag (a stack counts its units).</summary>
        private static int BagUnits(Inventory inv, string prefab)
        {
            int n = 0;
            try
            {
                var items = inv != null ? inv.m_Items : null;
                for (int i = 0; items != null && i < items.Count; i++)
                {
                    var g = items[i].m_GearItem;
                    if (g != null && PrefabName(g.gameObject) == prefab) n += Math.Max(1, UnitsOf(g));
                }
            }
            catch { }
            return n;
        }

        // loose items, listed once for a burst of arriving items (a downed player's pile is 50 messages)
        private List<(GearItem Item, string Prefab, Vector3 Pos)> _twins; private float _twinsAt;

        /// <summary>The same kind of item lying on that very spot without any id, or null.</summary>
        private GearItem TwinWithoutId(string prefab, Vector3 pos, int units)
        {
            float now = Time.realtimeSinceStartup;
            if (_twins == null || now - _twinsAt > 1f)
            {
                _twinsAt = now;
                _twins = new List<(GearItem, string, Vector3)>();
                foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>())
                {
                    try { if (g == null || g.m_InPlayerInventory) continue; _twins.Add((g, PrefabName(g.gameObject), g.transform.position)); } catch { }
                }
            }
            for (int i = 0; i < _twins.Count; i++)
            {
                var (g, p, at) = _twins[i];
                if (p != prefab || (at - pos).sqrMagnitude > 0.08f * 0.08f) continue;
                if (!LooseNow(g) || Embedded(g)) continue;
                try { if (!string.IsNullOrEmpty(KnownGuid(g.gameObject))) continue; } catch { continue; }
                if (units > 0 && UnitsOf(g) != units) continue;
                _twins.RemoveAt(i);
                return g;
            }
            return null;
        }

        /// <summary>The item as the game writes it into a save, or "" (then condition and amount travel alone).</summary>
        private string FullState(GearItem gi)
        {
            try
            {
                var s = gi.SerializeToString() ?? "";
                return s.Length > 20000 ? "" : s;
            }
            catch (Exception e)
            {
                string n = "?"; try { n = PrefabName(gi.gameObject); } catch { }
                if (_saidGuard.Add("ser:" + n)) CoopMod.Log($"{n} could not be written out in full ({e.Message}): only condition and amount travel (said once per kind)");
                return "";
            }
        }

        /// <summary>Does this kind of item carry more than condition and amount (so a plain copy would be wrong)?</summary>
        private static bool HasInnerState(GearItem g)
        {
            try
            {
                return g.m_FoodItem != null || g.m_LiquidItem != null || g.m_ResearchItem != null || g.m_KeroseneLampItem != null
                    || g.m_GunItem != null || g.m_ClothingItem != null || g.m_FlashlightItem != null || g.m_EvolveItem != null
                    || g.m_InProgressCraftItem != null || g.m_MatchesItem != null || g.m_WaterSupply != null || g.m_BodyHarvest != null
                    || g.m_TorchItem != null || g.m_FlareItem != null || g.m_BowItem != null;
            }
            catch { return false; }
        }

        /// <summary>An item the friends were shown is not in the world after all. Marked "gone, not taken": the host
        /// does not count it as somebody's pick-up.</summary>
        private void SendGone(ItemRef r, string why)
        {
            if (Applying || !Active) return;
            if (GoneLately(r.Guid)) return; // a friend took it: everybody knows
            GoneSent++;
            CoopMod.Log($"{r.Prefab} {why}: the friends' copy is removed");
            var w = _net.Begin(Msg.ItemRemoved); w.Put(CoopMod.CurrentScene()); r.Write(w); w.Put(RemovedGone);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        // =====================================================================================
        // what this player took: put back? lost the race?
        // =====================================================================================
        private sealed class MyTake { public GearItem Item; public ItemRef Ref; public string Scene; public int Units, BagBefore, LooseSeen; public float At; public bool Done, Personal; }
        private readonly List<MyTake> _myTakes = new();
        private sealed class MyBoxTake { public string ContainerGuid, Prefab; public int Iid, Units, BagAfter; public float At; public bool ByHand; }
        private readonly List<MyBoxTake> _myBoxTakes = new();
        private sealed class Denial { public byte Kind, Winner; public string Guid, Prefab; public int Iid, Units; public float At; }
        private readonly List<Denial> _denials = new();
        private float _nextGuardTick;

        /// <summary>This player takes an item from the ground (called before it goes into the bag). False: this game is the
        /// host and a friend's take of the same item came first; it is given back here and nobody else is told.</summary>
        private bool NoteMyTake(GearItem gi, ItemRef r, float now, bool personal)
        {
            int units = 1; try { units = Math.Max(1, UnitsOf(gi)); } catch { }
            int before = 0; try { before = BagUnits(GameManager.GetInventoryComponent(), r.Prefab); } catch { }
            var t = new MyTake { Item = gi, Ref = r, Scene = CoopMod.CurrentScene(), Units = units, BagBefore = before, At = now, Personal = personal };
            _myTakes.Add(t);
            if (_myTakes.Count > 120) _myTakes.RemoveAt(0);
            if (_net.Mode != NetMode.Host || personal) return true;
            var key = ClaimKey(t.Scene, r);
            if (key == null) return true;
            if (_claims.TryGetValue(key, out var c) && c.By != _net.LocalId && now - c.At < ClaimSeconds(key))
            {
                // a friend's take of it arrived while it was still here (being looked at, say): the friend was first
                DeniedByHost++;
                LastDenied = FormattableString.Invariant($"{r.Prefab} (ground): the host itself was {now - c.At:0.00} s after player {c.By}");
                CoopMod.Log("Item guard: " + LastDenied + ": giving it back here");
                _denials.Add(new Denial { Kind = 0, Winner = c.By, Guid = r.Guid ?? "", Iid = r.InstanceId, Prefab = r.Prefab, Units = units, At = now });
                return false;
            }
            if (_claims.Count > 6000) _claims.Clear();
            _claims[key] = (_net.LocalId, now);
            return true;
        }

        /// <summary>It lies in the world again and was announced so: no put-back to look for any more.</summary>
        private void ForgetMyTake(GearItem gi)
        {
            foreach (var t in _myTakes) { try { if (!t.Done && t.Item != null && t.Item.Pointer == gi.Pointer) t.Done = true; } catch { } }
        }

        private bool DenialWaiting(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return false;
            foreach (var d in _denials) if (d.Kind == 0 && d.Guid == guid) return true;
            return false;
        }

        private bool DenialWaitingFor(MyTake t)
        {
            foreach (var d in _denials)
                if (d.Kind == 0 && (!string.IsNullOrEmpty(d.Guid) ? d.Guid == t.Ref.Guid : (d.Iid == t.Ref.InstanceId && d.Prefab == t.Ref.Prefab))) return true;
            return false;
        }

        private void TickGuard(float now)
        {
            if (now < _nextGuardTick) return;
            _nextGuardTick = now + 0.3f;
            if (_myTakes.Count == 0 && _denials.Count == 0) return;
            PlayerManager pm = null; try { pm = GameManager.GetPlayerManagerComponent(); } catch { }
            GearItem inspected = null; bool placing = false;
            try { if (pm != null && pm.IsInspectModeActive()) inspected = pm.GearItemBeingInspected(); } catch { }
            try { placing = pm != null && pm.IsInPlacementMode(); } catch { }
            string scene = CoopMod.CurrentScene();

            // ---- taken, but lying in the world again: put back from the look-at-it view, or a placing that was called off ----
            for (int i = 0; i < _myTakes.Count; i++)
            {
                var t = _myTakes[i];
                if (t.Done || now - t.At < 1f) continue;
                if (now - t.At > 180f || t.Scene != scene || !Alive(t.Item)) { t.Done = true; continue; } // merged into a stack, eaten, used
                bool inBag = false; try { inBag = t.Item.m_InPlayerInventory; } catch { }
                if (inBag) { t.Done = true; continue; }
                try { if (inspected != null && inspected.Pointer == t.Item.Pointer) { t.LooseSeen = 0; continue; } } catch { }
                if (placing) { t.LooseSeen = 0; continue; }                            // the place hook tells where it ends up
                if (Carried(t.Item)) { t.LooseSeen = 0; continue; }                    // a travois or body on the shoulders is not put back
                if (!LooseNow(t.Item)) { t.LooseSeen = 0; continue; }
                if (++t.LooseSeen < 2) continue;
                t.Done = true;
                if (DenialWaitingFor(t)) continue; // the host gave it to somebody else: it is taken away below, not announced
                PutBacks++;
                CoopMod.Log($"{t.Ref.Prefab} was taken but lies in the world again (put back): the friends get it back");
                OnLocalDrop(t.Item, false, true);
            }

            // ---- the host's "somebody was first": give it back ----
            if (_denials.Count == 0) return;
            if (!WorldSync.InGame() || WorldSync.Loading()) return;
            for (int i = _denials.Count - 1; i >= 0; i--)
            {
                var d = _denials[i];
                // still looking at it, or placing something: wait until it is in the bag or back in the world (a minute at most)
                bool busy = false;
                try { busy = now - d.At < 60f && (placing || (inspected != null && (KnownGuid(inspected.gameObject) == d.Guid || (string.IsNullOrEmpty(d.Guid) && PrefabName(inspected.gameObject) == d.Prefab)))); } catch { }
                if (busy) continue;
                _denials.RemoveAt(i);
                try { TakeBack(d, pm); }
                catch (Exception e) { CoopMod.Log($"Giving back {d.Prefab}: {e.Message}"); }
            }
        }

        /// <summary>The host gave the item to the player who was first: take this game's copy away again. Only what this game
        /// itself reported as taken is ever touched, and only as much as provably came into the bag.</summary>
        private void TakeBack(Denial d, PlayerManager pm)
        {
            var inv = GameManager.GetInventoryComponent();
            GearItem obj = null; int units = Math.Max(1, d.Units), stackUnits = 0; string how; bool proof = false;
            if (d.Kind == 0)
            {
                MyTake rec = null;
                for (int i = _myTakes.Count - 1; i >= 0 && rec == null; i--)
                {
                    var t = _myTakes[i];
                    if (!string.IsNullOrEmpty(d.Guid) ? t.Ref.Guid == d.Guid : (t.Ref.InstanceId == d.Iid && t.Ref.Prefab == d.Prefab)) rec = t;
                }
                if (rec != null)
                {
                    proof = true; units = rec.Units; rec.Done = true;
                    if (Alive(rec.Item)) obj = rec.Item;
                    // merged into a stack in the bag (the picked-up object is gone): as many units as came into the bag since.
                    // Only right after the take and in the same scene (a late answer could otherwise hit other things taken since).
                    else if (rec.Scene == CoopMod.CurrentScene() && Time.realtimeSinceStartup - rec.At < 30f) stackUnits = Math.Min(units, BagUnits(inv, d.Prefab) - rec.BagBefore);
                }
            }
            else
            {
                MyBoxTake rec = null;
                for (int i = _myBoxTakes.Count - 1; i >= 0 && rec == null; i--)
                {
                    var t = _myBoxTakes[i];
                    if (t.Prefab == d.Prefab && (string.IsNullOrEmpty(d.Guid) || string.IsNullOrEmpty(t.ContainerGuid) || t.ContainerGuid == d.Guid) && (d.Iid == 0 || t.Iid == d.Iid)) rec = t;
                }
                if (rec != null)
                {
                    proof = true; units = rec.Units; _myBoxTakes.Remove(rec);
                    // the item keeps the game's number when it goes from the container into the bag
                    if (d.Iid != 0 && inv != null) obj = BagItem(inv, d.Prefab, d.Iid);
                    if (obj == null && rec.ByHand) stackUnits = Math.Min(units, BagUnits(inv, d.Prefab) - (rec.BagAfter - units));
                }
            }
            string winner = NameOf(d.Winner);
            if (!proof)
            {
                LastTakenBack = $"{d.Prefab}: the host says player {d.Winner} was first, but this game has no record of taking it: nothing touched";
                CoopMod.Log("Item guard: " + LastTakenBack);
                return;
            }
            string shown = d.Prefab;
            try { if (obj != null && !string.IsNullOrEmpty(obj.DisplayName)) shown = obj.DisplayName; } catch { }
            bool touched = true;
            bool was = Applying; Applying = true; // none of this is news for the friends
            try
            {
                if (obj != null && !InLocalBag(obj))
                {
                    // put back meanwhile: it lies in this game's world only
                    Untrack(obj);
                    try { GearManager.DestroyGearObject(obj); } catch { }
                    how = "removed from the ground here (it had been put back)";
                }
                else if (obj != null)
                {
                    int has = Math.Max(1, UnitsOf(obj));
                    if (has > units) { SetUnits(obj, has - units); how = $"{units} of {has} taken out of the stack"; }
                    else { RemoveWhole(obj, pm, inv); how = "taken out of the bag"; }
                }
                else if (stackUnits > 0)
                {
                    int n = TakeUnitsOut(inv, d.Prefab, stackUnits, pm);
                    how = $"{n} taken out of the stack(s) in the bag";
                    touched = n > 0;
                }
                else { how = "not in the bag any more (used, dropped or put away meanwhile): nothing touched"; touched = false; }
            }
            finally { Applying = was; }
            try { var p = InterfaceManager.GetPanel<Panel_Inventory>(); if (p != null && p.IsEnabled()) p.RefreshTable(); } catch { }
            LostRaces++; if (touched) TakenBack++;
            LastTakenBack = $"{d.Prefab} x{units} ({(d.Kind == 0 ? "ground" : "container")}): player {d.Winner} was first; {how}";
            CoopMod.Log("Item guard: " + LastTakenBack);
            try { HUDMessage.AddMessage(L.T($"{shown}: {winner} senden önce aldı", $"{shown}: {winner} got to it first"), 4f, true, true); } catch { }
        }

        private string NameOf(byte id)
        {
            try { if (_net.Remotes.TryGetValue(id, out var info) && !string.IsNullOrEmpty(info.Name)) return info.Name; } catch { }
            return L.T($"Oyuncu {id}", $"Player {id}");
        }

        private static GearItem BagItem(Inventory inv, string prefab, int iid)
        {
            try
            {
                var items = inv.m_Items;
                for (int i = 0; items != null && i < items.Count; i++)
                {
                    var g = items[i].m_GearItem;
                    if (g != null && g.m_InstanceID == iid && PrefabName(g.gameObject) == prefab) return g;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Take n units of that kind out of the bag, smallest stack first. Returns how many came out.</summary>
        private static int TakeUnitsOut(Inventory inv, string prefab, int n, PlayerManager pm)
        {
            int left = n;
            for (int guard = 0; guard < 16 && left > 0 && inv != null; guard++)
            {
                GearItem best = null; int bestUnits = int.MaxValue;
                try
                {
                    var items = inv.m_Items;
                    for (int i = 0; items != null && i < items.Count; i++)
                    {
                        var g = items[i].m_GearItem;
                        if (g == null || PrefabName(g.gameObject) != prefab) continue;
                        int u = Math.Max(1, UnitsOf(g));
                        if (u < bestUnits) { bestUnits = u; best = g; }
                    }
                }
                catch { }
                if (best == null) break;
                if (bestUnits > left) { SetUnits(best, bestUnits - left); left = 0; }
                else { RemoveWhole(best, pm, inv); left -= bestUnits; }
            }
            return n - left;
        }

        private static void SetUnits(GearItem g, int units)
        {
            try { var st = g.GetStackableItem(); if (st != null) st.m_Units = units; } catch { }
        }

        /// <summary>Out of the hands and the bag and gone (the calls the hand-over uses for the giver's item).</summary>
        private static void RemoveWhole(GearItem gi, PlayerManager pm, Inventory inv)
        {
            try { if (pm != null && pm.m_ItemInHands != null && pm.m_ItemInHands.Pointer == gi.Pointer) pm.UnequipItemInHandsSkipAnimation(); } catch { }
            try { gi.gameObject.SetActive(false); } catch { }
            try { if (inv != null) inv.RemoveGear(gi.gameObject, true); } catch { }
            try { GearManager.DestroyGearObject(gi); } catch { }
            try { if (pm != null && pm.m_LastUnequippedItem != null && pm.m_LastUnequippedItem.Pointer == gi.Pointer) pm.ClearLastUnequippedItem(); } catch { }
        }

        // =====================================================================================
        // the host decides (from the ids in the messages alone: the host need not have that scene loaded)
        // =====================================================================================
        private readonly Dictionary<string, (byte By, float At)> _claims = new();
        private readonly List<(string Box, string Prefab, int Iid, byte By, float At)> _boxTakes = new();
        private readonly Dictionary<string, (byte By, float At)> _deniedFor = new(); // shared id -> the player told to give it back

        // A claim only settles the moment of a pick-up: who was first. It ends when the item lies in the world again (any
        // drop of it) or after this time. (A player who leaves keeps what he took, so his claims stay until they run out:
        // releasing them would let a late second taker keep a copy of what the leaver carries away.)
        private static float ClaimSeconds(string key) => key[0] == 'g' ? 120f : 30f;

        private static string ClaimKey(string scene, ItemRef r)
        {
            if (!string.IsNullOrEmpty(r.Guid)) return "g:" + r.Guid;
            // no shared id: the game's own number (two games that loaded the same save agree on it)
            return r.InstanceId != 0 ? $"i:{scene}:{r.Prefab}:{r.InstanceId}" : null;
        }

        /// <summary>The item lies in the world again: whoever picks it up next is first.</summary>
        private void ClaimCleared(string guid)
        {
            if (_net.Mode != NetMode.Host || string.IsNullOrEmpty(guid)) return;
            _claims.Remove("g:" + guid);
            _deniedFor.Remove(guid);
        }

        private void ForgetPlayer(byte id)
        {
            // (only the short container notes of a player who left go; see ClaimSeconds)
            _boxTakes.RemoveAll(t => t.By == id);
        }

        private static string BoxKey(string guid, Vector3 p) => !string.IsNullOrEmpty(guid) ? guid : $"{p.x:0.0},{p.y:0.0},{p.z:0.0}";

        /// <summary>Host: a client's message about an item. False = it lost a race: it is told so and the message goes
        /// no further. Reads ahead in the message and puts the reader back.</summary>
        private bool HostAllows(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.ItemRemoved && msg != Msg.ItemSpawned && msg != Msg.ContainerItemRemoved) return true;
            int start = r.Position;
            float now = Time.realtimeSinceStartup;
            try
            {
                if (msg == Msg.ItemSpawned)
                {
                    r.GetString(); string guid = r.GetString(); string prefab = r.GetString();
                    if (string.IsNullOrEmpty(guid)) return true;
                    // the loser of a race putting back the copy he was told to give back: the winner has that item
                    if (_deniedFor.TryGetValue(guid, out var dn) && dn.By == from && now - dn.At < 600f
                        && _claims.TryGetValue("g:" + guid, out var owner) && owner.By != from)
                    {
                        SpawnsRefused++;
                        CoopMod.Log($"Item guard: player {from} put back the {prefab} that player {owner.By} got first: not passed on");
                        return false;
                    }
                    ClaimCleared(guid);
                    return true;
                }
                if (msg == Msg.ItemRemoved)
                {
                    string scene = r.GetString(); var it = ItemRef.Read(r);
                    byte kind = r.AvailableBytes >= 1 ? r.GetByte() : RemovedTaken;
                    if (kind != RemovedTaken) return true; // "it is gone", or a collectible everybody keeps for himself: no race
                    var key = ClaimKey(scene, it);
                    if (key == null) return true;
                    if (_claims.TryGetValue(key, out var c) && c.By != from && now - c.At < ClaimSeconds(key))
                    {
                        DeniedByHost++;
                        LastDenied = FormattableString.Invariant($"{it.Prefab} (ground): player {from} was {now - c.At:0.00} s after player {c.By}");
                        CoopMod.Log("Item guard: " + LastDenied + ": told to give it back");
                        if (!string.IsNullOrEmpty(it.Guid)) { if (_deniedFor.Count > 2000) _deniedFor.Clear(); _deniedFor[it.Guid] = (from, now); }
                        SendDenied(from, 0, c.By, scene, it.Guid, it.InstanceId, it.Prefab, 0);
                        return false;
                    }
                    if (_claims.Count > 6000) _claims.Clear();
                    _claims[key] = (from, now);
                    return true;
                }
                // a container item taken out
                {
                    string scene = r.GetString(), cguid = r.GetString();
                    var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    string prefab = r.GetString(); int iid = r.GetInt(); r.GetFloat(); int units = r.GetInt();
                    bool partOfStack = r.AvailableBytes >= 1 && r.GetByte() == 1;
                    if (partOfStack) return true; // a stack split (its rest follows as an "added"): not settled here
                    // the host's own change to that container, made since its last look, is counted first
                    bool here = WorldSync.InGame() && scene == CoopMod.CurrentScene() && _appliedScene == scene && now >= _sceneReadyAt;
                    if (here) PreDiff(cguid, pos);
                    string box = scene + "|" + BoxKey(cguid, pos);
                    _boxTakes.RemoveAll(t => now - t.At > 3f);
                    bool raced = false; byte winner = 0; bool sameNumber = false;
                    foreach (var t in _boxTakes)
                        if (t.Box == box && t.Prefab == prefab && t.By != from) { raced = true; winner = t.By; if (iid != 0 && t.Iid == iid) sameNumber = true; }
                    bool deny = false;
                    if (raced)
                    {
                        // the same numbered item taken twice; or, with the container in front of the host, none of that kind
                        // left in it (the first taker's change is already applied here)
                        if (sameNumber) deny = true;
                        else if (here)
                        {
                            var c = FindContainer(cguid, pos);
                            if (c != null && !Take(c).Exists(s => s.Prefab == prefab)) deny = true;
                        }
                    }
                    if (deny)
                    {
                        DeniedByHost++;
                        LastDenied = $"{prefab} (container): player {from} took it right after player {winner}";
                        CoopMod.Log("Item guard: " + LastDenied + ": told to give it back");
                        SendDenied(from, 1, winner, scene, cguid, iid, prefab, units);
                        return false;
                    }
                    _boxTakes.Add((box, prefab, iid, from, now));
                    return true;
                }
            }
            finally { r.SetPosition(start); }
        }

        private void SendDenied(byte to, byte kind, byte winner, string scene, string guid, int iid, string prefab, int units)
        {
            var w = _net.Begin(Msg.ItemDenied);
            w.Put(kind); w.Put(winner); w.Put(scene ?? ""); w.Put(guid ?? ""); w.Put(iid); w.Put(prefab ?? ""); w.Put(units);
            _net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>This game took something out of a container (seen by the container watcher).</summary>
        private void NoteBoxTake(Container c, Snap it)
        {
            float now = Time.realtimeSinceStartup;
            string guid = GuidOf(c.gameObject) ?? ""; var pos = c.transform.position;
            if (_net.Mode == NetMode.Host)
            {
                _boxTakes.RemoveAll(t => now - t.At > 3f);
                _boxTakes.Add((CoopMod.CurrentScene() + "|" + BoxKey(guid, pos), it.Prefab, it.Iid, _net.LocalId, now));
                return;
            }
            int after = 0; try { after = BagUnits(GameManager.GetInventoryComponent(), it.Prefab); } catch { }
            _myBoxTakes.RemoveAll(t => now - t.At > 30f);
            _myBoxTakes.Add(new MyBoxTake { ContainerGuid = guid, Prefab = it.Prefab, Iid = it.Iid, Units = Math.Max(1, it.Units), BagAfter = after, At = now, ByHand = _wasOpen });
        }

        /// <summary>Before a friend's change to a watched container is settled or applied here: this game's own change to
        /// it, made since the last look, is noticed and sent first (so the two never hide each other).</summary>
        private void PreDiff(string guid, Vector3 pos)
        {
            if (Applying || !Active) return;
            Container c = null;
            try
            {
                if (!string.IsNullOrEmpty(guid)) { var go = PdidTable.GetGameObject(guid); if (go != null) c = go.GetComponent<Container>(); }
                if (c == null && _all != null)
                {
                    float best = 0.6f;
                    foreach (var cand in _all)
                    {
                        if (cand == null) continue;
                        float d = Vector3.Distance(cand.transform.position, pos);
                        if (d < best) { best = d; c = cand; }
                    }
                }
            }
            catch { return; }
            if (c == null || !_known.TryGetValue(c.Pointer, out var old)) return;
            try { if (c.m_SearchInProgress) return; } catch { return; }
            _known[c.Pointer] = Diff(c, old);
        }

        private void OnGuardMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.ItemDenied && msg != Msg.ItemStateAsk) return;
            try
            {
                if (msg == Msg.ItemDenied)
                {
                    if (_net.Mode != NetMode.Client || !_worldShared()) return;
                    var d = new Denial { Kind = r.GetByte(), Winner = r.GetByte(), At = Time.realtimeSinceStartup };
                    r.GetString(); d.Guid = r.GetString(); d.Iid = r.GetInt(); d.Prefab = r.GetString(); d.Units = r.GetInt();
                    CoopMod.Log($"Item guard: the host says player {d.Winner} had the {d.Prefab} first: giving it back");
                    if (_denials.Count > 200) _denials.RemoveAt(0);
                    _denials.Add(d);
                    return;
                }
                // a client wants some of the host's loose items in full
                if (_net.Mode != NetMode.Host || !_worldShared()) return;
                string scene = r.GetString(); int n = r.GetInt();
                if (n < 0 || n > 400) return;
                var ids = new List<string>(n);
                for (int i = 0; i < n; i++) ids.Add(r.GetString());
                if (!WorldSync.InGame() || scene != CoopMod.CurrentScene()) return;
                int sent = 0;
                foreach (var id in ids)
                {
                    try
                    {
                        GearItem gi = null;
                        try { var go = PdidTable.GetGameObject(id); if (go != null) gi = go.GetComponent<GearItem>(); } catch { }
                        if (gi == null) gi = MadeHere(id);
                        if (gi == null || InLocalBag(gi) || InContainer(gi)) continue;
                        string data = FullState(gi);
                        if (data.Length == 0) continue;
                        var go2 = gi.gameObject; var p = go2.transform.position; var q = go2.transform.rotation;
                        // (the layout of Msg.ItemSpawned, as OnLocalDrop writes it)
                        var w = _net.Begin(Msg.ItemSpawned);
                        w.Put(scene); w.Put(id); w.Put(PrefabName(go2));
                        w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
                        w.Put(gi.CurrentHP); w.Put(UnitsOf(gi));
                        w.Put((byte)0); w.Put("");      // a lit light comes with its own drop message
                        w.Put(data); w.Put((byte)1);    // 1: replace the plain copy made from the ground list
                        _net.SendTo(from, w, DeliveryMethod.ReliableOrdered);
                        sent++;
                    }
                    catch { }
                }
                FullAnswered += sent;
                CoopMod.Log($"Ground items: sent {sent} of the {n} item(s) player {from} asked for in full");
            }
            catch (Exception e) { CoopMod.Log($"Item guard message {msg}: {e.Message}"); }
        }

        /// <summary>Client: ask the host for these loose items (by shared id) as the game saves them.</summary>
        private void AskFull(string scene, List<string> ids)
        {
            if (ids == null || ids.Count == 0 || _net.Mode != NetMode.Client) return;
            for (int at = 0; at < ids.Count; at += 150)
            {
                int n = Math.Min(150, ids.Count - at);
                var w = _net.Begin(Msg.ItemStateAsk); w.Put(scene); w.Put(n);
                for (int i = 0; i < n; i++) w.Put(ids[at + i]);
                _net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            FullAsked += ids.Count;
        }

        // =====================================================================================
        // items the game itself puts into the world (a broken arrow, quarters, hide and guts)
        // =====================================================================================
        private HashSet<IntPtr> _diffBefore; private int _diffDepth; private float _diffSince;

        /// <summary>Before a game call that makes loose items: note what is there now.</summary>
        internal void DiffBegin()
        {
            float now = Time.realtimeSinceStartup;
            if (_diffDepth > 0 && now - _diffSince > 5f) { _diffDepth = 0; _diffBefore = null; } // a call that threw never ended
            if (_diffDepth++ > 0) return;
            _diffSince = now;
            _diffBefore = null;
            if (Applying || !Active) return;
            try
            {
                var set = new HashSet<IntPtr>();
                foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>()) if (g != null) set.Add(g.Pointer);
                _diffBefore = set;
            }
            catch { }
        }

        /// <summary>After it: every loose item that was not there before is shared where it comes to rest.</summary>
        internal void DiffEnd(string why)
        {
            if (_diffDepth > 0) _diffDepth--;
            if (_diffDepth > 0 || _diffBefore == null) return;
            var before = _diffBefore; _diffBefore = null;
            if (Applying || !Active) return;
            int n = 0; string names = "";
            foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>())
            {
                if (g == null || before.Contains(g.Pointer) || !LooseNow(g) || Embedded(g)) continue;
                n++; if (n <= 8) names += PrefabName(g.gameObject) + " ";
                TrackSilently(g, why);
            }
            NewFromGame += n;
            if (n > 0) CoopMod.Log($"{why}: {n} new item(s) in the world, shared once they lie still: {names.Trim()}");
        }

        internal void OnArrowFired(ArrowItem arrow)
        {
            if (Applying || !Active || arrow == null) return;
            GearItem gi = null; try { gi = arrow.GetComponent<GearItem>(); } catch { }
            if (gi == null) return;
            ArrowsFired++;
            CoopMod.Log("Shot an arrow: shown to the friends where it comes to rest");
            TrackSilently(gi, "arrow");
        }

        /// <summary>An item the game made at the player's feet (no drop from the bag): shared where it comes to rest.</summary>
        internal void OnMadeAtFeet(GearItem gi)
        {
            if (Applying || !Active || gi == null) return;
            try
            {
                var me = GameManager.GetPlayerTransform();
                if (me == null || (gi.transform.position - me.position).sqrMagnitude > 4f * 4f) return; // not this player's doing
            }
            catch { return; }
            TrackSilently(gi, "made at the feet");
        }

        // =====================================================================================
        // hooks (applied by hand, one by one) and test commands
        // =====================================================================================
        private static bool Off => Instance == null || Instance._net.Mode == NetMode.Off;
        private static void H_ArrowFire(ArrowItem __instance) { if (Off) return; try { Instance.OnArrowFired(__instance); } catch { } }
        private static void H_DiffBegin() { if (Off) return; try { Instance.DiffBegin(); } catch { } }
        private static void H_ArrowBroke() { if (Off) return; try { Instance.DiffEnd("An arrow broke"); } catch { } }
        private static void H_Quartered() { if (Off) return; try { Instance.DiffEnd("Quartering"); } catch { } }
        private static void H_AtFeet(GearItem __result) { if (Off) return; try { Instance.OnMadeAtFeet(__result); } catch { } }

        /// <summary>Called once from CoopMod (one line under the WP9 marker): hooks and test commands.</summary>
        internal static void Install(CoopMod mod)
        {
            var me = Instance;
            if (me == null || mod == null) return;
            var h = mod.HarmonyInstance;
            var t = typeof(ItemSync);
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            void Hook(Type type, string name, Type[] args, string prefix, string postfix, bool optional = false)
            {
                me.HooksWanted++;
                try
                {
                    var target = AccessTools.Method(type, name, args);
                    if (target == null) { if (!optional) CoopMod.Log($"Items: {type.Name}.{name} is not in this game version: that path is not hooked"); else me.HooksWanted--; return; }
                    HookGuard.Patch(h, target,
                        prefix != null ? new HarmonyMethod(t.GetMethod(prefix, F)) : null,
                        postfix != null ? new HarmonyMethod(t.GetMethod(postfix, F)) : null);
                    me.HooksOk++;
                }
                catch (Exception e) { CoopMod.Log($"Items: hook {type.Name}.{name}: {e.Message}"); }
            }
            // a shot arrow becomes an item in the world; a broken one leaves its pieces
            Hook(typeof(ArrowItem), "Fire", new[] { typeof(float) }, null, nameof(H_ArrowFire));
            Hook(typeof(ArrowItem), "Break", Type.EmptyTypes, nameof(H_DiffBegin), nameof(H_ArrowBroke));
            // quartering: the quarters, the hide and the guts appear around the carcass (the outer call counts, nested ones wait)
            Hook(typeof(Panel_BodyHarvest), "QuarterSuccessful", Type.EmptyTypes, nameof(H_DiffBegin), nameof(H_Quartered));
            Hook(typeof(Panel_BodyHarvest), "SpawnQuarters", Type.EmptyTypes, nameof(H_DiffBegin), nameof(H_Quartered));
            Hook(typeof(Panel_BodyHarvest), "SpawnHideAndGutsAfterQuarter", Type.EmptyTypes, nameof(H_DiffBegin), nameof(H_Quartered));
            // items the game lays at the player's feet itself (no drop from the bag): 2.55 takes a prefab, 2.60 a name
            Hook(typeof(PlayerManager), "InstantiateItemAtPlayersFeet", new[] { typeof(GearItem), typeof(int) }, null, nameof(H_AtFeet), optional: true);
            Hook(typeof(PlayerManager), "InstantiateItemAtPlayersFeet", new[] { typeof(string), typeof(int) }, null, nameof(H_AtFeet), optional: true);
            Hook(typeof(PlayerManager), "InstantiateItemAtPlayersFeet", new[] { typeof(AssetReferenceGearItem), typeof(int) }, null, nameof(H_AtFeet), optional: true);
            CoopMod.Log($"Items: {me.HooksOk} of {me.HooksWanted} extra hooks in place");

            TestHarness.AddState("items", () => me.GuardState());
            TestHarness.AddState("items_last", () => $"denied=[{me.LastDenied}] taken_back=[{me.LastTakenBack}] audit=[{me.AuditLast}]");
            TestHarness.Register("items", me.ItemsCmd);
        }

        internal string GuardState() =>
            $"hooks={HooksOk}/{HooksWanted} takes_sent={TakesSent} drops_sent={DropsSent} full_sent={FullSent} gone_sent={GoneSent} put_backs={PutBacks} removed_here={RemovedHere}"
            + $" arrows={ArrowsFired} arrows_in_animals={ArrowsEmbedded} from_game={NewFromGame} tracked={_tracked.Count}"
            + $" made_full={MadeFull} made_plain={MadePlain} adopted={Adopted} held_back={SpawnsHeldBack} full_asked={FullAsked} full_answered={FullAnswered}"
            + $" denied_by_host={DeniedByHost} spawns_refused={SpawnsRefused} lost_races={LostRaces} taken_back={TakenBack} waiting_denials={_denials.Count} claims={_claims.Count}"
            + $" personal_kept={PersonalKept} owners={_owners.Count} id_not_kept={GuidAttachFailed} queued={QueuedCount()}";

        private int QueuedCount() { int n = 0; foreach (var kv in _queued) n += kv.Value.Count; return n; }

        // ---- the harness: items [state] | audit [prefab] | twins [metres] | pile [metres] | race <prefab> | putback <prefab> ----
        private TestHarness.Res ItemsCmd(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "state";
            if (sub == "state") return TestHarness.Ok(GuardState());
            if (!WorldSync.InGame()) return TestHarness.Fail("not in game");
            var me = GameManager.GetPlayerTransform(); var pm = GameManager.GetPlayerManagerComponent();
            if (me == null || pm == null) return TestHarness.Fail("no player");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            switch (sub)
            {
                case "twins":
                {
                    float r = a.Length > 1 && float.TryParse(a[1], System.Globalization.NumberStyles.Float, inv, out var v) ? v : 0.03f;
                    string res = Twins(r);
                    return res.StartsWith("twins=0 ") ? TestHarness.Ok(res) : TestHarness.Fail(res);
                }
                case "pile":
                {
                    float r = a.Length > 1 && float.TryParse(a[1], System.Globalization.NumberStyles.Float, inv, out var v) ? v : 4f;
                    return TestHarness.Ok(Pile(me.position, r));
                }
                case "audit":
                {
                    string filter = a.Length > 1 ? a[1] : null;
                    if (_net.Mode != NetMode.Client) return TestHarness.Ok("this game is the host (its list is the truth): " + GroundSummary(filter) + " | " + Twins(0.03f));
                    if (!Active) return TestHarness.Fail("item sync is off here");
                    string scene = CoopMod.CurrentScene();
                    _auditWanted = true; _auditFilter = filter; float asked = Time.realtimeSinceStartup; AuditAt = -1f;
                    var w = _net.Begin(Msg.GroundRequest); w.Put(scene);
                    _net.Send(w, DeliveryMethod.ReliableOrdered);
                    return TestHarness.Until(8f, () => AuditAt >= asked, ok =>
                    {
                        _auditWanted = false;
                        if (!ok) return TestHarness.Fail("no list from the host (is it in this scene?)");
                        return AuditClean ? TestHarness.Ok(AuditLast) : TestHarness.Fail(AuditLast);
                    });
                }
                case "race":
                {
                    // both games run this: each takes the nearest loose one at the same tick of the wall clock; one keeps it
                    if (a.Length < 2) return TestHarness.Fail("usage: items race <prefab>");
                    var why = TestHarness.GuardBlocked(); if (why != null) return TestHarness.Fail(why);
                    var item = NearestLoose(a[1], me.position, 6f, out float dist);
                    if (item == null) return TestHarness.Fail($"no loose {a[1]} within 6 m");
                    string guid = KnownGuid(item.gameObject) ?? "";
                    int lost0 = LostRaces, denied0 = DeniedByHost;
                    double ms = DateTime.UtcNow.TimeOfDay.TotalMilliseconds;
                    float wait = (float)((4000.0 - ms % 4000.0) / 1000.0); // the next full 4 s: the same instant in both games
                    if (wait < 0.5f) wait += 4f;
                    return TestHarness.Later(wait, () =>
                    {
                        if (!LooseNow(item)) return TestHarness.Ok($"{a[1]} was gone before this game reached for it (the other one was first): nothing taken");
                        try { pm.ProcessPickupItemInteraction(item, false, false, true); } catch (Exception e) { return TestHarness.Fail("pick-up: " + e.Message); }
                        return TestHarness.Later(0.7f, () =>
                        {
                            try { if (pm.IsInspectModeActive()) pm.OnPickupFromStandardGearItemInspection(); } catch { }
                            return TestHarness.Later(3f, () =>
                            {
                                bool inBag = false; try { inBag = Alive(item) && item.m_InPlayerInventory; } catch { }
                                string res = LostRaces > lost0 ? "LOST: given back (" + LastTakenBack + ")" : inBag ? "KEPT: in the bag" : "KEPT: taken (merged into a stack or used)";
                                return TestHarness.Ok($"{a[1]} guid={(guid.Length > 8 ? guid.Substring(0, 8) : guid)} dist={dist:0.0}: {res}; denied here as host {DeniedByHost - denied0}");
                            });
                        });
                    });
                }
                case "putback":
                {
                    // as if the item were taken into the look-at-it view and put back: the friends lose it and get it back
                    if (a.Length < 2) return TestHarness.Fail("usage: items putback <prefab>");
                    if (!Active) return TestHarness.Fail("item sync is off here");
                    var item = NearestLoose(a[1], me.position, 6f, out float dist);
                    if (item == null) return TestHarness.Fail($"no loose {a[1]} within 6 m");
                    int before = PutBacks;
                    _lastTakePtr = IntPtr.Zero;
                    OnLocalPickup(item);
                    return TestHarness.Until(5f, () => PutBacks > before, ok => ok
                        ? TestHarness.Ok($"{a[1]} ({dist:0.0} m) reported taken, found lying there again, given back to the friends")
                        : TestHarness.Fail("the put-back was not noticed"));
                }
            }
            return TestHarness.Fail("usage: items [state] | audit [prefab] | twins [metres] | pile [metres] | race <prefab> | putback <prefab>");
        }

        private static GearItem NearestLoose(string prefab, Vector3 from, float max, out float dist)
        {
            GearItem best = null; dist = max;
            foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>())
            {
                if (!LooseNow(g) || Embedded(g) || !string.Equals(PrefabName(g.gameObject), prefab, StringComparison.OrdinalIgnoreCase)) continue;
                float d = Vector3.Distance(g.transform.position, from);
                if (d < dist) { dist = d; best = g; }
            }
            return best;
        }

        /// <summary>Loose items of the same kind lying on the very same spot (within r metres): doubles.</summary>
        internal string Twins(float r)
        {
            var items = LooseItems();
            var cells = new Dictionary<string, List<Vector3>>();
            int pairs = 0; string first = "";
            foreach (var g in items)
            {
                Vector3 p; string n;
                try { if (!g.gameObject.activeInHierarchy) continue; p = g.transform.position; n = PrefabName(g.gameObject); } catch { continue; }
                string key = n + "@" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.z);
                if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<Vector3>();
                foreach (var op in list)
                    if ((op - p).sqrMagnitude <= r * r)
                    {
                        pairs++;
                        if (pairs <= 5) first += FormattableString.Invariant($"{n}@{p.x:0.0},{p.y:0.0},{p.z:0.0} ");
                        break;
                    }
                list.Add(p);
            }
            return FormattableString.Invariant($"twins={pairs} within {r:0.00} m of {items.Count} loose") + (pairs > 0 ? " (" + first.Trim() + ")" : "");
        }

        /// <summary>The loose items around a spot (a downed player's pile): how many, units, a checksum to compare two games.</summary>
        internal string Pile(Vector3 at, float r)
        {
            var keys = new List<string>(); int n = 0, units = 0, noId = 0;
            foreach (var g in LooseItems())
            {
                try
                {
                    if (!g.gameObject.activeInHierarchy) continue;
                    if ((g.transform.position - at).sqrMagnitude > r * r) continue;
                    int u = Math.Max(1, UnitsOf(g)); n++; units += u;
                    if (string.IsNullOrEmpty(KnownGuid(g.gameObject))) noId++;
                    keys.Add(PrefabName(g.gameObject) + "x" + u);
                }
                catch { }
            }
            keys.Sort(StringComparer.Ordinal);
            uint h = 2166136261;
            foreach (var k in keys) foreach (char c in k) { h ^= c; h *= 16777619; }
            return FormattableString.Invariant($"pile within {r:0.0} m: items={n} units={units} without_id={noId} sum={h:x8}");
        }
    }
}
