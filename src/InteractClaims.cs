using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Claims for things two players must not use at once: the FIRST search of an unsearched container (its loot is
    /// made then: two searches would make it twice) and the mine lift (one rider). The host decides from the key alone
    /// ("scene|object"), first asker wins, so it works for scenes the host has not loaded. A claim ends when its holder
    /// releases it (done, cancelled, left the scene), leaves the session, or after ClaimLife seconds without a renewal.
    /// Every game hears the host's notices, so it can refuse at once (no round trip) and say who has it.
    /// </summary>
    internal static partial class InteractSync
    {
        private const byte OpAsk = 1, OpRelease = 2, OpAnswer = 3, OpNotice = 4;
        private const float ClaimLife = 25f;

        // host: who holds what
        private sealed class Claim { public byte Holder, Kind; public float Until; }
        private static readonly Dictionary<string, Claim> _claims = new();
        // every game: what the host last said about each key (holder id; a free key is not in here)
        private static readonly Dictionary<string, byte> _known = new();

        // this game's own asks
        private sealed class MyAsk
        {
            public byte Kind; public string Key, Name;
            public float Since, DoneAt, SentAt = -10f;
            public float HoldUntil;           // a test search: counts as searching until then (no game search bar runs)
            public int State;                 // 0 asked, 1 granted, 2 refused
            public byte Holder = Nobody;
            public Container C; public ContainerInteraction Ci;
            public bool Cancelled, SaidLate, SaidSlow;
        }
        private static readonly Dictionary<string, MyAsk> _asks = new();
        private static float _nextClaimTick, _nextMyClaims;

        private static string ClaimKey(string objKey) => (_scene ?? "") + "|" + objKey;

        /// <summary>Who holds this key, as the host last said (Nobody = free, or a holder who has left).</summary>
        private static byte HolderOf(string key) => _known.TryGetValue(key, out var h) && Present(h) ? h : Nobody;

        private static bool Present(byte id) { try { return id == Net.LocalId || Net.Remotes.ContainsKey(id); } catch { return false; } }

        /// <summary>Ask the host for this key (again: a holder's ask renews it). The answer comes to Answer().</summary>
        private static MyAsk Ask(byte kind, string key, string name)
        {
            float now = Time.realtimeSinceStartup;
            if (!_asks.TryGetValue(key, out var a)) { a = new MyAsk { Kind = kind, Key = key, Name = name, Since = now }; _asks[key] = a; }
            // the game may ask again every frame while a button is held: once a second is plenty (a renewal is every 8 s)
            if (now - a.SentAt < 1f) return a;
            a.SentAt = now;
            if (Net.Mode == NetMode.Host) HostAsk(Net.LocalId, kind, key);
            else if (Net.IsConnected)
            {
                var w = Net.Begin(Msg.InteractClaim); w.Put(OpAsk); w.Put(kind); w.Put(key); w.Put(Net.LocalId);
                Net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            return a;
        }

        private static void Release(string key)
        {
            if (!_asks.TryGetValue(key, out var a)) return;
            _asks.Remove(key);
            if (Net.Mode == NetMode.Host) HostRelease(Net.LocalId, key);
            else if (Net.IsConnected)
            {
                var w = Net.Begin(Msg.InteractClaim); w.Put(OpRelease); w.Put(a.Kind); w.Put(key); w.Put(Net.LocalId);
                Net.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        private static void ReleaseAllMine() { foreach (var k in new List<string>(_asks.Keys)) Release(k); }

        private static void OnClaim(byte from, NetDataReader r)
        {
            byte op = r.GetByte(), kind = r.GetByte(); string key = r.GetString(); byte holder = r.GetByte();
            if (Net.Mode == NetMode.Host)
            {
                // a client asks or gives back for itself only (from = its real id)
                if (op == OpAsk) HostAsk(from, kind, key);
                else if (op == OpRelease) HostRelease(from, key);
                return;
            }
            if (op == OpNotice) Known(key, holder);
            else if (op == OpAnswer) Answer(key, holder);
        }

        // ---------------- host ----------------
        private static void HostAsk(byte asker, byte kind, string key)
        {
            float now = Time.realtimeSinceStartup;
            _claims.TryGetValue(key, out var c);
            bool free = c == null || c.Holder == asker || c.Until < now || !Present(c.Holder);
            if (free)
            {
                bool news = c == null || c.Holder != asker || c.Until < now;
                _claims[key] = new Claim { Holder = asker, Kind = kind, Until = now + ClaimLife };
                if (news) Notice(key, kind, asker);
            }
            byte holder = _claims[key].Holder;
            if (asker == Net.LocalId) { Answer(key, holder); return; }
            var w = Net.Begin(Msg.InteractClaim); w.Put(OpAnswer); w.Put(kind); w.Put(key); w.Put(holder);
            Net.SendTo(asker, w, DeliveryMethod.ReliableOrdered);
        }

        private static void HostRelease(byte who, string key)
        {
            if (!_claims.TryGetValue(key, out var c) || c.Holder != who) return;
            _claims.Remove(key);
            Notice(key, c.Kind, Nobody);
        }

        /// <summary>Host: tell every game who holds the key now (Nobody = free).</summary>
        private static void Notice(string key, byte kind, byte holder)
        {
            Known(key, holder);
            var w = Net.Begin(Msg.InteractClaim); w.Put(OpNotice); w.Put(kind); w.Put(key); w.Put(holder);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Host: a player who comes (or arrives in a scene) learns every claim at once.</summary>
        private static void SendClaimsTo(byte id)
        {
            if (Net.Mode != NetMode.Host || _claims.Count == 0) return;
            foreach (var kv in _claims)
            {
                var w = Net.Begin(Msg.InteractClaim); w.Put(OpNotice); w.Put(kv.Value.Kind); w.Put(kv.Key); w.Put(kv.Value.Holder);
                Net.SendTo(id, w, DeliveryMethod.ReliableOrdered);
            }
        }

        private static void DropClaimsOf(byte id)
        {
            foreach (var kv in new List<KeyValuePair<string, Claim>>(_claims))
                if (kv.Value.Holder == id) { _claims.Remove(kv.Key); Notice(kv.Key, kv.Value.Kind, Nobody); }
        }

        /// <summary>Host, once a second: claims nobody renewed (a game that froze or forgot) end by themselves.</summary>
        private static void ClaimTick(float now)
        {
            if (now < _nextClaimTick || _claims.Count == 0) return;
            _nextClaimTick = now + 1f;
            foreach (var kv in new List<KeyValuePair<string, Claim>>(_claims))
            {
                if (kv.Value.Until >= now && Present(kv.Value.Holder)) continue;
                _claims.Remove(kv.Key);
                Notice(kv.Key, kv.Value.Kind, Nobody);
                CoopMod.Log($"Interact: claim {kv.Key} of {NameOf(kv.Value.Holder)} ended by itself (not renewed or left)");
            }
        }

        // ---------------- every game ----------------
        private static void Known(string key, byte holder)
        {
            if (holder == Nobody)
            {
                _known.Remove(key);
                // refused earlier, free now: the next try asks afresh
                if (_asks.TryGetValue(key, out var a) && a.State == 2) _asks.Remove(key);
            }
            else _known[key] = holder;
        }

        private static void Answer(string key, byte holder)
        {
            if (holder != Nobody) _known[key] = holder;
            if (!_asks.TryGetValue(key, out var a))
            {
                // granted something we no longer want (cancelled before the answer came): give it back at once
                if (holder == Net.LocalId && Net.Mode != NetMode.Host && Net.IsConnected)
                {
                    var w = Net.Begin(Msg.InteractClaim); w.Put(OpRelease); w.Put((byte)0); w.Put(key); w.Put(Net.LocalId);
                    Net.Send(w, DeliveryMethod.ReliableOrdered);
                }
                return;
            }
            a.Holder = holder;
            if (holder == Net.LocalId) { a.State = 1; return; }
            a.State = 2;
            Denied++;
            Note(a.Kind, $"claim on {KindName(a.Kind)} {a.Name} refused: {NameOf(holder)} was first");
            if (a.Kind == KContainer) RefusedSearch(a);
            else if (a.Kind == KLift) LiftHud(holder, true);
        }

        /// <summary>Our search of a container was refused by the host (someone asked first): stop it while it runs.</summary>
        private static void RefusedSearch(MyAsk a)
        {
            bool inspected = false, searching = false;
            try { if (a.C != null) { inspected = a.C.m_Inspected; searching = a.C.m_SearchInProgress; } } catch { }
            try { if (a.Ci != null && a.Ci.m_IsHoldActive) searching = true; } catch { }
            if (searching && !a.Cancelled)
            {
                a.Cancelled = true;
                try { a.Ci?.CancelHold(); } catch (Exception e) { Oops("cancelling a search", e); }
                CoopMod.Hud(L.T($"{NameOf(a.Holder)} burayı senden önce aramaya başladı, biraz bekle", $"{NameOf(a.Holder)} started searching this before you, wait a moment"));
            }
            else if (inspected && !a.SaidLate)
            {
                // the search was over before the answer came (a very slow connection): both searched it
                a.SaidLate = true; LateDenied++;
                CoopMod.Log($"Interact: WARNING the search of {a.Name} finished here before the host's answer; {NameOf(a.Holder)} searched it too (its loot may exist twice)");
            }
        }

        /// <summary>Our own asks, four times a second: give a container back when its search is over or was dropped.</summary>
        private static void MyClaimsTick(float now)
        {
            if (now < _nextMyClaims || _asks.Count == 0) return;
            _nextMyClaims = now + 0.25f;
            List<string> done = null;
            foreach (var kv in _asks)
            {
                var a = kv.Value;
                if (a.Kind == KContainer)
                {
                    bool inspected = false, searching = false, gone = false;
                    try { if (a.C == null) gone = true; else { inspected = a.C.m_Inspected; searching = a.C.m_SearchInProgress; } } catch { gone = true; }
                    try { if (a.Ci != null && a.Ci.m_IsHoldActive) searching = true; } catch { }
                    if (!inspected && now < a.HoldUntil) searching = true;
                    if (a.State == 2)
                    {
                        if (searching && !a.Cancelled) RefusedSearch(a);
                        if (now - a.Since > 3f) (done ??= new List<string>()).Add(kv.Key);
                        continue;
                    }
                    if (a.State == 0 && now - a.Since > 5f && !a.SaidSlow) { a.SaidSlow = true; CoopMod.Log($"Interact: no answer from the host about {a.Name} after 5 s (the search goes on)"); }
                    if (gone) { (done ??= new List<string>()).Add(kv.Key); continue; }
                    if (inspected)
                    {
                        // keep it a little longer: the item sync shares the search's result about a second after it
                        // (same ordered channel as our release, so friends have the result before the claim ends)
                        if (a.DoneAt <= 0f) a.DoneAt = now;
                        else if (now - a.DoneAt > 2.5f) (done ??= new List<string>()).Add(kv.Key);
                    }
                    else if (!searching && now - a.Since > 1.5f) (done ??= new List<string>()).Add(kv.Key); // dropped, or never began
                    else if (now - a.Since > 40f) (done ??= new List<string>()).Add(kv.Key);
                }
                else if (a.Kind == KLift)
                {
                    // the lift's ride is followed by LiftTick; an ask that no ride followed is given back
                    bool riding = _lift != null && _liftClaimKey == a.Key;
                    if (!riding && now - a.Since > 4f) (done ??= new List<string>()).Add(kv.Key);
                }
                else if (now - a.Since > 30f) (done ??= new List<string>()).Add(kv.Key);
            }
            if (done != null) foreach (var k in done) Release(k);
        }
    }
}
