using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// wp16: "is anything too slow?" — messages and bytes per message kind in and out, and the round trip to each player.
    /// The counting is a few array additions per message, always on; rates and tables are made only when the netstat
    /// command or the state dump asks. The counts come from hooks on the mod's own Network methods (Send, SendTo,
    /// OnNetworkReceive, OnNetworkLatencyUpdate), so Network.cs needs no change; if the lead adds explicit calls to In/Out/
    /// Latency there, the hooks go quiet by themselves.
    /// </summary>
    internal static class NetStats
    {
        private static CoopMod _mod;
        private static readonly long[] _inN = new long[256], _inB = new long[256], _outN = new long[256], _outB = new long[256];
        private static bool _explicitIn, _explicitOut, _explicitPing;
        internal static int Hooks, HooksWanted;

        // the last complete 10-s window, for the state dump
        private static readonly long[] _wInN = new long[256], _wInB = new long[256], _wOutN = new long[256], _wOutB = new long[256];
        private static readonly float[] _rInN = new float[256], _rInB = new float[256], _rOutN = new float[256], _rOutB = new float[256];
        private static float _winStart = -1f, _winLen;

        // the way to each other player: the peer LiteNetLib reports, by player id (a client knows only the host)
        private static readonly Dictionary<byte, NetPeer> _peers = new();
        private static readonly Dictionary<byte, int> _lastRtt = new();

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnRemoteLeft += id => { _peers.Remove(id); _lastRtt.Remove(id); };
            mod.Net.OnStopped += () => { _peers.Clear(); _lastRtt.Clear(); _winStart = -1f; };
            var h = mod.HarmonyInstance;
            void Hook(string name, Type[] args, string prefix, string postfix)
            {
                HooksWanted++;
                try
                {
                    var m = AccessTools.Method(typeof(Network), name, args);
                    if (m == null) throw new MissingMethodException(name);
                    HookGuard.Patch(h, m, prefix: prefix == null ? null : new HarmonyMethod(typeof(NetStats), prefix), postfix: postfix == null ? null : new HarmonyMethod(typeof(NetStats), postfix));
                    Hooks++;
                }
                catch (Exception e) { CoopMod.Log($"Net stats: could not hook Network.{name} ({e.Message})"); }
            }
            Hook(nameof(Network.Send), new[] { typeof(NetDataWriter), typeof(DeliveryMethod), typeof(byte) }, nameof(SendPrefix), null);
            Hook(nameof(Network.SendTo), new[] { typeof(byte), typeof(NetDataWriter), typeof(DeliveryMethod) }, nameof(SendToPrefix), null);
            Hook(nameof(Network.OnNetworkReceive), new[] { typeof(NetPeer), typeof(NetPacketReader), typeof(byte), typeof(DeliveryMethod) }, nameof(ReceivePrefix), null);
            Hook(nameof(Network.OnNetworkLatencyUpdate), new[] { typeof(NetPeer), typeof(int) }, null, nameof(LatencyPostfix));
            CoopMod.AddTick("Net stats", Tick);
            TestHarness.Register("netstat", CmdNetstat);
            TestHarness.AddState("net", StateLine);
            CoopMod.Log($"Net stats: {Hooks} of {HooksWanted} hooks in place (messages and bytes per kind, round trip per player)");
        }

        // ---------------- counting ----------------
        private static void CountIn(byte msg, int bytes) { _inN[msg]++; _inB[msg] += bytes; }
        private static void CountOut(byte msg, int bytes, int copies) { if (copies <= 0) return; _outN[msg] += copies; _outB[msg] += (long)bytes * copies; }

        /// <summary>For the lead, if Network.cs should count explicitly (first line of OnNetworkReceive): the hooks then stop counting.</summary>
        internal static void In(byte msg, int bytes) { _explicitIn = true; CountIn(msg, bytes); }
        /// <summary>For the lead (in Send/SendTo, copies = how many peers it went to): the hooks then stop counting.</summary>
        internal static void Out(byte msg, int bytes, int copies) { _explicitOut = true; CountOut(msg, bytes, copies); }
        /// <summary>For the lead (in OnNetworkLatencyUpdate).</summary>
        internal static void Latency(Network net, NetPeer peer) { _explicitPing = true; NotePeer(net, peer); }

        // Harmony bodies: never throw (they run inside the network code), cheap mode check first
        internal static void SendPrefix(Network __instance, NetDataWriter __0, byte __2)
        {
            if (_explicitOut || __instance == null || __instance.Mode == NetMode.Off || __0 == null || __0.Length < 1) return;
            try
            {
                int copies = 1;
                if (__instance.Mode == NetMode.Host)
                {
                    copies = 0;
                    foreach (var r in __instance.Remotes.Values) if (r.Peer != null && r.Welcomed && r.Id != __2) copies++;
                }
                CountOut(__0.Data[0], __0.Length, copies);
            }
            catch { }
        }

        internal static void SendToPrefix(Network __instance, byte __0, NetDataWriter __1)
        {
            if (_explicitOut || __instance == null || __instance.Mode == NetMode.Off || __1 == null || __1.Length < 1) return;
            try
            {
                bool goes = __instance.Mode == NetMode.Client || (__instance.Remotes.TryGetValue(__0, out var r) && r.Peer != null);
                if (goes) CountOut(__1.Data[0], __1.Length, 1);
            }
            catch { }
        }

        internal static void ReceivePrefix(NetPacketReader __1)
        {
            if (_explicitIn || __1 == null) return;
            try { if (__1.AvailableBytes > 0) CountIn(__1.PeekByte(), __1.AvailableBytes); } catch { }
        }

        internal static void LatencyPostfix(Network __instance, NetPeer __0)
        {
            if (_explicitPing) return;
            NotePeer(__instance, __0);
        }

        private static void NotePeer(Network net, NetPeer peer)
        {
            try
            {
                if (net == null || peer == null) return;
                byte id;
                if (net.Mode == NetMode.Client) id = Protocol.HostId;
                else if (peer.Tag is byte b) id = b;
                else return;
                _peers[id] = peer;
                _lastRtt[id] = peer.RoundTripTime;
            }
            catch { }
        }

        // ---------------- reading ----------------
        private static void Tick(string scene)
        {
            if (_mod.Net.Mode == NetMode.Off) return;
            float now = Time.realtimeSinceStartup;
            if (_winStart < 0f) { Snap(_wInN, _wInB, _wOutN, _wOutB); _winStart = now; return; }
            if (now - _winStart < 10f) return;
            _winLen = now - _winStart;
            for (int i = 0; i < 256; i++)
            {
                _rInN[i] = (_inN[i] - _wInN[i]) / _winLen; _rInB[i] = (_inB[i] - _wInB[i]) / _winLen;
                _rOutN[i] = (_outN[i] - _wOutN[i]) / _winLen; _rOutB[i] = (_outB[i] - _wOutB[i]) / _winLen;
            }
            Snap(_wInN, _wInB, _wOutN, _wOutB);
            _winStart = now;
        }

        private static void Snap(long[] inN, long[] inB, long[] outN, long[] outB)
        {
            Array.Copy(_inN, inN, 256); Array.Copy(_inB, inB, 256); Array.Copy(_outN, outN, 256); Array.Copy(_outB, outB, 256);
        }

        private static string Kind(int b) => Enum.IsDefined(typeof(Msg), (byte)b) ? ((Msg)b).ToString() : "#" + b;
        private static string F(float v, string fmt = "0.0") => v.ToString(fmt, CultureInfo.InvariantCulture);

        /// <summary>The way to each other player: round trip (ms) and lost packets (%, once statistics are on).</summary>
        internal static string Pings()
        {
            var net = _mod.Net;
            var sb = new StringBuilder();
            var seen = new HashSet<byte>();
            void One(byte id, NetPeer p)
            {
                if (!seen.Add(id)) return;
                string name = net.Remotes.TryGetValue(id, out var ri) ? ri.Name : "?";
                string rtt = "?", loss = "?";
                try { if (p != null) { rtt = p.RoundTripTime.ToString(CultureInfo.InvariantCulture); if (p.NetManager != null && p.NetManager.EnableStatistics) loss = p.Statistics.PacketLossPercent.ToString(CultureInfo.InvariantCulture); } }
                catch { if (_lastRtt.TryGetValue(id, out var l)) rtt = l.ToString(CultureInfo.InvariantCulture); }
                sb.Append(sb.Length > 0 ? "," : "").Append(id == Protocol.HostId && net.Mode == NetMode.Client ? "host" : "p" + id).Append(':').Append(name.Replace(' ', '_').Replace(',', '_'))
                  .Append(':').Append(rtt).Append("ms:loss").Append(loss).Append('%');
            }
            if (net.Mode == NetMode.Host) foreach (var r in net.Remotes.Values) if (r.Peer != null) One(r.Id, r.Peer);
            foreach (var kv in _peers) One(kv.Key, kv.Value);
            return sb.Length > 0 ? sb.ToString() : "-";
        }

        /// <summary>LiteNetLib counts lost packets only when asked to: switched on the first time someone looks.</summary>
        private static void StatisticsOn()
        {
            try
            {
                var net = _mod.Net;
                if (net.Mode == NetMode.Host) foreach (var r in net.Remotes.Values) { if (r.Peer?.NetManager != null) r.Peer.NetManager.EnableStatistics = true; }
                foreach (var p in _peers.Values) if (p?.NetManager != null) p.NetManager.EnableStatistics = true;
            }
            catch { }
        }

        private static string Top(float[] n, float[] b, int max)
        {
            var idx = new List<int>();
            for (int i = 0; i < 256; i++) if (n[i] > 0f) idx.Add(i);
            idx.Sort((x, y) => b[y].CompareTo(b[x]));
            var sb = new StringBuilder();
            for (int k = 0; k < idx.Count && k < max; k++) sb.Append(k > 0 ? "," : "").Append(Kind(idx[k])).Append(':').Append(F(n[idx[k]])).Append("/s:").Append(F(b[idx[k]] / 1024f, "0.00")).Append("KB/s");
            return sb.Length > 0 ? sb.ToString() : "-";
        }

        private static float Sum(float[] a) { float s = 0f; foreach (var v in a) s += v; return s; }
        private static long Sum(long[] a) { long s = 0; foreach (var v in a) s += v; return s; }

        private static string StateLine()
        {
            StatisticsOn();
            var net = _mod.Net;
            return $"mode={net.Mode} peers={net.Remotes.Count} hooks={Hooks}/{HooksWanted}{(_explicitIn || _explicitOut ? " (explicit counting)" : "")}"
                 + $" in={F(Sum(_rInN))}msg/s:{F(Sum(_rInB) / 1024f, "0.00")}KB/s out={F(Sum(_rOutN))}msg/s:{F(Sum(_rOutB) / 1024f, "0.00")}KB/s (last {F(_winLen, "0")} s)"
                 + $" total_in={Sum(_inN)}msg:{Sum(_inB) / 1024}KB total_out={Sum(_outN)}msg:{Sum(_outB) / 1024}KB"
                 + $" top_out={Top(_rOutN, _rOutB, 5)} top_in={Top(_rInN, _rInB, 5)} rtt={Pings()}";
        }

        /// <summary>netstat [seconds=5] [maxKBps]: rates per message kind over the next seconds; FAIL if in+out goes over maxKBps.</summary>
        private static TestHarness.Res CmdNetstat(string[] a)
        {
            float secs = 5f, max = -1f;
            if (a.Length > 0 && !float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out secs)) return TestHarness.Fail("usage: netstat [seconds] [maxKBps]");
            if (a.Length > 1 && !float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out max)) return TestHarness.Fail("usage: netstat [seconds] [maxKBps]");
            secs = Mathf.Clamp(secs, 1f, 120f);
            StatisticsOn();
            var inN = new long[256]; var inB = new long[256]; var outN = new long[256]; var outB = new long[256];
            Snap(inN, inB, outN, outB);
            float t0 = Time.realtimeSinceStartup;
            return TestHarness.Later(secs, () =>
            {
                float dt = Mathf.Max(0.01f, Time.realtimeSinceStartup - t0);
                var rInN = new float[256]; var rInB = new float[256]; var rOutN = new float[256]; var rOutB = new float[256];
                for (int i = 0; i < 256; i++)
                {
                    rInN[i] = (_inN[i] - inN[i]) / dt; rInB[i] = (_inB[i] - inB[i]) / dt;
                    rOutN[i] = (_outN[i] - outN[i]) / dt; rOutB[i] = (_outB[i] - outB[i]) / dt;
                    if (rInN[i] > 0f || rOutN[i] > 0f)
                        CoopMod.Log($"NETSTAT {Kind(i)}: in {F(rInN[i])}/s {F(rInB[i], "0")} B/s, out {F(rOutN[i])}/s {F(rOutB[i], "0")} B/s");
                }
                float kin = Sum(rInB) / 1024f, kout = Sum(rOutB) / 1024f;
                string text = $"secs={F(dt)} mode={_mod.Net.Mode} in={F(Sum(rInN))}msg/s:{F(kin, "0.00")}KB/s out={F(Sum(rOutN))}msg/s:{F(kout, "0.00")}KB/s"
                            + $" top_out={Top(rOutN, rOutB, 6)} top_in={Top(rInN, rInB, 6)} rtt={Pings()} hooks={Hooks}/{HooksWanted}";
                CoopMod.Log("NETSTAT total: " + text);
                if (Hooks == 0 && !_explicitIn && !_explicitOut) return TestHarness.Fail("no counters (no hook took): " + text);
                if (max > 0f && kin + kout > max) return TestHarness.Fail($"over {F(max)} KB/s: " + text);
                return TestHarness.Ok(text);
            });
        }
    }

    /// <summary>
    /// wp16: per-module milliseconds. The 0.15 ticks (CoopMod.AddTick / AddLateTick) each get a timer when they are
    /// registered (CoopMod.PerfWrapTicks below: name, order and RunTicks' once-per-module error logging stay as they are);
    /// the older modules' Update methods are timed by hooks on the mod's own methods. A window of 5 s gives each module's
    /// average per frame and its longest single run; a module averaging over 2 ms is logged once ("PERF WARNING").
    /// "mod frame" = all timed work between two frames. Costs two clock reads per timed call.
    /// </summary>
    internal static class Perf
    {
        private const int MaxSlots = 192;
        private const float WarnMs = 2f, Window = 5f;
        private static readonly string[] _name = new string[MaxSlots];
        private static readonly long[] _ticks = new long[MaxSlots], _calls = new long[MaxSlots];
        private static readonly long[] _maxWin = new long[MaxSlots], _maxCmd = new long[MaxSlots];
        private static int _count;
        private static readonly Dictionary<string, int> _byName = new();
        private static readonly Dictionary<IntPtr, int> _byMethod = new();
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        private static bool _explicitTicks;
        internal static int Timers, TimersWanted, TicksTimed;

        // the frame: all timed work between two of our own ticks
        private static long _frameSum, _frameMaxWin, _frameMaxCmd;
        private static float _worstWin, _worstCmd;   // the game's longest frame (unscaled delta time)

        // the last complete window
        private static readonly long[] _winStartTicks = new long[MaxSlots];
        private static readonly float[] _winAvg = new float[MaxSlots], _winMax = new float[MaxSlots];
        private static float _winStart = -1f, _winFps, _winWorst, _winMod, _winModMax, _nextWrap;
        private static int _winStartFrame, _winFrames;
        private static long _modWinStart, _modTotal;
        private static readonly HashSet<int> _warned = new();

        internal static int Slot(string name)
        {
            if (_byName.TryGetValue(name, out var s)) return s;
            if (_count >= MaxSlots) return MaxSlots - 1; // the last slot takes the overflow
            s = _count++;
            _name[s] = name;
            _byName[name] = s;
            return s;
        }

        internal static void Add(int slot, long dt)
        {
            _ticks[slot] += dt; _calls[slot]++;
            if (dt > _maxWin[slot]) _maxWin[slot] = dt;
            if (dt > _maxCmd[slot]) _maxCmd[slot] = dt;
            _frameSum += dt; _modTotal += dt;
        }

        internal static Action<string> Wrap(int slot, Action<string> tick) => scene =>
        {
            if (_explicitTicks) { tick(scene); return; }
            long t0 = Stopwatch.GetTimestamp();
            try { tick(scene); }
            finally { Add(slot, Stopwatch.GetTimestamp() - t0); }
        };

        internal static Action Wrap(int slot, Action tick) => () =>
        {
            if (_explicitTicks) { tick(); return; }
            long t0 = Stopwatch.GetTimestamp();
            try { tick(); }
            finally { Add(slot, Stopwatch.GetTimestamp() - t0); }
        };

        /// <summary>For the lead, if CoopMod.RunTicks should time explicitly: t0 = Perf.TickStart(); ...; Perf.TickEnd(name, t0). The wrappers then stop timing.</summary>
        internal static long TickStart() => Stopwatch.GetTimestamp();
        internal static void TickEnd(string name, long t0) { _explicitTicks = true; Add(Slot("tick " + name), Stopwatch.GetTimestamp() - t0); }

        // Harmony bodies for the older modules' Update methods
        internal static void TimePrefix(out long __state) { __state = Stopwatch.GetTimestamp(); }
        internal static void TimePostfix(long __state, MethodBase __originalMethod)
        {
            try { if (__originalMethod != null && _byMethod.TryGetValue(__originalMethod.MethodHandle.Value, out var s)) Add(s, Stopwatch.GetTimestamp() - __state); } catch { }
        }

        private static CoopMod _mod;

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            var h = mod.HarmonyInstance;
            void Timer(Type t, string method, Type[] args, string label)
            {
                TimersWanted++;
                try
                {
                    var m = AccessTools.Method(t, method, args);
                    if (m == null) throw new MissingMethodException(method);
                    _byMethod[m.MethodHandle.Value] = Slot(label);
                    HookGuard.Patch(h, m, prefix: new HarmonyMethod(typeof(Perf), nameof(TimePrefix)), postfix: new HarmonyMethod(typeof(Perf), nameof(TimePostfix)));
                    Timers++;
                }
                catch (Exception e) { CoopMod.Log($"Perf: no timer on {t.Name}.{method} ({e.Message})"); }
            }
            var none = Type.EmptyTypes;
            Timer(typeof(Network), nameof(Network.Poll), none, "network poll (message handlers)");
            Timer(typeof(TestHarness), nameof(TestHarness.Update), none, "test harness");
            Timer(typeof(DownedSync), nameof(DownedSync.Update), none, "downed");
            Timer(typeof(DownedSync), nameof(DownedSync.LateUpdate), none, "downed (late)");
            Timer(typeof(CoopMod), "SendLocalState", new[] { typeof(string) }, "player state send");
            Timer(typeof(PauseSync), nameof(PauseSync.Update), none, "pause");
            Timer(typeof(SleepSync), nameof(SleepSync.Update), none, "sleep");
            Timer(typeof(SleepSync), nameof(SleepSync.LateUpdate), none, "sleep (late)");
            Timer(typeof(WorldSync), nameof(WorldSync.Update), none, "world clock and weather");
            Timer(typeof(WorldTransfer), nameof(WorldTransfer.Update), none, "world transfer");
            Timer(typeof(SceneHandoff), nameof(SceneHandoff.Update), none, "region hand-over");
            Timer(typeof(ItemSync), nameof(ItemSync.Update), none, "items");
            Timer(typeof(AnimalSync), nameof(AnimalSync.Update), none, "animals");
            Timer(typeof(LookSync), nameof(LookSync.Update), none, "looks");
            Timer(typeof(RemotePlayers), nameof(RemotePlayers.Update), new[] { typeof(string) }, "figures");
            Timer(typeof(WorkTime), nameof(WorkTime.Update), none, "job time");
            Timer(typeof(CharBackup), nameof(CharBackup.Update), none, "character backup");
            Timer(typeof(HeldItems), nameof(HeldItems.Update), new[] { typeof(string) }, "held items");
            Timer(typeof(CoopMenu), nameof(CoopMenu.Update), none, "co-op menu");
            Timer(typeof(WhistleSync), nameof(WhistleSync.Update), none, "whistle");
            Timer(typeof(HandoverSync), nameof(HandoverSync.Update), none, "hand-over");
            Timer(typeof(MapShare), nameof(MapShare.Update), none, "map");
            Timer(typeof(VoiceChat), nameof(VoiceChat.Update), new[] { typeof(bool) }, "voice");
            CoopMod.AddTick("Perf", Tick);
            TestHarness.Register("perf", CmdPerf);
            TestHarness.AddState("perf", StateLine);
            CoopMod.Log($"Perf: {Timers} of {TimersWanted} module timers in place; the 0.15 ticks are timed as they register");
        }

        private static void Tick(string scene)
        {
            // close the frame: everything timed since our tick last ran
            if (_frameSum > _frameMaxWin) _frameMaxWin = _frameSum;
            if (_frameSum > _frameMaxCmd) _frameMaxCmd = _frameSum;
            _frameSum = 0;
            float dt = UnityEngine.Time.unscaledDeltaTime;
            if (dt > _worstWin) _worstWin = dt;
            if (dt > _worstCmd) _worstCmd = dt;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now >= _nextWrap) { _nextWrap = now + 1f; try { TicksTimed = CoopMod.PerfWrapTicks(); } catch (Exception e) { Once("wrap", "Perf: could not time the ticks: " + e.Message); } }
            if (_winStart < 0f) { StartWindow(now); return; }
            if (now - _winStart < Window) return;
            int frames = Math.Max(1, UnityEngine.Time.frameCount - _winStartFrame);
            for (int s = 0; s < _count; s++)
            {
                _winAvg[s] = (float)((_ticks[s] - _winStartTicks[s]) * MsPerTick / frames);
                _winMax[s] = (float)(_maxWin[s] * MsPerTick);
                _maxWin[s] = 0;
                if (frames >= 30 && _winAvg[s] > WarnMs && _mod.Net.Mode != NetMode.Off && _warned.Add(s)) // a warning is about playing together
                    CoopMod.Log($"PERF WARNING: {_name[s]} averages {F(_winAvg[s])} ms per frame over {F(now - _winStart, "0")} s (longest {F(_winMax[s], "0.0")} ms); said once");
            }
            _winFrames = frames;
            _winFps = frames / (now - _winStart);
            _winWorst = _worstWin * 1000f; _worstWin = 0f;
            _winMod = (float)((_modTotal - _modWinStart) * MsPerTick / frames);
            _winModMax = (float)(_frameMaxWin * MsPerTick); _frameMaxWin = 0;
            StartWindow(now);
        }

        private static void StartWindow(float now)
        {
            _winStart = now; _winStartFrame = UnityEngine.Time.frameCount; _modWinStart = _modTotal;
            Array.Copy(_ticks, _winStartTicks, MaxSlots);
        }

        private static readonly HashSet<string> _said = new();
        private static void Once(string key, string line) { if (_said.Add(key)) CoopMod.Log(line + " (said once)"); }

        private static string F(float v, string fmt = "0.00") => v.ToString(fmt, CultureInfo.InvariantCulture);

        private static string Top(float[] avg, float[] max, int n)
        {
            var idx = new List<int>();
            for (int s = 0; s < _count; s++) if (avg[s] > 0f || max[s] > 0f) idx.Add(s);
            idx.Sort((x, y) => avg[y].CompareTo(avg[x]));
            var sb = new StringBuilder();
            for (int k = 0; k < idx.Count && k < n; k++) sb.Append(k > 0 ? "," : "").Append(_name[idx[k]].Replace(' ', '_').Replace(',', '_')).Append(':').Append(F(avg[idx[k]])).Append('/').Append(F(max[idx[k]], "0.0"));
            return sb.Length > 0 ? sb.ToString() : "-";
        }

        private static string StateLine()
        {
            string warned = "";
            foreach (var s in _warned) warned += (warned.Length > 0 ? "," : "") + _name[s];
            return $"fps={F(_winFps, "0.0")} worst_frame={F(_winWorst, "0.0")}ms mod={F(_winMod)}ms/frame mod_max={F(_winModMax, "0.0")}ms (last {Window:0} s, {_winFrames} frames)"
                 + $" top={Top(_winAvg, _winMax, 6)} timers={Timers}/{TimersWanted} ticks_timed={TicksTimed}{(_explicitTicks ? " (explicit)" : "")} warned={(warned.Length > 0 ? warned : "-")}";
        }

        /// <summary>perf [seconds=5] [maxModuleMs]: per-module average and longest run over the next seconds; FAIL if a module averages over maxModuleMs.</summary>
        private static TestHarness.Res CmdPerf(string[] a)
        {
            if (a.Length > 0 && a[0].ToLowerInvariant() == "reset") { _warned.Clear(); _worstCmd = 0f; _frameMaxCmd = 0; return TestHarness.Ok("warnings and maxima reset"); }
            float secs = 5f, budget = -1f;
            if (a.Length > 0 && !float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out secs)) return TestHarness.Fail("usage: perf [seconds] [maxModuleMs] | perf reset");
            if (a.Length > 1 && !float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out budget)) return TestHarness.Fail("usage: perf [seconds] [maxModuleMs] | perf reset");
            secs = Mathf.Clamp(secs, 1f, 300f);
            var t0 = new long[MaxSlots]; Array.Copy(_ticks, t0, MaxSlots);
            var c0 = new long[MaxSlots]; Array.Copy(_calls, c0, MaxSlots);
            for (int s = 0; s < MaxSlots; s++) _maxCmd[s] = 0;
            _worstCmd = 0f; _frameMaxCmd = 0;
            long mod0 = _modTotal; int f0 = UnityEngine.Time.frameCount; float r0 = UnityEngine.Time.realtimeSinceStartup;
            return TestHarness.Later(secs, () =>
            {
                int frames = Math.Max(1, UnityEngine.Time.frameCount - f0);
                float dt = Mathf.Max(0.01f, UnityEngine.Time.realtimeSinceStartup - r0);
                var avg = new float[MaxSlots]; var max = new float[MaxSlots];
                string over = "";
                for (int s = 0; s < _count; s++)
                {
                    avg[s] = (float)((_ticks[s] - t0[s]) * MsPerTick / frames);
                    max[s] = (float)(_maxCmd[s] * MsPerTick);
                    long calls = _calls[s] - c0[s];
                    if (calls > 0) CoopMod.Log($"PERF {_name[s]}: avg {F(avg[s], "0.000")} ms/frame, longest {F(max[s], "0.0")} ms, {F(calls / (float)frames, "0.0")} run(s)/frame");
                    if (budget > 0f && avg[s] > budget) over += (over.Length > 0 ? "," : "") + _name[s];
                }
                float mod = (float)((_modTotal - mod0) * MsPerTick / frames);
                string text = $"secs={F(dt, "0.0")} frames={frames} fps={F(frames / dt, "0.0")} worst_frame={F(_worstCmd * 1000f, "0.0")}ms"
                            + $" mod={F(mod, "0.000")}ms/frame mod_max={F((float)(_frameMaxCmd * MsPerTick), "0.0")}ms top={Top(avg, max, 8)} timers={Timers}/{TimersWanted} ticks_timed={TicksTimed}";
                CoopMod.Log("PERF total: " + text);
                if (over.Length > 0) return TestHarness.Fail($"over {F(budget)} ms: {over}; " + text);
                return TestHarness.Ok(text);
            });
        }
    }

    public sealed partial class CoopMod
    {
        private static int _perfTicksWrapped, _perfLateWrapped;

        /// <summary>
        /// wp16 perf: give each 0.15 tick registered since the last call a timer of its own (Perf.Wrap). Same name, same place
        /// in the list, and an exception still reaches RunTicks' catch (logged once per module) as before. Ticks are only
        /// ever added, so the ones before the counts are done. Returns how many ticks are timed.
        /// </summary>
        internal static int PerfWrapTicks()
        {
            for (; _perfTicksWrapped < _ticks.Count; _perfTicksWrapped++)
            {
                var (n, t) = _ticks[_perfTicksWrapped];
                _ticks[_perfTicksWrapped] = (n, Perf.Wrap(Perf.Slot("tick " + n), t));
            }
            for (; _perfLateWrapped < _lateTicks.Count; _perfLateWrapped++)
            {
                var (n, t) = _lateTicks[_perfLateWrapped];
                _lateTicks[_perfLateWrapped] = (n, Perf.Wrap(Perf.Slot("late " + n), t));
            }
            return _perfTicksWrapped + _perfLateWrapped;
        }
    }
}
