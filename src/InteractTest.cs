using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Test commands of the interactions (test mode only, through TestHarness): "ix ..." and the state lines
    /// interact, interact_kinds, interact_claims. Commands that change the world do it the way a player would (the
    /// game's own calls, not under Applying), so the module's hooks see them and send them to the friends.
    /// </summary>
    internal static partial class InteractSync
    {
        private static List<(byte Kind, Component Comp)> _lastList = new();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly byte[] AllKinds = { KDoor, KContainer, KSafe, KKeypad, KSwitch, KActiveSwitch, KValve, KLift, KBed, KCar };

        private static void RegisterCommands()
        {
            TestHarness.Register("ix", Command);
            TestHarness.AddState("interact", StateLine);
            TestHarness.AddState("interact_kinds", KindsLine);
            TestHarness.AddState("interact_claims", ClaimsLine);
        }

        private const string Usage = "usage: ix list [radius] | ix open|close <n|name> | ix safe <n|name> | ix switch <n|name> on|off | ix aswitch <n|name> <index> | "
            + "ix valve <n|name> open|close | ix bed [try] | ix search <n|name> | ix show <n|name> open|close | ix lift [claim|release] | ix car | ix claims | ix audit [kind] | ix off|on <kind> | ix state "
            + "(n = a number from the last 'ix list' of this game, or part of an object's name)";

        private static TestHarness.Res Ok(string s) => TestHarness.Ok(s);
        private static TestHarness.Res Fail(string s) => TestHarness.Fail(s);
        private static bool TryF(string s, out float v) => float.TryParse((s ?? "").Replace(',', '.'), NumberStyles.Float, Inv, out v);
        private static string F(float v) => v.ToString("0.0", Inv);

        private static TestHarness.Res Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "help";
            try
            {
                switch (sub)
                {
                    case "list": return ListCmd(a);
                    case "open": case "close": return DoorCmd(a, sub == "open");
                    case "safe": return SafeCmd(a);
                    case "switch": return SwitchCmd(a);
                    case "aswitch": return AswitchCmd(a);
                    case "valve": return ValveCmd(a);
                    case "bed": return BedCmd(a);
                    case "search": return SearchCmd(a);
                    case "show": return ShowCmd(a);
                    case "lift": return LiftCmd(a);
                    case "car": return CarCmd();
                    case "claims": return Ok(ClaimsLine());
                    case "audit": return AuditCmd(a);
                    case "off": case "on": return OffCmd(a, sub == "off");
                    case "state": return Ok(StateLine() + " | " + KindsLine());
                }
            }
            catch (Exception e) { return Fail("exception: " + e.Message); }
            return Fail(Usage);
        }

        private static string GuardWhy() { var g = TestHarness.GuardBlocked(); return g != null ? g + " (guard off skips this check)" : null; }

        // ---------------- what is around ----------------
        private static List<(byte, Component)> Nearby(float r)
        {
            var me = MyPos();
            var all = new List<(byte K, Component C, float D)>();
            foreach (var k in AllKinds)
            {
                foreach (var comp in ListOf(k, true))
                {
                    try { float d = Vector3.Distance(comp.transform.position, me); if (d <= r) all.Add((k, comp, d)); } catch { }
                }
            }
            all.Sort((x, y) => x.D.CompareTo(y.D));
            var list = new List<(byte, Component)>();
            foreach (var x in all) list.Add((x.K, x.C));
            return list;
        }

        private static TestHarness.Res ListCmd(string[] a)
        {
            if (!WorldSync.InGame()) return Fail("not in a game");
            float r = a.Length > 1 && TryF(a[1], out var v) ? Mathf.Clamp(v, 1f, 300f) : 8f;
            _lastList = Nearby(r);
            var sb = new StringBuilder();
            var me = MyPos();
            int shown = Math.Min(_lastList.Count, 40);
            for (int i = 0; i < shown; i++)
            {
                var (k, comp) = _lastList[i];
                float d = 0f; try { d = Vector3.Distance(comp.transform.position, me); } catch { }
                sb.Append(" [").Append(i).Append("] ").Append(Describe(k, comp)).Append(" d=").Append(F(d));
            }
            if (_lastList.Count > shown) sb.Append($" ... and {_lastList.Count - shown} more");
            return Ok($"{_lastList.Count} within {F(r)} m:{sb}");
        }

        private static string Describe(byte k, Component comp)
        {
            string name = "?";
            try
            {
                name = NameOfGo(comp.gameObject);
                switch (k)
                {
                    case KDoor:
                    {
                        var oc = comp.TryCast<OpenClose>();
                        string extra = "";
                        try { if (oc.IsLocked()) extra += " locked"; } catch { }
                        try { if (oc.m_Safe != null) extra += oc.m_Safe.m_Cracked ? " safe(cracked)" : " safe(locked)"; } catch { }
                        try { var l = oc.m_LinkedObjects; if (l != null && l.Length > 0) extra += " links=" + l.Length; } catch { }
                        return $"door {name} {(oc.IsOpen() ? "open" : "closed")}{extra}";
                    }
                    case KContainer:
                    {
                        var c = comp.TryCast<Container>();
                        string key = ClaimKey(ContKey(c));
                        byte h = HolderOf(key);
                        var t = TweensOf(c);
                        return $"container {name} {(c.m_Inspected ? "searched" : "unsearched")}{(h != Nobody ? " searched_by=" + NameOf(h) : "")} show_open={(t.Why == null ? "yes" : "no: " + t.Why)}";
                    }
                    case KSafe: { var s = comp.TryCast<SafeCracking>(); return $"safe {name} {(s.m_Cracked ? "cracked" : "locked")}"; }
                    case KKeypad: { var kp = comp.TryCast<Keypad>(); return $"keypad {name} {(kp.IsLocked() ? "locked" : "open")}"; }
                    case KSwitch: { var sb = comp.TryCast<SwitchBox>(); return $"switch {name} {(sb.m_SwitchToggleState == SwitchToggleState.On ? "on" : "off")}{(sb.m_IsLocked ? " locked" : "")}"; }
                    case KActiveSwitch:
                    {
                        var x = comp.TryCast<ActiveSwitch>(); int n = 0; try { n = x.m_States != null ? x.m_States.Length : 0; } catch { }
                        return $"aswitch {name} state={x.m_ActiveStateIndex}/{n}";
                    }
                    case KValve: { var vl = comp.TryCast<SteamPipeValve>(); return $"valve {name} {(vl.m_IsOpen ? "open" : "closed")}{(vl.m_IsFrozen ? " frozen" : "")}"; }
                    case KLift:
                    {
                        var e = comp.TryCast<Elevator>();
                        byte h = HolderOf(LiftKey(e));
                        Vector3 p = Vector3.zero; try { p = e.GetRealPosition(); } catch { }
                        return $"lift {name} state={e.m_State} floor={e.m_LastFloorIndex} at={PosKey(p)}{(h != Nobody ? " rider=" + NameOf(h) : "")}{(Riding(e) ? " (riding)" : "")}";
                    }
                    case KBed:
                    {
                        var b = comp.TryCast<Bed>();
                        string st = "?"; try { st = b.GetState().ToString(); } catch { }
                        return $"bed {name} {st}{(BedInUse(b, out var who) ? " in_use_by=" + NameOf(who) : "")}";
                    }
                    case KCar: return $"cardoor {name}";
                }
            }
            catch (Exception e) { return $"{KindName(k)} {name} ?{e.Message}"; }
            return KindName(k) + " " + name;
        }

        /// <summary>The object meant by a test command: a number from this game's last "ix list", else part of a name (nearest within 30 m).</summary>
        private static T Pick<T>(string[] a, int idx, byte kind, out string why) where T : Component
        {
            why = null;
            string arg = a.Length > idx ? a[idx] : null;
            if (arg != null && int.TryParse(arg, NumberStyles.Integer, Inv, out int n))
            {
                if (_lastList.Count == 0) _lastList = Nearby(8f);
                if (n < 0 || n >= _lastList.Count) { why = $"no [{n}] in the last list ({_lastList.Count} entries; run ix list)"; return null; }
                var (k, comp) = _lastList[n];
                T t = null;
                try { t = comp.TryCast<T>(); } catch { }
                // a safe door or safe container listed as a door or a container: the safe on it
                if (t == null && typeof(T) == typeof(SafeCracking)) t = SafeOf(comp) as T;
                if (t == null) why = $"[{n}] is a {KindName(k)}, not a {KindName(kind)}";
                return t;
            }
            var me = MyPos(); T best = null; float bd = 30f;
            foreach (var comp in ListOf(kind, true))
            {
                try
                {
                    if (arg != null && NameOfGo(comp.gameObject).IndexOf(arg, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    float d = Vector3.Distance(comp.transform.position, me);
                    if (d >= bd) continue;
                    var t = comp.TryCast<T>();
                    if (t != null) { bd = d; best = t; }
                }
                catch { }
            }
            if (best == null) why = $"no {KindName(kind)}{(arg != null ? " like " + arg : "")} within 30 m";
            return best;
        }

        private static SafeCracking SafeOf(Component comp)
        {
            try
            {
                var s = comp.TryCast<SafeCracking>(); if (s != null) return s;
                var oc = comp.TryCast<OpenClose>(); if (oc != null && oc.m_Safe != null) return oc.m_Safe;
                var c = comp.TryCast<Container>(); if (c != null && c.m_Safe != null) return c.m_Safe;
            }
            catch { }
            return null;
        }

        // ---------------- doing things as a player would ----------------
        private static TestHarness.Res DoorCmd(string[] a, bool open)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            var oc = Pick<OpenClose>(a, 1, KDoor, out var why);
            if (oc == null) return Fail(why);
            string name = NameOfGo(oc.gameObject);
            bool was = oc.IsOpen();
            int sent0 = Sent[KDoor];
            if (open) oc.Open(false); else oc.Close(false);
            return TestHarness.Later(1f, () =>
            {
                bool now = oc.IsOpen();
                string line = $"{name}: {(was ? "open" : "closed")} -> {(now ? "open" : "closed")}, sent={Sent[KDoor] - sent0}";
                return now == open ? Ok(line) : Fail(line + " (the game did not change it)");
            });
        }

        private static TestHarness.Res SafeCmd(string[] a)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            var sc = Pick<SafeCracking>(a, 1, KSafe, out var why);
            if (sc == null) return Fail(why);
            string name = NameOfGo(sc.gameObject);
            if (sc.m_Cracked) return Ok($"{name}: already cracked");
            int sent0 = Sent[KSafe] + Sent[KDoor];
            // what a successful crack leaves behind (the cracking screen itself is the player's): cracked, door open
            sc.m_Cracked = true;
            SafeChanged(sc);
            try { var oc = sc.m_OpenClose; if (oc != null && !oc.IsOpen()) oc.Open(false); } catch (Exception e) { Oops("test safe door", e); }
            return TestHarness.Later(1f, () =>
            {
                string door = "-"; try { if (sc.m_OpenClose != null) door = sc.m_OpenClose.IsOpen() ? "open" : "closed"; } catch { }
                return Ok($"{name}: cracked={sc.m_Cracked} door={door} sent={Sent[KSafe] + Sent[KDoor] - sent0}");
            });
        }

        private static TestHarness.Res SwitchCmd(string[] a)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            if (a.Length < 3 || (a[2] != "on" && a[2] != "off")) return Fail("usage: ix switch <n|name> on|off");
            var sb = Pick<SwitchBox>(a, 1, KSwitch, out var why);
            if (sb == null) return Fail(why);
            bool on = a[2] == "on";
            string name = NameOfGo(sb.gameObject);
            int sent0 = Sent[KSwitch];
            try { if (on) sb.TurnOn(); else sb.TurnOff(); } catch (Exception e) { Oops("test switch", e); }
            bool forced = false;
            if ((sb.m_SwitchToggleState == SwitchToggleState.On) != on) { forced = true; sb.SetState(on ? SwitchToggleState.On : SwitchToggleState.Off); }
            return TestHarness.Later(0.7f, () =>
            {
                bool now = sb.m_SwitchToggleState == SwitchToggleState.On;
                string line = $"{name}: {(now ? "on" : "off")}{(forced ? " (the game's own switch did nothing here: state set directly)" : "")} sent={Sent[KSwitch] - sent0}";
                return now == on ? Ok(line) : Fail(line);
            });
        }

        private static TestHarness.Res AswitchCmd(string[] a)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, Inv, out int idx)) return Fail("usage: ix aswitch <n|name> <index>");
            var x = Pick<ActiveSwitch>(a, 1, KActiveSwitch, out var why);
            if (x == null) return Fail(why);
            int n = 0; try { n = x.m_States != null ? x.m_States.Length : 0; } catch { }
            if (idx < 0 || (n > 0 && idx >= n)) return Fail($"index {idx} out of 0..{n - 1}");
            int was = x.m_ActiveStateIndex, sent0 = Sent[KActiveSwitch];
            x.SetActiveStateIndex(idx);
            return TestHarness.Later(0.7f, () => Ok($"{NameOfGo(x.gameObject)}: state {was} -> {x.m_ActiveStateIndex} sent={Sent[KActiveSwitch] - sent0}"));
        }

        private static TestHarness.Res ValveCmd(string[] a)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            if (a.Length < 3 || (a[2] != "open" && a[2] != "close")) return Fail("usage: ix valve <n|name> open|close");
            var v = Pick<SteamPipeValve>(a, 1, KValve, out var why);
            if (v == null) return Fail(why);
            bool open = a[2] == "open";
            int sent0 = Sent[KValve];
            // the end of the player's turning (without the hands): the state, the wheel, the steam
            v.m_IsOpen = open;
            try { v.SetValvePosition(); } catch (Exception e) { Oops("test valve position", e); }
            try { v.SetPipeOpenState(true); } catch (Exception e) { Oops("test valve steam", e); }
            ValveChanged(v);
            return TestHarness.Later(0.7f, () => Ok($"{NameOfGo(v.gameObject)}: {(v.m_IsOpen ? "open" : "closed")} sent={Sent[KValve] - sent0}"));
        }

        private static TestHarness.Res BedCmd(string[] a)
        {
            var b = Pick<Bed>(new[] { "bed" }, 1, KBed, out var why);
            if (b == null) return Fail(why);
            string name = NameOfGo(b.gameObject);
            float d = Vector3.Distance(b.transform.position, MyPos());
            bool used = BedInUse(b, out var who);
            string info = $"{name} d={F(d)} in_use={(used ? NameOf(who) : "no")} my_bed={(_myBedKey != null ? _myBedName : "-")} friends_asleep={_remoteBeds.Count}";
            if (a.Length < 2 || a[1].ToLowerInvariant() != "try") return Ok(info);
            var g = GuardWhy(); if (g != null) return Fail(g);
            Panel_Rest p = null;
            try { p = InterfaceManager.GetPanel<Panel_Rest>(); } catch { }
            if (p == null) return Fail("no rest screen in this game");
            // as the bed's own interaction does: the rest screen on this bed (refused by the hook when a friend sleeps in it)
            p.StartRest(b);
            try { if (!p.IsEnabled()) p.Enable(true); p.m_Bed = b; } catch { }
            return TestHarness.Later(0.8f, () =>
            {
                bool open = false; try { open = p.IsEnabled(); } catch { }
                if (open) { try { p.OnCancel(); } catch { } return Ok($"allowed: the rest screen opened on {name} (closed again); {info}"); }
                return Ok($"refused: the rest screen on {name} was closed; {info}");
            });
        }

        private static TestHarness.Res SearchCmd(string[] a)
        {
            var g = GuardWhy(); if (g != null) return Fail(g);
            var c = Pick<Container>(a, 1, KContainer, out var why);
            if (c == null) return Fail(why);
            string name = NameOfGo(c.gameObject);
            if (c.m_Inspected) return Ok($"{name}: already searched here, items={ItemSync.TestContainerItems(c)}");
            if (!_on || !_ready) return Fail("not in a shared world (or the scene is still loading): nothing to claim");
            string key = ClaimKey(ContKey(c));
            byte h = HolderOf(key);
            if (h != Nobody && h != Net.LocalId) { Denied++; return Ok($"denied: {NameOf(h)} is searching {name}"); }
            var ask = Ask(KContainer, key, name);
            ask.C = c; ask.HoldUntil = Time.realtimeSinceStartup + 8f;
            return TestHarness.Until(5f, () => ask.State != 0, ok =>
            {
                if (ask.State == 1)
                {
                    // what the search does when its bar completes (as the built-in csearch); the claim is given back ~2.5 s
                    // after, once the item sync has shared the result
                    try { c.InstantiateContents(); if (!c.m_Inspected) c.MarkAsInspected(); } catch (Exception e) { return Fail("search: " + e.Message); }
                    return Ok($"granted: {name} searched here, items={ItemSync.TestContainerItems(c)}");
                }
                if (ask.State == 2) return Ok($"denied: {NameOf(ask.Holder)} was first for {name}");
                return Fail($"no answer from the host about {name} after 5 s");
            });
        }

        private static TestHarness.Res ShowCmd(string[] a)
        {
            if (a.Length < 3 || (a[2] != "open" && a[2] != "close")) return Fail("usage: ix show <n|name> open|close");
            var c = Pick<Container>(a, 1, KContainer, out var why);
            if (c == null) return Fail(why);
            // only the look, here only: what a friend's game shows while this player has the container open
            string res = PlayTween(c, a[2] == "open");
            var t = TweensOf(c);
            return res == null ? Ok($"{NameOfGo(c.gameObject)}: played {a[2]} ({t.Names.Trim()})") : Fail($"{NameOfGo(c.gameObject)}: {res}");
        }

        private static TestHarness.Res LiftCmd(string[] a)
        {
            var e = Pick<Elevator>(new[] { "lift" }, 1, KLift, out var why);
            if (e == null) return Fail(why);
            string key = LiftKey(e);
            string mode = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (mode == "claim")
            {
                if (!_on) return Fail("not in a shared world");
                byte h0 = HolderOf(key);
                if (h0 != Nobody && h0 != Net.LocalId) return Ok($"denied: {NameOf(h0)} rides it");
                var ask = Ask(KLift, key, NameOfGo(e.gameObject));
                ask.Since = Time.realtimeSinceStartup + 26f; // a test claim is kept ~30 s (no ride follows it)
                return TestHarness.Until(5f, () => ask.State != 0, ok => ask.State == 1 ? Ok("granted: the lift is ours") : ask.State == 2 ? Ok($"denied: {NameOf(ask.Holder)} rides it") : Fail("no answer from the host"));
            }
            if (mode == "release") { Release(key); return Ok("released"); }
            return Ok(Describe(KLift, e) + $" key={key}");
        }

        private static TestHarness.Res CarCmd()
        {
            bool inside = false; string door = "-";
            try { var piv = GameManager.GetPlayerInVehicle(); inside = piv != null && piv.IsInside(); if (piv != null && piv.m_VehicleDoorUsed != null) door = NameOfGo(piv.m_VehicleDoorUsed.gameObject); } catch { }
            string act = "?"; try { act = ActivityApi.Local().ToString(); } catch { }
            return Ok($"inside={inside} door={door} activity_sent={act} car_events_sent={Sent[KCar]} heard={Applied[KCar]}");
        }

        private static TestHarness.Res OffCmd(string[] a, bool off)
        {
            if (a.Length < 2) return Fail("usage: ix off|on <kind|all>  (door container safe keypad switch aswitch valve lift bed car)");
            string w = a[1].ToLowerInvariant();
            int n = 0;
            for (byte k = 1; k < KindCount; k++)
            {
                if (w != "all" && KindNames[k] != w) continue;
                if (off) _off.Add(k); else _off.Remove(k);
                n++;
            }
            if (n == 0) return Fail("unknown kind " + w);
            return Ok($"not shared now (this session): {OffList()}");
        }

        // ---------------- both worlds equal? ----------------
        /// <summary>
        /// For the consistency audit (wp16 can register it as a section): one line per interactable of the current scene,
        /// sorted, e.g. "door 3f2c... open". The lift is named by guid or name (it moves), everything else by guid or
        /// name@position. Read only.
        /// </summary>
        internal static List<string> AuditLines()
        {
            var lines = new List<string>();
            if (!WorldSync.InGame()) return lines;
            foreach (var k in new[] { KDoor, KSafe, KKeypad, KSwitch, KActiveSwitch, KValve, KLift })
            {
                foreach (var comp in ListOf(k, true))
                {
                    try
                    {
                        string id = GuidOf(comp.gameObject) ?? (k == KLift ? NameOfGo(comp.gameObject) : NameOfGo(comp.gameObject) + "@" + PosKey(comp.transform.position));
                        string st = k switch
                        {
                            KDoor => comp.TryCast<OpenClose>().IsOpen() ? "open" : "closed",
                            KSafe => comp.TryCast<SafeCracking>().m_Cracked ? "cracked" : "locked",
                            KKeypad => comp.TryCast<Keypad>().IsLocked() ? "locked" : "open",
                            KSwitch => comp.TryCast<SwitchBox>().m_SwitchToggleState == SwitchToggleState.On ? "on" : "off",
                            KActiveSwitch => "state" + comp.TryCast<ActiveSwitch>().m_ActiveStateIndex,
                            KValve => comp.TryCast<SteamPipeValve>().m_IsOpen ? "open" : "closed",
                            KLift => "floor" + comp.TryCast<Elevator>().m_LastFloorIndex,
                            _ => "?",
                        };
                        lines.Add($"{KindName(k)} {id} {st}");
                    }
                    catch { }
                }
            }
            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        private static TestHarness.Res AuditCmd(string[] a)
        {
            if (!WorldSync.InGame()) return Fail("not in a game");
            var lines = AuditLines();
            // FNV-1a of all lines: the same number in both games means the same doors, switches, valves, safes, lift
            uint h = 2166136261u;
            foreach (var l in lines) { foreach (char ch in l) { h ^= ch; h *= 16777619u; } h ^= '\n'; h *= 16777619u; }
            string filter = a.Length > 1 ? a[1].ToLowerInvariant() : null;
            var sb = new StringBuilder();
            int shown = 0;
            foreach (var l in lines)
            {
                if (filter != null && !l.StartsWith(filter)) continue;
                if (shown++ >= 30) { sb.Append(" ..."); break; }
                sb.Append(" | ").Append(l);
            }
            return Ok($"scene={_scene} lines={lines.Count} hash={h:x8}{sb}");
        }

        // ---------------- state dump ----------------
        private static string StateLine()
        {
            int ok = 0; foreach (var h in _hooks) if (h.Ok) ok++;
            string missing = "";
            foreach (var h in _hooks) if (!h.Ok) missing += (missing.Length > 0 ? "," : "") + h.What;
            return $"on={_on} ready={_ready} hooks={ok}/{_hooks.Count}{(missing.Length > 0 ? " missing=" + missing : "")} off={OffList()} pending={_pending.Count} kept={Kept} expired={Expired} "
                + $"denied={Denied} late_denied={LateDenied} keypad_waiting={KeypadWaiting} errors={Errors} last_error={LastError} last={Last}";
        }

        private static string KindsLine()
        {
            var sb = new StringBuilder();
            for (byte k = 1; k < KindCount; k++)
            {
                if (Sent[k] + Applied[k] + NotFound[k] + Already[k] + Failed[k] == 0) continue;
                sb.Append(KindNames[k]).Append(": sent=").Append(Sent[k]).Append(" applied=").Append(Applied[k]).Append(" already=").Append(Already[k])
                  .Append(" not_found=").Append(NotFound[k]).Append(" failed=").Append(Failed[k]).Append("; ");
            }
            string friends = "";
            foreach (var kv in _remoteCont) friends += $" {kv.Key}:{kv.Value.Name}={kv.Value.State}";
            foreach (var kv in _remoteBeds) friends += $" {kv.Key}:sleeps@{kv.Value.Name}";
            return (sb.Length > 0 ? sb.ToString().TrimEnd(' ', ';') : "nothing yet")
                + $" | mine: container={(_shownC != null ? _shownName + "=" + _shownState : "-")} bed={(_myBedKey != null ? _myBedName : "-")} car={_inCar} lift={(_lift != null ? "riding" : "-")}"
                + (friends.Length > 0 ? " | friends:" + friends : "");
        }

        private static string ClaimsLine()
        {
            var sb = new StringBuilder();
            sb.Append("known:");
            foreach (var kv in _known) sb.Append(' ').Append(kv.Key).Append('=').Append(NameOf(kv.Value));
            sb.Append(" | mine:");
            foreach (var kv in _asks) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value.State == 0 ? "asked" : kv.Value.State == 1 ? "granted" : "refused");
            if (_mod != null && Net.Mode == NetMode.Host)
            {
                sb.Append(" | host:");
                float now = Time.realtimeSinceStartup;
                foreach (var kv in _claims) sb.Append(' ').Append(kv.Key).Append('=').Append(NameOf(kv.Value.Holder)).Append(" (").Append(F(kv.Value.Until - now)).Append(" s)");
            }
            return sb.ToString();
        }
    }
}
