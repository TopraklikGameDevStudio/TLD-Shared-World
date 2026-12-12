using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TLDCoop
{
    /// <summary>
    /// wp16: the game-free half of the audit — how a digest is written, packed, read back and compared. Nothing in here
    /// touches Unity or the game (plain floats instead of Vector3), so it can be checked without the game.
    ///
    /// A digest is a list of lines per section. A line is a record:
    ///   [id:&lt;id&gt; ]&lt;kind&gt;[@x,y,z][=&lt;value&gt;]
    /// Records are paired across the two games: by the same id first, then by the same key (all before '='), then by the
    /// same kind lying within the section's distance of each other (the nearest pairs first). A paired record whose value
    /// differs is a difference ("GEAR_Stick x3 here, x4 on host"); a record without a partner is one too ("only here").
    /// Numbers in values may differ by the section's number tolerance; "[a,b x3]" values are lists compared as multisets,
    /// where "name x?" (a stack whose size this game does not know yet) stands for any stack of that name.
    /// </summary>
    internal static class AuditCompare
    {
        internal const int Version = 1;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>How loosely a section is compared.</summary>
        internal sealed class Rule
        {
            public float PosTol = 1f;   // metres: records of the same kind this close to each other are the same thing
            public float NumTol;        // numbers in values that differ by no more than this are equal
        }

        /// <summary>One difference, seen from the game that holds it: Mine = the value here, Theirs = the other game's (null = it has no such record).</summary>
        internal sealed class Diff
        {
            public string Section, What, Mine, Theirs;
            public bool Summary;  // a plain key (counts, totals): listed before single objects
            /// <summary>What the difference is about, without the values: the same thing seen again in a later pass has the same Ident.</summary>
            public string Ident => Section + "|" + What;
        }

        internal sealed class Digest
        {
            public string Scene;
            public readonly List<string> Names = new();
            public readonly Dictionary<string, List<string>> Lines = new();
            public int Total;

            public List<string> Section(string name)
            {
                if (!Lines.TryGetValue(name, out var l)) { Names.Add(name); Lines[name] = l = new List<string>(); }
                return l;
            }
        }

        private struct Rec
        {
            public string Key, Id, Kind, Value;
            public bool HasPos;
            public float X, Y, Z;
        }

        // ---------------- writing ----------------
        internal static string F(float v, string fmt = "0.00") => v.ToString(fmt, Inv);
        internal static string P(float x, float y, float z) => F(x) + "," + F(y) + "," + F(z);

        /// <summary>The key of a thing that lies somewhere: "id:&lt;id&gt; kind@x,y,z" (no id part when it has none).</summary>
        internal static string Key(string id, string kind, float x, float y, float z)
            => (string.IsNullOrEmpty(id) ? "" : "id:" + CleanWord(id) + " ") + CleanKey(kind) + "@" + P(x, y, z);

        /// <summary>A line as it can travel: no line breaks or tabs (the digest's separators).</summary>
        internal static string CleanLine(string s)
        {
            if (s == null) return "";
            if (s.IndexOf('\n') < 0 && s.IndexOf('\r') < 0 && s.IndexOf('\t') < 0) return s;
            return s.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        }

        /// <summary>A kind or a list item: none of the characters that carry meaning in a record.</summary>
        internal static string CleanKey(string s)
        {
            s = CleanLine(s ?? "");
            if (s.IndexOf('=') < 0 && s.IndexOf('@') < 0 && s.IndexOf(',') < 0 && s.IndexOf('[') < 0 && s.IndexOf(']') < 0) return s;
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(c == '=' || c == '@' || c == ',' || c == '[' || c == ']' ? '_' : c);
            return sb.ToString();
        }

        private static string CleanWord(string s) => CleanKey(s).Replace(' ', '_');

        // ---------------- packing ----------------
        /// <summary>The digest as LZF-packed UTF-8 text: a header, then one "section TAB line" per line.</summary>
        internal static byte[] Pack(Digest d)
        {
            var sb = new StringBuilder(d.Total * 48 + 64);
            sb.Append("#tldcoop-audit ").Append(Version).Append('\n');
            sb.Append("#sections ").Append(string.Join(",", d.Names)).Append('\n');
            foreach (var n in d.Names)
                foreach (var l in d.Lines[n]) sb.Append(n).Append('\t').Append(l).Append('\n');
            return Lzf.Compress(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        internal static Digest Unpack(string scene, byte[] packed)
        {
            var text = Encoding.UTF8.GetString(Lzf.Decompress(packed ?? Array.Empty<byte>()));
            var d = new Digest { Scene = scene };
            bool header = false;
            foreach (var raw in text.Split('\n'))
            {
                if (raw.Length == 0) continue;
                int tab = raw.IndexOf('\t');
                if (tab < 0)
                {
                    if (raw.StartsWith("#tldcoop-audit ", StringComparison.Ordinal)) header = true;
                    else if (raw.StartsWith("#sections ", StringComparison.Ordinal))
                        foreach (var n in raw.Substring(10).Split(',', StringSplitOptions.RemoveEmptyEntries)) d.Section(n);
                    continue;
                }
                d.Section(raw.Substring(0, tab)).Add(raw.Substring(tab + 1));
                d.Total++;
            }
            if (!header) throw new FormatException("not an audit digest");
            return d;
        }

        /// <summary>FNV-1a over the lines in sorted order: the same lines give the same number whatever order they were found in.</summary>
        internal static uint Hash(IEnumerable<string> lines)
        {
            var l = new List<string>(lines);
            l.Sort(StringComparer.Ordinal);
            uint h = 2166136261;
            foreach (var s in l) { foreach (char c in s) { h ^= c; h *= 16777619; } h ^= '\n'; h *= 16777619; }
            return h;
        }

        // ---------------- reading a record ----------------
        private static Rec Parse(string line)
        {
            var r = new Rec { Key = line ?? "", Value = "" };
            int eq = r.Key.IndexOf('=');
            if (eq >= 0) { r.Value = r.Key.Substring(eq + 1); r.Key = r.Key.Substring(0, eq); }
            string rest = r.Key;
            if (rest.StartsWith("id:", StringComparison.Ordinal))
            {
                int sp = rest.IndexOf(' ');
                if (sp > 3) { r.Id = rest.Substring(3, sp - 3); rest = rest.Substring(sp + 1); }
                else { r.Id = rest.Substring(3); rest = ""; }
            }
            int at = rest.LastIndexOf('@');
            if (at >= 0 && TryPos(rest.Substring(at + 1), out r.X, out r.Y, out r.Z)) { r.HasPos = true; r.Kind = rest.Substring(0, at); }
            else r.Kind = rest;
            return r;
        }

        private static bool TryPos(string s, out float x, out float y, out float z)
        {
            x = y = z = 0f;
            var t = s.Split(',');
            return t.Length == 3
                && float.TryParse(t[0], NumberStyles.Float, Inv, out x)
                && float.TryParse(t[1], NumberStyles.Float, Inv, out y)
                && float.TryParse(t[2], NumberStyles.Float, Inv, out z);
        }

        private static float Dist(in Rec a, in Rec b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static string Label(in Rec r)
        {
            if (!r.HasPos) return r.Key;
            string id = string.IsNullOrEmpty(r.Id) ? "" : " id " + (r.Id.Length > 8 ? r.Id.Substring(0, 8) : r.Id);
            return r.Kind + " @" + P(r.X, r.Y, r.Z) + id;
        }

        // ---------------- comparing ----------------
        /// <summary>Every difference between this game's lines (mine) and the other game's (theirs) of one section; summary keys first.</summary>
        internal static List<Diff> Compare(string section, Rule rule, List<string> mine, List<string> theirs)
        {
            rule ??= new Rule();
            var a = new List<Rec>(mine?.Count ?? 0); if (mine != null) foreach (var l in mine) a.Add(Parse(l));
            var b = new List<Rec>(theirs?.Count ?? 0); if (theirs != null) foreach (var l in theirs) b.Add(Parse(l));
            var pairOfA = new int[a.Count];
            for (int i = 0; i < pairOfA.Length; i++) pairOfA[i] = -1;
            var usedB = new bool[b.Count];
            var byId = new bool[a.Count]; // paired by the same id (then a different place is worth saying)

            // 1) the same id (one partner each: a second record with an id already taken is left over, so a duplicate shows)
            var ids = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (int j = 0; j < b.Count; j++)
                if (!string.IsNullOrEmpty(b[j].Id)) { if (!ids.TryGetValue(b[j].Id, out var q)) ids[b[j].Id] = q = new Queue<int>(); q.Enqueue(j); }
            for (int i = 0; i < a.Count; i++)
            {
                if (string.IsNullOrEmpty(a[i].Id) || !ids.TryGetValue(a[i].Id, out var q) || q.Count == 0) continue;
                int j = q.Dequeue(); pairOfA[i] = j; usedB[j] = true; byId[i] = true;
            }
            // 2) the same key
            var keys = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (int j = 0; j < b.Count; j++)
                if (!usedB[j]) { if (!keys.TryGetValue(b[j].Key, out var q)) keys[b[j].Key] = q = new Queue<int>(); q.Enqueue(j); }
            for (int i = 0; i < a.Count; i++)
            {
                if (pairOfA[i] >= 0 || !keys.TryGetValue(a[i].Key, out var q)) continue;
                while (q.Count > 0) { int j = q.Dequeue(); if (usedB[j]) continue; pairOfA[i] = j; usedB[j] = true; break; }
            }
            // 3) the same kind lying close: the nearest pairs first, so a pile of one kind pairs up as well as it can
            if (rule.PosTol > 0f)
            {
                var near = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int j = 0; j < b.Count; j++)
                    if (!usedB[j] && b[j].HasPos) { if (!near.TryGetValue(b[j].Kind, out var l)) near[b[j].Kind] = l = new List<int>(); l.Add(j); }
                var cand = new List<(float D, int I, int J)>();
                for (int i = 0; i < a.Count && cand.Count < 400000; i++)
                {
                    if (pairOfA[i] >= 0 || !a[i].HasPos || !near.TryGetValue(a[i].Kind, out var l)) continue;
                    foreach (int j in l) { float d = Dist(a[i], b[j]); if (d <= rule.PosTol) cand.Add((d, i, j)); }
                }
                cand.Sort((x, y) => x.D.CompareTo(y.D));
                foreach (var (_, i, j) in cand)
                    if (pairOfA[i] < 0 && !usedB[j]) { pairOfA[i] = j; usedB[j] = true; }
            }

            // 4) what is left over or differs
            var diffs = new List<Diff>();
            for (int i = 0; i < a.Count; i++)
            {
                if (pairOfA[i] < 0) { diffs.Add(new Diff { Section = section, What = Label(a[i]), Mine = a[i].Value, Theirs = null, Summary = !a[i].HasPos }); continue; }
                var o = b[pairOfA[i]];
                if (byId[i] && a[i].Kind != o.Kind) // one id on two different things: something replaced the object
                    diffs.Add(new Diff { Section = section, What = Label(a[i]) + " kind", Mine = a[i].Kind, Theirs = o.Kind });
                else if (!SameValue(a[i].Value, o.Value, rule.NumTol))
                    diffs.Add(new Diff { Section = section, What = Label(a[i]), Mine = a[i].Value, Theirs = o.Value, Summary = !a[i].HasPos });
                else if (byId[i] && a[i].HasPos && o.HasPos && Dist(a[i], o) > Math.Max(rule.PosTol, 0.05f))
                    diffs.Add(new Diff { Section = section, What = Label(a[i]) + " moved", Mine = "@" + P(a[i].X, a[i].Y, a[i].Z), Theirs = "@" + P(o.X, o.Y, o.Z) });
            }
            for (int j = 0; j < b.Count; j++)
                if (!usedB[j]) diffs.Add(new Diff { Section = section, What = Label(b[j]), Mine = null, Theirs = b[j].Value, Summary = !b[j].HasPos });
            diffs.Sort((x, y) => x.Summary != y.Summary ? (x.Summary ? -1 : 1) : string.CompareOrdinal(x.What, y.What));
            return diffs;
        }

        internal static bool IsList(string v) => v != null && v.Length >= 2 && v[0] == '[' && v[v.Length - 1] == ']';

        private static List<string> Items(string list)
        {
            var l = new List<string>();
            if (!IsList(list)) return l;
            foreach (var s in list.Substring(1, list.Length - 2).Split(',', StringSplitOptions.RemoveEmptyEntries)) l.Add(s.Trim());
            return l;
        }

        internal static int ListCount(string list) => Items(list).Count;

        /// <summary>The items only in a and only in b (a multiset difference; "name x?" matches any one stack of that name).</summary>
        internal static void ListDiff(string a, string b, out List<string> onlyA, out List<string> onlyB)
        {
            var la = Items(a);
            onlyB = Items(b);
            onlyA = new List<string>();
            foreach (var x in la) { int k = onlyB.IndexOf(x); if (k >= 0) onlyB.RemoveAt(k); else onlyA.Add(x); }
            Wild(onlyA, onlyB);
            Wild(onlyB, onlyA);
        }

        private static void Wild(List<string> wild, List<string> other)
        {
            for (int i = wild.Count - 1; i >= 0; i--)
            {
                if (!wild[i].EndsWith(" x?", StringComparison.Ordinal)) continue;
                string name = wild[i].Substring(0, wild[i].Length - 3);
                int k = other.FindIndex(o => o == name || o.StartsWith(name + " x", StringComparison.Ordinal));
                if (k >= 0) { other.RemoveAt(k); wild.RemoveAt(i); }
            }
        }

        /// <summary>Equal values: the same text, the same list, or the same words where numbers differ by no more than tol.</summary>
        internal static bool SameValue(string a, string b, float tol)
        {
            if (a == b) return true;
            if (a == null || b == null) return false;
            if (IsList(a) && IsList(b)) { ListDiff(a, b, out var x, out var y); return x.Count == 0 && y.Count == 0; }
            if (tol <= 0f) return false;
            var ta = a.Split(' ');
            var tb = b.Split(' ');
            if (ta.Length != tb.Length) return false;
            for (int i = 0; i < ta.Length; i++)
            {
                if (ta[i] == tb[i]) continue;
                if (!Num(ta[i], out var pa, out var na, out var sa) || !Num(tb[i], out var pb, out var nb, out var sb)) return false;
                if (pa != pb || sa != sb || Math.Abs(na - nb) > tol + 1e-4) return false;
            }
            return true;
        }

        /// <summary>"x3" = ("x", 3, ""), "2.4h" = ("", 2.4, "h"), "-1.5" = ("", -1.5, "").</summary>
        private static bool Num(string t, out string prefix, out double n, out string suffix)
        {
            int i = 0; while (i < t.Length && char.IsLetter(t[i])) i++;
            int j = t.Length; while (j > i && char.IsLetter(t[j - 1])) j--;
            prefix = t.Substring(0, i); suffix = t.Substring(j);
            n = 0;
            return j > i && double.TryParse(t.Substring(i, j - i), NumberStyles.Float, Inv, out n);
        }

        // ---------------- saying it ----------------
        /// <summary>A difference in words, from the side that holds it ("here") towards the other game (peer).</summary>
        internal static string Text(Diff d, string peer)
        {
            if (d.Mine == null) return d.What + Word(d.Theirs) + " only on " + peer;
            if (d.Theirs == null) return d.What + Word(d.Mine) + " only here";
            if (IsList(d.Mine) && IsList(d.Theirs))
            {
                ListDiff(d.Mine, d.Theirs, out var mineOnly, out var theirsOnly);
                return $"{d.What}: {ListCount(d.Mine)} item(s) here, {ListCount(d.Theirs)} on {peer} (only here: {Join(mineOnly)}; only on {peer}: {Join(theirsOnly)})";
            }
            return $"{d.What} {Short(d.Mine)} here, {Short(d.Theirs)} on {peer}";
        }

        private static string Word(string v) => string.IsNullOrEmpty(v) ? "" : " " + Short(v);
        private static string Join(List<string> l) => l.Count == 0 ? "-" : Short(string.Join(", ", l));
        internal static string Short(string s, int max = 240) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "...";
    }
}
