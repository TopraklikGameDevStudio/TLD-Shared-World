using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Il2Cpp;
using Il2CppTLD.IntBackedUnit;
using Il2CppTLD.PDID;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>0.15: one fire, one pot, for everybody. The module's one line in CoopMod.OnInitializeMelon.</summary>
    internal static class CookingSync
    {
        internal static void Install(CoopMod mod) { mod.Items.InstallCooking(mod); }
    }

    /// <summary>
    /// Shared cooking. The game cooks with a CookingPotItem (pot, can, skillet - or a stand-in pot the game makes itself
    /// when food is put straight on a cooking place) that stands on a GearPlacePoint of a fire and holds a GearItem being
    /// cooked or litres of snow / water. None of that is a ground-item event, so before 0.15 the friend saw an empty pot
    /// and both players could take the same meal.
    ///
    /// One pot, one truth:
    /// - What a PLAYER does to a pot (puts it on a place, puts food / snow / water in, takes the content, takes the pot)
    ///   is told by that player's game at once: the pot's whole state (place, content with the food as the game saves
    ///   it, cooking times), numbered per pot so two near-simultaneous changes end the same way in every game. Only the
    ///   game's own interaction methods (hooked) mark such a moment; nothing the game does by itself is sent as a change.
    /// - What the SIMULATION does (raw -> cooked -> burnt, snow -> water -> boiled) happens in every game on the shared
    ///   clock. The scene's authority (the host, or the lowest player id in a scene the host is not in) sends each
    ///   cooking pot's times every 15 s and at every step; the others set their numbers to it and give their cooked item
    ///   the authority's id. No game ever gives its player an item because of what a friend's pot did.
    /// - Taking: a pot or cooking place in use is claimed through the host (first asker wins). Nobody else can open it or
    ///   take from it while that player is at it, so a meal or a pot of water is taken exactly once.
    /// </summary>
    internal sealed partial class ItemSync
    {
        // ---------------- what is watched ----------------
        private struct PotSnap
        {
            public bool Attached, Dummy;
            public IntPtr GppPtr, ItemPtr;
            public string ItemGuid, ItemPrefab, FireGuid, PlaceKey;
            public Vector3 Pos, GppPos, FirePos; public Quaternion Rot;
            public int Slot;
            public long Snow, Water; public byte State; public float Elapsed, Grace, Hp;
            public int Kind => ItemPtr != IntPtr.Zero ? 1 : Snow > 0 ? 2 : Water > 0 ? 3 : 0;
            // a can warming loose next to a fire (the game's stand-in pot, no cooking place) is a ground item: the item
            // sync moves it and every game warms it by itself
            public bool Interesting => !(Dummy && !Attached) && (Attached || Kind != 0);
        }
        private sealed class PotTrack { public CookingPotItem Pot; public GearItem Gear; public GameObject Go; public PotSnap Last; public bool Has; public string Guid; public string Prefab; }
        private sealed class PlaceInfo { public GearPlacePoint Gpp; public IntPtr GppPtr; public Fire Fire; public string FireGuid, Key, FireName; public int Index; public Vector3 Pos; }
        private struct PotRev { public uint Rev; public float At; public byte By; }
        private struct Claim { public byte Id; public float Until; public string Scene; }

        private const byte PotWhyState = 0, PotWhyBeat = 1, PotWhyGone = 2, PotWhySnapshot = 3;
        private const byte PotFlagAttached = 1, PotFlagDummy = 2, PotFlagItem = 4, PotFlagItemText = 8;
        private const byte ClaimAsk = 1, ClaimRelease = 2, ClaimHeld = 3;
        private const byte MyNone = 0, MyPending = 1, MyGranted = 2, MyDenied = 3;
        private const byte NoOne = 255;
        private const float ClaimLife = 6f, ClaimRenew = 2f, MarkLife = 4f, QuietFor = 2.5f;

        private readonly Dictionary<IntPtr, PotTrack> _potTracks = new();
        private readonly Dictionary<string, PotRev> _potRev = new();             // kept while connected: every game counts the same changes
        private readonly Dictionary<string, Claim> _potClaims = new();              // host: its decisions; clients: what the host last said
        private readonly Dictionary<IntPtr, float> _potMark = new();             // pot -> when the local player last did something to it
        private readonly Dictionary<string, float> _placeMark = new();           // cooking place -> the same
        private readonly Dictionary<IntPtr, float> _cookPut = new();             // items this player just put into a pot / on a cooking place
        private readonly Dictionary<IntPtr, float> _cookTaken = new();           // items this player just took out of a pot (or a pot off a place)
        private readonly HashSet<IntPtr> _ownContent = new(), _ownPlacedPots = new(); // what is in pots / which pots stand on places (for the item sync)
        private float _ownAt = -10f;
        private readonly Dictionary<string, (string Guid, string Prefab)> _authItem = new(); // pot -> the authority's food id (cooked items are made in every game)
        private readonly List<(Vector3 Pos, float From, float Until)> _potQuiet = new(); // where a friend's change is settling
        private readonly List<(PotOp Op, float At)> _potVerify = new();
        private readonly HashSet<IntPtr> _notPlaces = new();                     // place points that are no cooking place (until the next listing)
        private List<PlaceInfo> _places; private float _nextPlaces;
        private float _nextPotPoll, _nextPotList, _nextPotBeat, _nextClaimTick, _lastBlockHud, _nextMarkPrune;
        private bool _potBaseline, _potDirty, _potListDirty;
        // the local player's claim: the cooking place / pot in use, and what the host said about it
        private string _myKey; private byte _myState; private float _myAskAt, _myHold;
        private string _testClaim; private float _testClaimUntil;
        private (IntPtr Item, float At) _lastLocalPut;
        private (string Key, float At) _lastLocalTake;
        private Panel_Cooking _cookPanel; private Panel_CookWater _waterPanel; private Panel_ActionPicker _pickerPanel; private float _nextCookPanels;
        private static int _cookHooks, _cookHooksWanted;
        private static bool _saidPlaceError, _saidNumbersError;

        // state dump
        internal int CookSent, CookBeatsSent, CookGoneSent, CookSnapsSent, CookGot, CookBeatsGot, CookApplied, CookGoneApplied, CookNotFound, CookApplyFailed, CookStale,
            CookMadePots, CookMadeItems, CookLinkedDirectly, CookDisplaced, CookRetagged, CookClaimAsks, CookClaimNotes, CookBlocked, CookWaited, CookDenied, CookDupes, CookQueuedPruned;
        internal string CookLast = "-";

        internal void InstallCooking(CoopMod mod)
        {
            _net.OnMessage += OnCookMessage;
            _net.OnStopped += () => { ResetCooking(); _potClaims.Clear(); _potRev.Clear(); _authItem.Clear(); _cookPut.Clear(); _cookTaken.Clear(); _myKey = null; _myState = MyNone; _testClaim = null; };
            _net.OnRemoteLeft += OnCookPlayerLeft;
            CoopEvents.PlayerInWorld += OnCookPlayerInWorld;
            try { ApplyFireHooks(mod.HarmonyInstance); } catch (Exception e) { CoopMod.Log("Fires: hooks: " + e.Message); }
            try { ApplyCookHooks(mod.HarmonyInstance); } catch (Exception e) { CoopMod.Log("Cooking: hooks: " + e.Message); }
            CoopMod.AddTick("Cooking", TickCooking);
            try { RegisterCookTests(); } catch (Exception e) { CoopMod.Log("Cooking: test commands: " + e.Message); }
            TestHarness.AddState("cook_fires", () => FireStateText);
            TestHarness.AddState("cook_pots", () => CookStateText);
        }

        private void ResetCooking()
        {
            if (_myKey != null) ReleaseMine(null);
            _potTracks.Clear(); _potQuiet.Clear(); _potVerify.Clear(); _places = null; _nextPlaces = 0f; _notPlaces.Clear();
            _potMark.Clear(); _placeMark.Clear(); _ownContent.Clear(); _ownPlacedPots.Clear(); _ownAt = -10f;
            _potBaseline = false; _potDirty = false; _potListDirty = true; _nextPotList = 0f;
            _cookPanel = null; _waterPanel = null; _pickerPanel = null;
        }

        internal string CookStateText
        {
            get
            {
                int claims = 0; float now = Time.realtimeSinceStartup;
                foreach (var c in _potClaims.Values) if (c.Until > now) claims++;
                string mine = _myKey == null ? "-" : $"{_myKey}({(_myState == MyGranted ? "granted" : _myState == MyPending ? "pending" : _myState == MyDenied ? "denied" : "-")})";
                return $"sent={CookSent} beats_sent={CookBeatsSent} gone_sent={CookGoneSent} snapshots_sent={CookSnapsSent} got={CookGot} beats_got={CookBeatsGot} applied={CookApplied} gone_applied={CookGoneApplied}"
                    + $" not_found={CookNotFound} apply_failed={CookApplyFailed} stale={CookStale} made_pots={CookMadePots} made_items={CookMadeItems} linked_directly={CookLinkedDirectly}"
                    + $" displaced={CookDisplaced} retagged={CookRetagged} claim_asks={CookClaimAsks} claim_notes={CookClaimNotes} claims_now={claims} mine={mine} blocked={CookBlocked} waited={CookWaited} denied={CookDenied}"
                    + $" dupes={CookDupes} queue_pruned={CookQueuedPruned} pots={_potTracks.Count} places={(_places != null ? _places.Count : 0)} hooks={_cookHooks}/{_cookHooksWanted} last={CookLast}";
            }
        }

        // ---------------- cooking places ----------------
        private static string Inv(FormattableString s) => FormattableString.Invariant(s);

        /// <summary>
        /// Every cooking place of the scene: the slots of each fireplace / stove / campfire in the game's own order (the
        /// same in every game), then any other place point that belongs to a fire. Refreshed every few seconds (campfires come and go).
        /// </summary>
        private List<PlaceInfo> Places(bool fresh = false)
        {
            float now = Time.realtimeSinceStartup;
            if (_places != null && !fresh && now < _nextPlaces) return _places;
            if (!fresh || _places == null) _notPlaces.Clear();
            _nextPlaces = now + 5f;
            var list = new List<PlaceInfo>();
            var seen = new HashSet<IntPtr>();
            try
            {
                foreach (var fpi in UnityEngine.Object.FindObjectsOfType<FireplaceInteraction>())
                {
                    if (fpi == null) continue;
                    Fire fire = null; try { fire = fpi.Fire; } catch { }
                    var slots = fpi.m_CookingSlots;
                    if (slots == null) continue;
                    for (int i = 0; i < slots.Length; i++)
                    {
                        var slot = slots[i];
                        if (slot == null) continue;
                        var gpp = slot.m_GearPlacePoint;
                        if (gpp == null || !seen.Add(gpp.Pointer)) continue;
                        Fire f = fire; if (f == null) { try { f = gpp.m_FireToAttach; } catch { } }
                        list.Add(MakePlace(gpp, f, i));
                    }
                }
                // place points of a fire that are no fireplace's slot (if the game has any): in an order both games agree on
                var extra = new List<GearPlacePoint>();
                foreach (var gpp in UnityEngine.Object.FindObjectsOfType<GearPlacePoint>())
                {
                    if (gpp == null || seen.Contains(gpp.Pointer)) continue;
                    Fire f = null; try { f = gpp.m_FireToAttach; } catch { }
                    if (f != null) extra.Add(gpp);
                }
                extra.Sort((a, b) =>
                {
                    int c = string.CompareOrdinal(a.gameObject.name, b.gameObject.name);
                    if (c != 0) return c;
                    var pa = a.transform.position; var pb = b.transform.position;
                    c = pa.x.CompareTo(pb.x); if (c != 0) return c;
                    c = pa.z.CompareTo(pb.z); return c != 0 ? c : pa.y.CompareTo(pb.y);
                });
                var perFire = new Dictionary<IntPtr, int>();
                foreach (var gpp in extra)
                {
                    var f = gpp.m_FireToAttach;
                    perFire.TryGetValue(f.Pointer, out int n); perFire[f.Pointer] = n + 1;
                    seen.Add(gpp.Pointer);
                    list.Add(MakePlace(gpp, f, 100 + n));
                }
            }
            catch (Exception e) { if (!_saidPlaceError) { _saidPlaceError = true; CoopMod.Log("Cooking: listing the cooking places: " + e.Message + " (said once)"); } }
            _places = list;
            return list;
        }

        private static PlaceInfo MakePlace(GearPlacePoint gpp, Fire f, int index)
        {
            var p = new PlaceInfo { Gpp = gpp, GppPtr = gpp.Pointer, Fire = f, Index = index };
            try { p.Pos = gpp.transform.position; } catch { }
            string fid = "";
            if (f != null)
            {
                try { p.FireGuid = GuidOf(f.gameObject); p.FireName = PrefabName(f.gameObject); } catch { }
                // Named by where its fire stands, not by the fire's id: a fire without an id of its own gets a random one from
                // whichever game sends it first, so two games could name one stove differently. A stove stands at the very
                // same spot in every game, and a friend's campfire is made at the builder's exact spot.
                try { fid = FireKey(f.transform.position); } catch { }
            }
            p.Key = "s:" + fid + "#" + index.ToString(CultureInfo.InvariantCulture);
            return p;
        }

        private static string SpotKey(Vector3 v) => Inv($"@{Mathf.Round(v.x * 2f)},{Mathf.Round(v.y * 2f)},{Mathf.Round(v.z * 2f)}");
        private static string FireKey(Vector3 v) => Inv($"@{Mathf.Round(v.x * 10f)},{Mathf.Round(v.y * 10f)},{Mathf.Round(v.z * 10f)}");

        private PlaceInfo PlaceOf(GearPlacePoint gpp)
        {
            if (gpp == null) return null;
            var ptr = gpp.Pointer;
            foreach (var p in Places()) if (p.GppPtr == ptr) return p;
            if (_notPlaces.Contains(ptr)) return null;
            foreach (var p in Places(true)) if (p.GppPtr == ptr) return p;
            _notPlaces.Add(ptr); // not a fire's cooking place: do not look again until the next listing
            return null;
        }

        /// <summary>The cooking place a message means: the same slot of the same fire, else the nearest place to the spot it names.</summary>
        private PlaceInfo PlaceFor(Fire fire, int slot, Vector3 gppPos)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var list = Places(pass == 1);
                if (fire != null && slot >= 0)
                    foreach (var p in list)
                        if (p.Fire != null && p.Fire.Pointer == fire.Pointer && p.Index == slot && Vector3.Distance(p.Pos, gppPos) < 1.5f) return p;
                PlaceInfo best = null; float bestD = 0.5f;
                foreach (var p in list) { float d = Vector3.Distance(p.Pos, gppPos); if (d < bestD) { bestD = d; best = p; } }
                if (best != null) return best;
            }
            return null;
        }

        private static CookingPotItem PotOfGear(GearItem g)
        {
            if (g == null) return null;
            try { var p = g.m_CookingPotItem; if (p != null) return p; } catch { }
            try { return g.GetComponent<CookingPotItem>(); } catch { return null; }
        }

        /// <summary>The pot standing on that place (a real pot, or the game's stand-in under food put straight on it).</summary>
        private CookingPotItem PotAt(GearPlacePoint gpp)
        {
            if (gpp == null) return null;
            try { var pot = PotOfGear(gpp.m_PlacedGear); if (pot != null) return pot; } catch { }
            var ptr = gpp.Pointer;
            foreach (var t in _potTracks.Values)
            {
                try { if (t.Pot != null && t.Pot.m_GearPlacePointAttachedTo != null && t.Pot.m_GearPlacePointAttachedTo.Pointer == ptr) return t.Pot; } catch { }
            }
            try
            {
                foreach (var pot in UnityEngine.Object.FindObjectsOfType<CookingPotItem>())
                    if (pot != null && pot.m_GearPlacePointAttachedTo != null && pot.m_GearPlacePointAttachedTo.Pointer == ptr) return pot;
            }
            catch { }
            return null;
        }

        private static GearItem GearOfPot(CookingPotItem pot)
        {
            if (pot == null) return null;
            try { var g = pot.m_GearItem; if (g != null) return g; } catch { }
            try { return pot.GetComponent<GearItem>(); } catch { return null; }
        }

        private static bool IsDummy(CookingPotItem pot) { try { return pot.IsDummyPot(); } catch { return false; } }
        private static bool Same(GearItem a, GearItem b) { try { return a != null && b != null && a.Pointer == b.Pointer; } catch { return false; } }

        private PotSnap SnapOf(CookingPotItem pot, GearItem gear)
        {
            var s = new PotSnap { Slot = -1 };
            try { var tr = pot.transform; s.Pos = tr.position; s.Rot = tr.rotation; } catch { }
            s.Dummy = IsDummy(pot);
            try { if (gear != null) s.Hp = gear.CurrentHP; } catch { }
            GearPlacePoint gpp = null; try { gpp = pot.m_GearPlacePointAttachedTo; } catch { }
            Fire fire = null; try { fire = pot.m_FireBeingUsed; } catch { }
            if (gpp != null)
            {
                s.Attached = true; s.GppPtr = gpp.Pointer;
                var place = PlaceOf(gpp);
                if (place != null) { s.PlaceKey = place.Key; s.Slot = place.Index; s.GppPos = place.Pos; if (fire == null) fire = place.Fire; }
                else { try { s.GppPos = gpp.transform.position; } catch { } }
                if (fire == null) { try { fire = gpp.m_FireToAttach; } catch { } }
            }
            if (fire != null) { try { s.FireGuid = GuidOf(fire.gameObject); s.FirePos = fire.transform.position; } catch { } }
            try
            {
                var item = pot.m_GearItemBeingCooked;
                if (item != null) { s.ItemPtr = item.Pointer; s.ItemGuid = GuidOf(item.gameObject); s.ItemPrefab = PrefabName(item.gameObject); }
            }
            catch { }
            try { s.Snow = pot.m_LitersSnowBeingMelted.m_Units; } catch { }
            try { s.Water = pot.m_LitersWaterBeingBoiled.m_Units; } catch { }
            try { s.State = (byte)pot.m_CookingState; } catch { }
            try { s.Elapsed = pot.m_CookingElapsedHours; s.Grace = pot.m_GracePeriodElapsedHours; } catch { }
            return s;
        }

        // where it stands and what is in it (snow turning into water keeps the sum: that is the game's own cooking)
        private static bool IdentityDiffers(in PotSnap a, in PotSnap b) =>
            a.Attached != b.Attached || a.GppPtr != b.GppPtr || a.ItemPtr != b.ItemPtr || (a.Snow + a.Water) != (b.Snow + b.Water);

        private static bool ProgressDiffers(in PotSnap a, in PotSnap b) => a.State != b.State || a.Kind != b.Kind;

        /// <summary>What a pot is called in the revision book and in claims when it does not stand on a cooking place.</summary>
        private static string LooseKey(string guid, Vector3 pos) => !string.IsNullOrEmpty(guid) ? "p:" + guid : "f:" + SpotKey(pos);

        /// <summary>The name a pot's revisions are kept under: a real pot by its id, the game's stand-in pot by its place.</summary>
        private static string RevKey(bool dummy, string potGuid, string placeKey, Vector3 pos) =>
            dummy || string.IsNullOrEmpty(potGuid) ? "d:" + (placeKey ?? LooseKey(null, pos)) : "p:" + potGuid;

        /// <summary>The name a pot is claimed under: its cooking place (so an empty place and the pot on it are one thing), else itself.</summary>
        private string ClaimKeyOf(CookingPotItem pot)
        {
            if (pot == null) return null;
            try
            {
                var gpp = pot.m_GearPlacePointAttachedTo;
                if (gpp != null) { var place = PlaceOf(gpp); if (place != null) return place.Key; }
                return LooseKey(GuidOf(pot.gameObject), pot.transform.position);
            }
            catch { return null; }
        }

        private string ClaimKeyOf(CookingSlot slot)
        {
            if (slot == null) return null;
            try { var place = PlaceOf(slot.m_GearPlacePoint); return place?.Key; } catch { return null; }
        }

        private void QuietPlace(Vector3 pos, float now) { _potQuiet.Add((pos, now, now + QuietFor)); }

        /// <summary>Is a friend's change settling at that spot? Answers since when (or -1).</summary>
        private float QuietSince(Vector3 pos, float now)
        {
            float since = -1f;
            for (int i = _potQuiet.Count - 1; i >= 0; i--)
            {
                if (_potQuiet[i].Until < now) { _potQuiet.RemoveAt(i); continue; }
                if ((_potQuiet[i].Pos - pos).sqrMagnitude < 0.36f && _potQuiet[i].From > since) since = _potQuiet[i].From;
            }
            return since;
        }

        // ---------------- what the local player did (marked by the hooks) ----------------
        internal void MarkPot(CookingPotItem pot)
        {
            if (pot == null) return;
            float now = Time.realtimeSinceStartup;
            try
            {
                _potMark[pot.Pointer] = now;
                var gpp = pot.m_GearPlacePointAttachedTo;
                if (gpp != null) { var place = PlaceOf(gpp); if (place != null) _placeMark[place.Key] = now; }
            }
            catch { }
            _potDirty = true;
        }

        internal void MarkPlace(GearPlacePoint gpp)
        {
            if (gpp == null) return;
            try { var place = PlaceOf(gpp); if (place != null) _placeMark[place.Key] = Time.realtimeSinceStartup; } catch { }
            _potDirty = true; _potListDirty = true;
        }

        internal void MarkPut(GearItem gi) { try { if (gi != null) _cookPut[gi.Pointer] = Time.realtimeSinceStartup; } catch { } }
        internal void MarkTaken(GearItem gi) { try { if (gi != null) _cookTaken[gi.Pointer] = Time.realtimeSinceStartup; } catch { } }

        internal void NoteLocalPut(GearItem gi) { try { if (gi != null) _lastLocalPut = (gi.Pointer, Time.realtimeSinceStartup); } catch { } }

        /// <summary>Did the local player do something to this pot or its place after `since` (and lately)?</summary>
        private bool LocalActed(IntPtr potPtr, string placeKey, float now, float since)
        {
            if (_potMark.TryGetValue(potPtr, out var a) && now - a < MarkLife && a > since) return true;
            if (!string.IsNullOrEmpty(placeKey) && _placeMark.TryGetValue(placeKey, out var b) && now - b < MarkLife && b > since) return true;
            return false;
        }

        private void PruneMarks(float now)
        {
            if (now < _nextMarkPrune) return;
            _nextMarkPrune = now + 20f;
            PruneOld(_potMark, now); PruneOld(_cookPut, now); PruneOld(_cookTaken, now);
            List<string> oldK = null;
            foreach (var kv in _placeMark) if (now - kv.Value > 30f) (oldK ??= new List<string>()).Add(kv.Key);
            if (oldK != null) foreach (var k in oldK) _placeMark.Remove(k);
        }

        private static void PruneOld(Dictionary<IntPtr, float> d, float now)
        {
            List<IntPtr> old = null;
            foreach (var kv in d) if (now - kv.Value > 30f) (old ??= new List<IntPtr>()).Add(kv.Key);
            if (old != null) foreach (var p in old) d.Remove(p);
        }

        // ---------------- what the item sync (wp9) must leave to cooking ----------------
        private static bool Fresh(Dictionary<IntPtr, float> d, GearItem gi) => d.TryGetValue(gi.Pointer, out var at) && Time.realtimeSinceStartup - at < 5f;

        /// <summary>What is in pots and which pots stand on cooking places, looked up at most once a second when asked.</summary>
        private bool OwnedContentOrPlaced(GearItem gi)
        {
            float now = Time.realtimeSinceStartup;
            if (now - _ownAt > 1f)
            {
                _ownAt = now; _ownContent.Clear(); _ownPlacedPots.Clear();
                try
                {
                    foreach (var pot in UnityEngine.Object.FindObjectsOfType<CookingPotItem>())
                    {
                        if (pot == null) continue;
                        bool placed = false; try { placed = pot.m_GearPlacePointAttachedTo != null; } catch { }
                        if (placed) { var g = GearOfPot(pot); if (g != null) _ownPlacedPots.Add(g.Pointer); }
                        if (IsDummy(pot) && !placed) continue; // a can warming loose near a fire stays a ground item
                        try { var x = pot.m_GearItemBeingCooked; if (x != null) _ownContent.Add(x.Pointer); } catch { }
                        try { var x = pot.m_GearItemSpawnedForInspectMode; if (x != null) _ownContent.Add(x.Pointer); } catch { }
                        try { var x = pot.m_GearItemToEatDrinkFromInspectMode; if (x != null) _ownContent.Add(x.Pointer); } catch { }
                    }
                }
                catch { }
            }
            var ptr = gi.Pointer;
            if (_ownContent.Contains(ptr) || _ownPlacedPots.Contains(ptr)) return true;
            // a pot put on a place since that look
            var p = PotOfGear(gi);
            if (p != null) { try { if (p.m_GearPlacePointAttachedTo != null) return true; } catch { } }
            return false;
        }

        private static bool CookingOn(GearItem gi) { try { return Instance != null && gi != null && CoopMod.Instance.Net.Mode != NetMode.Off; } catch { return false; } }

        /// <summary>
        /// For the item sync (wp9), in its pick-up paths (ProcessPickupItemInteraction, Inventory.AddGear): must this item
        /// going into the bag NOT be reported as a ground item taken? True for food / water taken out of a pot (and the copy
        /// the game shows when the player looks at it), a pot taken off a fire's cooking place, and charcoal taken out of a
        /// fire. The cooking and fire sync tell the others about these themselves (by the pot / the fire).
        /// </summary>
        internal static bool CookingOwnsPickup(GearItem gi)
        {
            try
            {
                if (!CookingOn(gi)) return false;
                if (IsFireCharcoalPickup(gi)) return true;
                var i = Instance;
                return Fresh(i._cookTaken, gi) || i.OwnedContentOrPlaced(gi);
            }
            catch { return false; }
        }

        /// <summary>
        /// For the item sync (wp9), in its drop / place / throw paths (GearItem.Drop, PlaceMeshInWorld, ...): must this item
        /// coming out of the bag NOT be reported as a ground item dropped? True for food put into a pot (the game drops it
        /// first), food or a pot put on a cooking place, and a pot placed onto a cooking place with the place view.
        /// </summary>
        internal static bool CookingOwnsDrop(GearItem gi)
        {
            try
            {
                if (!CookingOn(gi)) return false;
                var i = Instance;
                return Fresh(i._cookPut, gi) || i.OwnedContentOrPlaced(gi);
            }
            catch { return false; }
        }

        /// <summary>
        /// For the item sync's ground-item lists (GroundSync.LooseItems, on the host and on the client): pots standing on a
        /// cooking place and whatever is inside a pot are not loose items (the cooking sync keeps them the same everywhere;
        /// matched as loose items, the food in a pot would be made a second time or removed under the pot).
        /// </summary>
        internal static bool CookingOwnsLoose(GearItem gi)
        {
            try { return CookingOn(gi) && Instance.OwnedContentOrPlaced(gi); }
            catch { return false; }
        }

        // ---------------- the tick ----------------
        private void TickCooking(string scene)
        {
            if (scene == null || !Active) { if (_myKey != null && _net.Mode != NetMode.Off) ReleaseMine(scene); return; }
            float now = Time.realtimeSinceStartup;
            if (scene != _appliedScene || now < _sceneReadyAt) return; // the game is still restoring its own pots
            if (now >= _nextPotPoll || (_potDirty && now >= _nextPotPoll - 0.4f))
            {
                _nextPotPoll = now + 0.5f; _potDirty = false;
                WatchPots(scene, now);
            }
            if (_potVerify.Count > 0) DoPotVerifies(now);
            if (now >= _nextClaimTick) { _nextClaimTick = now + 0.25f; TickClaims(scene, now); }
        }

        private void ListPots()
        {
            foreach (var pot in UnityEngine.Object.FindObjectsOfType<CookingPotItem>())
            {
                if (pot == null || _potTracks.ContainsKey(pot.Pointer)) continue;
                var gear = GearOfPot(pot);
                try { if (gear != null && gear.m_InPlayerInventory) continue; } catch { }
                _potTracks[pot.Pointer] = new PotTrack { Pot = pot, Gear = gear, Go = pot.gameObject, Prefab = PrefabName(pot.gameObject) };
            }
        }

        private void WatchPots(string scene, float now)
        {
            if (now >= _nextPotList || (_potListDirty && now >= _nextPotList - 2.5f))
            {
                _nextPotList = now + 3f; _potListDirty = false;
                ListPots();
                PruneMarks(now);
                if (!_potBaseline)
                {
                    // what the save (or the region copy) put here is the same in every game: nothing to tell
                    _potBaseline = true;
                    foreach (var t in _potTracks.Values) { t.Last = SnapOf(t.Pot, t.Gear); t.Has = true; t.Guid = GuidOf(t.Go); }
                    return;
                }
            }
            if (!_potBaseline) return;
            bool authority = SceneAuthority(scene);
            bool beat = authority && _net.Remotes.Count > 0 && now >= _nextPotBeat;
            if (beat) _nextPotBeat = now + 15f;
            List<IntPtr> drop = null;
            foreach (var kv in _potTracks)
            {
                var t = kv.Value;
                bool dead; try { dead = t.Pot == null || t.Go == null; } catch { dead = true; }
                bool inBag = false; if (!dead && t.Gear != null) { try { inBag = t.Gear.m_InPlayerInventory; } catch { } }
                if (dead || inBag)
                {
                    (drop ??= new List<IntPtr>()).Add(kv.Key);
                    // Taken into this player's bag, or used up by this player's take (the stand-in pot goes when its food is
                    // taken): the others' copy goes too. A pot that vanished by a friend's doing is not news.
                    if (t.Has && t.Last.Interesting && !WorldSync.Loading())
                    {
                        float qs = QuietSince(t.Last.Pos, now);
                        if (inBag || LocalActed(kv.Key, t.Last.PlaceKey, now, qs)) SendPotGone(t, scene, now);
                    }
                    continue;
                }
                try { if (!t.Go.activeInHierarchy || t.Pot.m_IsBeingPlaced) continue; } catch { continue; }
                var cur = SnapOf(t.Pot, t.Gear);
                if (cur.Dummy && !cur.Attached) { t.Last = cur; t.Has = true; continue; } // see PotSnap.Interesting
                float since = Math.Max(QuietSince(cur.Pos, now), t.Has ? QuietSince(t.Last.Pos, now) : -1f);
                bool mine = LocalActed(kv.Key, cur.PlaceKey ?? (t.Has ? t.Last.PlaceKey : null), now, since);
                // (0.15.1) emptied by this player's own take a moment ago: told even if a friend's change on the next cooking
                // place of the same stove is settling (its quiet zone covers this pot too); else the friend keeps the water
                if (!mine && t.Has && cur.Kind == 0 && t.Last.Kind != 0 && TookHereLately(t, cur, now)) mine = true;
                if (!t.Has)
                {
                    // a pot that was not here a moment ago: this player just put it down (else a friend's, being settled)
                    t.Has = true; t.Last = cur;
                    if (mine && cur.Interesting) SendPot(t, cur, PotWhyState, scene, now);
                    continue;
                }
                var last = t.Last; t.Last = cur;
                if (IdentityDiffers(cur, last))
                {
                    if (mine) { SendPot(t, cur, PotWhyState, scene, now); continue; }
                    if (since >= 0f) continue; // a friend's change settling here
                    // the game's own cooking (raw meat turned cooked, ...): every game does it; the authority says how far
                    if (cur.ItemPtr != IntPtr.Zero && cur.ItemPtr != last.ItemPtr) RetagFromAuthority(t, cur);
                    if (authority && (cur.Kind != 0 || last.Kind != 0)) SendPot(t, cur, PotWhyBeat, scene, now);
                    continue;
                }
                if (ProgressDiffers(cur, last))
                {
                    // cooked / burnt / boiled: every game gets there by itself; the authority says when exactly
                    if (authority && since < 0f) SendPot(t, cur, PotWhyBeat, scene, now);
                    continue;
                }
                if (beat && cur.Kind != 0) SendPot(t, cur, PotWhyBeat, scene, now);
            }
            if (drop != null) foreach (var p in drop) _potTracks.Remove(p);
        }

        private void RememberPot(CookingPotItem pot)
        {
            if (pot == null) return;
            try
            {
                if (!_potTracks.TryGetValue(pot.Pointer, out var t))
                    _potTracks[pot.Pointer] = t = new PotTrack { Pot = pot, Gear = GearOfPot(pot), Go = pot.gameObject, Prefab = PrefabName(pot.gameObject) };
                t.Last = SnapOf(pot, t.Gear); t.Has = true; t.Guid = GuidOf(t.Go);
            }
            catch { }
        }

        /// <summary>
        /// Cooked food is made anew in every game when the raw food is done, each copy with an id of its own. The authority's
        /// id is the one everybody uses (so a take reported by id removes the right copy everywhere).
        /// </summary>
        private void RetagFromAuthority(PotTrack t, in PotSnap cur)
        {
            try
            {
                string key = RevKey(cur.Dummy, t.Guid, cur.PlaceKey, cur.Pos);
                if (!_authItem.TryGetValue(key, out var a) || a.Prefab != cur.ItemPrefab || string.IsNullOrEmpty(a.Guid) || a.Guid == cur.ItemGuid) return;
                var item = t.Pot.m_GearItemBeingCooked;
                if (item == null) return;
                ObjectGuid.MaybeAttachObjectGuidAddOrReplace(item.gameObject, a.Guid);
                CookRetagged++;
            }
            catch { }
        }

        // ---------------- sending ----------------
        private static string EnsureGuid(GameObject go)
        {
            var guid = GuidOf(go);
            if (!string.IsNullOrEmpty(guid)) return guid;
            guid = System.Guid.NewGuid().ToString();
            try { ObjectGuid.MaybeAttachObjectGuidAndRegister(go, guid); } catch (Exception e) { CoopMod.Log("Cooking: attach id: " + e.Message); }
            return guid;
        }

        private static readonly System.Text.RegularExpressions.Regex _fireGuidRx =
            new("(\"m_FireBeingUsedGUID\"\\s*:\\s*\")[^\"]*(\")", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// The pot as the sender saved it names its fire by the sender's id for that fire, which this game's copy of the fire
        /// may not share (a fire without an id of its own gets one from whichever game sends it first). Loading it here must
        /// find this game's fire, so the name is made this game's.
        /// </summary>
        internal static string WithFireGuid(string potText, Fire fire)
        {
            if (string.IsNullOrEmpty(potText) || fire == null) return potText;
            try
            {
                var m = _fireGuidRx.Match(potText);
                if (!m.Success) return potText;
                string g = EnsureGuid(fire.gameObject);
                if (string.IsNullOrEmpty(g)) return potText;
                return potText.Substring(0, m.Index) + m.Groups[1].Value + g + m.Groups[2].Value + potText.Substring(m.Index + m.Length);
            }
            catch { return potText; }
        }

        private static string WhatOf(in PotSnap s) => s.Kind == 1 ? s.ItemPrefab : s.Kind == 2 ? Inv($"snow {s.Snow}") : s.Kind == 3 ? Inv($"water {s.Water}") : "empty";

        private void SendPot(PotTrack t, PotSnap s, byte why, string scene, float now, byte target = NoOne)
        {
            if (Applying || !Active) return;
            // a real pot gets an id (as a dropped item does); the game's stand-in pot is not saved and is known by its place
            string potGuid = "";
            if (!s.Dummy && t.Gear != null) potGuid = t.Guid = EnsureGuid(t.Go);
            string key = RevKey(s.Dummy, potGuid, s.PlaceKey, s.Pos);
            _potRev.TryGetValue(key, out var rev);
            if (why == PotWhyState) { rev.Rev++; rev.At = now; rev.By = _net.LocalId; _potRev[key] = rev; }
            string itemGuid = "", itemPrefab = "", itemText = "", potText = "";
            GearItem item = null;
            try { item = t.Pot.m_GearItemBeingCooked; } catch { }
            if (item != null)
            {
                itemGuid = EnsureGuid(item.gameObject); itemPrefab = PrefabName(item.gameObject);
                // the food as the game saves it: a game that lacks it builds the very same item
                if (why != PotWhyBeat) { try { itemText = item.SerializeToString() ?? ""; } catch (Exception e) { CoopMod.Log("Cooking: food serialize: " + e.Message); } }
            }
            // the pot as the game saves it names the food by the id given above, so serialize after that
            if (why != PotWhyBeat) { try { potText = t.Pot.Serialize() ?? ""; } catch (Exception e) { CoopMod.Log("Cooking: pot serialize: " + e.Message); } }
            byte flags = 0;
            if (s.Attached) flags |= PotFlagAttached;
            if (s.Dummy) flags |= PotFlagDummy;
            if (item != null) flags |= PotFlagItem;
            if (itemText.Length > 0) flags |= PotFlagItemText;

            var w = _net.Begin(Msg.PotState);
            WritePot(w, scene, _net.LocalId, why, rev.Rev, flags, target, potGuid, t.Prefab, s, itemGuid, itemPrefab, potText, itemText);
            if (why == PotWhyBeat)
            {
                CookBeatsSent++;
                if (_net.Mode == NetMode.Host) { SendToScene(w, scene); return; } // as with fire beats: only who stands here
            }
            else if (why == PotWhySnapshot)
            {
                CookSnapsSent++;
                if (_net.Mode == NetMode.Host) { if (target != NoOne) _net.SendTo(target, w, DeliveryMethod.ReliableOrdered); return; }
            }
            else
            {
                CookSent++;
                string what = WhatOf(s);
                CookLast = $"sent {t.Prefab} {(s.Attached ? "on " + (s.PlaceKey ?? "a place") : "loose")} {what} rev {rev.Rev}";
                CoopMod.Log($"Cooking: {t.Prefab}{(s.Dummy ? " (stand-in pot)" : "")} {(s.Attached ? "on " + (s.PlaceKey ?? "a cooking place") : "not on a fire")}: {what}, state {(CookingPotItem.CookingState)s.State}, {s.Elapsed * 60f:0.0} min cooked (rev {rev.Rev}{(itemText.Length > 0 ? ", with the food item" : "")})");
            }
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private void SendPotGone(PotTrack t, string scene, float now)
        {
            if (Applying || !Active) return;
            var s = t.Last;
            string potGuid = s.Dummy ? "" : (t.Guid ?? "");
            string key = RevKey(s.Dummy, potGuid, s.PlaceKey, s.Pos);
            _potRev.TryGetValue(key, out var rev);
            rev.Rev++; rev.At = now; rev.By = _net.LocalId; _potRev[key] = rev;
            byte flags = 0;
            if (s.Attached) flags |= PotFlagAttached;
            if (s.Dummy) flags |= PotFlagDummy;
            if (s.ItemPtr != IntPtr.Zero) flags |= PotFlagItem;
            var w = _net.Begin(Msg.PotState);
            WritePot(w, scene, _net.LocalId, PotWhyGone, rev.Rev, flags, NoOne, potGuid, t.Prefab, s, s.ItemGuid ?? "", s.ItemPrefab ?? "", "", "");
            CookGoneSent++;
            CookLast = $"sent gone {t.Prefab} rev {rev.Rev}";
            CoopMod.Log($"Cooking: {t.Prefab}{(s.Dummy ? " (stand-in pot)" : "")} {(s.Attached ? "on " + (s.PlaceKey ?? "a cooking place") : "")} was taken here{(s.ItemPtr != IntPtr.Zero ? " with " + s.ItemPrefab : "")} (rev {rev.Rev})");
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void WritePot(NetDataWriter w, string scene, byte sender, byte why, uint rev, byte flags, byte target, string potGuid, string prefab, in PotSnap s,
            string itemGuid, string itemPrefab, string potText, string itemText)
        {
            w.Put(scene ?? ""); w.Put(sender); w.Put(why); w.Put(rev); w.Put(flags); w.Put(target);
            w.Put(potGuid ?? ""); w.Put(prefab ?? "");
            w.Put(s.Pos.x); w.Put(s.Pos.y); w.Put(s.Pos.z); w.Put(s.Rot.x); w.Put(s.Rot.y); w.Put(s.Rot.z); w.Put(s.Rot.w);
            w.Put(s.Hp);
            w.Put(s.FireGuid ?? ""); w.Put(s.FirePos.x); w.Put(s.FirePos.y); w.Put(s.FirePos.z);
            w.Put((short)s.Slot); w.Put(s.PlaceKey ?? ""); w.Put(s.GppPos.x); w.Put(s.GppPos.y); w.Put(s.GppPos.z);
            w.Put(s.Elapsed); w.Put(s.Grace); w.Put(s.Snow); w.Put(s.Water); w.Put(s.State);
            w.Put(itemGuid ?? ""); w.Put(itemPrefab ?? "");
            w.Put(potText ?? ""); w.Put(itemText ?? "");
        }

        /// <summary>A friend has arrived in this scene: the game that decides here sends every pot and fire as it is now.</summary>
        private void OnCookPlayerInWorld(byte id, string scene)
        {
            try
            {
                if (!Active || !_potBaseline || string.IsNullOrEmpty(scene) || scene != CoopMod.CurrentScene() || scene != _appliedScene) return;
                if (!SceneAuthority(scene)) return;
                FireBeatSoon();
                float now = Time.realtimeSinceStartup;
                int n = 0;
                foreach (var t in _potTracks.Values)
                {
                    bool alive; try { alive = t.Pot != null && t.Go != null && t.Go.activeInHierarchy && (t.Gear == null || !t.Gear.m_InPlayerInventory); } catch { alive = false; }
                    if (!alive) continue;
                    var s = SnapOf(t.Pot, t.Gear);
                    if (!s.Interesting) continue;
                    SendPot(t, s, PotWhySnapshot, scene, now, id); n++;
                }
                if (n > 0) CoopMod.Log($"Cooking: player {id} arrived here: sent them the {n} pot(s) of this scene");
            }
            catch (Exception e) { CoopMod.Log("Cooking: newcomer: " + e.Message); }
        }

        // ---------------- receiving ----------------
        private void OnCookMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.PotState && msg != Msg.PotClaim && msg != Msg.FireEvent) return;
            if (!_worldShared()) return;
            try
            {
                if (msg == Msg.FireEvent) { OnFireEvent(from, r); return; }
                if (msg == Msg.PotClaim) { OnPotClaim(from, r); return; }
                string scene = r.GetString();
                byte said = r.GetByte();
                byte why = r.GetByte(); uint rev = r.GetUInt(); byte flags = r.GetByte(); byte target = r.GetByte();
                byte sender = _net.Mode == NetMode.Host ? from : said;
                if (_net.Mode == NetMode.Host)
                {
                    // passed on first (a raw copy of the rest), under the id of who really sent it
                    var relay = _net.Begin(Msg.PotState);
                    relay.Put(scene); relay.Put(from); relay.Put(why); relay.Put(rev); relay.Put(flags); relay.Put(target);
                    relay.Put(r.RawData, r.Position, r.AvailableBytes);
                    if (why == PotWhySnapshot) { if (target != NoOne && target != _net.LocalId) _net.SendTo(target, relay, DeliveryMethod.ReliableOrdered); }
                    else if (why == PotWhyBeat) SendToScene(relay, scene, from);
                    else _net.Send(relay, DeliveryMethod.ReliableOrdered, from);
                }
                if (sender == _net.LocalId) return;
                if (why == PotWhySnapshot && target != _net.LocalId) return;
                var op = PotOp.Read(r, scene, sender, why, rev, flags, target);
                if (op.Why == PotWhyBeat) CookBeatsGot++; else CookGot++;
                if (!AcceptRev(op)) return;
                if (Network.RelayOnly) return; // a region copy that already holds this change was loaded meanwhile
                if (op.Why == PotWhyBeat)
                {
                    // a beat is for who stands there: elsewhere the region copy brings the pot's times anyway
                    if (!WorldSync.InGame() || op.Scene != CoopMod.CurrentScene()) return;
                }
                else PruneQueuedPots(op);
                Enqueue(op);
            }
            catch (Exception e) { CoopMod.Log($"Cooking: message {msg} from {from}: {e.Message}"); }
        }

        /// <summary>
        /// Is this change newer than what this game knows of that pot? Changes are numbered per pot. A lower number is
        /// only refused while the newer change is fresh (3 s): that is the case of two players acting at once. After that
        /// the order of arrival is the order of events. A tie goes to the lower player id (the same answer everywhere).
        /// </summary>
        private bool AcceptRev(PotOp op)
        {
            float now = Time.realtimeSinceStartup;
            _potRev.TryGetValue(op.Key, out var k);
            if (op.Why == PotWhyBeat) return op.Rev >= k.Rev || now - k.At > 3f;
            if (op.Why == PotWhySnapshot)
            {
                bool fresh = op.Rev >= k.Rev || now - k.At > 3f;
                if (fresh && op.Rev > k.Rev) { k.Rev = op.Rev; k.By = op.Sender; _potRev[op.Key] = k; }
                return fresh;
            }
            bool ok = k.Rev == 0 || op.Rev > k.Rev || now - k.At > 3f || (op.Rev == k.Rev && op.Sender < k.By);
            if (!ok)
            {
                CookStale++;
                CoopMod.Log($"Cooking: a change of {op.Prefab} by player {op.Sender} (rev {op.Rev}) is older than the one known here (rev {k.Rev} by player {k.By}): not applied");
                return false;
            }
            k.Rev = Math.Max(op.Rev, k.Rev); k.At = now; k.By = op.Sender;
            _potRev[op.Key] = k;
            return true;
        }

        /// <summary>A pot's state is whole: of several waiting for a scene this game is not in, the newest is enough.</summary>
        private void PruneQueuedPots(PotOp newer)
        {
            if (!_queued.TryGetValue(newer.Scene ?? "", out var list) || list.Count == 0) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is not PotOp old || old.Key != newer.Key) continue;
                // a waiting "this pot is gone" still has its own food copy to clear: keep those
                if (old.Why == PotWhyGone) continue;
                list.RemoveAt(i); CookQueuedPruned++;
            }
        }

        private sealed class PotOp : Op
        {
            public byte Sender, Why, Flags, State, Target; public uint Rev;
            public string PotGuid, Prefab, FireGuid, ItemGuid, ItemPrefab, PotText, ItemText, Key, PlaceKey;
            public Vector3 Pos, FirePos, GppPos; public Quaternion Rot; public float Hp, Elapsed, Grace; public long Snow, Water; public int Slot;
            public bool Attached => (Flags & PotFlagAttached) != 0;
            public bool Dummy => (Flags & PotFlagDummy) != 0;
            public bool HasItem => (Flags & PotFlagItem) != 0;
            public int Kind => HasItem ? 1 : Snow > 0 ? 2 : Water > 0 ? 3 : 0;
            public bool Sounded;
            public bool Retry, Deferred; // (0.15.1) the verify is the real second try (stand-in pot) / was put off once already

            public static PotOp Read(NetDataReader r, string scene, byte sender, byte why, uint rev, byte flags, byte target)
            {
                var op = new PotOp { Scene = scene, Sender = sender, Why = why, Rev = rev, Flags = flags, Target = target };
                op.PotGuid = r.GetString(); op.Prefab = r.GetString();
                op.Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                op.Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                op.Hp = r.GetFloat();
                op.FireGuid = r.GetString(); op.FirePos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                op.Slot = r.GetShort(); op.PlaceKey = r.GetString(); op.GppPos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                op.Elapsed = r.GetFloat(); op.Grace = r.GetFloat(); op.Snow = r.GetLong(); op.Water = r.GetLong(); op.State = r.GetByte();
                op.ItemGuid = r.GetString(); op.ItemPrefab = r.GetString();
                op.PotText = r.GetString(); op.ItemText = r.GetString();
                // the pot's saved state carries the sender's own "hours played": make it this game's (see StampHours)
                op.PotText = StampHours(op.PotText, "m_HoursPlayedWhenSerialized");
                // the sender's name for the cooking place (the same name here: see MakePlace)
                if (!op.Attached || string.IsNullOrEmpty(op.PlaceKey)) op.PlaceKey = null;
                op.Key = RevKey(op.Dummy, op.PotGuid, op.PlaceKey, op.Pos);
                return op;
            }

            public string What => Kind == 1 ? ItemPrefab : Kind == 2 ? Inv($"snow {Snow}") : Kind == 3 ? Inv($"water {Water}") : "empty";

            public override void Apply() { Instance.ApplyPot(this, false); }
        }

        // (a friend's name: ItemSync.NameOf in ItemGuard.cs, the same partial class; integration removed this file's copy)

        /// <summary>Applying is true here (SafeApply, or the verify pass): nothing this does is reported back.</summary>
        private void ApplyPot(PotOp op, bool verify)
        {
            float now = Time.realtimeSinceStartup;
            Fire fire = (op.Attached || !string.IsNullOrEmpty(op.FireGuid)) ? FindFire(op.FireGuid, op.FirePos, 1.0f) : null;
            PlaceInfo place = op.Attached ? PlaceFor(fire, op.Slot, op.GppPos) : null;
            GearPlacePoint gpp = place?.Gpp;
            if (fire == null && place != null) fire = place.Fire;
            if (op.Why != PotWhyBeat)
            {
                // what the game does next because of this (a stand-in pot appearing, ...) is not this player's doing
                QuietPlace(op.Pos, now);
                if (place != null) QuietPlace(place.Pos, now);
            }

            CookingPotItem pot = FindPot(op, gpp, out bool inBag);
            string who = NameOf(op.Sender);

            if (inBag)
            {
                // this player picked that very pot up a moment ago: its own "gone" is on the way and wins or loses by revision
                CookNotFound++;
                CoopMod.Log($"Cooking: {op.Prefab} from {who} is in this player's bag here: not applied");
                return;
            }
            if (op.Why == PotWhyBeat)
            {
                if (pot == null) { CookNotFound++; return; }
                if (op.Kind == 1 && !string.IsNullOrEmpty(op.ItemGuid)) _authItem[op.Key] = (op.ItemGuid, op.ItemPrefab);
                // times only, and only if the pot holds the same kind of thing here (else a change is under way);
                // snow and water are one thing a step apart (melting)
                var here = SnapOf(pot, GearOfPot(pot));
                if (here.Kind != op.Kind && !(here.Kind >= 2 && op.Kind >= 2)) return;
                ApplyNumbers(pot, op, false);
                if (op.Kind == 1 && here.ItemPrefab == op.ItemPrefab && !string.IsNullOrEmpty(op.ItemGuid) && here.ItemGuid != op.ItemGuid)
                {
                    // the same cooked food made in this game: it takes the authority's id
                    try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(pot.m_GearItemBeingCooked.gameObject, op.ItemGuid); CookRetagged++; } catch { }
                }
                CookApplied++;
                RememberPot(pot);
                return;
            }
            if (op.Why == PotWhyGone) { ApplyPotGone(op, pot, gpp, who, now); return; }

            GearItem potGear = GearOfPot(pot);
            bool made = false;
            if (pot == null && op.Dummy)
            {
                // Food put straight on a cooking place: the game makes its own stand-in pot when the food is placed there.
                if (op.Kind != 1) { if (!verify) CookNotFound++; return; }
                if (gpp == null) { if (!verify) { CookNotFound++; CoopMod.Log($"Cooking: no cooking place at {op.GppPos} here for {who}'s {op.ItemPrefab}"); } return; }
                var food = FindOrMakeFood(op);
                if (food == null) { if (!verify) CookApplyFailed++; return; }
                try { food.transform.position = op.Pos; food.transform.rotation = op.Rot; } catch { }
                try { gpp.PlaceGear(food, true); } catch (Exception e) { CoopMod.Log("Cooking: place food: " + e.Message); }
                pot = PotAt(gpp);
                if (pot == null && verify) { try { gpp.MaybeInstantiateDummyCookingPot(); } catch { } pot = PotAt(gpp); }
                if (pot == null)
                {
                    if (!verify) { op.Retry = true; LaterVerify(op, now); return; }
                    // A copy lying there without cooking could be picked up here as a second meal: it goes. The pot's next
                    // change (or the authority's snapshot when somebody arrives) tries again.
                    CookApplyFailed++;
                    CoopMod.Log($"Cooking: the game did not start cooking {who}'s {op.ItemPrefab} on the cooking place here; the copy is removed rather than left to be taken twice");
                    try { if (gpp.m_PlacedGear != null && gpp.m_PlacedGear.Pointer == food.Pointer) gpp.m_PlacedGear = null; } catch { }
                    try { _lastRemoteRemoval = now; GearManager.DestroyGearObject(food); } catch { }
                    return;
                }
                potGear = GearOfPot(pot);
            }
            else if (pot == null)
            {
                try
                {
                    potGear = GearItem.InstantiateGearItem(op.Prefab);
                    if (potGear == null) { CookApplyFailed++; CoopMod.Log($"Cooking: unknown pot {op.Prefab}"); return; }
                    var go = potGear.gameObject;
                    go.transform.position = op.Pos; go.transform.rotation = op.Rot;
                    try { potGear.CurrentHP = op.Hp; } catch { }
                    if (!string.IsNullOrEmpty(op.PotGuid)) { try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, op.PotGuid); } catch (Exception e) { CoopMod.Log("Cooking: pot id: " + e.Message); } }
                    go.SetActive(true);
                    pot = PotOfGear(potGear);
                    made = true; CookMadePots++;
                }
                catch (Exception e) { CookApplyFailed++; CoopMod.Log($"Cooking: could not make {op.Prefab}: {e.Message}"); return; }
                if (pot == null) { CookApplyFailed++; CoopMod.Log($"Cooking: {op.Prefab} is not a cooking pot in this game"); return; }
            }

            var before = SnapOf(pot, potGear);

            // ---- where it stands
            bool newlyPlaced = false;
            if (op.Attached && gpp != null)
            {
                if (before.GppPtr != gpp.Pointer)
                {
                    if (!op.Dummy) { try { pot.transform.position = op.Pos; pot.transform.rotation = op.Rot; } catch { } }
                    AttachPot(pot, potGear, fire, gpp, op.Dummy, verify);
                    newlyPlaced = true;
                }
            }
            else if (!op.Attached)
            {
                if (before.Attached)
                {
                    try { var old = pot.m_GearPlacePointAttachedTo; pot.DetachFromFire(); if (old != null && potGear != null && old.m_PlacedGear != null && old.m_PlacedGear.Pointer == potGear.Pointer) old.m_PlacedGear = null; }
                    catch (Exception e) { CoopMod.Log("Cooking: detach: " + e.Message); }
                }
                try { if (Vector3.Distance(pot.transform.position, op.Pos) > 0.05f) { pot.transform.position = op.Pos; pot.transform.rotation = op.Rot; } } catch { }
            }
            else if (!verify) CoopMod.Log($"Cooking: no cooking place at {op.GppPos} here; {who}'s {op.Prefab} stands where it was put");
            if (!op.Dummy && potGear != null) { try { if (Mathf.Abs(potGear.CurrentHP - op.Hp) > 0.01f) potGear.CurrentHP = op.Hp; } catch { } }

            // ---- what is in it
            bool changed = ApplyContent(pot, op, before, who, verify, fire ?? place?.Fire);
            ApplyNumbers(pot, op, changed);

            if (!verify)
            {
                CookApplied++;
                CookLast = $"got {op.Prefab} {op.What} from {who} rev {op.Rev}";
                if (made || newlyPlaced || changed)
                    CoopMod.Log($"Cooking: got {op.Prefab}{(op.Dummy ? " (stand-in pot)" : "")} from {who}: {(op.Attached ? "on " + (place != null ? place.Key : "a place not found here") : "not on a fire")}, {op.What}, {op.Elapsed * 60f:0.0} min cooked (rev {op.Rev}{(made ? ", pot made here" : "")}{(op.Why == PotWhySnapshot ? ", scene snapshot" : "")})");
                // what the friend hears: the pot being put down (the game plays the sizzling and boiling of the copy by itself)
                if (newlyPlaced && !op.Dummy && !op.Sounded && op.Why == PotWhyState)
                {
                    op.Sounded = true;
                    string ev = op.Prefab.IndexOf("Can", StringComparison.OrdinalIgnoreCase) >= 0 ? "PLAY_COOKINGPLACETINCAN"
                        : op.Prefab.IndexOf("Skillet", StringComparison.OrdinalIgnoreCase) >= 0 ? "PLAY_COOKINGPLACEMENTSKILLET" : "PLAY_COOKINGPLACEPOT";
                    try { GameSound.PlayAt("cook:" + op.Sender, ev, op.Pos); } catch { }
                }
                LaterVerify(op, now);
            }
            else
            {
                var after = SnapOf(pot, GearOfPot(pot));
                bool okPlace = !op.Attached || gpp == null || after.GppPtr == gpp.Pointer;
                bool okKind = after.Kind == op.Kind && (!op.HasItem || after.ItemGuid == op.ItemGuid || after.ItemPrefab == op.ItemPrefab);
                if (!okPlace || !okKind)
                {
                    CookApplyFailed++;
                    CoopMod.Log($"Cooking: {who}'s {op.Prefab} could not be made the same here: wanted {(op.Attached ? "on a place" : "loose")} with {op.What}, have {(after.Attached ? "on a place" : "loose")} with {WhatOf(after)}");
                }
            }
            RememberPot(pot);
        }

        private void LaterVerify(PotOp op, float now) { _potVerify.Add((op, now + 0.7f)); }

        private void DoPotVerifies(float now)
        {
            for (int i = _potVerify.Count - 1; i >= 0; i--)
            {
                var (op, at) = _potVerify[i];
                if (now < at) continue;
                _potVerify.RemoveAt(i);
                if (op.Scene != CoopMod.CurrentScene()) continue;
                // a newer change of the same pot has been applied meanwhile: that one has its own check
                if (_potRev.TryGetValue(op.Key, out var k) && k.Rev > op.Rev) continue;
                // (0.15.1) this player used that pot since the friend's change was applied (took the water a moment after
                // the friend put it in, say): the check would put the old content back. Put off once: by then this player's own
                // change has been sent (and the revision check above drops the check); if they only looked, it runs.
                if (!op.Retry && !op.Deferred && LocalUsedSince(op, at - 0.7f)) { op.Deferred = true; _potVerify.Add((op, now + 0.6f)); continue; }
                bool was = Applying; Applying = true;
                try { ApplyPot(op, true); }
                catch (Exception e) { CoopMod.Log("Cooking: check of an applied pot: " + e.Message); }
                finally { Applying = was; }
            }
        }

        private bool TookHereLately(PotTrack t, in PotSnap cur, float now)
        {
            if (_lastLocalTake.Key == null || now - _lastLocalTake.At > MarkLife) return false;
            string key = cur.PlaceKey ?? t.Last.PlaceKey ?? ClaimKeyOf(t.Pot);
            return key == _lastLocalTake.Key;
        }

        private bool LocalUsedSince(PotOp op, float since)
        {
            string key = op.PlaceKey ?? op.Key;
            if (_lastLocalTake.Key == key && _lastLocalTake.At > since) return true;
            if (!string.IsNullOrEmpty(op.PlaceKey) && _placeMark.TryGetValue(op.PlaceKey, out var at) && at > since) return true;
            return false;
        }

        private CookingPotItem FindPot(PotOp op, GearPlacePoint gpp, out bool inBag)
        {
            inBag = false;
            if (!op.Dummy && !string.IsNullOrEmpty(op.PotGuid))
            {
                try
                {
                    var go = PdidTable.GetGameObject(op.PotGuid);
                    if (go != null)
                    {
                        var g = go.GetComponent<GearItem>();
                        if (g != null && g.m_InPlayerInventory) { inBag = true; return null; }
                        var pot = go.GetComponent<CookingPotItem>();
                        if (pot != null) return pot;
                    }
                }
                catch { }
            }
            if (op.Dummy)
            {
                var pot = PotAt(gpp);
                // a real pot standing there is somebody's pot, not the stand-in this message means
                return pot != null && IsDummy(pot) ? pot : null;
            }
            // the same kind of pot on the same spot that has no id yet (it was put down before this game heard of it)
            CookingPotItem best = null; float bestD = 0.5f;
            foreach (var t in _potTracks.Values)
            {
                try
                {
                    if (t.Pot == null || t.Prefab != op.Prefab || IsDummy(t.Pot)) continue;
                    if (t.Gear != null && t.Gear.m_InPlayerInventory) continue;
                    var g = GuidOf(t.Go);
                    if (!string.IsNullOrEmpty(g) && g != op.PotGuid) continue;
                    float d = Vector3.Distance(t.Pot.transform.position, op.Pos);
                    if (d < bestD) { bestD = d; best = t.Pot; }
                }
                catch { }
            }
            if (best != null && !string.IsNullOrEmpty(op.PotGuid)) { try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(best.gameObject, op.PotGuid); } catch { } }
            return best;
        }

        /// <summary>Put the pot (or, for a stand-in pot, the food) on the place the way the game does after loading; if that does not take, by hand.</summary>
        private void AttachPot(CookingPotItem pot, GearItem potGear, Fire fire, GearPlacePoint gpp, bool dummy, bool verify)
        {
            if (!dummy && potGear != null)
            {
                try { gpp.PlaceGear(potGear, true); } catch (Exception e) { CoopMod.Log("Cooking: place pot: " + e.Message); }
            }
            bool on = false;
            try { on = pot.m_GearPlacePointAttachedTo != null && pot.m_GearPlacePointAttachedTo.Pointer == gpp.Pointer; } catch { }
            if (on) return;
            try
            {
                if (fire == null) fire = gpp.m_FireToAttach;
                pot.AttachToFire(fire, gpp);
                if (!dummy && potGear != null && gpp.m_PlacedGear == null) gpp.m_PlacedGear = potGear;
                if (verify) CoopMod.Log($"Cooking: {PrefabName(pot.gameObject)} attached to its fire by hand (the game's own placing did not take)");
            }
            catch (Exception e) { CoopMod.Log("Cooking: attach to fire: " + e.Message); }
        }

        private GearItem FindOrMakeFood(PotOp op)
        {
            if (!string.IsNullOrEmpty(op.ItemGuid))
            {
                try
                {
                    // already here (made by an earlier message, or laid down as a ground item by the item sync)
                    var go = PdidTable.GetGameObject(op.ItemGuid);
                    if (go != null) { var g = go.GetComponent<GearItem>(); if (g != null && !g.m_InPlayerInventory) return g; }
                }
                catch { }
            }
            if (string.IsNullOrEmpty(op.ItemPrefab)) return null;
            GearItem gi = null;
            if (!string.IsNullOrEmpty(op.ItemText))
            {
                try { gi = GameCompat.InstantiateAndDeserializeGearItem(op.ItemPrefab, op.ItemText); }
                catch (Exception e) { CoopMod.Log($"Cooking: {op.ItemPrefab} could not be built from its full description ({e.Message}): building a plain one"); }
            }
            if (gi == null) { try { gi = GearItem.InstantiateGearItem(op.ItemPrefab); } catch (Exception e) { CoopMod.Log("Cooking: make food: " + e.Message); } }
            if (gi == null) { CoopMod.Log($"Cooking: unknown food {op.ItemPrefab}"); return null; }
            try
            {
                var go = gi.gameObject;
                go.transform.position = op.Pos; go.transform.rotation = op.Rot;
                // the number the item had in the sender's game may belong to something in this bag
                try { var inv = GameManager.GetInventoryComponent(); if (inv != null && inv.FindByInstanceID(gi.m_InstanceID) != null) gi.m_InstanceID = gi.GetInstanceID(); } catch { }
                if (!string.IsNullOrEmpty(op.ItemGuid)) ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, op.ItemGuid);
                go.SetActive(true);
            }
            catch (Exception e) { CoopMod.Log("Cooking: food id: " + e.Message); }
            CookMadeItems++;
            return gi;
        }

        /// <summary>Make the pot hold what the message says. True if something had to change.</summary>
        private bool ApplyContent(CookingPotItem pot, PotOp op, in PotSnap before, string who, bool verify, Fire fire)
        {
            bool changed = false;
            string potText = WithFireGuid(op.PotText, fire);
            GearItem local = null; try { local = pot.m_GearItemBeingCooked; } catch { }
            if (op.HasItem)
            {
                bool same = local != null && (before.ItemGuid == op.ItemGuid || (string.IsNullOrEmpty(op.ItemGuid) && before.ItemPrefab == op.ItemPrefab));
                if (local != null && !same) { RemoveContent(pot, local, op, who); local = null; changed = true; }
                if (local == null)
                {
                    var food = FindOrMakeFood(op);
                    if (food == null) return changed;
                    changed = true;
                    if (!verify)
                    {
                        // the game's own way of taking a saved pot back up: it looks the food up by its id and sets the looks
                        if (!string.IsNullOrEmpty(potText)) { try { pot.Deserialize(potText); } catch (Exception e) { CoopMod.Log("Cooking: pot state: " + e.Message); } }
                    }
                    else
                    {
                        // it did not pick the food up by itself: hand it over directly
                        try
                        {
                            pot.m_GearItemBeingCooked = food;
                            try { pot.HideItemBeingCooked(); } catch { }
                            CookLinkedDirectly++;
                            CoopMod.Log($"Cooking: {op.ItemPrefab} linked to {op.Prefab} directly (the game's own loading did not link it)");
                        }
                        catch (Exception e) { CoopMod.Log("Cooking: link food: " + e.Message); }
                    }
                }
            }
            else
            {
                if (local != null) { RemoveContent(pot, local, op, who); changed = true; }
                bool liquidDiffers = before.Snow != op.Snow || before.Water != op.Water;
                if ((changed || liquidDiffers) && !verify && !string.IsNullOrEmpty(potText))
                {
                    changed = true;
                    try { pot.Deserialize(potText); } catch (Exception e) { CoopMod.Log("Cooking: pot state: " + e.Message); }
                }
                else if (liquidDiffers) changed = true;
                // a friend took what this player was just taking too (both pressed at the same moment)
                if (before.Kind != 0 && op.Kind == 0) NoteRemoteTake(op, who);
            }
            if (changed) { try { pot.m_ForceParticleUpdate = true; } catch { } }
            return changed;
        }

        /// <summary>
        /// Times and litres, as numbers (the fields are what the game's own Update cooks with). A copy that is already a
        /// step further (its food cooked, say) is not wound back: the authority gets there in a moment.
        /// </summary>
        private static void ApplyNumbers(CookingPotItem pot, PotOp op, bool all)
        {
            try
            {
                byte here = 0; try { here = (byte)pot.m_CookingState; } catch { }
                if (all || here <= op.State)
                {
                    if (all || Mathf.Abs(pot.m_CookingElapsedHours - op.Elapsed) > 0.002f) pot.m_CookingElapsedHours = op.Elapsed;
                    if (all || Mathf.Abs(pot.m_GracePeriodElapsedHours - op.Grace) > 0.002f) pot.m_GracePeriodElapsedHours = op.Grace;
                }
                if (pot.m_LitersSnowBeingMelted.m_Units != op.Snow) pot.m_LitersSnowBeingMelted = new ItemLiquidVolume { m_Units = op.Snow };
                if (pot.m_LitersWaterBeingBoiled.m_Units != op.Water) pot.m_LitersWaterBeingBoiled = new ItemLiquidVolume { m_Units = op.Water };
            }
            catch (Exception e) { if (!_saidNumbersError) { _saidNumbersError = true; CoopMod.Log("Cooking: setting a pot's times: " + e.Message + " (said once)"); } }
        }

        /// <summary>
        /// The pot here holds food the message does not know: this game's display copy of something that changed. It goes,
        /// with one exception: if this player put that very item in a moment ago (both used the pot at once and the friend's
        /// change won), it goes back into this player's bag instead of being lost.
        /// </summary>
        private void RemoveContent(CookingPotItem pot, GearItem local, PotOp op, string who)
        {
            float now = Time.realtimeSinceStartup;
            bool mine = _lastLocalPut.Item != IntPtr.Zero && _lastLocalPut.Item == local.Pointer && now - _lastLocalPut.At < 6f;
            string name = "?"; try { name = PrefabName(local.gameObject); } catch { }
            try { pot.m_GearItemBeingCooked = null; } catch { }
            if (mine)
            {
                try
                {
                    _lastLocalPut = (IntPtr.Zero, 0f);
                    var pm = GameManager.GetPlayerManagerComponent();
                    local.gameObject.SetActive(true);
                    pm.AddItemToPlayerInventory(local, false, false);
                    CookDisplaced++;
                    CoopMod.Log($"Cooking: {who} changed this pot at the same moment ({op.What}); this player's {name} is back in the bag");
                    CoopMod.Hud(L.T($"{who} tencereyi senden önce kullandı: {GearName(local)} çantana geri döndü", $"{who} used the pot first: your {GearName(local)} is back in your bag"));
                    return;
                }
                catch (Exception e) { CoopMod.Log("Cooking: giving the food back: " + e.Message); }
            }
            try { _lastRemoteRemoval = now; GearManager.DestroyGearObject(local); } catch (Exception e) { CoopMod.Log("Cooking: remove food copy: " + e.Message); }
        }

        private static string GearName(GearItem g) { try { return g.DisplayName; } catch { return "?"; } }

        private void NoteRemoteTake(PotOp op, string who)
        {
            float now = Time.realtimeSinceStartup;
            string key = op.PlaceKey ?? op.Key;
            if (_lastLocalTake.Key == key && now - _lastLocalTake.At < 3f)
            {
                CookDupes++;
                CoopMod.Log($"Cooking: DUPLICATE? {who} and this player took the content of {op.Prefab} within {now - _lastLocalTake.At:0.0} s of each other (both may have it now)");
            }
        }

        private void ApplyPotGone(PotOp op, CookingPotItem pot, GearPlacePoint gpp, string who, float now)
        {
            CookGoneApplied++;
            NoteRemoteTake(op, who);
            GearItem food = null;
            if (pot != null) { try { food = pot.m_GearItemBeingCooked; pot.m_GearItemBeingCooked = null; } catch { } }
            // the food copy the sender's pot held, wherever it is here (not in a bag)
            if (food == null && !string.IsNullOrEmpty(op.ItemGuid))
            {
                try { var go = PdidTable.GetGameObject(op.ItemGuid); if (go != null) { var g = go.GetComponent<GearItem>(); if (g != null && !g.m_InPlayerInventory) food = g; } } catch { }
            }
            string foodName = "";
            if (food != null) { try { foodName = PrefabName(food.gameObject); _lastRemoteRemoval = now; GearManager.DestroyGearObject(food); } catch (Exception e) { CoopMod.Log("Cooking: remove food copy: " + e.Message); } }
            if (pot != null)
            {
                try
                {
                    _potTracks.Remove(pot.Pointer);
                    var gear = GearOfPot(pot);
                    try { pot.DetachFromFire(); } catch { }
                    try { if (gpp != null && gear != null && gpp.m_PlacedGear != null && gpp.m_PlacedGear.Pointer == gear.Pointer) gpp.m_PlacedGear = null; } catch { }
                    _lastRemoteRemoval = now;
                    if (gear != null) GearManager.DestroyGearObject(gear); else UnityEngine.Object.Destroy(pot.gameObject);
                }
                catch (Exception e) { CoopMod.Log("Cooking: remove pot copy: " + e.Message); }
            }
            CookLast = $"got gone {op.Prefab} from {who} rev {op.Rev}";
            CoopMod.Log($"Cooking: {who} took {op.Prefab}{(op.Dummy ? " (stand-in pot)" : "")}{(foodName.Length > 0 ? " with " + foodName : "")}: {(pot != null ? "removed here" : "its copy was already gone here")}");
        }

        // ---------------- claims (decided by the host, first asker wins) ----------------
        private void SendClaimMsg(byte to, byte sub, string key, byte holder, string scene)
        {
            var w = _net.Begin(Msg.PotClaim);
            w.Put(scene ?? ""); w.Put(_net.LocalId); w.Put(sub); w.Put(key ?? ""); w.Put(holder);
            if (to == NoOne) _net.Send(w, DeliveryMethod.ReliableOrdered); else _net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
        }

        private bool HolderAlive(in Claim c, float now) => c.Until > now && (c.Id == _net.LocalId || c.Id == Protocol.HostId || _net.Remotes.ContainsKey(c.Id));

        /// <summary>
        /// Host: may player id use that cooking place / pot? Yes unless somebody else uses it (and is still connected). Every
        /// game hears who uses it now (also at each renewal, so their copies of the decision never lapse while it lasts).
        /// The host does not need that scene loaded: the decision is made from the names alone.
        /// </summary>
        private bool HostDecide(byte id, string key, string scene, float now, out byte holder)
        {
            holder = id;
            if (_potClaims.TryGetValue(key, out var c) && c.Id != id && HolderAlive(c, now))
            {
                holder = c.Id;
                SendClaimMsg(NoOne, ClaimHeld, key, c.Id, c.Scene); // the asker learns who has it
                return false;
            }
            _potClaims[key] = new Claim { Id = id, Until = now + ClaimLife, Scene = scene };
            SendClaimMsg(NoOne, ClaimHeld, key, id, scene);
            return true;
        }

        private void AskFor(string key, string scene, float now)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (_myKey != key) { _myKey = key; _myState = MyPending; }
            _myAskAt = now;
            CookClaimAsks++;
            if (_net.Mode == NetMode.Host)
            {
                bool ok = HostDecide(_net.LocalId, key, scene, now, out var holder);
                SetMine(key, ok ? _net.LocalId : holder);
                return;
            }
            if (_myState != MyGranted) _myState = MyPending;
            SendClaimMsg(Protocol.HostId, ClaimAsk, key, _net.LocalId, scene);
        }

        private void ReleaseMine(string scene)
        {
            string key = _myKey;
            _myKey = null; _myState = MyNone;
            if (string.IsNullOrEmpty(key) || _net.Mode == NetMode.Off) return;
            try
            {
                if (_net.Mode == NetMode.Host)
                {
                    if (_potClaims.TryGetValue(key, out var c) && c.Id == _net.LocalId) { _potClaims.Remove(key); SendClaimMsg(NoOne, ClaimHeld, key, NoOne, scene); }
                }
                else if (_net.IsConnected) SendClaimMsg(Protocol.HostId, ClaimRelease, key, _net.LocalId, scene);
            }
            catch { }
        }

        /// <summary>What the host said about the local player's own claim.</summary>
        private void SetMine(string key, byte holder)
        {
            if (key != _myKey) return;
            if (holder == _net.LocalId) { _myState = MyGranted; return; }
            if (holder == NoOne) { if (_myState == MyGranted) _myState = MyPending; return; } // lapsed on the host: asked again at the next renewal
            if (_myState != MyDenied)
            {
                _myState = MyDenied; CookDenied++;
                string who = NameOf(holder);
                CoopMod.Log($"Cooking: {who} was at {key} first; this player's cooking screen is closed");
                BlockedHud(L.T($"{who} şu an bunu kullanıyor", $"{who} is using this right now"));
                // two players in one pot's screens is how a meal gets taken twice: the later one steps back
                try { if (_cookPanel != null && _cookPanel.IsEnabled()) _cookPanel.ExitCookingInterface(); } catch { }
                try { if (_waterPanel != null && _waterPanel.IsEnabled()) _waterPanel.ExitCookingInterface(); } catch { }
            }
        }

        private void OnPotClaim(byte from, NetDataReader r)
        {
            string scene = r.GetString(); r.GetByte(); byte sub = r.GetByte(); string key = r.GetString(); byte holder = r.GetByte();
            float now = Time.realtimeSinceStartup;
            CookClaimNotes++;
            if (_net.Mode == NetMode.Host)
            {
                // a client speaks only for itself: the host takes the real sender's id
                if (sub == ClaimAsk) HostDecide(from, key, scene, now, out _);
                else if (sub == ClaimRelease && _potClaims.TryGetValue(key, out var c) && c.Id == from) { _potClaims.Remove(key); SendClaimMsg(NoOne, ClaimHeld, key, NoOne, scene); }
                return;
            }
            if (sub != ClaimHeld || from != Protocol.HostId) return;
            if (holder == NoOne) _potClaims.Remove(key);
            else _potClaims[key] = new Claim { Id = holder, Until = now + ClaimLife, Scene = scene };
            SetMine(key, holder);
        }

        private void OnCookPlayerLeft(byte id)
        {
            var gone = new List<string>();
            foreach (var kv in _potClaims) if (kv.Value.Id == id) gone.Add(kv.Key);
            foreach (var k in gone)
            {
                _potClaims.Remove(k);
                // whatever they were using is free again
                if (_net.Mode == NetMode.Host) { try { SendClaimMsg(NoOne, ClaimHeld, k, NoOne, ""); } catch { } }
            }
        }

        /// <summary>Is somebody else using this pot / cooking place right now (as the host decided)?</summary>
        internal bool ClaimedByOther(string key, out string who)
        {
            who = null;
            if (string.IsNullOrEmpty(key) || !_potClaims.TryGetValue(key, out var c)) return false;
            if (c.Id == _net.LocalId || !HolderAlive(c, Time.realtimeSinceStartup)) return false;
            who = NameOf(c.Id);
            return true;
        }

        private bool NobodyElseHere(string scene)
        {
            try { return CoopMod.Instance.Players.CountInScene(scene) == 0; } catch { return false; }
        }

        private string LocalBusyKey()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextCookPanels && (_cookPanel == null || _waterPanel == null || _pickerPanel == null))
            {
                _nextCookPanels = now + 2f;
                try { if (_cookPanel == null) _cookPanel = InterfaceManager.GetPanel<Panel_Cooking>(); } catch { }
                try { if (_waterPanel == null) _waterPanel = InterfaceManager.GetPanel<Panel_CookWater>(); } catch { }
                try { if (_pickerPanel == null) _pickerPanel = InterfaceManager.GetPanel<Panel_ActionPicker>(); } catch { }
            }
            try
            {
                if (_cookPanel != null && _cookPanel.IsEnabled())
                {
                    var pot = _cookPanel.m_CookingPotInteractedWith;
                    if (pot != null) return ClaimKeyOf(pot) ?? "";
                    var slot = _cookPanel.m_CookingSlot;
                    if (slot != null) return ClaimKeyOf(slot) ?? "";
                    return "";
                }
            }
            catch { _cookPanel = null; }
            try
            {
                if (_waterPanel != null && _waterPanel.IsEnabled())
                {
                    var pot = _waterPanel.m_CookingPotInteractedWith;
                    return pot != null ? ClaimKeyOf(pot) ?? "" : "";
                }
            }
            catch { _waterPanel = null; }
            try
            {
                // the first menu after looking at a pot or a cooking place
                if (_pickerPanel != null && _pickerPanel.IsEnabled())
                {
                    var go = _pickerPanel.m_ObjectInteractedWith;
                    var pot = go != null ? go.GetComponent<CookingPotItem>() : null;
                    if (pot != null) return ClaimKeyOf(pot) ?? "";
                    var slot = _pickerPanel.m_CookingSlotInteractedWith;
                    if (slot != null) return ClaimKeyOf(slot) ?? "";
                }
            }
            catch { _pickerPanel = null; }
            foreach (var t in _potTracks.Values)
            {
                try { if (t.Pot != null && t.Pot.m_IsBeingInspected) return ClaimKeyOf(t.Pot) ?? ""; } catch { }
            }
            return null;
        }

        private void TickClaims(string scene, float now)
        {
            string busy = LocalBusyKey();
            // a cooking screen is up (or a pot is looked at): the friends' figures show it
            if (busy != null) { try { ActivityApi.SetLocal(ActivityKind.Cook, 0, 0.6f); } catch { } }
            if (string.IsNullOrEmpty(busy)) busy = null;
            if (busy == null && now < _testClaimUntil) busy = _testClaim;
            if (busy == null && now < _myHold) busy = _myKey; // just pressed: the game's screen is not up yet
            if (busy != _myKey)
            {
                if (_myKey != null) ReleaseMine(scene);
                if (busy != null) AskFor(busy, scene, now);
            }
            else if (busy != null && now - _myAskAt >= ClaimRenew) AskFor(busy, scene, now);
            if (_potClaims.Count > 0)
            {
                List<string> old = null;
                foreach (var kv in _potClaims) if (kv.Value.Until < now) (old ??= new List<string>()).Add(kv.Key);
                if (old != null) foreach (var k in old) _potClaims.Remove(k);
            }
        }

        /// <summary>
        /// The local player starts using this pot or cooking place (the game's own interaction is starting). Answers the
        /// line to show if a friend is at it (the interaction is then skipped), else asks for it and answers null.
        /// </summary>
        internal string UseBlocked(CookingPotItem pot, CookingSlot slot)
        {
            if (!Active) return null;
            string key = pot != null ? ClaimKeyOf(pot) : ClaimKeyOf(slot);
            if (string.IsNullOrEmpty(key)) return null;
            if (ClaimedByOther(key, out var who)) { CookBlocked++; return L.T($"{who} şu an bunu kullanıyor", $"{who} is using this right now"); }
            float now = Time.realtimeSinceStartup;
            _myHold = now + 2.5f;
            if (_myKey != key)
            {
                string scene = CoopMod.CurrentScene();
                if (_myKey != null) ReleaseMine(scene);
                AskFor(key, scene, now);
            }
            return null;
        }

        /// <summary>
        /// May the local player take from this pot (strict: or open what leads to taking) right now? Never while a friend
        /// has it; strict also needs the host's yes, unless nobody else is in this scene. Answers the line to show, or null.
        /// </summary>
        internal string TakeBlocked(CookingPotItem pot, CookingSlot slot, bool strict)
        {
            if (!Active) return null;
            string key = pot != null ? ClaimKeyOf(pot) : ClaimKeyOf(slot);
            if (string.IsNullOrEmpty(key)) return null;
            if (ClaimedByOther(key, out var who)) { CookBlocked++; return L.T($"{who} şu an bunu kullanıyor", $"{who} is using this right now"); }
            if (!strict) return null;
            string scene = CoopMod.CurrentScene();
            if (NobodyElseHere(scene)) return null;
            float now = Time.realtimeSinceStartup;
            _myHold = now + 2.5f;
            if (_myKey != key) { if (_myKey != null) ReleaseMine(scene); AskFor(key, scene, now); }
            if (_myKey == key && _myState == MyGranted) return null;
            if (_net.Mode == NetMode.Host) { CookBlocked++; return L.T("Bir arkadaşın bunu kullanıyor", "A friend is using this"); }
            CookWaited++;
            return L.T("Bir saniye… tekrar dene", "One moment… try again");
        }

        internal void NoteLocalTake(CookingPotItem pot)
        {
            try { _lastLocalTake = (ClaimKeyOf(pot), Time.realtimeSinceStartup); } catch { }
            MarkPot(pot);
        }

        internal void PotsDirty(bool list) { _potDirty = true; if (list) _potListDirty = true; }

        internal void BlockedHud(string line)
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastBlockHud < 2f) return;
            _lastBlockHud = now;
            try { CoopMod.Hud(line); } catch { }
        }

        // ---------------- hooks ----------------
        private static void ApplyCookHooks(HarmonyLib.Harmony h)
        {
            void Hook(Type t, string name, Type[] args, string prefix, string postfix)
            {
                _cookHooksWanted++;
                try
                {
                    var m = AccessTools.Method(t, name, args);
                    if (m == null) { CoopMod.Log($"Cooking: {t.Name}.{name} is not in this game version"); return; }
                    HookGuard.Patch(h, m,
                        prefix: prefix != null ? new HarmonyMethod(typeof(CookHooks), prefix) : null,
                        postfix: postfix != null ? new HarmonyMethod(typeof(CookHooks), postfix) : null);
                    _cookHooks++;
                }
                catch (Exception e) { CoopMod.Log($"Cooking: hook {t.Name}.{name} failed ({e.Message})"); }
            }
            var none = Type.EmptyTypes;
            // claims: the start of the game's own interaction with a pot / an empty cooking place
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.PerformInteraction), none, nameof(CookHooks.PotInteractPrefix), null);
            Hook(typeof(CookingSlot), nameof(CookingSlot.PerformInteraction), none, nameof(CookHooks.SlotInteractPrefix), null);
            // what leads to taking: only with the host's yes (or nobody else here)
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.StartInspectMode), none, nameof(CookHooks.PotOpenPrefix), nameof(CookHooks.MarkPostfix));
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.CookingPotCookCallback), none, nameof(CookHooks.PickerOpenPrefix), null);
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.CookingPotWaterCallback), none, nameof(CookHooks.PickerOpenPrefix), null);
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.CookingPotPickUpCallback), none, nameof(CookHooks.PickerPickUpPrefix), nameof(CookHooks.ListDirtyPostfix));
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.CookingSlotCookCallback), none, nameof(CookHooks.PickerOpenPrefix), null);
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.CookingSlotWaterCallback), none, nameof(CookHooks.PickerOpenPrefix), null);
            // taking the content: never while a friend has the pot; marked, so it is told at once
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.PickUpCookedGearItem), new[] { typeof(bool) }, nameof(CookHooks.TakeFoodPrefix), nameof(CookHooks.TakePostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.PickUpCookedItem), none, nameof(CookHooks.TakeFoodPrefix), nameof(CookHooks.TakePostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.PickUpWater), none, nameof(CookHooks.TakePrefix), nameof(CookHooks.TakePostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.PickUpSnow), none, nameof(CookHooks.TakePrefix), nameof(CookHooks.TakePostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.DoSpecialActionFromInspectMode), new[] { typeof(ItemLiquidVolume) }, nameof(CookHooks.SpecialPrefix), nameof(CookHooks.TakePostfix));
            // putting things in, and the pot being put down: marked as this player's doing
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.StartCooking), new[] { typeof(GearItem) }, nameof(CookHooks.PutFoodPrefix), nameof(CookHooks.MarkPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.StartMeltingSnow), new[] { typeof(ItemLiquidVolume) }, null, nameof(CookHooks.MarkPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.StartBoilingWater), new[] { typeof(ItemLiquidVolume), typeof(bool) }, null, nameof(CookHooks.MarkPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.MaybeSpawnGearItemForInspectMode), none, null, nameof(CookHooks.MarkPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.EnterPlaceMesh), none, null, nameof(CookHooks.MarkListPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.ExitPlaceMesh), none, null, nameof(CookHooks.MarkListPostfix));
            Hook(typeof(GearPlacePoint), nameof(GearPlacePoint.DropAndPlaceItem), new[] { typeof(GearItem) }, nameof(CookHooks.PlacePrefix), nameof(CookHooks.ListDirtyPostfix));
            Hook(typeof(CookingPotItem), nameof(CookingPotItem.AttachToFire), new[] { typeof(Fire), typeof(GearPlacePoint) }, null, nameof(CookHooks.ListDirtyPostfix));
            CoopMod.Log($"Cooking: {_cookHooks} of {_cookHooksWanted} hooks in place (claims, taking food and water, putting things in, placing pots); without them pots are only corrected by the 15 s beat");
        }

        // ---------------- test commands ----------------
        private static bool TryNum(string s, out float v) => float.TryParse((s ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        private static string N(float v, string fmt = "0.00") => v.ToString(fmt, CultureInfo.InvariantCulture);

        private static Fire NearestFireTo(Vector3 from, float max, Func<Fire, bool> want, out float dist)
        {
            Fire best = null; dist = max;
            foreach (var f in UnityEngine.Object.FindObjectsOfType<Fire>())
            {
                if (f == null) continue;
                try { if (want != null && !want(f)) continue; } catch { continue; }
                float d = Vector3.Distance(f.transform.position, from);
                if (d <= dist) { dist = d; best = f; }
            }
            return best;
        }

        private string PotText(CookingPotItem pot)
        {
            if (pot == null) return "empty";
            var s = SnapOf(pot, GearOfPot(pot));
            string what = s.Kind == 1 ? s.ItemPrefab : s.Kind == 2 ? "snow=" + s.Snow.ToString(CultureInfo.InvariantCulture) : s.Kind == 3 ? "water=" + s.Water.ToString(CultureInfo.InvariantCulture) : "nothing";
            string pct = ""; try { pct = " cooked=" + N(pot.m_PercentCooked * 100f, "0") + "%"; } catch { }
            return $"{PrefabName(pot.gameObject)}{(s.Dummy ? "(stand-in)" : "")} holds={what}" + (s.Kind != 0 ? $" state={(CookingPotItem.CookingState)s.State}{pct} min={N(s.Elapsed * 60f, "0.0")}" : "");
        }

        private List<PlaceInfo> PlacesOf(Fire f)
        {
            var list = new List<PlaceInfo>();
            foreach (var p in Places(true)) if (p.Fire != null && f != null && p.Fire.Pointer == f.Pointer) list.Add(p);
            list.Sort((a, b) => a.Index.CompareTo(b.Index));
            return list;
        }

        /// <summary>What two games must agree on: every cooking place within reach with what stands and cooks there.</summary>
        internal string CookSummary(float dist, bool log)
        {
            var pt = GameManager.GetPlayerTransform();
            if (pt == null) return "no player";
            var me = pt.position;
            var sb = new System.Text.StringBuilder();
            var keys = new List<string>();
            int fires = 0, places = 0, pots = 0, cooking = 0;
            var seenPots = new HashSet<IntPtr>();
            var all = new List<Fire>(UnityEngine.Object.FindObjectsOfType<Fire>());
            all.Sort((a, b) => Vector3.Distance(a.transform.position, me).CompareTo(Vector3.Distance(b.transform.position, me)));
            foreach (var f in all)
            {
                if (f == null) continue;
                float d = Vector3.Distance(f.transform.position, me);
                if (d > dist) continue;
                fires++;
                bool burning = false; float left = 0f; int coal = 0;
                try { burning = f.IsBurning(); left = f.GetRemainingLifeTimeHours(); coal = f.GetAvailableCharcoalPieces(); } catch { }
                bool forge = false; try { forge = f.GetComponentInParent<Forge>() != null || f.GetComponentInChildren<Forge>() != null; } catch { }
                string line = $"{PrefabName(f.gameObject)}{(forge ? "(forge)" : "")} dist={N(d, "0.0")} burning={burning} left={N(left)}h charcoal={coal}";
                keys.Add($"fire {PrefabName(f.gameObject)} {burning} {coal}");
                foreach (var p in PlacesOf(f))
                {
                    places++;
                    var pot = PotAt(p.Gpp);
                    string placed = "";
                    try { var pg = p.Gpp.m_PlacedGear; if (pg != null && PotOfGear(pg) == null) placed = " placed=" + PrefabName(pg.gameObject); } catch { }
                    string claim = ClaimedByOther(p.Key, out var who) ? $" claimed_by={who}" : (p.Key == _myKey ? " claimed_by=me" : "");
                    line += $" | [{p.Index}] {PotText(pot)}{placed}{claim}";
                    if (pot != null)
                    {
                        pots++; seenPots.Add(pot.Pointer);
                        var s = SnapOf(pot, GearOfPot(pot));
                        if (s.Kind != 0) cooking++;
                        keys.Add($"{p.Index} {PrefabName(pot.gameObject)} {s.Kind} {s.ItemPrefab} {s.Snow} {s.Water} {s.State}");
                    }
                    else keys.Add($"{p.Index} empty");
                }
                if (sb.Length > 0) sb.Append(" || ");
                sb.Append(line);
                if (log) CoopMod.Log("cook list: " + line);
            }
            // pots that cook or stand near a fire without being on a place
            foreach (var pot in UnityEngine.Object.FindObjectsOfType<CookingPotItem>())
            {
                if (pot == null || seenPots.Contains(pot.Pointer)) continue;
                try { var g = GearOfPot(pot); if (g != null && g.m_InPlayerInventory) continue; } catch { }
                float d = Vector3.Distance(pot.transform.position, me);
                if (d > dist) continue;
                var s = SnapOf(pot, GearOfPot(pot));
                if (!s.Interesting) continue;
                pots++; if (s.Kind != 0) cooking++;
                string line = $"loose {PotText(pot)} dist={N(d, "0.0")}";
                keys.Add($"loose {PrefabName(pot.gameObject)} {s.Kind} {s.ItemPrefab} {s.Snow} {s.Water} {s.State}");
                sb.Append(" || ").Append(line);
                if (log) CoopMod.Log("cook list: " + line);
            }
            keys.Sort(StringComparer.Ordinal);
            uint h = 2166136261;
            foreach (var k in keys) foreach (char c in k) { h ^= c; h *= 16777619; }
            return $"fires={fires} places={places} pots={pots} cooking={cooking} sum={h:x8} :: {sb}";
        }

        private void RegisterCookTests()
        {
            TestHarness.Register("cook", a =>
            {
                const string usage = "usage: cook list [dist=15] | cook put <prefab|snow|water> [slot] [dist=8] [liters=0.5] | cook take [slot] [dist=8] | cook takeui [slot] [dist=8] | cook claim <slot> [seconds=10] [dist=8] | cook selftest";
                if (a.Length < 1) return TestHarness.Fail(usage);
                string sub = a[0].ToLowerInvariant();
                if (sub == "selftest") return CookSelfTest();
                if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                var pt = GameManager.GetPlayerTransform();
                if (pt == null) return TestHarness.Fail("no player");
                if (sub == "list")
                {
                    float d = a.Length > 1 && TryNum(a[1], out var dv) ? dv : 15f;
                    return TestHarness.Ok(CookSummary(d, true));
                }
                if (sub != "put" && sub != "take" && sub != "takeui" && sub != "claim") return TestHarness.Fail(usage);
                string blocked = TestHarness.GuardBlocked();
                if (blocked != null) return TestHarness.Fail(blocked);
                try { return CookCmd(sub, a, pt.position); }
                catch (Exception e) { return TestHarness.Fail("cook " + sub + ": " + e.Message); }
            });
            TestHarness.Register("charcoal", a =>
            {
                const string usage = "usage: charcoal take [dist=8] | charcoal make [n=3] [dist=8] | charcoal list [dist=15]";
                if (a.Length < 1) return TestHarness.Fail(usage);
                if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                var pt = GameManager.GetPlayerTransform();
                if (pt == null) return TestHarness.Fail("no player");
                try { return CharcoalCmd(a, pt.position, usage); }
                catch (Exception e) { return TestHarness.Fail("charcoal: " + e.Message); }
            });
        }

        private static TestHarness.Res CookSelfTest()
        {
            // the pure logic: moving a saved state's time stamp, and the names pots and places are known by
            string a = StampHours("{\"m_HoursPlayed\":12.5,\"m_HeatSourceSerialized\":\"{\\\"m_HoursPlayed\\\":3}\",\"x\":1}", "m_HoursPlayed", 99.25f, out bool f1);
            string b = StampHours("{\"a\":1,\"m_HoursPlayedWhenSerialized\": 1.5E-05}", "m_HoursPlayedWhenSerialized", 7f, out bool f2);
            string c = StampHours("{\"a\":1}", "m_HoursPlayed", 7f, out bool f3);
            bool ok = f1 && a == "{\"m_HoursPlayed\":99.25,\"m_HeatSourceSerialized\":\"{\\\"m_HoursPlayed\\\":3}\",\"x\":1}"
                && f2 && b == "{\"a\":1,\"m_HoursPlayedWhenSerialized\": 7}" && !f3 && c == "{\"a\":1}";
            string keyA = RevKey(false, "g1", "s:f#0", Vector3.zero), keyB = RevKey(true, "", "s:f#0", Vector3.zero), keyC = LooseKey(null, new Vector3(1.24f, 0f, -0.26f));
            string keyD = FireKey(new Vector3(12.34f, -0.06f, 7.25f));
            ok = ok && keyA == "p:g1" && keyB == "d:s:f#0" && keyC == "f:@2,0,-1" && keyD == "@123,-1,72";
            return ok ? TestHarness.Ok("stamp and keys as expected") : TestHarness.Fail($"stamp: '{a}' '{b}' '{c}' keys: {keyA} {keyB} {keyC} {keyD}");
        }

        /// <summary>Test: hold the claim on a place (as the cooking screens do) and wait for the host's answer.</summary>
        private TestHarness.Res ClaimAndThen(PlaceInfo p, string fname, float seconds, Func<TestHarness.Res> then)
        {
            if (ClaimedByOther(p.Key, out var w0)) return TestHarness.Fail($"{fname}[{p.Index}] is claimed by {w0}");
            _testClaim = p.Key; _testClaimUntil = Time.realtimeSinceStartup + Mathf.Clamp(seconds, 0.5f, 120f); _nextClaimTick = 0f;
            string scene = CoopMod.CurrentScene();
            return TestHarness.Until(3f, () => NobodyElseHere(scene) || (_myKey == p.Key && _myState != MyPending), ok =>
            {
                if (_myKey == p.Key && _myState == MyDenied) return TestHarness.Fail($"{fname}[{p.Index}] refused: {(ClaimedByOther(p.Key, out var w1) ? w1 : "somebody")} has it");
                if (!ok) return TestHarness.Fail($"{fname}[{p.Index}]: no answer from the host about the claim within 3 s");
                return then();
            });
        }

        private TestHarness.Res CookCmd(string sub, string[] a, Vector3 from)
        {
            // cook put <what> [slot] [dist] [liters] | cook take [slot] [dist] | cook claim <slot> [seconds] [dist]
            int ai = sub == "put" ? 2 : 1;
            if (sub == "put" && a.Length < 2) return TestHarness.Fail("usage: cook put <prefab|snow|water> [slot] [dist=8] [liters=0.5]");
            int slot = -1; if (a.Length > ai && int.TryParse(a[ai], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)) slot = sv;
            float secs = 10f;
            int di = ai + 1;
            if (sub == "claim") { if (a.Length > di && TryNum(a[di], out var s2)) secs = s2; di++; }
            float max = a.Length > di && TryNum(a[di], out var mv) ? mv : 8f;
            float liters = sub == "put" && a.Length > di + 1 && TryNum(a[di + 1], out var lv) ? Mathf.Clamp(lv, 0.1f, 5f) : 0.5f;

            var fire = NearestFireTo(from, max, f => PlacesOf(f).Count > 0, out float dist);
            if (fire == null) return TestHarness.Fail($"no fire with a cooking place within {N(max, "0")} m");
            var places = PlacesOf(fire);
            string fname = PrefabName(fire.gameObject);
            PlaceInfo At(int index) { foreach (var p in places) if (p.Index == index) return p; return null; }
            var pm = GameManager.GetPlayerManagerComponent(); var inv = GameManager.GetInventoryComponent();

            if (sub == "claim")
            {
                var p = At(slot);
                if (p == null) return TestHarness.Fail($"{fname} has no cooking place {slot} (it has {places.Count})");
                return ClaimAndThen(p, fname, secs, () => TestHarness.Ok($"{fname}[{slot}] claimed for {N(secs, "0")} s as {p.Key} ({(NobodyElseHere(CoopMod.CurrentScene()) ? "nobody else here" : "host said yes")})"));
            }

            if (sub == "takeui") return TakeUi(places, slot, fname, dist, pm);

            if (sub == "take")
            {
                PlaceInfo p = slot >= 0 ? At(slot) : null;
                if (slot < 0) foreach (var c in places) { var cp = PotAt(c.Gpp); if (cp != null && SnapOf(cp, GearOfPot(cp)).Kind != 0) { p = c; break; } }
                if (slot < 0 && p == null) foreach (var c in places) if (PotAt(c.Gpp) != null) { p = c; break; }
                if (p == null) return TestHarness.Fail(slot >= 0 ? $"{fname} has no cooking place {slot}" : $"nothing stands on {fname}'s {places.Count} cooking place(s)");
                var pot0 = PotAt(p.Gpp);
                if (pot0 == null) return TestHarness.Fail($"{fname}[{p.Index}] is empty");
                int kind0 = SnapOf(pot0, GearOfPot(pot0)).Kind;
                return ClaimAndThen(p, fname, 4f, () =>
                {
                    var pot = PotAt(p.Gpp);
                    if (pot == null) return TestHarness.Fail($"{fname}[{p.Index}] is empty now (a friend took it first)");
                    var s = SnapOf(pot, GearOfPot(pot));
                    // two games taking at once: the one that waited for the claim finds nothing left (and must not take the pot instead)
                    if (kind0 != 0 && s.Kind == 0) { _testClaimUntil = 0f; return TestHarness.Fail($"{fname}[{p.Index}]: nothing left to take, a friend took it first"); }
                    string had = PotText(pot);
                    string did;
                    // what the game's own "take" does for each kind of content; an empty pot is picked up itself
                    if (s.Kind == 1) { pot.PickUpCookedItem(); did = "took the food"; }
                    else if (s.Kind == 3) { pot.PickUpWater(); did = "took the water"; }
                    else if (s.Kind == 2) { pot.PickUpSnow(); did = "took the snow"; }
                    else
                    {
                        var gear = GearOfPot(pot);
                        if (gear == null) return TestHarness.Fail($"{fname}[{p.Index}] holds a pot without an item to pick up");
                        MarkTaken(gear); MarkPot(pot);
                        pm.ProcessPickupItemInteraction(gear, false, false, true);
                        did = "picked the pot up";
                    }
                    return TestHarness.Later(1.2f, () =>
                    {
                        _testClaimUntil = 0f;
                        bool inspecting = false; try { inspecting = pm.IsInspectModeActive(); } catch { }
                        var now2 = PotAt(p.Gpp);
                        string have = PotText(now2);
                        string tail = $"{fname}[{p.Index}] dist={N(dist, "0.0")} was: {had} -> now: {have}{(inspecting ? " (the look-at-it view is open)" : "")}";
                        return have != had ? TestHarness.Ok(did + ": " + tail) : TestHarness.Fail(did + " but nothing changed: " + tail);
                    });
                });
            }

            // ---- put
            string what = a[1];
            bool snow = what.Equals("snow", StringComparison.OrdinalIgnoreCase), water = what.Equals("water", StringComparison.OrdinalIgnoreCase);
            if (snow || water)
            {
                PlaceInfo p = slot >= 0 ? At(slot) : null;
                if (slot < 0) foreach (var c in places) { var cp = PotAt(c.Gpp); if (cp != null && !IsDummy(cp) && SnapOf(cp, GearOfPot(cp)).Kind == 0) { p = c; break; } }
                var pot = p != null ? PotAt(p.Gpp) : null;
                if (pot == null) return TestHarness.Fail($"no empty pot on {fname} (put a pot first: cook put GEAR_CookingPot)");
                if (ClaimedByOther(p.Key, out var w2)) return TestHarness.Fail($"{fname}[{p.Index}] is claimed by {w2}");
                var vol = ItemLiquidVolume.FromLiters(liters);
                if (snow) pot.StartMeltingSnow(vol); else pot.StartBoilingWater(vol, false);
                PotsDirty(false);
                return TestHarness.Later(1.2f, () =>
                {
                    var s = SnapOf(pot, GearOfPot(pot));
                    return s.Kind == 2 || s.Kind == 3
                        ? TestHarness.Ok($"{what} {N(liters)} L -> {fname}[{p.Index}] dist={N(dist, "0.0")} {PotText(pot)}")
                        : TestHarness.Fail($"{fname}[{p.Index}] holds no {what}: {PotText(pot)}");
                });
            }

            var gi = inv != null ? inv.GetBestGearItemWithName(what) : null;
            bool given = false;
            if (gi == null) { gi = pm.AddItemCONSOLE(what, 1, 1f); given = gi != null; }
            if (gi == null) return TestHarness.Fail($"{what} is not in the bag and could not be made");
            bool isPot = PotOfGear(gi) != null;
            if (isPot)
            {
                PlaceInfo p = slot >= 0 ? At(slot) : null;
                if (slot < 0) foreach (var c in places) { bool free = PotAt(c.Gpp) == null; try { free = free && c.Gpp.m_PlacedGear == null; } catch { } if (free) { p = c; break; } }
                if (p == null) return TestHarness.Fail(slot >= 0 ? $"{fname} has no cooking place {slot}" : $"{fname} has no free cooking place");
                if (PotAt(p.Gpp) != null) return TestHarness.Fail($"{fname}[{p.Index}] already holds {PotText(PotAt(p.Gpp))}");
                if (ClaimedByOther(p.Key, out var w3)) return TestHarness.Fail($"{fname}[{p.Index}] is claimed by {w3}");
                // the cooking screen's own way of putting a pot from the bag on the place
                p.Gpp.DropAndPlaceItem(gi);
                PotsDirty(true);
                return TestHarness.Later(1.5f, () =>
                {
                    var pot = PotAt(p.Gpp);
                    bool inBag = false; try { inBag = gi.m_InPlayerInventory; } catch { }
                    return pot != null && !inBag
                        ? TestHarness.Ok($"{what}{(given ? " (made)" : "")} -> {fname}[{p.Index}] dist={N(dist, "0.0")} {PotText(pot)}")
                        : TestHarness.Fail($"{what} is not on {fname}[{p.Index}] (in bag {inBag}, place holds {PotText(pot)})");
                });
            }
            else
            {
                // food: into the first pot that is free, else straight on a free place (the game makes its stand-in pot)
                PlaceInfo p = slot >= 0 ? At(slot) : null;
                if (slot < 0) foreach (var c in places) { var cp = PotAt(c.Gpp); if (cp != null && !IsDummy(cp) && SnapOf(cp, GearOfPot(cp)).Kind == 0) { bool can = true; try { can = cp.CanCookItem(gi); } catch { } if (can) { p = c; break; } } }
                if (slot < 0 && p == null) foreach (var c in places) { bool free = PotAt(c.Gpp) == null; try { free = free && c.Gpp.m_PlacedGear == null; } catch { } if (free) { p = c; break; } }
                if (p == null) return TestHarness.Fail(slot >= 0 ? $"{fname} has no cooking place {slot}" : $"{fname} has no free pot or cooking place");
                if (ClaimedByOther(p.Key, out var w4)) return TestHarness.Fail($"{fname}[{p.Index}] is claimed by {w4}");
                var pot = PotAt(p.Gpp);
                string how;
                if (pot != null)
                {
                    if (SnapOf(pot, GearOfPot(pot)).Kind != 0) return TestHarness.Fail($"{fname}[{p.Index}] is busy: {PotText(pot)}");
                    pot.StartCooking(gi); how = "into the pot";
                }
                else { p.Gpp.DropAndPlaceItem(gi); how = "straight on the place"; }
                PotsDirty(true);
                return TestHarness.Later(1.5f, () =>
                {
                    var pot2 = PotAt(p.Gpp);
                    bool cooks = pot2 != null && SnapOf(pot2, GearOfPot(pot2)).Kind == 1;
                    bool inBag = false; try { inBag = gi != null && gi.m_InPlayerInventory; } catch { }
                    string tail = $"{what}{(given ? " (made)" : "")} {how} -> {fname}[{p.Index}] dist={N(dist, "0.0")} {PotText(pot2)}{(inBag ? " (the food is still in the bag!)" : "")}";
                    return cooks ? TestHarness.Ok(tail) : TestHarness.Fail("not cooking: " + tail);
                });
            }
        }

        /// <summary>
        /// Test (0.15.1): take what is in a pot the way a player does: the look-at-it view (StartInspectMode), then its
        /// "take" (PlayerManager.OnPickupFromCookingPotInspection, which calls PickUpCookedItem, which calls PickUpWater /
        /// PickUpSnow for water and snow). Goes through every hook a real take meets, claims included (no test claim).
        /// </summary>
        private TestHarness.Res TakeUi(List<PlaceInfo> places, int slot, string fname, float dist, PlayerManager pm)
        {
            PlaceInfo p = null;
            foreach (var c in places)
            {
                if (slot >= 0 && c.Index != slot) continue;
                var cp = PotAt(c.Gpp);
                if (cp != null && SnapOf(cp, GearOfPot(cp)).Kind != 0) { p = c; break; }
            }
            if (p == null) return TestHarness.Fail($"nothing to take on {fname}{(slot >= 0 ? "[" + slot + "]" : "")}");
            var pot = PotAt(p.Gpp);
            string had = PotText(pot);
            long w0 = 0; try { var inv = GameManager.GetInventoryComponent(); w0 = inv.GetPotableWaterSupply().m_WaterSupply.m_VolumeInLiters.m_Units + inv.GetNonPotableWaterSupply().m_WaterSupply.m_VolumeInLiters.m_Units; } catch { }
            try { pot.StartInspectMode(); } catch (Exception e) { return TestHarness.Fail("look-at-it view: " + e.Message); }
            return TestHarness.Later(1.5f, () =>
            {
                bool inspecting = false; try { inspecting = pm.IsInspectModeActive(); } catch { }
                if (!inspecting) return TestHarness.Fail($"the look-at-it view did not open for {had} (claim: {_myKey}/{_myState})");
                try { pm.OnPickupFromCookingPotInspection(); } catch (Exception e) { return TestHarness.Fail("take: " + e.Message); }
                // the view's own button closes the view after its callback; here by hand
                try { if (pm.IsInspectModeActive()) pm.ExitInspectGearMode(false); } catch (Exception e) { CoopMod.Log("cook takeui: closing the view: " + e.Message); }
                return TestHarness.Later(3f, () =>
                {
                    var now2 = PotAt(p.Gpp);
                    string have = PotText(now2);
                    long w1 = 0; try { var inv = GameManager.GetInventoryComponent(); w1 = inv.GetPotableWaterSupply().m_WaterSupply.m_VolumeInLiters.m_Units + inv.GetNonPotableWaterSupply().m_WaterSupply.m_VolumeInLiters.m_Units; } catch { }
                    bool still = false; try { still = pm.IsInspectModeActive(); } catch { }
                    string tail = $"{fname}[{p.Index}] dist={N(dist, "0.0")} was: {had} -> now: {have}; bag water units {w0} -> {w1}{(still ? " (the view is still open)" : "")}";
                    return have != had ? TestHarness.Ok("took through the look-at-it view: " + tail) : TestHarness.Fail("took through the look-at-it view but nothing changed: " + tail);
                });
            });
        }

        private TestHarness.Res CharcoalCmd(string[] a, Vector3 from, string usage)
        {
            string sub = a[0].ToLowerInvariant();
            if (sub == "list")
            {
                float d = a.Length > 1 && TryNum(a[1], out var dv) ? dv : 15f;
                var sb = new System.Text.StringBuilder(); int total = 0, n = 0;
                foreach (var f in UnityEngine.Object.FindObjectsOfType<Fire>())
                {
                    if (f == null) continue;
                    float fd = Vector3.Distance(f.transform.position, from);
                    if (fd > d) continue;
                    int c = 0; bool taken = false, burning = false;
                    try { c = f.GetAvailableCharcoalPieces(); taken = f.m_HasCollectedCharcoal; burning = f.IsBurning(); } catch { }
                    total += c; n++;
                    sb.Append(sb.Length > 0 ? " | " : "").Append($"{PrefabName(f.gameObject)} dist={N(fd, "0.0")} charcoal={c} collected={taken} burning={burning}");
                }
                return TestHarness.Ok($"fires={n} charcoal={total} :: {sb}");
            }
            if (sub != "take" && sub != "make") return TestHarness.Fail(usage);
            string blocked = TestHarness.GuardBlocked();
            if (blocked != null) return TestHarness.Fail(blocked);
            if (sub == "make")
            {
                int n = a.Length > 1 && int.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var nv) ? Mathf.Clamp(nv, 1, 20) : 3;
                float max = a.Length > 2 && TryNum(a[2], out var mv) ? mv : 8f;
                var f = NearestFireTo(from, max, x => !x.IsBurning(), out float dist);
                if (f == null) return TestHarness.Fail($"no fire that is out within {N(max, "0")} m (charcoal is taken from a burnt-out fire)");
                // as if this fire had burnt long enough to leave n pieces
                f.m_NumGeneratedCharcoalPieces = n; f.m_HasCollectedCharcoal = false;
                int have = f.GetAvailableCharcoalPieces();
                SendFireNow(f); // made by hand, so told by hand: both games then hold the same charcoal
                return have > 0 ? TestHarness.Ok($"{PrefabName(f.gameObject)} dist={N(dist, "0.0")} charcoal={have}") : TestHarness.Fail($"{PrefabName(f.gameObject)} still shows no charcoal (asked {n})");
            }
            {
                float max = a.Length > 1 && TryNum(a[1], out var mv) ? mv : 8f;
                var f = NearestFireTo(from, max, x => x.GetAvailableCharcoalPieces() > 0, out float dist);
                if (f == null) return TestHarness.Fail($"no fire with charcoal within {N(max, "0")} m (charcoal make first, or let a fire burn out)");
                int n = f.GetAvailableCharcoalPieces();
                var pm = GameManager.GetPlayerManagerComponent();
                // what the game's "take charcoal" does: the pieces go into the bag, the fire has none left
                NoteCharcoalTake(n);
                var got = pm.AddItemCONSOLE("GEAR_Charcoal", n, 1f);
                f.RemoveAllCharcoal();
                PollFiresSoon();
                string name = PrefabName(f.gameObject);
                return TestHarness.Later(1.0f, () =>
                {
                    int left = f.GetAvailableCharcoalPieces();
                    return left == 0 ? TestHarness.Ok($"took {n} charcoal from {name} dist={N(dist, "0.0")} (in the bag: {(got != null)}), fire has {left} left")
                        : TestHarness.Fail($"{name} still has {left} charcoal");
                });
            }
        }
    }

    /// <summary>Applied by hand (ItemSync.ApplyCookHooks). None is on a per-frame method; each does next to nothing outside a shared world.</summary>
    internal static class CookHooks
    {
        private static bool On()
        {
            try { var i = ItemSync.Instance; return i != null && !ItemSync.Applying && CoopMod.Instance.Net.Mode != NetMode.Off && i.SharedWorld; }
            catch { return false; }
        }

        // Skips the game's interaction (answering "handled") only while a friend is using this very pot: two players in one
        // pot's screens is how a meal gets taken twice. Otherwise it only asks the host for the pot and lets the game go on.
        public static bool PotInteractPrefix(CookingPotItem __instance, ref bool __result)
        {
            try
            {
                if (!On()) return true;
                ItemSync.Instance.MarkPot(__instance);
                string line = ItemSync.Instance.UseBlocked(__instance, null);
                if (line == null) return true;
                ItemSync.Instance.BlockedHud(line);
                __result = true;
                return false;
            }
            catch { return true; }
        }

        // The same for an empty cooking place (two pots on one place).
        public static bool SlotInteractPrefix(CookingSlot __instance, ref bool __result)
        {
            try
            {
                if (!On()) return true;
                try { ItemSync.Instance.MarkPlace(__instance.m_GearPlacePoint); } catch { }
                string line = ItemSync.Instance.UseBlocked(null, __instance);
                if (line == null) return true;
                ItemSync.Instance.BlockedHud(line);
                __result = true;
                return false;
            }
            catch { return true; }
        }

        // The look-at-it view of what is in a pot: not while a friend has the pot (skipping it changes nothing yet). It opens
        // while the host's answer is still on its way; taking from it then needs that answer (TakePrefix).
        public static bool PotOpenPrefix(CookingPotItem __instance)
        {
            try
            {
                if (!On()) return true;
                string line = ItemSync.Instance.TakeBlocked(__instance, null, false);
                if (line == null) return true;
                ItemSync.Instance.BlockedHud(line);
                return false;
            }
            catch { return true; }
        }

        // The action menu's "cook" / "water" for a pot or a place: the screens do not open while a friend has it, as above.
        public static bool PickerOpenPrefix(Panel_ActionPicker __instance)
        {
            try
            {
                if (!On()) return true;
                CookingPotItem pot = null; CookingSlot slot = null;
                try { var go = __instance.m_ObjectInteractedWith; if (go != null) pot = go.GetComponent<CookingPotItem>(); } catch { }
                if (pot == null) { try { slot = __instance.m_CookingSlotInteractedWith; } catch { } }
                if (pot == null && slot == null) return true;
                string line = ItemSync.Instance.TakeBlocked(pot, slot, false);
                if (line == null) return true;
                ItemSync.Instance.BlockedHud(line);
                return false;
            }
            catch { return true; }
        }

        // Picking the pot itself up from the action menu: one player only (else two pots); marked as this player's doing.
        public static bool PickerPickUpPrefix(Panel_ActionPicker __instance)
        {
            try
            {
                if (!On()) return true;
                CookingPotItem pot = null;
                try { var go = __instance.m_ObjectInteractedWith; if (go != null) pot = go.GetComponent<CookingPotItem>(); } catch { }
                if (pot == null) return true;
                string line = ItemSync.Instance.TakeBlocked(pot, null, true);
                if (line != null) { ItemSync.Instance.BlockedHud(line); return false; }
                ItemSync.Instance.MarkPot(pot);
                try { ItemSync.Instance.MarkTaken(pot.m_GearItem); } catch { }
                return true;
            }
            catch { return true; }
        }

        // Taking the content: only with the host's yes (or when nobody else is in this scene), never while a friend holds
        // this pot - that is what makes a meal or a pot of water exactly one. Skipped otherwise: nothing has been given or
        // used up yet, so skipping loses nothing, and the answer has normally come long before the player clicks. The item
        // about to leave the pot is marked so the item sync does not report it as a ground item.
        public static bool TakePrefix(CookingPotItem __instance)
        {
            _takeRefused = false;
            try
            {
                if (!On()) return true;
                string line = ItemSync.Instance.TakeBlocked(__instance, null, true);
                if (line != null) { ItemSync.Instance.BlockedHud(line); _takeRefused = true; return false; }
                MarkContent(__instance);
                return true;
            }
            catch { return true; }
        }

        // (0.15 review) Harmony runs a postfix also when the prefix skipped the game's code: a refused take must not be noted
        // as this player's take (it marked the pot as touched here and made a friend's take a moment later log "DUPLICATE?").
        private static bool _takeRefused;

        // As above; and a friend may have taken the content while this player's take screen was open: then there is nothing
        // left to take (the game would look at a food item that no longer exists).
        // (0.15.1) PickUpCookedItem is also the game's way of taking WATER and SNOW: the look-at-it view's "take"
        // (PlayerManager.OnPickupFromCookingPotInspection) calls it, and it calls PickUpWater / PickUpSnow itself. A pot of
        // water has no food item, so 0.15.0's "no food = nothing left" refused every take of water in a shared game.
        public static bool TakeFoodPrefix(CookingPotItem __instance)
        {
            _takeRefused = false;
            try
            {
                if (!On()) return true;
                if (NothingToTake(__instance)) { _takeRefused = true; return false; }
            }
            catch { return true; }
            return TakePrefix(__instance);
        }

        private static bool NothingToTake(CookingPotItem pot)
        {
            if (pot.m_GearItemBeingCooked != null) return false;
            long water, snow;
            try { water = pot.m_LitersWaterBeingBoiled.m_Units; snow = pot.m_LitersSnowBeingMelted.m_Units; }
            catch { return false; } // cannot tell: the game decides
            return water <= 0 && snow <= 0;
        }

        // Eating / drinking straight from the pot in the look-at-it view: as a take. (0.15.1) While it still cooks on a
        // burning fire the same button only waits for it (the game passes time and takes nothing): not a take then.
        public static bool SpecialPrefix(CookingPotItem __instance, ref bool __result)
        {
            try
            {
                if (On() && __instance.m_CookingState == CookingPotItem.CookingState.Cooking && __instance.AttachedFireIsBurning())
                { _takeRefused = true; return true; } // runs the game's wait; the postfix notes no take
            }
            catch { }
            if (TakePrefix(__instance)) return true;
            __result = false;
            return false;
        }

        private static void MarkContent(CookingPotItem pot)
        {
            var i = ItemSync.Instance;
            i.MarkPot(pot);
            try { i.MarkTaken(pot.m_GearItemBeingCooked); } catch { }
            try { i.MarkTaken(pot.m_GearItemSpawnedForInspectMode); } catch { }
            try { i.MarkTaken(pot.m_GearItemToEatDrinkFromInspectMode); } catch { }
        }

        // Food going into a pot: the game drops it from the bag into the world; that drop is cooking's, not a ground item.
        public static void PutFoodPrefix(CookingPotItem __instance, GearItem gearItemToCook)
        {
            try
            {
                if (!On()) return;
                var i = ItemSync.Instance;
                i.MarkPot(__instance); i.MarkPut(gearItemToCook); i.NoteLocalPut(gearItemToCook);
            }
            catch { }
        }

        // A pot or food put on a cooking place from the bag (the cooking screens do this).
        public static void PlacePrefix(GearPlacePoint __instance, GearItem newPlacedItem)
        {
            try
            {
                if (!On()) return;
                var i = ItemSync.Instance;
                i.MarkPlace(__instance); i.MarkPut(newPlacedItem);
                CookingPotItem pot = null; try { pot = newPlacedItem != null ? newPlacedItem.GetComponent<CookingPotItem>() : null; } catch { }
                if (pot != null) i.MarkPot(pot); else i.NoteLocalPut(newPlacedItem); // food straight on the place
            }
            catch { }
        }

        public static void TakePostfix(CookingPotItem __instance)
        {
            if (_takeRefused) { _takeRefused = false; return; } // the prefix refused it: nothing was taken here
            try { if (On()) ItemSync.Instance.NoteLocalTake(__instance); } catch { }
        }
        public static void MarkPostfix(CookingPotItem __instance) { try { if (On()) ItemSync.Instance.MarkPot(__instance); } catch { } }
        public static void MarkListPostfix(CookingPotItem __instance) { try { if (On()) { ItemSync.Instance.MarkPot(__instance); ItemSync.Instance.PotsDirty(true); } } catch { } }
        public static void ListDirtyPostfix() { try { if (On()) ItemSync.Instance.PotsDirty(true); } catch { } }
    }
}
