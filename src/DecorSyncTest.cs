using System;
using System.Collections.Generic;
using System.Globalization;
using Il2Cpp;
using Il2CppTLD.Placement;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Test commands and the state dump line of the decoration sync (wp18), so the owner's scripts can check it on two
    /// games without a person arranging furniture:
    ///   decor                      state (same as the "decor:" line of the state dump)
    ///   decor list [radius]        nearby pieces, numbered by distance; the commands below take that number or a guid (start)
    ///   decor move n dx dz         move piece n by dx/dz metres, as if the player had moved it (friends must follow)
    ///   decor stow n               the game's own "into the bag" for piece n (friends must see it disappear)
    ///   decor hide n / show n      hide piece n here and tell the friends (the receiving side alone) / bring it back
    ///   decor place n|name         test mode: build a NEW copy of that kind of piece in front of the player (friends build it too)
    ///   decor claim n / release    ask the host for piece n as if it were picked up / let go
    ///   decor junk                 clear this place's clutter the game's way (customise mode R)
    ///   decor sum [radius]         count and hash of the pieces here (compare the two games: equal = same arrangement)
    ///   decor find guid            where that piece is here
    /// </summary>
    internal static partial class DecorSync
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly List<(string Guid, DecorationItem Di, Placeable P)> _listed = new();
        private static string _testClaim;

        private static void RegisterCommands()
        {
            TestHarness.Register("decor", Command);
        }

        internal static string StateLine()
        {
            string friends = "";
            foreach (var kv in _friendsCustom) friends += (friends.Length > 0 ? "," : "") + kv.Key + "@" + kv.Value;
            string holding = _heldGuid != null ? $"{ShortName(_heldName)}:{Short(_heldGuid)}{(_heldDenied ? "(denied)" : "")}" : "-";
            return $"hooks={HooksOk}/{HooksAll} custom={(_customizing ? "on" : "off")} friends_custom=[{friends}] holding={holding} " +
                   $"sent={Sent} recv={Received} applied={Applied} created={Created} create_failed={CreateFailed} hidden={Hidden} removed={Removed} " +
                   $"not_found={NotFound} deferred={Deferred} conflicts={Conflicts} box={BoxOps} junk={JunkOps} repairs={Repairs} " +
                   $"gear_sent={GearSent} gear_moved={GearMoved} drops_blocked={DropsBlocked} " +
                   $"claims(asked={ClaimsAsked} granted={ClaimsGranted} denied={ClaimsDenied} cancelled={Cancelled} table={_claims.Count}) " +
                   $"known={_known.Count} watches={_watch.Count} hidden_now={_hidden.Count} errors={Errors} last={Last} last_error={LastError}";
        }

        private static TestHarness.Res Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "state";
            try
            {
                switch (sub)
                {
                    case "state": return TestHarness.Ok(StateLine());
                    case "list": return List(a.Length > 1 ? F(a[1], 15f) : 15f);
                    case "move": return Move(a);
                    case "stow": return Stow(a);
                    case "hide": return HideCmd(a);
                    case "show": return ShowCmd(a);
                    case "place": return PlaceCmd(a);
                    case "claim": return ClaimCmd(a);
                    case "release": return ReleaseCmd();
                    case "junk": return JunkCmd();
                    case "sum": return Sum(a.Length > 1 ? F(a[1], 60f) : 60f);
                    case "find": return Find(a);
                    default: return TestHarness.Fail("usage: decor [state|list [r]|move n dx dz|stow n|hide n|show n|place n|claim n|release|junk|sum [r]|find guid]");
                }
            }
            catch (Exception e) { return TestHarness.Fail(sub + ": " + e.Message); }
        }

        private static float F(string s, float def) => float.TryParse(s, NumberStyles.Float, Inv, out var v) ? v : def;

        private static Vector3 Me()
        {
            try { var t = GameManager.GetPlayerTransform(); return t != null ? t.position : Vector3.zero; } catch { return Vector3.zero; }
        }

        private static string StateName(Placeable p)
        {
            var st = StateOf(p);
            return st.HasValue ? st.Value.ToString() : "?";
        }

        private static TestHarness.Res List(float radius)
        {
            _listed.Clear();
            var me = Me();
            var rows = new List<(float D, string Guid, DecorationItem Di, Placeable P)>();
            ForEachPiece((g, p, di) =>
            {
                float d = Vector3.Distance(me, Tr(di, p).position);
                if (d <= radius) rows.Add((d, g, di, p));
            });
            rows.Sort((x, y) => x.D.CompareTo(y.D));
            int n = 0;
            foreach (var r in rows)
            {
                _listed.Add((r.Guid, r.Di, r.P));
                var pos = Tr(r.Di, r.P).position;
                CoopMod.Log($"DECOR {n}: {ShortName(FullName(r.Di))} guid={r.Guid} d={r.D:0.0} pos={pos.x:0.00},{pos.y:0.00},{pos.z:0.00} active={r.Di.gameObject.activeInHierarchy} state={StateName(r.P)} addr={(string.IsNullOrEmpty(AddrOf(r.P)) ? "-" : "yes")}{(_hidden.ContainsKey(r.Guid) ? " hidden-for-friend" : "")}");
                n++;
            }
            return TestHarness.Ok($"{n} piece(s) within {radius:0} m (listed in the log as DECOR lines; customise={(_customizing ? "on" : "off")})");
        }

        /// <summary>A piece by its number in the last 'decor list' (numbers differ between the two games) or by its guid (or the guid's start).</summary>
        private static bool Pick(string[] a, int at, out (string Guid, DecorationItem Di, Placeable P) item, out string why)
        {
            item = default; why = null;
            if (a.Length <= at) { why = "give the number from 'decor list' or a guid"; return false; }
            if (a[at].Length >= 6 || !int.TryParse(a[at], NumberStyles.Integer, Inv, out var n))
            {
                string want = a[at];
                (string, DecorationItem, Placeable) found = default; bool hit = false;
                ForEachPiece((g, p, di) => { if (!hit && g.StartsWith(want, StringComparison.OrdinalIgnoreCase)) { found = (g, di, p); hit = true; } });
                if (!hit) { why = $"no piece with guid {want} here"; return false; }
                item = found;
                return true;
            }
            if (_listed.Count == 0) List(15f);
            if (n < 0 || n >= _listed.Count) { why = $"no piece {n} (list has {_listed.Count})"; return false; }
            item = _listed[n];
            if (!Alive(item.Di)) { why = "that piece is gone"; return false; }
            if (string.IsNullOrEmpty(item.Guid)) { why = "that piece has no guid"; return false; }
            return true;
        }

        private static TestHarness.Res Move(string[] a)
        {
            if (!Pick(a, 1, out var it, out var why)) return TestHarness.Fail(why);
            float dx = a.Length > 2 ? F(a[2], 0.5f) : 0.5f, dz = a.Length > 3 ? F(a[3], 0f) : 0f;
            string scene = CoopMod.CurrentScene();
            var t = Tr(it.Di, it.P);
            var from = t.position;
            t.position = from + new Vector3(dx, 0f, dz);
            Sectors(it.Di, true);
            if (_knownScene == scene) Remember(it.Guid, it.Di, it.P);
            if (!Shared()) return TestHarness.Ok($"moved {ShortName(FullName(it.Di))} here only (no shared world: nothing sent)");
            SendPiece(OpPlaced, scene, it.Guid, it.Di, it.P, from);
            var p = t.position;
            return TestHarness.Ok($"moved {ShortName(FullName(it.Di))} {Short(it.Guid)} to {p.x:0.00},{p.y:0.00},{p.z:0.00} and told the friends");
        }

        private static TestHarness.Res Stow(string[] a)
        {
            var guard = TestHarness.GuardBlocked();
            if (guard != null) return TestHarness.Fail(guard);
            if (!Pick(a, 1, out var it, out var why)) return TestHarness.Fail(why);
            var inv = GameManager.GetInventoryComponent();
            if (inv == null) return TestHarness.Fail("no inventory");
            bool allowed = true;
            try { allowed = it.Di.AllowedInInventory(); } catch { }
            if (!allowed) return TestHarness.Fail($"{ShortName(FullName(it.Di))} cannot go into the bag (game rule)");
            // the game's own way into the bag; the real test is stowing by hand in customise mode, this imitates its end
            inv.AddDecoration(it.Di, PlayerManager.InventoryInstantiateFlags.None);
            var di = it.Di; var p = it.P; string g = it.Guid;
            bool completed = false;
            try
            {
                // if that alone left it standing in the world, hand it to the player the way the placement manager does
                if (Alive(di) && di.gameObject.activeInHierarchy && Alive(p) && StateOf(p) != PlacementState.OnPlayer) { PlaceableManager.MoveToPlayer(p); completed = true; }
            }
            catch (Exception e) { CoopMod.Log("Decor test: MoveToPlayer: " + e.Message); }
            return TestHarness.Until(3f, () => !Alive(di) || inv.DecorationInInventory(di), ok =>
            {
                bool active = Alive(di) && di.gameObject.activeInHierarchy;
                return ok ? TestHarness.Ok($"{ShortName(FullName(di))} {Short(g)} in the bag (state {StateName(p)}, still shown in the world: {active}, manager move needed: {completed}); friends were told: {Last}")
                          : TestHarness.Fail($"not in the bag after 3 s (state {StateName(p)})");
            });
        }

        private static TestHarness.Res HideCmd(string[] a)
        {
            if (!Pick(a, 1, out var it, out var why)) return TestHarness.Fail(why);
            string scene = CoopMod.CurrentScene();
            if (it.P == null) return TestHarness.Fail("that piece has no placeable");
            var from = Tr(it.Di, it.P).position;
            Applying = true;
            try { Hide(it.Guid, it.P, it.Di, scene); } finally { Applying = false; } // kept in the hidden list (as on the friends' games) until 'decor show'
            Forget(it.Guid, true);
            if (!Shared()) return TestHarness.Ok($"hidden {ShortName(FullName(it.Di))} here only (no shared world)");
            SendGone(OpGone, scene, it.Guid, FullName(it.Di), AddrOf(it.P), from);
            return TestHarness.Ok($"hidden {ShortName(FullName(it.Di))} {Short(it.Guid)} and told the friends (they hide it too)");
        }

        private static TestHarness.Res ShowCmd(string[] a)
        {
            if (!Pick(a, 1, out var it, out var why)) return TestHarness.Fail(why);
            if (it.P == null) return TestHarness.Fail("that piece has no placeable");
            string scene = CoopMod.CurrentScene();
            var t = Tr(it.Di, it.P);
            var op = new Op { Actor = Net.LocalId, Scene = scene, Kind = OpPlaced, Guid = it.Guid, Name = FullName(it.P), Pos = t.position, Rot = t.rotation, Scale = t.localScale };
            Applying = true;
            try { Place(it.P, it.Di, op); } finally { Applying = false; }
            Remember(it.Guid, it.Di, it.P);
            if (!Shared()) return TestHarness.Ok($"shown {ShortName(FullName(it.Di))} here only (no shared world)");
            SendPiece(OpPlaced, scene, it.Guid, it.Di, it.P, Vector3.zero);
            return TestHarness.Ok($"shown {ShortName(FullName(it.Di))} {Short(it.Guid)} again and told the friends");
        }

        private static TestHarness.Res PlaceCmd(string[] a)
        {
            if (!CoopMod.AllowVersionMismatch) return TestHarness.Fail("test mode only (it makes a new piece)");
            if (a.Length < 2) return TestHarness.Fail("decor place <n from list | name part>");
            (string Guid, DecorationItem Di, Placeable P) src = default;
            if (int.TryParse(a[1], NumberStyles.Integer, Inv, out _)) { if (!Pick(a, 1, out src, out var why)) return TestHarness.Fail(why); }
            else
            {
                var list = DecorationItem.s_DecorationItems;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var di = list[i];
                    if (!Alive(di) || FullName(di).IndexOf(a[1], StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var p = PlaceableOf(di);
                    if (string.IsNullOrEmpty(AddrOf(p))) continue;
                    src = (GuidOf(di, p), di, p); break;
                }
                if (src.Di == null) return TestHarness.Fail($"no piece named like '{a[1]}' with an addressable here");
            }
            string addr = AddrOf(src.P);
            if (string.IsNullOrEmpty(addr)) return TestHarness.Fail("that piece has no addressable to build from");
            var me = GameManager.GetPlayerTransform();
            if (me == null) return TestHarness.Fail("no player");
            string scene = CoopMod.CurrentScene();
            var op = new Op
            {
                Actor = Net.LocalId, Scene = scene, Kind = OpPlaced, Guid = Guid.NewGuid().ToString(), Name = ItemSync.PrefabName(src.Di.gameObject) + " (PLACED)", Addr = addr,
                Pos = me.position + me.forward * 1.5f, Rot = Quaternion.Euler(0f, me.eulerAngles.y + 180f, 0f), Scale = src.Di.transform.localScale,
            };
            Placeable made;
            Applying = true;
            try { made = Create(op); } finally { Applying = false; }
            string g = op.Guid;
            return TestHarness.Until(4f, () => FindPlaceable(g, null, Vector3.zero, false) != null, ok =>
            {
                if (!ok) return TestHarness.Fail($"the game did not build {ShortName(op.Name)} from its addressable");
                var p = FindPlaceable(g, null, Vector3.zero, false);
                var di = DecoOf(p);
                if (di != null) { Applying = true; try { Place(p, di, op); } finally { Applying = false; } Remember(g, di, p); }
                if (Shared()) SendPiece(OpPlaced, scene, g, di, p, Vector3.zero);
                var pos = p.transform.position;
                return TestHarness.Ok($"built {ShortName(op.Name)} {Short(g)} at {pos.x:0.00},{pos.y:0.00},{pos.z:0.00} (decoration={(di != null)}, state {StateName(p)}){(Shared() ? "; friends told" : "")}");
            });
        }

        private static TestHarness.Res ClaimCmd(string[] a)
        {
            if (!Shared()) return TestHarness.Fail("not in a shared world");
            if (!Pick(a, 1, out var it, out var why)) return TestHarness.Fail(why);
            string g = it.Guid, scene = CoopMod.CurrentScene();
            if (_claims.TryGetValue(g, out var c0) && c0.By != Net.LocalId && Time.realtimeSinceStartup - c0.At < ClaimTtl) return TestHarness.Ok($"held by {NameOf(c0.By)} already (known here): refused at once");
            if (Net.Mode != NetMode.Host) _claims.Remove(g); // wait for the host's fresh answer, not an old note
            _testClaim = g;
            Ask(g, scene);
            return TestHarness.Until(3f, () => _claims.TryGetValue(g, out var c) && Time.realtimeSinceStartup - c.At < ClaimTtl, ok =>
            {
                if (!ok) return TestHarness.Fail("no answer from the host in 3 s");
                var c = _claims[g];
                return c.By == Net.LocalId ? TestHarness.Ok($"granted: {ShortName(FullName(it.Di))} {Short(g)} is ours (use 'decor release')")
                                           : TestHarness.Ok($"refused: {NameOf(c.By)} holds {Short(g)}");
            });
        }

        private static TestHarness.Res ReleaseCmd()
        {
            if (_testClaim == null) return TestHarness.Ok("nothing claimed by a test");
            string g = _testClaim; _testClaim = null;
            Release(g, CoopMod.CurrentScene());
            return TestHarness.Ok($"released {Short(g)}");
        }

        private static TestHarness.Res JunkCmd()
        {
            var jm = GameManager.GetJunkManager();
            if (jm == null) return TestHarness.Fail("no junk manager in this place");
            if (jm.m_ClearedJunk) return TestHarness.Ok("the clutter here is cleared already");
            bool can = false;
            try { can = jm.CanClearJunk(); } catch { }
            if (!can) return TestHarness.Fail("the game says the clutter cannot be cleared here now (customise mode in a safehouse?)");
            bool done = jm.MaybeClearJunk();
            return TestHarness.Ok($"cleared={done} (friends told: {Last})");
        }

        /// <summary>Count + hash of the pieces in the world here (guid, position to 5 cm): equal on both games = same arrangement.</summary>
        private static TestHarness.Res Sum(float radius)
        {
            var me = Me();
            var lines = new List<string>();
            int hidden = 0, off = 0;
            ForEachPiece((g, p, di) =>
            {
                var pos = Tr(di, p).position;
                if (Vector3.Distance(me, pos) > radius || InMyBag(di)) return;
                // hidden because a friend has it in the bag = not here (the friend's own game has it OnPlayer, left out too)
                if (_hidden.ContainsKey(g)) { hidden++; return; }
                // switched off by room culling or lying in a container: still here, counted the same on both games
                if (!di.gameObject.activeInHierarchy) off++;
                lines.Add($"{g}@{Mathf.RoundToInt(pos.x * 20)},{Mathf.RoundToInt(pos.y * 20)},{Mathf.RoundToInt(pos.z * 20)}");
            });
            lines.Sort(StringComparer.Ordinal);
            uint h = 2166136261u;
            foreach (var s in lines) foreach (char ch in s) { h ^= ch; h *= 16777619u; }
            return TestHarness.Ok($"pieces={lines.Count} hash={h:x8} hidden_for_friends={hidden} switched_off={off} radius={radius:0} scene={CoopMod.CurrentScene()}");
        }

        private static TestHarness.Res Find(string[] a)
        {
            if (a.Length < 2) return TestHarness.Fail("decor find <guid or its start>");
            string want = a[1];
            var list = DecorationItem.s_DecorationItems;
            for (int i = 0; list != null && i < list.Count; i++)
            {
                var di = list[i];
                if (!Alive(di)) continue;
                var p = PlaceableOf(di);
                string g = GuidOf(di, p);
                if (!g.StartsWith(want, StringComparison.OrdinalIgnoreCase)) continue;
                var pos = Tr(di, p).position;
                return TestHarness.Ok($"{ShortName(FullName(di))} {g} at {pos.x:0.00},{pos.y:0.00},{pos.z:0.00} active={di.gameObject.activeSelf} state={StateName(p)} in_my_bag={InMyBag(di)} hidden_for_friend={_hidden.ContainsKey(g)}");
            }
            var hp = FindPlaceable(want, null, Vector3.zero, false);
            if (hp != null) { var pos = hp.transform.position; return TestHarness.Ok($"{ShortName(FullName(hp))} (by the manager) at {pos.x:0.00},{pos.y:0.00},{pos.z:0.00} active={hp.gameObject.activeSelf} state={StateName(hp)}"); }
            return TestHarness.Ok($"{want}: not here");
        }

        // =====================================================================================================
        // the consistency audit (wp16), if it is in this build: the pieces here, so both games can be compared.
        // Looked up by reflection so this package builds and runs without it.
        // =====================================================================================================
        private static void FeedAudit()
        {
            try
            {
                // (integration) wp16 is merged: a direct call (by reflection, GetMethod met AddSection's two overloads and threw)
                Audit.AddSection("decor", AuditLines, 0.3f, 0f);
                CoopMod.Log("Decor: the consistency audit compares the decorations too");
            }
            catch (Exception e) { CoopMod.Log("Decor: the consistency audit could not be fed (" + e.Message + ")"); }
        }

        private static IEnumerable<string> AuditLines(string scene)
        {
            var outList = new List<string>();
            try
            {
                ForEachPiece((g, p, di) =>
                {
                    if (InMyBag(di) || _hidden.ContainsKey(g)) return;
                    var pos = Tr(di, p).position;
                    // a container inside a piece of furniture keeps its own guid: listed with it, so a mismatch shows
                    string box = "";
                    try { var c = di.GetComponentInChildren<Container>(true); if (c != null) box = " box=" + (ItemSync.GuidOf(c.gameObject) ?? "?"); } catch { }
                    // (integration) wp16's record format "id:<guid> <kind>@x,y,z[=value]", numbers in invariant culture (a Turkish
                    // game would write commas), so pieces pair by guid and a moved piece shows as "moved"
                    string at = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.00},{1:0.00},{2:0.00}", pos.x, pos.y, pos.z);
                    outList.Add($"id:{g} {ItemSync.PrefabName(di.gameObject)}@{at}" + (box.Length > 0 ? "=" + box.Trim() : ""));
                });
                outList.Sort(StringComparer.Ordinal);
            }
            catch (Exception e) { outList.Add("error " + e.Message); }
            return outList;
        }
    }
}
