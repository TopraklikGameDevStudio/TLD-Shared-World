using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Test commands and state lines of ObjectSync (broken-down objects and plants), for the owner's two-game scripts:
    ///   bd | plant  list [dist]                      objects near the player: #n, key, name, distance, state, who is at it
    ///   bd | plant  do <target>                      claim it from the host like a player, then complete it with the game's own method
    ///   bd | plant  claim <target> [seconds]         only claim it (held for that long, default 15 s); prints the host's verdict
    ///   bd | plant  release                          let go of the claim held now
    ///   bd open <target>                             the player's way in: the game opens its panel (refused = it never opens or closes again)
    ///   plant hold <target>                          the player's way in for a plant: the game begins its hold (refused = it never begins)
    ///   plant take | plant putback                   in the inspect view after a harvest: take the item, or put it back (= no harvest)
    ///   bd | plant  check <target>                   is it in the region's save data as done? (the game's own SerializeAll)
    ///   bd | plant  known                            what this game remembers as done in this place (the ledger)
    ///   bd | plant  state                            both state lines
    /// target = nearest (untouched, within 25 m) | #n (from the last list) | held (what a friend is at now) | last (the
    /// last object done here, by anybody) | the key printed by list (guid, or name@x;y;z).
    /// </summary>
    internal static partial class ObjectSync
    {
        private static readonly List<GameObject>[] _lastList = { null, new List<GameObject>(), new List<GameObject>() };
        private static Ref _lastDoneRef; private static bool _hasLastDone;

        private static void InstallTests()
        {
            TestHarness.Register("bd", a => Command(KBreak, a));
            TestHarness.Register("plant", a => Command(KPlant, a));
            TestHarness.AddState("objects", StateText);
            TestHarness.AddState("objects_claims", ClaimsText);
        }

        // ---------------- state lines ----------------
        private static string StateText()
        {
            return $"live={_live} scene={_scene ?? "-"} ready={_ready} hooks={_hooksOk}/{_hooksWanted}"
                + $" sent_bd={Sent[KBreak]} sent_plant={Sent[KPlant]} applied_bd={AppliedN[KBreak]} applied_plant={AppliedN[KPlant]}"
                + $" already={Already} not_found={NotFound} regrown_skipped={Old} forced_off={Forced} by_hand={ByHand} fixed={Fixed} put_back={PutBack} errors={Errors}"
                + $" known_here={(_scene != null && _ledger.TryGetValue(_scene, out var l) ? l.Count : 0)} known_elsewhere={LedgerCount(true)}"
                + $" lists_got={ListsGot} lists_sent={ListsSent} sounds={Sounds} save_checks={SaveChecks} save_missing={SaveMissing} waiting_harvests={_picked.Count} last={Last}";
        }

        private static string ClaimsText()
        {
            var sb = new StringBuilder();
            sb.Append($"asked={Asked} granted={Granted} refused={Refused} quick_refused={QuickRefused} no_answer={NoAnswer} guarded={Guarded} close_calls={CloseCalls}");
            var j = _job;
            sb.Append(j == null ? " mine=-" : $" mine={KindName(j.Kind)}:{j.R.Key}:{(j.State == StYours ? "yours" : j.State == StRefused ? (j.Gone ? "done by " : "refused by ") + j.Holder : "pending")}{(j.Working ? ":working" : "")}{(j.Test ? ":test" : "")}");
            if (_net != null && _net.Mode == NetMode.Host)
            {
                sb.Append($" host_granted={HostGranted} host_refused={HostRefused} table={_claims.Count}");
                foreach (var c in _claims) sb.Append($" [{c.By}:{KindName(c.R.Kind)}:{c.R.Key}:{(Now - c.At).ToString("0.0", Inv)}s]");
            }
            sb.Append($" friends={_friends.Count}");
            foreach (var kv in _friends) sb.Append($" [{kv.Key}:{KindName(kv.Value.R.Kind)}:{kv.Value.R.Key}{(kv.Value.Working ? ":working" : "")}{(kv.Value.Playing != 0 ? ":heard" : "")}]");
            return sb.ToString();
        }

        // ---------------- helpers ----------------
        private static List<(GameObject Go, float D)> Near(byte kind, float dist)
        {
            var res = new List<(GameObject, float)>();
            var me = GameManager.GetPlayerTransform();
            if (me == null) return res;
            var p = me.position;
            foreach (var go in All(kind))
            {
                try { float d = Vector3.Distance(go.transform.position, p); if (d <= dist) res.Add((go, d)); } catch { }
            }
            res.Sort((a, b) => a.Item2.CompareTo(b.Item2));
            return res;
        }

        private static string Describe(byte kind, GameObject go)
        {
            string s;
            if (kind == KBreak) s = go.activeSelf ? "whole" : "broken";
            else
            {
                var h = go.GetComponent<Harvestable>();
                s = h == null ? "?" : h.m_Harvested ? "harvested(back_at=" + h.m_RefreshTime.ToString("0.0", Inv) + ")" : "ready";
            }
            var r = RefOf(kind, go);
            foreach (var c in _claims) if (c.Scene == _scene && Same(c.R, r)) s += $",held_by_{c.By}";
            foreach (var kv in _friends) if (kv.Value.Scene == _scene && Same(kv.Value.R, r)) s += $",player_{kv.Key}_at_it";
            if (_remoteDone.Contains(go.GetInstanceID())) s += ",by_a_friend";
            if (FindLedger(_scene, r) is Entry e) s += $",known_done_by_{e.By}";
            return s;
        }

        private static GameObject Resolve(byte kind, string what, bool wantWhole, out string why)
        {
            why = null;
            what = (what ?? "nearest").Trim();
            string low = what.ToLowerInvariant();
            if (what.StartsWith("#") && int.TryParse(what.Substring(1), out int n))
            {
                var l = _lastList[kind];
                if (n < 1 || n > l.Count || l[n - 1] == null) { why = $"no #{n} in the last list"; return null; }
                return l[n - 1];
            }
            if (low == "held" || low == "last")
            {
                Ref want = default; bool have = false;
                if (low == "held")
                {
                    foreach (var kv in _friends)
                        if (kv.Value.Scene == _scene && kv.Value.R.Kind == kind && Now - kv.Value.At <= ClaimTimeout) { want = kv.Value.R; have = true; break; }
                    if (!have && _net.Mode == NetMode.Host)
                        foreach (var c in _claims)
                            if (c.By != _net.LocalId && c.Scene == _scene && c.R.Kind == kind) { want = c.R; have = true; break; }
                    if (!have) { why = $"no friend is at a {KindName(kind)} object here"; return null; }
                }
                else
                {
                    if (!_hasLastDone || _lastDoneRef.Kind != kind) { why = $"no {KindName(kind)} object done here yet"; return null; }
                    want = _lastDoneRef; have = true;
                }
                var go = Find(want, Candidates(kind), out float nearest);
                if (go == null) why = $"{want.Key} is not in this game (nearest of that kind {(nearest < 0 ? "none" : nearest.ToString("0.00", Inv) + " m")})";
                return go;
            }
            var near = Near(kind, low == "nearest" ? 25f : 500f);
            foreach (var (go, d) in near)
            {
                if (low == "nearest") { if (wantWhole && IsDone(kind, go)) continue; return go; }
                var r = RefOf(kind, go);
                if (string.Equals(r.Key, what, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Guid, what, StringComparison.OrdinalIgnoreCase)) return go;
            }
            why = low == "nearest" ? $"no {(wantWhole ? "untouched " : "")}{KindName(kind)} object within 25 m" : $"no {KindName(kind)} object '{what}' within 500 m";
            return null;
        }

        private static string ClaimWord(Job job)
        {
            if (job == null) return "none";
            return job.State == StYours ? "yours" : job.State == StRefused ? (job.Gone ? "done, by player " : "taken by player ") + job.Holder : "pending";
        }

        private static string RecentRefusal(int iid) =>
            iid == _refusedIid && Now - _refusedAt < 5f ? (_refusedGone ? "done, by player " : "taken by player ") + _refusedBy : null;

        private static void TakeView()
        {
            var pm = GameManager.GetPlayerManagerComponent();
            if (pm != null && pm.IsInspectModeActive()) pm.OnPickupFromStandardGearItemInspection(); // the inspect view's "take", as the harness's pickup does
        }

        // ---------------- the commands ----------------
        private static TestHarness.Res Command(byte kind, string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
            try
            {
                if (sub == "state") return TestHarness.Ok(StateText() + " | " + ClaimsText());
                if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
                switch (sub)
                {
                    case "list":
                    {
                        float dist = a.Length > 1 && float.TryParse(a[1], NumberStyles.Float, Inv, out var d) ? d : 10f;
                        var near = Near(kind, dist);
                        var l = _lastList[kind]; l.Clear();
                        var sb = new StringBuilder($"n={near.Count} within {dist.ToString("0", Inv)} m (of {All(kind).Count} in {CoopMod.CurrentScene()})");
                        int i = 0;
                        foreach (var (go, dd) in near)
                        {
                            i++; l.Add(go);
                            var r = RefOf(kind, go);
                            string line = $"#{i} {r.Key} {r.Name.Replace(' ', '_')} {dd.ToString("0.0", Inv)}m {Describe(kind, go)}";
                            CoopMod.Log($"  {KindName(kind)} {line}");
                            if (i <= 8) sb.Append(" | ").Append(line);
                        }
                        return TestHarness.Ok(sb.ToString());
                    }
                    case "known":
                    {
                        if (_scene == null || !_ledger.TryGetValue(_scene, out var list) || list.Count == 0) return TestHarness.Ok($"nothing known as done in {_scene ?? "-"}");
                        var sb = new StringBuilder($"{list.Count} known as done in {_scene}");
                        int n = 0;
                        foreach (var e in list)
                        {
                            if (e.R.Kind != kind) continue;
                            if (++n <= 10) sb.Append($" | {e.R.Key} by {e.By} {(Now - e.RealAt).ToString("0", Inv)}s ago flags={e.Flags}");
                        }
                        return TestHarness.Ok(sb.Append($" ({n} of kind {KindName(kind)})").ToString());
                    }
                    case "release":
                    {
                        if (_job == null) return TestHarness.Ok("nothing held");
                        string k = _job.R.Key; EndJob("test release");
                        return TestHarness.Ok("let go of " + k);
                    }
                    case "take":
                    case "putback":
                    {
                        if (kind != KPlant) return TestHarness.Fail("only for plants");
                        var pm = GameManager.GetPlayerManagerComponent();
                        if (pm == null || !pm.IsInspectModeActive()) return TestHarness.Fail("no inspect view is open");
                        bool fromPlant = pm.m_InspectingFromHarvestable;
                        if (sub == "take") TakeView();
                        else { if (!fromPlant) return TestHarness.Fail("the inspect view is not a harvest's"); pm.OnPutBackFromHarvestableInspection(); }
                        int sent0 = Sent[KPlant], back0 = PutBack;
                        return TestHarness.Until(3f, () => _picked.Count == 0, ok => TestHarness.Ok($"{sub}: harvest view of a plant={fromPlant} told={Sent[KPlant] - sent0} put_back={PutBack - back0} waiting={_picked.Count}"), 0.2f);
                    }
                    case "check":
                    {
                        var go = Resolve(kind, a.Length > 1 ? a[1] : "last", false, out string why);
                        if (go == null) return TestHarness.Fail(why);
                        var r = RefOf(kind, go);
                        return TestHarness.Ok($"{r.Key} state={Describe(kind, go)} save: {SaveCheck(kind, go, false)}");
                    }
                    case "do": case "claim": case "open": case "hold":
                    {
                        if (!_live) return TestHarness.Fail("no shared world is being played here");
                        if (sub != "claim") { string blocked = TestHarness.GuardBlocked(); if (blocked != null) return TestHarness.Fail(blocked); }
                        var go = Resolve(kind, a.Length > 1 ? a[1] : "nearest", sub != "claim", out string why);
                        if (go == null) return TestHarness.Fail(why);
                        var r = RefOf(kind, go);
                        int iid = go.GetInstanceID();
                        if (sub != "claim" && IsDone(kind, go)) return TestHarness.Fail($"{r.Key} is already {(kind == KBreak ? "broken down" : "harvested")}");
                        var bd = kind == KBreak ? go.GetComponent<BreakDown>() : null;
                        var plant = kind == KPlant ? go.GetComponent<Harvestable>() : null;
                        if (bd == null && plant == null) return TestHarness.Fail("the object has lost its component");
                        if (sub == "open")
                        {
                            if (kind != KBreak) return TestHarness.Fail("use plant hold for plants");
                            // the player's own way in: the game opens its panel (or our check refuses it); all after that is the real path
                            bool opened = bd.PerformInteraction();
                            return TestHarness.Later(1.5f, () =>
                            {
                                bool open = PanelOn(bd, out bool breaking);
                                var j = _job;
                                string st = j != null && j.Iid == iid ? ClaimWord(j) : RecentRefusal(iid) ?? "no job";
                                return TestHarness.Ok($"{r.Key} interaction={opened} panel={(open ? "open" : "closed")} breaking={breaking} claim={st}");
                            });
                        }
                        if (sub == "hold")
                        {
                            if (kind != KPlant) return TestHarness.Fail("use bd open for break-down objects");
                            HarvestableInteraction hi = null;
                            try { hi = go.GetComponent<HarvestableInteraction>(); } catch { }
                            if (hi == null) return TestHarness.Fail("the plant has no hold interaction");
                            // the player's own way in; without a button held down the game ends the hold again by itself
                            bool began = hi.PerformHold();
                            return TestHarness.Later(1f, () =>
                            {
                                var j = _job;
                                string st = j != null && j.Iid == iid ? ClaimWord(j) : RecentRefusal(iid) ?? "no job";
                                return TestHarness.Ok($"{r.Key} hold={began} claim={st}");
                            });
                        }
                        float secs = sub == "claim" ? (a.Length > 2 && float.TryParse(a[2], NumberStyles.Float, Inv, out var s) ? s : 15f) : 6f;
                        LocalStart(kind, bd, plant, null, true, secs);
                        var job = _job;
                        if (job == null) return TestHarness.Fail("the claim could not be started");
                        return TestHarness.Until(AnswerWait + 1f, () => _job != job || job.State != StPending, _ =>
                        {
                            string verdict = _job != job ? "dropped" : ClaimWord(job);
                            if (sub == "claim") return TestHarness.Ok($"{r.Key} verdict={verdict}{(job.State == StYours && _job == job ? $" (held for {secs.ToString("0", Inv)} s)" : "")}");
                            if (_job != job || job.State != StYours) { if (_job == job) EndJob("test"); return TestHarness.Fail($"{r.Key} not done: {verdict}"); }
                            int before = Sent[kind];
                            // complete it as this player would: the game's own completion method (materials and all)
                            if (kind == KBreak)
                            {
                                bd.DoBreakDown(true);
                                if (go.activeSelf) { EndJob("test"); return TestHarness.Fail($"{r.Key}: DoBreakDown(true) left it whole"); }
                                LocalDone(KBreak, go, 0f, false); // told by the hook already; this only covers a missing hook
                                return TestHarness.Ok($"{r.Key} done=True sent={Sent[kind] - before} ({r.Name.Replace(' ', '_')})");
                            }
                            plant.Harvest();
                            if (!plant.m_Harvested && !Watching(iid)) { EndJob("test"); return TestHarness.Fail($"{r.Key}: Harvest() left the plant unharvested"); }
                            if (!Watching(iid))
                            {
                                // the hook did not see it: wait for the inspect view like the hook would
                                Watch(plant, go, iid, job.R, Now);
                            }
                            // the inspect view (if the game opens one) is closed with "take", as a player would; a second item opens it again
                            float lastTake = Now;
                            return TestHarness.Until(8f, () =>
                            {
                                if (InspectingPlant() && Now - lastTake > 0.7f) { lastTake = Now; TakeView(); }
                                return !Watching(iid);
                            }, ok => ok && Sent[kind] > before
                                ? TestHarness.Ok($"{r.Key} done=True sent={Sent[kind] - before} ({r.Name.Replace(' ', '_')})")
                                : TestHarness.Fail($"{r.Key}: not told (put back={PutBack}, still waiting={Watching(iid)}, harvested={SafeHarvested(plant)})"), 0.2f);
                        }, 0.1f);
                    }
                    default:
                        return TestHarness.Fail("use: list [dist] | do <target> | claim <target> [seconds] | release | open <target> (bd) | hold <target> (plant) | take | putback | check <target> | known | state; target = nearest | #n | held | last | key");
                }
            }
            catch (Exception e) { return TestHarness.Fail("error: " + e.Message); }
        }

        private static bool SafeHarvested(Harvestable h)
        {
            try { return h != null && h.m_Harvested; } catch { return false; }
        }

        /// <summary>The last object done in this place (sent or applied), for the "last" target of the test commands.</summary>
        private static void NoteLastDone(in Ref r) { _lastDoneRef = r; _hasLastDone = true; }
    }
}
