using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace TLDCoop
{
    /// <summary>
    /// Every game hook of the mod goes through here: <see cref="Patch"/> for the hooks the modules place themselves,
    /// <see cref="PatchAttributeClasses"/> for the [HarmonyPatch] classes (the assembly says HarmonyDontPatchAll, so
    /// MelonLoader no longer applies those past this guard).
    ///
    /// The game is built with IL2CPP, and its C++ compiler folds identical machine code together: every empty method of
    /// the game is ONE body (about 4,500 methods share it), a one-line setter is shared by every setter that writes the
    /// same field offset, and two methods that do the same thing share one body. A hook on such a body runs for all of
    /// those methods, with the wrong object and the wrong arguments; two hooks on one body make two native detours on one
    /// address. That is what made 0.15.0 crash right after "Loaded": BaseAi.OnSpearStruggleEnd and
    /// OnAnimationEvent_SpearStruggleComplete are one body, so are OnAudioStruggleEvent and PlayStruggleAudio, and
    /// BaseAi.OnStruggle and Panel_Rest.OnFullRest are the game's shared empty body; all of them were hooked.
    ///
    /// So a hook is refused, and the log says why, when the target's machine code
    ///  - is shared with another method: MelonLoader's address map (Il2CppAssemblies/MethodAddressToToken.db, made
    ///    for exactly this game build) lists every method's address, so more than one method at the address = shared
    ///    (except twins: the others are of the same class with the same arguments, so the hook sees the right object
    ///    and covers them too),
    ///  - is empty (ret / ret 0): always the shared empty body,
    ///  - is the same code as a different method the mod hooked already,
    ///  - and, only when the address map cannot be read: ends within 16 bytes, or Il2CppInterop's scan marks it as a
    ///    body met before (scan ranges [0,0)).
    /// A refused hook throws, so each caller's own try/catch counts it as missing, exactly like a hook whose method a
    /// game version does not have. Methods that are not the game's IL2CPP methods (MelonLoader's own) are not checked.
    /// </summary>
    internal static class HookGuard
    {
        private static readonly Dictionary<long, MethodBase> _bodies = new();
        internal static int Checked, Refused, Unreadable, AttributeHooks, AttributeClasses;
        internal static readonly List<string> RefusedList = new();
        private static MethodInfo _getPtr;
        private static bool _getPtrLooked;
        private static long[] _map;          // sorted method addresses (RVAs into GameAssembly.dll) from the address map
        private static int[] _mapToken, _mapAsm; // each address's method token and the index of its assembly in _mapAsmNames
        private static string[] _mapAsmNames;
        private static long _gameAssembly;   // GameAssembly.dll's base address in this process
        private static bool _mapLooked;
        internal static string MapState = "address map not read yet";
        private static bool _noMapSaid, _mapMismatchSaid;

        /// <summary>
        /// Targets the address maps of 2.55 and 2.61 show on shared machine code (checked offline with tools/hookscan),
        /// refused when this build's map cannot be read. Empty bodies need no entry: the code check finds them.
        /// </summary>
        private static readonly HashSet<string> KnownShared = new(StringComparer.Ordinal)
        {
            "CookingPotItem.AttachToFire",           // = ContainerUI.SetDragAndDropActions
            "SwitchBox.SetState",                    // a setter shared by ~40 methods
            "IceFishingHole.OnActiveFishingComplete" // = Panel_Sandbox.FadeOutPanel in 2.55 (its own body in 2.61)
        };

        /// <summary>The map entry at this index is this very method (its token, in its assembly).</summary>
        private static bool IsThis(MethodBase m, int k)
        {
            if (k < 0 || _mapToken == null || _mapAsm == null || _mapAsmNames == null) return false;
            int ai = _mapAsm[k];
            return _mapToken[k] == m.MetadataToken && ai >= 0 && ai < _mapAsmNames.Length && _mapAsmNames[ai] == m.Module.Assembly.GetName().Name;
        }

        /// <summary>Harmony's Patch, after the checks above. Throws when the hook is refused.</summary>
        internal static MethodInfo Patch(HarmonyLib.Harmony h, MethodBase original, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null, HarmonyMethod finalizer = null)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            long body = Guard(original, null);
            var r = h.Patch(original, prefix, postfix, transpiler, finalizer, null);
            Remember(body, original);
            return r;
        }

        /// <summary>
        /// The mod's [HarmonyPatch] classes, one by one through the guard (MelonLoader would patch them all at once, unchecked).
        /// A class whose target is refused, missing or failing is left out on its own; the others still go in.
        /// </summary>
        internal static void PatchAttributeClasses(HarmonyLib.Harmony h, Assembly asm)
        {
            foreach (var t in AccessTools.GetTypesFromAssembly(asm))
            {
                bool annotated;
                try { annotated = t.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0; }
                catch (Exception e) { CoopMod.Log($"Hook guard: could not read the attributes of {t.Name} ({e.GetType().Name}): not placed"); continue; }
                if (!annotated) continue;
                AttributeClasses++;
                MethodBase target = null;
                try
                {
                    // the same lookup Harmony's class processor makes (methods declared on that type, these argument types)
                    var info = HarmonyMethodExtensions.GetMergedFromType(t);
                    if (info?.declaringType != null && !string.IsNullOrEmpty(info.methodName))
                        target = info.argumentTypes != null
                            ? AccessTools.DeclaredMethod(info.declaringType, info.methodName, info.argumentTypes)
                            : AccessTools.DeclaredMethod(info.declaringType, info.methodName);
                }
                catch { target = null; }
                if (target == null)
                {
                    // a target the guard cannot see (missing in this game version, or named some other way) is not placed unchecked
                    CoopMod.Log($"Hook guard: {t.Name}: its target is not in this game version (or not a plain method): not placed");
                    continue;
                }
                try
                {
                    long body = Guard(target, t.Name);
                    h.CreateClassProcessor(t).Patch();
                    Remember(body, target);
                    AttributeHooks++;
                }
                catch (Exception e)
                {
                    if (!(e is InvalidOperationException && e.Message.StartsWith("refused", StringComparison.Ordinal)))
                        CoopMod.Log($"Hook guard: {t.Name} could not be placed: {(e.InnerException ?? e).Message}");
                }
            }
        }

        /// <summary>One line for the log and the test harness.</summary>
        internal static string Summary()
            => $"{Checked} hooks checked ({AttributeHooks} of {AttributeClasses} attribute hooks in place), {Refused} refused"
               + (Refused > 0 ? " (" + string.Join(", ", RefusedList) + ")" : "")
               + (Unreadable > 0 ? $", {Unreadable} unreadable" : "") + "; " + MapState;

        // -------------------------------------------------------------------------------------------------------------

        /// <summary>Checks the target; throws when refused, else returns its code address (0 when unknown).</summary>
        private static long Guard(MethodBase original, string via)
        {
            string name = NameOf(original) + (via != null ? $" ({via})" : "");
            long body = 0;
            string why = null;
            try { why = Check(original, out body); }
            catch (Exception e) { Unreadable++; CoopMod.Log($"Hook guard: could not read the machine code of {name} ({e.GetType().Name}); hooked as before"); }
            Checked++;
            if (why == null) return body;
            Refused++;
            if (RefusedList.Count < 40) RefusedList.Add(NameOf(original));
            CoopMod.Log($"Hook guard: {name} is not hooked: {why}");
            throw new InvalidOperationException("refused by the hook guard: " + why);
        }

        private static void Remember(long body, MethodBase m) { if (body != 0 && !_bodies.ContainsKey(body)) _bodies[body] = m; }

        private static string NameOf(MethodBase m) => (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name;

        private static bool Same(MethodBase a, MethodBase b)
            => ReferenceEquals(a, b) || (a.MetadataToken == b.MetadataToken && a.Module == b.Module);

        /// <summary>Why a hook on this method would be unsafe, or null.</summary>
        private static string Check(MethodBase m, out long body)
        {
            body = 0;
            IntPtr code = CodeOf(m);
            if (code == IntPtr.Zero) return null; // not one of the game's IL2CPP methods (or no machine code to look at)
            body = code.ToInt64();
            if (_bodies.TryGetValue(body, out var first))
            {
                // the same method hooked again by another module is fine (its code now starts with the first hook's jump)
                if (Same(first, m)) return null;
                return $"the game compiled it to the same machine code as {NameOf(first)}, which is hooked already";
            }
            var b = new byte[24];
            Marshal.Copy(code, b, 0, b.Length);
            if (b[0] == 0xC3 || (b[0] == 0xC2 && b[3] == 0xCC))
                return "its machine code is empty: the game shares that one body with thousands of other methods";
            int shared = SharedWith(body, out long slot, out int lo, out int hi);
            if (shared == 1 && !IsThis(m, lo))
            {
                // one method at this address, but not this one: the map is not this game build's (stale or foreign)
                if (!_mapMismatchSaid) { _mapMismatchSaid = true; CoopMod.Log($"Hook guard: the address map does not match this game build (at {NameOf(m)}): shared code is judged by its shape only"); }
                MapState = "address map does not match this build";
                _map = null;
                shared = -1;
            }
            if (shared > 1)
            {
                string twins = Twins(m, lo, hi);
                if (twins == null) return $"the game compiled it to machine code shared with {shared - 1} other method(s)";
                CoopMod.Log($"Hook guard: {NameOf(m)} has the same machine code as {twins} (same class, same arguments): hooked, the hook covers both");
            }
            if (shared >= 1)
            {
                if (slot > 0 && slot < 14) return $"its machine code is only {slot} bytes, too short for a hook";
                return null; // the address map says this body is its own
            }
            // no address map for this build: judge by the code's shape, and by the bodies known to be shared in 2.55 to 2.61
            if (!_noMapSaid) { _noMapSaid = true; CoopMod.Log($"Hook guard: {MapState}: shared machine code is judged by its shape only (and a list of known shared bodies)"); }
            if (KnownShared.Contains(NameOf(m))) return "the game shares its machine code with other methods (known for game 2.55 to 2.61; the address map could not be read)";
            int end = CodeEnd(b);
            if (end > 0 && end < 16) return $"its machine code is only {end} bytes (such bodies are often shared, and the game's address map could not be read)";
            if (SharedScan(m)) return "Il2CppInterop's scan shows the game shares its machine code with other methods";
            return null;
        }

        /// <summary>Length of a body that ends (ret / ret n / jmp / short jmp, then int3 padding) within its first 16 bytes, else -1.</summary>
        private static int CodeEnd(byte[] b)
        {
            for (int i = 0; i < 16; i++)
            {
                if (b[i] == 0xC3 && b[i + 1] == 0xCC) return i + 1;
                if (b[i] == 0xC2 && b[i + 3] == 0xCC) return i + 3;
                if (b[i] == 0xE9 && b[i + 5] == 0xCC) return i + 5;
                if (b[i] == 0xEB && b[i + 2] == 0xCC) return i + 2;
            }
            return -1;
        }

        /// <summary>
        /// How many of the game's methods the address map lists at this code address (1 = its own body), -1 when the map is
        /// not there or the address is not in it. slot = bytes up to the next method in the map (0 when unknown).
        /// </summary>
        private static int SharedWith(long code, out long slot, out int first, out int last)
        {
            slot = 0; first = last = -1;
            if (!_mapLooked) ReadMap();
            if (_map == null || _gameAssembly == 0) return -1;
            long rva = code - _gameAssembly;
            int i = Array.BinarySearch(_map, rva);
            if (i < 0) return -1;
            int lo = i, hi = i;
            while (lo > 0 && _map[lo - 1] == rva) lo--;
            while (hi + 1 < _map.Length && _map[hi + 1] == rva) hi++;
            if (hi + 1 < _map.Length) slot = _map[hi + 1] - rva;
            first = lo; last = hi;
            return hi - lo + 1;
        }

        /// <summary>
        /// When every other method at this address is declared in the same class with the same arguments and result (the
        /// game compiled two methods that do the same thing to one body), their names; else null. Such a hook is safe:
        /// it sees the right object and arguments, and covers the twin too.
        /// </summary>
        private static string Twins(MethodBase m, int lo, int hi)
        {
            if (lo < 0 || _mapToken == null || _mapAsmNames == null) return null;
            string asmName = m.Module.Assembly.GetName().Name;
            var mp = m.GetParameters(); var mr = (m as MethodInfo)?.ReturnType;
            var names = new List<string>();
            for (int k = lo; k <= hi; k++)
            {
                int ai = _mapAsm[k];
                if (ai < 0 || ai >= _mapAsmNames.Length || _mapAsmNames[ai] != asmName) return null;
                MethodBase o;
                try { o = m.Module.ResolveMethod(_mapToken[k]); } catch { return null; }
                if (o == null) return null;
                if (Same(o, m)) continue;
                if (o.DeclaringType != m.DeclaringType || o.IsStatic != m.IsStatic || (o as MethodInfo)?.ReturnType != mr) return null;
                var op = o.GetParameters();
                if (op.Length != mp.Length) return null;
                for (int i = 0; i < op.Length; i++) if (op[i].ParameterType != mp[i].ParameterType) return null;
                names.Add(o.Name);
            }
            return names.Count > 0 ? string.Join(", ", names) : null;
        }

        /// <summary>MelonLoader's MethodAddressToToken.db: magic "UMTM", version 1, assembly names, then N sorted 8-byte addresses.</summary>
        private static void ReadMap()
        {
            _mapLooked = true;
            try
            {
                foreach (System.Diagnostics.ProcessModule pm in System.Diagnostics.Process.GetCurrentProcess().Modules)
                    if (string.Equals(pm.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)) { _gameAssembly = pm.BaseAddress.ToInt64(); break; }
                if (_gameAssembly == 0) { MapState = "GameAssembly.dll not found"; return; }
                var f = Path.Combine(MelonLoader.Utils.MelonEnvironment.Il2CppAssembliesDirectory, "MethodAddressToToken.db");
                if (!File.Exists(f)) { MapState = "no address map"; return; }
                var b = File.ReadAllBytes(f);
                if (b.Length < 20) { MapState = "address map too short"; return; }
                int magic = BitConverter.ToInt32(b, 0), version = BitConverter.ToInt32(b, 4), n = BitConverter.ToInt32(b, 12), off = BitConverter.ToInt32(b, 16);
                if (magic != 0x4D544D55 || version != 1 || n <= 0 || off < 20 || off + 16L * n > b.Length) { MapState = "address map in an unknown format"; return; }
                int na = BitConverter.ToInt32(b, 8), pos = 20;
                var names = new string[Math.Max(0, na)];
                for (int i = 0; i < names.Length; i++)
                {
                    int len = 0, shift = 0;
                    while (true) { int c = b[pos++]; len |= (c & 0x7F) << shift; shift += 7; if (c < 0x80) break; }
                    names[i] = System.Text.Encoding.UTF8.GetString(b, pos, len); pos += len;
                    int comma = names[i].IndexOf(','); if (comma > 0) names[i] = names[i].Substring(0, comma);
                }
                var a = new long[n]; var tok = new int[n]; var asm = new int[n];
                for (int i = 0; i < n; i++)
                {
                    a[i] = BitConverter.ToInt64(b, off + 8 * i);
                    if (i > 0 && a[i] < a[i - 1]) { MapState = "address map not in order"; return; }
                    tok[i] = BitConverter.ToInt32(b, off + 8 * n + 8 * i);
                    asm[i] = BitConverter.ToInt32(b, off + 8 * n + 8 * i + 4);
                }
                _map = a; _mapToken = tok; _mapAsm = asm; _mapAsmNames = names;
                MapState = $"address map of {n} methods";
            }
            catch (Exception e) { MapState = "address map unreadable (" + e.GetType().Name + ")"; }
        }

        /// <summary>Il2CppInterop gives every method whose body it met before (a folded body) the scan ranges [0,0).</summary>
        private static bool SharedScan(MethodBase m)
        {
            foreach (var a in m.GetCustomAttributes(false))
            {
                var at = a.GetType();
                if (at.Name != "CachedScanResultsAttribute") continue;
                int Get(string f) { var fi = at.GetField(f); return fi == null ? -1 : Convert.ToInt32(fi.GetValue(a)); }
                return Get("XrefRangeStart") == 0 && Get("XrefRangeEnd") == 0 && Get("RefRangeStart") == 0 && Get("RefRangeEnd") == 0;
            }
            return false;
        }

        /// <summary>Address of the method's machine code (Il2CppInterop's own lookup, else the wrapper's NativeMethodInfoPtr_ field).</summary>
        private static IntPtr CodeOf(MethodBase m)
        {
            if (!_getPtrLooked)
            {
                _getPtrLooked = true;
                try
                {
                    var t = typeof(Il2CppInterop.Runtime.IL2CPP).Assembly.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers");
                    _getPtr = t?.GetMethod("GetIl2CppMethodPointer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(MethodBase) }, null);
                }
                catch { }
            }
            if (_getPtr != null)
            {
                try { var p = (IntPtr)_getPtr.Invoke(null, new object[] { m }); if (p != IntPtr.Zero) return p; }
                catch { }
            }
            var f = InfoField(m);
            if (f == null) return IntPtr.Zero;
            var mi = (IntPtr)f.GetValue(null);
            // the method pointer is the first field of Il2CppMethodInfo in every Unity version
            return mi == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(mi);
        }

        /// <summary>The static NativeMethodInfoPtr_ field the generated wrapper loads (ldsfld) in its body.</summary>
        private static FieldInfo InfoField(MethodBase m)
        {
            byte[] il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { return null; }
            if (il == null) return null;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x7E) continue; // ldsfld
                int tok = BitConverter.ToInt32(il, i + 1);
                if ((tok >> 24) != 0x04) continue; // a field token
                try
                {
                    var f = m.Module.ResolveField(tok);
                    if (f != null && f.IsStatic && f.FieldType == typeof(IntPtr) && f.Name.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal)) return f;
                }
                catch { }
            }
            return null;
        }
    }
}
