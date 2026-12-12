using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Shared fires: stoves, fireplaces, barrels, forges and campfires (everything with the game's Fire component).
    /// When a fire is lit, goes out, gets more fuel, gives a torch or loses its charcoal, its full state (as the game
    /// saves it) is sent; the other side loads it. Burning down happens on its own on both sides because the clock is
    /// shared; one game is the fire's authority (the host, or the lowest player id in a scene the host is not in) and
    /// sends each burning fire again every 15 s so the copies never drift apart.
    /// 0.15: charcoal taken from a fire (bug 24), torches pulled from a fire, campfires built and dismantled, stove doors,
    /// a fire that burns out a little earlier in one game no longer puts out everybody's, the saved state's time stamp is
    /// moved to the receiver's own clock, and fire beats no longer pile up for players in other regions.
    /// </summary>
    internal sealed partial class ItemSync
    {
        private struct FireSig { public bool Burning; public float Remain; public int Charcoal; }
        // what is needed to tell the others about a campfire after its object is gone
        private sealed class FireSeen { public Fire Fire; public string Guid, Name; public Vector3 Pos; public bool Campfire; }

        private readonly Dictionary<IntPtr, FireSig> _fireSig = new();
        private readonly Dictionary<IntPtr, FireSeen> _fireSeen = new();
        private readonly List<(Campfire Camp, float At)> _campfiresPlaced = new();
        private readonly HashSet<IntPtr> _doorMine = new();     // stove doors this player opened (only those are told closed)
        private Fire[] _fires;
        private float _nextFireList, _nextFirePoll, _nextFireBeat, _nextFirePrune;
        private int _fireBeats;
        private static bool _loggedFireError, _saidNoHours, _saidBurnOut;

        // why a fire's state is sent (last byte of Msg.FireState since 0.15; older senders: 0)
        internal const byte FireWhyUnknown = 0, FireWhyLit = 1, FireWhyOut = 2, FireWhyFuel = 3, FireWhyBeat = 4, FireWhyCharcoal = 5, FireWhyTorch = 6, FireWhyTest = 7, FireWhyPlaced = 8;
        private static readonly string[] FireWhyNames = { "state", "lit", "out", "fuel", "beat", "charcoal", "torch", "test", "built" };
        // Msg.FireEvent kinds
        private const byte FireEvtDismantled = 1, FireEvtDoorOpen = 2, FireEvtDoorClosed = 3;

        // state dump
        internal int FiresSent, FireBeatsSent, FiresApplied, FiresNotFound, FiresMade, FireCharcoalSent, FireCharcoalGot, FireTorchSent, FiresGoneSent, FiresGoneGot,
            FireBurnOutsHeld, FireQueuedPruned, FireCampfiresSent, FireDoorsSent, FireDoorsGot, FireDoorsFailed;
        internal string FireLast = "-";

        // set by the hooks (the game's "take charcoal", "take torch", "dismantle" actions of the local player)
        internal static float CharcoalTakeAt = -100f, TorchTakeAt = -100f, DismantleAt = -100f;
        private static int _charcoalTakeCount;
        private static readonly HashSet<IntPtr> _charcoalItems = new();

        /// <summary>The local player is taking the charcoal of a fire (n pieces): the next n charcoal items into the bag are those.</summary>
        internal static void NoteCharcoalTake(int n)
        {
            CharcoalTakeAt = Time.realtimeSinceStartup;
            _charcoalTakeCount = Mathf.Clamp(n, 1, 50);
            _charcoalItems.Clear();
        }

        /// <summary>
        /// Is this pick-up charcoal the local player is taking out of a fire right now? Such charcoal never lay in the world
        /// (the fire's own charcoal count is what is shared), so the item side must not report it as a ground item taken
        /// (bug 24: "Find GEAR_Charcoal ... not found here" on the other game, and on a near miss a real charcoal lying close
        /// by would be removed there). Only as many items as the fire had pieces, within 10 s of the game's own "take
        /// charcoal": charcoal lying in a fireplace as loot is a ground item like any other.
        /// </summary>
        internal static bool IsFireCharcoalPickup(GearItem gi)
        {
            try
            {
                if (gi == null || Time.realtimeSinceStartup - CharcoalTakeAt > 10f) return false;
                if (PrefabName(gi.gameObject) != "GEAR_Charcoal") return false;
                if (_charcoalItems.Contains(gi.Pointer)) return true;
                if (_charcoalItems.Count >= _charcoalTakeCount) return false;
                _charcoalItems.Add(gi.Pointer);
                return true;
            }
            catch { return false; }
        }

        private void ResetFires() { _fireSig.Clear(); _fireSeen.Clear(); _campfiresPlaced.Clear(); _doorMine.Clear(); _fires = null; _nextFireList = 0f; _authAt = -10f; ResetCooking(); }

        private static FireSig SigOf(Fire f)
        {
            var s = new FireSig();
            try { s.Burning = f.IsBurning(); } catch { }
            try { s.Remain = f.GetRemainingLifeTimeHours(); } catch { }
            try { s.Charcoal = f.GetAvailableCharcoalPieces(); } catch { }
            return s;
        }

        private string _authScene; private bool _authValue; private float _authAt = -10f;

        /// <summary>
        /// Does this game decide how the fires and pots of this scene burn and cook? The host where it stands; in a scene
        /// the host is not in, the player with the lowest id heard from there lately (every game works that out the same way
        /// from the players' states, so exactly one says yes; for a moment around a scene change two may, which is harmless).
        /// </summary>
        internal bool SceneAuthority(string scene)
        {
            if (_net.Mode == NetMode.Host) return true;
            if (_net.Mode != NetMode.Client || string.IsNullOrEmpty(scene)) return false;
            float now = Time.realtimeSinceStartup;
            if (scene == _authScene && now - _authAt < 0.5f) return _authValue;
            bool mine = true;
            try
            {
                foreach (var p in CoopMod.Instance.Players.Snapshot())
                {
                    if (p.Id >= _net.LocalId || !p.HasState || p.Scene != scene || p.Age > 10f || !_net.Remotes.ContainsKey(p.Id)) continue;
                    mine = false; break;
                }
            }
            catch { mine = false; }
            _authScene = scene; _authValue = mine; _authAt = now;
            return mine;
        }

        /// <summary>Send this scene's burning fires at the next look (a friend has just arrived here).</summary>
        internal void FireBeatSoon() { _nextFireBeat = 0f; _nextFirePoll = 0f; }

        private void WatchFires()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextFirePoll) return;
            _nextFirePoll = now + 0.5f;
            if (now < _sceneReadyAt) return; // let the game restore its own fires first
            if (now >= _nextFirePrune) { _nextFirePrune = now + 20f; PruneQueuedFires(); }
            bool listed = false;
            if (_fires == null || now >= _nextFireList)
            {
                _nextFireList = now + 3f;
                _fires = UnityEngine.Object.FindObjectsOfType<Fire>();
                listed = true;
            }
            string scene = CoopMod.CurrentScene();
            bool authority = SceneAuthority(scene);
            bool torchNow = now - TorchTakeAt < 6f; // the action may take a moment before the fire pays for it
            if (_campfiresPlaced.Count > 0) SendPlacedCampfires(now);
            foreach (var f in _fires)
            {
                if (f == null) continue;
                if (Compat260.IsDrivenFire(f)) continue; // (0.15, wp17) a whale-oil heater's or the train boiler's fire: its owner's state, shared by TrainSync
                var ptr = f.Pointer;
                var cur = SigOf(f);
                if (listed) NoteFireSeen(f, ptr);
                if (!_fireSig.TryGetValue(ptr, out var old)) { _fireSig[ptr] = cur; continue; }
                _fireSig[ptr] = cur;
                bool lit = cur.Burning && !old.Burning;
                bool died = !cur.Burning && old.Burning;
                bool fed = cur.Burning && cur.Remain > old.Remain + 0.02f;
                // charcoal only ever goes down when somebody takes it (or the fire is lit again, which is sent anyway)
                bool charcoal = cur.Charcoal < old.Charcoal;
                // a torch pulled out of the fire costs it burn time: more than half a second of burning ever could
                bool torch = torchNow && cur.Burning && old.Burning && cur.Remain < old.Remain - 0.03f;
                if (!lit && !died && !fed && !charcoal && !torch) continue;
                // while it's still catching, wait: the state is sent once it is properly burning
                try
                {
                    var st = f.GetFireState();
                    if (lit && (st == FireState.Starting_FireStarterUse || st == FireState.Starting_TinderSmolder || st == FireState.Starting_TinderSmallFlame))
                    { _fireSig[ptr] = old; continue; }
                }
                catch { }
                // Wind and shelter make a fire burn at its own pace in each game. One that simply ran out of fuel here
                // a moment before the authority's did must not put out everybody's: the authority's next beat (or its
                // own "out") says what is true. (A fire that dies with time left - blown out, put out - is still told.)
                if (died && !lit && !authority && old.Remain < 0.1f)
                {
                    FireBurnOutsHeld++;
                    if (!_saidBurnOut) { _saidBurnOut = true; CoopMod.Log($"Fire burnt out here ({PrefabName(f.gameObject)}); another game decides this scene's fires, so it is not told (the next fire beat corrects this copy if theirs still burns)"); }
                    continue;
                }
                byte why = lit ? FireWhyLit : died ? FireWhyOut : fed ? FireWhyFuel : torch ? FireWhyTorch : FireWhyCharcoal;
                if (why == FireWhyTorch) { TorchTakeAt = -100f; FireTorchSent++; }
                if (why == FireWhyCharcoal) FireCharcoalSent++;
                SendFire(f, why);
            }
            if (listed) CheckFiresGone(now, scene);
            // the authority's fires are the real ones: every 15 s it sends each burning fire again and the other
            // games' copies are set to it
            if (authority && _net.Remotes.Count > 0 && now >= _nextFireBeat)
            {
                _nextFireBeat = now + 15f;
                int n = 0;
                foreach (var f in _fires)
                {
                    if (f == null) continue;
                    bool burning = false; try { burning = f.IsBurning(); } catch { }
                    if (!burning) continue;
                    SendFire(f, FireWhyBeat, quiet: true); n++;
                }
                if (n > 0 && _fireBeats++ == 0) CoopMod.Log($"Fires: this game's {n} burning fire(s) are sent every 15 s ({(_net.Mode == NetMode.Host ? "host" : "lowest player id in this scene")}), the others' copies follow");
            }
        }

        private void NoteFireSeen(Fire f, IntPtr ptr)
        {
            if (_fireSeen.ContainsKey(ptr)) return;
            try
            {
                var go = f.gameObject;
                bool camp = false; try { camp = f.m_Campfire != null; } catch { }
                _fireSeen[ptr] = new FireSeen { Fire = f, Guid = GuidOf(go), Name = PrefabName(go), Pos = go.transform.position, Campfire = camp };
            }
            catch { }
        }

        /// <summary>
        /// A campfire the local player has just dismantled no longer exists: the others' games must lose it too.
        /// Only within a few seconds of the game's own "dismantle done" (a scene being unloaded destroys fires as well).
        /// </summary>
        private void CheckFiresGone(float now, string scene)
        {
            if (_fireSeen.Count == 0) return;
            bool dismantled = now - DismantleAt < 8f;
            List<IntPtr> gone = null;
            foreach (var kv in _fireSeen)
            {
                bool dead; try { dead = kv.Value.Fire == null; } catch { dead = true; }
                if (dead) (gone ??= new List<IntPtr>()).Add(kv.Key);
            }
            if (gone == null) return;
            foreach (var ptr in gone)
            {
                var seen = _fireSeen[ptr];
                _fireSeen.Remove(ptr); _fireSig.Remove(ptr);
                if (!dismantled || !seen.Campfire || Applying || !Active || WorldSync.Loading()) continue;
                DismantleAt = -100f; // one dismantle, one campfire
                FiresGoneSent++;
                CoopMod.Log($"Campfire dismantled here: {seen.Name} at {seen.Pos}; telling the others");
                SendFireEvent(FireEvtDismantled, scene, seen.Guid, seen.Pos);
            }
        }

        private void SendFireEvent(byte kind, string scene, string guid, Vector3 pos)
        {
            var w = _net.Begin(Msg.FireEvent);
            w.Put(scene ?? ""); w.Put(_net.LocalId); w.Put(kind); w.Put(guid ?? "");
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>A campfire the local player has just built (the place view closed): the friends see its stones before it burns.</summary>
        internal void CampfirePlacedSoon(Campfire cf)
        {
            if (cf == null) return;
            _campfiresPlaced.Add((cf, Time.realtimeSinceStartup + 0.6f));
            _nextFirePoll = 0f;
        }

        private void SendPlacedCampfires(float now)
        {
            for (int i = _campfiresPlaced.Count - 1; i >= 0; i--)
            {
                var (cf, at) = _campfiresPlaced[i];
                if (now < at) continue;
                _campfiresPlaced.RemoveAt(i);
                try
                {
                    // the placing may have been called off: then there is no campfire to tell about
                    if (cf == null || cf.gameObject == null || !cf.gameObject.activeInHierarchy || cf.m_IsBeingPlaced) continue;
                    var f = cf.Fire;
                    if (f == null) continue;
                    FireCampfiresSent++;
                    SendFire(f, FireWhyPlaced);
                    RememberFire(f);
                }
                catch (Exception e) { CoopMod.Log("Campfire built: " + e.Message); }
            }
        }

        /// <summary>The local player opened or closed a wood stove's door: the friends see (and hear) it too.</summary>
        internal void OnStoveDoor(WoodStove ws, bool open)
        {
            if (ws == null || Applying || !Active) return;
            float now = Time.realtimeSinceStartup;
            if (now < _sceneReadyAt) return;
            try
            {
                // the player's own use only (the game may open or close doors by itself, e.g. while loading)
                var ptr = ws.Pointer;
                if (open)
                {
                    var pt = GameManager.GetPlayerTransform();
                    if (pt == null || (pt.position - ws.transform.position).sqrMagnitude > 36f || !_doorMine.Add(ptr)) return;
                }
                else if (!_doorMine.Remove(ptr)) return; // a door this player did not open (a friend's, or the game's own) is not told
                var f = ws.Fire;
                string guid = f != null ? GuidOf(f.gameObject) : null;
                if (f != null && string.IsNullOrEmpty(guid))
                {
                    guid = System.Guid.NewGuid().ToString();
                    try { ObjectGuid.MaybeAttachObjectGuidAndRegister(f.gameObject, guid); } catch { }
                }
                FireDoorsSent++;
                SendFireEvent(open ? FireEvtDoorOpen : FireEvtDoorClosed, CoopMod.CurrentScene(), guid, ws.transform.position);
            }
            catch (Exception e) { CoopMod.Log("Stove door: " + e.Message); }
        }

        /// <summary>Test: send the nearest fire's state as it is now (after a test command changed it by hand).</summary>
        internal void SendFireNow(Fire f) { if (f != null) { SendFire(f, FireWhyTest); RememberFire(f); } }

        private void SendFire(Fire f, byte why, bool quiet = false)
        {
            if (Applying || !Active) return;
            string text;
            try { text = f.Serialize(); } catch (Exception e) { CoopMod.Log("Fire serialize: " + e.Message); return; }
            if (string.IsNullOrEmpty(text)) return;
            var go = f.gameObject;
            var guid = GuidOf(go);
            if (string.IsNullOrEmpty(guid))
            {
                guid = System.Guid.NewGuid().ToString();
                try { ObjectGuid.MaybeAttachObjectGuidAndRegister(go, guid); } catch { }
            }
            string address = "";
            try { address = f.PrefabAddress ?? ""; } catch { }
            float remain = 0f; try { remain = f.GetRemainingLifeTimeHours(); } catch { }
            string whyName = why < FireWhyNames.Length ? FireWhyNames[why] : "state";
            if (!quiet)
            {
                int coal = 0; try { coal = f.GetAvailableCharcoalPieces(); } catch { }
                CoopMod.Log($"Fire {whyName}: {PrefabName(go)} ({remain:0.0} h left, charcoal {coal})");
                FireLast = $"sent {whyName} {PrefabName(go)} {remain:0.0}h";
            }
            var w = _net.Begin(Msg.FireState);
            w.Put(CoopMod.CurrentScene());
            w.Put(guid ?? "");
            w.Put(address);
            var p = go.transform.position; var q = go.transform.rotation;
            w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
            w.Put(text);
            w.Put(why); // 0.15, at the end: an older reader stops before it
            if (why == FireWhyBeat)
            {
                FireBeatsSent++;
                // A beat only matters to players standing in this scene. The host knows where everybody is and sends
                // it to those only; elsewhere it would wait in their queue, one more every 15 s, until they come.
                if (_net.Mode == NetMode.Host) { SendToScene(w, CoopMod.CurrentScene()); return; }
            }
            else FiresSent++;
            _net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Host: send to the clients standing in that scene (or whose scene is not known yet), except one.</summary>
        private void SendToScene(NetDataWriter w, string scene, byte except = 255)
        {
            RemotePlayers players = null; try { players = CoopMod.Instance.Players; } catch { }
            foreach (var id in _net.Remotes.Keys)
            {
                if (id == except) continue;
                bool there = true;
                try { if (players != null && players.TryGetState(id, out var s, out _)) there = s == scene; } catch { }
                if (there) _net.SendTo(id, w, DeliveryMethod.ReliableOrdered);
            }
        }

        private void RememberFire(Fire f) { if (f != null) _fireSig[f.Pointer] = SigOf(f); _nextFireList = 0f; }

        /// <summary>
        /// A fire's state is whole: of several waiting for a scene this game is not in, only the newest of each fire is
        /// worth keeping (a client that decides a scene's fires sends its beats through the host to everybody).
        /// </summary>
        private void PruneQueuedFires()
        {
            foreach (var list in _queued.Values)
            {
                if (list.Count < 2) continue;
                HashSet<string> later = null;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] is not FireOp fo) continue;
                    string key = !string.IsNullOrEmpty(fo.Guid) ? fo.Guid : $"{fo.Pos.x:0.0},{fo.Pos.y:0.0},{fo.Pos.z:0.0}";
                    if (!(later ??= new HashSet<string>()).Add(key)) { list.RemoveAt(i); FireQueuedPruned++; }
                }
            }
        }

        // ---------------- the saved state's clock ----------------
        private static readonly Dictionary<string, Regex> _hoursRx = new();

        /// <summary>
        /// The game stamps a saved fire (and a saved cooking pot) with its "hours played" and, when loading, lets the
        /// time since then burn (cook) at once. That counter is each game's own: it is not the shared clock, and two games
        /// can be an hour apart in it. A state that arrives over the network is "as of now", so its stamp is replaced by
        /// this game's own counter at the moment it arrives; one that waits in the queue then ages by the right amount.
        /// If the text is not what is expected it is left as it is (the behaviour before 0.15).
        /// </summary>
        internal static string StampHours(string text, string field)
        {
            if (string.IsNullOrEmpty(text)) return text;
            float hours;
            try { hours = GameManager.GetTimeOfDayComponent().GetHoursPlayedNotPaused(); } catch { return text; }
            return StampHours(text, field, hours, out _);
        }

        /// <summary>The pure part (also used by the self-test): replace the number of "field" in a JSON text.</summary>
        internal static string StampHours(string text, string field, float hours, out bool found)
        {
            found = false;
            if (string.IsNullOrEmpty(text) || float.IsNaN(hours) || float.IsInfinity(hours)) return text;
            try
            {
                if (!_hoursRx.TryGetValue(field, out var rx))
                    _hoursRx[field] = rx = new Regex("(\"" + Regex.Escape(field) + "\"\\s*:\\s*)-?[0-9][0-9.eE+\\-]*", RegexOptions.CultureInvariant);
                var m = rx.Match(text);
                if (!m.Success) { if (!_saidNoHours) { _saidNoHours = true; CoopMod.Log($"Saved state has no {field}: its time stamp stays the sender's (said once)"); } return text; }
                found = true;
                return text.Substring(0, m.Index) + m.Groups[1].Value + hours.ToString("R", CultureInfo.InvariantCulture) + text.Substring(m.Index + m.Length);
            }
            catch { return text; }
        }

        internal static Fire FindFire(string guid, Vector3 pos, float radius = 0.75f)
        {
            Fire f = null;
            if (!string.IsNullOrEmpty(guid)) { try { f = FireManager.FindFireByGuid(guid); } catch { } }
            if (f != null) return f;
            float best = radius;
            try
            {
                foreach (var cand in UnityEngine.Object.FindObjectsOfType<Fire>())
                {
                    if (cand == null || Compat260.IsDrivenFire(cand)) continue;
                    float d = Vector3.Distance(cand.transform.position, pos);
                    if (d < best) { best = d; f = cand; }
                }
            }
            catch { }
            return f;
        }

        private sealed class FireOp : Op
        {
            public string Guid, Address, Text; public Vector3 Pos; public Quaternion Rot; public byte Why;
            public static FireOp Read(NetDataReader r)
            {
                var op = new FireOp
                {
                    Scene = r.GetString(), Guid = r.GetString(), Address = r.GetString(),
                    Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Text = r.GetString(),
                };
                if (r.AvailableBytes >= 1) op.Why = r.GetByte();
                op.Text = StampHours(op.Text, "m_HoursPlayed");
                return op;
            }

            public override void Apply()
            {
                var inst = Instance;
                Fire f = FindFire(Guid, Pos);
                bool made = false;
                if (f == null && !string.IsNullOrEmpty(Address))
                {
                    // a campfire the other player built
                    try { f = FireManager.InstantiateFireFromAddress(Address); } catch (Exception e) { CoopMod.Log("Campfire spawn: " + e.Message); }
                    if (f != null)
                    {
                        made = true; inst.FiresMade++;
                        f.transform.position = Pos;
                        f.transform.rotation = Rot;
                        if (!string.IsNullOrEmpty(Guid)) { try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(f.gameObject, Guid); } catch { } }
                    }
                }
                if (f == null)
                {
                    inst.FiresNotFound++;
                    CoopMod.Log($"Fire not found at {Pos} ({Address})");
                    return;
                }
                // found by its spot and without an id of its own: it takes the sender's, so both games name it alike from now on
                if (!made && !string.IsNullOrEmpty(Guid)) { try { if (string.IsNullOrEmpty(GuidOf(f.gameObject))) ObjectGuid.MaybeAttachObjectGuidAndRegister(f.gameObject, Guid); } catch { } }
                float before = 0f; try { before = f.GetRemainingLifeTimeHours(); } catch { }
                int coalBefore = 0; try { coalBefore = f.GetAvailableCharcoalPieces(); } catch { }
                f.Deserialize(Text);
                inst.FiresApplied++;
                bool burning = false; try { burning = f.IsBurning(); } catch { }
                float remain = 0f; try { remain = f.GetRemainingLifeTimeHours(); } catch { }
                int coal = 0; try { coal = f.GetAvailableCharcoalPieces(); } catch { }
                if (Why == FireWhyCharcoal || coal < coalBefore) inst.FireCharcoalGot++;
                // the every-15-s fire beat: only worth a line when the two had drifted apart
                if (!made && Mathf.Abs(remain - before) < 0.05f && burning && coal == coalBefore) { inst.RememberFire(f); return; }
                string whyName = Why < FireWhyNames.Length ? FireWhyNames[Why] : "state";
                CoopMod.Log($"Got fire ({whyName}): {PrefabName(f.gameObject)}{(made ? " (new campfire)" : "")} burning {burning}, {remain:0.0} h left" + (made ? "" : $" (was {before:0.0} h here)") + (coal != coalBefore ? $", charcoal {coalBefore} -> {coal}" : ""));
                inst.FireLast = $"got {whyName} {PrefabName(f.gameObject)} {remain:0.0}h";
                inst.RememberFire(f);
            }
        }

        /// <summary>A campfire somebody dismantled, or a stove door a friend opened or closed.</summary>
        private sealed class FireEventOp : Op
        {
            public byte Kind; public string Guid; public Vector3 Pos;
            public override void Apply()
            {
                var inst = Instance;
                if (Kind == FireEvtDoorOpen || Kind == FireEvtDoorClosed) { ApplyDoor(inst); return; }
                Fire f = FindFire(Guid, Pos, 0.6f);
                if (f == null) { CoopMod.Log($"Dismantled campfire: nothing at {Pos} here (already gone)"); return; }
                bool camp = false; try { camp = f.m_Campfire != null; } catch { }
                // never a stove or a fireplace: those are part of the scene
                if (!camp) { CoopMod.Log($"Dismantled campfire: {PrefabName(f.gameObject)} at {Pos} is not a campfire here; left alone"); return; }
                string name = PrefabName(f.gameObject);
                inst._fireSig.Remove(f.Pointer); inst._fireSeen.Remove(f.Pointer);
                // permanent: the game then also forgets it in the save (as when the player dismantles one)
                try { FireManager.RemoveFire(f, true); } catch (Exception e) { CoopMod.Log("Campfire remove: " + e.Message); }
                try { UnityEngine.Object.Destroy(f.gameObject); } catch (Exception e) { CoopMod.Log("Campfire destroy: " + e.Message); }
                inst._nextFireList = 0f; inst._places = null;
                inst.FiresGoneGot++;
                CoopMod.Log($"Got: campfire dismantled ({name} at {Pos})");
            }

            private void ApplyDoor(ItemSync inst)
            {
                bool open = Kind == FireEvtDoorOpen;
                WoodStove ws = null;
                try
                {
                    Fire f = FindFire(Guid, Pos, 1.5f);
                    float best = 1.5f;
                    foreach (var cand in UnityEngine.Object.FindObjectsOfType<WoodStove>())
                    {
                        if (cand == null) continue;
                        try { if (f != null && cand.Fire != null && cand.Fire.Pointer == f.Pointer) { ws = cand; break; } } catch { }
                        float d = Vector3.Distance(cand.transform.position, Pos);
                        if (d < best) { best = d; ws = cand; }
                    }
                }
                catch { }
                if (ws == null) { inst.FireDoorsFailed++; return; }
                try
                {
                    // (this game's own door hooks stay quiet: Applying is set, and only doors this player opened are told)
                    bool isOpen = ws.m_Open;
                    if (open && !isOpen) ws.Open();
                    else if (!open && isOpen) ws.Close();
                    inst.FireDoorsGot++;
                }
                catch (Exception e) { inst.FireDoorsFailed++; if (inst.FireDoorsFailed == 1) CoopMod.Log("Stove door (from a friend): " + e.Message); }
            }
        }

        /// <summary>The 0.15 fire messages that are not Msg.FireState (called from the cooking message handler).</summary>
        private void OnFireEvent(byte from, NetDataReader r)
        {
            string scene = r.GetString();
            r.GetByte(); // the sender as it says; the host knows better (from)
            byte kind = r.GetByte();
            var op = new FireEventOp { Scene = scene, Kind = kind, Guid = r.GetString(), Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()) };
            if (_net.Mode == NetMode.Host)
            {
                var w = _net.Begin(Msg.FireEvent);
                w.Put(scene); w.Put(from); w.Put(kind); w.Put(op.Guid ?? ""); w.Put(op.Pos.x); w.Put(op.Pos.y); w.Put(op.Pos.z);
                // a door only matters to who stands there; a dismantled campfire to everybody (it is gone for good)
                if (kind == FireEvtDismantled) _net.Send(w, DeliveryMethod.ReliableOrdered, from); else SendToScene(w, scene, from);
            }
            if (Network.RelayOnly) return;
            if (kind != FireEvtDismantled && (!WorldSync.InGame() || scene != CoopMod.CurrentScene())) return;
            Enqueue(op);
        }

        // ---------------- hooks ----------------
        private static int _fireHooks, _fireHooksWanted;

        /// <summary>The local player's fire actions the watcher cannot tell apart on its own. Applied by hand, each on its own.</summary>
        private static void ApplyFireHooks(HarmonyLib.Harmony h)
        {
            void Hook(Type t, string name, Type[] args, string prefix, string postfix)
            {
                _fireHooksWanted++;
                try
                {
                    var m = AccessTools.Method(t, name, args ?? Type.EmptyTypes);
                    if (m == null) { CoopMod.Log($"Fires: {t.Name}.{name} is not in this game version"); return; }
                    HookGuard.Patch(h, m,
                        prefix: prefix != null ? new HarmonyMethod(typeof(FireHooks), prefix) : null,
                        postfix: postfix != null ? new HarmonyMethod(typeof(FireHooks), postfix) : null);
                    _fireHooks++;
                }
                catch (Exception e) { CoopMod.Log($"Fires: hook {t.Name}.{name} failed ({e.Message})"); }
            }
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.TakeCharcoalCallback), null, nameof(FireHooks.CharcoalPrefix), nameof(FireHooks.PollSoonPostfix));
            Hook(typeof(Fire), nameof(Fire.RemoveAllCharcoal), null, null, nameof(FireHooks.PollSoonPostfix));
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.TakeTorchCallback), null, null, nameof(FireHooks.TorchPostfix));
            Hook(typeof(Panel_FeedFire), nameof(Panel_FeedFire.OnTakeTorch), null, null, nameof(FireHooks.TorchPostfix));
            Hook(typeof(Panel_ActionPicker), nameof(Panel_ActionPicker.DismantleFireCompleteCallback), new[] { typeof(bool), typeof(bool), typeof(float) }, null, nameof(FireHooks.DismantleDonePostfix));
            Hook(typeof(Campfire), nameof(Campfire.OnExitedPlaceMesh), null, null, nameof(FireHooks.CampfirePlacedPostfix));
            Hook(typeof(WoodStove), nameof(WoodStove.Open), null, null, nameof(FireHooks.StoveOpenPostfix));
            Hook(typeof(WoodStove), nameof(WoodStove.Close), null, null, nameof(FireHooks.StoveClosePostfix));
            CoopMod.Log($"Fires: {_fireHooks} of {_fireHooksWanted} hooks in place (charcoal, torch from a fire, campfire built / dismantled, stove doors); without them the watcher still sees charcoal and burn time change");
        }

        /// <summary>Look at the fires on the next frame (something just changed one).</summary>
        internal void PollFiresSoon() { _nextFirePoll = 0f; }
        internal void ListFiresSoon() { _nextFirePoll = 0f; _nextFireList = 0f; }

        internal string FireStateText =>
            $"sent={FiresSent} beats={FireBeatsSent} applied={FiresApplied} not_found={FiresNotFound} campfires_made={FiresMade} campfires_built_sent={FireCampfiresSent} charcoal_sent={FireCharcoalSent} charcoal_got={FireCharcoalGot}"
            + $" torch_sent={FireTorchSent} gone_sent={FiresGoneSent} gone_got={FiresGoneGot} doors_sent={FireDoorsSent} doors_got={FireDoorsGot} doors_failed={FireDoorsFailed} burnouts_held={FireBurnOutsHeld}"
            + $" queue_pruned={FireQueuedPruned} hooks={_fireHooks}/{_fireHooksWanted} authority={(WorldSync.InGame() ? SceneAuthority(CoopMod.CurrentScene()).ToString() : "-")} last={FireLast}";
    }

    /// <summary>Applied by hand (ItemSync.ApplyFireHooks). Cheap: each only writes down a time (doors: one look at a dictionary).</summary>
    internal static class FireHooks
    {
        private static bool On() { try { var i = ItemSync.Instance; return i != null && !ItemSync.Applying && CoopMod.Instance.Net.Mode != NetMode.Off && i.SharedWorld; } catch { return false; } }

        public static void CharcoalPrefix(Panel_ActionPicker __instance)
        {
            try
            {
                if (!On()) return;
                int n = 20;
                try { var f = __instance.m_FireplaceInteractedWith?.Fire; if (f != null) n = f.GetAvailableCharcoalPieces(); } catch { }
                ItemSync.NoteCharcoalTake(n);
            }
            catch { }
        }
        public static void PollSoonPostfix() { try { if (On()) ItemSync.Instance.PollFiresSoon(); } catch { } }
        public static void TorchPostfix() { try { if (On()) { ItemSync.TorchTakeAt = Time.realtimeSinceStartup; ItemSync.Instance.PollFiresSoon(); } } catch { } }
        // only a finished dismantle removes the campfire (a cancelled one leaves it)
        public static void DismantleDonePostfix(bool success) { try { if (success && On()) { ItemSync.DismantleAt = Time.realtimeSinceStartup; ItemSync.Instance.ListFiresSoon(); } } catch { } }
        public static void CampfirePlacedPostfix(Campfire __instance) { try { if (On()) ItemSync.Instance.CampfirePlacedSoon(__instance); } catch { } }
        public static void StoveOpenPostfix(WoodStove __instance, bool __result) { try { if (__result && CoopMod.Instance.Net.Mode != NetMode.Off && On()) ItemSync.Instance.OnStoveDoor(__instance, true); } catch { } }
        public static void StoveClosePostfix(WoodStove __instance) { try { if (CoopMod.Instance.Net.Mode != NetMode.Off && On()) ItemSync.Instance.OnStoveDoor(__instance, false); } catch { } }
    }
}
