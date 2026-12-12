using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    internal static partial class InteractSync
    {
        // =====================================================================================================
        // hooks: applied by hand, one by one, each may fail alone (a missing method on one game version only
        // switches that part off). Every body starts with the cheap _on check: in single player nothing runs.
        // =====================================================================================================
        private static readonly List<(string What, bool Ok)> _hooks = new();

        private static void ApplyPatches(HarmonyLib.Harmony h)
        {
            if (h == null) { CoopMod.Log("Interact: no Harmony instance, nothing hooked"); return; }
            void Hook(string what, Type type, string method, Type[] args, string prefix = null, string postfix = null)
            {
                bool ok = false;
                try
                {
                    var m = AccessTools.Method(type, method, args);
                    if (m == null) throw new MissingMethodException("this game version has no such method");
                    var t = typeof(InteractPatches);
                    HookGuard.Patch(h, m, prefix: prefix != null ? new HarmonyMethod(t, prefix) : null, postfix: postfix != null ? new HarmonyMethod(t, postfix) : null);
                    ok = true;
                }
                catch (Exception e) { CoopMod.Log($"Interact: could not hook {what} ({e.Message}); that part is off"); }
                _hooks.Add((what, ok));
            }
            var none = Type.EmptyTypes;
            // doors and the like: both overloads (one may call the other; the outbox keeps one change per object)
            Hook("OpenClose.Open", typeof(OpenClose), nameof(OpenClose.Open), new[] { typeof(bool) }, postfix: nameof(InteractPatches.DoorOpen1));
            Hook("OpenClose.Open(link)", typeof(OpenClose), nameof(OpenClose.Open), new[] { typeof(bool), typeof(bool) }, postfix: nameof(InteractPatches.DoorOpen2));
            Hook("OpenClose.Close", typeof(OpenClose), nameof(OpenClose.Close), new[] { typeof(bool) }, postfix: nameof(InteractPatches.DoorClose1));
            Hook("OpenClose.Close(link)", typeof(OpenClose), nameof(OpenClose.Close), new[] { typeof(bool), typeof(bool) }, postfix: nameof(InteractPatches.DoorClose2));
            // the first search of a container: asked of the host before it starts, refused when someone else has it
            Hook("ContainerInteraction.PerformInteraction", typeof(ContainerInteraction), nameof(ContainerInteraction.PerformInteraction), none, prefix: nameof(InteractPatches.ContainerPerform));
            Hook("ContainerInteraction.PerformHold", typeof(ContainerInteraction), nameof(ContainerInteraction.PerformHold), none, prefix: nameof(InteractPatches.ContainerHold));
            // safes
            Hook("SafeCracking.HandleOnDoneSafeCracking", typeof(SafeCracking), nameof(SafeCracking.HandleOnDoneSafeCracking), new[] { typeof(bool) }, postfix: nameof(InteractPatches.SafeDone));
            Hook("SafeCracking.UnlockSafe", typeof(SafeCracking), nameof(SafeCracking.UnlockSafe), none, postfix: nameof(InteractPatches.SafeDone));
            // switch boxes, scripted object states, steam valves
            Hook("SwitchBox.TurnOn", typeof(SwitchBox), nameof(SwitchBox.TurnOn), none, postfix: nameof(InteractPatches.SwitchChanged));
            Hook("SwitchBox.TurnOff", typeof(SwitchBox), nameof(SwitchBox.TurnOff), none, postfix: nameof(InteractPatches.SwitchChanged));
            Hook("SwitchBox.SetState", typeof(SwitchBox), nameof(SwitchBox.SetState), new[] { typeof(SwitchToggleState) }, postfix: nameof(InteractPatches.SwitchChanged));
            Hook("ActiveSwitch.SetActiveStateIndex", typeof(ActiveSwitch), nameof(ActiveSwitch.SetActiveStateIndex), new[] { typeof(int) }, postfix: nameof(InteractPatches.ActiveSwitchChanged));
            Hook("SteamPipeValve.OnOpenValveComplete", typeof(SteamPipeValve), nameof(SteamPipeValve.OnOpenValveComplete), none, postfix: nameof(InteractPatches.ValveChanged));
            Hook("SteamPipeValve.OnCloseValveComplete", typeof(SteamPipeValve), nameof(SteamPipeValve.OnCloseValveComplete), none, postfix: nameof(InteractPatches.ValveChanged));
            Hook("SteamPipeValve.SetPipeOpenState", typeof(SteamPipeValve), nameof(SteamPipeValve.SetPipeOpenState), new[] { typeof(bool) }, postfix: nameof(InteractPatches.ValveChanged));
            // the mine lift: one rider
            Hook("Elevator.PerformInteraction", typeof(Elevator), nameof(Elevator.PerformInteraction), none, prefix: nameof(InteractPatches.LiftPerform));
            Hook("Elevator.CanInteract", typeof(Elevator), nameof(Elevator.CanInteract), none, postfix: nameof(InteractPatches.LiftCanInteract));
            Hook("Elevator.EnterPlayer", typeof(Elevator), nameof(Elevator.EnterPlayer), none, postfix: nameof(InteractPatches.LiftEnter));
            Hook("Elevator.ExitPlayer", typeof(Elevator), nameof(Elevator.ExitPlayer), none, postfix: nameof(InteractPatches.LiftExit));
            // beds in use
            Hook("Panel_Rest.StartRest", typeof(Panel_Rest), nameof(Panel_Rest.StartRest), new[] { typeof(Bed) }, postfix: nameof(InteractPatches.RestOpened));
            Hook("Panel_Rest.OnRest", typeof(Panel_Rest), nameof(Panel_Rest.OnRest), none, prefix: nameof(InteractPatches.RestSleep));
            Hook("Panel_Rest.OnFullRest", typeof(Panel_Rest), nameof(Panel_Rest.OnFullRest), none, prefix: nameof(InteractPatches.RestSleep));
            // cars: the friends hear the door
            Hook("PlayerInVehicle.EnterVehicle", typeof(PlayerInVehicle), nameof(PlayerInVehicle.EnterVehicle), new[] { typeof(VehicleDoor) }, postfix: nameof(InteractPatches.CarEnter));
            Hook("PlayerInVehicle.ExitVehicle", typeof(PlayerInVehicle), nameof(PlayerInVehicle.ExitVehicle), new[] { typeof(VehicleDoor) }, postfix: nameof(InteractPatches.CarExit));
        }

        // =====================================================================================================
        // local changes: the hooks only note the object; the tick sends it (one message per object per frame,
        // never from inside the game's own call), and only when its state differs from the last one known
        // =====================================================================================================
        // a door: what the hook was asked to do (open/close) and when; the tick sends once the door says so (see SendOutbox)
        private static readonly Dictionary<IntPtr, (OpenClose Door, bool Open, float At)> _doorOut = new();
        private static readonly Dictionary<IntPtr, SwitchBox> _switchOut = new();
        private static readonly Dictionary<IntPtr, ActiveSwitch> _aswitchOut = new();
        private static readonly Dictionary<IntPtr, SteamPipeValve> _valveOut = new();
        private static readonly Dictionary<IntPtr, SafeCracking> _safeOut = new();
        /// <summary>The state last sent or applied per object: a game calling Open on an open door (or every frame) sends nothing.</summary>
        private static readonly Dictionary<IntPtr, int> _lastValue = new();
        // a game script and a friend fighting over one object would send back and forth for ever: such an object is left alone
        private static readonly Dictionary<IntPtr, (int N, float Since)> _flips = new();
        private static readonly HashSet<IntPtr> _blocked = new();

        internal static void DoorChanged(OpenClose oc, bool open, bool fromLink)
        {
            // a linked door (the other half of a double door) follows its partner in every game by itself
            if (!_on || Applying || fromLink || !_ready || oc == null) return;
            try { _doorOut[oc.Pointer] = (oc, open, Time.realtimeSinceStartup); } catch { }
        }

        internal static void SwitchChanged(SwitchBox sb) { if (!_on || Applying || !_ready || sb == null) return; try { _switchOut[sb.Pointer] = sb; } catch { } }
        internal static void AswitchChanged(ActiveSwitch a) { if (!_on || Applying || !_ready || a == null) return; try { _aswitchOut[a.Pointer] = a; } catch { } }
        internal static void ValveChanged(SteamPipeValve v) { if (!_on || Applying || !_ready || v == null) return; try { _valveOut[v.Pointer] = v; } catch { } }
        internal static void SafeChanged(SafeCracking sc) { if (!_on || Applying || !_ready || sc == null) return; try { if (sc.m_Cracked) _safeOut[sc.Pointer] = sc; } catch { } }

        /// <summary>Should this local change go out? (it is new, and the object is not caught in a tug of war).</summary>
        private static bool Worth(IntPtr ptr, int value, byte kind)
        {
            if (_lastValue.TryGetValue(ptr, out var last) && last == value) return false;
            _lastValue[ptr] = value;
            if (_blocked.Contains(ptr)) return false;
            float now = Time.realtimeSinceStartup;
            if (!_flips.TryGetValue(ptr, out var f) || now - f.Since > 30f) f = (0, now);
            f.N++;
            _flips[ptr] = f;
            if (f.N > 16)
            {
                _blocked.Add(ptr);
                CoopMod.Log($"Interact: a {KindName(kind)} changed {f.N} times in 30 s (a game script and a friend fighting over it?): it is no longer shared until the next scene");
                return false;
            }
            return true;
        }

        private static void SendOutbox()
        {
            // the safe first: cracking it opens its door, and a friend's game must know it is cracked before the door opens
            if (_safeOut.Count > 0)
            {
                foreach (var sc in _safeOut.Values)
                {
                    try
                    {
                        if (sc == null || !sc.m_Cracked || !Worth(sc.Pointer, 1, KSafe)) continue;
                        SendBlob(KSafe, sc.gameObject, sc.transform.position, sc.Serialize(), SafeGuid(sc));
                    }
                    catch (Exception e) { Oops("sending a safe", e); }
                }
                _safeOut.Clear();
            }
            if (_doorOut.Count > 0)
            {
                // what the door says is sent, not what it was asked: a locked door that did not open sends nothing new.
                // A door that only says "open" once its swing is over is waited for (2 s at most, then its word is final)
                float now = Time.realtimeSinceStartup;
                List<IntPtr> done = null;
                foreach (var kv in _doorOut)
                {
                    var (oc, wanted, at) = kv.Value;
                    try
                    {
                        if (oc == null) { (done ??= new List<IntPtr>()).Add(kv.Key); continue; }
                        bool isOpen = oc.IsOpen();
                        if (isOpen != wanted && now - at < 2f) continue;
                        (done ??= new List<IntPtr>()).Add(kv.Key);
                        int v = isOpen ? 1 : 0;
                        if (!Worth(oc.Pointer, v, KDoor)) continue;
                        SendState(KDoor, oc.gameObject, oc.transform.position, v);
                    }
                    catch (Exception e) { (done ??= new List<IntPtr>()).Add(kv.Key); Oops("sending a door", e); }
                }
                if (done != null) foreach (var k in done) _doorOut.Remove(k);
            }
            if (_switchOut.Count > 0)
            {
                foreach (var sb in _switchOut.Values)
                {
                    try
                    {
                        if (sb == null) continue;
                        int v = sb.m_SwitchToggleState == SwitchToggleState.On ? 1 : 0;
                        if (!Worth(sb.Pointer, v, KSwitch)) continue;
                        SendState(KSwitch, sb.gameObject, sb.transform.position, v);
                    }
                    catch (Exception e) { Oops("sending a switch box", e); }
                }
                _switchOut.Clear();
            }
            if (_aswitchOut.Count > 0)
            {
                foreach (var a in _aswitchOut.Values)
                {
                    try
                    {
                        if (a == null) continue;
                        int v = a.m_ActiveStateIndex;
                        if (!Worth(a.Pointer, v, KActiveSwitch)) continue;
                        string g = a.m_Guid;
                        SendState(KActiveSwitch, a.gameObject, a.transform.position, v, string.IsNullOrEmpty(g) ? null : "as:" + g);
                    }
                    catch (Exception e) { Oops("sending an active switch", e); }
                }
                _aswitchOut.Clear();
            }
            if (_valveOut.Count > 0)
            {
                foreach (var vl in _valveOut.Values)
                {
                    try
                    {
                        if (vl == null) continue;
                        int v = vl.m_IsOpen ? 1 : 0;
                        if (!Worth(vl.Pointer, v, KValve)) continue;
                        string g = vl.m_Guid;
                        SendState(KValve, vl.gameObject, vl.transform.position, v, string.IsNullOrEmpty(g) ? null : "vl:" + g);
                    }
                    catch (Exception e) { Oops("sending a valve", e); }
                }
                _valveOut.Clear();
            }
        }

        // =====================================================================================================
        // applying a friend's change (Applying is set by Apply): the game's own calls, so its animation and sound play
        // =====================================================================================================
        private static void ApplyDoor(Change c)
        {
            var oc = Find<OpenClose>(KDoor, c, 0.5f);
            if (oc == null) { Result(c, "", false, false); return; }
            bool want = c.Value != 0;
            _lastValue[oc.Pointer] = c.Value;
            if (oc.IsOpen() == want) { Result(c, want ? "open" : "closed", true, false); return; }
            bool locked = false; try { locked = oc.IsLocked(); } catch { }
            if (want) oc.Open(false); else oc.Close(false);
            Result(c, want ? "opened" : "closed", true, true, locked ? "(it is locked here: the lock is wp4's)" : "");
        }

        private static string SafeGuid(SafeCracking sc)
        {
            string g = GuidOf(sc.gameObject);
            try { if (g == null && sc.m_OpenClose != null) g = GuidOf(sc.m_OpenClose.gameObject); } catch { }
            try { if (g == null) { var ct = sc.GetComponentInParent<Container>(); if (ct != null) g = GuidOf(ct.gameObject); } } catch { }
            return g;
        }

        private static SafeCracking FindSafe(Change c)
        {
            var go = ByGuid(c.Guid);
            if (go != null)
            {
                try
                {
                    var sc = go.GetComponent<SafeCracking>();
                    if (sc != null) return sc;
                    var oc = go.GetComponent<OpenClose>(); if (oc != null && oc.m_Safe != null) return oc.m_Safe;
                    var ct = go.GetComponent<Container>(); if (ct != null && ct.m_Safe != null) return ct.m_Safe;
                }
                catch { }
            }
            return Nearest<SafeCracking>(KSafe, c.Pos, c.Name, 0.6f);
        }

        private static void ApplySafe(Change c)
        {
            var sc = FindSafe(c);
            if (sc == null) { Result(c, "", false, false); return; }
            _lastValue[sc.Pointer] = 1;
            if (sc.m_Cracked) { Result(c, "cracked", true, false); return; }
            // the safe's own saved text (cracked = true): nothing of the player's cracking (screen, sounds) runs here
            try { sc.Deserialize(c.Text); } catch (Exception e) { Oops("safe Deserialize", e); }
            if (!sc.m_Cracked) sc.m_Cracked = true;
            Result(c, "cracked", true, true);
        }

        /// <summary>
        /// Unlocks one lock of a keypad a friend opened. The lock belongs to wp4 (forced locks): this module calls nothing
        /// on Lock but IsLocked(), so the lead connects this to wp4's lock apply at integration, e.g.
        /// <c>InteractSync.KeypadUnlock = l => l.SetLockState(LockState.Unlocked);</c> under wp4's own applying flag.
        /// Null = keypads are only reported (the log says so once).
        /// </summary>
        internal static Action<Lock> KeypadUnlock = null;
        private static readonly Dictionary<IntPtr, bool> _keypadLocked = new();
        private static float _nextKeypad;
        internal static int KeypadWaiting;

        /// <summary>Keypads near the player, twice a second: one that was locked and is open now was opened here.</summary>
        private static void KeypadTick(float now)
        {
            if (now < _nextKeypad || Off(KKeypad)) return;
            _nextKeypad = now + 0.5f;
            var list = ListOf(KKeypad);
            if (list.Count == 0) return;
            var me = MyPos();
            foreach (var comp in list)
            {
                try
                {
                    var kp = comp.TryCast<Keypad>();
                    if (kp == null) continue;
                    var p = kp.transform.position;
                    if ((p - me).sqrMagnitude > 64f) continue; // 8 m: only the player's own hands open one
                    bool locked = kp.IsLocked();
                    if (_keypadLocked.TryGetValue(kp.Pointer, out var was) && was && !locked && Worth(kp.Pointer, 0, KKeypad))
                        SendState(KKeypad, kp.gameObject, p, 0);
                    _keypadLocked[kp.Pointer] = locked;
                }
                catch { }
            }
        }

        private static void ApplyKeypad(Change c)
        {
            var kp = Find<Keypad>(KKeypad, c, 0.5f);
            if (kp == null) { Result(c, "", false, false); return; }
            _lastValue[kp.Pointer] = 0;
            if (!kp.IsLocked()) { _keypadLocked[kp.Pointer] = false; Result(c, "unlocked", true, false); return; }
            if (KeypadUnlock == null)
            {
                KeypadWaiting++;
                if (_said.Add("keypad wait")) CoopMod.Log("Interact: a friend opened a keypad; unlocking its locks here waits for the lead to connect InteractSync.KeypadUnlock to wp4's lock call (said once)");
                Result(c, "opened by the friend, still locked here", true, false);
                return;
            }
            int n = 0;
            var locks = kp.m_AttachedLocks;
            for (int i = 0; locks != null && i < locks.Length; i++)
            {
                var l = locks[i];
                try { if (l != null && l.IsLocked()) { KeypadUnlock(l); n++; } } catch (Exception e) { Oops("keypad lock", e); }
            }
            bool open = !kp.IsLocked();
            _keypadLocked[kp.Pointer] = !open;
            Result(c, open ? "unlocked" : "still locked", true, open, $"({n} lock(s))");
        }

        private static void ApplySwitch(Change c)
        {
            var sb = Find<SwitchBox>(KSwitch, c, 0.5f);
            if (sb == null) { Result(c, "", false, false); return; }
            bool on = c.Value != 0;
            _lastValue[sb.Pointer] = c.Value;
            bool isOn = sb.m_SwitchToggleState == SwitchToggleState.On;
            if (isOn == on) { Result(c, on ? "on" : "off", true, false); return; }
            // the lever and the hum as when a player pulls it; if the game will not (no power here), the state itself
            try { if (on) sb.TurnOn(); else sb.TurnOff(); } catch (Exception e) { Oops("switch box turn", e); }
            if ((sb.m_SwitchToggleState == SwitchToggleState.On) != on) sb.SetState(on ? SwitchToggleState.On : SwitchToggleState.Off);
            Result(c, on ? "switched on" : "switched off", true, true);
        }

        private static void ApplyActiveSwitch(Change c)
        {
            ActiveSwitch a = null;
            if (c.Guid != null && c.Guid.StartsWith("as:")) { try { a = ActiveSwitch.FindActiveSwitchByGuid(c.Guid.Substring(3)); } catch { } }
            a ??= Find<ActiveSwitch>(KActiveSwitch, c, 0.5f);
            if (a == null) { Result(c, "", false, false); return; }
            if (_blocked.Contains(a.Pointer)) { Result(c, "left alone (tug of war)", true, false); return; }
            _lastValue[a.Pointer] = c.Value;
            if (a.m_ActiveStateIndex == c.Value) { Result(c, "state " + c.Value, true, false); return; }
            a.SetActiveStateIndex(c.Value);
            Result(c, "set to state " + c.Value, true, true);
        }

        private static SteamPipeValve FindValve(Change c)
        {
            if (c.Guid != null && c.Guid.StartsWith("vl:"))
            {
                string g = c.Guid.Substring(3);
                foreach (var comp in ListOf(KValve))
                {
                    try { var v = comp.TryCast<SteamPipeValve>(); if (v != null && v.m_Guid == g) return v; } catch { }
                }
            }
            return Find<SteamPipeValve>(KValve, c, 0.5f);
        }

        private static void ApplyValve(Change c)
        {
            var v = FindValve(c);
            if (v == null) { Result(c, "", false, false); return; }
            bool open = c.Value != 0;
            _lastValue[v.Pointer] = c.Value;
            if (v.m_IsOpen == open) { Result(c, open ? "open" : "closed", true, false); return; }
            // not InteractOpenValve: that plays the player's own hands turning it
            v.m_IsOpen = open;
            try { v.SetValvePosition(); } catch (Exception e) { Oops("valve position", e); }
            try { v.SetPipeOpenState(false); } catch (Exception e) { Oops("valve steam", e); }
            Result(c, open ? "opened" : "closed", true, true);
        }

        // =====================================================================================================
        // containers: the first search is claimed; a friend's open or searched container is shown open here
        // =====================================================================================================
        private static string ContKey(Container c)
        {
            var g = GuidOf(c.gameObject);
            return !string.IsNullOrEmpty(g) ? g : PosKey(c.transform.position);
        }

        /// <summary>
        /// The local player wants to use a container (hooks on the interaction). Answers false to refuse: a friend is
        /// making its loot right now. An unsearched one is asked of the host; the search goes on meanwhile and is
        /// stopped if the host says someone else asked first.
        /// </summary>
        internal static bool ContainerUse(ContainerInteraction ci, bool ask)
        {
            // not waiting for the scene to settle: a player who has just come in must not search unclaimed either
            if (!_on || Applying || ci == null || Off(KContainer)) return true;
            try
            {
                var c = ci.m_Container;
                if (c == null || c.m_Inspected) return true; // searched already: nothing is made, the item sync shares the rest
                try { if (c.IsLocked() || c.IsSafeLocked() || c.CanNeverBeOpened()) return true; } catch { }
                string key = ClaimKey(ContKey(c));
                byte holder = HolderOf(key);
                if (_asks.TryGetValue(key, out var mine) && mine.State == 2 && Present(mine.Holder)) holder = mine.Holder;
                if (holder != Nobody && holder != Net.LocalId)
                {
                    // the game may ask every frame while the button is held: one line on screen (and in the log) per 3 s
                    float now = Time.realtimeSinceStartup;
                    if (now >= _nextDenyHud)
                    {
                        _nextDenyHud = now + 3f; Denied++;
                        CoopMod.Hud(L.T($"{NameOf(holder)} şu an burayı arıyor, biraz bekle", $"{NameOf(holder)} is searching this right now, wait a moment"));
                        Note(KContainer, $"search of {NameOfGo(c.gameObject)} refused here: {NameOf(holder)} is searching it");
                    }
                    return false;
                }
                if (ask)
                {
                    var a = Ask(KContainer, key, NameOfGo(c.gameObject));
                    a.C = c; a.Ci = ci;
                    _searching = c;
                }
            }
            catch (Exception e) { Oops("container use", e); }
            return true;
        }
        private static float _nextDenyHud;

        // what the local player has open (1) or is searching (2), as last told to the friends
        private static Container _shownC; private static int _shownState;
        private static string _shownGuid, _shownName; private static Vector3 _shownPos;
        private static Container _searching;
        private static Panel_Container _contPanel;
        private static float _nextCont, _nextContPanel, _nextScan, _nextReconcile;

        private static void ContainerTick(float now)
        {
            if (now < _nextCont) return;
            _nextCont = now + 0.2f;
            if (!Off(KContainer))
            {
                Container cur = null; int st = 0;
                if (_contPanel == null && now >= _nextContPanel) { _nextContPanel = now + 2f; try { _contPanel = InterfaceManager.GetPanel<Panel_Container>(); } catch { } }
                try { if (_contPanel != null && _contPanel.IsEnabled() && _contPanel.m_Container != null) { cur = _contPanel.m_Container; st = 1; } } catch { _contPanel = null; }
                if (cur == null) { var s = SearchingNow(now); if (s != null) { cur = s; st = 2; } }
                bool same = false;
                try { same = cur != null && _shownC != null && cur.Pointer == _shownC.Pointer; } catch { }
                if (!same || st != _shownState)
                {
                    if (_shownC != null && _shownState != 0 && !same) SendStateRaw(KContainer, _shownGuid, _shownName, _shownPos, 0);
                    _shownC = cur; _shownState = st;
                    if (cur != null)
                    {
                        try { _shownGuid = GuidOf(cur.gameObject); _shownName = NameOfGo(cur.gameObject); _shownPos = cur.transform.position; } catch { }
                        SendStateRaw(KContainer, _shownGuid, _shownName, _shownPos, st);
                    }
                }
            }
            if (now >= _nextReconcile) { _nextReconcile = now + 0.5f; ReconcileVisuals(now); }
        }

        /// <summary>The container the local player is searching right now (from the hook, else seen within 4 m).</summary>
        private static Container SearchingNow(float now)
        {
            try { if (_searching != null && _searching.m_SearchInProgress && !_searching.m_Inspected) return _searching; } catch { }
            _searching = null;
            if (now < _nextScan) return null;
            _nextScan = now + 0.5f;
            var me = MyPos();
            foreach (var comp in ListOf(KContainer))
            {
                try
                {
                    var c = comp.TryCast<Container>();
                    if (c == null || !c.m_SearchInProgress || c.m_Inspected) continue;
                    if ((c.transform.position - me).sqrMagnitude > 16f) continue;
                    _searching = c;
                    // a search the hooks did not see (another way in): claimed now, stopped if someone else was first
                    string key = ClaimKey(ContKey(c));
                    if (!_asks.ContainsKey(key))
                    {
                        byte holder = HolderOf(key);
                        var a = Ask(KContainer, key, NameOfGo(c.gameObject));
                        a.C = c; try { a.Ci = c.GetComponent<ContainerInteraction>(); } catch { }
                        if (holder != Nobody && holder != Net.LocalId) { a.State = 2; a.Holder = holder; RefusedSearch(a); }
                    }
                    return c;
                }
                catch { }
            }
            return null;
        }

        private static void SendStateRaw(byte kind, string guid, string name, Vector3 pos, int value)
        {
            if (Off(kind) || _mod == null || !Net.IsConnected) return;
            var w = Net.Begin(Msg.InteractState);
            w.Put(_scene ?? ""); w.Put(Net.LocalId); w.Put(kind); w.Put(guid ?? ""); w.Put(pos.x); w.Put(pos.y); w.Put(pos.z); w.Put(name ?? ""); w.Put(value);
            Net.Send(w, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Sent[kind]++;
            Note(kind, $"sent {KindName(kind)} {name} = {value}");
        }

        private static void ContainerSceneLeft()
        {
            if (_shownC != null && _shownState != 0) SendStateRaw(KContainer, _shownGuid, _shownName, _shownPos, 0);
            _shownC = null; _shownState = 0; _searching = null; _contPanel = null;
        }

        private static void ResendMyContainer()
        {
            if (_shownC != null && _shownState != 0) SendStateRaw(KContainer, _shownGuid, _shownName, _shownPos, _shownState);
        }

        // ---- a friend's container ----
        private sealed class RemoteUse { public string Scene, Guid, Name; public Vector3 Pos; public int State; public float At; public uint SearchSound; }
        private static readonly Dictionary<byte, RemoteUse> _remoteCont = new();
        private sealed class Visual { public Container C; public bool? Open; public float NotFoundUntil; public bool Missing; }
        private static readonly Dictionary<string, Visual> _visual = new();

        private static string VisKey(string scene, string guid, Vector3 pos) => scene + "|" + (string.IsNullOrEmpty(guid) ? PosKey(pos) : guid);

        private static void RemoteContainer(Change c)
        {
            _remoteCont.TryGetValue(c.Actor, out var old);
            bool same = old != null && old.Scene == c.Scene && VisKey(old.Scene, old.Guid, old.Pos) == VisKey(c.Scene, c.Guid, c.Pos);
            int was = same ? old.State : 0;
            if (old != null && !same && old.State != 0) EndRemoteUse(c.Actor, old); // they moved on to another one
            if (c.Value == 0) { if (same) EndRemoteUse(c.Actor, old); _remoteCont.Remove(c.Actor); return; }
            var u = same ? old : new RemoteUse { Scene = c.Scene, Guid = c.Guid, Name = c.Name, Pos = c.Pos };
            u.State = c.Value; u.At = Time.realtimeSinceStartup;
            _remoteCont[c.Actor] = u;
            if (c.Scene != _scene || !_ready) return;
            _nextReconcile = 0f; // shown open on the next tick, not up to half a second later
            var ct = VisualOf(u)?.C;
            if (ct == null) return;
            string sound = null;
            try
            {
                if (was == 0) sound = ct.m_OpenAudio;
                if (u.State == 2 && was != 2 && u.SearchSound == 0)
                {
                    string search = ct.m_SearchAudio;
                    if (!string.IsNullOrEmpty(search)) u.SearchSound = GameSound.PlayAt("ix:search:" + c.Actor, search, ct.transform.position);
                }
                else if (u.State != 2 && u.SearchSound != 0) { GameSound.Stop(u.SearchSound); u.SearchSound = 0; }
                if (!string.IsNullOrEmpty(sound)) GameSound.PlayAt("ix:cont:" + c.Actor, sound, ct.transform.position);
            }
            catch (Exception e) { Oops("container sound", e); }
            Applied[KContainer]++;
            Note(KContainer, $"{NameOf(c.Actor)} {(u.State == 2 ? "searches" : "has open")} {c.Name}");
        }

        /// <summary>A friend no longer uses that container: its search sound stops, its close sound plays (if it is here).</summary>
        private static void EndRemoteUse(byte actor, RemoteUse u)
        {
            try { if (u.SearchSound != 0) { GameSound.Stop(u.SearchSound); u.SearchSound = 0; } } catch { }
            _nextReconcile = 0f;
            if (u.Scene != _scene || !_ready) return;
            try
            {
                var ct = VisualOf(u)?.C;
                string sound = ct != null ? ct.m_CloseAudio : null;
                if (!string.IsNullOrEmpty(sound)) GameSound.PlayAt("ix:cont:" + actor, sound, ct.transform.position);
            }
            catch (Exception e) { Oops("container close sound", e); }
            u.State = 0;
        }

        private static void ForgetRemoteContainer(byte actor)
        {
            if (!_remoteCont.TryGetValue(actor, out var u)) return;
            EndRemoteUse(actor, u);
            _remoteCont.Remove(actor);
        }

        private static Visual VisualOf(RemoteUse u)
        {
            string key = VisKey(u.Scene, u.Guid, u.Pos);
            float now = Time.realtimeSinceStartup;
            if (!_visual.TryGetValue(key, out var v)) { v = new Visual(); _visual[key] = v; }
            bool alive = false;
            try { alive = v.C != null && v.C.gameObject != null; } catch { }
            if (!alive && now >= v.NotFoundUntil)
            {
                var c = new Change { Scene = u.Scene, Guid = u.Guid, Name = u.Name, Pos = u.Pos };
                v.C = Find<Container>(KContainer, c, 0.6f);
                if (v.C == null) { v.NotFoundUntil = now + 5f; if (!v.Missing) { v.Missing = true; NotFound[KContainer]++; Note(KContainer, $"container {u.Name} at {PosKey(u.Pos)} not found here"); } }
                v.Open = null;
            }
            return v;
        }

        /// <summary>
        /// Twice a second: every container a friend uses in this scene is shown open, every other one we opened is shown
        /// closed again. One the local player is using is left to the game (it animates it itself).
        /// </summary>
        private static void ReconcileVisuals(float now)
        {
            if (_remoteCont.Count == 0 && _visual.Count == 0) return;
            var want = new HashSet<string>();
            foreach (var kv in _remoteCont)
            {
                var u = kv.Value;
                if (u.State == 0 || u.Scene != _scene) continue;
                // a search sound that nobody stopped (a lost message): never longer than 20 s
                if (u.SearchSound != 0 && now - u.At > 20f) { try { GameSound.Stop(u.SearchSound); } catch { } u.SearchSound = 0; }
                string key = VisKey(u.Scene, u.Guid, u.Pos);
                want.Add(key);
                VisualOf(u);
            }
            List<string> done = null;
            foreach (var kv in _visual)
            {
                var v = kv.Value;
                if (v.C == null) { if (!want.Contains(kv.Key)) (done ??= new List<string>()).Add(kv.Key); continue; }
                bool local = false;
                try { local = _shownC != null && _shownC.Pointer == v.C.Pointer; } catch { }
                if (local) { v.Open = null; continue; }
                bool open = want.Contains(kv.Key);
                if (v.Open != open)
                {
                    string why = PlayTween(v.C, open);
                    v.Open = open;
                    if (why != null && !v.Missing) { v.Missing = true; Last = $"container {NameOfGo(v.C.gameObject)} cannot be shown open here: {why}"; }
                }
                if (!open && v.Open == false) (done ??= new List<string>()).Add(kv.Key);
            }
            if (done != null) foreach (var k in done) _visual.Remove(k);
        }

        // ---- a container's own lid/door animation (the game's iTween events named open/close) ----
        private sealed class Tweens { public List<iTweenEvent> Open = new(), Close = new(); public string Why; public string Names = ""; }
        private static readonly Dictionary<IntPtr, Tweens> _tweens = new();

        /// <summary>
        /// The container's open and close animations. Only "...To" animations are used: they end at a fixed place, so
        /// playing one twice (a friend's and the game's own) can never turn a door past where it belongs.
        /// </summary>
        private static Tweens TweensOf(Container c)
        {
            if (_tweens.TryGetValue(c.Pointer, out var t)) return t;
            t = new Tweens();
            _tweens[c.Pointer] = t;
            try
            {
                var anims = c.m_ObjectAnims;
                if (anims == null || anims.Length == 0) { t.Why = "no animation"; return t; }
                var evs = new List<iTweenEvent>();
                for (int i = 0; i < anims.Length; i++)
                {
                    var oa = anims[i];
                    if (oa == null) continue;
                    int before = evs.Count;
                    try { var arr = oa.m_Events; for (int j = 0; arr != null && j < arr.Length; j++) if (arr[j] != null) evs.Add(arr[j]); } catch { }
                    if (evs.Count == before && oa.m_Target != null) { try { foreach (var ev in oa.m_Target.GetComponents<iTweenEvent>()) if (ev != null) evs.Add(ev); } catch { } }
                }
                foreach (var ev in evs)
                {
                    string n = (ev.tweenName ?? "").ToLowerInvariant();
                    t.Names += n + "(" + ev.type + ") ";
                    if (n.Contains("open")) t.Open.Add(ev);
                    else if (n.Contains("close")) t.Close.Add(ev);
                }
                if (t.Open.Count == 0 || t.Close.Count == 0) { t.Why = "no open/close animation (" + t.Names.Trim() + ")"; return t; }
                foreach (var ev in t.Open) if (!Absolute(ev.type)) { t.Why = "its animation is relative (" + ev.type + ")"; return t; }
                foreach (var ev in t.Close) if (!Absolute(ev.type)) { t.Why = "its animation is relative (" + ev.type + ")"; return t; }
                // an animation that calls back into the game (oncomplete, onstart ...) might open the container's window or
                // move its state on here: only animations that just move something are played for a friend
                foreach (var ev in t.Open) { var cb = Callback(ev); if (cb != null) { t.Why = "its animation calls the game (" + cb + ")"; return t; } }
                foreach (var ev in t.Close) { var cb = Callback(ev); if (cb != null) { t.Why = "its animation calls the game (" + cb + ")"; return t; } }
            }
            catch (Exception e) { t.Why = "error " + e.Message; }
            return t;
        }

        private static bool Absolute(iTweenEvent.TweenType type) =>
            type == iTweenEvent.TweenType.RotateTo || type == iTweenEvent.TweenType.MoveTo || type == iTweenEvent.TweenType.ScaleTo;

        /// <summary>The first of the animation's settings that calls game code (iTween's onstart/onupdate/oncomplete), or null.</summary>
        private static string Callback(iTweenEvent ev)
        {
            try
            {
                var keys = ev.keys;
                for (int i = 0; keys != null && i < keys.Length; i++)
                {
                    string k = keys[i];
                    if (k != null && k.StartsWith("on", StringComparison.OrdinalIgnoreCase)) return k;
                }
                return null;
            }
            catch { return "unknown"; } // cannot tell: rather not
        }

        /// <summary>Play the container's open or close animation; null = played, else why not.</summary>
        private static string PlayTween(Container c, bool open)
        {
            try
            {
                var t = TweensOf(c);
                if (t.Why != null) return t.Why;
                foreach (var ev in open ? t.Open : t.Close) { try { ev.Play(); } catch (Exception e) { Oops("container animation", e); return "error"; } }
                return null;
            }
            catch (Exception e) { Oops("container animation", e); return "error"; }
        }

        // =====================================================================================================
        // the mine lift: one rider at a time; the rider's game sends the lift's own saved state when it docks
        // =====================================================================================================
        private static Elevator _lift;
        private static string _liftClaimKey;
        private static float _liftSince, _liftExitAt, _liftRenew, _nextLift, _nextLiftHud;
        private static int _liftFloor = int.MinValue;
        private static Elevator.State _liftState;
        private static readonly Dictionary<IntPtr, string> _liftKeys = new();

        private static string LiftKey(Elevator e)
        {
            if (_liftKeys.TryGetValue(e.Pointer, out var k)) return k;
            var g = GuidOf(e.gameObject);
            // without a guid: its name, not its position (the lift may stand at another floor in the friend's game)
            k = ClaimKey("lift:" + (g ?? NameOfGo(e.gameObject)));
            _liftKeys[e.Pointer] = k;
            return k;
        }

        private static bool Riding(Elevator e) { try { return _lift != null && e != null && _lift.Pointer == e.Pointer; } catch { return false; } }

        /// <summary>The lift is free for the local player (nobody else rides it). Asked by the game many times a frame: cheap.</summary>
        /// <summary>This game's lift is not standing empty: the local player is in it (however they got in) and is never stopped.</summary>
        private static bool InUseHere(Elevator e) { try { return e.m_State != Elevator.State.WaitingForPlayer; } catch { return true; } }

        internal static bool LiftFree(Elevator e)
        {
            if (!_on || e == null || Off(KLift) || Riding(e) || InUseHere(e)) return true;
            try
            {
                byte h = HolderOf(LiftKey(e));
                if (h == Nobody || h == Net.LocalId) return true;
                // the game asks this for a lift near the player, maybe when not even looking at it: say why only up close
                float t = Time.realtimeSinceStartup;
                if (t >= _nextLiftNear) { _nextLiftNear = t + 15f; try { if ((e.GetRealPosition() - MyPos()).sqrMagnitude < 9f) LiftHud(h, true); else _nextLiftNear = t + 1f; } catch { } }
                return false;
            }
            catch { return true; }
        }
        private static float _nextLiftNear;

        internal static bool LiftUse(Elevator e)
        {
            if (!_on || Applying || e == null || Off(KLift) || Riding(e) || InUseHere(e)) return true;
            try
            {
                string key = LiftKey(e);
                byte h = HolderOf(key);
                if (h != Nobody && h != Net.LocalId) { Denied++; LiftHud(h, true); return false; }
                Ask(KLift, key, NameOfGo(e.gameObject));
            }
            catch (Exception e2) { Oops("lift use", e2); }
            return true;
        }

        private static void LiftHud(byte holder, bool now)
        {
            float t = Time.realtimeSinceStartup;
            if (!now && t < _nextLiftHud) return;
            _nextLiftHud = t + 6f;
            CoopMod.Hud(L.T($"Asansörü şu an {NameOf(holder)} kullanıyor", $"{NameOf(holder)} is using the lift right now"));
        }

        internal static void LiftEntered(Elevator e)
        {
            if (!_on || Applying || e == null || Off(KLift)) return;
            try
            {
                _lift = e; _liftSince = Time.realtimeSinceStartup; _liftExitAt = 0f; _liftRenew = 0f;
                _liftFloor = e.m_LastFloorIndex; _liftState = e.m_State;
                _liftClaimKey = LiftKey(e);
                if (!_asks.ContainsKey(_liftClaimKey)) Ask(KLift, _liftClaimKey, NameOfGo(e.gameObject));
                Note(KLift, $"riding the lift {NameOfGo(e.gameObject)} from floor {_liftFloor}");
            }
            catch (Exception ex) { Oops("lift enter", ex); }
        }

        internal static void LiftExited(Elevator e)
        {
            if (!_on || Applying || e == null || !Riding(e)) return;
            _liftExitAt = Time.realtimeSinceStartup;
        }

        private static void SendLift(Elevator e)
        {
            try { SendBlob(KLift, e.gameObject, e.transform.position, e.Serialize()); }
            catch (Exception ex) { Oops("sending the lift", ex); }
        }

        private static void LiftTick(float now)
        {
            if (_lift == null || now < _nextLift) return;
            _nextLift = now + 0.5f;
            try
            {
                var st = _lift.m_State;
                int floor = _lift.m_LastFloorIndex;
                // docked at a floor (again, or at another one): the friends' lift goes there too
                if (st == Elevator.State.IdleDockedAtFloor && (floor != _liftFloor || _liftState != st)) { SendLift(_lift); _liftFloor = floor; }
                _liftState = st;
                if (_liftClaimKey != null && now >= _liftRenew) { _liftRenew = now + 8f; Ask(KLift, _liftClaimKey, NameOfGo(_lift.gameObject)); }
                bool out1 = _liftExitAt > 0f && now - _liftExitAt > 1.5f;
                bool out2 = st == Elevator.State.WaitingForPlayer && now - _liftSince > 3f;
                if (out1 || out2)
                {
                    SendLift(_lift);
                    Note(KLift, $"got out of the lift at floor {floor}");
                    if (_liftClaimKey != null) Release(_liftClaimKey);
                    _lift = null; _liftClaimKey = null; _liftExitAt = 0f;
                }
            }
            catch (Exception e)
            {
                Oops("lift ride", e);
                if (_liftClaimKey != null) Release(_liftClaimKey);
                _lift = null; _liftClaimKey = null;
            }
        }

        private static void ApplyLift(Change c)
        {
            Elevator e = null;
            var go = ByGuid(c.Guid);
            if (go != null) { try { e = go.GetComponent<Elevator>(); } catch { } }
            if (e == null && !string.IsNullOrEmpty(c.Guid)) { try { e = Elevator.FindElevatorByGuid(c.Guid); } catch { } }
            // the lift moves between floors: its position is no help across games, but a scene has one or two
            e ??= Nearest<Elevator>(KLift, c.Pos, c.Name, 400f);
            if (e == null) { Result(c, "", false, false); return; }
            if (Riding(e)) { Result(c, "not moved: the local player rides it", true, false); return; }
            string before = null;
            try { before = e.Serialize(); } catch { }
            if (before == c.Text) { Result(c, "where it docked", true, false); return; }
            Vector3 p0 = Vector3.zero, p1 = Vector3.zero;
            try { p0 = e.GetRealPosition(); } catch { }
            e.Deserialize(c.Text);
            try { p1 = e.GetRealPosition(); } catch { }
            Result(c, "moved to where it docked", true, true, $"({PosKey(p0)} -> {PosKey(p1)}, floor {SafeFloor(e)})");
        }

        private static int SafeFloor(Elevator e) { try { return e.m_LastFloorIndex; } catch { return -1; } }

        // =====================================================================================================
        // beds: a friend asleep in one makes it "in use"; the rest screen refuses it (two bedrolls side by side are fine)
        // =====================================================================================================
        private sealed class RemoteBedUse { public string Scene, Guid, Name; public Vector3 Pos; public float Until; }
        private static readonly Dictionary<byte, RemoteBedUse> _remoteBeds = new();
        private static string _myBedKey, _myBedGuid, _myBedName; private static Vector3 _myBedPos;
        private static float _nextBed, _nextBedResend;
        private static IntPtr _cancelRestBed; private static float _cancelRestAt;

        private static string BedKey(Bed b) { var g = GuidOf(b.gameObject); return !string.IsNullOrEmpty(g) ? g : PosKey(b.transform.position); }

        /// <summary>A refusal decided inside the rest screen's own call is carried out a frame later, with the screen's own Cancel.</summary>
        private static void RestCancelTick(float now)
        {
            if (_cancelRestBed == IntPtr.Zero) return;
            try
            {
                var p = InterfaceManager.GetPanel<Panel_Rest>();
                if (p != null && p.IsEnabled() && p.m_Bed != null && p.m_Bed.Pointer == _cancelRestBed) { p.OnCancel(); _cancelRestBed = IntPtr.Zero; }
                else if (now - _cancelRestAt > 2f) _cancelRestBed = IntPtr.Zero;
            }
            catch (Exception e) { Oops("closing the rest screen", e); _cancelRestBed = IntPtr.Zero; }
        }

        private static void BedTick(float now)
        {
            if (now < _nextBed || Off(KBed)) return;
            _nextBed = now + 0.5f;
            Bed bed = null;
            try { var rest = GameManager.GetRestComponent(); if (rest != null && rest.IsSleeping()) bed = rest.m_Bed; } catch { }
            string key = null;
            try { if (bed != null) key = BedKey(bed); } catch { bed = null; }
            if (key != _myBedKey)
            {
                if (_myBedKey != null) SendStateRaw(KBed, _myBedGuid, _myBedName, _myBedPos, 0);
                _myBedKey = key;
                if (bed != null)
                {
                    try { _myBedGuid = GuidOf(bed.gameObject); _myBedName = NameOfGo(bed.gameObject); _myBedPos = bed.transform.position; } catch { }
                    SendStateRaw(KBed, _myBedGuid, _myBedName, _myBedPos, 1);
                    _nextBedResend = now + 5f;
                }
            }
            else if (bed != null && now >= _nextBedResend)
            {
                // again every few seconds while asleep: a friend who arrives later (or missed it) knows too
                _nextBedResend = now + 5f;
                SendStateRaw(KBed, _myBedGuid, _myBedName, _myBedPos, 1);
            }
        }

        private static void BedSceneLeft()
        {
            if (_myBedKey != null) SendStateRaw(KBed, _myBedGuid, _myBedName, _myBedPos, 0);
            _myBedKey = null;
        }

        private static void ResendMyBed() { if (_myBedKey != null) SendStateRaw(KBed, _myBedGuid, _myBedName, _myBedPos, 1); }

        private static void RemoteBed(Change c)
        {
            if (c.Value == 0) { if (_remoteBeds.Remove(c.Actor)) Note(KBed, $"{NameOf(c.Actor)} got up from {c.Name}"); return; }
            bool isNew = !_remoteBeds.ContainsKey(c.Actor);
            _remoteBeds[c.Actor] = new RemoteBedUse { Scene = c.Scene, Guid = c.Guid, Name = c.Name, Pos = c.Pos, Until = Time.realtimeSinceStartup + 12f };
            if (isNew) { Applied[KBed]++; Note(KBed, $"{NameOf(c.Actor)} sleeps in {c.Name}"); }
        }

        /// <summary>Is a friend asleep in this very bed (this scene, still asleep by their own player state)?</summary>
        internal static bool BedInUse(Bed b, out byte who)
        {
            who = Nobody;
            if (b == null || _remoteBeds.Count == 0 || Off(KBed)) return false;
            string g = null; Vector3 p;
            try { g = GuidOf(b.gameObject); p = b.transform.position; } catch { return false; }
            float now = Time.realtimeSinceStartup;
            Dictionary<byte, (byte Sleep, float Age)> states = null;
            try { states = new Dictionary<byte, (byte, float)>(); foreach (var s in _mod.Players.Snapshot()) if (s.HasState) states[s.Id] = (s.Sleep, s.Age); } catch { }
            foreach (var kv in _remoteBeds)
            {
                var u = kv.Value;
                if (u.Scene != _scene || u.Until < now || !Present(kv.Key)) continue;
                // their own player state is the truth about sleeping: awake there means the bed is free
                if (states != null && states.TryGetValue(kv.Key, out var st) && st.Age < 5f && st.Sleep != 1) continue;
                bool match = !string.IsNullOrEmpty(u.Guid) && g != null ? u.Guid == g : (u.Pos - p).sqrMagnitude < 0.25f;
                if (match) { who = kv.Key; return true; }
            }
            return false;
        }

        internal static void RestOpened(Bed b)
        {
            if (!_on || b == null) return;
            try
            {
                if (!BedInUse(b, out var who)) return;
                Denied++;
                _cancelRestBed = b.Pointer; _cancelRestAt = Time.realtimeSinceStartup;
                CoopMod.Hud(L.T($"Bu yatakta {NameOf(who)} uyuyor", $"In use: {NameOf(who)} is sleeping here"));
                Note(KBed, $"rest screen on {NameOfGo(b.gameObject)} refused: {NameOf(who)} sleeps there");
            }
            catch (Exception e) { Oops("rest screen", e); }
        }

        /// <summary>The rest screen's Sleep buttons: refused (the button does nothing) on a bed a friend sleeps in.</summary>
        internal static bool RestAllowed(Panel_Rest p)
        {
            if (!_on || p == null) return true;
            try
            {
                var b = p.m_Bed;
                if (b == null || !BedInUse(b, out var who)) return true;
                Denied++;
                CoopMod.Hud(L.T($"Bu yatakta {NameOf(who)} uyuyor", $"In use: {NameOf(who)} is sleeping here"));
                return false;
            }
            catch (Exception e) { Oops("rest button", e); return true; }
        }

        // =====================================================================================================
        // cars: sitting inside is the local player's activity; friends hear the door
        // =====================================================================================================
        private static bool _inCar;
        private static float _nextCar;
        private static readonly List<(float At, Action Do)> _timed = new();

        private static void CarTick(float now)
        {
            if (now < _nextCar) return;
            _nextCar = now + 1f;
            bool inside = false;
            try { var piv = GameManager.GetPlayerInVehicle(); inside = piv != null && piv.IsInside(); } catch { }
            if (inside != _inCar) { _inCar = inside; Note(KCar, inside ? "sitting in a car" : "out of the car"); }
            // the friend's figure: "using something" rather than standing where the seat is (wp1 poses it)
            if (inside && !Off(KCar)) { try { ActivityApi.SetLocal(ActivityKind.Sit, 0, 1.5f); } catch { } } // (integration) Sit/0 = in a vehicle (wp1)
        }

        internal static void CarDoor(VehicleDoor vd, bool enter)
        {
            if (!_on || Applying || !_ready || vd == null || Off(KCar)) return;
            try { SendState(KCar, vd.gameObject, vd.transform.position, enter ? 1 : 0); } catch (Exception e) { Oops("car door", e); }
        }

        private static void RemoteCar(Change c)
        {
            if (c.Scene != _scene || !_ready) return;
            if ((MyPos() - c.Pos).sqrMagnitude > 3600f) return; // 60 m
            var vd = Find<VehicleDoor>(KCar, c, 1.5f);
            if (vd == null) { NotFound[KCar]++; return; }
            string open = null, close = null;
            try { open = vd.m_OpenAudio; close = vd.m_CloseAudio; } catch { }
            var pos = c.Pos; string key = "ix:car:" + c.Actor;
            // the door opens, they get in (or out), it shuts
            if (!string.IsNullOrEmpty(open)) GameSound.PlayAt(key, open, pos);
            if (!string.IsNullOrEmpty(close)) _timed.Add((Time.realtimeSinceStartup + 1.2f, () => GameSound.PlayAt(key, close, pos)));
            Applied[KCar]++;
            Note(KCar, $"{NameOf(c.Actor)} {(c.Value != 0 ? "got into" : "got out of")} the car {c.Name}");
        }

        private static void Timed(float now)
        {
            for (int i = _timed.Count - 1; i >= 0; i--)
            {
                if (now < _timed[i].At) continue;
                var d = _timed[i].Do; _timed.RemoveAt(i);
                try { d(); } catch { }
            }
        }
    }

    /// <summary>The hook bodies (applied by hand in InteractSync.ApplyPatches). None may throw into the game.</summary>
    internal static class InteractPatches
    {
        public static void DoorOpen1(OpenClose __instance) { try { InteractSync.DoorChanged(__instance, true, false); } catch { } }
        public static void DoorOpen2(OpenClose __instance, bool __1) { try { InteractSync.DoorChanged(__instance, true, __1); } catch { } }
        public static void DoorClose1(OpenClose __instance) { try { InteractSync.DoorChanged(__instance, false, false); } catch { } }
        public static void DoorClose2(OpenClose __instance, bool __1) { try { InteractSync.DoorChanged(__instance, false, __1); } catch { } }

        // a refused search: the interaction answers "not done" and nothing of it runs (the friend is making the loot)
        public static bool ContainerPerform(ContainerInteraction __instance, ref bool __result)
        {
            try { if (InteractSync.ContainerUse(__instance, true)) return true; } catch { return true; }
            __result = false; return false;
        }
        public static bool ContainerHold(ContainerInteraction __instance, ref bool __result)
        {
            try { if (InteractSync.ContainerUse(__instance, true)) return true; } catch { return true; }
            __result = false; return false;
        }

        public static void SafeDone(SafeCracking __instance) { try { InteractSync.SafeChanged(__instance); } catch { } }
        public static void SwitchChanged(SwitchBox __instance) { try { InteractSync.SwitchChanged(__instance); } catch { } }
        public static void ActiveSwitchChanged(ActiveSwitch __instance) { try { InteractSync.AswitchChanged(__instance); } catch { } }
        public static void ValveChanged(SteamPipeValve __instance) { try { InteractSync.ValveChanged(__instance); } catch { } }

        // someone else rides the lift: the click does nothing (the game's lift is idle here, a second rider would split it)
        public static bool LiftPerform(Elevator __instance) { try { return InteractSync.LiftUse(__instance); } catch { return true; } }
        public static void LiftCanInteract(Elevator __instance, ref bool __result) { try { if (__result && !InteractSync.LiftFree(__instance)) __result = false; } catch { } }
        public static void LiftEnter(Elevator __instance) { try { InteractSync.LiftEntered(__instance); } catch { } }
        public static void LiftExit(Elevator __instance) { try { InteractSync.LiftExited(__instance); } catch { } }

        public static void RestOpened(Bed __0) { try { InteractSync.RestOpened(__0); } catch { } }
        // a bed a friend sleeps in: the Sleep button does nothing (the screen stays, the player can cancel)
        public static bool RestSleep(Panel_Rest __instance) { try { return InteractSync.RestAllowed(__instance); } catch { return true; } }

        public static void CarEnter(VehicleDoor __0) { try { InteractSync.CarDoor(__0, true); } catch { } }
        public static void CarExit(VehicleDoor __0) { try { InteractSync.CarDoor(__0, false); } catch { } }
    }
}
