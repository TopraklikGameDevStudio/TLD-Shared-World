using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;
using static TLDCoop.AuditCompare;

namespace TLDCoop
{
    /// <summary>
    /// wp16 — the test instrument: "are the worlds equal right now?"
    /// Each game writes a digest of the scene it stands in (ground items, containers, fires, carcasses, animals by kind,
    /// clock, weather, plus the sections other modules add with AddSection). A client sends its digest to the host; the
    /// host compares it with its own of the same scene and both log "AUDIT &lt;scene&gt;: OK" or the first differences of
    /// each section ("ground: GEAR_Stick x3 here, x4 on host"). Run from the host, every client in the host's scene is
    /// asked for its digest. Nothing here changes the world, and nothing runs until a test command asks
    /// (audit, auditwatch, invsum); the only per-frame work is noticing scene changes.
    /// How lines are written and compared: AuditCompare.cs.
    /// </summary>
    internal static class Audit
    {
        // ---------------- what other modules use ----------------
        /// <summary>
        /// Add a section to every audit: linesForScene(scene) lists what this module keeps in step in that scene.
        /// One string per thing, "key=value" (compared by key) or a plain "key" (compared as a set; duplicates count).
        /// A key "[id:&lt;guid&gt; ]kind@x,y,z" is a thing that lies somewhere: paired by id, else by kind within 1 m.
        /// Example (broken-down objects): "id:3f2a... BreakDown_Chair@12.30,0.00,5.20=gone". Called only while an
        /// audit runs, on the main thread; an exception is caught and shows as "#error=..." in that section.
        /// </summary>
        internal static void AddSection(string name, Func<string, IEnumerable<string>> linesForScene) => AddSection(name, linesForScene, 1f, 0f);

        /// <summary>The same, with the section's own distance (m) for pairing things by place and its tolerance for numbers in values.</summary>
        internal static void AddSection(string name, Func<string, IEnumerable<string>> linesForScene, float positionTolerance, float numberTolerance)
        {
            if (string.IsNullOrWhiteSpace(name) || linesForScene == null) return;
            var s = new Section { Name = SectionName(name), Lines = linesForScene, Rule = new Rule { PosTol = Mathf.Max(0f, positionTolerance), NumTol = Mathf.Max(0f, numberTolerance) } };
            for (int i = 0; i < _sections.Count; i++)
                if (_sections[i].Name == s.Name) { _sections[i] = s; CoopMod.Log($"Audit: section \"{s.Name}\" was added twice; the later one counts"); return; }
            _sections.Add(s);
        }

        // ---------------- sections ----------------
        private sealed class Section { public string Name; public Func<string, IEnumerable<string>> Lines; public Rule Rule; }

        // the built-in ones come first whatever order the modules install in
        private static readonly List<Section> _sections = new()
        {
            new Section { Name = "ground", Lines = GroundLines, Rule = new Rule { PosTol = 0.75f } },
            new Section { Name = "containers", Lines = ContainerLines, Rule = new Rule { PosTol = 0.6f } },
            new Section { Name = "fires", Lines = FireLines, Rule = new Rule { PosTol = 0.75f, NumTol = 0.5f } },        // hours of fuel: the host's beat every 15 s keeps them close
            new Section { Name = "carcasses", Lines = CarcassLines, Rule = new Rule { PosTol = 3f, NumTol = 0.3f } },    // a body falls a little differently in each game; kg of meat
            new Section { Name = "animals", Lines = AnimalLines, Rule = new Rule() },
            new Section { Name = "clock", Lines = ClockLines, Rule = new Rule { NumTol = 5f } },                         // game minutes: the clock is sent once a second
            new Section { Name = "weather", Lines = WeatherLines, Rule = new Rule() },
            new Section { Name = "selftest", Lines = SelfTestLines, Rule = new Rule() },                                  // empty unless "audit fake n": proves a difference is found
        };

        private static string SectionName(string n)
        {
            var sb = new StringBuilder();
            foreach (char c in n.Trim().ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.ToString();
        }

        private static Section FindSection(string name) { foreach (var s in _sections) if (s.Name == name) return s; return null; }
        private static string KnownSections() { var l = new List<string>(); foreach (var s in _sections) l.Add(s.Name); return string.Join(",", l); }

        private static bool InScene(GameObject go)
        {
            if (go == null) return false;
            var sc = go.scene;
            return sc.IsValid() && sc.name != "DontDestroyOnLoad";
        }

        private static bool Ours(GameObject go) { try { return (go.name ?? "").StartsWith("TLDCoop", StringComparison.Ordinal); } catch { return false; } }

        /// <summary>
        /// Lying loose in the scene — the same test as GroundSync's LooseItems (what the host's ground list is made of), minus the
        /// mod's own copies (names starting with "TLDCoop"). Items the game has switched off far from the player count (so two
        /// players standing apart still compare everything); one switched off within 40 m of this game's player is not lying in
        /// the world (hidden, held, in use) — the rule GroundSync uses when it makes the host's items on a client.
        /// </summary>
        internal static bool IsLoose(GearItem g, Vector3 me)
        {
            try
            {
                if (g == null || g.m_InPlayerInventory) return false;
                var go = g.gameObject;
                if (go == null || !InScene(go) || Ours(go) || Hidden(go, me)) return false;
                try
                {
                    // part of another item, stuck in an animal or a carcass (an arrow): it goes with that thing
                    var t = go.transform.parent;
                    if (t != null && (t.GetComponentInParent<GearItem>() != null || t.GetComponentInParent<BaseAi>() != null || t.GetComponentInParent<BodyHarvest>() != null)) return false;
                }
                catch { }
                try { if (g.IsInsideContainer()) return false; } catch { }
                // not lying there for anybody to pick up (the same exclusions as wp9's item sync): the game's first-person stand-in for
                // something carried, a collectible every player keeps for himself, an arrow in an animal, a carried travois or body
                try { if (g.IsDummy()) return false; } catch { }
                try { if (g.m_NarrativeCollectibleItem != null) return false; } catch { }
                try { var a = g.m_ArrowItem; if (a != null && a.m_EmbeddedInAi != null) return false; } catch { }
                try { var bc = g.GetComponent<Il2CppTLD.BigCarry.BigCarryItem>(); if (bc != null && bc.IsCarried) return false; } catch { }
                try { if (NotLoose(g)) return false; } catch { }
                return ItemSync.PrefabName(go).Length > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// More things the item sync does not treat as loose ground items (items another module owns: a pot on a stove, ...).
        /// The lead points this at wp9's check when merging: Audit.NotLoose = ItemSync.OwnedElsewhere;
        /// </summary>
        internal static Func<GearItem, bool> NotLoose = g => false;

        private const float HiddenNear = 40f;

        /// <summary>Switched off right next to this game's player: not part of the world now (see IsLoose).</summary>
        private static bool Hidden(GameObject go, Vector3 me)
        {
            try { return !go.activeInHierarchy && (go.transform.position - me).sqrMagnitude < HiddenNear * HiddenNear; } catch { return false; }
        }

        private static Vector3 Me()
        {
            try { var t = GameManager.GetPlayerTransform(); if (t != null) return t.position; } catch { }
            return new Vector3(0f, -100000f, 0f); // nowhere: nothing counts as "right next to the player"
        }

        private static IEnumerable<string> GroundLines(string scene)
        {
            var lines = new List<string>();
            var units = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var me = Me();
            foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>(true))
            {
                string prefab, guid; int u; Vector3 p;
                try
                {
                    if (!IsLoose(g, me)) continue;
                    var go = g.gameObject;
                    prefab = CleanKey(ItemSync.PrefabName(go));
                    u = ItemSync.UnitsOf(g);
                    guid = ItemSync.GuidOf(go);
                    p = go.transform.position;
                }
                catch { continue; }
                units[prefab] = (units.TryGetValue(prefab, out var n) ? n : 0) + u;
                lines.Add(Key(guid, prefab, p.x, p.y, p.z) + (u != 1 ? "=x" + u : ""));
            }
            // per kind: how many of it lie here (stack units added up), so "x3 here, x4 on host" comes first
            foreach (var kv in units) lines.Add(kv.Key + "=x" + kv.Value);
            return lines;
        }

        private static IEnumerable<string> ContainerLines(string scene)
        {
            var lines = new List<string>();
            int searched = 0;
            var me = Me();
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Container>(true))
            {
                try
                {
                    if (c == null) continue;
                    var go = c.gameObject;
                    if (!InScene(go) || Ours(go) || Hidden(go, me)) continue;
                    bool insp = false; try { insp = c.m_Inspected; } catch { }
                    // an unsearched container has not rolled its loot yet: only "searched or not" can be compared
                    string value = insp ? "[" + ContainerItems(c) + "]" : "unsearched";
                    if (insp) searched++;
                    var p = go.transform.position;
                    lines.Add(Key(ItemSync.GuidOf(go), ItemSync.PrefabName(go), p.x, p.y, p.z) + "=" + value);
                }
                catch { }
            }
            lines.Add("#searched=" + searched);
            return lines;
        }

        /// <summary>What a container holds, sorted: "GEAR_Cloth,GEAR_Matches x3,GEAR_Can x?" (x? = known by name only, not made yet).</summary>
        internal static string ContainerItems(Container c)
        {
            var parts = new List<string>();
            foreach (var (name, units) in ContainerContents(c)) parts.Add(CleanKey(name) + (units < 0 ? " x?" : units != 1 ? " x" + units : ""));
            parts.Sort(StringComparer.Ordinal);
            return string.Join(",", parts);
        }

        /// <summary>Contents as the container sync reads them: the items the game has made, plus entries known only by name (units -1).</summary>
        private static List<(string Name, int Units)> ContainerContents(Container c)
        {
            var list = new List<(string, int)>();
            var inst = new Il2CppSystem.Collections.Generic.List<GearItem>();
            try { c.GetItems(inst); } catch { }
            for (int i = 0; i < inst.Count; i++)
            {
                try { var g = inst[i]; if (g != null) list.Add((ItemSync.PrefabName(g.gameObject), ItemSync.UnitsOf(g))); } catch { }
            }
            try
            {
                var items = c.m_Items;
                for (int i = 0; items != null && i < items.Count; i++)
                {
                    var e = items[i];
                    if (e != null && e.m_GearItem == null && !string.IsNullOrEmpty(e.m_GearItemName)) list.Add((ItemSync.PrefabName2(e.m_GearItemName), -1));
                }
            }
            catch { }
            return list;
        }

        private static IEnumerable<string> FireLines(string scene)
        {
            var lines = new List<string>();
            int all = 0, lit = 0;
            var me = Me();
            foreach (var f in UnityEngine.Object.FindObjectsOfType<Fire>(true))
            {
                try
                {
                    if (f == null) continue;
                    var go = f.gameObject;
                    if (!InScene(go) || Ours(go) || Hidden(go, me)) continue;
                    bool burning = false; try { burning = f.IsBurning(); } catch { }
                    float left = 0f; try { left = f.GetRemainingLifeTimeHours(); } catch { }
                    all++; if (burning) lit++;
                    var p = go.transform.position;
                    lines.Add(Key(ItemSync.GuidOf(go), ItemSync.PrefabName(go), p.x, p.y, p.z) + "=" + (burning ? "lit " + F(left, "0.0") + "h" : "out"));
                }
                catch { }
            }
            lines.Add("#fires=" + all);
            lines.Add("#lit=" + lit);
            return lines;
        }

        private static IEnumerable<string> CarcassLines(string scene)
        {
            var lines = new List<string>();
            var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var b in UnityEngine.Object.FindObjectsOfType<BodyHarvest>())
            {
                try
                {
                    // the carcass sync's own idea of a carcass (living animals carry this component too)
                    if (b == null || !ItemSync.TestIsCarcass(b)) continue;
                    try { var bc = b.GetComponent<Il2CppTLD.BigCarry.BigCarryItem>(); if (bc != null && bc.IsCarried) continue; } catch { } // on someone's shoulders: it moves with them
                    ItemSync.TestCarcassInfo(b, out var kind, out var meat, out var hide, out var gut, out var p);
                    kind = string.IsNullOrEmpty(kind) ? "?" : CleanKey(kind);
                    kinds[kind] = (kinds.TryGetValue(kind, out var n) ? n : 0) + 1;
                    lines.Add(Key(ItemSync.GuidOf(b.gameObject), kind, p.x, p.y, p.z) + $"=meat {F(meat, "0.0")}kg hide {hide} gut {gut}");
                }
                catch { }
            }
            foreach (var kv in kinds) lines.Add(kv.Key + "=x" + kv.Value);
            return lines;
        }

        private static IEnumerable<string> AnimalLines(string scene)
        {
            // by kind only: a friend's animals are puppets that trail the owner's by a moment, so places would always differ
            var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var ai in UnityEngine.Object.FindObjectsOfType<BaseAi>())
            {
                try
                {
                    if (ai == null || ai.GetAiMode() == AiMode.Dead) continue;
                    var k = CleanKey(ItemSync.TestKind(ai.gameObject));
                    kinds[k] = (kinds.TryGetValue(k, out var n) ? n : 0) + 1;
                }
                catch { }
            }
            var lines = new List<string>();
            int all = 0;
            foreach (var kv in kinds) { lines.Add(kv.Key + "=x" + kv.Value); all += kv.Value; }
            lines.Add("#alive=" + all);
            return lines;
        }

        private static int _fake;
        private static IEnumerable<string> SelfTestLines(string scene)
        {
            var l = new List<string>();
            for (int i = 1; i <= _fake; i++) l.Add("fake" + i + "=1");
            return l;
        }

        private static IEnumerable<string> ClockLines(string scene) => new[] { "minutes=" + F(GameManager.GetUniStorm().GetElapsedHours() * 60f, "0.0") };
        private static IEnumerable<string> WeatherLines(string scene) => new[] { "stage=" + GameManager.GetUniStorm().GetWeatherStage() };

        // ---------------- building a digest ----------------
        private const int MaxLinesPerSection = 20000;  // a runaway section cannot flood the digest
        internal static float LastBuildMs; internal static int LastBuildLines;

        private static Digest Build(string scene, HashSet<string> only)
        {
            var sw = Stopwatch.StartNew();
            var d = new Digest { Scene = scene };
            foreach (var s in _sections.ToArray())
            {
                if (only != null && !only.Contains(s.Name)) continue;
                var list = d.Section(s.Name);
                try
                {
                    var src = s.Lines(scene);
                    if (src != null)
                        foreach (var l in src)
                        {
                            if (string.IsNullOrEmpty(l)) continue;
                            if (list.Count >= MaxLinesPerSection) { list.Add("#truncated=1"); break; }
                            list.Add(CleanLine(l));
                        }
                }
                catch (Exception e)
                {
                    list.Clear();
                    list.Add("#error=" + CleanLine(e.GetType().Name + " " + e.Message));
                    Once("section " + s.Name, $"Audit: section {s.Name} failed here: {e}");
                }
                d.Total += list.Count;
            }
            LastBuildMs = (float)sw.Elapsed.TotalMilliseconds; LastBuildLines = d.Total;
            return d;
        }

        // ---------------- the messages ----------------
        private const byte FAsked = 1, FWatch = 2, FNotHere = 4, FNotReady = 8;
        private const byte Equal = 0, Differ = 1, HostElsewhere = 2, NotReady = 3, Unreadable = 4, NoAnswer = 6, Left = 7, NotThere = 8;
        private const int PartBytes = 30000;     // LiteNetLib's byte-array length is 16-bit: stay well below it
        private const int MaxBytes = 12 << 20;
        private const int MaxDiffsPerSection = 20;
        private const float ReadySeconds = 8f;    // a scene counts as settled this long after it was entered (queued changes, ground list)
        private const float AnswerSeconds = 15f;
        private const float ConfirmDelay = 3f;

        private static CoopMod _mod;
        private static Network Net => _mod.Net;
        private static int _nextId;
        internal static int DigestsSent, DigestsReceived, Comparisons, ComparedEqual, ComparedDiffer, NotCompared, BadMessages, Rounds;
        internal static long BytesSent;
        internal static string LastLine = "-";

        private static readonly HashSet<string> _said = new();
        private static void Once(string key, string line) { if (_said.Add(key)) CoopMod.Log(line + " (said once)"); }

        private sealed class Outcome
        {
            public int Id; public byte Pass; public bool Watch; public string Scene = "";
            public byte Peer; public string PeerName = "?";
            public byte Verdict; public string Info = "";
            public int LinesMine, LinesTheirs; public float Distance = -1f;
            public readonly List<(string Name, int Count)> Counts = new();  // every difference per section
            public readonly List<Diff> Diffs = new();                        // the first MaxDiffsPerSection of each section
            public int Total;
            public bool Compared => Verdict == Equal || Verdict == Differ;
        }

        private sealed class Round
        {
            public int Id; public string Scene; public HashSet<string> Only; public string OnlyCsv = "";
            public byte Pass; public bool Watch; public float Started;
            public Digest Local;                                     // the host's own digest, made when it asked
            public readonly HashSet<byte> Awaiting = new();
            public readonly Dictionary<byte, Outcome> Outcomes = new();
        }
        private static readonly Dictionary<int, Round> _rounds = new();

        private sealed class Parts { public int Id; public byte From, Flags, Pass; public string Scene, Sections; public byte[][] Data; public int Have, Total; public float Started; }
        private static readonly Dictionary<long, Parts> _parts = new();

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += OnLeft;
            mod.Net.OnStopped += () => { _rounds.Clear(); _parts.Clear(); _watchRound = null; _watch.Clear(); };
            CoopMod.AddTick("Audit", Tick);
            TestHarness.Register("audit", CmdAudit);
            TestHarness.Register("auditwatch", CmdWatch);
            TestHarness.Register("invsum", CmdInvSum);
            TestHarness.AddState("audit", StateLine);
            CoopMod.Log($"Audit ready: sections {KnownSections()} (others are added by modules); commands audit, auditwatch, invsum");
            try { NetStats.Install(mod); } catch (Exception e) { CoopMod.Log("Net stats: " + e.Message); }
            try { Perf.Install(mod); } catch (Exception e) { CoopMod.Log("Perf: " + e.Message); }
        }

        private static int NewId() => (Net.LocalId << 24) | (++_nextId & 0xFFFFFF);

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.AuditDigest && msg != Msg.AuditResult && msg != Msg.AuditAsk) return;
            try
            {
                if (msg == Msg.AuditDigest) { if (Net.Mode == NetMode.Host) OnDigestPart(from, r); }
                else if (msg == Msg.AuditResult) { if (Net.Mode == NetMode.Client) OnResult(r); }
                else if (Net.Mode == NetMode.Client) OnAsk(r);
            }
            catch (Exception e) { BadMessages++; Once("bad " + msg, $"Audit: could not read {msg} from player {from}: {e.Message}"); }
        }

        private static void OnLeft(byte id)
        {
            foreach (var round in _rounds.Values)
                if (round.Awaiting.Remove(id)) round.Outcomes[id] = Missing(round, id, Left, "left the game during the audit");
            var gone = new List<long>();
            foreach (var kv in _parts) if (kv.Value.From == id) gone.Add(kv.Key);
            foreach (var k in gone) _parts.Remove(k);
        }

        // ---------------- client: send a digest, answer the host's ask ----------------
        private static void SendDigest(int id, byte flags, byte pass, string scene, string onlyCsv, Digest d)
        {
            var packed = Pack(d);
            int parts = Math.Max(1, (packed.Length + PartBytes - 1) / PartBytes);
            for (int p = 0; p < parts; p++)
            {
                int off = p * PartBytes, len = Math.Min(PartBytes, packed.Length - off);
                var w = Net.Begin(Msg.AuditDigest);
                w.Put(id); w.Put(flags); w.Put(pass); w.Put(scene ?? ""); w.Put(onlyCsv ?? "");
                w.Put((ushort)p); w.Put((ushort)parts); w.Put(packed.Length);
                w.PutBytesWithLength(packed, off, (ushort)len);
                Net.Send(w, DeliveryMethod.ReliableOrdered);
            }
            DigestsSent++; BytesSent += packed.Length;
        }

        /// <summary>"I cannot answer that": no digest, only why (not in that scene: my scene).</summary>
        private static void SendNote(int id, byte flags, byte pass, string scene, string text)
        {
            var b = Encoding.UTF8.GetBytes(Short(text ?? "", 300));
            var w = Net.Begin(Msg.AuditDigest);
            w.Put(id); w.Put(flags); w.Put(pass); w.Put(scene ?? ""); w.Put("");
            w.Put((ushort)0); w.Put((ushort)0); w.Put(b.Length);
            w.PutBytesWithLength(b, 0, (ushort)b.Length);
            Net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void OnAsk(NetDataReader r)
        {
            int id = r.GetInt(); byte flags = r.GetByte(); byte pass = r.GetByte(); string scene = r.GetString(); string only = r.GetString();
            byte reply = (byte)(FAsked | (flags & FWatch));
            string here = CoopMod.CurrentScene();
            if (here != scene && WorldSync.InGame()) { SendNote(id, (byte)(reply | FNotHere), pass, scene, here ?? "-"); return; }
            if (!Ready(out var why)) { SendNote(id, (byte)(reply | FNotReady), pass, scene, why); return; }
            SendDigest(id, reply, pass, scene, only, Build(scene, ParseOnly(only, out _)));
        }

        private static void OnResult(NetDataReader r)
        {
            var o = new Outcome { Peer = Protocol.HostId, PeerName = "host" };
            o.Id = r.GetInt(); o.Pass = r.GetByte(); o.Watch = (r.GetByte() & FWatch) != 0; o.Scene = r.GetString();
            o.Verdict = r.GetByte(); o.Info = r.GetString();
            o.LinesMine = r.GetInt(); o.LinesTheirs = r.GetInt(); o.Distance = r.GetFloat();
            int ns = r.GetByte();
            for (int i = 0; i < ns; i++) o.Counts.Add((r.GetString(), r.GetInt()));
            int nd = r.GetUShort();
            for (int i = 0; i < nd; i++)
            {
                var d = new Diff { Section = r.GetString(), What = r.GetString() };
                byte has = r.GetByte(); string client = r.GetString(), host = r.GetString(); d.Summary = r.GetBool();
                d.Mine = (has & 1) != 0 ? client : null;
                d.Theirs = (has & 2) != 0 ? host : null;
                o.Diffs.Add(d);
            }
            o.Total = r.GetInt();
            Count(o);
            if (!o.Watch) LogOutcome(o);
            if (_rounds.TryGetValue(o.Id, out var round) && round.Awaiting.Remove(Protocol.HostId)) round.Outcomes[Protocol.HostId] = o;
        }

        // ---------------- host: put a digest together, compare, answer ----------------
        private static void OnDigestPart(byte from, NetDataReader r)
        {
            int id = r.GetInt(); byte flags = r.GetByte(); byte pass = r.GetByte(); string scene = r.GetString(); string only = r.GetString();
            int part = r.GetUShort(), parts = r.GetUShort(); int total = r.GetInt();
            byte[] data = r.GetBytesWithLength() ?? Array.Empty<byte>();
            if (parts == 0)
            {
                // a client that was asked and cannot answer
                string text = Encoding.UTF8.GetString(data);
                string why = (flags & FNotHere) != 0 ? $"not in {scene} (in {text})" : text;
                byte verdict = (flags & FNotHere) != 0 ? NotThere : NotReady;
                if (_rounds.TryGetValue(id, out var round) && round.Awaiting.Remove(from))
                {
                    var o = Missing(round, from, verdict, why);
                    round.Outcomes[from] = o;
                }
                return;
            }
            if (parts > MaxBytes / PartBytes + 1 || part >= parts || total <= 0 || total > MaxBytes) throw new InvalidDataException($"digest part {part}/{parts} of {total} bytes");
            long key = ((long)from << 32) | (uint)id;
            if (!_parts.TryGetValue(key, out var a))
                _parts[key] = a = new Parts { Id = id, From = from, Flags = flags, Pass = pass, Scene = scene, Sections = only, Data = new byte[parts][], Total = total, Started = Time.realtimeSinceStartup };
            if (a.Data.Length != parts || part >= a.Data.Length) throw new InvalidDataException("digest parts do not match");
            if (a.Data[part] == null) { a.Data[part] = data; a.Have++; }
            if (a.Have < a.Data.Length) return;
            _parts.Remove(key);
            var packed = new byte[a.Total];
            int at = 0;
            foreach (var chunk in a.Data) { if (at + chunk.Length > packed.Length) throw new InvalidDataException("digest longer than announced"); Buffer.BlockCopy(chunk, 0, packed, at, chunk.Length); at += chunk.Length; }
            DigestsReceived++;
            Arrived(a, packed);
        }

        private static void Arrived(Parts a, byte[] packed)
        {
            bool asked = (a.Flags & FAsked) != 0;
            _rounds.TryGetValue(a.Id, out var round);
            var o = new Outcome { Id = a.Id, Pass = a.Pass, Watch = (a.Flags & FWatch) != 0, Scene = a.Scene, Peer = a.From, PeerName = PlayerName(a.From) };
            o.Distance = DistanceTo(a.From);
            Digest remote = null;
            try { remote = Unpack(a.Scene, packed); }
            catch (Exception e) { o.Verdict = Unreadable; o.Info = "could not read the digest: " + e.Message; }
            if (remote != null)
            {
                Digest local = null;
                if (asked && round != null) local = round.Local;
                else
                {
                    // the client asked on its own: compare only if this game stands in that scene and is settled there
                    string here = CoopMod.CurrentScene();
                    if (here != a.Scene) { o.Verdict = HostElsewhere; o.Info = $"the host is in {here ?? "a menu"}, not in {a.Scene}"; }
                    else if (!Ready(out var why)) { o.Verdict = NotReady; o.Info = "the host is not ready: " + why; }
                    else local = Build(a.Scene, ParseOnly(a.Sections, out _));
                }
                if (local != null) CompareInto(o, local, remote);
            }
            Count(o);
            if (!o.Watch) LogOutcome(o);
            SendResult(a.From, o);
            if (asked && round != null && round.Awaiting.Remove(a.From)) round.Outcomes[a.From] = o;
        }

        private static void CompareInto(Outcome o, Digest mine, Digest theirs)
        {
            o.LinesMine = mine.Total; o.LinesTheirs = theirs.Total;
            foreach (var name in mine.Names)
            {
                if (!theirs.Lines.TryGetValue(name, out var tl))
                {
                    // a section only one game has (another build of the mod): say so instead of comparing against nothing
                    o.Counts.Add((name, 1)); o.Total++;
                    o.Diffs.Add(new Diff { Section = name, What = "(whole section)", Mine = "made", Theirs = null, Summary = true });
                    continue;
                }
                var diffs = AuditCompare.Compare(name, FindSection(name)?.Rule, mine.Lines[name], tl);
                o.Counts.Add((name, diffs.Count)); o.Total += diffs.Count;
                for (int i = 0; i < diffs.Count && i < MaxDiffsPerSection; i++) o.Diffs.Add(diffs[i]);
            }
            foreach (var name in theirs.Names)
                if (!mine.Lines.ContainsKey(name))
                {
                    o.Counts.Add((name, 1)); o.Total++;
                    o.Diffs.Add(new Diff { Section = name, What = "(whole section)", Mine = null, Theirs = "made", Summary = true });
                }
            o.Verdict = o.Total == 0 ? Equal : Differ;
        }

        private static void SendResult(byte to, Outcome o)
        {
            var w = Net.Begin(Msg.AuditResult);
            w.Put(o.Id); w.Put(o.Pass); w.Put((byte)(o.Watch ? FWatch : 0)); w.Put(o.Scene ?? ""); w.Put(o.Verdict); w.Put(Short(o.Info, 400));
            w.Put(o.LinesTheirs); w.Put(o.LinesMine); w.Put(o.Distance);   // the client's lines, then the host's
            int ns = Math.Min(o.Counts.Count, 255);
            w.Put((byte)ns);
            for (int i = 0; i < ns; i++) { w.Put(o.Counts[i].Name); w.Put(o.Counts[i].Count); }
            int nd = Math.Min(o.Diffs.Count, 2000);
            w.Put((ushort)nd);
            for (int i = 0; i < nd; i++)
            {
                var d = o.Diffs[i];
                w.Put(d.Section ?? ""); w.Put(Short(d.What, 300));
                w.Put((byte)((d.Theirs != null ? 1 : 0) | (d.Mine != null ? 2 : 0)));  // 1 = the client has it, 2 = the host has it
                w.Put(Short(d.Theirs ?? "", 2000)); w.Put(Short(d.Mine ?? "", 2000)); w.Put(d.Summary);
            }
            w.Put(o.Total);
            Net.SendTo(to, w, DeliveryMethod.ReliableOrdered);
        }

        // ---------------- rounds (the game that runs the command) ----------------
        private static Round StartRound(string scene, HashSet<string> only, byte pass, bool watch, out string err)
        {
            err = null;
            var round = new Round { Id = NewId(), Scene = scene, Only = only, OnlyCsv = only == null ? "" : string.Join(",", only), Pass = pass, Watch = watch, Started = Time.realtimeSinceStartup };
            byte flags = (byte)(watch ? FWatch : 0);
            if (Net.Mode == NetMode.Client && Net.IsConnected)
            {
                SendDigest(round.Id, flags, pass, scene, round.OnlyCsv, Build(scene, only));
                round.Awaiting.Add(Protocol.HostId);
            }
            else if (Net.Mode == NetMode.Host)
            {
                var targets = PeersIn(scene);
                if (targets.Count == 0) { err = $"nobody else is in {scene}{Elsewhere()}"; return null; }
                round.Local = Build(scene, only);
                foreach (var id in targets)
                {
                    var w = Net.Begin(Msg.AuditAsk);
                    w.Put(round.Id); w.Put(flags); w.Put(pass); w.Put(scene); w.Put(round.OnlyCsv);
                    Net.SendTo(id, w, DeliveryMethod.ReliableOrdered);
                    round.Awaiting.Add(id);
                }
            }
            else { err = "not connected"; return null; }
            _rounds[round.Id] = round;
            Rounds++;
            return round;
        }

        private static bool Done(Round r) => r.Awaiting.Count == 0 || Time.realtimeSinceStartup - r.Started > AnswerSeconds;

        /// <summary>Whoever has not answered by now gets a "no answer" outcome; the round leaves the table.</summary>
        private static void Close(Round r)
        {
            foreach (var id in new List<byte>(r.Awaiting)) r.Outcomes[id] = Missing(r, id, NoAnswer, $"no answer within {AnswerSeconds:0} s");
            r.Awaiting.Clear();
            _rounds.Remove(r.Id);
        }

        private static Outcome Missing(Round r, byte id, byte verdict, string why)
        {
            var o = new Outcome { Id = r.Id, Pass = r.Pass, Watch = r.Watch, Scene = r.Scene, Peer = id, PeerName = PlayerName(id), Verdict = verdict, Info = why };
            Count(o);
            if (!r.Watch) LogOutcome(o);
            return o;
        }

        /// <summary>Host: the clients standing in that scene now (heard from in the last 5 s).</summary>
        private static List<byte> PeersIn(string scene)
        {
            var list = new List<byte>();
            foreach (var p in _mod.Players.Snapshot())
                if (p.HasState && p.Scene == scene && p.Age < 5f && Net.Remotes.TryGetValue(p.Id, out var ri) && ri.Welcomed) list.Add(p.Id);
            return list;
        }

        private static string Elsewhere()
        {
            var sb = new StringBuilder();
            foreach (var p in _mod.Players.Snapshot())
                if (p.HasState && Net.Remotes.ContainsKey(p.Id)) sb.Append(sb.Length == 0 ? " (" : ", ").Append(PlayerName(p.Id)).Append(" in ").Append(string.IsNullOrEmpty(p.Scene) ? "a menu" : p.Scene);
            return sb.Length == 0 ? "" : sb.Append(')').ToString();
        }

        /// <summary>Does anybody else stand in this scene right now (so a comparison means something)?</summary>
        private static bool Shared(string scene)
        {
            if (Net.Mode == NetMode.Host) return PeersIn(scene).Count > 0;
            if (Net.Mode != NetMode.Client || !Net.IsConnected) return false;
            foreach (var p in _mod.Players.Snapshot())
                if (p.Id == Protocol.HostId) return p.HasState && p.Scene == scene && p.Age < 5f;
            return false;
        }

        private static string PlayerName(byte id)
        {
            if (Net.Mode == NetMode.Client && id == Protocol.HostId) return "host";
            return Net.Remotes.TryGetValue(id, out var r) ? $"player {id} ({r.Name})" : $"player {id}";
        }

        private static float DistanceTo(byte id)
        {
            try
            {
                var me = GameManager.GetPlayerTransform();
                if (me != null && _mod.Players.TryGetState(id, out _, out var pos)) return Vector3.Distance(me.position, pos);
            }
            catch { }
            return -1f;
        }

        // ---------------- readiness ----------------
        private static string _scene;
        private static float _sceneSince, _nextLoadCheck;

        /// <summary>Settled in a shared scene: in a game, playing the shared world, not loading, and in this scene for a few seconds.</summary>
        private static bool Ready(out string why)
        {
            why = null;
            if (!WorldSync.InGame()) { why = "not in a game"; return false; }
            bool shared = false; try { shared = _mod.Items.SharedWorld; } catch { }
            if (!shared) { why = "not playing the shared world"; return false; }
            string scene = CoopMod.CurrentScene();
            if (string.IsNullOrEmpty(scene)) { why = "no scene"; return false; }
            if (WorldSync.Loading()) { why = "loading"; return false; }
            float age = Time.realtimeSinceStartup - _sceneSince;
            if (scene != _scene || age < ReadySeconds) { why = $"arrived in {scene} {F(scene != _scene ? 0f : age, "0")} s ago (waits {ReadySeconds:0} s)"; return false; }
            return true;
        }

        private static void Tick(string scene)
        {
            float now = Time.realtimeSinceStartup;
            if (scene != _scene) { _scene = scene; _sceneSince = now; }
            if (Net.Mode == NetMode.Off) return;
            // a load that keeps the scene's name (a reload) starts the settling time again too
            if (scene != null && now >= _nextLoadCheck) { _nextLoadCheck = now + 0.5f; try { if (WorldSync.Loading()) _sceneSince = now; } catch { } }
            if (_parts.Count > 0)
            {
                List<long> old = null;
                foreach (var kv in _parts) if (now - kv.Value.Started > 30f) (old ??= new List<long>()).Add(kv.Key);
                if (old != null) foreach (var k in old) { _parts.Remove(k); Once("parts", "Audit: a digest that never arrived in full was dropped"); }
            }
            if (_rounds.Count > 0)
            {
                // rounds nobody waits for any more (their command already gave up)
                List<int> old = null;
                foreach (var kv in _rounds) if (now - kv.Value.Started > 120f) (old ??= new List<int>()).Add(kv.Key);
                if (old != null) foreach (var k in old) _rounds.Remove(k);
            }
            WatchTick(scene, now);
        }

        // ---------------- logging ----------------
        private static void Count(Outcome o)
        {
            if (o.Verdict == Equal) { Comparisons++; ComparedEqual++; }
            else if (o.Verdict == Differ) { Comparisons++; ComparedDiffer++; }
            else NotCompared++;
            LastLine = $"{o.Scene} {(o.Verdict == Equal ? "OK" : o.Verdict == Differ ? o.Total + " difference(s)" : "not compared (" + o.Info + ")")} vs {o.PeerName} at {DateTime.Now:HH:mm:ss}";
        }

        private static string PassText(byte pass) => pass == 1 ? "pass 1 of 2" : pass == 2 ? "pass 2 of 2" : "single pass";

        private static string Counts(Outcome o)
        {
            var sb = new StringBuilder();
            foreach (var (n, c) in o.Counts) sb.Append(sb.Length > 0 ? "," : "").Append(n).Append(':').Append(c);
            return sb.ToString();
        }

        /// <summary>
        /// The grep-able lines: "AUDIT scene: OK vs peer [...]", "AUDIT scene: N difference(s) vs peer [...] sections=..." followed by
        /// "AUDIT scene | section: text" (at most 20 per section), or "AUDIT scene: NOT COMPARED vs peer: why [...]".
        /// </summary>
        private static void LogOutcome(Outcome o, string tag = "AUDIT")
        {
            string tail = $"[{PassText(o.Pass)}, id {o.Id}";
            if (o.Compared) tail += $", lines here {o.LinesMine} / there {o.LinesTheirs}";
            if (o.Distance >= 0f) tail += $", {F(o.Distance, "0")} m apart";
            tail += "]";
            if (o.Verdict == Equal) { CoopMod.Log($"{tag} {o.Scene}: OK vs {o.PeerName} {tail}"); return; }
            if (o.Verdict != Differ) { CoopMod.Log($"{tag} {o.Scene}: NOT COMPARED vs {o.PeerName}: {o.Info} {tail}"); return; }
            CoopMod.Log($"{tag} {o.Scene}: {o.Total} difference(s) vs {o.PeerName} {tail} sections={Counts(o)}");
            LogDiffs(tag, o.Scene, o.PeerName, o.Diffs, o.Counts);
        }

        private static void LogDiffs(string tag, string scene, string peer, List<Diff> diffs, List<(string Name, int Count)> counts)
        {
            var shown = new Dictionary<string, int>();
            foreach (var d in diffs)
            {
                CoopMod.Log($"{tag} {scene} | {d.Section}: {Text(d, peer)}");
                shown[d.Section] = (shown.TryGetValue(d.Section, out var n) ? n : 0) + 1;
            }
            if (counts == null) return;
            foreach (var (name, c) in counts)
                if (c > (shown.TryGetValue(name, out var s) ? s : 0)) CoopMod.Log($"{tag} {scene} | {name}: ... and {c - s} more");
        }

        private static void Screen(string tr, string en) { try { if (WorldSync.InGame()) HUDMessage.AddMessage(L.T(tr, en), 4f, false, true); } catch { } }

        // ---------------- the commands ----------------
        private static HashSet<string> ParseOnly(string csv, out string unknown)
        {
            unknown = null;
            if (string.IsNullOrWhiteSpace(csv) || csv.Trim().ToLowerInvariant() == "all") return null;
            var set = new HashSet<string>();
            foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var n = SectionName(raw);
                if (FindSection(n) == null) unknown = unknown == null ? n : unknown + "," + n;
                set.Add(n);
            }
            return set.Count == 0 ? null : set;
        }

        /// <summary>audit [sections|all] [quick] | audit local [sections] | audit self [sections] | audit fake &lt;n&gt;</summary>
        private static TestHarness.Res CmdAudit(string[] a)
        {
            if (a.Length > 0 && a[0].ToLowerInvariant() == "fake")
            {
                if (a.Length < 2 || !int.TryParse(a[1], out var n)) return TestHarness.Fail("usage: audit fake <n> (0 = none)");
                _fake = Mathf.Clamp(n, 0, 100);
                CoopMod.Log($"AUDIT: section selftest now has {_fake} made-up line(s) on this game (the other game's audit must report {_fake} difference(s) there)");
                return TestHarness.Ok($"selftest={_fake}");
            }
            bool quick = false, local = false, self = false; string secs = null;
            foreach (var word in a)
            {
                var x = word.ToLowerInvariant();
                if (x == "quick") quick = true; else if (x == "local") local = true; else if (x == "self") self = true; else secs = x;
            }
            var only = ParseOnly(secs, out var unknown);
            if (unknown != null) return TestHarness.Fail($"unknown section(s) {unknown}; known: {KnownSections()}");
            if (local) return AuditLocal(only);
            if (self) return AuditSelf(only);
            if (Net.Mode == NetMode.Off || !Net.IsConnected) return TestHarness.Fail("not connected (\"audit local\" writes this game's digest to a file, \"audit self\" checks it alone)");
            return TestHarness.Until(25f, () => Ready(out _), ok =>
            {
                if (!ok) { Ready(out var why); return TestHarness.Fail("not ready: " + why); }
                return RunPasses(only, quick);
            }, 0.5f);
        }

        /// <summary>
        /// audit self: one game alone — its digest is made, packed, read back and compared with itself, the way a friend's would be.
        /// OK means every section can be built here and survives the trip; FAIL names the section that cannot (a game member that
        /// does not exist on this version, a line the reader takes apart differently).
        /// </summary>
        private static TestHarness.Res AuditSelf(HashSet<string> only)
        {
            if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
            string scene = CoopMod.CurrentScene() ?? "-";
            var d = Build(scene, only);
            float buildMs = LastBuildMs;
            var sw = Stopwatch.StartNew();
            var packed = Pack(d);
            var back = Unpack(scene, packed);
            var o = new Outcome { Scene = scene, PeerName = "itself" };
            CompareInto(o, d, back);
            float compareMs = (float)sw.Elapsed.TotalMilliseconds;
            var sections = new StringBuilder(); string errors = "";
            foreach (var n in d.Names)
            {
                var l = d.Lines[n];
                sections.Append(sections.Length > 0 ? "," : "").Append(n).Append(':').Append(l.Count);
                if (l.Count > 0 && l[0].StartsWith("#error=", StringComparison.Ordinal)) errors += (errors.Length > 0 ? "; " : "") + n + " " + l[0].Substring(7);
            }
            string text = $"scene={scene} lines={d.Total} packed={packed.Length}B parts={Math.Max(1, (packed.Length + PartBytes - 1) / PartBytes)} build_ms={F(buildMs, "0.0")} pack_compare_ms={F(compareMs, "0.0")} diffs={o.Total} sections={sections}";
            CoopMod.Log("AUDIT SELF " + text + (errors.Length > 0 ? " errors=" + errors : ""));
            if (o.Total > 0) { LogOutcome(o); return TestHarness.Fail(text); }
            if (errors.Length > 0) return TestHarness.Fail(text + " errors=\"" + Short(errors, 300) + "\"");
            return TestHarness.Ok(text);
        }

        private static TestHarness.Res RunPasses(HashSet<string> only, bool quick)
        {
            string scene = CoopMod.CurrentScene();
            var first = StartRound(scene, only, quick ? (byte)0 : (byte)1, false, out var err);
            if (first == null) return TestHarness.Fail($"scene={scene} not_compared=\"{err}\"");
            return TestHarness.Until(AnswerSeconds + 1f, () => Done(first), _ =>
            {
                Close(first);
                int n = 0; foreach (var o in first.Outcomes.Values) n += o.Verdict == Differ ? o.Total : 0;
                if (quick || n == 0) return Answer(first, null);
                CoopMod.Log($"AUDIT {scene}: {n} difference(s) in pass 1, looking again in {ConfirmDelay:0} s (a change may still have been on its way)");
                return TestHarness.Later(ConfirmDelay, () =>
                {
                    if (CoopMod.CurrentScene() != scene) return TestHarness.Fail($"scene={scene} not_compared=\"left the scene during the audit\"");
                    var second = StartRound(scene, only, 2, false, out var err2);
                    if (second == null) return TestHarness.Fail($"scene={scene} not_compared=\"{err2}\" (pass 1 had {n} difference(s))");
                    return TestHarness.Until(AnswerSeconds + 1f, () => Done(second), __ => { Close(second); return Answer(second, first); }, 0.2f);
                });
            }, 0.2f);
        }

        /// <summary>
        /// The command's answer. With two passes a difference counts only if the same thing differed both times
        /// (a pick-up still on its way in pass 1 is gone by pass 2), so a pass-2 surprise is not a failure either.
        /// </summary>
        private static TestHarness.Res Answer(Round r, Round earlier)
        {
            var sectionTotals = new List<(string Name, int Count)>();
            int confirmed = 0, transient = 0, linesMine = 0, linesTheirs = 0;
            string first = null, notCompared = "";
            foreach (var o in r.Outcomes.Values)
            {
                if (!o.Compared) { notCompared += (notCompared.Length > 0 ? "; " : "") + o.PeerName + ": " + o.Info; continue; }
                linesMine = o.LinesMine; linesTheirs += o.LinesTheirs;
                HashSet<string> before = null; HashSet<string> cut = null;
                if (earlier != null && earlier.Outcomes.TryGetValue(o.Peer, out var e) && e.Compared)
                {
                    before = new HashSet<string>(); foreach (var d in e.Diffs) before.Add(d.Ident);
                    // a section with more differences than were listed: what pass 1 did not list cannot be ruled out
                    cut = new HashSet<string>(); foreach (var (n, c) in e.Counts) if (c > MaxDiffsPerSection) cut.Add(n);
                }
                var perSection = new Dictionary<string, int>();
                foreach (var (n, _) in o.Counts) perSection[n] = 0;
                foreach (var d in o.Diffs)
                {
                    bool lasting = before == null || before.Contains(d.Ident) || cut.Contains(d.Section);
                    if (!lasting) { transient++; continue; }
                    confirmed++; perSection[d.Section] = (perSection.TryGetValue(d.Section, out var c) ? c : 0) + 1;
                    first ??= d.Section + ": " + Text(d, o.PeerName);
                }
                foreach (var (n, c) in o.Counts)
                {
                    int listed = 0; foreach (var d in o.Diffs) if (d.Section == n) listed++;
                    if (c > listed) { confirmed += c - listed; perSection[n] += c - listed; } // beyond the listed ones: counted as lasting
                }
                foreach (var kv in perSection)
                {
                    int i = sectionTotals.FindIndex(x => x.Name == kv.Key);
                    if (i < 0) sectionTotals.Add((kv.Key, kv.Value)); else sectionTotals[i] = (kv.Key, sectionTotals[i].Count + kv.Value);
                }
            }
            var sb = new StringBuilder();
            sb.Append("scene=").Append(r.Scene).Append(" peers=").Append(r.Outcomes.Count).Append(" diffs=").Append(confirmed).Append(" sections=");
            for (int i = 0; i < sectionTotals.Count; i++) sb.Append(i > 0 ? "," : "").Append(sectionTotals[i].Name).Append(':').Append(sectionTotals[i].Count);
            sb.Append(" lines=").Append(linesMine).Append('/').Append(linesTheirs).Append(" passes=").Append(earlier != null ? 2 : 1);
            if (transient > 0) sb.Append(" transient=").Append(transient);
            if (notCompared.Length > 0) sb.Append(" not_compared=\"").Append(notCompared).Append('"');
            if (first != null) sb.Append(" first=\"").Append(Short(first, 200)).Append('"');
            bool ok = confirmed == 0 && notCompared.Length == 0 && r.Outcomes.Count > 0;
            if (ok) Screen("Denetim: dünyalar aynı", "Audit: the worlds match");
            else if (notCompared.Length > 0 && confirmed == 0) Screen("Denetim: karşılaştırılamadı (günlüğe bak)", "Audit: could not compare (see the log)");
            else Screen($"Denetim: {confirmed} fark bulundu (günlüğe bak)", $"Audit: {confirmed} difference(s) found (see the log)");
            return ok ? TestHarness.Ok(sb.ToString()) : TestHarness.Fail(sb.ToString());
        }

        /// <summary>audit local: this game's digest into UserData/TLDCoop-audit-&lt;pid&gt;-&lt;scene&gt;.txt (no friend needed).</summary>
        private static TestHarness.Res AuditLocal(HashSet<string> only)
        {
            if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
            string scene = CoopMod.CurrentScene() ?? "-";
            var d = Build(scene, only);
            var sb = new StringBuilder();
            sb.Append("# TLD Shared World audit digest, scene ").Append(scene).Append(", ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
              .Append(", role ").Append(Net.Mode).Append(", mod ").Append(CoopMod.ModVersion).Append('\n');
            var summary = new StringBuilder();
            foreach (var n in d.Names)
            {
                var lines = new List<string>(d.Lines[n]);
                lines.Sort(StringComparer.Ordinal);
                sb.Append("[").Append(n).Append("] ").Append(lines.Count).Append(" line(s), hash ").Append(Hash(lines).ToString("x8")).Append('\n');
                foreach (var l in lines) sb.Append(l).Append('\n');
                summary.Append(summary.Length > 0 ? "," : "").Append(n).Append(':').Append(lines.Count).Append(':').Append(Hash(lines).ToString("x8"));
            }
            string file = $"TLDCoop-audit-{Environment.ProcessId}-{Sanitize(scene)}.txt";
            string path = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, file);
            File.WriteAllText(path, sb.ToString());
            CoopMod.Log($"AUDIT LOCAL {scene}: {d.Total} line(s) in {file} ({F(LastBuildMs, "0.0")} ms) sections={summary}");
            return TestHarness.Ok($"file={file} scene={scene} lines={d.Total} sections={summary}");
        }

        private static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "") if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-') sb.Append(ch);
            return sb.Length > 0 ? sb.ToString() : "x";
        }

        // ---------------- auditwatch ----------------
        private static bool _watchOn;
        private static float _watchEvery = 30f, _watchNext;
        private static Round _watchRound;
        internal static int WatchRounds; internal static string WatchLast = "-";

        // per other player: the scene watched, last round's differences and what was last said
        private sealed class Watched { public string Scene; public List<Diff> Prev; public string Said; }
        private static readonly Dictionary<byte, Watched> _watch = new();

        /// <summary>auditwatch on [seconds] | off | (nothing: how it is)</summary>
        private static TestHarness.Res CmdWatch(string[] a)
        {
            string w = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            if (w == "on")
            {
                if (a.Length > 1 && float.TryParse(a[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) _watchEvery = Mathf.Clamp(s, 10f, 600f);
                _watchOn = true; _watchNext = 0f; _watch.Clear();
                CoopMod.Log($"AUDITWATCH on: every {_watchEvery:0} s while another player shares the scene; only changes are logged");
                return TestHarness.Ok($"on every={_watchEvery:0}s");
            }
            if (w == "off") { _watchOn = false; _watchRound = null; CoopMod.Log("AUDITWATCH off"); return TestHarness.Ok("off rounds=" + WatchRounds); }
            return TestHarness.Ok(WatchState());
        }

        private static string WatchState() => $"{(_watchOn ? "on" : "off")} every={_watchEvery:0}s rounds={WatchRounds} last={WatchLast}";

        private static void WatchTick(string scene, float now)
        {
            if (!_watchOn) return;
            if (_watchRound != null)
            {
                if (!Done(_watchRound)) return;
                var r = _watchRound; _watchRound = null;
                Close(r);
                try { WatchSay(r); } catch (Exception e) { Once("watch", "Audit watch: " + e.Message); }
                return;
            }
            if (scene == null || now < _watchNext) return;
            _watchNext = now + 1f; // look again soon if this is not the moment
            if (!Shared(scene) || !Ready(out _)) return;
            _watchNext = now + _watchEvery;
            _watchRound = StartRound(scene, null, 0, true, out var err);
            if (_watchRound == null) WatchLast = err; else WatchRounds++;
        }

        /// <summary>Log only what changed: a difference counts once it was there in two rounds in a row; "OK" when none is left.</summary>
        private static void WatchSay(Round r)
        {
            foreach (var o in r.Outcomes.Values)
            {
                if (!_watch.TryGetValue(o.Peer, out var w) || w.Scene != r.Scene) _watch[o.Peer] = w = new Watched { Scene = r.Scene };
                string say; List<Diff> lasting = null;
                if (!o.Compared) say = "nc:" + o.Verdict; // the reason's wording can change every round (seconds): say it once per kind
                else if (o.Total == 0) say = "ok";
                else
                {
                    var before = new HashSet<string>();
                    if (w.Prev != null) foreach (var d in w.Prev) before.Add(d.Ident);
                    lasting = o.Diffs.FindAll(d => before.Contains(d.Ident));
                    var ids = new List<string>(); foreach (var d in lasting) ids.Add(d.Ident);
                    ids.Sort(StringComparer.Ordinal);
                    say = lasting.Count == 0 ? w.Said : "diff:" + string.Join("\n", ids); // new ones wait for the next round
                }
                w.Prev = o.Compared ? o.Diffs : null;
                WatchLast = $"{r.Scene} vs {o.PeerName}: {(o.Compared ? (o.Total == 0 ? "OK" : o.Total + " difference(s)") : "not compared")} at {DateTime.Now:HH:mm:ss}";
                if (say == null || say == w.Said) continue;
                bool wasDiff = w.Said != null && w.Said.StartsWith("diff:", StringComparison.Ordinal);
                w.Said = say;
                if (say == "ok")
                {
                    CoopMod.Log($"AUDITWATCH {r.Scene}: OK vs {o.PeerName} [round {WatchRounds}]");
                    if (wasDiff) Screen("Denetim: dünyalar yine aynı", "Audit: the worlds match again");
                }
                else if (say.StartsWith("nc:", StringComparison.Ordinal)) CoopMod.Log($"AUDITWATCH {r.Scene}: NOT COMPARED vs {o.PeerName}: {o.Info} [round {WatchRounds}]");
                else
                {
                    CoopMod.Log($"AUDITWATCH {r.Scene}: {lasting.Count} lasting difference(s) vs {o.PeerName} [round {WatchRounds}, {o.Total} this round]");
                    LogDiffs("AUDITWATCH", r.Scene, o.PeerName, lasting, null);
                    Screen($"Denetim: {lasting.Count} fark sürüyor (günlüğe bak)", $"Audit: {lasting.Count} difference(s) persist (see the log)");
                }
            }
        }

        // ---------------- invsum ----------------
        /// <summary>
        /// invsum [filter]: what the local bag holds, prefab = units (stacks added up), and its weight. With a filter (part of a prefab
        /// name) also the same kinds lying loose and in searched containers in this scene, so a script can check that
        /// "both bags + ground" stays the same across a pick-up, a hand-over or going down.
        /// </summary>
        private static TestHarness.Res CmdInvSum(string[] a)
        {
            if (!WorldSync.InGame()) return TestHarness.Fail("not in a game");
            string filter = a.Length > 0 ? a[0] : null;
            var inv = GameManager.GetInventoryComponent();
            if (inv == null) return TestHarness.Fail("no inventory");
            var units = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int objects = 0, total = 0; float kg = 0f;
            var items = inv.m_Items;
            for (int i = 0; items != null && i < items.Count; i++)
            {
                try
                {
                    var g = items[i]?.m_GearItem;
                    if (g == null) continue;
                    string n = ItemSync.PrefabName(g.gameObject);
                    if (filter != null && !Like(n, filter)) continue;
                    int u = ItemSync.UnitsOf(g);
                    objects++; total += u;
                    units[n] = (units.TryGetValue(n, out var c) ? c : 0) + u;
                    if (filter != null) { try { kg += g.GetItemWeightKG(false).ToQuantity(1f); } catch { } }
                }
                catch { }
            }
            var sb = new StringBuilder();
            if (filter == null)
            {
                try { kg = inv.GetTotalWeightKG().ToQuantity(1f); } catch { }
                sb.Append($"items={objects} units={total} weight={F(kg)}kg |");
            }
            else
            {
                int ground = 0, inContainers = 0;
                var me = Me();
                foreach (var g in UnityEngine.Object.FindObjectsOfType<GearItem>(true))
                {
                    try { if (IsLoose(g, me) && Like(ItemSync.PrefabName(g.gameObject), filter)) ground += ItemSync.UnitsOf(g); } catch { }
                }
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Container>(true))
                {
                    try
                    {
                        if (c == null || !InScene(c.gameObject) || Hidden(c.gameObject, me) || !c.m_Inspected) continue;
                        foreach (var (name, u) in ContainerContents(c)) if (Like(name, filter)) inContainers += Math.Max(1, u);
                    }
                    catch { }
                }
                sb.Append($"filter={filter} bag={total} ground={ground} containers={inContainers} total={total + ground + inContainers} weight={F(kg)}kg |");
            }
            foreach (var kv in units) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
            return TestHarness.Ok(sb.ToString());
        }

        private static bool Like(string name, string text) => (name ?? "").IndexOf(text ?? "", StringComparison.OrdinalIgnoreCase) >= 0;

        // ---------------- state dump ----------------
        private static string StateLine()
            => $"sections={_sections.Count} rounds={Rounds} digests_sent={DigestsSent} received={DigestsReceived} bytes_sent={BytesSent}"
             + $" compared={Comparisons} equal={ComparedEqual} differ={ComparedDiffer} not_compared={NotCompared} bad={BadMessages}"
             + $" build_ms={F(LastBuildMs, "0.0")} build_lines={LastBuildLines} last={LastLine} watch={WatchState()}";
    }
}
