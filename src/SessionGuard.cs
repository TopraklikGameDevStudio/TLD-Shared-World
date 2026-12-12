using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// Session resilience (0.15): what happens when a shared session ends on purpose or breaks.
    ///
    /// Leaving on purpose (CO-OP > LEAVE, F11, quitting the game; Alt+F4 as far as the game still lets a mod run): a client
    /// first sends the host the region it stands in (the host keeps the newest copy of every region; without this, all that
    /// changed there since the last door was gone for the others) and takes a character backup, then says goodbye and
    /// waits a moment for the host's answer. The host saves its world soon after.
    ///
    /// Connection lost (nobody asked for it): the client says so, keeps playing (what it does meanwhile cannot reach the
    /// host, and it is told so), and tries the same host again every 5 s for about a minute. The host knows the player again
    /// by a token it gave them at their first join, drops the dead old connection, and re-admits them WITHOUT a new world
    /// while they still play this session's copy. Every other module then sees an ordinary newcomer (a new player id) and
    /// does what it does for one. If it does not work out: a clear message and a choice (keep playing alone, or the main menu).
    ///
    /// The host closing on purpose: every client is told before the link goes, keeps its character and gets the same
    /// choice; nobody tries to reconnect. A kick (the menu module) never reconnects either.
    ///
    /// Host autosave: the host's save is the only world that lasts, so while friends are connected the host saves every few
    /// minutes (setting) and soon after a friend leaves, but only when its game is settled (no loading, menu, pause, struggle,
    /// sleep, job, being down ...). Before the worst, both sides say "no answer for a few seconds".
    ///
    /// Nothing here runs in single player: it all starts from a co-op connection and ends with it.
    /// </summary>
    internal static class SessionGuard
    {
        // ---- on the wire (Msg.Leaving, Msg.Rejoin, Msg.RejoinAnswer, Msg.HostClosing) ----
        internal const byte ReasonAck = 0, ReasonLeave = 1, ReasonQuit = 2, ReasonTest = 3, ReasonByeHost = 4;
        private const byte VerdictNew = 0, VerdictResume = 1, VerdictStale = 2, VerdictNotice = 3;
        private const byte FlagRegion = 1, FlagBackup = 2;   // Leaving: what came before it
        private const byte FlagInCopy = 1;                    // Rejoin: still playing the co-op copy the token belongs to

        // ---- why a connection ended, as the menu module (wp7, Network.JoinFail) numbers it; read as numbers, the enum is theirs ----
        private const int FailVersion = 1, FailPassword = 3, FailKicked = 4, FailNoAnswer = 5, FailLost = 7, FailRefused = 9;
        private const int FailUnknown = -1;    // nobody said why (that module is not there): judged from the link itself
        private const int FailPlainStop = -2;  // that module is there and said nothing: a plain Stop() by somebody in this game

        // ---- timing ----
        private const float RetryEvery = 5f;        // one connect try of LiteNetLib lasts about 5 s by itself (10 x 500 ms)
        private const int MaxTries = 12;            // so about a minute in all
        private const float ResumeWindow = 150f;    // host: how long after losing a player their token still re-admits them
        private const float SilentWarnMs = 4000f;   // nothing heard from the other side this long: say so
        private const float LostSilenceMs = 3000f;  // (without the menu module's reasons) this much silence before the end = a lost link
        private const float LeaveWait = 1.5f, LeaveWaitRegion = 3f, CloseWait = 1.2f; // how long a goodbye holds the game
        private const float LeaveWaitSending = 6f;  // ... at most, while a big region copy is still going out

        private static CoopMod _mod;
        private static Network Net => _mod?.Net;
        private static float Now => Time.realtimeSinceStartup;
        private static MelonPreferences_Entry<int> _autosaveMin;
        private static MelonPreferences_Entry<bool> _reconnect;
        private static bool _joinHook, _quitHook;

        // =====================================================================================
        // client: the session this game is in, and the moment it ended
        // =====================================================================================
        private static string _token = "";          // the host's token for this player (Msg.RejoinAnswer); "" = none yet
        private static string _target = "";         // the host it was welcomed by, as "ip:port": where a reconnect goes
        private static bool _inSession, _inGame;    // last look: connected and playing the co-op world with a token / not at the main menu
        private static float _silenceMs, _nextLook, _nextSilentLine;
        private static bool _saidSilent;
        private static NetMode _lastMode = NetMode.Off;
        private static bool _deliberate;            // this game is ending the connection on purpose (leave, quit, stop server)
        private static bool _hostClosing; private static byte _hostClosingReason;   // the host said it closes the session
        private static bool _leaveSent, _leaveAcked; private static int _leaveReq, _reqSeq; private static float _leaveAt = -1f;
        private static bool _askedInCopy;           // the last Rejoin said "still in my copy" (a refusal must then be explained)
        private static bool _answered;              // the host has answered this connection's Rejoin
        private static float _leaveOpUntil = -1f;   // async leave (test command): disconnect once the answer is here or this passes
        // captured when the link stopped (OnStopped), judged a moment later when the reason is known
        private static bool _stopPending, _stopSeenReason, _stopInSession, _stopDeliberate, _stopHostClosing, _stopWasHost;
        private static byte _stopHostReason; private static float _stopSilenceMs;

        // reconnect
        private enum Phase { Idle, Reconnecting, Resuming }
        private static Phase _phase = Phase.Idle;
        private static int _try;
        private static float _phaseSince, _nextTry, _deadline, _tryStarted, _notInGameSince = -1f, _resumeAskedAt = -1f;
        private static bool _myTry, _startingTry, _abortingTry, _askedAgain;
        private static float _testCutAt = -100f, _testCutUntil = -1f;   // dropnet: when the line was cut, and tries fail until then

        // the choice offered when the session is over (keep playing alone / main menu), and the way to the menu
        private static string _choiceTitle, _choiceText; private static float _choiceSince = -1f, _nextChoiceLook;
        private static System.Action _choiceAction; private static Panel_Confirmation.CallbackDelegate _choiceDelegate; // kept alive while the box is up
        private static float _menuTripAt = -1f, _nextMenuLook; private static bool _menuQuitAsked, _menuPushed; private static float _menuQuitAt;

        // =====================================================================================
        // host: who has a token, who left on purpose, autosave
        // =====================================================================================
        private sealed class Seat { public string Token = "", Name = ""; public byte Id; public float LeftAt = -1f; public bool OnPurpose, Resumed; }
        private static readonly Dictionary<string, Seat> _seats = new();
        private static readonly HashSet<byte> _leaving = new();        // said Leaving: their disconnect is on purpose
        private static readonly HashSet<byte> _closeAcks = new();      // answered Msg.HostClosing
        private static readonly Dictionary<byte, float> _quietMs = new();   // last look: ms since each friend was heard
        private static readonly HashSet<byte> _quietWarned = new();
        private static readonly HashSet<byte> _oldLinks = new();       // dead old connections of reconnected players, being dropped
        private static string _backName; private static byte _backId; private static float _backAt = -1f; // "X reconnected", said after the old link's "left"
        private static bool _hostOn, _hostCloseSent;
        private static float _nextPeriodic = -1f, _saveSoonAt = -1f, _nextSaveTry, _nextSaveLook;
        private static DateTime _soonSinceUtc; private static string _soonWhy = "";
        private sealed class SaveWait { public string Path; public DateTime Old; public float At; public string Why; }
        private static SaveWait _saveWait;
        private static string _saidSkip = "";

        // ---- for the state dump and the test commands ----
        internal static int Drops, Reconnects, Resumes, Fails, Leaves, LeaveAcks, HostCloses, Ghosts, Rejoins, Saves, SavesFailed, Errors;
        internal static string LastLeave = "-", LastClose = "-", LastResume = "-", LastSave = "-", LastSkip = "-", LastNote = "-";
        private static readonly HashSet<string> _said = new();

        // =====================================================================================
        // public face (for the lead, the menu module and the downed module)
        // =====================================================================================
        /// <summary>True while a lost session is being got back (tries running, or back in and waiting for the host's word).
        /// The downed module keeps a downed player down meanwhile; the join code says nothing about "go to the main menu".</summary>
        internal static bool Reconnecting => _phase != Phase.Idle;

        /// <summary>A join made now, inside the game, may be taken back without a new world (this game holds a token of the
        /// host's session and plays the co-op copy): the join code waits for the host's word instead of "go to the main menu".</summary>
        internal static bool MayResume => _token.Length > 0 && InCopyNow();

        /// <summary>At the game's main menu. (Not "!WorldSync.InGame()": that may also be false for a moment on a loading screen,
        /// and a loading screen must neither end a reconnect nor refuse a resume.)</summary>
        private static bool AtMainMenu() { try { return GameManager.IsMainMenuActive(); } catch { return false; } }

        /// <summary>This game plays the co-op copy of the world right now (the co-op save is loaded, not the main menu).</summary>
        private static bool InCopyNow()
        {
            try { return !AtMainMenu() && CoopMod.CurrentSaveIs(_mod.Transfer.GetLastCoopSlot()); } catch { return false; }
        }

        /// <summary>The two settings, for the menu module's settings page.</summary>
        internal static MelonPreferences_Entry<int> AutosaveSetting => _autosaveMin;
        internal static MelonPreferences_Entry<bool> ReconnectSetting => _reconnect;

        /// <summary>"Connection lost, reconnecting… 3/12" for the menu's status line, or null when not reconnecting.</summary>
        internal static string ReconnectLine() => _phase == Phase.Idle ? null
            : _phase == Phase.Resuming ? L.T("Yeniden bağlandı, sunucunun onayı bekleniyor…", "Reconnected, waiting for the host's word…")
            : L.T($"Bağlantı koptu, yeniden bağlanılıyor… {Math.Max(1, _try)}/{MaxTries}", $"Connection lost, reconnecting… {Math.Max(1, _try)}/{MaxTries}");

        /// <summary>Host: friends whose connection was lost lately (they may still come back), with the seconds since.</summary>
        internal static List<(string Name, int Seconds)> RecentlyLost()
        {
            var list = new List<(string, int)>();
            float now = Now;
            foreach (var s in _seats.Values)
                if (s.LeftAt >= 0f && !s.OnPurpose && now - s.LeftAt <= ResumeWindow) list.Add((s.Name, (int)(now - s.LeftAt)));
            return list;
        }

        /// <summary>
        /// The menu module's "a join ended" handler asks this first: true = this module tells the player itself (a lost
        /// session is being got back, a reconnect try failed, the host closed on purpose), so the usual message is not shown.
        /// code = Network.JoinFail as a number. Has no side effects.
        /// </summary>
        internal static bool TakesOverJoinFailure(int code, bool wasIn)
        {
            try { var a = Decide(code); return a != After.Nothing && a != After.TryRefused; } catch { return false; }
        }

        // =====================================================================================
        // install
        // =====================================================================================
        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            try
            {
                var cat = MelonPreferences.GetCategory("TLDCoop");
                if (cat != null)
                {
                    _autosaveMin = cat.CreateEntry("SunucuOtoKayitDakika", 10, "Host: while friends are connected, save the shared world every this many minutes, and soon after one leaves (0 = only the game's own saves) / Sunucu: arkadaslar bagliyken ortak dunyayi bu kadar dakikada bir ve biri ayrilinca kisa sure sonra kaydet (0 = sadece oyunun kendi kayitlari)");
                    _reconnect = cat.CreateEntry("YenidenBaglan", true, "If the connection to the host is lost, try again by itself for a minute and carry on in the same world / Sunucuyla baglanti koparsa bir dakika boyunca kendiliginden yeniden dene ve ayni dunyada devam et");
                }
            }
            catch (Exception e) { CoopMod.Log("Session guard settings: " + e.Message); }

            var net = mod.Net;
            net.OnMessage += OnMessage;
            net.OnRemoteJoined += OnRemoteJoined;
            net.OnRemoteLeft += OnRemoteLeft;
            net.OnStopped += OnStopped;
            // (integration) wp7 is merged: subscribe directly (HookJoinFailed below was the reflection fallback for a build without it)
            net.OnJoinFailed += (c, t, w) => OnJoinEnded((int)c, t, w); _joinHook = true;
            // runs before the mod's own OnApplicationQuit (lower number first), which stops the network
            try { MelonEvents.OnApplicationQuit.Subscribe(OnQuit, -1000, false); _quitHook = true; }
            catch (Exception e) { CoopMod.Log("Session guard: no quit hook (" + e.Message + ")"); }
            CoopMod.AddTick("Session", Tick);
            RegisterTests();
            TestHarness.AddState("session", StateLine);
            CoopMod.Log($"Session guard: ready (host autosave every {Minutes()} min, reconnect {(ReconnectOn ? "on" : "off")}, "
                + $"why a link ended: {(_joinHook ? "told by the menu module" : "judged from the link")}, goodbye on quitting: {_quitHook})");
        }

        private static int Minutes() { try { return _autosaveMin != null ? Mathf.Clamp(_autosaveMin.Value, 0, 240) : 10; } catch { return 10; } }
        private static bool ReconnectOn { get { try { return _reconnect == null || _reconnect.Value; } catch { return true; } } }

        /// <summary>
        /// The menu module (wp7, 0.15) raises Network.OnJoinFailed(JoinFail code, string text, bool wasIn) whenever a connection
        /// ends with a reason: the exact cause (lost, kicked, host closed ...). It is merged before this package, so it is
        /// reached by name: this file builds on the base too. Without it the cause is judged from the link (see Decide).
        /// </summary>
        private static bool HookJoinFailed(Network net)
        {
            try
            {
                var ev = typeof(Network).GetEvent("OnJoinFailed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (ev == null) return false;
                var t = ev.EventHandlerType;
                var args = t != null && t.IsGenericType ? t.GetGenericArguments() : null;
                if (args == null || args.Length != 3 || !args[0].IsEnum || args[1] != typeof(string) || args[2] != typeof(bool))
                {
                    CoopMod.Log("Session guard: Network.OnJoinFailed has an unexpected shape, not used");
                    return false;
                }
                var m = typeof(SessionGuard).GetMethod(nameof(JoinFailedOf), BindingFlags.Static | BindingFlags.NonPublic)?.MakeGenericMethod(args[0]);
                var add = ev.GetAddMethod(true);
                if (m == null || add == null) return false;
                add.Invoke(net, new object[] { Delegate.CreateDelegate(t, m) });
                return true;
            }
            catch (Exception e) { CoopMod.Log("Session guard: Network.OnJoinFailed could not be used (" + e.Message + ")"); return false; }
        }

        private static void JoinFailedOf<T>(T code, string text, bool wasIn) where T : struct
        {
            int c; try { c = Convert.ToInt32(code, CultureInfo.InvariantCulture); } catch { c = FailUnknown; }
            OnJoinEnded(c, text, wasIn);
        }

        /// <summary>A connection ended with a known reason (code = Network.JoinFail as a number). Called by the menu module's event.</summary>
        internal static void OnJoinEnded(int code, string text, bool wasIn)
        {
            try
            {
                _stopSeenReason = true; _stopPending = false;
                Act(Decide(code), code);
            }
            catch (Exception e) { Oops("join ended", e); }
        }

        // =====================================================================================
        // every frame
        // =====================================================================================
        private static void Tick(string scene)
        {
            var net = Net;
            if (net == null) return;
            float now = Now;
            // the link stopped without a reason being told (no menu module, or a plain Stop()): judge it now
            if (_stopPending) { _stopPending = false; if (!_stopSeenReason) Act(Decide(_joinHook ? FailPlainStop : FailUnknown), _joinHook ? FailPlainStop : FailUnknown); }

            if (net.Mode == NetMode.Host) TickHost(net, now);
            else if (_hostOn) { _hostOn = false; _saveWait = null; _saveSoonAt = -1f; _nextPeriodic = -1f; _quietMs.Clear(); _quietWarned.Clear(); }
            if (net.Mode == NetMode.Client) TickLink(net, now);
            else { _inSession = false; _silenceMs = 0f; }
            if (_phase != Phase.Idle) TickReconnect(net, now);
            if (_leaveOpUntil > 0f) TickLeaveOp(net, now);
            if (_choiceSince >= 0f) TickChoice(now);
            if (_menuTripAt >= 0f) TickMenuTrip(now);
            _lastMode = net.Mode;
        }

        /// <summary>Client: what the link looks like right now, and a word when the host has gone quiet.</summary>
        private static void TickLink(Network net, float now)
        {
            if (now >= _nextLook) { _nextLook = now + 0.25f; _inGame = !AtMainMenu(); }
            if (!net.IsConnected) { _inSession = false; _silenceMs = 0f; return; }
            float silent = 0f;
            try { var p = net.HostPeer; if (p != null) silent = p.TimeSinceLastPacket; } catch { }
            _silenceMs = silent;
            bool shared = false; try { shared = _mod.Transfer.ClientInCoopWorld; } catch { }
            _inSession = shared && _token.Length > 0 && _inGame;
            // the host's game is heard 20 times a second (and LiteNetLib pings every second): seconds of silence mean trouble
            if (silent >= SilentWarnMs && _inGame)
            {
                if (now >= _nextSilentLine)
                {
                    _nextSilentLine = now + 5f;
                    if (!_saidSilent) CoopMod.Log($"Session: nothing heard from the host for {silent / 1000f:0} s");
                    _saidSilent = true;
                    Say(L.T($"Sunucudan {silent / 1000f:0} saniyedir ses yok… bağlantı bekleniyor", $"No word from the host for {silent / 1000f:0} s… waiting for the connection"), 4f, false);
                }
            }
            else if (_saidSilent && silent < 1000f)
            {
                _saidSilent = false;
                Say(L.T("Sunucuyla bağlantı geri geldi", "The connection to the host is back"), 3f, false);
            }
        }

        // =====================================================================================
        // the link has stopped
        // =====================================================================================
        private static void OnStopped()
        {
            try
            {
                if (_startingTry) return; // our own reconnect try starts with a Stop(): nothing has ended
                // what was true just before, for the judgement a moment later (the reason, if any, comes right after this)
                _stopPending = true; _stopSeenReason = false;
                _stopInSession = _inSession; _stopSilenceMs = _silenceMs; _stopWasHost = _lastMode == NetMode.Host;
                _stopDeliberate = _deliberate || _leaveSent; _stopHostClosing = _hostClosing; _stopHostReason = _hostClosingReason;
                _inSession = false; _silenceMs = 0f; _saidSilent = false;
                _deliberate = false; _hostClosing = false; _leaveSent = false; _leaveAt = -1f; _leaveOpUntil = -1f;
                // the session is over for a host: its tokens with it (a new hosting session hands out new ones)
                _seats.Clear(); _leaving.Clear(); _closeAcks.Clear(); _quietMs.Clear(); _quietWarned.Clear(); _oldLinks.Clear();
                _backAt = -1f; _hostCloseSent = false;
            }
            catch (Exception e) { Oops("stopped", e); }
        }

        private enum After { Nothing, Reconnect, TryFailed, TryRefused, TryStoppedByPlayer, HostClosed }

        /// <summary>
        /// What the end of a link means. code: Network.JoinFail as a number, FailUnknown (nobody can tell) or FailPlainStop
        /// (somebody in this game called Stop()). Pure: it only reads what was captured, so the menu module can ask it too.
        /// </summary>
        private static After Decide(int code)
        {
            if (_phase != Phase.Idle)
            {
                // one of our reconnect tries ended
                if (code == FailKicked || code == FailPassword || code == FailVersion || code == FailRefused) return After.TryRefused;
                if (code == FailPlainStop) return _abortingTry ? After.TryFailed : After.TryStoppedByPlayer;
                // without the menu module: Network.Stop() leaves exactly the "Off" text, a failed try writes its reason over it
                if (code == FailUnknown) return !_abortingTry && StatusIsOff() ? After.TryStoppedByPlayer : After.TryFailed;
                return After.TryFailed; // no answer, server full (the old connection still holds a place), lost, closed ...
            }
            if (!_stopInSession || _stopWasHost || _stopDeliberate) return After.Nothing;
            if (_stopHostClosing) return After.HostClosed;
            if (code == FailKicked) return After.Nothing;
            bool cut = Now - _testCutAt < 5f; // dropnet
            // a timed-out link has been silent for the whole timeout; one closed on purpose was heard a moment before
            bool lost = cut || code == FailLost || code == FailNoAnswer || (code == FailUnknown && _stopSilenceMs >= LostSilenceMs);
            return lost ? After.Reconnect : After.Nothing;
        }

        private static void Act(After a, int code)
        {
            switch (a)
            {
                case After.Reconnect: StartReconnect(CodeName(code)); break;
                case After.HostClosed: HostClosedFlow(); break;
                case After.TryFailed:
                    _myTry = false; _abortingTry = false;
                    if (_phase == Phase.Resuming) { _phase = Phase.Reconnecting; _nextTry = Mathf.Max(_nextTry, Now + 1f); Note("dropped again before the host answered"); }
                    break;
                case After.TryRefused: EndReconnect($"the host refused the reconnect ({CodeName(code)})"); break;
                case After.TryStoppedByPlayer: EndReconnect("the player ended co-op"); break;
                default:
                    if (_stopInSession && !_stopWasHost)
                        Note(_stopDeliberate ? "left on purpose: no reconnect" : $"the link ended ({CodeName(code)}): not a lost connection, no reconnect");
                    break;
            }
        }

        private static bool StatusIsOff() { try { return Net.Status == L.T("Kapalı", "Off"); } catch { return false; } }

        private static string CodeName(int code) => code switch
        {
            FailUnknown => "reason not told", FailPlainStop => "stopped in this game", FailLost => "lost", FailNoAnswer => "no answer",
            FailKicked => "kicked", FailPassword => "password", FailVersion => "version", FailRefused => "refused", 2 => "server full",
            6 => "bad address", 8 => "host closed", _ => "reason " + code,
        };

        // =====================================================================================
        // reconnect (client)
        // =====================================================================================
        private static void StartReconnect(string why)
        {
            Drops++;
            float now = Now;
            if (!ReconnectOn || string.IsNullOrEmpty(_target))
            {
                Note($"connection lost ({why}); reconnect {(ReconnectOn ? "impossible: the host's address is not known" : "is switched off")}");
                OfferChoice(L.T("Sunucuyla bağlantı koptu. Kendi kopyanda tek başına devam edebilirsin (yaptıkların sunucuya ulaşmaz; tekrar katılınca dünya sunucudan gelir, karakterin seninle gelir) ya da ana menüye dönebilirsin.",
                                "The connection to the host was lost. You can keep playing alone on your copy (what you do will not reach the host; when you join again the world comes from the host and your character comes with you) or go back to the main menu."));
                return;
            }
            Reconnects++;
            _phase = Phase.Reconnecting; _try = 0; _phaseSince = now; _nextTry = now + 1f; _deadline = now + MaxTries * RetryEvery;
            _myTry = false; _abortingTry = false; _notInGameSince = -1f; _resumeAskedAt = -1f;
            Note($"connection lost ({why}); reconnecting to {_target} every {RetryEvery:0} s, at most {MaxTries} tries");
            Say(L.T("Sunucuyla bağlantı koptu, yeniden bağlanılıyor… Bu arada yaptıkların sunucuya ulaşmaz.", "Connection to the host lost, reconnecting… What you do meanwhile will not reach the host."), 6f, true);
        }

        private static void TickReconnect(Network net, float now)
        {
            if (net.Mode == NetMode.Host) { EndReconnect("this game started hosting"); return; }
            // back at the main menu: the player decides there (a join from the menu brings a fresh world anyway)
            if (now >= _nextLook) { _nextLook = now + 0.25f; _inGame = !AtMainMenu(); }
            if (!_inGame) { if (_notInGameSince < 0f) _notInGameSince = now; else if (now - _notInGameSince > 3f) { EndReconnect("the game was left for the menu"); return; } }
            else _notInGameSince = -1f;

            if (_phase == Phase.Resuming)
            {
                if (!net.IsConnected) return; // the end of the link is judged in OnStopped/Decide
                // the host may sit in a region load holding everything but region messages: give it time, ask once more
                if (!_askedAgain && now - _resumeAskedAt > 12f) { _askedAgain = true; SendRejoin(net); Note("asked the host again (no answer in 12 s)"); }
                if (now - _resumeAskedAt > 45f)
                {
                    _phase = Phase.Idle;
                    Note("the host never answered the reconnect: connected, but not in the shared world");
                    OfferChoice(L.T("Sunucuya yeniden bağlandın ama sunucu ortak dünyaya geri almadı. Ana menüye dönüp tekrar katılabilirsin.", "You reconnected, but the host did not take you back into the shared world. Go back to the main menu and join again."), true);
                }
                return;
            }

            // Reconnecting
            if (net.Mode == NetMode.Client)
            {
                // a join started by the player takes over (its Rejoin still carries the token, so it can still come back in)
                if (!_myTry) { EndReconnect("the player started a join"); return; }
                if (!net.IsConnected && now - _tryStarted > 20f) AbortTry(net);
                return; // welcomed: OnRemoteJoined moves on
            }
            if (now < _nextTry) return;
            if (_try >= MaxTries || now >= _deadline + 1f) { Fail(); return; }
            _try++; _nextTry = now + RetryEvery;
            Say(ReconnectLine(), 4.5f, true);
            if (now < _testCutUntil) { Note($"try {_try}/{MaxTries} not made (dropnet: the line stays cut {_testCutUntil - now:0} s more)"); return; }
            StartTry(net, now);
        }

        private static void StartTry(Network net, float now)
        {
            if (!SplitTarget(_target, out var host, out var port)) { Note("the host's address '" + _target + "' cannot be read"); Fail(); return; }
            _myTry = true; _tryStarted = now; _askedAgain = false;
            _startingTry = true;
            try { _mod.Players.Clear(); net.StartClient(host, port, PlayerName()); }
            catch (Exception e) { Oops("reconnect try", e); }
            finally { _startingTry = false; }
            CoopMod.Log($"Session: reconnect try {_try}/{MaxTries} to {host}:{port}");
        }

        private static void AbortTry(Network net)
        {
            Note("a reconnect try hung for 20 s: given up");
            _abortingTry = true;
            try { net.Stop(); } catch { }
        }

        private static void EndReconnect(string why)
        {
            if (_phase == Phase.Idle) return;
            _phase = Phase.Idle; _myTry = false; _abortingTry = false; _testCutUntil = -1f;
            Note("reconnect ended: " + why);
        }

        private static void Fail()
        {
            Fails++;
            _phase = Phase.Idle; _myTry = false; _testCutUntil = -1f;
            Note($"could not reconnect after {_try} tries ({Now - _phaseSince:0} s)");
            OfferChoice(L.T("Sunucuya yeniden bağlanılamadı. Kendi kopyanda tek başına devam edebilirsin (yaptıkların sunucuya ulaşmaz; tekrar katılınca dünya sunucudan gelir, karakterin seninle gelir) ya da ana menüye dönebilirsin.",
                            "Could not reconnect to the host. You can keep playing alone on your copy (what you do will not reach the host; when you join again the world comes from the host and your character comes with you) or go back to the main menu."));
        }

        private static string PlayerName()
        {
            try { var n = MelonPreferences.GetEntryValue<string>("TLDCoop", "OyuncuAdi"); if (!string.IsNullOrWhiteSpace(n)) return n; } catch { }
            return Environment.UserName;
        }

        private static bool SplitTarget(string t, out string host, out int port)
        {
            host = null; port = 0;
            if (string.IsNullOrEmpty(t)) return false;
            int c = t.LastIndexOf(':');
            if (c <= 0 || !int.TryParse(t.Substring(c + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port <= 0 || port > 65535) return false;
            host = t.Substring(0, c);
            return host.Length > 0;
        }

        private static string Endpoint(NetPeer p)
        {
            try { return p != null && p.Address != null ? p.Address + ":" + p.Port.ToString(CultureInfo.InvariantCulture) : null; } catch { return null; }
        }

        /// <summary>Client: tell the host who this is (its token) and whether it still plays that session's copy of the world.</summary>
        private static void SendRejoin(Network net)
        {
            byte flags = 0;
            if (_token.Length > 0 && InCopyNow()) flags |= FlagInCopy;
            _askedInCopy = (flags & FlagInCopy) != 0;
            var w = net.Begin(Msg.Rejoin);
            w.Put(_token ?? ""); w.Put(flags); w.Put(CoopMod.CurrentScene() ?? "");
            net.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void OnRemoteJoined(byte id, string name)
        {
            try
            {
                var net = Net;
                if (net == null || net.Mode != NetMode.Client || id != Protocol.HostId) return;
                // a new connection: whatever ended the last one is over
                _deliberate = false; _hostClosing = false; _leaveSent = false; _answered = false;
                var ep = Endpoint(net.HostPeer);
                if (ep != null) _target = ep;
                SendRejoin(net);
                if (_phase == Phase.Reconnecting) { _phase = Phase.Resuming; _resumeAskedAt = Now; _myTry = false; Note($"back in touch with the host after {Now - _phaseSince:0} s, asking to carry on"); }
            }
            catch (Exception e) { Oops("joined", e); }
        }

        private static void OnRejoinAnswer(Network net, NetDataReader r)
        {
            byte verdict = r.GetByte();
            if (verdict == VerdictNotice)
            {
                // not about this game: a friend came back (sent after their old link's "left", so this line is the last word)
                string who = r.AvailableBytes > 0 ? r.GetString(64) : "?";
                Say(L.T($"{who} yeniden bağlandı", $"{who} reconnected"), 4f, false);
                return;
            }
            string token = r.AvailableBytes > 0 ? r.GetString(64) : "";
            if (!string.IsNullOrEmpty(token)) _token = token;
            bool resuming = _phase == Phase.Resuming;
            bool first = !_answered; _answered = true; // (an ask resent after 12 s gets a second, identical answer)
            if (verdict == VerdictResume)
            {
                // a second answer to a resent ask: already back in, nothing more to do
                bool already = false; try { already = _mod.Transfer.ClientInCoopWorld; } catch { }
                if (already && !resuming) return;
                if (!InCopyNow() || !net.IsConnected) { Note("the host would take this game back, but it is no longer in its copy of the world"); if (resuming) _phase = Phase.Idle; return; }
                try { _mod.Transfer.ResumeCoopWorld(); }
                catch (Exception e) { Oops("resume", e); if (resuming) _phase = Phase.Idle; return; }
                _phase = Phase.Idle; Resumes++;
                LastResume = $"{DateTime.Now:HH:mm:ss} as player {net.LocalId}" + (resuming ? $" after {Now - _phaseSince:0} s and {_try} tr{(_try == 1 ? "y" : "ies")}" : " (joined again by hand)");
                Note("back in the shared world without a new world: " + LastResume);
                Say(L.T("Yeniden bağlandın: ortak dünyada kaldığın yerden devam ediyorsun", "Reconnected: you carry on in the shared world where you were"), 5f, true);
                try { CharBackup.Instance?.Soon(3f); } catch { }
                return;
            }
            // a first join (from the main menu): the token is kept, the world comes as usual. Only a game that asked to carry on
            // in its copy (a reconnect, or a join made by hand inside the game) is told why that cannot be.
            if ((!resuming && !_askedInCopy) || !first) return;
            _phase = Phase.Idle;
            Note(verdict == VerdictStale ? "the host does not take this copy back (another session, or gone too long): a fresh world is needed" : "the host has a new session: a fresh world is needed");
            OfferChoice(verdict == VerdictStale
                ? L.T("Sunucuya bağlandın ama dünya kopyan bu oturumun değil (ya da çok eski). Ana menüye dönüp tekrar katıl: dünya yeniden gelir, karakterin seninle gelir.", "You are connected, but your copy of the world is not from this session (or too old). Go back to the main menu and join again: the world comes again and your character comes with you.")
                : L.T("Sunucu yeni bir oturum açmış. Ana menüye dönüp tekrar katıl: dünya yeniden gelir, karakterin seninle gelir.", "The host has started a new session. Go back to the main menu and join again: the world comes again and your character comes with you."), true);
        }

        // =====================================================================================
        // leaving on purpose (client) and closing the session (host)
        // =====================================================================================
        /// <summary>
        /// Call right before this game ends co-op on purpose (CO-OP > LEAVE / STOP SERVER, F11, quitting): a client hands the
        /// host what only it has and says goodbye, a host tells its friends it is closing. Holds the game at most ~3 s
        /// (usually a few hundred ms). Never throws. Must not be called from inside a network message handler.
        /// </summary>
        internal static void BeforeDeliberateStop(byte reason = ReasonLeave)
        {
            if (_inStop) return;
            _inStop = true;
            try
            {
                if (_phase != Phase.Idle) EndReconnect("the player ended co-op");
                _choiceSince = -1f;
                var net = Net;
                if (net == null || net.Mode == NetMode.Off) return;
                _deliberate = true; // whatever ends the link next was on purpose: no reconnect
                if (net.Mode == NetMode.Host) CloseHosting(net, reason);
                else if (net.IsConnected && !_leaveSent) LeaveNow(net, reason);
            }
            catch (Exception e) { Oops("before stopping", e); }
            finally { _inStop = false; }
        }
        private static bool _inStop;

        /// <summary>Client: the region this game stands in, the character, and the goodbye go out (in this order, on one ordered channel).</summary>
        private static bool SendLeave(Network net, byte reason, out string what)
        {
            what = "";
            if (net.Mode != NetMode.Client || !net.IsConnected) { what = "not connected"; return false; }
            byte flags = 0;
            int bytes = 0; string regionWhy = "";
            try { bytes = PushRegion(net, out regionWhy); } catch (Exception e) { regionWhy = "failed: " + e.Message; }
            if (bytes > 0) flags |= FlagRegion;
            what = bytes > 0 ? $"region sent ({bytes / 1024} KB)" : $"region not sent ({regionWhy})";
            if (TakeBackupNow("leaving")) { flags |= FlagBackup; what += ", character backup taken"; }
            else what += ", no character backup";
            _leaveReq = ++_reqSeq; _leaveAcked = false; _leaveAt = Now; _leaveSent = true; _deliberate = true;
            var w = net.Begin(Msg.Leaving); w.Put(_leaveReq); w.Put(reason); w.Put(flags);
            net.Send(w, DeliveryMethod.ReliableOrdered);
            Flush(net);
            Leaves++;
            return true;
        }

        private static void LeaveNow(Network net, byte reason)
        {
            if (!SendLeave(net, reason, out var what)) return;
            bool region = what.StartsWith("region sent");
            bool acked = WaitFor(net, () => _leaveAcked, region ? LeaveWaitRegion : LeaveWait, region ? LeaveWaitSending : 0f);
            LastLeave = $"{ReasonName(reason)}: {what}; host's answer: {(acked ? $"in {(Now - _leaveAt) * 1000f:0} ms" : "none in time")}";
            Note("left on purpose: " + LastLeave);
        }

        /// <summary>Test command: the same goodbye without holding the game; the link is closed once the host has answered.</summary>
        private static bool LeaveAsync(byte reason)
        {
            var net = Net;
            if (!SendLeave(net, reason, out var what)) { LastLeave = what; return false; }
            LastLeave = $"{ReasonName(reason)}: {what}; waiting for the host's answer";
            _leaveOpUntil = Now + (what.StartsWith("region sent") ? 5f : 2.5f);
            return true;
        }

        private static void TickLeaveOp(Network net, float now)
        {
            if (net.Mode != NetMode.Client) { _leaveOpUntil = -1f; return; }
            if (!_leaveAcked && (now < _leaveOpUntil || (PendingReliable(net) > 0 && now < _leaveAt + LeaveWaitSending + 2f))) return;
            LastLeave = LastLeave.Replace("waiting for the host's answer", _leaveAcked ? $"host's answer in {(now - _leaveAt) * 1000f:0} ms" : "no answer in time");
            _leaveOpUntil = -1f;
            Note("left on purpose: " + LastLeave);
            try { _mod.Disconnect(); } catch (Exception e) { Oops("disconnect", e); }
        }

        /// <summary>Client: have the game write the region this game stands in and send it to the host as its newest copy.</summary>
        private static int PushRegion(Network net, out string why)
        {
            why = "";
            var h = SceneHandoff.Instance;
            if (h == null) { why = "no region hand-over"; return 0; }
            if (!WorldSync.InGame()) { why = "not in the world"; return 0; }
            bool shared = false; try { shared = _mod.Items.SharedWorld; } catch { }
            if (!shared) { why = "not in the shared world"; return 0; }
            string key = h.HereKey;
            if (string.IsNullOrEmpty(key)) { why = "between regions"; return 0; }
            string scene = CoopMod.CurrentScene() ?? key;
            // the host standing in the same region keeps its own state (it ignores a copy of a region it stands in)
            try { if (_mod.Players.TryGetState(Protocol.HostId, out var hs, out _) && hs == scene) { why = "the host is there itself"; return 0; } } catch { }
            var data = h.SerializeNow(key); // refuses by itself while loading or on the way out
            if (data == null || data.Length == 0) { why = "the game could not write it right now"; return 0; }
            if (data.Length > 16 * 1024 * 1024) { why = "too big"; return 0; }
            h.SendBlob(Protocol.HostId, SceneHandoff.KLeft, 0, net.LocalId, key, scene, data);
            return data.Length;
        }

        private static bool TakeBackupNow(string why)
        {
            try
            {
                var b = CharBackup.Instance;
                if (b == null || !b.Wanted()) return false; // not while down, dying, loading, or outside the shared world
                b.Take();
                return true;
            }
            catch (Exception e) { Oops("character backup (" + why + ")", e); return false; }
        }

        /// <summary>Host: tell every friend the session closes (so nobody reconnects), save if the game goes on, wait briefly for their answers.</summary>
        private static void CloseHosting(Network net, byte reason)
        {
            int n = 0;
            foreach (var r in net.Remotes.Values) if (r.Welcomed && r.Peer != null) n++;
            if (n == 0 || _hostCloseSent) return; // (the test command and the stop it calls must not say it twice)
            _hostCloseSent = true;
            _closeAcks.Clear();
            var w = net.Begin(Msg.HostClosing); w.Put(reason);
            net.Send(w, DeliveryMethod.ReliableOrdered);
            Flush(net);
            HostCloses++;
            // stopping the server leaves the game running: its own save keeps what the friends brought into the world
            bool save = false;
            if (reason != ReasonQuit && SaveBlocked() == null) { try { GameManager.ForceSaveGame(); save = true; } catch { } }
            bool all = WaitFor(net, () => _closeAcks.Count >= n, CloseWait);
            LastClose = $"{ReasonName(reason)}: told {n} friend(s), {(all ? "all" : _closeAcks.Count.ToString(CultureInfo.InvariantCulture))} answered" + (save ? "; the world is being saved" : "");
            Note("closing the session: " + LastClose);
        }

        /// <summary>
        /// Hold the game until done(), at most budget seconds (or up to busyMax while LiteNetLib still has reliable packets
        /// queued for the other side: a big region copy on a slow line), handling only our own Msg.Leaving answers meanwhile.
        /// Every other message waits, as during a region hand-over, and goes with the connection that is about to close.
        /// </summary>
        private static bool WaitFor(Network net, Func<bool> done, float budget, float busyMax = 0f)
        {
            var before = net.OnlyNow;
            net.OnlyNow = m => m == Msg.Leaving;
            var sw = Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    if (done()) return true;
                    if (net.Mode == NetMode.Off) return false;
                    double t = sw.Elapsed.TotalSeconds;
                    if (t >= budget && (t >= busyMax || PendingReliable(net) == 0)) return false;
                    net.PollNow();
                    if (done()) return true;
                    System.Threading.Thread.Sleep(3);
                }
            }
            catch (Exception e) { Oops("waiting for an answer", e); return false; }
            finally { net.OnlyNow = before; }
        }

        /// <summary>Client: reliable packets LiteNetLib still has queued for the host (0 also when it cannot tell).</summary>
        private static int PendingReliable(Network net)
        {
            try { var p = net.Mode == NetMode.Client ? net.HostPeer : null; return p != null ? p.GetPacketsCountInReliableQueue(0, true) : 0; }
            catch { return 0; }
        }

        /// <summary>Send what is queued now instead of at LiteNetLib's next tick.</summary>
        private static void Flush(Network net)
        {
            try
            {
                if (net.Mode == NetMode.Client) { net.HostPeer?.NetManager?.TriggerUpdate(); return; }
                foreach (var r in net.Remotes.Values) if (r.Peer != null) { r.Peer.NetManager?.TriggerUpdate(); return; } // one manager for all of them
            }
            catch { }
        }

        private static string ReasonName(byte r) => r switch { ReasonLeave => "left", ReasonQuit => "game closed", ReasonTest => "test", ReasonByeHost => "host closing", _ => "reason " + r };

        /// <summary>The game is closing (window closed, Alt+F4, quit): say goodbye while the connection is still there.</summary>
        private static void OnQuit()
        {
            try
            {
                var net = Net;
                if (net == null || net.Mode == NetMode.Off) return;
                CoopMod.Log($"Session: the game is closing while {(net.Mode == NetMode.Host ? "hosting" : "joined")}: goodbye first");
                BeforeDeliberateStop(ReasonQuit);
            }
            catch (Exception e) { try { CoopMod.Log("Session: quit hook: " + e.Message); } catch { } }
        }

        // ---- client: the host closes ----
        private static void OnHostClosing(Network net, NetDataReader r)
        {
            _hostClosing = true;
            _hostClosingReason = r.AvailableBytes > 0 ? r.GetByte() : ReasonLeave;
            bool backup = TakeBackupNow("the host is closing");
            Note($"the host closes the session ({ReasonName(_hostClosingReason)}); character backup {(backup ? "taken" : "not taken")}");
            // the host waits a moment for this answer before it lets the link go
            var w = net.Begin(Msg.Leaving); w.Put(0); w.Put(ReasonByeHost); w.Put(backup ? FlagBackup : (byte)0);
            net.Send(w, DeliveryMethod.ReliableOrdered);
            Flush(net);
        }

        private static void HostClosedFlow()
        {
            HostCloses++;
            string who = _stopHostReason == ReasonQuit ? L.T("Sunucu oyundan çıktı.", "The host closed the game.") : L.T("Sunucu ortak oyunu kapattı.", "The host closed the shared world.");
            Note("the host closed the session on purpose: no reconnect");
            OfferChoice(who + " " + L.T("Karakterin kaydedildi. Kendi kopyanda tek başına devam edebilirsin (yaptıkların sunucuya ulaşmaz) ya da ana menüye dönebilirsin.",
                                        "Your character is saved. You can keep playing alone on your copy (what you do will not reach the host) or go back to the main menu."));
        }

        // =====================================================================================
        // the choice: keep playing alone, or the main menu
        // =====================================================================================
        /// <summary>Say it on the HUD now, and offer the two buttons as soon as the player is free (no struggle, panel, loading).</summary>
        private static void OfferChoice(string text, bool rejoinFromMenu = false)
        {
            _choiceTitle = L.T("ORTAK DÜNYA", "SHARED WORLD");
            _choiceText = text; _menuRejoin = rejoinFromMenu;
            _choiceSince = AtMainMenu() ? -1f : Now;
            Say(text, 9f, true);
            if (_choiceSince < 0f) CoopMod.Popup(_choiceTitle, text); // at the main menu: the game's own message box
        }
        private static bool _menuRejoin;

        private static void TickChoice(float now)
        {
            if (now < _nextChoiceLook) return;
            _nextChoiceLook = now + 0.5f;
            if (AtMainMenu()) { _choiceSince = -1f; return; }
            if (now - _choiceSince > 90f) { _choiceSince = -1f; Note("the choice box was never shown (the player stayed busy)"); return; }
            if (BoxBlocked() != null) return;
            _choiceSince = -1f;
            try
            {
                var panel = InterfaceManager.GetPanel<Panel_Confirmation>();
                if (panel == null) { Note("no message box in this game: told on the HUD only"); return; }
                bool rejoin = _menuRejoin;
                _choiceAction = () => GoToMenu(rejoin);
                _choiceDelegate = _choiceAction;
                panel.AddConfirmation(Panel_Confirmation.ConfirmationType.GenericMessage, _choiceTitle,
                    _choiceText + "\n\n" + L.T("ONAYLA: ana menü  ·  İPTAL: tek başına devam", "CONFIRM: main menu  ·  CANCEL: keep playing alone"),
                    Panel_Confirmation.ButtonLayout.Button_2, Panel_Confirmation.Background.Transperent, _choiceDelegate, null, "TLDCoop-session");
                Note("offered: keep playing alone / main menu");
            }
            catch (Exception e)
            {
                Oops("message box", e);
                Say(L.T("Ana menüye dönmek için: Esc > Çıkış", "To go back to the main menu: Esc > Quit"), 6f, true);
            }
        }

        /// <summary>Why a message box must wait (null = it may come now).</summary>
        private static string BoxBlocked()
        {
            try { if (WorldSync.Loading()) return "loading"; } catch { }
            try { if (InterfaceManager.IsOverlayActiveImmediate()) return "a panel is open"; } catch { }
            try { var d = DownedSync.Instance; if (d != null && d.LocalDowned) return "down"; } catch { }
            try { var ps = GameManager.GetPlayerStruggleComponent(); if (ps != null && ps.InStruggle()) return "struggle"; } catch { }
            return null;
        }

        /// <summary>The player chose the main menu: save this game (its character goes into the next join), then quit to the menu.
        /// (Runs inside the box's own button call: the save waits in TickMenuTrip until the box has gone.)</summary>
        private static void GoToMenu(bool rejoin)
        {
            Note("the player chose the main menu" + (rejoin ? " (and to join again from there)" : ""));
            _menuTripAt = Now; _menuSaveAt = -1f; _menuQuitAsked = false; _menuPushed = false; _menuRejoin = rejoin;
        }
        private static float _menuSaveAt = -1f;

        private static void TickMenuTrip(float now)
        {
            if (now < _nextMenuLook) return;
            _nextMenuLook = now + 0.25f;
            if (_menuSaveAt < 0f)
            {
                // the game's own save first, once it may be asked (the box is closed, nothing loading); not more than 4 s of waiting
                string blocked = SaveBlocked();
                if (blocked != null && now - _menuTripAt < 4f) return;
                if (blocked == null) { try { GameManager.ForceSaveGame(); } catch (Exception e) { Oops("save before the menu", e); } }
                else Note("no save before the menu (" + blocked + "): the last character backup counts");
                _menuSaveAt = now;
                return;
            }
            if (!_menuQuitAsked)
            {
                if (now - _menuSaveAt < 3f) return; // the save asked for above goes first
                _menuQuitAsked = true; _menuQuitAt = now;
                // what the pause menu's Quit does once confirmed; the game's own call if that does nothing (as the harness does)
                try { var pause = InterfaceManager.GetPanel<Panel_PauseMenu>(); if (pause != null) pause.DoQuitGame(); else { GameManager.LoadMainMenu(); _menuPushed = true; } }
                catch (Exception e) { Oops("quit to the menu", e); try { GameManager.LoadMainMenu(); _menuPushed = true; } catch { } }
                return;
            }
            if (!AtMainMenu())
            {
                if (!_menuPushed && now - _menuQuitAt > 10f && WorldSync.InGame()) { _menuPushed = true; try { GameManager.LoadMainMenu(); } catch { } }
                if (now - _menuQuitAt > 90f) { _menuTripAt = -1f; Note("the game did not go to the main menu"); }
                return;
            }
            if (now - _menuQuitAt < 4f) return; // the menu itself has to come up first
            _menuTripAt = -1f;
            if (_menuRejoin && !string.IsNullOrEmpty(_target)) { Note("at the main menu: joining again for a fresh world"); try { _mod.Join(_target); } catch (Exception e) { Oops("join again", e); } }
        }

        // =====================================================================================
        // host
        // =====================================================================================
        private static void TickHost(Network net, float now)
        {
            if (!_hostOn) { _hostOn = true; _nextPeriodic = -1f; _saveSoonAt = -1f; _saveWait = null; _hostCloseSent = false; }
            // who has gone quiet (looked at every frame: at most three friends, nothing allocated)
            foreach (var r in net.Remotes.Values)
            {
                if (r.Peer == null || !r.Welcomed) continue;
                float silent = 0f;
                try { silent = r.Peer.TimeSinceLastPacket; } catch { }
                _quietMs[r.Id] = silent;
                if (silent >= SilentWarnMs + 1000f)
                {
                    if (_quietWarned.Add(r.Id))
                    {
                        CoopMod.Log($"Session: nothing heard from player {r.Id} ({r.Name}) for {silent / 1000f:0} s");
                        Say(L.T($"{r.Name} yanıt vermiyor… bağlantısı kopmuş olabilir", $"{r.Name} is not answering… their connection may be lost"), 4f, false);
                    }
                }
                else if (silent < 1000f && _quietWarned.Remove(r.Id)) Say(L.T($"{r.Name} yeniden duyuluyor", $"{r.Name} can be heard again"), 3f, false);
            }
            if (_backAt > 0f && now >= _backAt) SayBack(net);
            Autosave(net, now);
        }

        /// <summary>Host: a player is back in the same world: say so here, and to the others (who saw "joined", maybe "left").</summary>
        private static void SayBack(Network net)
        {
            _backAt = -1f;
            Say(L.T($"{_backName} yeniden bağlandı", $"{_backName} reconnected"), 4f, false);
            try
            {
                var w = net.Begin(Msg.RejoinAnswer); w.Put(VerdictNotice); w.Put(_backName ?? "?");
                net.Send(w, DeliveryMethod.ReliableOrdered, _backId);
            }
            catch (Exception e) { Oops("reconnect notice", e); }
        }

        private static void OnRemoteLeft(byte id)
        {
            try
            {
                var net = Net;
                if (net == null || net.Mode != NetMode.Host) return;
                // Network.Stop() tells "left" for every friend while they are still listed: that is this host closing, not them
                if (net.Remotes.ContainsKey(id)) return;
                float silent = _quietMs.TryGetValue(id, out var q) ? q : 0f;
                _quietMs.Remove(id); _quietWarned.Remove(id);
                if (_oldLinks.Remove(id))
                {
                    // the dead old connection of a player who is back already: nothing was lost; the network has just said
                    // "left" for it, so "reconnected" may follow now
                    CoopMod.Log($"Session: the old connection of a reconnected player (player {id}) is gone");
                    if (_backAt > 0f) _backAt = Mathf.Min(_backAt, Now + 0.1f);
                    return;
                }
                bool onPurpose = _leaving.Remove(id);
                // a link that timed out was silent for the whole timeout; a friend who closed theirs was heard a moment before
                bool lost = !onPurpose && silent >= LostSilenceMs;
                Seat seat = null;
                foreach (var s in _seats.Values) if (s.Id == id && s.LeftAt < 0f) { seat = s; break; }
                if (seat != null) { seat.LeftAt = Now; seat.OnPurpose = !lost; }
                string name = seat?.Name ?? L.T($"Oyuncu {id}", $"Player {id}");
                if (lost)
                {
                    CoopMod.Log($"Session: player {id} ({name}) lost the connection (silent {silent / 1000f:0} s); their token re-admits them for {ResumeWindow:0} s");
                    Say(L.T($"{name} bağlantısını kaybetti; birazdan kendiliğinden geri gelebilir", $"{name} lost the connection; they may come back by themselves shortly"), 5f, false);
                }
                else CoopMod.Log($"Session: player {id} ({name}) left{(onPurpose ? " on purpose" : "")}");
                SaveSoon(lost ? $"after {name} lost the connection" : $"after {name} left");
            }
            catch (Exception e) { Oops("left", e); }
        }

        private static void HostOnLeaving(Network net, byte from, NetDataReader r)
        {
            int req = r.GetInt();
            byte reason = r.AvailableBytes > 0 ? r.GetByte() : ReasonLeave;
            byte flags = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
            string name = net.Remotes.TryGetValue(from, out var ri) ? ri.Name : "?";
            if (reason == ReasonByeHost) { _closeAcks.Add(from); return; } // the answer to our own Msg.HostClosing
            _leaving.Add(from);
            var w = net.Begin(Msg.Leaving); w.Put(req); w.Put(ReasonAck); w.Put((byte)0);
            net.SendTo(from, w, DeliveryMethod.ReliableOrdered);
            Flush(net);
            CoopMod.Log($"Session: player {from} ({name}) leaves on purpose ({ReasonName(reason)}): its region {((flags & FlagRegion) != 0 ? "came just before this" : "was not sent")}, character backup {((flags & FlagBackup) != 0 ? "taken" : "not taken")}");
            SaveSoon($"after {name} left");
        }

        private static void HostOnRejoin(Network net, byte from, NetDataReader r)
        {
            string token = r.GetString(64) ?? "";
            byte flags = r.AvailableBytes > 0 ? r.GetByte() : (byte)0;
            string scene = r.AvailableBytes > 0 ? r.GetString(256) : "";
            string name = net.Remotes.TryGetValue(from, out var ri) ? ri.Name : "?";
            float now = Now;
            bool inCopy = (flags & FlagInCopy) != 0;
            Seat seat = null;
            if (token.Length > 0) _seats.TryGetValue(token, out seat);
            byte verdict = VerdictNew;
            bool again = seat != null && seat.Id == from && seat.LeftAt < 0f; // this very connection asked before (a resent ask)
            if (again) verdict = seat.Resumed ? VerdictResume : VerdictNew;
            else if (seat != null && inCopy)
            {
                // the old connection is still listed (the host notices a dead link only after its timeout), or it went lately
                bool oldStillHere = seat.LeftAt < 0f && seat.Id != from && net.Remotes.ContainsKey(seat.Id);
                bool lately = seat.LeftAt >= 0f && now - seat.LeftAt <= ResumeWindow;
                verdict = oldStillHere || lately ? VerdictResume : VerdictStale;
            }
            else if (token.Length > 0 && inCopy) verdict = VerdictStale; // a token of an earlier session: its copy is not this world's
            Rejoins++;
            if (again)
            {
                // the same answer once more, nothing else changes (every message here may arrive twice)
                var wa = net.Begin(Msg.RejoinAnswer); wa.Put(verdict); wa.Put(seat.Token);
                net.SendTo(from, wa, DeliveryMethod.ReliableOrdered);
                CoopMod.Log($"Session: player {from} ({name}) asked again: same answer");
                return;
            }
            bool oldDropped = false;
            if (seat != null && seat.Id != from && seat.LeftAt < 0f && net.Remotes.TryGetValue(seat.Id, out var old) && old.Peer != null)
            {
                // the same player has a new connection, so the old one is dead: let it go now instead of after the timeout
                // (it also holds a place, and its frozen figure would stand next to the new one)
                try { old.Peer.Disconnect(); _oldLinks.Add(seat.Id); oldDropped = true; Ghosts++; CoopMod.Log($"Session: dropped the old connection of {name} (player {seat.Id})"); }
                catch (Exception e) { Oops("old connection", e); }
            }
            if (verdict == VerdictResume)
            {
                seat.Id = from; seat.LeftAt = -1f; seat.OnPurpose = false; seat.Name = name; seat.Resumed = true;
                // "X reconnected" goes out after the old link's "X left" (the network says that one when it is gone), so
                // everybody's last word is the right one; without an old link it can go at once. (One waits at a time:
                // a second player coming back meanwhile lets the first one's line go now.)
                if (_backAt > 0f) SayBack(net);
                _backName = name; _backId = from; _backAt = Now + (oldDropped ? 3f : 0f);
            }
            else
            {
                if (seat != null) _seats.Remove(seat.Token);
                seat = new Seat { Token = NewToken(), Name = name, Id = from };
                _seats[seat.Token] = seat;
            }
            var w = net.Begin(Msg.RejoinAnswer); w.Put(verdict); w.Put(seat.Token);
            net.SendTo(from, w, DeliveryMethod.ReliableOrdered);
            CoopMod.Log($"Session: player {from} ({name}) {(token.Length == 0 ? "has no token yet" : "came with a token")}, {(inCopy ? "still in its copy" : "not in a copy")}" +
                        $"{(scene.Length > 0 ? " in " + scene : "")}: {(verdict == VerdictResume ? "taken back without a new world" : verdict == VerdictStale ? "copy too old or from another session" : "new: the world comes as usual")}");
        }

        private static string NewToken()
        {
            var b = new byte[8];
            try { System.Security.Cryptography.RandomNumberGenerator.Fill(b); } catch { new System.Random().NextBytes(b); }
            return Convert.ToHexString(b).ToLowerInvariant();
        }

        // ---- autosave ----
        private static void SaveSoon(string why)
        {
            if (_saveSoonAt > 0f) return;
            _saveSoonAt = Now + 12f; _soonSinceUtc = DateTime.UtcNow; _soonWhy = why;
        }

        private static void Autosave(Network net, float now)
        {
            if (_saveWait != null) { CheckSaveWritten(now); return; }
            int min = Minutes();
            int friends = 0; foreach (var r in net.Remotes.Values) if (r.Welcomed) friends++;
            // the clock only runs while friends are here: hosting alone is single play, the game's own saves cover it
            if (_nextPeriodic < 0f || friends == 0) _nextPeriodic = now + Mathf.Max(1, min) * 60f;
            bool periodic = min > 0 && friends > 0 && now >= _nextPeriodic;
            bool soon = _saveSoonAt > 0f && now >= _saveSoonAt;
            if (!periodic && !soon) return;
            if (now < _nextSaveTry) return;
            _nextSaveTry = now + 5f;
            string why = soon ? _soonWhy : $"every {min} min";
            // the game saved by itself after the moment that matters: that save is as good as ours
            DateTime since = soon ? _soonSinceUtc : DateTime.UtcNow.AddMinutes(-Mathf.Max(1, min));
            string path = SlotFile(); DateTime mt = Mtime(path);
            if (path != null && mt > since.AddSeconds(1))
            {
                LastSave = $"{DateTime.Now:HH:mm:ss} {why}: the game had just saved by itself";
                _saveSoonAt = -1f; _nextPeriodic = now + Mathf.Max(1, min) * 60f;
                return;
            }
            string blocked = SaveBlocked();
            if (blocked != null)
            {
                LastSkip = $"{why}: waits ({blocked})";
                if (blocked != _saidSkip) { _saidSkip = blocked; CoopMod.Log($"Session: autosave {why} waits: {blocked}"); }
                return;
            }
            _saidSkip = "";
            AskSave(path, mt, why, now);
            _saveSoonAt = -1f; _nextPeriodic = now + Mathf.Max(1, min) * 60f;
        }

        private static void AskSave(string path, DateTime old, string why, float now)
        {
            try { GameManager.ForceSaveGame(); }
            catch (Exception e) { SavesFailed++; LastSave = $"{DateTime.Now:HH:mm:ss} {why}: the game refused ({e.Message})"; CoopMod.Log("Session: autosave: " + LastSave); return; }
            _saveWait = new SaveWait { Path = path, Old = old, At = now, Why = why };
            CoopMod.Log($"Session: autosave asked ({why})");
        }

        private static void CheckSaveWritten(float now)
        {
            if (now < _nextSaveLook) return;
            _nextSaveLook = now + 0.5f;
            var w = _saveWait;
            string path = w.Path ?? SlotFile();
            if (path != null && Mtime(path) > w.Old)
            {
                Saves++; _saveWait = null;
                LastSave = $"{DateTime.Now:HH:mm:ss} {w.Why}: written in {now - w.At:0.0} s";
                CoopMod.Log("Session: autosave done: " + LastSave);
                return;
            }
            if (now - w.At > 30f)
            {
                SavesFailed++; _saveWait = null;
                LastSave = $"{DateTime.Now:HH:mm:ss} {w.Why}: the game did not write the save within 30 s";
                CoopMod.Log("Session: autosave: " + LastSave);
            }
        }

        /// <summary>Why the host's game must not be asked to save right now (null = it may). Asking during a load, a pause or a
        /// pending save froze the game for good in earlier tests (see WorldTransfer), so every doubt says no.</summary>
        private static string SaveBlocked()
        {
            try
            {
                if (!WorldSync.InGame()) return "not in the world";
                if (!WorldSync.Settled() || WorldSync.Loading()) return "loading";
                try { if (Il2Cpp.SceneManager.IsLoading()) return "a region is loading"; } catch { }
                try { if (SaveGameSystem.IsRestoreInProgress() || SaveGameSystem.IsSceneRestoreInProgress()) return "a save is being restored"; } catch { }
                try { if (GameManager.SaveIsBlockedDueToRestoreGame()) return "the game blocks saving now"; } catch { }
                try { if (GameManager.m_PendingSave) return "a save is already on its way"; } catch { }
                try { if (GameManager.m_IsPaused || Time.timeScale == 0f) return "the game is paused"; } catch { }
                try { if (InterfaceManager.IsOverlayActiveImmediate()) return "a menu or panel is open"; } catch { }
                try { if (SleepSync.LocalSleep() != 0) return "sleeping or passing time"; } catch { }
                try { var d = DownedSync.Instance; if (d != null && (d.LocalDowned || d.RealDeathUnderWay)) return "down"; } catch { }
                try { var ps = GameManager.GetPlayerStruggleComponent(); if (ps != null && ps.InStruggle()) return "in a struggle"; } catch { }
                try { var c = GameManager.GetConditionComponent(); if (c != null && c.IsConsideredDead()) return "dead"; } catch { }
                // on a rope, in a car, a shelter or a seat the game has the player fastened: its own saves never come there
                try { var pm = GameManager.GetPlayerManagerComponent(); if (pm != null && pm.GetControlMode() != PlayerControlMode.Normal) return "climbing, seated or in a vehicle"; } catch { }
                try { if (CoopEvents.LocalBusy()) return "busy (a job or an action)"; } catch { }
                try { if (_mod.Transfer.HostSending) return "a friend is being sent the world (that saves anyway)"; } catch { }
                return null;
            }
            catch (Exception e) { return "check failed: " + e.Message; }
        }

        private static string SlotFile() { try { return SaveMerge.FindSlotFile(SaveGameSystem.GetCurrentSaveName()); } catch { return null; } }
        private static DateTime Mtime(string path) { try { return path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; } catch { return DateTime.MinValue; } }

        // =====================================================================================
        // messages
        // =====================================================================================
        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg < Msg.Leaving || msg > Msg.HostClosing) return;
            var net = Net;
            if (net == null) return;
            try
            {
                switch (msg)
                {
                    case Msg.Leaving:
                        if (net.Mode == NetMode.Host) HostOnLeaving(net, from, r);
                        else if (net.Mode == NetMode.Client)
                        {
                            int req = r.GetInt();
                            if (_leaveSent && req == _leaveReq && !_leaveAcked) { _leaveAcked = true; LeaveAcks++; }
                        }
                        break;
                    case Msg.Rejoin:
                        if (net.Mode == NetMode.Host) HostOnRejoin(net, from, r);
                        break;
                    case Msg.RejoinAnswer:
                        if (net.Mode == NetMode.Client) OnRejoinAnswer(net, r);
                        break;
                    case Msg.HostClosing:
                        if (net.Mode == NetMode.Client) OnHostClosing(net, r);
                        break;
                }
            }
            catch (Exception e) { Oops("message " + msg, e); }
        }

        // =====================================================================================
        // helpers
        // =====================================================================================
        private static void Say(string text, float seconds, bool high)
        {
            if (string.IsNullOrEmpty(text)) return;
            CoopMod.Log(text);
            try { if (WorldSync.InGame()) HUDMessage.AddMessage(text, seconds, high, true); } catch { }
        }

        private static void Note(string s) { LastNote = s; CoopMod.Log("Session: " + s); }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            if (_said.Add(where)) CoopMod.Log($"Session ({where}): {e.Message} (said once)");
        }

        // =====================================================================================
        // test commands and the state dump
        // =====================================================================================
        /// <summary>One word for where this game stands: host, insession, connected, connecting, reconnecting, resuming, off.</summary>
        private static string Key()
        {
            var net = Net;
            if (net == null) return "off";
            if (_phase == Phase.Reconnecting) return "reconnecting";
            if (_phase == Phase.Resuming) return "resuming";
            if (net.Mode == NetMode.Host) return "host";
            if (net.Mode == NetMode.Client)
            {
                if (!net.IsConnected) return "connecting";
                bool shared = false; try { shared = _mod.Transfer.ClientInCoopWorld; } catch { }
                return shared && _token.Length > 0 ? "insession" : "connected";
            }
            return "off";
        }

        private static string StateLine()
        {
            var sb = new StringBuilder();
            sb.Append("key=").Append(Key()).Append(" phase=").Append(_phase).Append(" try=").Append(_try).Append('/').Append(MaxTries)
              .Append(" token=").Append(_token.Length > 0 ? _token.Substring(0, Math.Min(6, _token.Length)) + ".." : "-")
              .Append(" target=").Append(_target.Length > 0 ? _target : "-")
              .Append(" silence_ms=").Append(((int)_silenceMs).ToString(CultureInfo.InvariantCulture))
              .Append(" drops=").Append(Drops).Append(" reconnects=").Append(Reconnects).Append(" resumes=").Append(Resumes).Append(" fails=").Append(Fails)
              .Append(" leaves=").Append(Leaves).Append(" leave_acks=").Append(LeaveAcks).Append(" host_closes=").Append(HostCloses)
              .Append(" errors=").Append(Errors).Append(" join_reasons=").Append(_joinHook ? "menu" : "guessed").Append(" quit_hook=").Append(_quitHook)
              .Append(" last_leave='").Append(LastLeave).Append("' last_resume='").Append(LastResume).Append("' last='").Append(LastNote).Append('\'');
            var net = Net;
            if (net != null && net.Mode == NetMode.Host)
            {
                sb.Append(" | seats=").Append(_seats.Count).Append(" rejoins=").Append(Rejoins).Append(" old_links_dropped=").Append(Ghosts).Append(" lost=[");
                bool first = true;
                foreach (var (n, s) in RecentlyLost()) { sb.Append(first ? "" : ", ").Append(n).Append(' ').Append(s).Append('s'); first = false; }
                sb.Append("] ").Append(AutosaveLine()).Append(" last_close='").Append(LastClose).Append('\'');
            }
            return sb.ToString();
        }

        private static string AutosaveLine()
        {
            float now = Now; int min = Minutes();
            string next = _saveWait != null ? "writing" : _saveSoonAt > 0f ? $"soon ({Mathf.Max(0f, _saveSoonAt - now):0} s, {_soonWhy})" : min > 0 && _nextPeriodic > 0f ? $"{Mathf.Max(0f, _nextPeriodic - now):0} s" : "-";
            return $"autosave_min={min} next={next} saves={Saves} failed={SavesFailed} last_save='{LastSave}' waits='{LastSkip}'";
        }

        private static bool TryF(string s, out float v) => float.TryParse((s ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        private static void RegisterTests()
        {
            // dropnet [seconds]: cut the line to the host the way a pulled cable does (no goodbye on either side: the host keeps
            // the dead connection until its own timeout), and let reconnect tries fail for that many seconds (default 0)
            TestHarness.Register("dropnet", a =>
            {
                var net = Net;
                if (net.Mode != NetMode.Client || !net.IsConnected) return TestHarness.Fail("only on a connected client");
                float hold = a.Length > 0 && TryF(a[0], out var s) ? Mathf.Clamp(s, 0f, 300f) : 0f;
                var peer = net.HostPeer;
                if (peer?.NetManager == null) return TestHarness.Fail("no link to the host");
                bool session = _inSession;
                float t0 = Now;
                _testCutAt = t0; _testCutUntil = hold > 0f ? t0 + hold : -1f;
                // a timeout of 1 ms: LiteNetLib drops the link at its next tick as a real timeout (it sends nothing to the host)
                try { peer.NetManager.DisconnectTimeout = 1; } catch (Exception e) { return TestHarness.Fail("could not cut the line: " + e.Message); }
                CoopMod.Log($"Session test: the line to the host is cut on purpose; reconnect tries fail for {hold:0} s");
                return TestHarness.Until(5f, () => !net.IsConnected, ok => ok
                    ? TestHarness.Ok($"cut after {(Now - t0) * 1000f:0} ms; {(session ? $"reconnecting={_phase != Phase.Idle}" : "this game was not in the shared world: no reconnect follows")}")
                    : TestHarness.Fail("the link did not drop"), 0.05f);
            });

            // rejoin: get back into the same world now (connected: cut and come back at once; otherwise start the tries)
            TestHarness.Register("rejoin", a =>
            {
                var net = Net; float t0 = Now; int resumes0 = Resumes, fails0 = Fails;
                if (net.Mode == NetMode.Host) return TestHarness.Fail("only on a client");
                if (net.Mode == NetMode.Client && net.IsConnected)
                {
                    if (!_inSession) return TestHarness.Fail("connected, but not in the shared world: nothing to come back to");
                    _testCutAt = t0; _testCutUntil = -1f;
                    try { net.HostPeer.NetManager.DisconnectTimeout = 1; } catch (Exception e) { return TestHarness.Fail("could not cut the line: " + e.Message); }
                }
                else if (_phase == Phase.Idle)
                {
                    if (_token.Length == 0 || _target.Length == 0) return TestHarness.Fail("no session to come back to (no token or no address yet)");
                    if (!WorldSync.InGame()) return TestHarness.Fail("not in the world");
                    StartReconnect("test: rejoin");
                    if (_phase == Phase.Idle) return TestHarness.Fail("reconnect did not start: " + LastNote);
                }
                else _nextTry = t0; // already on it: the next try now
                return TestHarness.Until(90f, () => Resumes > resumes0 || Fails > fails0 || (_phase == Phase.Idle && Now - t0 > 2f && Key() != "insession"),
                    ok => Resumes > resumes0
                        ? TestHarness.Ok($"back in the shared world after {Now - t0:0.0} s as player {net.LocalId}, no new world ({LastResume})")
                        : TestHarness.Fail($"not taken back: {LastNote}"), 0.5f);
            });

            // leavegraceful: a client leaves the way CO-OP > LEAVE does with the lead's hook; a host closes the way STOP SERVER does
            TestHarness.Register("leavegraceful", a =>
            {
                var net = Net;
                if (net.Mode == NetMode.Host)
                {
                    BeforeDeliberateStop(ReasonTest);
                    try { _mod.Disconnect(); } catch (Exception e) { return TestHarness.Fail("stop: " + e.Message); }
                    return TestHarness.Ok("closed: " + LastClose);
                }
                if (net.Mode != NetMode.Client || !net.IsConnected) return TestHarness.Fail("not connected");
                if (!LeaveAsync(ReasonTest)) return TestHarness.Fail("could not leave: " + LastLeave);
                return TestHarness.Until(8f, () => net.Mode == NetMode.Off, ok => ok ? TestHarness.Ok(LastLeave) : TestHarness.Fail("still connected: " + LastLeave), 0.1f);
            });

            // hostsave [now | every <minutes> | off]: save the shared world now / set the autosave interval / show it
            TestHarness.Register("hostsave", a =>
            {
                var net = Net;
                if (net.Mode != NetMode.Host) return TestHarness.Fail("only the host saves the shared world");
                string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                if (sub == "every" || sub == "off")
                {
                    int min = sub == "off" ? 0 : a.Length > 1 && int.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? Mathf.Clamp(m, 0, 240) : -1;
                    if (min < 0) return TestHarness.Fail("usage: hostsave every <minutes>");
                    try { if (_autosaveMin != null) _autosaveMin.Value = min; } catch (Exception e) { return TestHarness.Fail(e.Message); }
                    _nextPeriodic = -1f;
                    return TestHarness.Ok(AutosaveLine());
                }
                if (sub == "now")
                {
                    if (_saveWait != null) return TestHarness.Fail("a save is being written right now");
                    string blocked = SaveBlocked();
                    if (blocked != null) return TestHarness.Fail("not now: " + blocked);
                    int s0 = Saves, f0 = SavesFailed; float t0 = Now;
                    string path = SlotFile();
                    AskSave(path, Mtime(path), "test", t0);
                    return TestHarness.Until(35f, () => Saves > s0 || SavesFailed > f0,
                        ok => Saves > s0 ? TestHarness.Ok($"{LastSave} ({Path.GetFileName(path ?? "?")})") : TestHarness.Fail(LastSave), 0.25f);
                }
                if (sub.Length == 0 || sub == "status") return TestHarness.Ok(AutosaveLine());
                return TestHarness.Fail("usage: hostsave [now | every <minutes> | off]");
            });

            // sesswait <key> [timeout]: wait until this game's session key is reached (see the state line's key=)
            TestHarness.Register("sesswait", a =>
            {
                if (a.Length < 1) return TestHarness.Fail("usage: sesswait host|insession|connected|connecting|reconnecting|resuming|off [timeoutSeconds=60]");
                string want = a[0].ToLowerInvariant();
                float timeout = a.Length > 1 && TryF(a[1], out var tv) ? Mathf.Clamp(tv, 1f, 600f) : 60f;
                float t0 = Now;
                return TestHarness.Until(timeout, () => Key() == want, ok => ok
                    ? TestHarness.Ok($"{want} after {Now - t0:0.0} s")
                    : TestHarness.Fail($"still {Key()} after {timeout:0} s ({LastNote})"), 0.25f);
            });
        }
    }
}
