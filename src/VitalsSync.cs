using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>
    /// The afflictions and states a player can have, one bit each in the Vitals message (0.15, WP14).
    /// The bit numbers are part of the protocol: never change one, only add new ones at the end.
    /// </summary>
    internal static class VitalsFlag
    {
        public const uint Bleeding = 1u << 0, SprainedAnkle = 1u << 1, SprainedWrist = 1u << 2, Hypothermia = 1u << 3,
            HypothermiaRisk = 1u << 4, FrostbiteRisk = 1u << 5, Frostbite = 1u << 6, FoodPoisoning = 1u << 7,
            Dysentery = 1u << 8, Infection = 1u << 9, InfectionRisk = 1u << 10, Exhausted = 1u << 11,
            Freezing = 1u << 12, Starving = 1u << 13, Dehydrated = 1u << 14, Overloaded = 1u << 15,
            Wet = 1u << 16, BrokenRib = 1u << 17, Burns = 1u << 18, CabinFever = 1u << 19,
            Parasites = 1u << 20, Scurvy = 1u << 21, Toxic = 1u << 22,
            Worsening = 1u << 23; // condition is going down right now (the game's falling arrow)
        internal const int Count = 24;
    }

    /// <summary>How a player is, as this game knows it (see Vitals.Of). A default value means "nothing known".</summary>
    internal struct VitalsInfo
    {
        public bool Known;      // something was heard from that player (or it is the local player, measured)
        public float Age;       // seconds since it was measured / heard
        public byte Condition;  // 0-100 %, Vitals.Unknown (255) = not known
        public uint Flags;      // VitalsFlag bits
        public sbyte Felt;      // the temperature they feel, °C (Vitals.NoTemp = not known)
        public byte Warmth, Rest, Water, Food; // the game's four status bars, 0-100 % full (255 = not known)
        public byte Voice;      // 0 male voice, 1 female voice, 255 not known
        public bool Has(uint flag) => (Flags & flag) != 0;
        /// <summary>Known and recent enough to show as the friend's state now.</summary>
        public bool Fresh => Known && Age < Vitals.FreshSeconds;
    }

    /// <summary>
    /// How my friend is (0.15, WP14): every game measures its own player's condition, afflictions, status bars and
    /// felt temperature (read only, nothing in the game is changed) and sends them to the friends every 2 seconds and
    /// at once when something changes; the host passes a client's message on under the client's real id.
    /// Vitals.Of(id) / Line(id) / Detail(id) are for the other modules (player list, hover name, body effects).
    /// Nothing is sent or measured outside a shared world; a value that cannot be read on this game version is
    /// simply left out (said once in the log, counted in the state dump).
    /// </summary>
    internal static class Vitals
    {
        public const byte Unknown = 255;
        public const sbyte NoTemp = sbyte.MinValue;
        internal const float FreshSeconds = 10f;
        private const float SampleEvery = 0.5f, SendEvery = 2f, SendAtMostEvery = 0.5f;

        private static CoopMod _mod;
        private static readonly Dictionary<byte, (VitalsInfo V, float At)> _friends = new();
        private static VitalsInfo _local; private static float _localAt; private static bool _localValid;
        private static float _nextSample, _lastSend = -100f;
        private static VitalsInfo _sent; private static bool _sentAny;
        private static readonly HashSet<string> _said = new();
        private static readonly float[] _brokenUntil = new float[VitalsFlag.Count];
        private static bool _uiConditionBroken;

        // test only: added to what is sent (never to the game)
        private static uint _fakeFlags; private static byte _fakeCondition = Unknown;

        // counters for the state dump
        internal static int Sent, Received, Relayed, Errors, BadPackets;
        internal static string LastError = "-";

        internal static void Install(CoopMod mod)
        {
            _mod = mod;
            mod.Net.OnMessage += OnMessage;
            mod.Net.OnRemoteLeft += id => _friends.Remove(id);
            mod.Net.OnStopped += () => { _friends.Clear(); _localValid = false; _sentAny = false; _fakeFlags = 0; _fakeCondition = Unknown; };
            CoopMod.AddTick("Vitals", Tick);
            RegisterCommands();
            // the other parts of WP14 (blood at the friend's figure, the survivor's own sounds): each on its own
            try { BodyFx.Install(mod); } catch (Exception e) { CoopMod.Log("Body effects: " + e.Message); }
            try { BodySounds.Install(mod); } catch (Exception e) { CoopMod.Log("Body sounds: " + e.Message); }
            CoopMod.Log("Vitals: friends' condition and afflictions are shared (read only, every 2 s and on change)");
        }

        private static void Oops(string where, Exception e)
        {
            Errors++;
            LastError = where + ": " + e.Message;
            if (_said.Add(where)) CoopMod.Log($"Vitals: {where} failed ({e.Message}); said once, counted in the state dump");
        }

        // =====================================================================================
        // the public face: what the other modules ask
        // =====================================================================================
        /// <summary>How player id is, as known here: a friend as last heard, or the local player as last measured (test fakes included).</summary>
        internal static VitalsInfo Of(byte id)
        {
            float now = Time.realtimeSinceStartup;
            try
            {
                var net = _mod?.Net;
                if (net != null && net.Mode != NetMode.Off && id == net.LocalId)
                {
                    if (!_localValid) return default;
                    var v = _local; v.Age = now - _localAt;
                    v.Flags |= _fakeFlags;
                    if (_fakeCondition != Unknown) v.Condition = _fakeCondition;
                    return v;
                }
                if (_friends.TryGetValue(id, out var f)) { var v = f.V; v.Known = true; v.Age = now - f.At; return v; }
            }
            catch { }
            return default;
        }

        /// <summary>Is that friend limping (sprained ankle, recent data)? For the figure's gait (WP1).</summary>
        internal static bool Limping(byte id) { var v = Of(id); return v.Fresh && v.Has(VitalsFlag.SprainedAnkle); }
        /// <summary>Is that friend bleeding (recent data)?</summary>
        internal static bool Bleeding(byte id) { var v = Of(id); return v.Fresh && v.Has(VitalsFlag.Bleeding); }

        // most important first: what a friend most needs to know about you
        private static readonly uint[] Order =
        {
            VitalsFlag.Bleeding, VitalsFlag.Hypothermia, VitalsFlag.Freezing, VitalsFlag.Infection, VitalsFlag.FoodPoisoning,
            VitalsFlag.Dysentery, VitalsFlag.SprainedAnkle, VitalsFlag.SprainedWrist, VitalsFlag.BrokenRib, VitalsFlag.Burns,
            VitalsFlag.Frostbite, VitalsFlag.Toxic, VitalsFlag.Starving, VitalsFlag.Dehydrated, VitalsFlag.Exhausted,
            VitalsFlag.HypothermiaRisk, VitalsFlag.FrostbiteRisk, VitalsFlag.InfectionRisk, VitalsFlag.CabinFever,
            VitalsFlag.Parasites, VitalsFlag.Scurvy, VitalsFlag.Overloaded, VitalsFlag.Wet,
        };

        /// <summary>The player-facing word for one flag, in the reader's language.</summary>
        internal static string Word(uint flag)
        {
            switch (flag)
            {
                case VitalsFlag.Bleeding: return L.T("kanıyor", "bleeding");
                case VitalsFlag.SprainedAnkle: return L.T("ayak bileği burkuk", "sprained ankle");
                case VitalsFlag.SprainedWrist: return L.T("el bileği burkuk", "sprained wrist");
                case VitalsFlag.Hypothermia: return L.T("hipotermi", "hypothermia");
                case VitalsFlag.HypothermiaRisk: return L.T("hipotermi riski", "hypothermia risk");
                case VitalsFlag.FrostbiteRisk: return L.T("soğuk ısırığı riski", "frostbite risk");
                case VitalsFlag.Frostbite: return L.T("soğuk ısırığı", "frostbite");
                case VitalsFlag.FoodPoisoning: return L.T("gıda zehirlenmesi", "food poisoning");
                case VitalsFlag.Dysentery: return L.T("dizanteri", "dysentery");
                case VitalsFlag.Infection: return L.T("enfeksiyon", "infection");
                case VitalsFlag.InfectionRisk: return L.T("enfeksiyon riski", "infection risk");
                case VitalsFlag.Exhausted: return L.T("bitkin", "exhausted");
                case VitalsFlag.Freezing: return L.T("donuyor", "freezing");
                case VitalsFlag.Starving: return L.T("aç", "starving");
                case VitalsFlag.Dehydrated: return L.T("susuz", "dehydrated");
                case VitalsFlag.Overloaded: return L.T("aşırı yüklü", "overloaded");
                case VitalsFlag.Wet: return L.T("ıslak", "wet");
                case VitalsFlag.BrokenRib: return L.T("kırık kaburga", "broken rib");
                case VitalsFlag.Burns: return L.T("yanık", "burns");
                case VitalsFlag.CabinFever: return L.T("kabin humması", "cabin fever");
                case VitalsFlag.Parasites: return L.T("parazit", "parasites");
                case VitalsFlag.Scurvy: return L.T("iskorbüt", "scurvy");
                case VitalsFlag.Toxic: return L.T("kimyasal zehir", "toxic");
                case VitalsFlag.Worsening: return L.T("kötüleşiyor", "worsening");
            }
            return "?";
        }

        private static string Percent(byte p) => L.En ? p + "%" : "%" + p;

        /// <summary>
        /// A short line for a player list or a name tag: condition and the two most important afflictions
        /// ("%62 · kanıyor, susuz +1" / "62% · bleeding, dehydrated +1"); "?" when nothing is known.
        /// </summary>
        internal static string Line(byte id)
        {
            var v = Of(id);
            if (!v.Known) return "?";
            var sb = new StringBuilder(48);
            sb.Append(v.Condition == Unknown ? "?" : Percent(v.Condition));
            int shown = 0, more = 0;
            foreach (var f in Order)
            {
                if (!v.Has(f)) continue;
                if (shown < 2) { sb.Append(shown == 0 ? " · " : ", ").Append(Word(f)); shown++; }
                else more++;
            }
            if (more > 0) sb.Append(" +").Append(more);
            if (!v.Fresh) sb.Append(L.T(" (eski)", " (old)"));
            return sb.ToString();
        }

        /// <summary>Everything known about player id in one line (for a details view and the test commands).</summary>
        internal static string Detail(byte id)
        {
            var v = Of(id);
            if (!v.Known) return L.T("bilgi yok", "nothing known");
            var sb = new StringBuilder(160);
            sb.Append(L.T("kondisyon ", "condition ")).Append(v.Condition == Unknown ? "?" : Percent(v.Condition));
            if (v.Warmth != Unknown) sb.Append(L.T(" · sıcaklık ", " · warmth ")).Append(Percent(v.Warmth));
            if (v.Rest != Unknown) sb.Append(L.T(" · dinçlik ", " · rest ")).Append(Percent(v.Rest));
            if (v.Water != Unknown) sb.Append(L.T(" · su ", " · water ")).Append(Percent(v.Water));
            if (v.Food != Unknown) sb.Append(L.T(" · yemek ", " · food ")).Append(Percent(v.Food));
            if (v.Felt != NoTemp) sb.Append(L.T(" · hissedilen ", " · feels like ")).Append(v.Felt.ToString(CultureInfo.InvariantCulture)).Append(" °C");
            for (int b = 0; b < VitalsFlag.Count; b++) { uint f = 1u << b; if (v.Has(f)) sb.Append(" · ").Append(Word(f)); }
            sb.Append(" (").Append(v.Age.ToString("0.0", CultureInfo.InvariantCulture)).Append(L.T(" sn önce)", " s ago)"));
            return sb.ToString();
        }

        // =====================================================================================
        // measuring the local player (read only)
        // =====================================================================================
        private static void Tick(string scene)
        {
            var net = _mod.Net;
            if (net.Mode == NetMode.Off) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextSample) return;
            _nextSample = now + SampleEvery;
            bool shared = false;
            try { shared = scene != null && net.IsConnected && _mod.Items.SharedWorld && !WorldSync.Loading(); } catch { }
            if (!shared) { _localValid = false; return; }
            VitalsInfo s;
            try { s = Measure(now); }
            catch (Exception e) { Oops("measuring the local player", e); return; }
            _local = s; _localAt = now; _localValid = true;
            if (ShouldSend(now)) Send(now);
        }

        private static readonly string[] FlagNames =
        {
            "blood loss", "sprained ankle", "sprained wrist", "hypothermia", "hypothermia risk", "frostbite risk", "frostbite",
            "food poisoning", "dysentery", "infection", "infection risk", "exhaustion", "freezing", "starving", "dehydration",
            "encumbrance", "wet clothes", "broken rib", "burns", "cabin fever", "parasites", "scurvy", "chemical poisoning", "condition falling",
        };

        /// <summary>One flag from one game member; a member that throws is left alone for a minute (said once).</summary>
        private static void Bit(ref uint flags, int bit, float now, Func<bool> ask)
        {
            if (now < _brokenUntil[bit]) return;
            try { if (ask()) flags |= 1u << bit; }
            catch (Exception e)
            {
                _brokenUntil[bit] = now + 60f;
                Oops("reading " + FlagNames[bit], e);
            }
        }

        private static byte Bar(float cur, float max, bool emptyWhenHigh)
        {
            if (!(max > 0.001f) || float.IsNaN(cur)) return Unknown;
            float f = cur / max;
            if (emptyWhenHigh) f = 1f - f;
            return (byte)Mathf.Clamp(Mathf.RoundToInt(f * 100f), 0, 100);
        }

        private static sbyte Temp(float c) => float.IsNaN(c) || float.IsInfinity(c) ? NoTemp : (sbyte)Mathf.Clamp(Mathf.RoundToInt(c), -127, 127);

        private static VitalsInfo Measure(float now)
        {
            var v = new VitalsInfo { Known = true, Condition = Unknown, Felt = NoTemp, Warmth = Unknown, Rest = Unknown, Water = Unknown, Food = Unknown, Voice = Unknown };
            // condition as the game shows it (the HUD's own number), else from its two fields
            try
            {
                var c = GameManager.GetConditionComponent();
                if (c != null)
                {
                    float max = c.m_MaxHP, hp = c.m_CurrentHP;
                    if (max > 0.01f) v.Condition = (byte)Mathf.Clamp(Mathf.RoundToInt(hp / max * 100f), 0, 100);
                    if (!_uiConditionBroken)
                    {
                        try { int ui = c.GetConditionValueForInterfaceDisplay(); if (ui >= 0 && ui <= 100) v.Condition = (byte)ui; }
                        catch (Exception e) { _uiConditionBroken = true; Oops("the condition shown on the HUD (the two fields are used)", e); }
                    }
                }
            }
            catch (Exception e) { Oops("reading condition", e); }

            uint f = 0;
            Bit(ref f, 0, now, () => GameManager.GetBloodLossComponent().HasBloodLoss());
            Bit(ref f, 1, now, () => GameManager.GetSprainedAnkleComponent().HasSprainedAnkle());
            Bit(ref f, 2, now, () => GameManager.GetSprainedWristComponent().HasSprainedWrist());
            Bit(ref f, 3, now, () => GameManager.GetHypothermiaComponent().HasHypothermia());
            Bit(ref f, 4, now, () => GameManager.GetHypothermiaComponent().HasHypothermiaRisk());
            Bit(ref f, 5, now, () => GameManager.GetFrostbiteComponent().HasFrostbiteRisk());
            Bit(ref f, 6, now, () => GameManager.GetFrostbiteComponent().HasFrostbite());
            Bit(ref f, 7, now, () => GameManager.GetFoodPoisoningComponent().HasFoodPoisoning());
            Bit(ref f, 8, now, () => GameManager.GetDysenteryComponent().HasDysentery());
            Bit(ref f, 9, now, () => GameManager.GetInfectionComponent().HasInfection());
            Bit(ref f, 10, now, () => GameManager.GetInfectionRiskComponent().HasInfectionRisk());
            Bit(ref f, 11, now, () => GameManager.GetFatigueComponent().IsExhausted());
            Bit(ref f, 12, now, () => GameManager.GetFreezingComponent().IsFreezing());
            Bit(ref f, 13, now, () => GameManager.GetHungerComponent().IsStarving());
            Bit(ref f, 14, now, () => GameManager.GetThirstComponent().IsDehydrated());
            Bit(ref f, 15, now, () => GameManager.GetEncumberComponent().IsEncumbered());
            Bit(ref f, 16, now, () => GameManager.GetPlayerManagerComponent().GetNumWetClothes() > 0);
            Bit(ref f, 17, now, () => GameManager.GetBrokenRibComponent().HasBrokenRib());
            Bit(ref f, 18, now, () => GameManager.GetBurnsComponent().HasBurns() || GameManager.GetBurnsElectricComponent().HasBurnsElectric());
            Bit(ref f, 19, now, () => GameManager.GetCabinFeverComponent().HasCabinFever());
            Bit(ref f, 20, now, () => GameManager.GetIntestinalParasitesComponent().HasIntestinalParasites());
            Bit(ref f, 21, now, () => GameManager.GetScurvyComponent().HasAffliction());
            Bit(ref f, 22, now, () => GameManager.GetChemicalPoisoningComponent().HasAffliction());
            Bit(ref f, 23, now, () => GameManager.GetConditionComponent().IsDegrading());
            v.Flags = f;

            // the four status bars, all from fields (always there): "full" = good, as on the game's own HUD
            try { var fr = GameManager.GetFreezingComponent(); v.Warmth = Bar(fr.m_CurrentFreezing, fr.m_MaxFreezing, true); } catch (Exception e) { Oops("reading warmth", e); }
            try { var fa = GameManager.GetFatigueComponent(); v.Rest = Bar(fa.m_CurrentFatigue, fa.m_MaxFatigue, true); } catch (Exception e) { Oops("reading fatigue", e); }
            try { var th = GameManager.GetThirstComponent(); v.Water = Bar(th.m_CurrentThirst, th.m_MaxThirst, true); } catch (Exception e) { Oops("reading thirst", e); }
            try { var hu = GameManager.GetHungerComponent(); v.Food = Bar(hu.m_CurrentReserveCalories, hu.m_MaxReserveCalories, false); } catch (Exception e) { Oops("reading hunger", e); }

            // the temperature the player feels (what the clothing screen calls "feels like"), else the air with wind chill
            try { v.Felt = Temp(GameManager.GetFreezingComponent().CalculateBodyTemperature()); }
            catch (Exception e)
            {
                Oops("reading the felt temperature (the air temperature is used)", e);
                try { v.Felt = Temp(GameManager.GetWeatherComponent().GetCurrentTemperatureWithWindchill()); } catch { }
            }
            // the survivor's voice (male or female), so the friends hear their pain in the right voice
            try { v.Voice = PlayerManager.m_VoicePersona == VoicePersona.Female ? (byte)1 : (byte)0; } // a static of the game: one survivor per game
            catch (Exception e) { Oops("reading the voice", e); }
            return v;
        }

        private static bool ShouldSend(float now)
        {
            if (now - _lastSend >= SendEvery || !_sentAny) return true;
            if (now - _lastSend < SendAtMostEvery) return false;
            var v = Outgoing();
            return v.Condition != _sent.Condition || v.Flags != _sent.Flags || Math.Abs(v.Felt - _sent.Felt) >= 2
                || Math.Abs(v.Warmth - _sent.Warmth) >= 5 || Math.Abs(v.Rest - _sent.Rest) >= 5
                || Math.Abs(v.Water - _sent.Water) >= 5 || Math.Abs(v.Food - _sent.Food) >= 5 || v.Voice != _sent.Voice;
        }

        /// <summary>What goes out: the measurement plus any test fake.</summary>
        private static VitalsInfo Outgoing()
        {
            var v = _local;
            v.Flags |= _fakeFlags;
            if (_fakeCondition != Unknown) v.Condition = _fakeCondition;
            return v;
        }

        private static void Send(float now)
        {
            if (!_localValid) return;
            try
            {
                var v = Outgoing();
                var net = _mod.Net;
                var w = net.Begin(Msg.Vitals);
                Write(w, net.LocalId, v);
                net.Send(w, DeliveryMethod.Sequenced); // sent again every 2 s: a lost one is soon replaced
                _sent = v; _sentAny = true; _lastSend = now; Sent++;
            }
            catch (Exception e) { Oops("sending", e); }
        }

        // id, condition, flags, felt temperature, warmth, rest, water, food, voice (new fields go at the end)
        private static void Write(NetDataWriter w, byte id, VitalsInfo v)
        {
            w.Put(id); w.Put(v.Condition); w.Put(v.Flags); w.Put(v.Felt);
            w.Put(v.Warmth); w.Put(v.Rest); w.Put(v.Water); w.Put(v.Food); w.Put(v.Voice);
        }

        private static void OnMessage(byte from, NetDataReader r, Msg msg)
        {
            if (msg != Msg.Vitals) return;
            try
            {
                if (r.AvailableBytes < 6) { BadPackets++; return; }
                byte id = r.GetByte();
                var v = new VitalsInfo { Known = true, Felt = NoTemp, Warmth = Unknown, Rest = Unknown, Water = Unknown, Food = Unknown, Voice = Unknown };
                v.Condition = r.GetByte(); v.Flags = r.GetUInt();
                if (r.AvailableBytes >= 1) v.Felt = r.GetSByte();
                if (r.AvailableBytes >= 4) { v.Warmth = r.GetByte(); v.Rest = r.GetByte(); v.Water = r.GetByte(); v.Food = r.GetByte(); }
                if (r.AvailableBytes >= 1) v.Voice = r.GetByte();
                var net = _mod.Net;
                if (net.Mode == NetMode.Host)
                {
                    id = from; // a client speaks for itself only
                    var w = net.Begin(Msg.Vitals);
                    Write(w, id, v);
                    net.Send(w, DeliveryMethod.Sequenced, id);
                    Relayed++;
                }
                if (id == net.LocalId) return;
                if (v.Condition > 100 && v.Condition != Unknown) v.Condition = 100;
                _friends[id] = (v, Time.realtimeSinceStartup);
                Received++;
            }
            catch (Exception e) { BadPackets++; Oops("reading a friend's vitals", e); }
        }

        // =====================================================================================
        // test commands and state lines
        // =====================================================================================
        private static bool TryFlag(string word, out uint flag)
        {
            switch ((word ?? "").ToLowerInvariant())
            {
                case "bleed": case "bleeding": flag = VitalsFlag.Bleeding; return true;
                case "sprain": case "ankle": flag = VitalsFlag.SprainedAnkle; return true;
                case "wrist": flag = VitalsFlag.SprainedWrist; return true;
                case "hypo": case "hypothermia": flag = VitalsFlag.Hypothermia; return true;
                case "freezing": flag = VitalsFlag.Freezing; return true;
                case "frostbite": flag = VitalsFlag.Frostbite; return true;
                case "poison": case "poisoning": flag = VitalsFlag.FoodPoisoning; return true;
                case "dysentery": flag = VitalsFlag.Dysentery; return true;
                case "infection": flag = VitalsFlag.Infection; return true;
                case "exhausted": flag = VitalsFlag.Exhausted; return true;
                case "starving": flag = VitalsFlag.Starving; return true;
                case "dehydrated": flag = VitalsFlag.Dehydrated; return true;
                case "overloaded": flag = VitalsFlag.Overloaded; return true;
                case "wet": flag = VitalsFlag.Wet; return true;
                case "rib": flag = VitalsFlag.BrokenRib; return true;
                case "burns": flag = VitalsFlag.Burns; return true;
            }
            flag = 0; return false;
        }

        private static string NameOf(byte id)
        {
            try { if (_mod.Net.Remotes.TryGetValue(id, out var r) && !string.IsNullOrEmpty(r.Name)) return r.Name; } catch { }
            return "player " + id;
        }

        private static string FriendsText()
        {
            if (_friends.Count == 0) return "-";
            var sb = new StringBuilder();
            float now = Time.realtimeSinceStartup;
            foreach (var kv in _friends)
            {
                var v = kv.Value.V;
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(v.Condition == Unknown ? "?" : v.Condition.ToString(CultureInfo.InvariantCulture))
                  .Append("% flags=0x").Append(v.Flags.ToString("X", CultureInfo.InvariantCulture))
                  .Append(" felt=").Append(v.Felt == NoTemp ? "?" : v.Felt.ToString(CultureInfo.InvariantCulture))
                  .Append(" bars=").Append(v.Warmth).Append('/').Append(v.Rest).Append('/').Append(v.Water).Append('/').Append(v.Food)
                  .Append(" voice=").Append(v.Voice)
                  .Append(" age=").Append((now - kv.Value.At).ToString("0.0", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static void RegisterCommands()
        {
            TestHarness.AddState("vitals", () =>
            {
                string me = "-";
                try { if (_mod.Net.Mode != NetMode.Off) me = Line(_mod.Net.LocalId); } catch { }
                return $"me={me} measured={(_localValid ? "yes" : "no")} sent={Sent} received={Received} relayed={Relayed} bad={BadPackets} errors={Errors} last_error={LastError}"
                    + (_fakeFlags != 0 || _fakeCondition != Unknown ? $" fake_flags=0x{_fakeFlags:X} fake_condition={_fakeCondition}" : "");
            });
            TestHarness.AddState("vitals_friends", FriendsText);

            // vitals [id] | vitals fake bleed|sprain|cold|clear|cond <n>|<flag> | vitals wait <id> <flag>|any [timeout] | vitals send
            TestHarness.Register("vitals", a =>
            {
                string k = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                var net = _mod.Net;
                if (k == "")
                {
                    var sb = new StringBuilder();
                    sb.Append("me: ").Append(net.Mode != NetMode.Off ? Detail(net.LocalId) : "no session");
                    foreach (var kv in _friends) sb.Append(" | ").Append(NameOf(kv.Key)).Append('(').Append(kv.Key).Append("): ").Append(Line(kv.Key));
                    return TestHarness.Ok(sb.ToString());
                }
                if (k == "send")
                {
                    if (!_localValid) return TestHarness.Fail("nothing measured: not in a shared world right now");
                    Send(Time.realtimeSinceStartup);
                    return TestHarness.Ok("sent: " + Line(net.LocalId));
                }
                if (k == "fake")
                {
                    string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                    if (what == "clear") { _fakeFlags = 0; _fakeCondition = Unknown; }
                    else if (what == "cold") _fakeFlags |= VitalsFlag.Hypothermia | VitalsFlag.Freezing | VitalsFlag.FrostbiteRisk;
                    else if (what == "cond" && a.Length > 2 && int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c)) _fakeCondition = (byte)Mathf.Clamp(c, 0, 100);
                    else if (TryFlag(what, out var fl)) _fakeFlags |= fl;
                    else return TestHarness.Fail("usage: vitals fake bleed|sprain|cold|clear|cond <0-100>|<flag>");
                    _sentAny = false; // goes out with the next measurement (at most half a second)
                    return TestHarness.Ok($"faking flags=0x{_fakeFlags:X} condition={(_fakeCondition == Unknown ? "real" : _fakeCondition.ToString(CultureInfo.InvariantCulture))} (only what is sent; the game is not changed)");
                }
                if (k == "wait")
                {
                    if (a.Length < 3 || !byte.TryParse(a[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var wid)) return TestHarness.Fail("usage: vitals wait <id> <flag>|any|clear [timeoutSeconds=15]");
                    string want = a[2].ToLowerInvariant();
                    uint flag = 0;
                    if (want != "any" && want != "clear" && !TryFlag(want, out flag)) return TestHarness.Fail("unknown flag " + a[2]);
                    float timeout = a.Length > 3 && float.TryParse(a[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var tv) ? Mathf.Clamp(tv, 1f, 300f) : 15f;
                    return TestHarness.Until(timeout, () =>
                    {
                        var v = Of(wid);
                        if (!v.Fresh) return false;
                        if (want == "any") return true;
                        if (want == "clear") return !v.Has(VitalsFlag.Bleeding) && !v.Has(VitalsFlag.SprainedAnkle);
                        return v.Has(flag);
                    }, ok => ok ? TestHarness.Ok($"{NameOf(wid)}: {Line(wid)}") : TestHarness.Fail($"not seen within {timeout:0} s; {NameOf(wid)}: {Line(wid)}"));
                }
                if (byte.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                {
                    var v = Of(id);
                    return v.Known ? TestHarness.Ok($"{NameOf(id)}: {Detail(id)} | line: {Line(id)}") : TestHarness.Fail($"nothing known about player {id}");
                }
                return TestHarness.Fail("usage: vitals [id] | vitals fake bleed|sprain|cold|clear|cond <n> | vitals wait <id> <flag>|any|clear [timeout] | vitals send");
            });
        }
    }
}
