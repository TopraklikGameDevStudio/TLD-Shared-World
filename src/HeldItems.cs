using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// What a friend holds is seen in their hand (0.14.4, asked for after the first evenings: "whatever someone has in
    /// their hands should show as a tool"). Every game tells the others the item in its player's hands (only its name,
    /// when it changes and every few seconds); the others put a copy of that item's own look in the right hand of the
    /// friend's figure, pointing ahead. The copy is only meshes: no physics, nothing to pick up, nothing saved.
    /// A lit torch, flare, lantern or flashlight already has its own carried light: that one is not doubled.
    /// </summary>
    internal sealed class HeldItems
    {
        internal static HeldItems Instance;
        private const float Resend = 10f;

        private readonly Network _net;
        private readonly RemotePlayers _players;
        private readonly Func<bool> _shared;

        private string _mine = ""; private float _nextLook, _nextSend;
        private readonly Dictionary<byte, string> _held = new();               // friend -> prefab in their hands
        private readonly Dictionary<byte, (string Prefab, GameObject Go)> _shown = new();
        private readonly Dictionary<string, Template> _templates = new();
        private sealed class Template { public GameObject Go; public Vector3 Center; public Vector3 Size; public Quaternion Align; public bool Failed; }
        internal int Built, BuildFailed; internal string Last = "-";

        public HeldItems(Network net, RemotePlayers players, Func<bool> shared)
        {
            Instance = this; _net = net; _players = players; _shared = shared;
            _net.OnMessage += OnMessage;
            _net.OnRemoteLeft += id => { _held.Remove(id); Hide(id); };
            _net.OnStopped += () => { _held.Clear(); foreach (var id in new List<byte>(_shown.Keys)) Hide(id); _mine = ""; };
            _net.OnRemoteJoined += (id, name) => _nextSend = 0f;
        }

        /// <summary>Does this friend hold something we show (their figure then holds its forearm out)?</summary>
        internal static bool Holding(byte id) => Instance != null && Instance._shown.TryGetValue(id, out var s) && s.Go != null && s.Go.activeSelf;

        public void Update(string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (!_net.IsConnected) return;
            // ---- what is in our hands ----
            if (now >= _nextLook)
            {
                _nextLook = now + 0.25f;
                string held = "";
                try
                {
                    if (WorldSync.InGame() && _shared())
                    {
                        var pm = GameManager.GetPlayerManagerComponent();
                        var gi = pm != null ? pm.m_ItemInHands : null;
                        if (gi != null) held = ItemSync.PrefabName(gi.gameObject) ?? "";
                    }
                }
                catch { }
                if (held != _mine || now >= _nextSend)
                {
                    _mine = held; _nextSend = now + Resend;
                    var w = _net.Begin(Msg.HeldItem);
                    w.Put(_net.LocalId); w.Put(held);
                    _net.Send(w, DeliveryMethod.ReliableOrdered);
                }
            }
            // ---- what the friends hold ----
            foreach (var kv in _held)
            {
                try { Show(kv.Key, kv.Value); } catch (Exception e) { if (BuildFailed++ < 3) CoopMod.Log($"Held item of player {kv.Key}: {e.Message}"); }
            }
        }

        private void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.HeldItem) return;
            byte id = r.GetByte(); string prefab = r.GetString();
            if (_net.Mode == NetMode.Host)
            {
                id = from; // a client speaks for itself only
                var w = _net.Begin(Msg.HeldItem); w.Put(id); w.Put(prefab);
                _net.Send(w, DeliveryMethod.ReliableOrdered, id);
            }
            if (id == _net.LocalId) return;
            if (string.IsNullOrEmpty(prefab)) { _held.Remove(id); Hide(id); }
            else if (!_held.TryGetValue(id, out var old) || old != prefab) { _held[id] = prefab; Last = $"player {id} holds {prefab}"; }
        }

        private void Show(byte id, string prefab)
        {
            var hand = _players.HandOf(id, out var root, out byte light, out bool lying);
            bool want = hand != null && root != null && light == LightSync.None && !lying;
            _shown.TryGetValue(id, out var s);
            if (!want) { if (s.Go != null && s.Go.activeSelf) s.Go.SetActive(false); return; }
            if (s.Go == null || s.Prefab != prefab)
            {
                Hide(id);
                var t = TemplateFor(prefab);
                if (t == null) return;
                var go = UnityEngine.Object.Instantiate(t.Go);
                go.name = "TLDCoop_HeldBy_" + id;
                go.transform.SetParent(root, true);
                go.SetActive(true);
                s = (prefab, go);
                _shown[id] = s;
            }
            if (!s.Go.activeSelf) s.Go.SetActive(true);
            // in the hand, pointing ahead; long things are held a little behind their middle
            var tpl = TemplateFor(prefab);
            if (tpl == null) return;
            var rot = root.rotation * tpl.Align;
            float along = Mathf.Max(tpl.Size.x, Mathf.Max(tpl.Size.y, tpl.Size.z));
            var grip = hand.position + root.forward * Mathf.Clamp(along * 0.25f, 0.02f, 0.35f);
            s.Go.transform.rotation = rot;
            s.Go.transform.position = grip - rot * tpl.Center;
        }

        private void Hide(byte id)
        {
            if (_shown.TryGetValue(id, out var s) && s.Go != null) { try { UnityEngine.Object.Destroy(s.Go); } catch { } }
            _shown.Remove(id);
        }

        /// <summary>A mesh-only copy of the item's look, made once per kind of item (inactive, kept across scenes).</summary>
        private Template TemplateFor(string prefab)
        {
            if (_templates.TryGetValue(prefab, out var t)) return t.Failed ? null : t;
            t = new Template();
            _templates[prefab] = t;
            GearItem gi = null;
            ItemSync.Applying = true;
            try { gi = GearItem.InstantiateGearItem(prefab); }
            catch (Exception e) { CoopMod.Log($"Held item {prefab}: could not be made ({e.Message})"); }
            finally { ItemSync.Applying = false; }
            if (gi == null) { t.Failed = true; BuildFailed++; return null; }
            var src = gi.gameObject;
            try
            {
                var tpl = new GameObject("TLDCoop_HeldTemplate_" + prefab);
                tpl.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(tpl);
                var srcT = src.transform;
                // only the most detailed level of a LOD group
                HashSet<IntPtr> lod0 = null;
                try
                {
                    var lg = src.GetComponentInChildren<LODGroup>(true);
                    if (lg != null)
                    {
                        var lods = lg.GetLODs();
                        if (lods != null && lods.Length > 0)
                        {
                            lod0 = new HashSet<IntPtr>();
                            foreach (var rr in lods[0].renderers) if (rr != null) lod0.Add(rr.Pointer);
                        }
                    }
                }
                catch { }
                bool any = false; Bounds b = default; bool hasB = false;
                foreach (var r in src.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null || !r.enabled) continue;
                    if (lod0 != null && lod0.Count > 0 && !lod0.Contains(r.Pointer)) continue;
                    if (!ActiveUnder(r.transform, srcT)) continue;
                    Mesh mesh = null;
                    var smr = r.TryCast<SkinnedMeshRenderer>();
                    if (smr != null) mesh = smr.sharedMesh;
                    else { var mf = r.GetComponent<MeshFilter>(); if (mf != null) mesh = mf.sharedMesh; }
                    if (mesh == null) continue;
                    var part = new GameObject("part");
                    part.transform.SetParent(tpl.transform, false);
                    part.transform.localPosition = srcT.InverseTransformPoint(r.transform.position);
                    part.transform.localRotation = Quaternion.Inverse(srcT.rotation) * r.transform.rotation;
                    var ls = r.transform.lossyScale; var rs = srcT.lossyScale;
                    part.transform.localScale = new Vector3(ls.x / Mathf.Max(rs.x, 1e-4f), ls.y / Mathf.Max(rs.y, 1e-4f), ls.z / Mathf.Max(rs.z, 1e-4f));
                    part.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var nr = part.AddComponent<MeshRenderer>();
                    nr.sharedMaterials = r.sharedMaterials;
                    try { nr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; } catch { }
                    // its bounds in the template's own space
                    var mb = mesh.bounds;
                    for (int c = 0; c < 8; c++)
                    {
                        var corner = mb.center + Vector3.Scale(mb.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1));
                        var p = part.transform.localPosition + part.transform.localRotation * Vector3.Scale(corner, part.transform.localScale);
                        if (!hasB) { b = new Bounds(p, Vector3.zero); hasB = true; } else b.Encapsulate(p);
                    }
                    any = true;
                }
                if (!any) { UnityEngine.Object.Destroy(tpl); t.Failed = true; BuildFailed++; CoopMod.Log($"Held item {prefab}: no mesh to show"); return null; }
                t.Go = tpl; t.Center = b.center; t.Size = b.size;
                // the longest side points ahead (along the figure's forward), the item lies flat otherwise
                var sz = b.size;
                if (sz.x >= sz.y && sz.x >= sz.z) t.Align = Quaternion.Euler(0f, -90f, 0f);      // x -> forward
                else if (sz.y >= sz.x && sz.y >= sz.z) t.Align = Quaternion.Euler(90f, 0f, 0f);  // y -> forward
                else t.Align = Quaternion.identity;                                               // z is forward already
                Built++;
                CoopMod.Log($"Held item {prefab}: look copied ({tpl.transform.childCount} part(s), {sz.x:0.00} x {sz.y:0.00} x {sz.z:0.00} m)");
                return t;
            }
            catch (Exception e) { t.Failed = true; BuildFailed++; CoopMod.Log($"Held item {prefab}: {e.Message}"); return null; }
            finally
            {
                ItemSync.Applying = true;
                try { GearManager.DestroyGearObject(gi); } catch { try { UnityEngine.Object.Destroy(src); } catch { } }
                finally { ItemSync.Applying = false; }
            }
        }

        private static bool ActiveUnder(Transform t, Transform root)
        {
            for (var x = t; x != null && x != root; x = x.parent) if (!x.gameObject.activeSelf) return false;
            return true;
        }

        internal void WriteState(System.Text.StringBuilder sb)
        {
            sb.Append("held_mine: ").Append(string.IsNullOrEmpty(_mine) ? "-" : _mine).Append('\n');
            foreach (var kv in _held)
            {
                bool shown = _shown.TryGetValue(kv.Key, out var s) && s.Go != null && s.Go.activeSelf;
                sb.Append("held_friend: ").Append(kv.Key).Append(' ').Append(kv.Value).Append(shown ? " shown" : " not shown").Append('\n');
            }
            sb.Append("held_counts: built=").Append(Built).Append(" failed=").Append(BuildFailed).Append(" last=").Append(Last).Append('\n');
        }
    }
}
