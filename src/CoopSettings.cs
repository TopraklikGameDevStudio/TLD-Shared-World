using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace TLDCoop
{
    /// <summary>One line of CO-OP > SETTINGS: what it is called, what it is now, and what choosing it does.</summary>
    internal sealed class CoopSetting
    {
        public string Id, Page;                 // page: player, voice, rules, connection
        public string NameTr, NameEn, DescTr, DescEn;
        public Func<string> Shown;              // the value as the player reads it
        public Func<string> Raw;                // the value as the settings file has it (tests, state dump)
        public Action Next;                     // choosing it: the next value (null for a typed setting)
        public Func<string, string> Set;        // from text (tests, and the text box): null = done, else why not
        public bool Typed;                      // changed in the game's text box
        public bool Secret;                     // the text box hides what is typed
        public int MaxLength = 24;
        public bool AllowBlank;
        public bool Rule;                       // the same for everybody: clients follow the host's value
        public bool LockedWithFriends;          // a rule the host only changes while no friend is connected
        public Action Applied;                  // make it take effect now
        public string WhenTr, WhenEn;           // when it takes effect, if not at once
        public string Name => L.T(NameTr, NameEn);
        public CoopSetting When(string tr, string en) { WhenTr = tr; WhenEn = en; return this; }
    }

    /// <summary>One row of CO-OP > PLAYERS.</summary>
    internal sealed class PlayerRow
    {
        public byte Id; public string Name = "?";
        public bool Self, Host, SameRegion, Known, Away;
        public string Region = "";              // readable region name ("" = not in a game)
        public float Distance = -1f;            // metres, same region only
        public string Status = "";              // playing, away, sleeping ... (player's language)
        public string StatusKey = "";           // the same, language-free (tests)
        public string Vitals = "";              // a friend's condition from wp14, when it is there
        public int Ping = -1;
    }

    // The settings, the host's rules, the player list and the join status: everything the CO-OP menu shows that is
    // not drawing. A partial file of CoopMod, so it reaches the MelonPreferences entries without touching CoopMod.cs.
    public sealed partial class CoopMod
    {
        private MelonPreferences_Entry<string> _serverPassword, _joinPasswordDigest;
        internal readonly List<CoopSetting> MenuSettings = new();
        internal int SettingsChanged, SettingsRefused, RulesSent, RulesReceived;
        internal string LastSettingNote = "-";
        private bool _menuInstalled;

        // ---------------- hooks for other packages (null-safe: the menu works without them) ----------------
        /// <summary>wp14: a friend's condition in a few words ("%62 · kanaması var"). If nobody sets it, TLDCoop.Vitals.Line(byte) is looked up once.</summary>
        internal static Func<byte, string> VitalsLine = null;
        /// <summary>wp15: players who are not connected right now but are expected back (name, status text such as "reconnecting 2/12").</summary>
        internal static Func<IEnumerable<KeyValuePair<string, string>>> AwayPlayers = null;
        /// <summary>wp15: a session ended (reason, whether we had been inside): return true when it shows its own message (e.g. it reconnects after JoinFail.Lost).</summary>
        internal static Func<JoinFail, bool, bool> JoinFailHandledElsewhere = null;
        /// <summary>wp15: a status line that wins over the menu's own while it is not empty (e.g. "reconnecting 2/12").</summary>
        internal static Func<string> SessionLineOverride = null;

        // ---------------- the host's rules, as a client knows them ----------------
        internal bool HaveHostRules;
        internal bool HostHasPassword;
        internal int HostMaxPlayers;

        /// <summary>
        /// A rule setting that follows the host while this game is a client. The modules read the entry's Value, so Value
        /// carries the host's choice; MelonLoader writes EditedValue to the settings file (Save() first copies
        /// EditedValue back into Value), so EditedValue keeps the player's own choice and the file never gets the host's.
        /// Keep() puts the host's value back after every save and every frame; Release() restores the player's own.
        /// </summary>
        private sealed class RuleHold<T>
        {
            public MelonPreferences_Entry<T> E; public T Own, Host; public bool On;
            public void Take(T host) { if (!On) { Own = E.Value; On = true; } Host = host; }
            public void Keep()
            {
                if (!On) return;
                if (!EqualityComparer<T>.Default.Equals(E.Value, Host)) E.Value = Host; // (this also sets EditedValue)
                if (!EqualityComparer<T>.Default.Equals(E.EditedValue, Own)) E.EditedValue = Own;
            }
            public void Release() { if (!On) return; On = false; E.Value = Own; E.EditedValue = Own; }
        }
        private RuleHold<bool> _hFire, _hSleep, _hDowned, _hWork, _hAnimals, _hHandoff;
        private RuleHold<int> _hMinutes;

        /// <summary>The one line under the [WP7 menu] marker in OnInitializeMelon calls this.</summary>
        internal void InstallMenu()
        {
            if (_menuInstalled) return;
            _menuInstalled = true;
            _serverPassword = _cat.CreateEntry("SunucuSifresi", "", "Server password (empty = none): friends must type it to join; set it in CO-OP > SETTINGS > CONNECTION / Sunucu sifresi (bos = yok): arkadaslarin katilmak icin yazmasi gerekir");
            _joinPasswordDigest = _cat.CreateEntry("KatilmaSifresiOzeti", "", "Written by the mod: a digest of the password you typed to join a server (not the password itself); empty = none / Mod yazar: katilirken yazdigin sifrenin ozeti (sifrenin kendisi degil); bos = yok");
            Net.HostPasswordHash = () => Network.PasswordHash(_serverPassword.Value);
            Net.JoinPasswordHash = () => (_joinPasswordDigest.Value ?? "").Trim();

            _hFire = new RuleHold<bool> { E = _friendlyFire }; _hSleep = new RuleHold<bool> { E = _sleepTogether }; _hDowned = new RuleHold<bool> { E = _downed };
            _hWork = new RuleHold<bool> { E = _workTime }; _hAnimals = new RuleHold<bool> { E = _animalOwnership }; _hHandoff = new RuleHold<bool> { E = _handoff };
            _hMinutes = new RuleHold<int> { E = _downedMinutes };

            DefineSettings();

            Net.OnMessage += (from, r, msg) => { if (msg == Msg.Rules && Net.Mode == NetMode.Client) ReadRules(r); };
            Net.OnRemoteJoined += (id, name) => { if (Net.Mode == NetMode.Host) SendRules(id); };
            Net.OnStopped += ReleaseRules;
            Net.OnJoinFailed += JoinFailed;
            PatchSettingsSave();
            AddTick("Menu", scene => MenuTick());
            RegisterMenuTests();
            Log($"Menu: {MenuSettings.Count} settings under CO-OP > SETTINGS; server password {(HasServerPassword ? "set" : "none")}, most players {_maxPlayers.Value}");
        }

        private void SaveSettings()
        {
            try { _cat.SaveToFile(false); } catch (Exception e) { Log("Saving the settings: " + e.Message); }
            if (FollowingHost) KeepRules(); // the save put the player's own values into the entries for a moment
        }

        // Any save of the category (other modules save the join address, the sleeping place ...) copies the player's own
        // rule values back into the entries; put the host's back at once instead of waiting for the next frame.
        private static bool _saidPrefsHook;
        private void PatchSettingsSave()
        {
            try
            {
                var target = AccessTools.Method(typeof(MelonPreferences_Category), "SaveToFile", new[] { typeof(bool) });
                var post = typeof(CoopMod).GetMethod(nameof(AfterSettingsSaved), BindingFlags.Static | BindingFlags.NonPublic);
                if (target == null || post == null) { Log("Menu: settings save hook not found (the host's rules are re-applied every frame instead)"); return; }
                HookGuard.Patch(HarmonyInstance, target, postfix: new HarmonyMethod(post));
                Log("Menu: 1 of 1 hooks in place (settings save)");
            }
            catch (Exception e) { Log("Menu: settings save hook failed: " + e.Message + " (the host's rules are re-applied every frame instead)"); }
        }

        private static void AfterSettingsSaved()
        {
            try { var m = Instance; if (m != null && m._menuInstalled && m.Net != null && m.Net.Mode == NetMode.Client && m.HaveHostRules) m.KeepRules(); }
            catch (Exception e) { if (!_saidPrefsHook) { _saidPrefsHook = true; Log("Menu: after a settings save: " + e.Message + " (said once)"); } }
        }

        // ---------------- settings ----------------
        private static string OnOff(bool b) => b ? L.T("AÇIK", "ON") : L.T("KAPALI", "OFF");
        private static bool ParseBool(string s, out bool b)
        {
            s = (s ?? "").Trim().ToLowerInvariant(); b = false;
            if (s == "on" || s == "true" || s == "1" || s == "yes" || s == "açık" || s == "acik" || s == "evet") { b = true; return true; }
            return s == "off" || s == "false" || s == "0" || s == "no" || s == "kapalı" || s == "kapali" || s == "hayır" || s == "hayir";
        }

        private CoopSetting AddSetting(CoopSetting s) { MenuSettings.Add(s); return s; }

        private CoopSetting Toggle(string id, string page, MelonPreferences_Entry<bool> e, string nameTr, string nameEn, string descTr, string descEn, Action applied = null)
        {
            return AddSetting(new CoopSetting
            {
                Id = id, Page = page, NameTr = nameTr, NameEn = nameEn, DescTr = descTr, DescEn = descEn, Applied = applied,
                Shown = () => OnOff(e.Value), Raw = () => e.Value ? "on" : "off",
                Next = () => e.Value = !e.Value,
                Set = t => { if (!ParseBool(t, out bool b)) return "on or off"; e.Value = b; return null; },
            });
        }

        private CoopSetting Steps(string id, string page, Func<int> get, Action<int> set, int[] values, int min, int max, string unitTr, string unitEn,
            string nameTr, string nameEn, string descTr, string descEn, Action applied = null)
        {
            return AddSetting(new CoopSetting
            {
                Id = id, Page = page, NameTr = nameTr, NameEn = nameEn, DescTr = descTr, DescEn = descEn, Applied = applied,
                Shown = () => get() + L.T(unitTr, unitEn), Raw = () => get().ToString(),
                Next = () =>
                {
                    // the next value of the list above the current one; after the last, the first
                    int cur = get(), next = values[0];
                    foreach (int v in values) if (v > cur) { next = v; break; }
                    set(next);
                },
                Set = t => { if (!int.TryParse((t ?? "").Trim(), out int v) || v < min || v > max) return $"a number from {min} to {max}"; set(v); return null; },
            });
        }

        // the keys a player can cycle through: letters and keys the game is unlikely to bind; F3-F11 are the mod's own
        private static readonly string[] KeyChoices = { "B", "G", "N", "Y", "U", "O", "V", "T", "Z", "K", "P", "H", "J", "X", "F1", "F2", "F12" };

        /// <summary>The game has this key bound right now (ModKeys keeps the list of the game's keyboard bindings).</summary>
        private static bool GameUsesKey(string name)
        {
            try
            {
                string bound = ModKeys.GameKeys;
                if (string.IsNullOrEmpty(bound) || bound.StartsWith("not read") || bound.StartsWith("could not")) return false;
                if (!ModKeys.TryParse(name, out _, out int unity)) return false;
                string code = ((KeyCode)unity).ToString();
                foreach (var k in bound.Split(',')) if (k == code) return true;
            }
            catch { }
            return false;
        }

        private CoopSetting KeySetting(string id, MelonPreferences_Entry<string> e, ModKeys.Key key, Func<ModKeys.Key[]> others,
            string nameTr, string nameEn, string descTr, string descEn)
        {
            bool Taken(string name)
            {
                foreach (var o in others()) if (string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(o.Asked, name, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            return AddSetting(new CoopSetting
            {
                Id = id, Page = "voice", NameTr = nameTr, NameEn = nameEn, DescTr = descTr, DescEn = descEn,
                Applied = () => ModKeys.Configure(_whistleKey.Value, _giveKey.Value, _talkKey.Value),
                // the key in use; when the game itself uses the one asked for, the mod has moved on and says which was asked
                Shown = () => string.IsNullOrEmpty(key.Asked) || key.Name == key.Asked ? key.Name : key.Name + L.T($" ({key.Asked} oyunda dolu)", $" ({key.Asked} is the game's)"),
                Raw = () => e.Value + (key.Name != key.Asked ? " (in use " + key.Name + ")" : ""),
                Next = () =>
                {
                    int at = Array.IndexOf(KeyChoices, (key.Name ?? "").ToUpperInvariant());
                    for (int n = 1; n <= KeyChoices.Length; n++)
                    {
                        string c = KeyChoices[(at + n + KeyChoices.Length) % KeyChoices.Length];
                        if (Taken(c) || GameUsesKey(c)) continue; // one key cannot do two things
                        e.Value = c; return;
                    }
                },
                Set = t =>
                {
                    t = (t ?? "").Trim().ToUpperInvariant();
                    if (!ModKeys.TryParse(t, out int vk, out _) || (vk >= 0x72 && vk <= 0x7A)) return "a letter, a digit, F1, F2 or F12";
                    if (Taken(t)) return "that key already does something else in the mod";
                    e.Value = t; return null;
                },
            });
        }

        private void DefineSettings()
        {
            // ---- player ----
            AddSetting(new CoopSetting
            {
                Id = "name", Page = "player", Typed = true, MaxLength = 24,
                NameTr = "ADIN", NameEn = "YOUR NAME",
                DescTr = "Arkadaşlarının seni gördüğü ad. Seçip yeni adını yaz.", DescEn = "The name your friends see. Choose it to type a new one.",
                Shown = () => _name.Value, Raw = () => _name.Value,
                Set = t =>
                {
                    t = (t ?? "").Trim();
                    if (t.Length == 0 || t.Length > 24) return "1 to 24 characters";
                    _name.Value = t; return null;
                },
            }).When("Bir sonraki sunucu açışında ya da katılışta geçerli olur.", "Takes effect the next time you host or join.");
            AddSetting(new CoopSetting
            {
                Id = "language", Page = "player",
                NameTr = "DİL", NameEn = "LANGUAGE",
                DescTr = "Modun dili. OTOMATİK: oyun Türkçe ise Türkçe, değilse İngilizce.", DescEn = "The mod's language. AUTO: Turkish when the game is in Turkish, English otherwise.",
                Shown = () => LangCode() switch { "tr" => "TÜRKÇE", "en" => "ENGLISH", _ => L.T("OTOMATİK", "AUTO") },
                Raw = LangCode,
                Next = () => _lang.Value = LangCode() switch { "auto" => "tr", "tr" => "en", _ => "auto" },
                Set = t => { t = (t ?? "").Trim().ToLowerInvariant(); if (t != "auto" && t != "tr" && t != "en") return "auto, tr or en"; _lang.Value = t; return null; },
                Applied = () => { L.Setting = _lang.Value; L.ForceRecheck(); _regionNames.Clear(); },
            });
            Toggle("figure", "player", _figure, "ARKADAŞ FİGÜRÜ", "FRIEND AS A PERSON",
                "Arkadaşın yürüyen, çömelen, yatan bir insan olarak çizilir; kapalıyken basit bir kapsül.", "Your friend is drawn as a person who walks, crouches and lies down; off: a plain capsule.")
                .When("Arkadaşın bir sonraki katılışında geçerli olur.", "Takes effect the next time a friend joins.");
            Toggle("clothes", "player", _look, "KIYAFET GÖRÜNÜMÜ", "CLOTHES LOOK",
                "Arkadaşının figürü gerçekten giydiklerini gösterir (şapka, atkı, eldiven, renkler); kapalıyken herkes aynı kıyafetle.", "Your friend's figure shows what they really wear (hat, scarf, gloves, colours); off: everyone wears the same outfit.");

            // ---- voice and keys ----
            Toggle("voice", "voice", _voiceOn, "SESLİ KONUŞMA", "VOICE CHAT",
                "Konuşma tuşunu basılı tutunca yakındaki arkadaşların seni duyar.", "Hold the talk key and friends nearby hear you.");
            Steps("voicerange", "voice", () => Mathf.RoundToInt(_voiceRange.Value), v => _voiceRange.Value = v, new[] { 20, 40, 60, 80, 120 }, 5, 200, " m", " m",
                "SES MENZİLİ", "VOICE RANGE", "Arkadaşının sesini duyduğun en uzak mesafe.", "The farthest distance at which you hear a friend's voice.");
            KeySetting("talkkey", _talkKey, ModKeys.Talk, () => new[] { ModKeys.Whistle, ModKeys.Give }, "KONUŞMA TUŞU", "TALK KEY",
                "Bas-konuş tuşu. Her seçişte sıradaki boş tuşa geçer (oyunun ve modun kullandıkları atlanır).", "Push-to-talk key. Each choice moves to the next free key (keys the game or the mod uses are skipped).");
            KeySetting("whistlekey", _whistleKey, ModKeys.Whistle, () => new[] { ModKeys.Give, ModKeys.Talk }, "ISLIK TUŞU", "WHISTLE KEY",
                "Islık: aynı bölgede 250 m içindeki arkadaşların nereden geldiğini duyar. Her seçişte sıradaki boş tuşa geçer.", "Whistle: friends within 250 m in the same region hear where it comes from. Each choice moves to the next free key.");
            KeySetting("givekey", _giveKey, ModKeys.Give, () => new[] { ModKeys.Whistle, ModKeys.Talk }, "VERME TUŞU", "GIVE KEY",
                "Elindeki eşyayı önünde duran arkadaşına verir. Her seçişte sıradaki boş tuşa geçer.", "Hands the item you hold to the friend in front of you. Each choice moves to the next free key.");

            // ---- world rules: the host's value counts for everybody ----
            Toggle("friendlyfire", "rules", _friendlyFire, "DOST ATEŞİ", "FRIENDLY FIRE",
                "Arkadaşını vurursan (tüfek, av tüfeği, tabanca, işaret fişeği, ok) hasar alır.", "Shooting a friend (rifle, shotgun, revolver, flare gun, arrow) hurts them.").Rule = true;
            var st = Toggle("sleeptogether", "rules", _sleepTogether, "BİRLİKTE UYKU", "SLEEP TOGETHER",
                "Zaman yalnızca herkes uyurken ya da zaman geçirirken hızlanır; kapalıyken uyku oyundaki gibi.", "Time only speeds up while everyone sleeps or passes time; off: sleep works as in the base game.");
            st.Rule = true; st.LockedWithFriends = true;
            var dn = Toggle("downed", "rules", _downed, "YERE YIĞILMA", "DOWNED STATE",
                "Kimse kalıcı ölmez: kondisyon bitince yere yığılırsın, arkadaşın F3 ile kaldırır; kapalıyken ölüm oyundaki gibi.", "Nobody dies for good: at zero condition you go down and a friend lifts you with F3; off: death works as in the base game.");
            dn.Rule = true; dn.LockedWithFriends = true;
            Steps("downedminutes", "rules", () => _downedMinutes.Value, v => _downedMinutes.Value = v, new[] { 5, 10, 15, 20, 30 }, 1, 120, " dk", " min",
                "YERDE KALMA SÜRESİ", "TIME ON THE GROUND", "Yere yığılan oyuncunun kaldırılmayı bekleyeceği süre; bir sonraki yığılmadan itibaren geçerli.", "How long a downed player waits to be lifted; counts from the next time somebody goes down.").Rule = true;
            var wt = Toggle("jobtime", "rules", _workTime, "İŞ SÜRESİ", "JOB TIME",
                "İşler (et çıkarma, üretim, okuma, parçalama, balık...) oyunun kendi hızında biter; bitince herkesin saati birlikte ilerler.", "Jobs (harvesting, crafting, reading, breaking down, fishing...) run at the game's own speed; when one ends, everybody's clock moves on together.");
            wt.Rule = true; wt.LockedWithFriends = true;
            var ao = Toggle("animals", "rules", _animalOwnership, "HAYVAN SAHİPLİĞİ", "ANIMAL OWNERSHIP",
                "Yırtıcılar en yakındaki oyuncuyla ilgilenir ve bunu herkes görür; kapalıyken yalnızca sunucunun oyuncusunu fark eder.", "Predators deal with the nearest player and everyone sees it; off: they only notice the host's player.");
            ao.Rule = true; ao.LockedWithFriends = true;
            var ho = Toggle("handover", "rules", _handoff, "BÖLGE DEVRİ", "REGION HAND-OVER",
                "Bir bölgeye giren oyuncu o bölgenin en güncel halini oradaki oyuncudan alır; kapalıyken bölgeler sunucunun kaydından yüklenir.", "A player entering a region gets its newest state from whoever was there; off: regions load from the host's save.");
            ho.Rule = true; ho.LockedWithFriends = true;

            // ---- connection ----
            AddSetting(new CoopSetting
            {
                Id = "password", Page = "connection", Typed = true, Secret = true, MaxLength = 32, AllowBlank = true,
                NameTr = "SUNUCU ŞİFRESİ", NameEn = "SERVER PASSWORD",
                DescTr = "Şifre koyarsan arkadaşların katılırken onu yazar; kaldırmak için kutuyu boş bırak. Yeni katılanlar için hemen geçerli.", DescEn = "With a password set, friends type it when they join; leave the box empty to remove it. Counts at once for whoever joins next.",
                Shown = () => string.IsNullOrEmpty(_serverPassword.Value) ? L.T("YOK", "NONE") : new string('*', Math.Min(8, _serverPassword.Value.Length)),
                Raw = () => string.IsNullOrEmpty(_serverPassword.Value) ? "none" : "set(" + _serverPassword.Value.Length + ")",
                Set = t =>
                {
                    t = (t ?? "").Trim();
                    if (t.ToLowerInvariant() == "none") t = "";
                    if (t.Length > 32) return "at most 32 characters";
                    _serverPassword.Value = t; return null;
                },
            });
            Steps("maxplayers", "connection", () => _maxPlayers.Value, v => _maxPlayers.Value = v, new[] { 2, 3, 4 }, 2, 8, "", "",
                "EN FAZLA OYUNCU", "MOST PLAYERS", "Sunucudaki en fazla oyuncu, sen dahil (mod 2-4 oyuncu için yapıldı). Yeni katılanlar için hemen geçerli.", "The most players on your server, you included (the mod is made for 2 to 4). Counts at once for whoever joins next.",
                () => Net.SetMaxPlayers(_maxPlayers.Value));
            Toggle("openport", "connection", _openPort, "PORTU OTOMATİK AÇ", "OPEN THE PORT AUTOMATICALLY",
                "Sunucu açılınca modemden UDP portunu açmasını ister (UPnP), kapanınca geri kapatır; başka evdeki arkadaşlar için.", "When you host, asks your router to open the UDP port (UPnP) and closes it afterwards; for friends in another home.",
                () =>
                {
                    if (Net.Mode != NetMode.Host) return;
                    if (_openPort.Value) { PortOpener.OpenAsync(_port.Value, LanAddress()); _portReportAt = Time.realtimeSinceStartup + 8f; }
                    else PortOpener.Close();
                });
            AddSetting(new CoopSetting
            {
                Id = "port", Page = "connection", Typed = true, MaxLength = 5,
                NameTr = "PORT", NameEn = "PORT",
                DescTr = "Sunucunun UDP portu (1024-65535); adresinde port yazmayan bir sunucuya katılırken de kullanılır.", DescEn = "The server's UDP port (1024-65535); also used when joining an address that names no port.",
                Shown = () => _port.Value.ToString(), Raw = () => _port.Value.ToString(),
                Set = t => { if (!int.TryParse((t ?? "").Trim(), out int v) || v < 1024 || v > 65535) return "a number from 1024 to 65535"; _port.Value = v; return null; },
            }).When("Bir sonraki sunucu açışında ya da katılışta geçerli olur.", "Takes effect the next time you host or join.");
            AddSetting(new CoopSetting
            {
                Id = "joinpassword", Page = "connection", Typed = true, Secret = true, MaxLength = 32, AllowBlank = true,
                NameTr = "KATILMA ŞİFRESİ", NameEn = "JOIN PASSWORD",
                DescTr = "Şifreli bir sunucuya katılırken gönderilen şifre (yalnızca özeti saklanır). Sunucu isterse kendiliğinden sorulur; silmek için kutuyu boş bırak.", DescEn = "The password sent when you join a server that has one (only a digest is kept). You are asked for it when a server wants it; leave the box empty to clear it.",
                Shown = () => HasJoinPassword ? L.T("VAR", "SET") : L.T("YOK", "NONE"),
                Raw = () => HasJoinPassword ? "set" : "none",
                Set = t =>
                {
                    t = (t ?? "").Trim();
                    if (t.ToLowerInvariant() == "none") t = "";
                    if (t.Length > 32) return "at most 32 characters";
                    _joinPasswordDigest.Value = Network.PasswordHash(t); return null;
                },
            }).When("Bir sonraki katılışta geçerli olur.", "Takes effect the next time you join.");
        }

        private string LangCode()
        {
            string s = (_lang.Value ?? "auto").Trim().ToLowerInvariant();
            if (s == "en" || s == "english" || s == "ingilizce") return "en";
            if (s == "tr" || s == "turkish" || s == "türkçe" || s == "turkce") return "tr";
            return "auto";
        }

        internal CoopSetting FindSetting(string id)
        {
            id = (id ?? "").Trim().ToLowerInvariant();
            foreach (var s in MenuSettings) if (s.Id == id) return s;
            return null;
        }

        /// <summary>This game follows the host's rules right now (a client that has been told them).</summary>
        internal bool FollowingHost => Net.Mode == NetMode.Client && HaveHostRules;

        /// <summary>Why this setting cannot be changed here and now (in the player's language), or null.</summary>
        internal string WhyLocked(CoopSetting s)
        {
            if (s.Rule && Net.Mode == NetMode.Client)
                return L.T("Bu sunucunun kuralı: yalnızca sunucu sahibi değiştirir.", "This is the host's rule: only the host changes it.");
            if (s.LockedWithFriends && Net.Mode == NetMode.Host && WelcomedCount() > 0)
                return L.T("Arkadaşların bağlıyken değiştirilemez: önce herkes ayrılsın.", "Cannot be changed while friends are connected: have everybody leave first.");
            return null;
        }

        /// <summary>The second line of a setting: what it does, when it counts, who decides.</summary>
        internal string SettingDescription(CoopSetting s)
        {
            string d = L.T(s.DescTr, s.DescEn);
            if (s.WhenTr != null) d += " " + L.T(s.WhenTr, s.WhenEn);
            if (s.Rule)
            {
                if (Net.Mode == NetMode.Client) d += " " + L.T("(Sunucunun kuralı: sunucu sahibi belirler.)", "(The host's rule: the host decides.)");
                else d += " " + (s.LockedWithFriends
                    ? L.T("(Herkes için geçerli; arkadaşlar bağlanmadan önce değiştirilir.)", "(Counts for everybody; change it before friends connect.)")
                    : L.T("(Herkes için geçerli; sunucu sahibi belirler.)", "(Counts for everybody; the host decides.)"));
            }
            return d;
        }

        internal string SettingLabel(CoopSetting s)
        {
            string v; try { v = s.Shown(); } catch { v = "?"; }
            string tag = s.Rule && FollowingHost ? L.T(" (SUNUCU)", " (HOST)") : s.LockedWithFriends && WhyLocked(s) != null ? L.T(" (KİLİTLİ)", " (LOCKED)") : "";
            return s.Name + ": " + v + tag;
        }

        /// <summary>Change a setting: next value (text == null) or the given one. Saved at once. Returns why not (player's language), or null.</summary>
        internal string ChangeSetting(CoopSetting s, string text, bool force = false)
        {
            if (s == null) return "no such setting";
            string why = force ? null : WhyLocked(s);
            if (why != null) { SettingsRefused++; LastSettingNote = s.Id + " refused: locked"; return why; }
            string before = "?"; try { before = s.Raw(); } catch { }
            try
            {
                if (text == null)
                {
                    if (s.Next == null) return "this setting is typed";
                    s.Next();
                }
                else
                {
                    string err = s.Set(text);
                    if (err != null) { SettingsRefused++; LastSettingNote = s.Id + " refused: " + err; return L.T("Geçersiz değer", "Not a valid value") + " (" + err + ")"; }
                }
                AdoptForcedRule(s);
                SaveSettings();
                try { s.Applied?.Invoke(); } catch (Exception e) { Log($"Setting {s.Id}: applying it failed: {e.Message}"); }
                if (Net.Mode == NetMode.Host && (s.Rule || s.Id == "password" || s.Id == "maxplayers")) SendRules(null);
                string after = "?"; try { after = s.Raw(); } catch { }
                SettingsChanged++;
                LastSettingNote = $"{s.Id}: {before} -> {after}";
                Log($"Setting {s.Id}: {before} -> {after}");
                return null;
            }
            catch (Exception e) { LastSettingNote = s.Id + " failed: " + e.Message; Log($"Setting {s.Id}: {e.Message}"); return e.Message; }
        }

        /// <summary>A rule changed by force (tests) while it follows the host: it becomes the player's own value; the host's stays in use.</summary>
        private void AdoptForcedRule(CoopSetting s)
        {
            if (!FollowingHost || !s.Rule) return;
            switch (s.Id)
            {
                case "friendlyfire": _hFire.Own = _friendlyFire.Value; break;
                case "sleeptogether": _hSleep.Own = _sleepTogether.Value; break;
                case "downed": _hDowned.Own = _downed.Value; break;
                case "downedminutes": _hMinutes.Own = _downedMinutes.Value; break;
                case "jobtime": _hWork.Own = _workTime.Value; break;
                case "animals": _hAnimals.Own = _animalOwnership.Value; break;
                case "handover": _hHandoff.Own = _handoff.Value; break;
            }
        }

        // ---------------- the host's rules ----------------
        private const byte RulesVersion = 1;

        /// <summary>Host: tell one client (or all, to == null) the rules that must be the same for everybody.</summary>
        internal void SendRules(byte? to)
        {
            if (Net.Mode != NetMode.Host) return;
            try
            {
                byte flags = 0;
                if (_friendlyFire.Value) flags |= 1;
                if (_sleepTogether.Value) flags |= 2;
                if (_downed.Value) flags |= 4;
                if (_workTime.Value) flags |= 8;
                if (_animalOwnership.Value) flags |= 16;
                if (_handoff.Value) flags |= 32;
                if (HasServerPassword) flags |= 64;
                var w = Net.Begin(Msg.Rules);
                w.Put(RulesVersion); w.Put(flags); w.Put((ushort)Mathf.Clamp(_downedMinutes.Value, 1, 120)); w.Put((byte)Mathf.Clamp(Net.MaxPlayers, 2, 250));
                if (to.HasValue) Net.SendTo(to.Value, w, DeliveryMethod.ReliableOrdered);
                else Net.Send(w, DeliveryMethod.ReliableOrdered);
                RulesSent++;
            }
            catch (Exception e) { Log("Sending the rules: " + e.Message); }
        }

        private void ReadRules(NetDataReader r)
        {
            try
            {
                if (r.AvailableBytes < 5) return;
                r.GetByte(); // version: newer ones only add fields at the end
                byte flags = r.GetByte(); int minutes = r.GetUShort(); int max = r.GetByte();
                bool first = !HaveHostRules;
                bool changed = first || _hFire.Host != ((flags & 1) != 0) || _hSleep.Host != ((flags & 2) != 0) || _hDowned.Host != ((flags & 4) != 0)
                    || _hWork.Host != ((flags & 8) != 0) || _hAnimals.Host != ((flags & 16) != 0) || _hHandoff.Host != ((flags & 32) != 0) || _hMinutes.Host != Mathf.Clamp(minutes, 1, 120);
                _hFire.Take((flags & 1) != 0); _hSleep.Take((flags & 2) != 0); _hDowned.Take((flags & 4) != 0);
                _hWork.Take((flags & 8) != 0); _hAnimals.Take((flags & 16) != 0); _hHandoff.Take((flags & 32) != 0);
                _hMinutes.Take(Mathf.Clamp(minutes, 1, 120));
                HostHasPassword = (flags & 64) != 0; HostMaxPlayers = max;
                HaveHostRules = true; RulesReceived++;
                KeepRules();
                if (!changed) return; // a password or player-limit change only
                Log($"Host's rules {(first ? "received" : "changed")}: friendly fire {_hFire.Host}, sleep together {_hSleep.Host}, downed {_hDowned.Host} ({_hMinutes.Host} min), job time {_hWork.Host}, animal ownership {_hAnimals.Host}, region hand-over {_hHandoff.Host}, players up to {max}");
                if (!first) Hud(L.T("Sunucu sahibi oyun kurallarını değiştirdi (ORTAK OYUN > AYARLAR > DÜNYA KURALLARI)", "The host changed the game rules (CO-OP > SETTINGS > WORLD RULES)"));
            }
            catch (Exception e) { Log("Reading the rules: " + e.Message); }
        }

        private void KeepRules()
        {
            _hFire.Keep(); _hSleep.Keep(); _hDowned.Keep(); _hWork.Keep(); _hAnimals.Keep(); _hHandoff.Keep(); _hMinutes.Keep();
        }

        /// <summary>The session is over: the player's own rule settings come back (they were never written over in the file).</summary>
        private void ReleaseRules()
        {
            if (!HaveHostRules) return;
            HaveHostRules = false; HostHasPassword = false; HostMaxPlayers = 0;
            try
            {
                _hFire.Release(); _hSleep.Release(); _hDowned.Release(); _hWork.Release(); _hAnimals.Release(); _hHandoff.Release(); _hMinutes.Release();
                Log("Left the host's world: this player's own rule settings are back");
            }
            catch (Exception e) { Log("Restoring own settings: " + e.Message); }
        }

        internal string RulesText()
        {
            return $"following_host={FollowingHost} sent={RulesSent} received={RulesReceived} ff={_friendlyFire.Value} sleep={_sleepTogether.Value} downed={_downed.Value} minutes={_downedMinutes.Value} job={_workTime.Value} animals={_animalOwnership.Value} handover={_handoff.Value}"
                + (HaveHostRules ? $" own(ff={_hFire.Own} sleep={_hSleep.Own} downed={_hDowned.Own} minutes={_hMinutes.Own} job={_hWork.Own} animals={_hAnimals.Own} handover={_hHandoff.Own}) host_password={HostHasPassword} host_max={HostMaxPlayers}" : "");
        }

        // ---------------- passwords ----------------
        internal bool HasJoinPassword => !string.IsNullOrEmpty(_joinPasswordDigest?.Value);
        internal bool HasServerPassword => !string.IsNullOrEmpty(_serverPassword?.Value);
        internal string ServerPasswordText => _serverPassword?.Value ?? "";
        internal void SetJoinPassword(string p)
        {
            p = (p ?? "").Trim();
            _joinPasswordDigest.Value = Network.PasswordHash(p);
            SaveSettings();
            Log("Join password " + (HasJoinPassword ? "set" : "cleared"));
        }
        internal string PlayerName => _name.Value;

        /// <summary>The address to join again (as the player typed it: the port only when it is not the usual one).</summary>
        internal string RetryAddress()
        {
            string t = Net.JoinTarget ?? "";
            int colon = t.LastIndexOf(':');
            if (colon > 0 && int.TryParse(t.Substring(colon + 1), out int p) && p == _port.Value) return t.Substring(0, colon);
            return t.Length > 0 ? t : _joinAddress.Value;
        }

        // ---------------- the join: what is going on, and what went wrong ----------------
        internal int WelcomedCount()
        {
            int n = 0; try { foreach (var r in Net.Remotes.Values) if (r.Welcomed) n++; } catch { }
            return n;
        }

        /// <summary>Where this game stands, for the menu's first line: a language-free key, the line, and what to do next.</summary>
        internal (string Key, string Line, string Help) SessionState()
        {
            var net = Net;
            try
            {
                string over = SessionLineOverride?.Invoke();
                if (!string.IsNullOrEmpty(over)) return ("override", over, over);
            }
            catch { }
            int n = WelcomedCount();
            if (net.Mode == NetMode.Host)
            {
                string pw = HasServerPassword ? L.T(" (ŞİFRELİ)", " (PASSWORD)") : "";
                if (n > 0)
                    return ("host:" + n, L.T($"SUNUCU AÇIK: {n} ARKADAŞ BAĞLI", $"SERVER OPEN: {n} FRIEND(S) CONNECTED") + pw,
                        L.T("Arkadaşların bağlı. OYUNCULAR bölümünde kim nerede, görebilirsin.", "Your friends are connected. PLAYERS shows who is where."));
                return ("host:0", L.T("SUNUCU AÇIK: ARKADAŞ BEKLENİYOR", "SERVER OPEN: WAITING FOR A FRIEND") + pw, WorldSync.InGame()
                    ? L.T("Adresini kopyalayıp arkadaşına gönder; o ORTAK OYUN > KATIL (PANODAKİ) seçer.", "Copy your address and send it to your friend; they choose CO-OP > JOIN (COPIED).")
                    : L.T("Şimdi kendi kaydını yükle: arkadaşın bağlanınca dünyan ona gönderilir.", "Now load your own save: when your friend connects, your world is sent to them."));
            }
            if (net.Mode == NetMode.Client)
            {
                if (!net.IsConnected)
                {
                    if (net.PeerUp) return ("hello", L.T("SUNUCUYLA TANIŞILIYOR...", "SAYING HELLO TO THE SERVER..."), L.T("Sunucu bulundu; sürüm ve şifre kontrol ediliyor.", "The server was found; versions and password are being checked."));
                    return ("connecting", L.T("BAĞLANIYOR: ", "CONNECTING: ") + net.JoinTarget, L.T("Sunucudan cevap bekleniyor. Birkaç saniyede cevap gelmezse adres yanlıştır ya da sunucu açık değildir.", "Waiting for the server to answer. No answer within a few seconds means a wrong address or a server that is not open."));
                }
                string st = "Idle"; try { st = Transfer.ClientStateName; } catch { }
                switch (st)
                {
                    case "WaitingForWorld":
                    {
                        int pct = DownloadPercent();
                        if (pct >= 0)
                            return ("download:" + pct / 10, L.T($"DÜNYA İNDİRİLİYOR: %{pct / 10 * 10}", $"DOWNLOADING THE WORLD: {pct / 10 * 10}%"),
                                L.T($"Sunucunun dünyası geliyor ({net.WorldBytesExpected / 1024} KB). Bitince hazırlanır ve sana haber verilir; bu sırada bir kayıt açma.", $"The host's world is coming in ({net.WorldBytesExpected / 1024} KB). When it is here it is prepared and you are told; do not open a save meanwhile."));
                        return ("waitsave", L.T("SUNUCUNUN KAYDI BEKLENİYOR...", "WAITING FOR THE HOST'S SAVE..."),
                            L.T("Sunucu oyununa girip kaydedince dünya kendiliğinden gelir; bu sırada bir kayıt açma.", "The world comes by itself once the host is in their game and it has saved; do not open a save meanwhile."));
                    }
                    case "WaitingForSlot":
                        return ("prepare", L.T("DÜNYA HAZIRLANIYOR...", "PREPARING THE WORLD..."), L.T("Sunucunun dünyası geldi; senin karakterinle birleştiriliyor.", "The host's world has arrived; it is being merged with your survivor."));
                    case "WaitingForUser":
                        return ("ready", L.T("ORTAK DÜNYA HAZIR: HAYATTA KALMA > YÜKLE", "SHARED WORLD READY: SURVIVAL > LOAD"), L.T("Hayatta Kalma > Yükle ekranını aç: ORTAK DUNYA kendiliğinden açılır (açılmazsa listeden seç).", "Open Survival > Load: ORTAK DUNYA (the shared world) opens by itself (if not, pick it from the list)."));
                    case "Loading":
                        return ("loading", L.T("ORTAK DÜNYA YÜKLENİYOR...", "LOADING THE SHARED WORLD..."), L.T("Dünya açılıyor; birazdan arkadaşının yanındasın.", "The world is opening; you will be with your friend in a moment."));
                    case "InCoopWorld":
                        return ("in", L.T("ARKADAŞININ DÜNYASINDASIN", "IN YOUR FRIEND'S WORLD"), L.T("Birlikte oynuyorsunuz. OYUNCULAR bölümünde kim nerede, görebilirsin.", "You are playing together. PLAYERS shows who is where."));
                    default:
                        return WorldSync.InGame()
                            ? ("notshared", L.T("BAĞLISIN AMA ORTAK DÜNYADA DEĞİLSİN", "CONNECTED, BUT NOT IN THE SHARED WORLD"), L.T("Bu kayıt ortak dünya değil. Ana menüye dön ve ORTAK OYUN > KATIL ile tekrar katıl.", "This save is not the shared world. Go back to the main menu and join again with CO-OP > JOIN."))
                            : ("connected", L.T("SUNUCUYA BAĞLISIN", "CONNECTED TO THE SERVER"), net.Status);
                }
            }
            if (net.LastFail != JoinFail.None)
            {
                string line = net.LastFail switch
                {
                    JoinFail.Version => L.T("KATILAMADIN: SÜRÜMLER UYUŞMUYOR", "COULD NOT JOIN: VERSIONS DO NOT MATCH"),
                    JoinFail.Full => L.T("KATILAMADIN: SUNUCU DOLU", "COULD NOT JOIN: THE SERVER IS FULL"),
                    JoinFail.Password => L.T("KATILAMADIN: ŞİFRE YANLIŞ YA DA EKSİK", "COULD NOT JOIN: WRONG OR MISSING PASSWORD"),
                    JoinFail.Kicked => L.T("SUNUCU SAHİBİ SENİ OYUNDAN ÇIKARDI", "THE HOST REMOVED YOU FROM THE GAME"),
                    JoinFail.NoAnswer => L.T("KATILAMADIN: SUNUCUDAN CEVAP YOK", "COULD NOT JOIN: NO ANSWER FROM THE SERVER"),
                    JoinFail.BadAddress => L.T("KATILAMADIN: ADRES BULUNAMADI", "COULD NOT JOIN: ADDRESS NOT FOUND"),
                    JoinFail.HostClosed => L.T("SUNUCU KAPANDI", "THE SERVER WAS CLOSED"),
                    JoinFail.Refused => L.T("KATILAMADIN: SUNUCU KABUL ETMEDİ", "COULD NOT JOIN: THE SERVER REFUSED"),
                    _ => L.T("BAĞLANTI KOPTU", "THE CONNECTION WAS LOST"),
                };
                return ("fail:" + net.LastFail, line, net.LastFailText);
            }
            return ("off", L.T("ORTAK OYUN KAPALI", "CO-OP IS OFF"), L.T("SUNUCU AÇ ile dünyanı paylaş ya da KATIL ile arkadaşının dünyasına gir.", "Share your world with HOST, or enter your friend's world with JOIN."));
        }

        /// <summary>Client: how much of the announced world file has arrived (0-99), or -1 when nothing was announced.</summary>
        internal int DownloadPercent()
        {
            int total = Net.WorldBytesExpected;
            if (total <= 0) return -1;
            return Mathf.Clamp((int)(Net.WorldBytesSoFar * 100L / total), 0, 99);
        }

        /// <summary>A few words for the CO-OP entry of the game's own menu while a join is under way ("" otherwise).</summary>
        internal string SessionTag()
        {
            if (Net.Mode != NetMode.Client) return "";
            string key = SessionState().Key;
            if (key == "connecting" || key == "hello") return L.T("BAĞLANIYOR...", "CONNECTING...");
            if (key.StartsWith("download:")) { int pct = Math.Max(0, DownloadPercent()) / 10 * 10; return L.T($"%{pct}", $"{pct}%"); }
            if (key == "waitsave") return L.T("BEKLENİYOR...", "WAITING...");
            if (key == "prepare") return L.T("HAZIRLANIYOR...", "PREPARING...");
            if (key == "ready") return L.T("HAZIR", "READY");
            return "";
        }

        private void JoinFailed(JoinFail code, string text, bool wasIn)
        {
            try
            {
                Players.Clear();
                bool elsewhere = false;
                try { elsewhere = JoinFailHandledElsewhere != null && JoinFailHandledElsewhere(code, wasIn); } catch (Exception e) { Log("Menu: session hook: " + e.Message); }
                if (elsewhere) { Log($"Menu: the end of the session ({code}) is told by the session module"); return; }
                if (code == JoinFail.Password && !wasIn)
                {
                    // ask for the password right away where a text box can be shown; the menu keeps an item for it otherwise
                    if (CoopMenu.AskJoinPasswordSoon(HasJoinPassword)) return;
                    text += " " + L.T("ORTAK OYUN > KATILMA ŞİFRESİNİ YAZ ile yaz; ardından yeniden katılınır.", "Type it under CO-OP > TYPE THE JOIN PASSWORD; the join is then tried again.");
                }
                if (wasIn && WorldSync.InGame())
                    text += " " + L.T("Kendi kopyanda tek başına oynamaya devam edebilirsin; birlikte devam etmek için ana menüden tekrar katıl.", "You can keep playing alone on your copy; to carry on together, join again from the main menu.");
                Popup(L.T("ORTAK DÜNYA", "SHARED WORLD"), text);
            }
            catch (Exception e) { Log("Showing why the join ended: " + e.Message); }
        }

        // ---------------- players ----------------
        private readonly Dictionary<string, string> _regionNames = new();
        private bool _regionNamesEn;

        /// <summary>The region's name as the game shows it (falls back to the scene's own name).</summary>
        internal string RegionName(string scene)
        {
            if (string.IsNullOrEmpty(scene)) return "";
            if (_regionNamesEn != L.En) { _regionNames.Clear(); _regionNamesEn = L.En; }
            if (_regionNames.TryGetValue(scene, out var known)) return known;
            string name = null;
            try
            {
                name = InterfaceManager.GetNameForScene(scene);
                // a text key instead of a text: let the game translate it
                if (!string.IsNullOrEmpty(name) && name.IndexOf(' ') < 0 && name.IndexOf('_') > 0 && name == name.ToUpperInvariant())
                {
                    string loc = Localization.Get(name);
                    if (!string.IsNullOrEmpty(loc)) name = loc;
                }
            }
            catch { name = null; }
            if (string.IsNullOrWhiteSpace(name)) name = scene;
            _regionNames[scene] = name;
            return name;
        }

        private static bool _vitalsLooked; private static Func<byte, string> _vitalsFound;
        /// <summary>A friend's condition from wp14 (set hook, or TLDCoop.Vitals.Line(byte) found by name), or "".</summary>
        private static string VitalsOf(byte id)
        {
            try
            {
                var f = VitalsLine;
                if (f == null)
                {
                    if (!_vitalsLooked)
                    {
                        _vitalsLooked = true;
                        var m = typeof(CoopMod).Assembly.GetType("TLDCoop.Vitals")?.GetMethod("Line", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(byte) }, null);
                        if (m != null && m.ReturnType == typeof(string)) _vitalsFound = (Func<byte, string>)Delegate.CreateDelegate(typeof(Func<byte, string>), m);
                        if (_vitalsFound != null) Log("Menu: friends' condition comes from Vitals.Line");
                    }
                    f = _vitalsFound;
                }
                return f?.Invoke(id) ?? "";
            }
            catch { return ""; }
        }

        internal List<PlayerRow> PlayerRows()
        {
            var rows = new List<PlayerRow>();
            var net = Net;
            if (net.Mode == NetMode.Off) return rows;
            bool inGame = WorldSync.InGame();
            string myScene = inGame ? CurrentScene() : null;
            Vector3 myPos = default; bool havePos = false;
            try { var t = inGame ? GameManager.GetPlayerTransform() : null; if (t != null) { myPos = t.position; havePos = true; } } catch { }

            // ---- this player ----
            var me = new PlayerRow { Id = net.LocalId, Name = _name.Value, Self = true, Host = net.Mode == NetMode.Host, Known = inGame, SameRegion = true, Ping = net.Mode == NetMode.Client ? net.LocalPing : -1 };
            me.Region = RegionName(myScene);
            try
            {
                byte sleep = SleepSync.LocalSleep();
                bool down = Downed != null && Downed.LocalByte != 0;
                if (!inGame) SetRowStatus(me, "menu", L.T("MENÜDE", "IN THE MENU"));
                else if (down) SetRowStatus(me, "downed", L.T("YERDE", "DOWNED") + " " + Clock(Downed.LocalSecondsLeft));
                else if (sleep == 1) SetRowStatus(me, "sleeping", L.T("UYUYOR", "SLEEPING"));
                else if (sleep == 2) SetRowStatus(me, "passing", L.T("ZAMAN GEÇİRİYOR", "PASSING TIME"));
                else if (PauseSync.LocalAway) SetRowStatus(me, "away", L.T("MENÜDE", "IN A MENU"));
                else SetRowStatus(me, "playing", L.T("OYNUYOR", "PLAYING"));
            }
            catch { SetRowStatus(me, "playing", L.T("OYNUYOR", "PLAYING")); }
            rows.Add(me);

            // ---- the others ----
            var snap = new Dictionary<byte, (bool HasState, string Scene, Vector3 Pos, bool Away, float Age, byte Sleep, byte Downed, ushort DownedLeft)>();
            try { foreach (var s in Players.Snapshot()) snap[s.Id] = (s.HasState, s.Scene, s.Pos, s.Away, s.Age, s.Sleep, s.Downed, s.DownedLeft); } catch { }
            var ids = new List<byte>(net.Remotes.Keys); ids.Sort();
            foreach (byte id in ids)
            {
                var info = net.Remotes[id];
                if (!info.Welcomed) continue;
                var row = new PlayerRow { Id = id, Name = info.Name, Host = id == Protocol.HostId, Ping = info.Ping };
                if (snap.TryGetValue(id, out var s) && s.HasState)
                {
                    row.Known = true;
                    row.Region = RegionName(s.Scene);
                    row.SameRegion = myScene != null && s.Scene == myScene;
                    if (row.SameRegion && havePos) row.Distance = Vector3.Distance(myPos, s.Pos);
                    if (s.Age > 5f) SetRowStatus(row, "silent", L.T("MENÜDE YA DA YÜKLENİYOR", "IN A MENU OR LOADING"));
                    else if (s.Downed != 0) SetRowStatus(row, "downed", L.T("YERDE", "DOWNED") + " " + Clock(s.DownedLeft));
                    else if (s.Sleep == 1) SetRowStatus(row, "sleeping", L.T("UYUYOR", "SLEEPING"));
                    else if (s.Sleep == 2) SetRowStatus(row, "passing", L.T("ZAMAN GEÇİRİYOR", "PASSING TIME"));
                    else if (s.Away) SetRowStatus(row, "away", L.T("MENÜDE", "IN A MENU"));
                    else SetRowStatus(row, "playing", L.T("OYNUYOR", "PLAYING"));
                    row.Vitals = VitalsOf(id);
                }
                else SetRowStatus(row, "joining", L.T("DÜNYAYA GİRİYOR", "ENTERING THE WORLD"));
                rows.Add(row);
            }

            // ---- expected back (wp15) ----
            try
            {
                var away = AwayPlayers?.Invoke();
                if (away != null)
                    foreach (var kv in away)
                    {
                        var row = new PlayerRow { Id = 255, Name = kv.Key ?? "?", Away = true };
                        SetRowStatus(row, "reconnecting", string.IsNullOrEmpty(kv.Value) ? L.T("YENİDEN BAĞLANIYOR", "RECONNECTING") : kv.Value);
                        rows.Add(row);
                    }
            }
            catch { }
            return rows;
        }

        private static void SetRowStatus(PlayerRow r, string key, string text) { r.StatusKey = key; r.Status = text; }
        /// <summary>Lower case that is right in Turkish too (I -> ı, İ -> i; invariant casing would write "bağli").</summary>
        internal static string Lower(string s) => string.IsNullOrEmpty(s) ? "" : L.En ? s.ToLowerInvariant() : s.Replace('I', 'ı').Replace('İ', 'i').ToLowerInvariant();
        private static string Clock(int seconds) => $"{Math.Max(0, seconds) / 60}:{Math.Max(0, seconds) % 60:00}";

        internal static string RoleText(PlayerRow r) => r.Away ? L.T("BAĞLI DEĞİL", "NOT CONNECTED")
            : r.Self ? (r.Host ? L.T("SEN, SUNUCU", "YOU, HOST") : L.T("SEN", "YOU")) : (r.Host ? L.T("SUNUCU", "HOST") : L.T("ARKADAŞ", "FRIEND"));

        /// <summary>Where a player is, as short as possible: metres in the same region, else the region's name.</summary>
        internal static string WhereText(PlayerRow r)
        {
            if (!r.Known || r.Region.Length == 0) return "";
            if (r.Self) return r.Region;
            if (r.SameRegion) return r.Distance >= 0f ? Mathf.RoundToInt(r.Distance) + " m" : L.T("AYNI BÖLGE", "SAME REGION");
            return r.Region;
        }

        /// <summary>The menu row: "melin (ARKADAŞ): OYNUYOR - 12 m".</summary>
        internal static string PlayerLabel(PlayerRow r)
        {
            string s = r.Name + " (" + RoleText(r) + "): " + r.Status;
            string where = WhereText(r);
            if (where.Length > 0 && !r.Self) s += " - " + where;
            return s;
        }

        /// <summary>The F6 line for a player: label plus latency.</summary>
        internal static string PlayerHudText(PlayerRow r) => PlayerLabel(r) + (r.Ping >= 0 ? $" - {r.Ping} ms" : "");

        internal string PlayerDetail(PlayerRow r)
        {
            string where = r.Away ? L.T("bağlantısı yok", "not connected")
                : !r.Known || r.Region.Length == 0 ? L.T("henüz dünyada değil", "not in the world yet")
                : r.Self ? r.Region
                : r.SameRegion ? L.T($"seninle aynı bölgede ({r.Region})" + (r.Distance >= 0f ? $", {Mathf.RoundToInt(r.Distance)} m uzakta" : ""), $"in the same region as you ({r.Region})" + (r.Distance >= 0f ? $", {Mathf.RoundToInt(r.Distance)} m away" : ""))
                : L.T($"başka bölgede: {r.Region}", $"in another region: {r.Region}");
            string ping = r.Ping >= 0 ? L.T($"gecikme {r.Ping} ms", $"latency {r.Ping} ms") : (r.Self && r.Host) || (!r.Self && r.Host && Net.Mode == NetMode.Host) ? L.T("sunucu", "the server") : L.T("gecikme ölçülüyor", "latency being measured");
            string d = $"{r.Name}, {Lower(RoleText(r))}: {where}; {Lower(r.Status)}; {ping}.";
            if (r.Vitals.Length > 0) d += " " + r.Vitals;
            if (r.Self || r.Away) return d;
            return d + " " + (Net.Mode == NetMode.Host
                ? L.T("Seçince ayrıntılar ve oyundan çıkarma seçeneği açılır.", "Choose for details and the option to remove them from the game.")
                : L.T("Seçince ayrıntılar açılır.", "Choose for details."));
        }

        /// <summary>Host: remove a player from the game (after the menu has asked "are you sure").</summary>
        internal string KickPlayer(byte id)
        {
            string name = Net.Remotes.TryGetValue(id, out var info) ? info.Name : "?";
            string err = Net.Kick(id);
            if (err != null) { Log("Kick: " + err); return err; }
            Hud(L.T($"{name} oyundan çıkarıldı", $"{name} was removed from the game"));
            return null;
        }

        // ---------------- every frame ----------------
        private bool _f6WasDown; private float _nextJoinStatus; private string _lastJoinKey = "";

        private void MenuTick()
        {
            if (FollowingHost) KeepRules();

            // F6: after CoopMod.ShowStatus's lines, who is where (or how far the join is)
            bool f6 = false; try { f6 = (GetAsyncKeyState(0x75) & 0x8000) != 0; } catch { }
            if (f6 && !_f6WasDown && Application.isFocused && Net.Mode != NetMode.Off) ShowPlayersOnHud();
            _f6WasDown = f6;

            // while joining, the log and the status follow what is really going on
            float now = Time.realtimeSinceStartup;
            if (Net.Mode == NetMode.Client && now >= _nextJoinStatus)
            {
                _nextJoinStatus = now + 0.5f;
                var (key, line, _) = SessionState();
                if (key != _lastJoinKey)
                {
                    _lastJoinKey = key;
                    Log("Join: " + key + " (" + line + ")");
                    // only the download: the other phases set their own, more detailed status
                    if (key.StartsWith("download:")) Net.SetStatus(L.T($"Dünya indiriliyor: %{key.Substring(9)}0", $"Downloading the world: {key.Substring(9)}0%"));
                }
            }
            else if (Net.Mode != NetMode.Client) _lastJoinKey = "";
        }

        private void ShowPlayersOnHud()
        {
            try
            {
                if (Net.Mode == NetMode.Client && !Net.IsConnected) { var (_, line, help) = SessionState(); Hud(line + " — " + help); return; }
                var rows = PlayerRows();
                string s = "";
                foreach (var r in rows) if (!r.Self) s += (s.Length > 0 ? " | " : "") + PlayerHudText(r);
                if (s.Length > 0) Hud(L.T("Oyuncular: ", "Players: ") + s);
            }
            catch { }
        }

        // ---------------- tests and state ----------------
        private void RegisterMenuTests()
        {
            // menu2 open [page] | click <id> | back | items | type <text> | ok | cancel | paste | status | players
            // (the built-in "coopmenu open|click|back" drives the same menu with one word after the command)
            TestHarness.Register("menu2", a =>
            {
                string w0 = a.Length > 0 ? a[0].ToLowerInvariant() : "";
                string rest = a.Length > 1 ? string.Join(" ", a, 1, a.Length - 1) : "";
                if (w0 == "status") { var (k, l, h) = SessionState(); return TestHarness.Ok($"key={k} line='{l}' help='{h}' tag='{SessionTag()}'"); }
                if (w0 == "players") return TestHarness.Ok(PlayersText());
                if (w0 == "items") return TestHarness.Ok(CoopMenu.ItemsText());
                // (0.15 review) a box opens only after something else happened (the host's password refusal after "join", the
                // next refusal after a wrong password): a script line right after it waits for the box instead of failing at once
                if ((w0 == "type" || w0 == "ok" || w0 == "cancel" || w0 == "paste") && !CoopMenu.BoxOpen)
                    return TestHarness.Until(10f, () => CoopMenu.BoxOpen, open =>
                    {
                        if (!open) return TestHarness.Fail("no text box of ours opened within 10 s; " + CoopMenu.StateLine());
                        string e1 = CoopMenu.Test(w0, rest);
                        return e1 != null ? TestHarness.Fail(e1) : TestHarness.Later(0.5f, () => TestHarness.Ok(CoopMenu.StateLine()));
                    });
                string err = CoopMenu.Test(w0, rest);
                if (err != null) return TestHarness.Fail(err);
                return TestHarness.Later(0.5f, () => TestHarness.Ok(CoopMenu.StateLine()));
            });
            // cset list | cset <setting> <value> [force] | cset next <setting> | cset rules
            TestHarness.Register("cset", a =>
            {
                string w0 = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
                if (w0 == "list")
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var s in MenuSettings) { string v; try { v = s.Raw(); } catch { v = "?"; } sb.Append(s.Page).Append('/').Append(s.Id).Append('=').Append(v).Append(WhyLocked(s) != null ? "(locked)" : "").Append(' '); }
                    return TestHarness.Ok(sb.ToString().TrimEnd());
                }
                if (w0 == "rules") return TestHarness.Ok(RulesText());
                if (w0 == "next")
                {
                    var s = FindSetting(a.Length > 1 ? a[1] : "");
                    if (s == null) return TestHarness.Fail("no such setting (cset list)");
                    string err = ChangeSetting(s, null);
                    CoopMenu.Rebuild();
                    return err != null ? TestHarness.Fail(err) : TestHarness.Ok($"{s.Id}={s.Raw()} label='{SettingLabel(s)}'");
                }
                if (a.Length < 2) return TestHarness.Fail("usage: cset list | cset <setting> <value> [force] | cset next <setting> | cset rules");
                var st = FindSetting(a[0]);
                if (st == null) return TestHarness.Fail("no setting '" + a[0] + "' (cset list)");
                bool force = a.Length > 2 && a[a.Length - 1].ToLowerInvariant() == "force";
                string value = string.Join(" ", a, 1, a.Length - 1 - (force ? 1 : 0));
                string e2 = ChangeSetting(st, value, force);
                CoopMenu.Rebuild();
                return e2 != null ? TestHarness.Fail(e2) : TestHarness.Ok($"{st.Id}={st.Raw()} label='{SettingLabel(st)}'");
            });
            // kick <id|name> | kick list | kick clear
            TestHarness.Register("kick", a =>
            {
                if (a.Length == 0) return TestHarness.Fail("usage: kick <id|name> | kick list | kick clear");
                string w0 = a[0].ToLowerInvariant();
                if (w0 == "clear") return TestHarness.Ok("forgot " + Net.ForgetKicks() + " kicked player(s)");
                if (w0 == "list") return TestHarness.Ok(PlayersText() + $" kicks={Net.Kicks} blocked={Net.KickedNow}");
                if (Net.Mode != NetMode.Host) return TestHarness.Fail("only the host can kick");
                byte id = 255;
                if (!byte.TryParse(a[0], out id)) { id = 255; foreach (var r in Net.Remotes.Values) if (string.Equals(r.Name, string.Join(" ", a), StringComparison.OrdinalIgnoreCase)) id = r.Id; }
                if (!Net.Remotes.ContainsKey(id)) return TestHarness.Fail("no player " + string.Join(" ", a));
                string err = KickPlayer(id);
                if (err != null) return TestHarness.Fail(err);
                return TestHarness.Until(5f, () => !Net.Remotes.ContainsKey(id), ok => ok ? TestHarness.Ok($"player {id} is gone; kicks={Net.Kicks}") : TestHarness.Fail($"player {id} is still connected"));
            });
            // password [text|none]: this game's server password; joinpw [text|none]: the one it joins with
            TestHarness.Register("password", a =>
            {
                if (a.Length == 0) return TestHarness.Ok("server password " + (HasServerPassword ? "set" : "none") + ", join password " + (HasJoinPassword ? "set" : "none"));
                string err = ChangeSetting(FindSetting("password"), string.Join(" ", a), true);
                CoopMenu.Rebuild();
                return err != null ? TestHarness.Fail(err) : TestHarness.Ok("server password " + (HasServerPassword ? "set" : "none"));
            });
            TestHarness.Register("joinpw", a =>
            {
                if (a.Length == 0) return TestHarness.Ok("join password " + (HasJoinPassword ? "set" : "none") + $"; last join end {Net.LastFail}");
                string p = string.Join(" ", a); if (p.ToLowerInvariant() == "none") p = "";
                SetJoinPassword(p);
                CoopMenu.Rebuild();
                return TestHarness.Ok("join password " + (HasJoinPassword ? "set" : "none"));
            });
            // clip <text>: put text on the clipboard (test mode only), for JOIN (COPIED) and Ctrl+V in the text boxes
            TestHarness.Register("clip", a =>
            {
                if (!AllowVersionMismatch) return TestHarness.Fail("test mode only");
                string t = string.Join(" ", a);
                return CoopMenu.SetClipboard(t) ? TestHarness.Ok("clipboard: " + t + " (as an address: " + (LooksLikeAddress(t) ?? "no") + ")") : TestHarness.Fail("the clipboard could not be written");
            });

            TestHarness.AddState("menu_join", () =>
            {
                var (key, line, _) = SessionState();
                return $"state={key} line='{line}' tag='{SessionTag()}' last_fail={Net.LastFail} server_password={(HasServerPassword ? "set" : "none")} join_password={(HasJoinPassword ? "set" : "none")} max_players={Net.MaxPlayers} kicks={Net.Kicks} blocked={Net.KickedNow} refused(password={Net.PasswordRefusals} full={Net.FullRefusals} kicked={Net.KickedRefusals}) world_bytes={Net.WorldBytesSoFar}/{Net.WorldBytesExpected} ping={Net.LocalPing}";
            });
            TestHarness.AddState("menu_rules", RulesText);
            TestHarness.AddState("menu_players", PlayersText);
            TestHarness.AddState("menu_settings", () =>
            {
                var sb = new System.Text.StringBuilder();
                foreach (var s in MenuSettings) { string v; try { v = s.Raw(); } catch { v = "?"; } sb.Append(s.Id).Append('=').Append(v).Append(' '); }
                return sb.Append("changed=").Append(SettingsChanged).Append(" refused=").Append(SettingsRefused).Append(" last=").Append(LastSettingNote).ToString();
            });
        }

        internal string PlayersText()
        {
            var rows = PlayerRows();
            if (rows.Count == 0) return "co-op is off";
            var parts = new List<string>();
            foreach (var r in rows)
                parts.Add($"[{r.Id} {r.Name} {(r.Self ? "self" : r.Away ? "away" : "other")}{(r.Host ? " host" : "")} region='{r.Region}' same={r.SameRegion} dist={(r.Distance >= 0f ? Mathf.RoundToInt(r.Distance).ToString() : "-")} status={r.StatusKey} ping={r.Ping}{(r.Vitals.Length > 0 ? " vitals='" + r.Vitals + "'" : "")}]");
            return string.Join(" ", parts);
        }
    }
}
