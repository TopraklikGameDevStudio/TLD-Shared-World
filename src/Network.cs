using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace TLDCoop
{
    internal enum NetMode { Off, Host, Client }

    /// <summary>
    /// The fields of Msg.PlayerState after the sender's id, in their order on the wire. One list, read and written
    /// in one place for the sender (CoopMod.SendLocalState), the host's relay and the client's parse: the host
    /// re-sends what it relays field by field, so a field known to only one of the three would be lost between two
    /// clients without a sound (0.15). New fields go at the end and are read only if the bytes are there.
    /// </summary>
    internal struct PlayerStateData
    {
        public string Scene;
        public float X, Y, Z, Yaw;
        public bool Crouch;
        public byte Light;       // LightSync kind in the hand
        public bool Away;        // menu, background or idle
        public byte Sleep;       // 0 awake, 1 sleeping, 2 passing time
        public byte Downed;      // 1 = on the ground, waiting to be lifted
        public ushort DownedLeft;// seconds left on the ground
        public sbyte Pitch;      // where they look, degrees, down is positive
        public byte Activity;    // what they are doing (ActivityKind, 0.15)
        public byte ActivityArg; // and what with (WeaponArg, AnimalArg, see Activity.cs)

        internal static PlayerStateData Read(NetDataReader r)
        {
            var s = new PlayerStateData();
            s.Scene = r.GetString();
            s.X = r.GetFloat(); s.Y = r.GetFloat(); s.Z = r.GetFloat(); s.Yaw = r.GetFloat(); s.Crouch = r.GetBool();
            s.Light = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
            s.Away = r.AvailableBytes > 0 && r.GetBool();
            s.Sleep = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
            s.Downed = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
            s.DownedLeft = r.AvailableBytes > 1 ? r.GetUShort() : (ushort)0;
            s.Pitch = r.AvailableBytes > 0 ? r.GetSByte() : (sbyte)0;
            if (r.AvailableBytes >= 2) { s.Activity = r.GetByte(); s.ActivityArg = r.GetByte(); }
            return s;
        }

        internal void Write(NetDataWriter w)
        {
            w.Put(Scene ?? ""); w.Put(X); w.Put(Y); w.Put(Z); w.Put(Yaw); w.Put(Crouch); w.Put(Light); w.Put(Away); w.Put(Sleep);
            w.Put(Downed); w.Put(DownedLeft); w.Put(Pitch);
            w.Put(Activity); w.Put(ActivityArg); // new fields go at the end: an older reader simply stops before them
        }

        internal void ApplyTo(RemotePlayers players, byte id) =>
            players.ApplyState(id, Scene, X, Y, Z, Yaw, Crouch, Light, Away, Sleep, Downed, DownedLeft, Pitch, Activity, ActivityArg);
    }

    internal sealed class RemoteInfo
    {
        public byte Id;
        public string Name = "?";
        public NetPeer Peer; // only set on host
        public bool Welcomed;
        public int Ping = -1; // ms; the host measures its clients, a client hears the others' from the host (-1 = not known yet)
        public string Address = ""; // host only: where the peer connects from (a kicked player waits a little before joining again)
    }

    /// <summary>Why a join ended, so the menu can say what to do next (and ask for the password again).</summary>
    internal enum JoinFail : byte { None = 0, Version = 1, Full = 2, Password = 3, Kicked = 4, NoAnswer = 5, BadAddress = 6, Lost = 7, HostClosed = 8, Refused = 9 }

    /// <summary>
    /// Thin wrapper around LiteNetLib. Host-authoritative star topology:
    /// clients only talk to the host, the host relays player states.
    /// All callbacks run on Unity's main thread because PollEvents() is called from OnUpdate.
    /// </summary>
    internal sealed class Network : INetEventListener
    {
        public NetMode Mode { get; private set; } = NetMode.Off;
        public byte LocalId { get; private set; } = Protocol.HostId;
        private string _status;
        public string Status { get => _status ?? L.T("Kapalı", "Off"); private set => _status = value; }
        public readonly Dictionary<byte, RemoteInfo> Remotes = new();

        public event Action<byte, NetDataReader, Msg> OnMessage;

        /// <summary>
        /// Set while a scene hand-over waits inside the game's own loading code: only the messages it accepts are
        /// handled right away, everything else is kept (in order) and handled at the next normal Poll().
        /// </summary>
        internal Func<Msg, bool> OnlyNow;
        private sealed class Held { public byte From; public Msg Msg; public byte[] Data; public bool Stale; }
        private readonly List<Held> _held = new();
        /// <summary>True while a kept message is handled that the receiver must pass on to others but not apply itself.</summary>
        internal static bool RelayOnly;

        private void Dispatch(byte from, NetDataReader r, Msg msg)
        {
            if (OnlyNow != null && !OnlyNow(msg)) { _held.Add(new Held { From = from, Msg = msg, Data = r.GetRemainingBytes() }); return; }
            Deliver(from, r, msg);
        }

        // 0.15: about 40 modules listen to OnMessage. A plain multicast call stops at the first handler that throws, and every
        // handler shares one reader (a handler that reads a message it does not own leaves the next one a half-read reader).
        // So each subscriber is called on its own, in the same order as before, with the reader at the message's start.
        private Action<byte, NetDataReader, Msg> _handlersOf;
        private Action<byte, NetDataReader, Msg>[] _handlers = Array.Empty<Action<byte, NetDataReader, Msg>>();
        private readonly HashSet<string> _handlerSaid = new();
        /// <summary>How many times a module's message handler threw (state dump `net_handlers`).</summary>
        internal static int HandlerErrors;
        internal static string LastHandlerError = "-";

        private void Deliver(byte from, NetDataReader r, Msg msg)
        {
            var h = OnMessage;
            if (h == null) return;
            if (!ReferenceEquals(h, _handlersOf))
            {
                var d = h.GetInvocationList();
                var a = new Action<byte, NetDataReader, Msg>[d.Length];
                for (int i = 0; i < d.Length; i++) a[i] = (Action<byte, NetDataReader, Msg>)d[i];
                _handlers = a; _handlersOf = h;
            }
            var list = _handlers;
            int start = r.Position;
            for (int i = 0; i < list.Length; i++)
            {
                if (i > 0) r.SetPosition(start);
                try { list[i](from, r, msg); }
                catch (Exception e)
                {
                    HandlerErrors++;
                    string who = (list[i].Method.DeclaringType?.FullName ?? "?").Replace("TLDCoop.", "") + "." + list[i].Method.Name;
                    LastHandlerError = $"{msg} in {who}: {e.Message}";
                    if (_handlerSaid.Add(msg + "|" + who)) CoopMod.Log($"Message {msg}: a module's handler ({who}) failed: {e.Message} (said once per message kind and handler; the other modules still got it)");
                }
            }
        }

        // the same for the session events: one module's exception must not keep "a friend left" from the others (or break Stop())
        private void RaiseLeft(byte id)
        {
            var h = OnRemoteLeft; if (h == null) return;
            foreach (Action<byte> one in h.GetInvocationList())
                try { one(id); } catch (Exception e) { HandlerErrors++; CoopMod.Log($"A module's 'player left' handler ({one.Method.DeclaringType?.Name}) failed: {e.Message}"); }
        }
        private void RaiseJoined(byte id, string name)
        {
            var h = OnRemoteJoined; if (h == null) return;
            foreach (Action<byte, string> one in h.GetInvocationList())
                try { one(id, name); } catch (Exception e) { HandlerErrors++; CoopMod.Log($"A module's 'player joined' handler ({one.Method.DeclaringType?.Name}) failed: {e.Message}"); }
        }
        private void RaiseStopped()
        {
            var h = OnStopped; if (h == null) return;
            foreach (Action one in h.GetInvocationList())
                try { one(); } catch (Exception e) { HandlerErrors++; CoopMod.Log($"A module's 'co-op stopped' handler ({one.Method.DeclaringType?.Name}) failed: {e.Message}"); }
        }

        // Messages that change a scene's saved state and start with the scene name. While a region hand-over waits, kept
        // messages of these kinds for that scene are marked stale when the region copy arrives (the copy already holds them):
        // a stale one is then only relayed (RelayOnly), not applied. 0.15 modules add their own kinds (AddSceneChange); the
        // handler of such a kind must honour Network.RelayOnly, and its message must start with the scene string.
        private static readonly HashSet<Msg> _sceneChange = new() { Msg.ItemRemoved, Msg.ItemSpawned, Msg.ContainerState,
            Msg.ContainerItemAdded, Msg.ContainerItemRemoved, Msg.FireState, Msg.CarcassState, Msg.CarcassGone };
        internal static void AddSceneChange(Msg m) => _sceneChange.Add(m);
        internal static IEnumerable<Msg> SceneChangeKinds => _sceneChange;
        private static bool IsSceneChange(Msg m) => _sceneChange.Contains(m);

        /// <summary>Kept changes for this region are already contained in a region copy that just arrived: do not apply them later.</summary>
        internal int MarkHeldStale(string scene)
        {
            int n = 0;
            foreach (var h in _held)
            {
                if (h.Stale || !IsSceneChange(h.Msg)) continue;
                try { if (new NetDataReader(h.Data).GetString() == scene) { h.Stale = true; n++; } } catch { }
            }
            return n;
        }

        private void ReleaseHeld()
        {
            if (_held.Count == 0) return;
            var list = _held.ToArray(); _held.Clear();
            foreach (var h in list)
            {
                RelayOnly = h.Stale;
                try { Deliver(h.From, new NetDataReader(h.Data), h.Msg); }
                catch (Exception e) { CoopMod.Log($"Kept packet {h.Msg}: {e.Message}"); }
                finally { RelayOnly = false; }
            }
        }

        /// <summary>Handle what has arrived, without releasing the kept messages (used while waiting inside game code).</summary>
        internal void PollNow() => _net?.PollEvents();
        public event Action<byte> OnRemoteLeft;
        public event Action<byte, string> OnRemoteJoined;
        public event Action OnStopped;

        public void SetStatus(string s) => Status = s;

        /// <summary>Client: asked to join but not in yet.</summary>
        public bool Connecting => Mode == NetMode.Client && !IsConnected;

        /// <summary>Host: send to one client by id.</summary>
        public void SendTo(byte id, NetDataWriter w, DeliveryMethod dm)
        {
            if (Mode == NetMode.Host && Remotes.TryGetValue(id, out var r) && r.Peer != null)
            {
                // the world file is one big message: say how big first, so the friend's menu can show how far it is
                try
                {
                    if (w.Length > 5 && w.Data[0] == (byte)Msg.WorldData)
                    {
                        _w2.Reset(); _w2.Put((byte)Msg.WorldSize); _w2.Put(w.Length);
                        r.Peer.Send(_w2, DeliveryMethod.ReliableOrdered);
                    }
                }
                catch { }
                r.Peer.Send(w, dm);
                try { NetStats.Out(w.Data[0], w.Length, 1); } catch { } // (0.15, wp16) traffic counters
            }
            else if (Mode == NetMode.Client) { _hostPeer?.Send(w, dm); try { if (_hostPeer != null) NetStats.Out(w.Data[0], w.Length, 1); } catch { } }
        }

        private NetManager _net;
        private NetPeer _hostPeer;
        internal NetPeer HostPeer => _hostPeer; // 0.15 session guard: the link's health, where to reconnect, flushing a goodbye
        private readonly NetDataWriter _w = new();
        private byte _nextId = 1;
        private int _maxPlayers = 4;
        private string _localName = "Oyuncu";

        // ---- session: password, kick, ping, why a join failed (0.15) ----
        /// <summary>Host: hash of the server password ("" = none). Client: hash of the password it joins with.</summary>
        internal Func<string> HostPasswordHash = () => "", JoinPasswordHash = () => "";
        internal JoinFail LastFail { get; private set; }
        internal string LastFailText { get; private set; } = "";
        /// <summary>A join ended: why, the text for the player, and whether we had been inside (Welcome received) before.</summary>
        internal event Action<JoinFail, string, bool> OnJoinFailed;
        /// <summary>Client: the address being joined ("address:port"), and when the try began.</summary>
        internal string JoinTarget { get; private set; } = "";
        internal float JoinStarted { get; private set; }
        /// <summary>Client: the transport is up (Hello sent) but the host has not said Welcome yet.</summary>
        internal bool PeerUp => Mode == NetMode.Client && _helloSent;
        private bool _helloSent;
        /// <summary>Client: size of the world file the host is about to send (0 = not told), and the bytes received when it said so.</summary>
        internal int WorldBytesExpected { get; private set; }
        private long _worldBytesBase;
        /// <summary>Client: bytes of the announced world file that have arrived so far (an estimate: everything received since the announcement).</summary>
        internal long WorldBytesSoFar { get { try { return _net != null && WorldBytesExpected > 0 ? Math.Max(0, _net.Statistics.BytesReceived - _worldBytesBase) : 0; } catch { return 0; } } }
        internal int MaxPlayers => _maxPlayers;
        /// <summary>The most players (host included); takes effect at once for the next connection request.</summary>
        internal void SetMaxPlayers(int n) => _maxPlayers = Math.Max(2, n);
        /// <summary>Client: its own latency to the host (ms, -1 unknown).</summary>
        internal int LocalPing { get; private set; } = -1;
        internal int Kicks, PasswordRefusals, FullRefusals, KickedRefusals;
        // a kicked player (same address and name) is refused for a short while, so a second click on JOIN does not bring
        // them straight back; by address and name, so another player from the same home can still join
        private readonly Dictionary<string, float> _kickedUntil = new();
        internal const float KickBlockSeconds = 120f;
        private static string KickKey(string address, string name) => (address ?? "") + "|" + (name ?? "").Trim().ToLowerInvariant();
        /// <summary>Host: how many kicked players are still waiting to be let in again.</summary>
        internal int KickedNow { get { int n = 0; float now = Now; foreach (var u in _kickedUntil.Values) if (u > now) n++; return n; } }
        private float _nextPings;
        private readonly NetDataWriter _w2 = new(); // for a message sent while _w holds another one

        private static float Now => UnityEngine.Time.realtimeSinceStartup;

        internal static string PasswordHash(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            try
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                var h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("TLDCoop|" + password));
                return Convert.ToHexString(h, 0, 16);
            }
            catch { return "plain:" + password; } // never leave a protected server open because hashing failed
        }

        private static (string Tr, string En) FailWords(JoinFail code) => code switch
        {
            JoinFail.Full => ("Sunucu dolu. Sunucu sahibi ORTAK OYUN > AYARLAR > BAĞLANTI bölümünden oyuncu sayısını artırabilir.", "The server is full. The host can raise the player limit under CO-OP > SETTINGS > CONNECTION."),
            JoinFail.Password => ("Bu sunucu şifreli: şifre yanlış ya da girilmemiş. Şifreyi sunucu sahibinden öğren.", "This server has a password: yours is wrong or missing. Ask the host for it."),
            JoinFail.Kicked => ("Sunucu sahibi seni oyundan çıkardı. Tekrar katılmak için önce onunla konuş; birkaç dakika sonra yeniden deneyebilirsin.", "The host removed you from the game. Talk to them before joining again; you can try again in a couple of minutes."),
            JoinFail.NoAnswer => ("Sunucudan cevap gelmedi. Adresi kontrol et; arkadaşın sunucuyu açmış mı, başka evdeyse modeminde UDP portu yönlendirilmiş mi?", "No answer from the server. Check the address; has your friend opened the server and, if they are in another home, is the UDP port forwarded on their router?"),
            JoinFail.BadAddress => ("Bu adres bulunamadı. Yazımı kontrol et (ör. 203.0.113.5 ya da isim.duckdns.org) ve tekrar dene.", "That address could not be found. Check the spelling (e.g. 203.0.113.5 or name.duckdns.org) and try again."),
            JoinFail.HostClosed => ("Sunucu kapandı ya da bağlantıyı kapattı. Arkadaşın sunucuyu tekrar açınca yeniden katıl.", "The server was closed or ended the connection. Join again when your friend has opened it again."),
            JoinFail.Refused => ("Sunucu bağlantıyı kabul etmedi. İki tarafta da modun aynı sürümü kurulu mu?", "The server refused the connection. Is the same version of the mod installed on both sides?"),
            JoinFail.Version => ("Sürümler uyuşmuyor: iki tarafta da aynı mod ve oyun sürümü olmalı.", "Versions do not match: both sides need the same mod and game version."),
            _ => ("Bağlantı koptu. İnternetini kontrol et ve tekrar katıl.", "The connection was lost. Check your internet connection and join again."),
        };

        /// <summary>Client: this join (or session) is over. Stop, keep the reason for the menu, and tell whoever shows it.</summary>
        private void FailJoin(JoinFail code, string text)
        {
            bool wasIn = LocalId != Protocol.HostId;
            if (string.IsNullOrEmpty(text)) { var (tr, en) = FailWords(code); text = L.T(tr, en); }
            CoopMod.Log($"Join ended: {code}: {text}");
            Stop();
            Status = text; LastFail = code; LastFailText = text;
            // the menu says why (and asks for a password); without it, at least the old popup
            if (OnJoinFailed == null) { CoopMod.Popup(L.T("ORTAK DÜNYA", "SHARED WORLD"), text); return; }
            foreach (Action<JoinFail, string, bool> one in OnJoinFailed.GetInvocationList()) // the menu and the session guard both listen
                try { one(code, text, wasIn); } catch (Exception e) { HandlerErrors++; CoopMod.Log("Join failure handler: " + e.Message); }
        }

        /// <summary>Host: say no to a peer that is already connected, with a reason code the client understands, then close.</summary>
        private void Refuse(NetPeer peer, JoinFail code, string bothLanguages)
        {
            try
            {
                var rej = Begin(Msg.Reject);
                rej.Put(bothLanguages);
                rej.Put((byte)code); // since 0.15: lets the client ask for the password, or not try again after a kick
                peer.Send(rej, DeliveryMethod.ReliableOrdered);
                _net.TriggerUpdate();
                // the same reason travels with the disconnect itself, in case the message above is still on its way
                _w2.Reset(); _w2.Put((byte)code); _w2.Put(bothLanguages);
                peer.Disconnect(_w2);
            }
            catch (Exception e) { CoopMod.Log("Refusing a peer: " + e.Message); try { peer.Disconnect(); } catch { } }
        }

        /// <summary>Host: remove a player from the game. They are told why, and the same player (address and name) waits two minutes before joining again.</summary>
        internal string Kick(byte id)
        {
            if (Mode != NetMode.Host) return "only the host can do this";
            if (!Remotes.TryGetValue(id, out var info) || info.Peer == null) return "no player " + id;
            var (tr, en) = FailWords(JoinFail.Kicked);
            string words = L.Both(tr, en);
            try
            {
                _kickedUntil[KickKey(info.Address, info.Name)] = Now + KickBlockSeconds;
                var w = Begin(Msg.Kick); w.Put(words);
                info.Peer.Send(w, DeliveryMethod.ReliableOrdered);
                _net.TriggerUpdate();
                _w2.Reset(); _w2.Put((byte)JoinFail.Kicked); _w2.Put(words);
                info.Peer.Disconnect(_w2); // OnPeerDisconnected then tells the others that they left
                Kicks++;
                CoopMod.Log($"Kicked player {id} ({info.Name}) at {info.Address}");
                return null;
            }
            catch (Exception e) { return "kick failed: " + e.Message; }
        }

        /// <summary>Host: let kicked players join again right away (test command; opening the server anew does the same).</summary>
        internal int ForgetKicks() { int n = _kickedUntil.Count; _kickedUntil.Clear(); return n; }

        /// <summary>Host, now and then: everybody's latency to everybody (a client only measures its own).</summary>
        private void SendPings()
        {
            if (Mode != NetMode.Host || Remotes.Count == 0 || Now < _nextPings) return;
            _nextPings = Now + 2f;
            byte n = 0;
            foreach (var r in Remotes.Values) if (r.Welcomed && r.Peer != null) { try { r.Ping = r.Peer.Ping; } catch { } n++; }
            if (n == 0) return;
            var w = Begin(Msg.Pings); w.Put(n);
            foreach (var r in Remotes.Values) if (r.Welcomed && r.Peer != null) { w.Put(r.Id); w.Put((ushort)Math.Clamp(r.Ping, 0, 65000)); }
            Send(w, DeliveryMethod.Unreliable);
        }

        public bool IsConnected => Mode == NetMode.Host || (Mode == NetMode.Client && _hostPeer != null && _hostPeer.ConnectionState == ConnectionState.Connected && LocalId != Protocol.HostId);

        public void StartHost(int port, int maxPlayers, string name)
        {
            Stop();
            _maxPlayers = Math.Max(2, maxPlayers);
            _localName = name;
            // 30 s (0.14: 15 s): LiteNetLib keeps the link alive on its own thread, so only a dead network or a frozen game times
            // out; a longer timeout rides out Wi-Fi/router hiccups (wp15's reconnect and "no word for N s" lines cover the rest)
            _net = new NetManager(this) { AutoRecycle = true, UnconnectedMessagesEnabled = false, DisconnectTimeout = 30000, IPv6Enabled = false };
            if (!_net.Start(port))
            {
                Status = L.T($"Port {port} açılamadı", $"Could not open port {port}");
                _net = null;
                return;
            }
            Mode = NetMode.Host;
            LocalId = Protocol.HostId;
            LastFail = JoinFail.None; LastFailText = "";
            _kickedUntil.Clear();
            _nextId = 1;
            Status = L.T($"Sunucu açık (port {port})", $"Server open (port {port})");
            CoopMod.Log($"Hosting on UDP {port}");
        }

        public void StartClient(string address, int port, string name)
        {
            Stop();
            _localName = name;
            _net = new NetManager(this) { AutoRecycle = true, DisconnectTimeout = 30000, IPv6Enabled = false, EnableStatistics = true }; // statistics: bytes received, for the world download's progress
            _net.Start();
            Mode = NetMode.Client;
            LocalId = Protocol.HostId; // real id arrives with Welcome
            LastFail = JoinFail.None; LastFailText = "";
            JoinTarget = address + ":" + port; JoinStarted = Now; WorldBytesExpected = 0; LocalPing = -1; _helloSent = false;
            Status = L.T($"Bağlanıyor: {address}:{port}", $"Connecting: {address}:{port}");
            CoopMod.Log($"Connecting to {address}:{port}");
            try
            {
                _hostPeer = _net.Connect(address, port, Protocol.ConnectKey);
                if (_hostPeer == null) FailJoin(JoinFail.BadAddress, null);
            }
            // (the status used to be set before Stop(), which put "Off" over it: the player never saw why)
            catch (Exception e) { CoopMod.Log("Connect failed: " + e.Message); FailJoin(JoinFail.BadAddress, null); }
        }

        public void Stop()
        {
            if (_net != null)
            {
                try { _net.Stop(true); } catch { }
            }
            foreach (var id in new List<byte>(Remotes.Keys)) RaiseLeft(id);
            Remotes.Clear();
            _net = null;
            _hostPeer = null;
            _held.Clear(); OnlyNow = null;
            _helloSent = false; WorldBytesExpected = 0;
            Mode = NetMode.Off;
            LocalId = Protocol.HostId;
            Status = L.T("Kapalı", "Off");
            RaiseStopped();
        }

        public void Poll()
        {
            if (OnlyNow == null) ReleaseHeld();
            _net?.PollEvents();
            try { SendPings(); } catch { }
        }

        // ---------- sending ----------
        public NetDataWriter Begin(Msg m) { _w.Reset(); _w.Put((byte)m); return _w; }

        /// <summary>Host: send to every client (optionally except one). Client: send to host.</summary>
        public void Send(NetDataWriter w, DeliveryMethod dm, byte exceptId = 255)
        {
            if (_net == null) return;
            if (Mode == NetMode.Client) { _hostPeer?.Send(w, dm); try { if (_hostPeer != null) NetStats.Out(w.Data[0], w.Length, 1); } catch { } return; }
            int copies = 0;
            foreach (var r in Remotes.Values)
                if (r.Peer != null && r.Welcomed && r.Id != exceptId) { r.Peer.Send(w, dm); copies++; }
            try { if (copies > 0) NetStats.Out(w.Data[0], w.Length, copies); } catch { } // (0.15, wp16) traffic counters
        }

        private void SendTo(NetPeer p, NetDataWriter w, DeliveryMethod dm) => p?.Send(w, dm);

        // ---------- LiteNetLib callbacks ----------
        public void OnConnectionRequest(ConnectionRequest request)
        {
            CoopMod.Log($"Connection request from {request.RemoteEndPoint}");
            if (Mode != NetMode.Host) { request.Reject(); return; }
            // a reason code goes with the refusal, so the friend reads "the server is full" instead of "refused"
            if (Remotes.Count + 1 >= _maxPlayers) { FullRefusals++; RejectRequest(request, JoinFail.Full); return; }
            request.AcceptIfKey(Protocol.ConnectKey);
        }

        private void RejectRequest(ConnectionRequest request, JoinFail code)
        {
            try
            {
                var (tr, en) = FailWords(code);
                _w2.Reset(); _w2.Put((byte)code); _w2.Put(L.Both(tr, en));
                request.Reject(_w2);
                CoopMod.Log($"Connection request from {request.RemoteEndPoint} refused: {code}");
            }
            catch (Exception e) { CoopMod.Log("Refusing a request: " + e.Message); try { request.Reject(); } catch { } }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            if (Mode == NetMode.Off) return; // (r1) queued before a Stop() made earlier in this same poll: see OnNetworkReceive
            if (Mode == NetMode.Client)
            {
                Status = L.T("Bağlandı, el sıkışılıyor…", "Connected, shaking hands…");
                var w = Begin(Msg.Hello);
                w.Put(CoopMod.ModVersion);
                w.Put(CoopMod.GameVersion());
                w.Put(_localName);
                string pw = ""; try { pw = JoinPasswordHash() ?? ""; } catch { }
                w.Put(pw); // since 0.15, at the end: hash of the server password this player typed ("" = none)
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                _helloSent = true;
            }
            else
            {
                var id = AllocId();
                string addr = ""; try { addr = ((IPEndPoint)peer).Address.ToString(); } catch { }
                Remotes[id] = new RemoteInfo { Id = id, Peer = peer, Address = addr };
                peer.Tag = id;
            }
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            if (Mode == NetMode.Client)
            {
                CoopMod.Log("Disconnected: " + info.Reason);
                // the host's own reason, when it sent one with the refusal or the disconnect (full, password, kicked, version)
                JoinFail code = JoinFail.None; string words = null;
                try
                {
                    var data = info.AdditionalData;
                    if (data != null && data.AvailableBytes >= 1)
                    {
                        code = (JoinFail)data.GetByte();
                        if (data.AvailableBytes > 0) words = L.Pick(data.GetString());
                    }
                }
                catch { }
                if (code > JoinFail.Refused && !string.IsNullOrEmpty(words)) code = JoinFail.Refused; // a newer host's reason: its words still say why
                if (code == JoinFail.None || code > JoinFail.Refused)
                {
                    words = null;
                    bool wasIn = LocalId != Protocol.HostId;
                    code = info.Reason switch
                    {
                        DisconnectReason.ConnectionFailed => JoinFail.NoAnswer,
                        DisconnectReason.HostUnreachable => JoinFail.NoAnswer,
                        DisconnectReason.NetworkUnreachable => JoinFail.NoAnswer,
                        DisconnectReason.UnknownHost => JoinFail.BadAddress,
                        DisconnectReason.ConnectionRejected => JoinFail.Refused,
                        DisconnectReason.InvalidProtocol => JoinFail.Refused,
                        DisconnectReason.RemoteConnectionClose => JoinFail.HostClosed,
                        DisconnectReason.Timeout => wasIn || _helloSent ? JoinFail.Lost : JoinFail.NoAnswer,
                        _ => JoinFail.Lost
                    };
                }
                FailJoin(code, words);
                return;
            }
            if (peer.Tag is byte id && Remotes.TryGetValue(id, out var r))
            {
                Remotes.Remove(id);
                RaiseLeft(id);
                if (r.Welcomed)
                {
                    var w = Begin(Msg.PlayerLeft); w.Put(id);
                    Send(w, DeliveryMethod.ReliableOrdered);
                    CoopMod.Hud(L.T($"{r.Name} ayrıldı", $"{r.Name} left"));
                }
            }
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod dm)
        {
            // (r1) LiteNetLib still hands out the events it had queued for this poll after Stop() was called inside one of
            // them (a Kick or a refusal ends the session from inside a handler): they belong to the session that is over.
            // Without this, a friend's state sent just before the kick drew that friend again as a frozen figure.
            if (Mode == NetMode.Off) return;
            if (reader.AvailableBytes < 1) return;
            try { NetStats.In(reader.PeekByte(), reader.AvailableBytes); } catch { } // (0.15, wp16) traffic counters
            var msg = (Msg)reader.GetByte();
            try
            {
                if (Mode == NetMode.Host) HostReceive(peer, reader, msg);
                else ClientReceive(reader, msg);
            }
            catch (Exception e) { CoopMod.Log($"Bad packet {msg}: {e.Message}"); }
        }

        private void HostReceive(NetPeer peer, NetPacketReader r, Msg msg)
        {
            if (!(peer.Tag is byte id) || !Remotes.TryGetValue(id, out var info)) return;
            if (msg == Msg.Hello)
            {
                var modV = r.GetString(); var gameV = r.GetString(); var name = r.GetString(32);
                string pwHash = r.AvailableBytes > 0 ? r.GetString(80) : ""; // since 0.15
                if (modV != CoopMod.ModVersion || (!CoopMod.SameGameVersion(gameV) && !CoopMod.AllowVersionMismatch))
                {
                    Refuse(peer, JoinFail.Version, L.Both(
                        $"Sürüm uyuşmuyor. Sunucu: mod {CoopMod.ModVersion}, oyun {CoopMod.GameVersion()} / Sen: mod {modV}, oyun {gameV}. İki tarafta da aynı mod ve oyun sürümü olmalı.",
                        $"Versions do not match. Server: mod {CoopMod.ModVersion}, game {CoopMod.GameVersion()} / You: mod {modV}, game {gameV}. Both sides need the same mod and game version."));
                    return;
                }
                string need = ""; try { need = HostPasswordHash() ?? ""; } catch { }
                if (need.Length > 0 && !string.Equals(need, pwHash, StringComparison.Ordinal))
                {
                    PasswordRefusals++;
                    CoopMod.Log($"Player '{name}' refused: " + (pwHash.Length == 0 ? "no password given" : "wrong password"));
                    var (ptr, pen) = FailWords(JoinFail.Password);
                    Refuse(peer, JoinFail.Password, L.Both(ptr, pen));
                    return;
                }
                string kickKey = KickKey(info.Address, string.IsNullOrWhiteSpace(name) ? $"Player {id}" : name);
                if (_kickedUntil.TryGetValue(kickKey, out float until))
                {
                    if (Now < until)
                    {
                        KickedRefusals++;
                        CoopMod.Log($"Player '{name}' refused: removed by the host {(int)Math.Ceiling(KickBlockSeconds - (until - Now))} s ago");
                        var (ktr, ken) = FailWords(JoinFail.Kicked);
                        Refuse(peer, JoinFail.Kicked, L.Both(ktr, ken));
                        return;
                    }
                    _kickedUntil.Remove(kickKey);
                }
                if (!CoopMod.SameGameVersion(gameV)) CoopMod.Log($"WARNING: game version mismatch accepted (test mode): host {CoopMod.GameVersion()} / client {gameV}");
                else if (gameV != CoopMod.GameVersion()) CoopMod.Log($"Same game version from another store or build: host {CoopMod.GameVersion()} / client {gameV}");
                info.Name = string.IsNullOrWhiteSpace(name) ? $"Player {id}" : name;
                info.Welcomed = true;
                var wel = Begin(Msg.Welcome); wel.Put(id); wel.Put(_localName);
                // tell the newcomer who is already here
                byte others = 0;
                foreach (var o in Remotes.Values) if (o.Id != id && o.Welcomed) others++;
                wel.Put(others);
                foreach (var o in Remotes.Values) if (o.Id != id && o.Welcomed) { wel.Put(o.Id); wel.Put(o.Name); }
                peer.Send(wel, DeliveryMethod.ReliableOrdered);
                var j = Begin(Msg.PlayerJoined); j.Put(id); j.Put(info.Name);
                Send(j, DeliveryMethod.ReliableOrdered, id);
                RaiseJoined(id, info.Name);
                CoopMod.Hud(L.T($"{info.Name} katıldı", $"{info.Name} joined"));
                return;
            }
            if (!info.Welcomed) return;
            if (msg == Msg.PlayerState)
            {
                // re-stamp with the real id and relay to the others (every field: the one list in PlayerStateData)
                r.GetByte();
                var st = PlayerStateData.Read(r);
                var w = Begin(Msg.PlayerState); w.Put(id); st.Write(w);
                Send(w, DeliveryMethod.Sequenced, id);
                st.ApplyTo(CoopMod.Instance.Players, id);
                return;
            }
            Dispatch(id, r, msg);
        }

        private void ClientReceive(NetPacketReader r, Msg msg)
        {
            switch (msg)
            {
                case Msg.Welcome:
                {
                    LocalId = r.GetByte();
                    var hostName = r.GetString();
                    Remotes[Protocol.HostId] = new RemoteInfo { Id = Protocol.HostId, Name = hostName, Welcomed = true };
                    RaiseJoined(Protocol.HostId, hostName);
                    int n = r.GetByte();
                    for (int i = 0; i < n; i++)
                    {
                        var oid = r.GetByte(); var on = r.GetString();
                        Remotes[oid] = new RemoteInfo { Id = oid, Name = on, Welcomed = true };
                        RaiseJoined(oid, on);
                    }
                    Status = L.T($"Bağlı: {hostName}", $"Connected: {hostName}");
                    CoopMod.Hud(L.T($"{hostName} oyununa bağlandın", $"You joined {hostName}'s game"));
                    break;
                }
                case Msg.Reject:
                {
                    var reason = L.Pick(r.GetString());
                    // (before 0.15 the reason had no code: a version mismatch was the only one)
                    var code = r.AvailableBytes > 0 ? (JoinFail)r.GetByte() : JoinFail.Version;
                    if (code == JoinFail.None || code > JoinFail.Refused) code = JoinFail.Refused;
                    FailJoin(code, reason);
                    break;
                }
                case Msg.Kick:
                {
                    var reason = r.AvailableBytes > 0 ? L.Pick(r.GetString()) : null;
                    FailJoin(JoinFail.Kicked, reason);
                    break;
                }
                case Msg.Pings:
                {
                    int n = r.GetByte();
                    for (int i = 0; i < n && r.AvailableBytes >= 3; i++)
                    {
                        byte pid = r.GetByte(); int ms = r.GetUShort();
                        if (pid == LocalId) continue; // its own figure comes from its own measurement
                        if (Remotes.TryGetValue(pid, out var pi)) pi.Ping = ms;
                    }
                    break;
                }
                case Msg.WorldSize:
                {
                    WorldBytesExpected = Math.Max(0, r.GetInt());
                    try { _worldBytesBase = _net.Statistics.BytesReceived; } catch { _worldBytesBase = 0; }
                    CoopMod.Log($"The host's world is on its way: {WorldBytesExpected / 1024} KB");
                    break;
                }
                case Msg.PlayerJoined:
                {
                    var id = r.GetByte(); var name = r.GetString();
                    Remotes[id] = new RemoteInfo { Id = id, Name = name, Welcomed = true };
                    RaiseJoined(id, name);
                    CoopMod.Hud(L.T($"{name} katıldı", $"{name} joined"));
                    break;
                }
                case Msg.PlayerLeft:
                {
                    var id = r.GetByte();
                    if (Remotes.TryGetValue(id, out var info)) CoopMod.Hud(L.T($"{info.Name} ayrıldı", $"{info.Name} left"));
                    Remotes.Remove(id);
                    RaiseLeft(id);
                    break;
                }
                case Msg.PlayerState:
                {
                    var id = r.GetByte();
                    var st = PlayerStateData.Read(r);
                    // (r1) only players this game knows are here: states travel sequenced, "joined"/"left" reliable-ordered, so
                    // a last state can arrive after the "left" and would bring the figure back (ApplyState adds unknown ids) as a
                    // ghost nothing removes any more. One that comes before the "joined" is simply replaced 50 ms later.
                    if (id != LocalId && Remotes.ContainsKey(id)) st.ApplyTo(CoopMod.Instance.Players, id);
                    break;
                }
                default:
                    Dispatch(Protocol.HostId, r, msg);
                    break;
            }
        }

        private byte AllocId()
        {
            for (int i = 0; i < 250; i++)
            {
                var id = _nextId++;
                if (_nextId >= 250) _nextId = 1;
                if (!Remotes.ContainsKey(id)) return id;
            }
            return 249;
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) => CoopMod.Log($"Socket error {socketError}");
        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }
        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            try { NetStats.Latency(this, peer); } catch { } // (0.15, wp16) round trip per player
            try
            {
                if (Mode == NetMode.Client)
                {
                    LocalPing = latency;
                    if (Remotes.TryGetValue(Protocol.HostId, out var h)) h.Ping = latency; // the way to the host is the same both ways
                }
                else if (peer.Tag is byte id && Remotes.TryGetValue(id, out var r)) r.Ping = latency;
            }
            catch { }
        }
    }
}
