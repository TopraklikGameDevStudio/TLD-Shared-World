using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Loose items on the ground are the same for everyone: the host's.
    /// The game places some loose items (sticks, cans, stones) at random each time a scene loads, so two games
    /// that load the same save can lay them out differently. When a client is in the same scene as the host, it asks
    /// for the host's list of loose items and makes its own scene match: items both have are moved to the host's spot
    /// and given the host's id, items only the host has are made, and items only this game made are removed.
    /// From then on a pickup in one game removes the same item everywhere (by its shared id).
    /// </summary>
    internal sealed partial class ItemSync
    {
        private string _groundScene;          // the scene visit the ground items were matched for
        private bool _groundDone;
        private float _groundNextAsk;
        private int _groundAsks;
        internal string GroundLast = "-";
        internal int GroundMatched, GroundMade, GroundRemoved, GroundMoved, GroundLists;
        private readonly List<(GearItem Item, float At)> _recentLocalDrops = new();

        private void InitGround()
        {
            _net.OnMessage += OnGroundMessage;
            _net.OnStopped += ResetGround;
            _net.OnRemoteJoined += (id, name) => ResetGround();
        }

        private void ResetGround() { _groundScene = null; _groundDone = false; _groundNextAsk = 0f; _groundAsks = 0; }

        // (0.15) "items audit": the next ground list from the host is only compared with this game's loose items, nothing changed
        private bool _auditWanted; private string _auditFilter;
        internal bool AuditClean;
        internal int GroundKept, GroundPersonalSkipped;

        /// <summary>Remember what this game dropped itself, so a list from the host that is a moment older does not remove it.</summary>
        internal void NoteLocalDrop(GearItem gi)
        {
            if (gi == null) return;
            _recentLocalDrops.Add((gi, Time.realtimeSinceStartup));
            if (_recentLocalDrops.Count > 64) _recentLocalDrops.RemoveAt(0);
        }

        private bool DroppedHereLately(GearItem gi, float now)
        {
            foreach (var (item, at) in _recentLocalDrops)
                if (item != null && now - at < 30f && item.Pointer == gi.Pointer) return true;
            return false;
        }

        /// <summary>
        /// Loose items lying in the scene: not carried, not in a container, with a known prefab. Items the game has
        /// switched off for now (far from the player) count too, so two players standing apart still compare everything.
        /// </summary>
        private static List<GearItem> LooseItems()
        {
            var list = new List<GearItem>();
            foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>(true))
            {
                if (g == null || g.m_InPlayerInventory) continue;
                var go = g.gameObject;
                if (go == null) continue;
                try { var sc = go.scene; if (!sc.IsValid() || sc.name == "DontDestroyOnLoad") continue; } catch { continue; }
                try { var t = go.transform.parent; if (t != null && t.GetComponentInParent<GearItem>() != null) continue; } catch { }
                try { if (g.IsInsideContainer()) continue; } catch { }
                // (0.15) an arrow sticking in an animal or a carcass is no loose item: it goes with the animal (and back to the shooter)
                if (Embedded(g)) continue;
                // (0.15, wp5) a pot on a cooking place and what is inside a pot: the cooking sync keeps them the same everywhere
                if (CookingOwnsLoose(g)) continue;
                // (integration) an item another module syncs itself (ItemSync.AddOwner: e.g. a travois, wp4) or a first-person dummy:
                // never listed by the host, never matched or removed on a client
                if (OwnedElsewhere(g)) continue;
                if (string.IsNullOrEmpty(PrefabName(go))) continue;
                list.Add(g);
            }
            return list;
        }

        /// <summary>Test: loose items here, how many of a kind, and a checksum of kind and spot (rounded to 0.5 m) to compare two games.</summary>
        internal string GroundSummary(string prefab)
        {
            var items = LooseItems();
            var keys = new List<string>();
            int kind = 0;
            foreach (var g in items)
            {
                var n = PrefabName(g.gameObject); var p = g.transform.position;
                if (prefab != null && n.IndexOf(prefab, StringComparison.OrdinalIgnoreCase) < 0) continue;
                kind++;
                keys.Add($"{n}@{Mathf.Round(p.x * 2f)},{Mathf.Round(p.z * 2f)}");
            }
            keys.Sort(StringComparer.Ordinal);
            uint h = 2166136261;
            foreach (var k in keys) foreach (char c in k) { h ^= c; h *= 16777619; }
            int off = 0; foreach (var g in items) { try { if (!g.gameObject.activeInHierarchy) off++; } catch { } }
            return $"loose={items.Count} (switched off {off}) {(prefab ?? "all")}={kind} sum={h:x8}";
        }

        internal void GroundAskAgain() { _groundDone = false; _groundNextAsk = 0f; }

        private static bool IsLit(GearItem g) { try { return LightSync.LitKind(g) != 0; } catch { return false; } }

        /// <summary>Client: ask the host for its loose items once per scene visit, when both are in the same scene.</summary>
        private void TickGround(string scene, float now)
        {
            if (_net.Mode != NetMode.Client || string.IsNullOrEmpty(scene)) return;
            if (scene != _groundScene) { _groundScene = scene; _groundDone = false; _groundNextAsk = 0f; _groundAsks = 0; }
            if (_groundDone || now < _sceneReadyAt + 2f || now < _groundNextAsk) return;
            string hostScene = null;
            try { CoopMod.Instance.Players.TryGetState(Protocol.HostId, out hostScene, out _); } catch { }
            if (hostScene != scene) { _groundNextAsk = now + 5f; return; }
            _groundNextAsk = now + 12f;
            _groundAsks++;
            var w = _net.Begin(Msg.GroundRequest); w.Put(scene);
            _net.Send(w, DeliveryMethod.ReliableOrdered);
            if (_groundAsks == 1) CoopMod.Log($"Ground items: asking the host for its loose items in {scene}");
        }

        private void OnGroundMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg == Msg.GroundRequest)
            {
                if (_net.Mode != NetMode.Host) return;
                string scene = r.GetString();
                try { AnswerGround(from, scene); } catch (Exception e) { CoopMod.Log("Ground items (answer): " + e.Message); }
            }
            else if (msg == Msg.GroundList)
            {
                if (_net.Mode != NetMode.Client) return;
                if (_auditWanted) { try { AuditGround(r); } catch (Exception e) { AuditLast = "audit failed: " + e.Message; AuditClean = false; AuditAt = Time.realtimeSinceStartup; } return; }
                // (0.15) a late answer (an audit's that timed out, a second ask): this visit's matching is done already
                if (_groundDone) { CoopMod.Log("Ground items: a later list from the host arrived; this visit is matched already, left as it is"); return; }
                try { ApplyGround(r); } catch (Exception e) { CoopMod.Log("Ground items (apply): " + e); }
            }
        }

        /// <summary>Host: send every loose item of this scene (each gets a shared id if it had none), or "not here yet".</summary>
        private void AnswerGround(byte to, string scene)
        {
            float now = Time.realtimeSinceStartup;
            bool ready = _worldShared() && WorldSync.InGame() && scene == CoopMod.CurrentScene() && _appliedScene == scene && now >= _sceneReadyAt + 1f;
            var w = _net.Begin(Msg.GroundList);
            w.Put(scene);
            if (!ready) { w.Put(-1); _net.SendTo(to, w, DeliveryMethod.ReliableOrdered); return; }
            var items = LooseItems();
            w.Put(items.Count);
            foreach (var g in items)
            {
                var go = g.gameObject;
                // (0.15) the same id every time, also where the game's own table does not keep it
                var guid = SharedIdFor(go);
                var p = go.transform.position; var q = go.transform.rotation;
                w.Put(guid ?? ""); w.Put(g.m_InstanceID); w.Put(PrefabName(go));
                w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
                float hp = 0f; try { hp = g.CurrentHP; } catch { }
                w.Put(hp); w.Put(UnitsOf(g)); w.Put(IsLit(g)); w.Put(go.activeInHierarchy);
            }
            _net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
            GroundLists++;
            CoopMod.Log($"Ground items: sent my {items.Count} loose items in {scene} to player {to}");
        }

        private struct HostItem { public string Guid, Prefab; public int Iid, Units; public Vector3 Pos; public Quaternion Rot; public float Hp; public bool Lit, Active; }

        private static List<HostItem> ReadHostList(NetDataReader r, int n)
        {
            var host = new List<HostItem>(Math.Max(0, n));
            for (int i = 0; i < n; i++)
                host.Add(new HostItem
                {
                    Guid = r.GetString(), Iid = r.GetInt(), Prefab = r.GetString(),
                    Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Hp = r.GetFloat(), Units = r.GetInt(), Lit = r.GetBool(), Active = r.GetBool(),
                });
            return host;
        }

        /// <summary>Which of this game's loose items is which of the host's: by id, by the game's own number, by kind and spot.</summary>
        private GearItem[] MatchToHost(List<HostItem> host, List<GearItem> local, HashSet<IntPtr> used)
        {
            var match = new GearItem[host.Count];
            // 1) same id
            var byGuid = new Dictionary<string, GearItem>();
            foreach (var g in local) { var id = KnownGuid(g.gameObject); if (!string.IsNullOrEmpty(id)) byGuid[id] = g; }
            for (int i = 0; i < host.Count; i++)
                if (!string.IsNullOrEmpty(host[i].Guid) && byGuid.TryGetValue(host[i].Guid, out var g) && PrefabName(g.gameObject) == host[i].Prefab && used.Add(g.Pointer)) match[i] = g;
            // 2) the game's own item id (both games loaded the same save)
            for (int i = 0; i < host.Count; i++)
            {
                if (match[i] != null || host[i].Iid == 0) continue;
                foreach (var g in local)
                    if (!used.Contains(g.Pointer) && g.m_InstanceID == host[i].Iid && PrefabName(g.gameObject) == host[i].Prefab) { match[i] = g; used.Add(g.Pointer); break; }
            }
            // 3) the same kind of item lying (nearly) in the same spot
            for (int i = 0; i < host.Count; i++)
            {
                if (match[i] != null) continue;
                GearItem best = null; float bestD = 1.0f;
                foreach (var g in local)
                {
                    if (used.Contains(g.Pointer) || PrefabName(g.gameObject) != host[i].Prefab) continue;
                    float d = Vector3.Distance(g.transform.position, host[i].Pos);
                    if (d < bestD) { bestD = d; best = g; }
                }
                if (best != null) { match[i] = best; used.Add(best.Pointer); }
            }
            return match;
        }

        /// <summary>(0.15) Why a loose item of this game that the host does not list must stay all the same, or null.</summary>
        private string KeepReason(GearItem g, float now, GearItem inspected, GearItem placing)
        {
            if (IsLit(g)) return "lit";
            if (DroppedHereLately(g, now)) return "dropped here lately";
            if (IsPersonal(g)) return "a collectible";
            if (OwnedElsewhere(g)) return "another module's";
            try { if (inspected != null && inspected.Pointer == g.Pointer) return "in the hands"; } catch { }
            try { if (placing != null && placing.Pointer == g.Pointer) return "being placed"; } catch { }
            foreach (var t in _tracked) { try { if (t.Item != null && t.Item.Pointer == g.Pointer) return "still moving"; } catch { } }
            return null;
        }

        private static void HandsNow(out GearItem inspected, out GearItem placing)
        {
            inspected = null; placing = null;
            try { var pm = GameManager.GetPlayerManagerComponent(); if (pm == null) return; if (pm.IsInspectModeActive()) inspected = pm.GearItemBeingInspected(); if (pm.IsInPlacementMode()) placing = pm.m_ObjectToPlaceGearItem; } catch { }
        }

        /// <summary>Client: make this scene's loose items the host's.</summary>
        private void ApplyGround(NetDataReader r)
        {
            string scene = r.GetString();
            int n = r.GetInt();
            if (scene != CoopMod.CurrentScene() || scene != _groundScene) return;
            if (n < 0) { _groundNextAsk = Time.realtimeSinceStartup + 5f; return; }
            var host = ReadHostList(r, n);
            float now = Time.realtimeSinceStartup;
            var local = LooseItems();
            if (n == 0 && local.Count > 20) { CoopMod.Log($"Ground items: the host lists none but {local.Count} lie here; left as they are"); _groundDone = true; return; }

            var used = new HashSet<IntPtr>();
            var match = MatchToHost(host, local, used);
            HandsNow(out var inspected, out var placing);

            int matched = 0, moved = 0, made = 0, removed = 0, kept = 0, notAgain = 0, hidden = 0, personal = 0;
            bool hostHere = false; Vector3 hostPos = default;
            try { hostHere = CoopMod.Instance.Players.TryGetState(Protocol.HostId, out var hs, out hostPos) && hs == scene; } catch { }
            var madeKinds = new Dictionary<string, int>();
            var keptWhy = new Dictionary<string, int>();
            var askFull = new List<string>();
            Applying = true;
            try
            {
                for (int i = 0; i < host.Count; i++)
                {
                    var h = host[i];
                    var g = match[i];
                    if (g != null)
                    {
                        matched++;
                        var go = g.gameObject;
                        bool inHands = false; try { inHands = (inspected != null && inspected.Pointer == g.Pointer) || (placing != null && placing.Pointer == g.Pointer); } catch { }
                        if (!inHands && Vector3.Distance(go.transform.position, h.Pos) > 0.25f) { go.transform.position = h.Pos; go.transform.rotation = h.Rot; moved++; }
                        if (!string.IsNullOrEmpty(h.Guid) && GuidOf(go) != h.Guid) { try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(go, h.Guid); } catch { } }
                        if (!string.IsNullOrEmpty(h.Guid)) NoteMade(h.Guid, g);
                        try { var st = g.GetStackableItem(); if (st != null && h.Units > 0) st.m_Units = h.Units; } catch { }
                        continue;
                    }
                    if (h.Lit) continue; // lit flares and torches come with their own drop message
                    if (RecentlyTaken(h.Guid, h.Prefab, h.Pos, now, out bool takenPersonal))
                    {
                        notAgain++;
                        // (0.15) a collectible this player took stays with the host until the host's player takes it himself
                        if (!takenPersonal) ResendTake(scene, h.Guid, h.Iid, h.Prefab, h.Pos);
                        continue;
                    }
                    // switched off on the host although its player stands right there: not lying in the world (hidden, held, in use)
                    if (!h.Active && hostHere && Vector3.Distance(h.Pos, hostPos) < 40f) { hidden++; continue; }
                    var ng = GearItem.InstantiateGearItem(h.Prefab);
                    if (ng == null) continue;
                    // (0.15) a collectible the host still has but this game has not: this player took his own copy already
                    if (IsPersonal(ng)) { try { GearManager.DestroyGearObject(ng); } catch { } personal++; continue; }
                    var ngo = ng.gameObject;
                    ngo.transform.position = h.Pos; ngo.transform.rotation = h.Rot;
                    try { ng.CurrentHP = h.Hp; } catch { }
                    try { var st = ng.GetStackableItem(); if (st != null && h.Units > 0) st.m_Units = h.Units; } catch { }
                    if (!string.IsNullOrEmpty(h.Guid))
                    {
                        try { ObjectGuid.MaybeAttachObjectGuidAddOrReplace(ngo, h.Guid); } catch { }
                        NoteMade(h.Guid, ng);
                        // (0.15) made from condition and amount only: the host sends the ones with more inside as the game saves them
                        if (HasInnerState(ng)) askFull.Add(h.Guid);
                    }
                    ngo.SetActive(true);
                    made++;
                    madeKinds[h.Prefab] = madeKinds.TryGetValue(h.Prefab, out var mk) ? mk + 1 : 1;
                }
                foreach (var g in local)
                {
                    if (g == null || used.Contains(g.Pointer)) continue;
                    var why = KeepReason(g, now, inspected, placing);
                    if (why != null) { kept++; keptWhy[why] = keptWhy.TryGetValue(why, out var kw) ? kw + 1 : 1; continue; }
                    try { Untrack(g); GearManager.DestroyGearObject(g); removed++; } catch { }
                }
            }
            finally { Applying = false; }
            _groundDone = true;
            GroundMatched += matched; GroundMoved += moved; GroundMade += made; GroundRemoved += removed; GroundKept += kept; GroundPersonalSkipped += personal;
            string keptText = "";
            foreach (var kv in keptWhy) keptText += (keptText.Length > 0 ? ", " : " (") + kv.Key + " " + kv.Value;
            if (keptText.Length > 0) keptText += ")";
            GroundLast = $"{scene}: host {host.Count}, here {local.Count}: matched {matched} (moved {moved}), made {made}, removed {removed}, kept {kept}{keptText}, taken here lately (host told again) {notAgain}, hidden on the host {hidden}, collectibles taken here already {personal}, asked in full {askFull.Count}";
            CoopMod.Log("Ground items now follow the host: " + GroundLast);
            if (made > 0)
            {
                var kinds = new List<KeyValuePair<string, int>>(madeKinds);
                kinds.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < kinds.Count && k < 12; k++) sb.Append(k > 0 ? ", " : "").Append(kinds[k].Key).Append(" x").Append(kinds[k].Value);
                CoopMod.Log("Ground items made here: " + sb);
            }
            if (askFull.Count > 0) { try { AskFull(scene, askFull); } catch (Exception e) { CoopMod.Log("Ground items (asking in full): " + e.Message); } }
            if (made + removed + moved > 0)
                try { HUDMessage.AddMessage(L.T("Yerdeki eşyalar sunucuyla eşitlendi", "Items on the ground now match the host's"), 2f, false, true); } catch { }
        }

        /// <summary>(0.15) "items audit": compare this game's loose items with the host's list; nothing is changed.</summary>
        private void AuditGround(NetDataReader r)
        {
            string scene = r.GetString();
            int n = r.GetInt();
            float now = Time.realtimeSinceStartup;
            if (scene != CoopMod.CurrentScene()) { AuditLast = $"the host's list is for {scene}, this game is in {CoopMod.CurrentScene()}"; AuditClean = false; AuditAt = now; return; }
            if (n < 0) { AuditLast = "the host is not in this scene (or not ready yet): nothing to compare"; AuditClean = false; AuditAt = now; return; }
            var all = ReadHostList(r, n);
            string f = _auditFilter;
            bool Want(string prefab) => string.IsNullOrEmpty(f) || prefab.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;
            var host = all.FindAll(h => Want(h.Prefab) && !h.Lit);
            var local = LooseItems().FindAll(g => { try { return Want(PrefabName(g.gameObject)); } catch { return false; } });
            var used = new HashSet<IntPtr>();
            var match = MatchToHost(host, local, used);
            HandsNow(out var inspected, out var placing);
            int matched = 0, off = 0, hostOnly = 0, hereOnly = 0, ignored = 0;
            string hostNames = "", hereNames = "";
            for (int i = 0; i < host.Count; i++)
            {
                if (match[i] != null)
                {
                    matched++;
                    try { if (Vector3.Distance(match[i].transform.position, host[i].Pos) > 0.25f) off++; } catch { }
                    continue;
                }
                if (!host[i].Active) { ignored++; continue; } // switched off on the host: may not be lying out at all
                hostOnly++; if (hostOnly <= 6) hostNames += host[i].Prefab + " ";
            }
            foreach (var g in local)
            {
                if (g == null || used.Contains(g.Pointer)) continue;
                if (KeepReason(g, now, inspected, placing) != null) { ignored++; continue; }
                hereOnly++; try { if (hereOnly <= 6) hereNames += PrefabName(g.gameObject) + " "; } catch { }
            }
            AuditClean = hostOnly == 0 && hereOnly == 0;
            AuditLast = $"{scene}{(string.IsNullOrEmpty(f) ? "" : " (" + f + ")")}: host {host.Count}, here {local.Count}: matched {matched} (more than 0.25 m apart {off}), only on the host {hostOnly}"
                + (hostOnly > 0 ? $" ({hostNames.Trim()})" : "") + $", only here {hereOnly}" + (hereOnly > 0 ? $" ({hereNames.Trim()})" : "") + $", not compared {ignored}";
            AuditAt = now;
            CoopMod.Log("Items audit: " + AuditLast);
        }
    }
}
